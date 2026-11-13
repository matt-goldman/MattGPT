using System.Text;
using MattGPT.Contracts.Models;
using MattGPT.Contracts.Services;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace MattGPT.ApiService.Services;

/// <summary>
/// Result of a summarisation run.
/// </summary>
public record SummarisationResult(int Summarised, int Errors, int Skipped);

/// <summary>
/// A windowed record generation run stopped part-way (ADR-017). Its checkpoint is saved, so generating
/// the record again continues from <see cref="ProcessedMessages"/>.
/// </summary>
public class RecordInterruptedException(string message, int processedMessages, int totalMessages, Exception inner)
    : Exception(message, inner)
{
    /// <summary>Messages read before the run stopped.</summary>
    public int ProcessedMessages { get; } = processedMessages;

    /// <summary>Messages in the conversation.</summary>
    public int TotalMessages { get; } = totalMessages;
}

/// <summary>Outcome of generating one conversation's digest.</summary>
public enum DigestOutcome
{
    /// <summary>A digest was generated and stored.</summary>
    Generated,

    /// <summary>The conversation has no visible content, so there is nothing to summarise. Recorded as <see cref="ConversationSummaryStatus.Skipped"/>.</summary>
    Skipped,

    /// <summary>Generation failed. Recorded as <see cref="ConversationSummaryStatus.Failed"/>; the conversation is otherwise unchanged.</summary>
    Failed,
}

/// <summary>
/// Generates the two LLM artifacts for a conversation:
/// <list type="bullet">
/// <item>the <b>digest</b> (<see cref="StoredConversation.Summary"/>): 3–6 sentences, part of the embedding text, for retrieval;</item>
/// <item>the <b>record</b> (<see cref="StoredConversation.Record"/>): a human-readable account, generated on demand for export, never embedded.</item>
/// </list>
/// Every caller (the bulk run, import, the export button, chat sessions) goes through the
/// single-conversation methods here, so there is one implementation of each.
/// </summary>
public class SummarisationService(
    IConversationRepository repository,
    IChatClient chatClient,
    ILogger<SummarisationService> logger,
    EmbeddingService? embedder = null,
    IOptions<RecordOptions>? recordOptions = null)
{
    private readonly RecordOptions _recordOptions = recordOptions?.Value ?? new RecordOptions();

    /// <summary>Maximum characters in a single LLM prompt, for both the digest and the record.</summary>
    internal const int MaxPromptChars = 12_000;

    /// <summary>
    /// A single message may use at most this fraction (1/n) of the transcript budget. A longer one is
    /// truncated, so one long paste can't crowd out the rest of the conversation.
    /// </summary>
    internal const int MessageShareDivisor = 4;

    /// <summary>Floor for the transcript budget, in case a very long title leaves almost no room.</summary>
    private const int MinTranscriptChars = 1_000;

    /// <summary>Number of conversations to load per batch.</summary>
    private const int BatchSize = 50;

    internal const string TruncatedMessageSuffix = " [… message truncated …]";

    private const string DigestFooter = """

        Write a concise summary (3–6 sentences) that captures:
        - The main topic, project, or problem discussed
        - Key decisions, conclusions, or outputs
        - Any notable context (code written, files mentioned, images generated, tools used)

        Summary:
        """;

    // The single-pass record prompt. Only used when the whole transcript fits, so the transcript is
    // never cut; longer conversations are read in windows (ADR-017, RecordNotes).
    private const string RecordFooter = $"""

        Write a record of this conversation in Markdown.

        {RecordNotes.Definition}

        {RecordNotes.Sections}

        Rules:
        {RecordNotes.SpecificityRules}
        - Use only what is in the conversation. Do not invent details, guess at motives or fill gaps.
        {RecordNotes.LengthRules}

        Record:
        """;

    /// <summary>
    /// Generates a digest for every imported conversation that doesn't have one (including earlier
    /// failures, but not conversations skipped for having no content), and embeds each one straight
    /// after so its digest is searchable.
    /// </summary>
    /// <returns>A <see cref="SummarisationResult"/> with counts of successes, failures and skips.</returns>
    public async Task<SummarisationResult> SummariseAsync(CancellationToken ct = default)
    {
        int summarised = 0;
        int errors = 0;
        int skipped = 0;

        // A failed digest stays in the unsummarised set; exclude what has been attempted so each
        // conversation is tried at most once per run.
        var attempted = new HashSet<string>();

        while (!ct.IsCancellationRequested)
        {
            var batch = await repository.GetUnsummarisedAsync(BatchSize, attempted, ct);

            if (batch.Count == 0)
                break;

            logger.LogInformation("Summarisation batch: {Count} conversations to process.", batch.Count);

            foreach (var conversation in batch)
            {
                if (ct.IsCancellationRequested)
                    break;

                attempted.Add(conversation.ConversationId);

                switch (await SummariseConversationAsync(conversation, embedAfter: true, ct))
                {
                    case DigestOutcome.Generated: summarised++; break;
                    case DigestOutcome.Failed:    errors++;     break;
                    case DigestOutcome.Skipped:   skipped++;    break;
                }
            }
        }

        logger.LogInformation(
            "Summarisation complete: {Summarised} summarised, {Errors} errors, {Skipped} skipped.",
            summarised, errors, skipped);

        return new SummarisationResult(summarised, errors, skipped);
    }

    /// <summary>Loads a conversation and generates its digest; see <see cref="SummariseConversationAsync(StoredConversation, bool, CancellationToken)"/>.</summary>
    public async Task<DigestOutcome> SummariseConversationAsync(string conversationId, bool embedAfter, CancellationToken ct = default)
    {
        var conversation = await repository.GetByIdAsync(conversationId, ct);
        if (conversation is null)
        {
            logger.LogWarning("Cannot summarise conversation {Id}: not found.", conversationId);
            return DigestOutcome.Failed;
        }

        return await SummariseConversationAsync(conversation, embedAfter, ct);
    }

    /// <summary>
    /// Generates and stores one conversation's digest. A generated digest marks the conversation
    /// <see cref="ConversationProcessingStatus.Summarised"/> (digest not yet in its embedding). With
    /// <paramref name="embedAfter"/>, the conversation is then re-embedded straight away, so a digest
    /// generated after embedding becomes searchable without a manual embed run. Callers that embed in
    /// bulk afterwards (the import pipeline) pass false. Skips and failures leave the processing
    /// status alone, so they never block or undo embedding.
    /// </summary>
    public async Task<DigestOutcome> SummariseConversationAsync(
        StoredConversation conversation, bool embedAfter, CancellationToken ct = default)
    {
        string? digest;
        try
        {
            digest = await GenerateSummaryAsync(conversation, ct);

            if (digest is null)
            {
                logger.LogInformation(
                    "Conversation {Id} ({Title}) has no visible content to summarise; digest skipped.",
                    conversation.ConversationId, conversation.Title);

                await repository.UpdateSummaryAsync(
                    conversation.ConversationId, conversation.Summary, ConversationSummaryStatus.Skipped, status: null, ct);
                return DigestOutcome.Skipped;
            }

            if (string.IsNullOrWhiteSpace(digest))
                throw new InvalidOperationException("The model returned an empty summary.");

            await repository.UpdateSummaryAsync(
                conversation.ConversationId, digest, ConversationSummaryStatus.Generated,
                ConversationProcessingStatus.Summarised, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Failed to summarise conversation {Id} ({Title}).",
                conversation.ConversationId, conversation.Title);

            await TryMarkFailedAsync(conversation, ct);
            return DigestOutcome.Failed;
        }

        conversation.Summary = digest;
        conversation.SummaryStatus = ConversationSummaryStatus.Generated;
        conversation.ProcessingStatus = ConversationProcessingStatus.Summarised;

        logger.LogDebug("Summarised conversation {Id} ({Title}).", conversation.ConversationId, conversation.Title);

        if (embedAfter && embedder is not null)
            await embedder.EmbedOneAsync(conversation, ct);

        return DigestOutcome.Generated;
    }

    // TODO: these need to be configurable, either globally or per request (i.e. choose in the ui, probably for record more than digest)
    private static readonly ChatOptions DigestOptions = new ChatOptions()
    {
        Reasoning = new ReasoningOptions { Effort = ReasoningEffort.Low }
    };
    /// <summary>
    /// Generates a digest for one conversation without storing it, from the record when there is one
    /// and from the messages otherwise. Returns null when there is no visible content to summarise.
    /// Exceptions from the LLM propagate.
    /// </summary>
    public async Task<string?> GenerateSummaryAsync(StoredConversation conversation, CancellationToken ct = default)
    {
        var prompt = string.IsNullOrWhiteSpace(conversation.Record)
            ? BuildPrompt(conversation)
            : BuildDigestFromRecordPrompt(conversation);
        if (prompt is null)
            return null;

        var response = await chatClient.GetResponseAsync(prompt, options: DigestOptions, cancellationToken: ct);
        return response.Text;
    }

    private static readonly ChatOptions SummarisationOptions = new ChatOptions()
    {
        Reasoning = new ReasoningOptions { Effort = ReasoningEffort.Medium }
    };
    /// <summary>
    /// Generates and stores one conversation's record (ADR-017). Changes nothing else: the record is
    /// never embedded, so this cannot shift retrieval.
    /// </summary>
    /// <remarks>
    /// A conversation whose whole transcript fits in <see cref="RecordOptions.MaxPromptChars"/> is
    /// recorded in one call. A longer one is read in windows, taking notes, with a checkpoint
    /// (<see cref="StoredConversation.RecordProgress"/>) saved after each; the record is then written
    /// from the notes. If a checkpoint exists, generation continues from it unless
    /// <paramref name="restart"/> is set. A previous record is replaced only when the new one is stored.
    /// </remarks>
    /// <returns>The conversation with its new <see cref="StoredConversation.Record"/>.</returns>
    /// <exception cref="InvalidOperationException">The conversation doesn't exist, has nothing to record, or the model returned nothing.</exception>
    /// <exception cref="RecordInterruptedException">A windowed run stopped part-way; its progress is saved.</exception>
    public async Task<StoredConversation> GenerateRecordAsync(string conversationId, bool restart = false, CancellationToken ct = default)
    {
        var conversation = await repository.GetByIdAsync(conversationId, ct)
            ?? throw new InvalidOperationException($"Conversation '{conversationId}' was not found.");

        var progress = restart ? null : conversation.RecordProgress;
        if (progress is not null && progress.TotalMessages != conversation.LinearisedMessages.Count)
        {
            logger.LogInformation(
                "Discarding the record checkpoint for conversation {Id}: it was taken against {Then} messages, and there are now {Now}.",
                conversationId, progress.TotalMessages, conversation.LinearisedMessages.Count);
            progress = null;
        }

        string record;
        if (progress is null)
        {
            var maxPromptChars = _recordOptions.MaxPromptChars;
            var prompt = BuildRecordPrompt(conversation, maxPromptChars)
                ?? throw new InvalidOperationException("The conversation has no visible content to record.");

            if (FitsInOnePrompt(conversation, maxPromptChars))
            {
                record = await CompleteAsync(prompt, "record", ct);
                return await StoreRecordAsync(conversation, record, ct);
            }

            progress = new RecordProgress
            {
                TotalMessages   = conversation.LinearisedMessages.Count,
                StartedAt       = DateTimeOffset.UtcNow,
                UpdatedAt       = DateTimeOffset.UtcNow,
            };
        }
        else
        {
            logger.LogInformation(
                "Continuing the record for conversation {Id} from message {Next} of {Total} ({Notes} notes so far).",
                conversationId, progress.NextMessageIndex, progress.TotalMessages, progress.Notes.Count);
        }

        try
        {
            await TakeNotesAsync(conversation, progress, ct);
            record = await ComposeFromNotesAsync(conversation, progress.Notes, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            progress.LastError = ex.Message;
            progress.UpdatedAt = DateTimeOffset.UtcNow;
            await repository.UpdateRecordProgressAsync(conversationId, progress, CancellationToken.None);
            conversation.RecordProgress = progress;

            throw new RecordInterruptedException(
                $"{ex.Message} Progress is saved ({progress.NextMessageIndex} of {progress.TotalMessages} messages read); generating the record again continues from there.",
                progress.NextMessageIndex, progress.TotalMessages, ex);
        }

        return await StoreRecordAsync(conversation, record, ct);
    }

    /// <summary>Reads the conversation from the checkpoint to the end, one window at a time, saving the checkpoint after each.</summary>
    private async Task TakeNotesAsync(StoredConversation conversation, RecordProgress progress, CancellationToken ct)
    {
        var maxPromptChars = _recordOptions.MaxPromptChars;
        var notesBudget = (int)(maxPromptChars * RecordNotes.NotesShare);
        var overhead = RecordNotes.NotesPromptOverhead(conversation);

        while (true)
        {
            var notesView = RecordNotes.NotesView(progress.Notes, notesBudget);
            var windowBudget = Math.Max(MinTranscriptChars, maxPromptChars - overhead - notesView.Length);

            var window = RecordNotes.NextWindow(
                conversation.LinearisedMessages,
                new RecordPosition(progress.NextMessageIndex, progress.NextCharOffset),
                windowBudget);
            if (window is null)
                break;

            var prompt = RecordNotes.BuildNotesPrompt(conversation, notesView, window, progress.WindowsProcessed + 1);
            var response = await CompleteAsync(prompt, "notes", ct);

            var (notes, saidNone) = RecordNotes.ParseNotes(response);
            if (notes.Count == 0 && !saidNone)
                throw new InvalidOperationException(
                    $"The model's notes on turns T{window.FirstTurn}–T{window.LastTurn} could not be read (expected lines like \"[DECISION] T12: …\").");

            RecordNotes.Append(progress.Notes, notes);
            progress.NextMessageIndex = window.Next.MessageIndex;
            progress.NextCharOffset = window.Next.CharOffset;
            progress.WindowsProcessed++;
            progress.LastError = null;
            progress.UpdatedAt = DateTimeOffset.UtcNow;

            await repository.UpdateRecordProgressAsync(conversation.ConversationId, progress, ct);
            conversation.RecordProgress = progress;

            logger.LogDebug(
                "Record notes for conversation {Id}: window {Window} (T{First}–T{Last}) added {Added} notes.",
                conversation.ConversationId, progress.WindowsProcessed, window.FirstTurn, window.LastTurn, notes.Count);
        }
    }

    /// <summary>Writes the record from the complete notes, or renders it without the model when they don't fit in one prompt.</summary>
    private async Task<string> ComposeFromNotesAsync(StoredConversation conversation, IReadOnlyList<RecordNote> notes, CancellationToken ct)
    {
        if (notes.Count == 0)
            throw new InvalidOperationException("No notes were taken, so there is nothing to write a record from.");

        var prompt = RecordNotes.BuildComposePrompt(conversation, notes);
        if (prompt.Length <= _recordOptions.MaxPromptChars)
            return await CompleteAsync(prompt, "record", ct);

        logger.LogWarning(
            "The notes for conversation {Id} ({Notes} notes, {Chars} chars) are too long to write up in one prompt; rendering the record from them directly.",
            conversation.ConversationId, notes.Count, prompt.Length);
        return RecordNotes.RenderWithoutModel(notes);
    }

    private async Task<string> CompleteAsync(string prompt, string what, CancellationToken ct)
    {
        var response = await chatClient.GetResponseAsync(prompt, options: SummarisationOptions, cancellationToken: ct);
        var text = response.Text;
        if (string.IsNullOrWhiteSpace(text))
            throw new InvalidOperationException($"The model returned an empty {what}.");
        return text.Trim();
    }

    private async Task<StoredConversation> StoreRecordAsync(StoredConversation conversation, string record, CancellationToken ct)
    {
        await repository.UpdateRecordAsync(conversation.ConversationId, record, ct);
        conversation.Record = record;
        conversation.RecordProgress = null;

        logger.LogInformation("Generated record for conversation {Id} ({Chars} chars).", conversation.ConversationId, record.Length);
        return conversation;
    }

    private async Task TryMarkFailedAsync(StoredConversation conversation, CancellationToken ct)
    {
        try
        {
            await repository.UpdateSummaryAsync(
                conversation.ConversationId, conversation.Summary, ConversationSummaryStatus.Failed, status: null, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not record the failed digest for conversation {Id}.", conversation.ConversationId);
        }
    }

    /// <summary>
    /// Builds the digest prompt from a conversation's messages. Returns null only when there are no
    /// visible messages with content; see <see cref="BuildTranscript"/> for how long conversations are cut.
    /// </summary>
    public static string? BuildPrompt(StoredConversation conversation)
        => BuildMessagesPrompt(
            conversation.Source == ConversationSource.ChatSession
                ? "You are summarising a conversation between a user and an AI assistant to capture its key information for future reference."
                : "You are summarising a ChatGPT conversation to capture its key information for future reference.",
            conversation, DigestFooter);

    /// <summary>
    /// Builds the single-pass record prompt from a conversation's messages within
    /// <paramref name="maxPromptChars"/>; null when there is nothing to record. Generation only uses it
    /// when <see cref="FitsInOnePrompt"/>, so the transcript in it is never cut.
    /// </summary>
    public static string? BuildRecordPrompt(StoredConversation conversation, int maxPromptChars = MaxPromptChars)
        => BuildMessagesPrompt(RecordIntro(conversation), conversation, RecordFooter, maxPromptChars);

    /// <summary>Whether the whole, uncut transcript fits in a single record prompt of <paramref name="maxPromptChars"/>.</summary>
    internal static bool FitsInOnePrompt(StoredConversation conversation, int maxPromptChars)
    {
        var header = BuildMessagesHeader(RecordIntro(conversation), conversation);
        return header.Length + TranscriptLength(conversation.LinearisedMessages) + RecordFooter.Length <= maxPromptChars;
    }

    private static string RecordIntro(StoredConversation conversation)
        => conversation.Source == ConversationSource.ChatSession
            ? "You are writing a detailed record of a conversation between a user and an AI assistant, so that it never needs to be read again. Read the whole transcript before writing."
            : "You are writing a detailed record of a ChatGPT conversation, so that it never needs to be read again. Read the whole transcript before writing.";

    /// <summary>
    /// Builds the digest prompt from a conversation's record. The record has already surfaced the
    /// decisions and outcomes, so this is a short input that needs no head-and-tail cutting.
    /// </summary>
    public static string BuildDigestFromRecordPrompt(StoredConversation conversation)
    {
        var header = new StringBuilder()
            .AppendLine("You are summarising a record of a conversation to capture its key information for future reference.")
            .AppendLine()
            .Append("Conversation title: ").AppendLine(conversation.Title ?? "(untitled)")
            .AppendLine()
            .AppendLine("Conversation record:")
            .ToString();

        var budget = Math.Max(MinTranscriptChars, MaxPromptChars - header.Length - DigestFooter.Length);
        var record = conversation.Record!.Trim();
        if (record.Length > budget)
            record = record[..(budget - TruncatedMessageSuffix.Length)] + TruncatedMessageSuffix;

        return header + record + "\n" + DigestFooter;
    }

    private static string? BuildMessagesPrompt(string intro, StoredConversation conversation, string footer, int maxPromptChars = MaxPromptChars)
    {
        var header = BuildMessagesHeader(intro, conversation);

        // The footer's real length is reserved, so editing the instructions can't overrun the limit.
        var budget = Math.Max(MinTranscriptChars, maxPromptChars - header.Length - footer.Length);
        var transcript = BuildTranscript(conversation.LinearisedMessages, budget);

        return transcript is null ? null : header + transcript + footer;
    }

    private static string BuildMessagesHeader(string intro, StoredConversation conversation)
    {
        var header = new StringBuilder()
            .AppendLine(intro)
            .AppendLine()
            .Append("Conversation title: ").AppendLine(conversation.Title ?? "(untitled)");
        if (!string.IsNullOrEmpty(conversation.DefaultModelSlug))
            header.Append("Model used: ").AppendLine(conversation.DefaultModelSlug);
        return header.AppendLine().AppendLine("Messages:").ToString();
    }

    /// <summary>Length of the transcript <see cref="BuildTranscript"/> renders when nothing is cut.</summary>
    private static int TranscriptLength(IEnumerable<StoredMessage> messages)
        => TranscriptLines(messages).Sum(l => l.Length);

    private static IEnumerable<string> TranscriptLines(IEnumerable<StoredMessage> messages)
        => messages
            .Where(m => m.IsConversational)
            .Select(m => (m.Role, Content: string.Join(" ", m.Parts)))
            .Where(m => !string.IsNullOrWhiteSpace(m.Content))
            .Select(m => $"{m.Role}: {m.Content}\n");

    /// <summary>
    /// Renders the visible messages as <c>role: content</c> lines within <paramref name="budget"/>
    /// characters, or returns null when there are no visible messages with content.
    /// </summary>
    /// <remarks>
    /// When the whole conversation doesn't fit:
    /// <list type="number">
    /// <item>Any single message longer than 1/<see cref="MessageShareDivisor"/> of the budget is cut
    /// to that length. One long paste (including as the first message) then can't use the whole
    /// budget and stop the rest from being collected.</item>
    /// <item>If it still doesn't fit, the opening and closing are kept and the middle is replaced by
    /// a marker. The ending is where decisions and conclusions usually are, so dropping the tail
    /// (as a head-only cut would) loses the most important part.</item>
    /// </list>
    /// </remarks>
    internal static string? BuildTranscript(IEnumerable<StoredMessage> messages, int budget)
    {
        // Only dialogue is summarised: tool traffic and scaffolding are excluded, along with
        // empty messages, to focus the digest on actual conversational content.
        var lines = TranscriptLines(messages).ToList();

        if (lines.Count == 0)
            return null;

        if (lines.Sum(l => l.Length) <= budget)
            return string.Concat(lines);

        var cap = budget / MessageShareDivisor;
        lines = [.. lines.Select(l => CapLine(l, cap))];

        if (lines.Sum(l => l.Length) <= budget)
            return string.Concat(lines);

        // Reserve room for the marker at its longest (every message omitted).
        var available = budget - MiddleMarker(lines.Count).Length;

        var head = 0;
        var used = 0;
        while (head < lines.Count && used + lines[head].Length <= available / 2)
            used += lines[head++].Length;

        var tail = lines.Count;
        while (tail > head && used + lines[tail - 1].Length <= available)
            used += lines[--tail].Length;

        var sb = new StringBuilder();
        for (var i = 0; i < head; i++)
            sb.Append(lines[i]);
        if (tail > head)
            sb.Append(MiddleMarker(tail - head));
        for (var i = tail; i < lines.Count; i++)
            sb.Append(lines[i]);

        return sb.ToString();
    }

    private static string CapLine(string line, int cap)
        => line.Length <= cap
            ? line
            : line[..Math.Max(0, cap - TruncatedMessageSuffix.Length - 1)] + TruncatedMessageSuffix + "\n";

    internal static string MiddleMarker(int omitted)
        => $"[... {omitted} message(s) from the middle of the conversation omitted ...]\n";
}
