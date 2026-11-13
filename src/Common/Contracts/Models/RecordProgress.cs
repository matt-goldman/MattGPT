using System.Text.Json.Serialization;

namespace MattGPT.Contracts.Models;

/// <summary>What a <see cref="RecordNote"/> captures. Mirrors the sections of a record.</summary>
/// <remarks>Serialised as a string in JSON, for the same reason as <see cref="ConversationProcessingStatus"/>.</remarks>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum RecordNoteType
{
    /// <summary>The user's goal, background, constraints, requirements or preferences.</summary>
    Context,

    /// <summary>A decision, with its reason and the alternatives rejected.</summary>
    Decision,

    /// <summary>Something proposed, decided or believed earlier that was reversed, dropped or corrected.</summary>
    Change,

    /// <summary>A statement worth keeping: load-bearing, or shown to be wrong.</summary>
    Claim,

    /// <summary>Code, a document, configuration, a command, a plan or an image that was produced.</summary>
    Output,

    /// <summary>An error, dead end or failed attempt, with its cause and fix where found.</summary>
    Problem,

    /// <summary>Something unanswered, unverified or deferred, or a stated next step.</summary>
    Question,

    /// <summary>Where the work stood at the end of the part of the conversation the note was taken from.</summary>
    Outcome,
}

/// <summary>
/// One note taken while reading a long conversation in windows (ADR-017). Notes are append-only;
/// a later note that reverses, corrects or answers an earlier one lists it in <see cref="Supersedes"/>.
/// </summary>
public class RecordNote
{
    /// <summary>Assigned by the code, not the model: <c>N1</c>, <c>N2</c>, … in the order the notes were taken.</summary>
    public string Id { get; set; } = string.Empty;

    public RecordNoteType Type { get; set; }

    /// <summary>The 1-based position in <see cref="StoredConversation.LinearisedMessages"/> the note came from, when the model gave one.</summary>
    public int? Turn { get; set; }

    /// <summary>Ids of earlier notes this one reverses, corrects or answers. Null when none.</summary>
    public List<string>? Supersedes { get; set; }

    public string Text { get; set; } = string.Empty;
}

/// <summary>
/// The saved state of a record being generated window by window (ADR-017). Saved after every
/// window, so generation can continue after a timeout, an out-of-context error or a restart.
/// Cleared when the record is stored.
/// </summary>
public class RecordProgress
{
    /// <summary>Index into <see cref="StoredConversation.LinearisedMessages"/> of the next message to read.</summary>
    public int NextMessageIndex { get; set; }

    /// <summary>Character offset into that message, when a message too long for one window was split.</summary>
    public int NextCharOffset { get; set; }

    /// <summary>
    /// <see cref="StoredConversation.LinearisedMessages"/> count when generation started. A checkpoint
    /// taken against a different message list is discarded rather than resumed at the wrong place.
    /// </summary>
    public int TotalMessages { get; set; }

    /// <summary>Windows read so far.</summary>
    public int WindowsProcessed { get; set; }

    /// <summary>Every note taken so far, in order. Never compacted (only the view of it sent to the model is).</summary>
    public List<RecordNote> Notes { get; set; } = new();

    public DateTimeOffset StartedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>Why the last attempt stopped, or null if it hasn't failed.</summary>
    public string? LastError { get; set; }
}
