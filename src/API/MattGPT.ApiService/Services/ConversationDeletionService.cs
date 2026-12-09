using MattGPT.Contracts.Models;
using MattGPT.Contracts.Services;

namespace MattGPT.ApiService.Services;

/// <summary>The outcome of <see cref="ConversationDeletionService.DeleteAsync"/>.</summary>
public enum ConversationDeletionResult
{
    /// <summary>Everything stored under the id was removed.</summary>
    Deleted,

    /// <summary>Nothing under the id belongs to the current user (or nothing exists under it).</summary>
    NotFound,
}

/// <summary>
/// Deletes a conversation from memory: an imported conversation, or a chat session together with its
/// memory projection, and in both cases every vector stored for it.
/// </summary>
/// <remarks>
/// <para>
/// One id covers both kinds. A chat session's projection is a <see cref="StoredConversation"/> whose
/// <see cref="StoredConversation.ConversationId"/> is the session id (ADR-013), and the vectors of either
/// kind are keyed on that same id, so the caller never needs to say which kind it is deleting.
/// </para>
/// <para>
/// Vectors go first. If removing them fails, the documents are still in place, so the conversation stays
/// visible and the delete can be retried. The other order would leave vectors that are still retrieved
/// but that no visible conversation owns any more.
/// </para>
/// </remarks>
public class ConversationDeletionService(
    IConversationRepository conversations,
    IChatSessionRepository sessions,
    IVectorStore vectorStore,
    ICurrentUserService currentUser,
    ILogger<ConversationDeletionService> logger)
{
    /// <summary>
    /// Deletes everything stored under <paramref name="conversationId"/>, provided it belongs to the
    /// current user.
    /// </summary>
    public async Task<ConversationDeletionResult> DeleteAsync(string conversationId, CancellationToken ct = default)
    {
        var userId = currentUser.UserId;

        var conversation = await conversations.GetByIdAsync(conversationId, ct);
        var session = Guid.TryParse(conversationId, out var sessionId)
            ? await sessions.GetByIdAsync(sessionId, ct)
            : null;

        // Another user's conversation is reported as missing rather than forbidden, so ids can't be probed.
        if (conversation is not null && conversation.UserId != userId) return ConversationDeletionResult.NotFound;
        if (session is not null && session.UserId != userId) return ConversationDeletionResult.NotFound;
        if (conversation is null && session is null) return ConversationDeletionResult.NotFound;

        await vectorStore.DeleteAsync(conversationId, ct);

        if (conversation is not null)
            await conversations.DeleteAsync(conversationId, ct);

        if (session is not null)
            await sessions.DeleteAsync(sessionId, ct);

        logger.LogInformation(
            "Deleted {Kind} {ConversationId} and its vectors.",
            session is not null ? "chat session" : "conversation", conversationId);

        return ConversationDeletionResult.Deleted;
    }
}
