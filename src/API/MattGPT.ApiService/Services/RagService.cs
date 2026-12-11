using System.ClientModel;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using MattGPT.ApiService.Extensions;
using MattGPT.Contracts;
using MattGPT.Contracts.Models;
using MattGPT.Contracts.Services;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

// Alias to avoid collision with the Blazor-side ChatMessage record.
using AIChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace MattGPT.ApiService.Services;

/// <summary>A single retrieved conversation reference included in a chat response.</summary>
/// <param name="Source">Whether the reference is an imported conversation or an earlier chat session, which the UI opens differently.</param>
public record ChatSource(
    string ConversationId, string? Title, string? Summary, float Score,
    ConversationSource Source = ConversationSource.Import)
{
    /// <summary>
    /// The source for a vector search hit. Its kind comes from the loaded conversation; a hit whose
    /// conversation could not be loaded is assumed to be an import.
    /// </summary>
    public static ChatSource From(VectorSearchResult hit, IReadOnlyDictionary<string, StoredConversation> conversations)
        => new(hit.ConversationId, hit.Title, hit.Summary, hit.Score,
            conversations.TryGetValue(hit.ConversationId, out var c) ? c.Source : ConversationSource.Import);
}

/// <summary>The result of a RAG-augmented chat request.</summary>
/// <param name="PromptTokens">The prompt's token count, as the model reported it; null when it reported none.</param>
/// <param name="CompletionTokens">The answer's token count, as the model reported it; null when it reported none.</param>
/// <param name="Retrieval">
/// Diagnostics for the turn's automatic retrieval, when it ran; null when it did not. The benchmark
/// endpoint reports these; the chat endpoints ignore them.
/// </param>
public record RagChatResponse(
    string Answer,
    IReadOnlyList<ChatSource> Sources,
    long? PromptTokens = null,
    long? CompletionTokens = null,
    RetrievalDiagnostics? Retrieval = null);

/// <summary>A single streamed chunk from the RAG pipeline.</summary>
/// <param name="Text">Incremental text token (null for non-text frames).</param>
/// <param name="Sources">Set only on the final chunk to deliver source metadata.</param>
/// <param name="ToolName">Set on tool event chunks; indicates which tool fired the event.</param>
/// <param name="ToolStart">True when a tool invocation has just started.</param>
/// <param name="ToolEnd">True when a tool invocation has just completed.</param>
/// <param name="Error">Set when no answer could be produced; a user-facing description of why.</param>
public record RagStreamChunk(
    string? Text,
    IReadOnlyList<ChatSource>? Sources = null,
    string? ToolName = null,
    bool ToolStart = false,
    bool ToolEnd = false,
    string? Error = null);

/// <summary>
/// Implements the retrieval-augmented generation (RAG) pipeline.
/// Supports three modes configured via <see cref="RagOptions.Mode"/>:
/// <list type="bullet">
/// <item><see cref="RagMode.WithPrompt"/> — full automatic RAG injection on every message (no tools).</item>
/// <item><see cref="RagMode.Auto"/> — light auto-RAG plus the search tools for deeper retrieval.</item>
/// <item><see cref="RagMode.ToolsOnly"/> — no auto-RAG; the LLM must use the search tools explicitly.</item>
/// </list>
/// Two retrieval tools are offered when tools are enabled: <c>search_memories</c> (semantic,
/// vector similarity) and <c>search_memories_keyword</c> (lexical, database full-text). They cover
/// each other's blind spots — meaning vs. exact terms — so the LLM is given both and chooses.
/// </summary>
public class RagService(
    MemoryRetriever retriever,
    IChatClient chatClient,
    IOptions<RagOptions> options,
    IOptions<ChatSessionOptions> chatOptions,
    ILogger<RagService> logger,
    SearchMemoriesTool? searchMemoriesTool = null,
    IUserProfileRepository? userProfileRepository = null,
    ISystemConfigRepository? systemConfigRepository = null,
    KeywordSearchMemoriesTool? keywordSearchMemoriesTool = null)
{
    /// <summary>
    /// The default system prompt used when no custom prompt is stored.
    /// </summary>
    public const string DefaultSystemPrompt =
        "You are a knowledgeable personal assistant. You have access to the user's complete history of past conversations.\n" +
        "When memories are provided below, treat them as your own recollections of past interactions with the user — not as external documents.\n" +
        "Draw on these memories naturally to give informed, contextual answers. Reference specific details, decisions, or preferences the user expressed in those conversations.\n" +
        "If the memories contain code, technical decisions, or project context, use that knowledge as if you were the assistant in those original conversations.\n" +
        "When the user asks about past conversations, topics, or things they may have discussed before, proactively use the search_memories tool to find relevant context.\n" +
        "Use search_memories_keyword instead when you need to find a specific literal term — a name, identifier, error message, or exact phrase — rather than a topic.\n" +
        "If no relevant memories are found, answer from general knowledge but let the user know you don't have any relevant memories on that topic.";

    /// <summary>
    /// Instruction appended to the system message when <see cref="RagOptions.DiagnosticMode"/> is enabled.
    /// Asks the LLM to respond as structured JSON so that its reasoning can be logged.
    /// </summary>
    internal const string DiagnosticInstruction = """

=== DIAGNOSTIC MODE ===
You MUST respond with a single JSON object and nothing else — no markdown fences, no extra text. Use this exact structure:
{
  "reasoning": "Your step-by-step reasoning: which memories you found relevant, why, and how you arrived at your answer",
  "response": "Your actual response to the user, written exactly as you would normally write it"
}
=== END DIAGNOSTIC MODE ===
""";

    private static readonly JsonSerializerOptions DiagnosticJsonOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly RagOptions _options = options.Value;
    private readonly ChatSessionOptions _chatOptions = chatOptions.Value;

    /// <summary>
    /// Returns the effective TopK for the current mode's automatic retrieval pass.
    /// Returns 0 for <see cref="RagMode.ToolsOnly"/> (no automatic retrieval).
    /// </summary>
    internal int EffectiveTopK => _options.Mode switch
    {
        RagMode.Auto => _options.AutoTopK,
        RagMode.ToolsOnly => 0,
        _ => _options.TopK,
    };

    /// <summary>
    /// Returns the effective MinScore for the current mode's automatic retrieval pass.
    /// </summary>
    internal float EffectiveMinScore => _options.Mode switch
    {
        RagMode.Auto => _options.AutoMinScore,
        _ => _options.MinScore,
    };

    /// <summary>
    /// Builds <see cref="ChatOptions"/> with tool definitions when the mode supports it.
    /// Returns null for <see cref="RagMode.WithPrompt"/> (no tools).
    /// </summary>
    internal ChatOptions? BuildToolChatOptions()
    {
        if (_options.Mode == RagMode.WithPrompt)
            return null;

        // Each tool is registered independently: a deployment whose repository cannot do
        // full-text search can leave the keyword tool unregistered without losing the other.
        List<AITool> tools = [];

        if (searchMemoriesTool is not null)
            tools.Add(searchMemoriesTool.CreateAiFunction());

        if (keywordSearchMemoriesTool is not null)
            tools.Add(keywordSearchMemoriesTool.CreateAIFunction());

        if (tools.Count == 0)
            return null;

        return new ChatOptions
        {
            Tools       = tools,
            ToolMode    = ChatToolMode.Auto,
            Reasoning   = new ReasoningOptions { Effort = ReasoningEffort.Low } // TODO: this needs to be configurable. Consider a triage approach like in Bubbles.
        };
    }

    /// <summary>
    /// Runs the full RAG pipeline for a user query and returns the LLM answer with sources.
    /// </summary>
    /// <param name="runLabel">
    /// The benchmark run label for this turn, overriding <see cref="RagOptions.BenchmarkRunLabel"/>
    /// for the turn's benchmark rows; the configured label applies when not supplied, and no rows are
    /// logged when neither is set.
    /// </param>
    public async Task<RagChatResponse> ChatAsync(
        string query, ChatSession? session = null, string? runLabel = null, CancellationToken ct = default)
    {
        logger.LogInformation("RAG ChatAsync called. Query: {Query}, Mode: {Mode}, DiagnosticMode: {Diagnostic}",
            query, _options.Mode, _options.DiagnosticMode);

        // Every benchmark row for the turn carries one label: the request's own when it has one, else
        // the configured one. Resolved once so the retrieval rows, the search tool's rows and the chat
        // row cannot drift apart within a turn.
        var benchmarkRunLabel = string.IsNullOrWhiteSpace(runLabel) ? _options.BenchmarkRunLabel : runLabel;

        PrepareTools(session, query, benchmarkRunLabel);

        // 1. Automatic retrieval (full, light, or none depending on mode).
        var (memories, autoRetrievalRan) = await AutoRetrieveAsync(query, session, benchmarkRunLabel, ct);

        // 2. Fetch user profile and system prompt for context.
        var userProfile = userProfileRepository is not null
            ? await userProfileRepository.GetAsync(ct)
            : null;
        var systemConfig = systemConfigRepository is not null
            ? await systemConfigRepository.GetAsync(ct)
            : null;

        // 3. Build the augmented prompt, adding the diagnostic instruction if enabled.
        var messages = BuildMessages(query, memories.Results, memories.Conversations, session, _chatOptions.RecentMessageCount, userProfile, systemConfig?.SystemPrompt,
            autoRetrievalRan: autoRetrievalRan, matchingChunks: memories.MatchingChunks);
        if (_options.DiagnosticMode)
            AppendDiagnosticInstruction(messages);

        var systemLen = messages.FirstOrDefault(m => m.Role == ChatRole.System)?.Text.Length ?? 0;
        logger.LogDebug("Built prompt with {MessageCount} messages. System message: {SystemChars} chars.", messages.Count, systemLen);

        // 4. Call the LLM (with tools if mode supports it).
        var chatOptions = BuildToolChatOptions();
        var response = await chatClient.GetResponseAsync(messages, chatOptions, ct);
        var rawText = response.Text;

        logger.LogDebug("LLM response length: {ResponseLength} chars.", rawText.Length);

        LogBenchmarkChat(query, response.Usage?.InputTokenCount, benchmarkRunLabel);

        // 5. In diagnostic mode, parse the JSON response and log the reasoning.
        var answerText = _options.DiagnosticMode
            ? ExtractAndLogDiagnosticResponse(rawText, query)
            : rawText;

        // 6. Merge sources from auto-retrieval and any tool invocations.
        var sources = CollectAllSources(memories.Results, memories.Conversations);

        return new RagChatResponse(answerText, sources,
            response.Usage?.InputTokenCount, response.Usage?.OutputTokenCount, memories.Diagnostics);
    }

    /// <summary>
    /// Streaming variant of <see cref="ChatAsync"/>. Yields text tokens as they arrive
    /// from the LLM, then a final chunk containing the sources used.
    /// In <see cref="RagOptions.DiagnosticMode"/>, tokens are buffered server-side; the
    /// full response is JSON-parsed, the reasoning is logged, and only the <c>response</c>
    /// field is emitted as a single text chunk.
    /// </summary>
    /// <remarks>
    /// Uses a <see cref="Channel{T}"/> to decouple tool event callbacks from the LLM
    /// streaming loop. The <see cref="FunctionInvokingChatClient"/> executes tools
    /// between streaming rounds — without a channel, both <c>tool_start</c> and <c>tool_end</c>
    /// events would be queued before any streaming update arrives, making the UI status
    /// indicator flash invisibly. The channel allows <c>tool_start</c> to reach the consumer
    /// immediately when the callback fires, while the tool's async work (embedding, search)
    /// yields control between <c>OnStarted</c> and <c>OnCompleted</c>.
    /// </remarks>
    public async IAsyncEnumerable<RagStreamChunk> ChatStreamAsync(
        string query,
        ChatSession? session = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        logger.LogInformation("RAG ChatStreamAsync called. Query: {Query}, Mode: {Mode}, DiagnosticMode: {Diagnostic}",
            query, _options.Mode, _options.DiagnosticMode);

        // Streaming turns have no per-request benchmark label; the configured one applies.
        PrepareTools(session, query, _options.BenchmarkRunLabel);

        // 1. Automatic retrieval (full, light, or none depending on mode).
        var (memories, autoRetrievalRan) = await AutoRetrieveAsync(query, session, _options.BenchmarkRunLabel, ct);

        // 2. Fetch user profile and system prompt for context.
        var userProfile = userProfileRepository is not null
            ? await userProfileRepository.GetAsync(ct)
            : null;
        var systemConfig = systemConfigRepository is not null
            ? await systemConfigRepository.GetAsync(ct)
            : null;

        // 3. Build the augmented prompt, adding the diagnostic instruction if enabled.
        var messages = BuildMessages(query, memories.Results, memories.Conversations, session, _chatOptions.RecentMessageCount, userProfile, systemConfig?.SystemPrompt,
            autoRetrievalRan: autoRetrievalRan, matchingChunks: memories.MatchingChunks);
        if (_options.DiagnosticMode)
            AppendDiagnosticInstruction(messages);

        var systemLen = messages.FirstOrDefault(m => m.Role == ChatRole.System)?.Text.Length ?? 0;
        logger.LogDebug("Built prompt with {MessageCount} messages. System message: {SystemChars} chars.", messages.Count, systemLen);

        // 4. Stream from the LLM (with tools if mode supports it).
        var chatOptions = BuildToolChatOptions();

        // Use a Channel to merge tool event callbacks with LLM streaming chunks.
        // Tool callbacks fire synchronously inside FunctionInvokingChatClient's tool-call
        // loop; the Channel makes tool_start available to the consumer immediately so the
        // UI can show "Searching..." while the async tool work (embed → search → fetch)
        // is still in progress.
        var channel = Channel.CreateUnbounded<RagStreamChunk>(
            new UnboundedChannelOptions { SingleReader = true });

        void OnToolStarted(string name) =>
            channel.Writer.TryWrite(new RagStreamChunk(null, ToolName: name, ToolStart: true));
        void OnToolCompleted(string name) =>
            channel.Writer.TryWrite(new RagStreamChunk(null, ToolName: name, ToolEnd: true));

        if (searchMemoriesTool is not null)
        {
            searchMemoriesTool.OnStarted = OnToolStarted;
            searchMemoriesTool.OnCompleted = OnToolCompleted;
        }

        if (keywordSearchMemoriesTool is not null)
        {
            keywordSearchMemoriesTool.OnStarted = OnToolStarted;
            keywordSearchMemoriesTool.OnCompleted = OnToolCompleted;
        }

        // Fire-and-forget producer: streams LLM tokens (and tool events via callbacks)
        // into the channel. The consumer below reads and yields them.
        var producerTask = ProduceStreamChunksAsync(
            channel.Writer, messages, chatOptions, memories, query, ct);

        // Consumer: yield chunks to the caller (SSE endpoint) as they arrive.
        await foreach (var chunk in channel.Reader.ReadAllAsync(ct))
        {
            yield return chunk;
        }

        // Propagate any exception from the producer that wasn't surfaced via
        // ChannelWriter.Complete(exception).
        await producerTask;
    }

    /// <summary>
    /// Producer task for <see cref="ChatStreamAsync"/>: drives the LLM streaming loop
    /// and writes all chunks (text tokens, diagnostic output, and final sources) into
    /// the <paramref name="writer"/>. Tool events are written directly by the
    /// <see cref="SearchMemoriesTool"/> callbacks on the same channel.
    /// </summary>
    private async Task ProduceStreamChunksAsync(
        ChannelWriter<RagStreamChunk> writer,
        List<AIChatMessage> messages,
        ChatOptions? chatOptions,
        MemoryRetrievalResult memories,
        string query,
        CancellationToken ct)
    {
        try
        {
            var stats = new StreamStats();
            bool hasAnswer;

            if (_options.DiagnosticMode)
            {
                // Buffer the full response so we can parse and log the reasoning.
                // Tool events still flow through the channel in real time.
                var rawBuffer = new StringBuilder();
                await foreach (var update in chatClient.GetStreamingResponseAsync(messages, chatOptions, ct))
                {
                    stats.Observe(update);
                    if (!string.IsNullOrEmpty(update.Text))
                        rawBuffer.Append(update.Text);
                }

                var answer = ExtractAndLogDiagnosticResponse(rawBuffer.ToString(), query);
                hasAnswer = !string.IsNullOrWhiteSpace(answer);
                if (hasAnswer)
                    writer.TryWrite(new RagStreamChunk(answer));
            }
            else
            {
                await foreach (var update in chatClient.GetStreamingResponseAsync(messages, chatOptions, ct))
                {
                    stats.Observe(update);
                    if (!string.IsNullOrEmpty(update.Text))
                        writer.TryWrite(new RagStreamChunk(update.Text));
                }

                hasAnswer = stats.TextChars > 0;
            }

            // One benchmark row per streamed turn, whether or not it produced answer text: the question
            // hash ties it to the turn's retrieval rows, and the token count is whatever the provider
            // reported mid-stream (null when it reported none).
            LogBenchmarkChat(query, stats.PromptTokens, _options.BenchmarkRunLabel);

            if (!hasAnswer)
            {
                // The stream ended normally but with no answer text. Most often a reasoning model
                // spent its output on reasoning (which some OpenAI-compatible servers, e.g. llama.cpp,
                // send as reasoning_content, which the OpenAI SDK may not surface), or ran out of tokens.
                logger.LogWarning(
                    "LLM stream ended without answer text: {Updates} updates, finish reason {FinishReason}, " +
                    "{ReasoningChars} reasoning chars, content types [{ContentTypes}]. If this is a reasoning model, " +
                    "check its token budget and that the server returns the answer as content.",
                    stats.Updates, stats.FinishReason?.Value ?? "(none)", stats.ReasoningChars,
                    string.Join(", ", stats.ContentTypes));

                writer.TryWrite(new RagStreamChunk(null, Error: "The model returned an empty response."));
                writer.Complete();
                return;
            }

            // Final chunk carries the merged sources.
            var sources = CollectAllSources(memories.Results, memories.Conversations);
            writer.TryWrite(new RagStreamChunk(null, sources));

            writer.Complete();
        }
        catch (ClientResultException ex)
        {
            var rawResponse = ex.GetRawResponse();

            var rawResponseText = "No response content was provided";

            if (rawResponse?.ContentStream is not null)
            {
                using var reader = new StreamReader(rawResponse.ContentStream, Encoding.UTF8);
                rawResponseText = await reader.ReadToEndAsync(ct);
            }

            logger.LogError(ex, "Error in RagStreamAsync. Message: {Message}; inner message: {innerMessage}; raw response: {rawResponse}", ex.Message, ex.InnerException?.Message, rawResponseText);
            FailStream(writer, $"The language model returned an error (HTTP {ex.Status}).");
        }
        catch (HttpRequestException e)
        {
            logger.LogError(e, "RAG ChatStreamAsync failed. API returned: {StatusCode}, {message}", e.StatusCode, e.Message);
            FailStream(writer, e.StatusCode is { } status
                ? $"The language model returned an error (HTTP {(int)status})."
                : "Could not reach the language model.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The caller went away; nothing to report.
            writer.TryComplete();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in LLM streaming producer.");
            FailStream(writer, "Something went wrong generating a response.");
        }
    }

    /// <summary>
    /// Ends the stream with a user-facing error chunk. The stream must always be completed, or
    /// the consumer in <see cref="ChatStreamAsync"/> waits forever.
    /// </summary>
    private static void FailStream(ChannelWriter<RagStreamChunk> writer, string error)
    {
        writer.TryWrite(new RagStreamChunk(null, Error: error));
        writer.TryComplete();
    }

    /// <summary>What a streamed LLM response contained, for diagnosing responses with no answer.</summary>
    private sealed class StreamStats
    {
        public int Updates { get; private set; }
        public int TextChars { get; private set; }
        public int ReasoningChars { get; private set; }
        public ChatFinishReason? FinishReason { get; private set; }
        public SortedSet<string> ContentTypes { get; } = [];

        /// <summary>
        /// The prompt's token count, as reported by the provider mid-stream: updates carry usage as a
        /// <see cref="UsageContent"/> rather than on a property, and not every provider reports it.
        /// </summary>
        public long? PromptTokens { get; private set; }

        public void Observe(ChatResponseUpdate update)
        {
            Updates++;
            TextChars += update.Text?.Length ?? 0;
            FinishReason = update.FinishReason ?? FinishReason;

            foreach (var content in update.Contents)
            {
                ContentTypes.Add(content.GetType().Name);
                if (content is TextReasoningContent reasoning)
                    ReasoningChars += reasoning.Text?.Length ?? 0;
                if (content is UsageContent { Details.InputTokenCount: { } inputTokens })
                    PromptTokens = inputTokens;
            }
        }
    }

    /// <summary>
    /// Performs the automatic retrieval pass via <see cref="MemoryRetriever"/>.
    /// In <see cref="RagMode.ToolsOnly"/> mode, skips retrieval entirely.
    /// In <see cref="RagMode.Auto"/> mode, uses lighter parameters (fewer results, higher threshold), and
    /// only runs for the first user message of a session when the search tools are available
    /// (see <see cref="ShouldAutoRetrieve"/>).
    /// </summary>
    /// <returns>
    /// The retained conversations, their stored conversations, the chunks of each that matched, and
    /// whether retrieval ran at all.
    /// </returns>
    private async Task<(MemoryRetrievalResult Memories, bool Ran)> AutoRetrieveAsync(
        string query, ChatSession? session, string? runLabel, CancellationToken ct)
    {
        if (!ShouldAutoRetrieve(session))
            return (MemoryRetrievalResult.Empty, false);

        var topK = EffectiveTopK;

        logger.LogDebug("RAG auto-retrieval (Mode={Mode}): TopK={TopK}, MinScore={MinScore:F2}.",
            _options.Mode, topK, EffectiveMinScore);

        var memories = await retriever.RetrieveAsync(
            query, topK, EffectiveMinScore, CurrentSessionConversationId(session),
            question: query, runLabel: runLabel, ct: ct);
        return (memories, true);
    }

    /// <summary>
    /// Whether this turn gets automatic retrieval. Never in <see cref="RagMode.ToolsOnly"/>; always in
    /// <see cref="RagMode.WithPrompt"/> (the model has no other way to reach memories). In
    /// <see cref="RagMode.Auto"/>, only on the first user message of a session: later turns can answer
    /// from the conversation so far and call the search tools when they need more. If no search tool
    /// is registered, Auto falls back to retrieving on every turn.
    /// </summary>
    internal bool ShouldAutoRetrieve(ChatSession? session)
    {
        if (EffectiveTopK <= 0) // TODO: this skipped for the first user message of a new conversation. Need to address this.
        {
            logger.LogDebug("Mode={Mode}: skipping automatic retrieval.", _options.Mode);
            return false;
        }

        if (_options.Mode != RagMode.Auto || BuildToolChatOptions() is null)
            return true;

        // The current user message is already in the session when the turn runs.
        var userMessages = session?.Messages.Count(m => m.Role == "user") ?? 0;
        if (userMessages <= 1)
            return true;

        logger.LogDebug(
            "Mode=Auto: skipping automatic retrieval for follow-up message in session {SessionId}; search tools remain available.",
            session!.SessionId);
        return false;
    }

    /// <summary>
    /// Readies the tools for a turn: clears the sources they have accumulated, so a turn reports only
    /// what was retrieved during that turn, tells them which session is current so it is excluded
    /// from their results, tells the search tool the user's question so its retrieval rows can be
    /// correlated with the turn even when the model rewrites the question into a search query, and
    /// tells it the turn's benchmark label so its rows carry the same label as the rest of the turn.
    /// </summary>
    private void PrepareTools(ChatSession? session, string query, string? runLabel)
    {
        var exclude = CurrentSessionConversationId(session);

        if (searchMemoriesTool is not null)
        {
            searchMemoriesTool.ResetSources();
            searchMemoriesTool.ExcludeConversationId = exclude;
            searchMemoriesTool.CurrentQuestion = query;
            searchMemoriesTool.RunLabel = runLabel;
        }

        if (keywordSearchMemoriesTool is not null)
        {
            keywordSearchMemoriesTool.ResetSources();
            keywordSearchMemoriesTool.ExcludeConversationId = exclude;
        }
    }

    /// <summary>
    /// The conversation id the current session has in the memory store once it has been embedded
    /// (ADR-013). Excluded from retrieval, so a resumed session never retrieves itself.
    /// </summary>
    private static string? CurrentSessionConversationId(ChatSession? session) => session?.SessionId.ToString();

    /// <summary>
    /// Logs the benchmark chat row for this turn, when the turn has a run label in effect — the
    /// request's own or the configured one (<see cref="RagOptions.BenchmarkRunLabel"/>): the same
    /// question hash the turn's retrieval rows carry, so a retrieval and its chat can be joined, and
    /// the prompt's token count as the model reported it. No text is logged.
    /// </summary>
    private void LogBenchmarkChat(string query, long? promptTokens, string? runLabel)
    {
        if (runLabel is not { } label)
            return;

        BenchmarkLog.LogChat(logger, label, BenchmarkLog.Hash(query), promptTokens);
    }

    /// <summary>
    /// Merges sources from automatic retrieval with any sources from tool invocations.
    /// De-duplicates by conversation ID, preferring the higher score.
    /// </summary>
    private IReadOnlyList<ChatSource> CollectAllSources(
        IReadOnlyList<VectorSearchResult> autoRetrieved, IReadOnlyDictionary<string, StoredConversation> conversationLookup)
    {
        var sourcesDict = new Dictionary<string, ChatSource>();

        // Auto-retrieved sources.
        foreach (var r in autoRetrieved)
        {
            sourcesDict[r.ConversationId] = ChatSource.From(r, conversationLookup);
        }

        // Tool-retrieved sources (may overlap with auto-retrieved, and with each other).
        IEnumerable<ChatSource> toolSources =
        [
            .. searchMemoriesTool?.Sources ?? [],
            .. keywordSearchMemoriesTool?.Sources ?? [],
        ];

        foreach (var s in toolSources)
        {
            if (!sourcesDict.TryGetValue(s.ConversationId, out var existing) || s.Score > existing.Score)
            {
                sourcesDict[s.ConversationId] = s;
            }
        }

        return [.. sourcesDict.Values.OrderByDescending(s => s.Score)];
    }

    /// <summary>
    /// Appends the diagnostic JSON-format instruction to the first system message in the list.
    /// If no system message is present, adds a new one.
    /// </summary>
    private static void AppendDiagnosticInstruction(List<AIChatMessage> messages)
    {
        var idx = messages.FindIndex(m => m.Role == ChatRole.System);
        if (idx >= 0)
        {
            var existing = messages[idx].Text;
            messages[idx] = new AIChatMessage(ChatRole.System, existing + DiagnosticInstruction);
        }
        else
        {
            messages.Insert(0, new AIChatMessage(ChatRole.System, DiagnosticInstruction));
        }
    }

    /// <summary>
    /// Attempts to deserialize a diagnostic JSON response from the LLM.
    /// Logs the reasoning at Information level and returns the user-facing response text.
    /// On parse failure, logs a warning and returns the raw text as-is.
    /// </summary>
    private string ExtractAndLogDiagnosticResponse(string rawText, string query)
    {
        if (string.IsNullOrWhiteSpace(rawText))
            return rawText;

        // Try a series of increasingly aggressive strategies to find the JSON object.
        // Small models often ignore the "respond as JSON only" instruction and wrap valid
        // JSON in prose, markdown fences, or other text.
        foreach (var candidate in EnumerateJsonCandidates(rawText))
        {
            try
            {
                var doc = JsonSerializer.Deserialize<DiagnosticLlmResponse>(candidate, DiagnosticJsonOptions);
                if (doc is not null && !string.IsNullOrWhiteSpace(doc.Response))
                {
                    logger.LogInformation(
                        "[DIAGNOSTIC] Query: {Query}\n[DIAGNOSTIC] Reasoning: {Reasoning}",
                        query,
                        doc.Reasoning ?? "(none)");
                    return doc.Response;
                }
            }
            catch (JsonException)
            {
                // Try the next candidate.
            }
        }

        logger.LogWarning(
            "[DIAGNOSTIC] Could not extract diagnostic JSON from LLM response. " +
            "The model may not reliably produce structured output — consider using a " +
            "larger model or disabling DiagnosticMode. Returning raw text.\n" +
            "[DIAGNOSTIC] Raw (first 500 chars): {Raw}",
            rawText.Length > 500 ? rawText[..500] : rawText);
        return rawText;
    }

    /// <summary>
    /// Yields candidate JSON strings extracted from the LLM's raw text, from most-likely to least-likely.
    /// </summary>
    internal static IEnumerable<string> EnumerateJsonCandidates(string rawText)
    {
        var trimmed = rawText.Trim();

        // 1. Try the full trimmed text as-is (best case: model followed instructions perfectly).
        yield return trimmed;

        // 2. Strip markdown fences (```json ... ``` or ``` ... ```).
        if (trimmed.StartsWith("```"))
        {
            var stripped = StripMarkdownFences(trimmed);
            if (stripped != trimmed)
                yield return stripped;
        }

        // 3. Find the first '{' and last '}' and try the substring between them.
        //    This handles prose before/after the JSON (e.g. "Here is the response: {...} Hope that helps!").
        var firstBrace = trimmed.IndexOf('{');
        var lastBrace = trimmed.LastIndexOf('}');
        if (firstBrace >= 0 && lastBrace > firstBrace)
        {
            var extracted = trimmed[firstBrace..(lastBrace + 1)];
            if (extracted != trimmed)
                yield return extracted;
        }

        // 4. Try the same brace-extraction after stripping markdown fences,
        //    in case the JSON is inside a fenced block with extra text.
        if (trimmed.StartsWith("```"))
        {
            var stripped = StripMarkdownFences(trimmed);
            var fb = stripped.IndexOf('{');
            var lb = stripped.LastIndexOf('}');
            if (fb >= 0 && lb > fb)
            {
                var extracted = stripped[fb..(lb + 1)];
                yield return extracted;
            }
        }
    }

    /// <summary>
    /// Strips a leading <c>```[lang]</c> line and a trailing <c>```</c> from a markdown-fenced block.
    /// </summary>
    private static string StripMarkdownFences(string text)
    {
        var result = text;
        if (result.StartsWith("```"))
        {
            var firstNewline = result.IndexOf('\n');
            if (firstNewline >= 0)
                result = result[(firstNewline + 1)..];
            if (result.TrimEnd().EndsWith("```"))
                result = result.TrimEnd()[..^3].TrimEnd();
        }
        return result;
    }

    /// <summary>Shape of the LLM's diagnostic JSON response.</summary>
    private sealed record DiagnosticLlmResponse(string? Reasoning, string? Response);

    /// <summary>
    /// Maximum characters of a conversation's record included per memory. The record is the resolved
    /// account of what the conversation concluded, so it is worth its space, but several retained
    /// conversations each contributing an unbounded Markdown document would crowd out the verbatim
    /// excerpts that anchor the citation.
    /// </summary>
    private const int MaxRecordChars = 2_000;

    /// <summary>
    /// Maximum characters of matching-chunk excerpts included per memory.
    /// </summary>
    private const int MaxChunkExcerptChars = 3_000;

    /// <summary>
    /// Appends one retained conversation's body: its record where it has one, plus the excerpts the
    /// query matched.
    /// </summary>
    /// <remarks>
    /// Both, not either (ADR-016): the record gives resolved context but is a generated paraphrase, so
    /// it cannot anchor a citation; the matching excerpts are verbatim but lose what the conversation
    /// settled on. With no chunk information — a conversation chunked whole, or one retrieved by a path
    /// that does not carry chunks — the excerpt falls back to the start of the conversation, which is
    /// what it has always been.
    /// </remarks>
    private static void AppendMemoryBody(
        StringBuilder system, StoredConversation conversation, IReadOnlyList<ConversationChunk>? chunks)
    {
        if (!string.IsNullOrWhiteSpace(conversation.Record))
        {
            system.AppendLine("Record of the conversation:");
            system.AppendLine(conversation.Record.Length > MaxRecordChars
                ? conversation.Record[..MaxRecordChars] + "…"
                : conversation.Record);
        }

        if (conversation.LinearisedMessages.Count == 0)
            return;

        // A whole-conversation chunk carries no location, so there is nothing to excerpt more precisely
        // than the conversation itself.
        var located = chunks?.Where(c => c.Strategy != ChunkingStrategy.WholeConversation).ToList();

        if (located is not { Count: > 0 })
        {
            system.AppendLine("Conversation excerpt:");
            system.AppendLine(conversation.ToExcerpt());
            return;
        }

        var budget = Math.Max(1, MaxChunkExcerptChars / located.Count);

        system.AppendLine("Matching excerpts:");
        foreach (var chunk in located)
        {
            var excerpt = conversation.ToRangeExcerpt(chunk.StartMessageIndex, chunk.EndMessageIndex, budget);
            if (string.IsNullOrWhiteSpace(excerpt))
                continue;

            system.AppendLine($"[messages {chunk.StartMessageIndex + 1}-{chunk.EndMessageIndex + 1}]");
            system.AppendLine(excerpt);
        }
    }

    /// <summary>
    /// Builds the chat message list with a system prompt that frames retrieved conversations
    /// as the assistant's own memory, includes full conversation excerpts from MongoDB,
    /// and inserts session context (rolling summary + recent messages) for multi-turn support.
    /// </summary>
    /// <param name="autoRetrievalRan">
    /// Whether automatic retrieval ran for this query. When it did and found nothing, the prompt
    /// says so. When it did not (<see cref="RagMode.ToolsOnly"/>), the prompt says nothing about
    /// memories, so the model isn't told there are none before it has had a chance to search.
    /// </param>
    /// <param name="matchingChunks">
    /// Per conversation, the chunks that matched the query (plus their neighbours). Supplied, these are
    /// the excerpt the model sees, so it reads the part of the conversation the query actually hit
    /// rather than the opening of it.
    /// </param>
    public static List<AIChatMessage> BuildMessages(
        string query,
        IReadOnlyList<VectorSearchResult> context,
        IReadOnlyDictionary<string, StoredConversation>? fullConversations = null,
        ChatSession? session = null,
        int recentMessageCount = 6,
        UserProfile? userProfile = null,
        string? systemPromptOverride = null,
        bool autoRetrievalRan = true,
        IReadOnlyDictionary<string, IReadOnlyList<ConversationChunk>>? matchingChunks = null)
    {
        var messages = new List<AIChatMessage>();

        // --- System message: identity + memory framing ---
        var system = new StringBuilder();
        system.AppendLine(systemPromptOverride ?? DefaultSystemPrompt);

        // --- User profile context (custom instructions) ---
        if (userProfile is not null &&
            (!string.IsNullOrWhiteSpace(userProfile.UserProfileText) || !string.IsNullOrWhiteSpace(userProfile.UserInstructions)))
        {
            system.AppendLine();
            system.AppendLine("=== USER CONTEXT ===");
            if (!string.IsNullOrWhiteSpace(userProfile.UserProfileText))
            {
                system.AppendLine("About the user:");
                system.AppendLine(userProfile.UserProfileText);
            }
            if (!string.IsNullOrWhiteSpace(userProfile.UserInstructions))
            {
                system.AppendLine("User's preferences for responses:");
                system.AppendLine(userProfile.UserInstructions);
            }
            system.AppendLine("=== END USER CONTEXT ===");
        }

        if (context.Count > 0)
        {
            system.AppendLine();
            system.AppendLine("=== YOUR MEMORIES ===");
            system.AppendLine();

            for (int i = 0; i < context.Count; i++)
            {
                var c = context[i];
                system.AppendLine($"--- Memory {i + 1} ---");

                if (!string.IsNullOrWhiteSpace(c.Title))
                    system.AppendLine($"Topic: {c.Title}");

                if (!string.IsNullOrWhiteSpace(c.Summary))
                    system.AppendLine($"Summary: {c.Summary}");

                var full = fullConversations is not null
                    && fullConversations.TryGetValue(c.ConversationId, out var loaded)
                        ? loaded
                        : null;

                if (full is not null)
                {
                    AppendMemoryBody(
                        system,
                        full,
                        matchingChunks is not null && matchingChunks.TryGetValue(c.ConversationId, out var chunks)
                            ? chunks
                            : null);
                }

                system.AppendLine();
            }

            system.AppendLine("=== END MEMORIES ===");
        }
        else if (autoRetrievalRan)
        {
            system.AppendLine();
            system.AppendLine("No relevant memories were found for this query.");
        }

        messages.Add(new AIChatMessage(ChatRole.System, system.ToString()));

        // --- Rolling summary (medium-term memory) ---
        if (session?.RollingSummary is { Length: > 0 } rollingSummary)
        {
            var summaryBlock = new StringBuilder();
            summaryBlock.AppendLine("=== CONVERSATION SO FAR ===");
            summaryBlock.AppendLine(rollingSummary);
            summaryBlock.AppendLine("=== END CONVERSATION SUMMARY ===");
            messages.Add(new AIChatMessage(ChatRole.System, summaryBlock.ToString()));
        }

        // --- Recent messages (short-term memory) ---
        // Messages already in the session are included as prior turns so the LLM
        // sees the conversation history. The current user query is already in
        // session.Messages at this point, but we exclude it from the history via
        // SkipLast(1) since we add it explicitly as the final user message below.
        if (session is { Messages.Count: > 0 })
        {
            // Only include RECENT messages verbatim — older messages are already
            // compressed into the rolling summary above.  We take the recent window
            // (recentMessageCount) plus the current query, then SkipLast(1) to
            // exclude the current query which is added as the final user message below.
            var recentWindow = recentMessageCount + 1; // +1 for current query
            var historyMessages = session.Messages
                .TakeLast(recentWindow)
                .SkipLast(1);
            foreach (var msg in historyMessages)
            {
                var role = msg.Role switch
                {
                    "user" => ChatRole.User,
                    "assistant" => ChatRole.Assistant,
                    _ => ChatRole.User,
                };
                messages.Add(new AIChatMessage(role, msg.Content));
            }
        }

        // --- User message ---
        messages.Add(new AIChatMessage(ChatRole.User, query));

        return messages;
    }
}
