using System.Text;
using System.Text.RegularExpressions;
using MattGPT.Contracts.Models;

namespace MattGPT.ApiService.Services;

/// <summary>Where reading resumes: a message index, and a character offset into it when a message was split.</summary>
internal readonly record struct RecordPosition(int MessageIndex, int CharOffset);

/// <summary>One window of a conversation, rendered as <c>[T&lt;turn&gt;] role: content</c> lines.</summary>
/// <param name="Text">The rendered messages.</param>
/// <param name="Next">Where the following window starts.</param>
/// <param name="FirstTurn">1-based turn of the first message in the window.</param>
/// <param name="LastTurn">1-based turn of the last message in the window.</param>
internal sealed record RecordWindow(string Text, RecordPosition Next, int FirstTurn, int LastTurn);

/// <summary>
/// The pure parts of windowed record generation (ADR-017): the shared record prompt text, splitting
/// a conversation into windows, the note-taking and record-writing prompts, parsing the model's
/// notes, the compacted view of the notes sent to the model, and the record rendered without a
/// model when the notes are too long to write up in one call.
/// </summary>
internal static partial class RecordNotes
{
    // ── Shared record prompt text (single pass and from notes) ─────────────

    internal const string Definition = """
        A record is not a summary. A summary says what a conversation was about; a record replaces reading it. Someone who reads only your record must come away knowing everything of substance: what was established, what was decided and why, what changed along the way, and where things ended up. If they would still need the transcript to find a fact, a value, a reason or a correction, the record is incomplete.
        """;

    internal const string Sections = """
        Use these sections, in this order. Leave out any section that would be empty.

        ## Context
        What the user was trying to achieve and why, and any background, constraints, requirements or preferences they stated.

        ## Outcome
        Where the conversation ended: the final answer, solution, plan or state of the work. If it ended unresolved or was abandoned, say so.

        ## Decisions
        Each decision, with the reasoning behind it, and the alternatives considered with why they were rejected.

        ## Changes of direction
        Anything proposed, decided or believed earlier that was later reversed, dropped or corrected: what it was, what replaced it, and what caused the change.

        ## Key facts and claims
        Statements worth keeping, either because later conclusions depend on them or because they turned out to be wrong. Say who made each one (user or assistant). Mark any that were shown to be false or doubtful, and give the correction.

        ## Outputs
        Code, documents, configuration, commands, plans or images produced: what each is for, what it does, and its final form if it went through revisions. Quote short snippets only where the exact text matters.

        ## Problems and fixes
        Errors, dead ends and failed attempts, with their cause and resolution where found.

        ## Open questions
        Anything left unanswered, unverified or deferred, and any next steps stated.
        """;

    internal const string SpecificityRules = """
        - Be specific. Keep names, numbers, versions, file paths, commands, settings, URLs and error messages exactly as written. "Discussed database options" is useless; "Chose PostgreSQL over MongoDB because the data is relational" is useful.
        - Keep the path as well as the destination: a reversal and its reason matter as much as the decision that replaced it.
        """;

    internal const string LengthRules = """
        - Let the content set the length. A short exchange may need a few lines; a long working session should produce a long record. When unsure whether a detail matters, include it.
        - Do not add a title (one is added for you), a preamble or closing remarks.
        """;

    // ── Note taking ─────────────────────────────────────────────────────────

    /// <summary>Appended to a message cut at the end of a window; the rest starts the next window.</summary>
    internal const string ContinuesSuffix = " [… continues in the next part …]";

    /// <summary>Share of the prompt the notes so far may take; the rest is for the window and instructions.</summary>
    internal const double NotesShare = 0.4;

    /// <summary>Note text is shortened to this in a compacted view.</summary>
    internal const int CompactNoteChars = 200;

    /// <summary>A window is cut off rather than filled with a slice of a long message when less than this share of it is left.</summary>
    private const int FillDivisor = 2;

    private const string NotesFooter = """

        Write notes on the new part above. Do not repeat a note that is already in the notes so far unless something about it has changed.

        Write each note on its own line, in this form:
        [TYPE] T<turn>: note
        When a note reverses, corrects or answers an earlier note, name the earlier note:
        [TYPE] T<turn> (supersedes N<id>): note

        TYPE is one of:
        CONTEXT – the user's goal, background, constraints, requirements or preferences
        DECISION – a decision, with its reasoning and the alternatives rejected and why
        CHANGE – something proposed, decided or believed earlier that was reversed, dropped or corrected: what replaced it and why. Supersede the earlier note.
        CLAIM – a statement that later conclusions depend on, or that proved wrong. Say who made it (user or assistant). When a claim is shown to be wrong, write the correction as a CLAIM that supersedes it.
        OUTPUT – code, a document, configuration, a command, a plan or an image produced: what it is for and what it does. Quote only short snippets where the exact text matters.
        PROBLEM – an error, dead end or failed attempt, with its cause and fix if found
        QUESTION – something asked but not yet answered, unverified or deferred, or a stated next step. When a later part answers it, write the answer as a note that supersedes it.
        OUTCOME – where the work stands at the end of this part. Supersede the previous OUTCOME note.

        Rules:
        - Be specific. Keep names, numbers, versions, file paths, commands, settings, URLs and error messages exactly as written. One point per note, and each note must make sense on its own.
        - Use only what is in the conversation. Do not invent details, guess at motives or fill gaps.
        - A message cut at the edge of this part continues in the next or previous part; note only what this part shows.
        - If this part adds nothing worth noting, write NONE.
        - Write only notes: no headings, preamble or commentary.

        Notes:
        """;

    /// <summary>
    /// Takes the next window of conversational messages from <paramref name="from"/>, filling up to
    /// <paramref name="budget"/> characters. Whole messages are preferred; a message too long for the
    /// space left is split (at whitespace where possible) when the window is empty or at least half of
    /// it is left, so one long paste neither stalls reading nor gets truncated. Returns null when
    /// nothing is left to read.
    /// </summary>
    internal static RecordWindow? NextWindow(IReadOnlyList<StoredMessage> messages, RecordPosition from, int budget)
    {
        var sb = new StringBuilder();
        var firstTurn = 0;
        var lastTurn = 0;
        var offset = from.CharOffset;

        for (var i = from.MessageIndex; i < messages.Count; i++, offset = 0)
        {
            var message = messages[i];
            if (!message.IsConversational)
                continue;

            var content = string.Join(" ", message.Parts);
            if (string.IsNullOrWhiteSpace(content) || offset >= content.Length)
                continue;

            var rest = offset > 0 ? content[offset..] : content;
            var label = offset > 0 ? $"[T{i + 1}, continued] {message.Role}: " : $"[T{i + 1}] {message.Role}: ";
            var remaining = budget - sb.Length;

            if (label.Length + rest.Length + 1 <= remaining)
            {
                sb.Append(label).Append(rest).Append('\n');
                if (firstTurn == 0) firstTurn = i + 1;
                lastTurn = i + 1;
                continue;
            }

            // Doesn't fit. Stop here unless the window is empty or has plenty of room left, in which
            // case fill it with the start of this message and resume part-way through it.
            var available = remaining - label.Length - ContinuesSuffix.Length - 1;
            if (sb.Length > 0 && (remaining < budget / FillDivisor || available <= 0))
                return new RecordWindow(sb.ToString(), new RecordPosition(i, offset), firstTurn, lastTurn);

            var cut = CutPoint(rest, Math.Max(1, available));
            sb.Append(label).Append(rest, 0, cut).Append(ContinuesSuffix).Append('\n');
            if (firstTurn == 0) firstTurn = i + 1;
            lastTurn = i + 1;
            return new RecordWindow(sb.ToString(), new RecordPosition(i, offset + cut), firstTurn, lastTurn);
        }

        return sb.Length == 0
            ? null
            : new RecordWindow(sb.ToString(), new RecordPosition(messages.Count, 0), firstTurn, lastTurn);
    }

    /// <summary>Where to cut <paramref name="text"/> to at most <paramref name="max"/> characters: the last whitespace in the second half, else at the limit.</summary>
    private static int CutPoint(string text, int max)
    {
        if (text.Length <= max)
            return text.Length;

        var space = text.LastIndexOfAny([' ', '\n', '\t'], max - 1, max - max / 2);
        var cut = space > 0 ? space + 1 : max;

        // Never split a surrogate pair.
        if (cut < text.Length && cut > 0 && char.IsHighSurrogate(text[cut - 1]))
            cut--;

        return Math.Max(1, cut);
    }

    /// <summary>The prompt for taking notes on one window.</summary>
    internal static string BuildNotesPrompt(StoredConversation conversation, string notesView, RecordWindow window, int windowNumber)
        => BuildNotesHeader(conversation)
           + "Notes so far, from earlier parts:\n"
           + notesView
           + $"\nPart {windowNumber} of the conversation (turns T{window.FirstTurn}–T{window.LastTurn} of {conversation.LinearisedMessages.Count}):\n"
           + window.Text
           + NotesFooter;

    /// <summary>Length of the note-taking prompt without the notes view and window, for working out the window budget.</summary>
    internal static int NotesPromptOverhead(StoredConversation conversation)
        => BuildNotesHeader(conversation).Length + NotesFooter.Length + 200;

    private static string BuildNotesHeader(StoredConversation conversation)
    {
        var what = conversation.Source == ConversationSource.ChatSession
            ? "a long conversation between a user and an AI assistant"
            : "a long ChatGPT conversation";

        return new StringBuilder()
            .Append("You are reading ").Append(what)
            .AppendLine(" one part at a time, in order, and taking notes from which a detailed record of the whole conversation will be written. The record must let someone act as if they had read the conversation, so the notes must capture everything of substance.")
            .AppendLine()
            .Append("Conversation title: ").AppendLine(conversation.Title ?? "(untitled)")
            .AppendLine()
            .ToString();
    }

    // ── Writing the record from the notes ───────────────────────────────────

    private const string ComposeFooter = $"""

        Write a record of this conversation in Markdown, from the notes above.

        {Definition}

        {Sections}

        Rules:
        {SpecificityRules}
        - Every note must be reflected in the record. A superseded note belongs under "Changes of direction" (or with the answer to its question), never presented as current.
        - Use only what is in the notes. Do not invent details, guess at motives or fill gaps. Do not mention note ids or turn numbers.
        {LengthRules}

        Record:
        """;

    /// <summary>The prompt for writing the record from the complete notes.</summary>
    internal static string BuildComposePrompt(StoredConversation conversation, IReadOnlyList<RecordNote> notes)
    {
        var what = conversation.Source == ConversationSource.ChatSession
            ? "a conversation between a user and an AI assistant"
            : "a ChatGPT conversation";

        return new StringBuilder()
            .Append("You are writing a detailed record of ").Append(what)
            .AppendLine(", so that it never needs to be read again. The conversation was too long to read at once, so it was read in parts, in order, and the notes below were taken. Each note has an id, a type and the turn it came from. A note marked \"superseded by\" was later reversed, corrected or answered by the note named.")
            .AppendLine()
            .Append("Conversation title: ").AppendLine(conversation.Title ?? "(untitled)")
            .AppendLine()
            .AppendLine("Notes:")
            .Append(RenderNotes(notes, notes, maxTextChars: null))
            .Append(ComposeFooter)
            .ToString();
    }

    // ── Notes: rendering, compaction, parsing ───────────────────────────────

    /// <summary>
    /// The notes as shown to the model while taking notes, within <paramref name="budget"/> characters.
    /// In order of preference: every note; only notes not superseded; those with shortened text; the
    /// newest of those that fit. The stored notes are never changed by this.
    /// </summary>
    internal static string NotesView(IReadOnlyList<RecordNote> notes, int budget)
    {
        if (notes.Count == 0)
            return "None yet.\n";

        var full = RenderNotes(notes, notes, maxTextChars: null);
        if (full.Length <= budget)
            return full;

        var superseded = SupersededIds(notes);
        var current = notes.Where(n => !superseded.ContainsKey(n.Id)).ToList();

        const string supersededMarker = "(Notes that were later superseded are not shown.)\n";
        var currentFull = supersededMarker + RenderNotes(current, notes, maxTextChars: null);
        if (currentFull.Length <= budget)
            return currentFull;

        var currentShort = supersededMarker + RenderNotes(current, notes, CompactNoteChars);
        if (currentShort.Length <= budget)
            return currentShort;

        // Keep the newest notes that fit: later parts are most likely to refer to recent notes.
        var lines = current.Select(n => RenderNote(n, notes, CompactNoteChars)).ToList();
        var kept = new List<string>();
        var used = supersededMarker.Length + 60; // room for the omission marker
        for (var i = lines.Count - 1; i >= 0 && used + lines[i].Length <= budget; i--)
        {
            kept.Insert(0, lines[i]);
            used += lines[i].Length;
        }

        return $"({current.Count - kept.Count} earlier notes are not shown.)\n" + supersededMarker + string.Concat(kept);
    }

    /// <summary>Renders <paramref name="notes"/> one per line; supersession is resolved against <paramref name="all"/>.</summary>
    internal static string RenderNotes(IEnumerable<RecordNote> notes, IReadOnlyList<RecordNote> all, int? maxTextChars)
        => string.Concat(notes.Select(n => RenderNote(n, all, maxTextChars)));

    private static string RenderNote(RecordNote note, IReadOnlyList<RecordNote> all, int? maxTextChars)
    {
        var sb = new StringBuilder()
            .Append(note.Id).Append(" [").Append(note.Type.ToString().ToUpperInvariant()).Append(']');
        if (note.Turn is { } turn)
            sb.Append(" T").Append(turn);
        if (note.Supersedes is { Count: > 0 } supersedes)
            sb.Append(" (supersedes ").Append(string.Join(", ", supersedes)).Append(')');
        sb.Append(": ");

        var text = note.Text;
        if (maxTextChars is { } max && text.Length > max)
            text = text[..max].TrimEnd() + "…";
        sb.Append(text);

        var by = all.Where(n => n.Supersedes?.Contains(note.Id) == true).Select(n => n.Id).ToList();
        if (by.Count > 0)
            sb.Append(" (superseded by ").Append(string.Join(", ", by)).Append(')');

        return sb.Append('\n').ToString();
    }

    /// <summary>Superseded note id → the id of the first note that superseded it.</summary>
    private static Dictionary<string, string> SupersededIds(IReadOnlyList<RecordNote> notes)
    {
        var map = new Dictionary<string, string>();
        foreach (var note in notes)
            foreach (var id in note.Supersedes ?? [])
                map.TryAdd(id, note.Id);
        return map;
    }

    /// <summary>A note as the model wrote it, before it is given an id.</summary>
    internal sealed record ParsedNote(RecordNoteType Type, int? Turn, IReadOnlyList<string> Supersedes, string Text);

    [GeneratedRegex(
        @"^\s*(?:[-*•]\s*|\d+[.)]\s*)?(?:N\d+\s*)?\[\s*(?<type>[A-Za-z][A-Za-z _-]*?)\s*\]\s*(?:T\s*(?<turn>\d+)[^\s:(]*)?\s*(?:\((?<rel>[^)]*)\))?\s*[:\-–—]?\s*(?<text>.*?)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NoteLine();

    [GeneratedRegex(@"\bN(\d+)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NoteId();

    /// <summary>
    /// Parses the model's notes, leniently: list markers, an echoed note id and bold are tolerated, and a
    /// line that doesn't start a note continues the one before it (models wrap long notes). Lines before
    /// the first note (a preamble) and headings are ignored.
    /// </summary>
    /// <returns>The notes, and whether the model said there was nothing to note.</returns>
    internal static (List<ParsedNote> Notes, bool SaidNone) ParseNotes(string response)
    {
        var notes = new List<(RecordNoteType Type, int? Turn, List<string> Supersedes, StringBuilder Text)>();
        var saidNone = false;

        foreach (var raw in response.Split('\n'))
        {
            var line = raw.Replace("**", "").TrimEnd();
            if (string.IsNullOrWhiteSpace(line))
                continue;

            var trimmed = line.Trim();
            if (trimmed.Equals("NONE", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("NONE.", StringComparison.OrdinalIgnoreCase))
            {
                saidNone = true;
                continue;
            }

            var match = NoteLine().Match(line);
            if (match.Success && TryParseType(match.Groups["type"].Value, out var type))
            {
                int? turn = int.TryParse(match.Groups["turn"].Value, out var t) ? t : null;
                var supersedes = NoteId().Matches(match.Groups["rel"].Value).Select(m => "N" + m.Groups[1].Value).ToList();
                notes.Add((type, turn, supersedes, new StringBuilder(match.Groups["text"].Value)));
                continue;
            }

            if (notes.Count > 0 && !trimmed.StartsWith('#'))
                notes[^1].Text.Append(notes[^1].Text.Length > 0 ? " " : "").Append(trimmed);
        }

        var parsed = notes
            .Where(n => n.Text.Length > 0)
            .Select(n => new ParsedNote(n.Type, n.Turn, n.Supersedes, n.Text.ToString()))
            .ToList();

        return (parsed, saidNone);
    }

    private static bool TryParseType(string value, out RecordNoteType type)
    {
        RecordNoteType? mapped = value.Trim().ToUpperInvariant().Replace('_', ' ').Replace('-', ' ') switch
        {
            "CONTEXT" or "BACKGROUND" or "CONSTRAINT" or "REQUIREMENT" or "PREFERENCE" or "GOAL" => RecordNoteType.Context,
            "DECISION" => RecordNoteType.Decision,
            "CHANGE" or "REVERSAL" or "CORRECTION" or "REVISION" => RecordNoteType.Change,
            "CLAIM" or "FACT" or "ASSERTION" or "ANSWER" => RecordNoteType.Claim,
            "OUTPUT" or "ARTIFACT" or "ARTEFACT" or "CODE" => RecordNoteType.Output,
            "PROBLEM" or "ERROR" or "ISSUE" or "BUG" => RecordNoteType.Problem,
            "QUESTION" or "OPEN QUESTION" or "OPEN" or "TODO" or "NEXT STEP" => RecordNoteType.Question,
            "OUTCOME" or "STATUS" or "RESULT" => RecordNoteType.Outcome,
            _ => null,
        };

        type = mapped ?? default;
        return mapped is not null;
    }

    /// <summary>
    /// Appends <paramref name="parsed"/> to <paramref name="notes"/>, assigning ids after the last one.
    /// Supersession references to notes that don't exist are dropped.
    /// </summary>
    internal static void Append(List<RecordNote> notes, IEnumerable<ParsedNote> parsed)
    {
        var existing = notes.Select(n => n.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var note in parsed)
        {
            var supersedes = note.Supersedes
                .Where(existing.Contains)
                .Select(id => id.ToUpperInvariant())
                .Distinct()
                .ToList();

            notes.Add(new RecordNote
            {
                Id          = $"N{notes.Count + 1}",
                Type        = note.Type,
                Turn        = note.Turn,
                Supersedes  = supersedes.Count > 0 ? supersedes : null,
                Text        = note.Text,
            });
        }
    }

    // ── Record without a model ──────────────────────────────────────────────

    /// <summary>
    /// The record rendered directly from the notes, grouped into the record's sections, for when the
    /// notes are too long to write up in one call. Less readable than a written record, but loses nothing.
    /// </summary>
    internal static string RenderWithoutModel(IReadOnlyList<RecordNote> notes)
    {
        var superseded = SupersededIds(notes);
        bool Current(RecordNote n) => !superseded.ContainsKey(n.Id);

        var sb = new StringBuilder()
            .AppendLine("_This record was assembled directly from notes taken while reading the conversation in parts, because the notes were too long to write up in one pass._")
            .AppendLine();

        void Section(string heading, IEnumerable<string> items)
        {
            var list = items.ToList();
            if (list.Count == 0)
                return;

            sb.Append("## ").AppendLine(heading);
            foreach (var item in list)
                sb.Append("- ").AppendLine(item);
            sb.AppendLine();
        }

        string Text(RecordNote n) => n.Turn is { } t ? $"{n.Text} (turn {t})" : n.Text;
        IEnumerable<string> Of(RecordNoteType type) => notes.Where(n => n.Type == type && Current(n)).Select(Text);

        Section("Context", Of(RecordNoteType.Context));
        Section("Outcome", notes.Where(n => n.Type == RecordNoteType.Outcome && Current(n)).TakeLast(1).Select(Text));
        Section("Decisions", Of(RecordNoteType.Decision));
        Section("Changes of direction",
            notes.Where(n => n.Type == RecordNoteType.Change).Select(Text)
                .Concat(notes
                    .Where(n => !Current(n) && n.Type is not (RecordNoteType.Question or RecordNoteType.Outcome))
                    .Select(n => $"Earlier: {Text(n)}. Later superseded (see “{notes.First(x => x.Id == superseded[n.Id]).Text}”)")));
        Section("Key facts and claims", Of(RecordNoteType.Claim));
        Section("Outputs", Of(RecordNoteType.Output));
        Section("Problems and fixes", Of(RecordNoteType.Problem));
        Section("Open questions", Of(RecordNoteType.Question));

        return sb.ToString().TrimEnd();
    }
}
