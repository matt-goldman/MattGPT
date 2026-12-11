using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MattGPT.Contracts.Models;

/// <summary>
/// A lightweight projection of a conversation's pipeline state, for the diagnostics view.
/// Deliberately excludes message content so it can be built from
/// promoted columns / a field projection without deserializing the whole document.
/// </summary>
public record ConversationDiagnosticRow(
    string ConversationId,
    string? Title,
    ConversationProcessingStatus Status,
    bool HasSummary,
    double? UpdateTime,
    DateTimeOffset? ImportTimestamp,
    ChunkingStrategy? EmbeddedChunkingStrategy = null,
    int? EmbeddedChunkCount = null);

/// <summary>Processing status of a stored conversation.</summary>
/// <remarks>
/// Serialised as a string in JSON. This contract lives on the model — not in any single
/// infrastructure backend — so every System.Text.Json consumer inherits it instead of each
/// repository configuring enum handling independently. It is load-bearing for the Postgres
/// backend: its UPDATE paths write <c>data.processingStatus</c> into the JSONB document as a
/// string via <c>jsonb_set</c>, whereas a plain insert serialises the whole document; without a
/// consistent string representation the reader can deserialize one form but throws on the other,
/// silently dropping rows. Reading also accepts the legacy numeric form, so pre-existing rows
/// remain readable.
/// </remarks>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ConversationProcessingStatus { Imported, Summarised, Embedded, SummaryError, EmbeddingError }

/// <summary>Outcome of the last attempt to generate a conversation's digest (<see cref="StoredConversation.Summary"/>).</summary>
/// <remarks>
/// Tracked separately from <see cref="ConversationProcessingStatus"/>, because a digest can now be
/// generated before or after embedding. A digest failure must not block or undo embedding.
/// </remarks>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ConversationSummaryStatus
{
    /// <summary>No digest has been attempted (or the document predates this field).</summary>
    None,

    /// <summary>A digest was generated.</summary>
    Generated,

    /// <summary>The conversation has no visible content to summarise, so no digest can exist. Not retried.</summary>
    Skipped,

    /// <summary>Digest generation failed. Retried by the bulk summarise run.</summary>
    Failed,
}

/// <summary>Where a stored conversation came from.</summary>
/// <remarks>Serialised as a string in JSON, for the same reason as <see cref="ConversationProcessingStatus"/>.</remarks>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ConversationSource
{
    /// <summary>Imported from a ChatGPT export.</summary>
    Import,

    /// <summary>
    /// A projection of a completed MattGPT <see cref="ChatSession"/>, so the session is retrievable as
    /// memory (ADR-013). Its <see cref="StoredConversation.ConversationId"/> is the session id. The
    /// session pipeline owns it: the bulk summarise and embed runs leave it alone.
    /// </summary>
    ChatSession,
}

/// <summary>A citation stored with a message.</summary>
public class StoredCitation
{
    public int? StartIndex { get; set; }
    public int? EndIndex { get; set; }
    public string? FormatType { get; set; }
    public string? Type { get; set; }
    public string? Name { get; set; }
    public string? Source { get; set; }
    public string? Text { get; set; }
}

/// <summary>A content reference stored with a message.</summary>
public class StoredContentReference
{
    public string? Type { get; set; }
    public string? Name { get; set; }
    public string? MatchedText { get; set; }
    public string? Snippet { get; set; }
    public string? Url { get; set; }
    public string? Source { get; set; }
}

/// <summary>
/// A single message as stored in MongoDB, with parts normalised to strings.
/// </summary>
public class StoredMessage
{
    public string Id { get; set; } = string.Empty;
    public string Role { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public List<string> Parts { get; set; } = new();
    public double? CreateTime { get; set; }

    /// <summary>Programming language for code content type.</summary>
    public string? Language { get; set; }

    /// <summary>Source URL for tether_quote content type.</summary>
    public string? Url { get; set; }

    /// <summary>Source domain for tether_quote content type.</summary>
    public string? Domain { get; set; }

    /// <summary>Source page title for tether_quote content type.</summary>
    public string? SourceTitle { get; set; }

    /// <summary>
    /// Weight/priority from the ChatGPT export. 0.0 indicates system/scaffolding messages;
    /// 1.0 indicates normal visible messages. Null if not present in the export.
    /// </summary>
    public double? Weight { get; set; }

    /// <summary>
    /// Whether this message should be excluded from embedding and summarisation.
    /// Derived from <c>metadata.is_visually_hidden_from_conversation</c> in the export.
    /// </summary>
    public bool IsHidden { get; set; }

    /// <summary>
    /// Who this message was addressed to: <c>"all"</c> for the other party in the conversation, or
    /// a tool name for one half of a tool exchange. Null on documents imported before this field
    /// existed, and on chat-session projections, both of which are treated as <c>"all"</c>.
    /// </summary>
    /// <seealso cref="StoredMessageFilters"/>
    public string? Recipient { get; set; }

    /// <summary>Citations parsed from message metadata. Null if none were present.</summary>
    public List<StoredCitation>? Citations { get; set; }

    /// <summary>Content references parsed from message metadata (hidden type excluded). Null if none were present.</summary>
    public List<StoredContentReference>? ContentReferences { get; set; }

    private const string HiddenContentReferenceType = "hidden";

    public static StoredMessage From(Message message)
    {
        var stored = new StoredMessage
        {
            Id          = message.Id,
            Role        = message.Author.Role,
            ContentType = message.Content.ContentType,
            CreateTime  = message.CreateTime,
            Weight      = message.Weight,
            IsHidden    = message.Metadata?.IsVisuallyHiddenFromConversation == true,
            Recipient   = message.Recipient,
        };

        ExtractContent(message.Content, stored);

        if (message.Metadata?.Citations is { Count: > 0 } citations)
        {
            stored.Citations = citations.Select(c => new StoredCitation
            {
                StartIndex  = c.StartIndex,
                EndIndex    = c.EndIndex,
                FormatType  = c.FormatType,
                Type        = c.Metadata?.Type,
                Name        = c.Metadata?.Title,
                Source      = c.Metadata?.Url,
                Text        = c.Metadata?.Text,
            }).ToList();
        }

        if (message.Metadata?.ContentReferences is { Count: > 0 } refs)
        {
            var nonHidden = refs.Where(r => r.Type != HiddenContentReferenceType).ToList();
            if (nonHidden.Count > 0)
            {
                stored.ContentReferences = nonHidden.Select(r => new StoredContentReference
                {
                    Type        = r.Type,
                    Name        = r.Title,
                    MatchedText = r.MatchedText,
                    Snippet     = r.Snippet,
                    Url         = r.Url,
                    Source      = r.Source,
                }).ToList();
            }
        }

        return stored;
    }

    private static void ExtractContent(Content content, StoredMessage stored)
    {
        switch (content.ContentType)
        {
            case "text":
            case "multimodal_text":
                stored.Parts = ExtractParts(content.Parts);
                break;

            case "code":
                stored.Language = content.Language;
                stored.Parts = !string.IsNullOrEmpty(content.Text) ? [content.Text] : [];
                break;

            case "execution_output":
                stored.Parts = !string.IsNullOrEmpty(content.Text) ? [content.Text] : [];
                break;

            case "tether_quote":
                stored.Url = content.Url;
                stored.Domain = content.Domain;
                stored.SourceTitle = content.Title;
                var quoteParts = new List<string>();
                if (!string.IsNullOrEmpty(content.Text))
                    quoteParts.Add(content.Text);
                var sourceLabel = !string.IsNullOrEmpty(content.Title) ? content.Title : content.Domain;
                if (!string.IsNullOrEmpty(sourceLabel))
                    quoteParts.Add($"[Source: {sourceLabel}]");
                stored.Parts = quoteParts;
                break;

            case "tether_browsing_display":
                var browseParts = new List<string>();
                if (!string.IsNullOrEmpty(content.Result))
                    browseParts.Add(content.Result);
                if (!string.IsNullOrEmpty(content.Summary))
                    browseParts.Add(content.Summary);
                stored.Parts = browseParts;
                break;

            case "thoughts":
                stored.Parts = content.Thoughts?
                    .Where(t => !string.IsNullOrEmpty(t.Content))
                    .Select(t => t.Content!)
                    .ToList() ?? [];
                break;

            case "reasoning_recap":
                stored.Parts = !string.IsNullOrEmpty(content.ReasoningContent)
                    ? [content.ReasoningContent] : [];
                break;

            case "user_editable_context":
                var ctxParts = new List<string>();
                if (!string.IsNullOrEmpty(content.UserProfile))
                    ctxParts.Add($"[User Profile] {content.UserProfile}");
                if (!string.IsNullOrEmpty(content.UserInstructions))
                    ctxParts.Add($"[User Instructions] {content.UserInstructions}");
                stored.Parts = ctxParts;
                break;

            case "system_error":
                var errorParts = new List<string>();
                if (!string.IsNullOrEmpty(content.Name))
                    errorParts.Add($"[Error: {content.Name}]");
                if (!string.IsNullOrEmpty(content.Text))
                    errorParts.Add(content.Text);
                stored.Parts = errorParts;
                break;

            case "citable_code_output":
                stored.Parts = !string.IsNullOrEmpty(content.OutputStr)
                    ? [content.OutputStr] : [];
                break;

            case "computer_output":
                var compParts = new List<string>();
                if (content.State is not null)
                {
                    if (!string.IsNullOrEmpty(content.State.Title))
                        compParts.Add(content.State.Title);
                    if (!string.IsNullOrEmpty(content.State.Url))
                        compParts.Add(content.State.Url);
                }
                stored.Parts = compParts;
                break;

            default:
                stored.Parts = ExtractParts(content.Parts);
                break;
        }
    }

    /// <summary>
    /// Extracts parts from a list of JSON elements, converting strings directly
    /// and formatting known object types (e.g. image_asset_pointer) as human-readable placeholders.
    /// </summary>
    internal static List<string> ExtractParts(List<JsonElement>? parts)
    {
        if (parts is null || parts.Count == 0)
            return [];

        return parts.Select(p =>
        {
            if (p.ValueKind == JsonValueKind.String)
                return p.GetString() ?? string.Empty;

            if (p.ValueKind == JsonValueKind.Object)
                return FormatObjectPart(p);

            return p.GetRawText();
        }).ToList();
    }

    private static string FormatObjectPart(JsonElement element)
    {
        if (element.TryGetProperty("content_type", out var ct) &&
            ct.ValueKind == JsonValueKind.String &&
            ct.GetString() == "image_asset_pointer")
        {
            return FormatImageAssetPointer(element);
        }

        return element.GetRawText();
    }

    internal static string FormatImageAssetPointer(JsonElement element)
    {
        var width = element.TryGetProperty("width", out var w) && w.ValueKind == JsonValueKind.Number
            ? (int?)w.GetInt32() : null;
        var height = element.TryGetProperty("height", out var h) && h.ValueKind == JsonValueKind.Number
            ? (int?)h.GetInt32() : null;
        var isDalle = element.TryGetProperty("dalle", out _);

        var sb = new StringBuilder("[");
        sb.Append(isDalle ? "Image" : "Uploaded image");

        if (width.HasValue && height.HasValue)
        {
            sb.Append(": ").Append(width.Value).Append('×').Append(height.Value);
            if (isDalle)
                sb.Append(", DALL-E generated");
        }
        else if (isDalle)
        {
            sb.Append(": DALL-E generated");
        }

        sb.Append(']');
        return sb.ToString();
    }
}

/// <summary>
/// A parsed ChatGPT conversation stored as a MongoDB document.
/// <c>ConversationId</c> is used as the document <c>_id</c> to guarantee uniqueness.
/// </summary>
public class StoredConversation
{
    /// <summary>The original conversation ID from the ChatGPT export, used as the MongoDB document _id.</summary>
    public string ConversationId { get; set; } = string.Empty;

    public string? Title { get; set; }
    public double? CreateTime { get; set; }
    public double? UpdateTime { get; set; }
    public string? DefaultModelSlug { get; set; }

    /// <summary>Identifies which custom GPT was used (null for standard conversations).</summary>
    public string? GizmoId { get; set; }

    /// <summary>Type of GPT: "gpt" (custom GPT), "snorlax" (project), or null (standard ChatGPT).</summary>
    public string? GizmoType { get; set; }

    /// <summary>Project/template association for the conversation.</summary>
    public string? ConversationTemplateId { get; set; }

    /// <summary>
    /// Whether the user opted out of memory for this conversation.
    /// Conversations with this flag are stored but annotated so downstream consumers can filter them.
    /// </summary>
    public bool? IsDoNotRemember { get; set; }

    /// <summary>Memory scope for this conversation (e.g. "global_enabled", "project_enabled").</summary>
    public string? MemoryScope { get; set; }

    /// <summary>Whether this conversation has been archived.</summary>
    public bool? IsArchived { get; set; }

    /// <summary>Active-thread messages in chronological order, linearised from the message tree.</summary>
    public List<StoredMessage> LinearisedMessages { get; set; } = new();

    /// <summary>UTC timestamp when this document was last imported.</summary>
    public DateTimeOffset ImportTimestamp { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Tracks how far through the RAG pipeline this conversation has been processed.</summary>
    public ConversationProcessingStatus ProcessingStatus { get; set; } = ConversationProcessingStatus.Imported;

    /// <summary>
    /// The search digest: a short (3–6 sentence) LLM summary used as part of the embedding text, for
    /// retrieval. Not a human-readable record of the conversation; see <see cref="Record"/>.
    /// </summary>
    public string? Summary { get; set; }

    /// <summary>Outcome of the last digest attempt.</summary>
    public ConversationSummaryStatus SummaryStatus { get; set; } = ConversationSummaryStatus.None;

    /// <summary>
    /// The conversation record: a human-readable Markdown account of the topics, decisions, reversals
    /// and outputs, generated on demand for export. Never embedded, so generating one never changes
    /// retrieval. When present, it is the input for digest generation.
    /// </summary>
    public string? Record { get; set; }

    /// <summary>
    /// The checkpoint of a record being generated window by window (ADR-017), or null when none is in
    /// progress. Present only while a long conversation's record is being generated or after a run
    /// stopped part-way; storing the record clears it.
    /// </summary>
    public RecordProgress? RecordProgress { get; set; }

    /// <summary>
    /// The chunking strategy this conversation's stored vectors were built under, or <c>null</c> when it
    /// has never been embedded (or was embedded before the strategy was recorded).
    /// </summary>
    /// <remarks>
    /// Makes a corpus embedded under mixed strategies detectable instead of silently inconsistent: the
    /// vectors of two conversations chunked differently are not comparable, and nothing about the vectors
    /// themselves says so. Reported by <c>GET /conversations/diagnostics</c>.
    /// </remarks>
    public ChunkingStrategy? EmbeddedChunkingStrategy { get; set; }

    /// <summary>
    /// How many chunks this conversation was split into when it was last embedded, or <c>null</c> when it
    /// has never been embedded. Zero means it had no embeddable content.
    /// </summary>
    public int? EmbeddedChunkCount { get; set; }

    /// <summary>
    /// The embedding model this conversation's stored vectors were generated with, or <c>null</c> when it
    /// has never been embedded, was embedded before the model was recorded, or the provider did not
    /// report a model.
    /// </summary>
    /// <remarks>
    /// Vectors from different embedding models are not comparable, and nothing about a vector says which
    /// model produced it. Retrieval compares this against the model that embedded the query and logs a
    /// warning on a mismatch (see <c>MemoryRetriever</c>).
    /// </remarks>
    public string? EmbeddedModelId { get; set; }

    /// <summary>
    /// The Identity user ID of the owner, or <c>null</c> for data imported/created without authentication.
    /// Used to scope data to individual users when auth is enabled.
    /// </summary>
    public string? UserId { get; set; }

    /// <summary>Where this conversation came from. Absent (and so <see cref="ConversationSource.Import"/>) on documents stored before chat sessions were projected.</summary>
    public ConversationSource Source { get; set; } = ConversationSource.Import;

    /// <summary>
    /// Projects a chat session into a conversation, so it can be embedded and retrieved exactly like an
    /// import (ADR-013). The projection is marked <see cref="ConversationProcessingStatus.Summarised"/>
    /// because the session pipeline owns its summary. That status keeps the bulk summariser away, even
    /// when <paramref name="summary"/> is null.
    /// </summary>
    /// <param name="session">The session to project.</param>
    /// <param name="summary">The whole-session summary, if one was generated.</param>
    public static StoredConversation FromChatSession(ChatSession session, string? summary) => new()
    {
        ConversationId = session.SessionId.ToString(),
        Title = session.Title,
        CreateTime = session.CreatedAt.ToUnixTimeMilliseconds() / 1000.0,
        UpdateTime = session.UpdatedAt.ToUnixTimeMilliseconds() / 1000.0,
        LinearisedMessages = [.. session.Messages.Select((m, i) => new StoredMessage
        {
            Id          = i.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Role        = m.Role,
            ContentType = "text",
            Parts       = [m.Content],
            CreateTime  = m.Timestamp.ToUnixTimeMilliseconds() / 1000.0,
            Weight      = 1.0,
            Recipient   = StoredMessageFilters.DialogueRecipient,
        })],
        ImportTimestamp = DateTimeOffset.UtcNow,
        ProcessingStatus = ConversationProcessingStatus.Summarised,
        Summary = summary,
        UserId = session.UserId,
        Source = ConversationSource.ChatSession,
    };

    public static StoredConversation From(ParsedConversation conversation, string? userId = null) => new()
    {
        ConversationId = conversation.Id,
        Title = conversation.Title,
        CreateTime = conversation.CreateTime,
        UpdateTime = conversation.UpdateTime,
        DefaultModelSlug = conversation.DefaultModelSlug,
        GizmoId = conversation.GizmoId,
        GizmoType = conversation.GizmoType,
        ConversationTemplateId = conversation.ConversationTemplateId,
        IsDoNotRemember = conversation.IsDoNotRemember,
        MemoryScope = conversation.MemoryScope,
        IsArchived = conversation.IsArchived,
        LinearisedMessages = [.. conversation.Messages.Select(StoredMessage.From)],
        ImportTimestamp = DateTimeOffset.UtcNow,
        ProcessingStatus = ConversationProcessingStatus.Imported,
        UserId = userId,
    };
}
