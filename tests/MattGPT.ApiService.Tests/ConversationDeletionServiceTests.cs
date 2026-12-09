using MattGPT.ApiService.Services;
using MattGPT.Contracts.Models;
using MattGPT.Contracts.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace MattGPT.ApiService.Tests;

public class ConversationDeletionServiceTests
{
    private sealed class FixedUser(string? userId) : ICurrentUserService
    {
        public string? UserId => userId;
    }

    private sealed record Harness(
        ConversationDeletionService Service,
        FakeConversationRepository Conversations,
        FakeChatSessionRepository Sessions,
        FakeVectorStore VectorStore);

    private static Harness Create(string? userId = "user-1")
    {
        var conversations = new FakeConversationRepository();
        var sessions      = new FakeChatSessionRepository();
        var vectorStore   = new FakeVectorStore();
        var service = new ConversationDeletionService(
            conversations, sessions, vectorStore, new FixedUser(userId),
            NullLogger<ConversationDeletionService>.Instance);
        return new Harness(service, conversations, sessions, vectorStore);
    }

    private static StoredConversation Imported(string id, string? userId = "user-1") => new()
    {
        ConversationId  = id,
        Title           = "Imported",
        UserId          = userId,
    };

    [Fact]
    public async Task ImportedConversation_IsDeletedWithItsVectors()
    {
        var h = Create();
        h.Conversations.Seed([Imported("conv-1"), Imported("conv-2")]);

        var result = await h.Service.DeleteAsync("conv-1");

        Assert.Equal(ConversationDeletionResult.Deleted, result);
        Assert.Null(await h.Conversations.GetByIdAsync("conv-1"));
        Assert.NotNull(await h.Conversations.GetByIdAsync("conv-2"));
        Assert.Equal(["conv-1"], h.VectorStore.Deleted);
    }

    [Fact]
    public async Task ChatSession_IsDeletedWithItsProjectionAndVectors()
    {
        var h = Create();
        var session = new ChatSession { UserId = "user-1", Title = "Chat" };
        await h.Sessions.CreateAsync(session);
        var id = session.SessionId.ToString();
        h.Conversations.Seed([StoredConversation.FromChatSession(session, summary: null)]);

        var result = await h.Service.DeleteAsync(id);

        Assert.Equal(ConversationDeletionResult.Deleted, result);
        Assert.Null(await h.Sessions.GetByIdAsync(session.SessionId));
        Assert.Null(await h.Conversations.GetByIdAsync(id));
        Assert.Equal([id], h.VectorStore.Deleted);
    }

    [Fact]
    public async Task ChatSessionNotYetInMemory_IsDeleted()
    {
        // An active session has no projection yet; deleting it must not depend on one.
        var h = Create();
        var session = new ChatSession { UserId = "user-1" };
        await h.Sessions.CreateAsync(session);

        var result = await h.Service.DeleteAsync(session.SessionId.ToString());

        Assert.Equal(ConversationDeletionResult.Deleted, result);
        Assert.Null(await h.Sessions.GetByIdAsync(session.SessionId));
        Assert.Single(h.VectorStore.Deleted);
    }

    [Fact]
    public async Task UnknownId_IsNotFound_AndTouchesNothing()
    {
        var h = Create();

        var result = await h.Service.DeleteAsync(Guid.NewGuid().ToString());

        Assert.Equal(ConversationDeletionResult.NotFound, result);
        Assert.Empty(h.VectorStore.Deleted);
    }

    [Fact]
    public async Task AnotherUsersConversation_IsNotFound_AndTouchesNothing()
    {
        var h = Create(userId: "user-1");
        h.Conversations.Seed([Imported("conv-1", userId: "user-2")]);

        var result = await h.Service.DeleteAsync("conv-1");

        Assert.Equal(ConversationDeletionResult.NotFound, result);
        Assert.NotNull(await h.Conversations.GetByIdAsync("conv-1"));
        Assert.Empty(h.VectorStore.Deleted);
    }

    [Fact]
    public async Task AnotherUsersSession_IsNotFound_AndTouchesNothing()
    {
        var h = Create(userId: "user-1");
        var session = new ChatSession { UserId = "user-2" };
        await h.Sessions.CreateAsync(session);

        var result = await h.Service.DeleteAsync(session.SessionId.ToString());

        Assert.Equal(ConversationDeletionResult.NotFound, result);
        Assert.NotNull(await h.Sessions.GetByIdAsync(session.SessionId));
        Assert.Empty(h.VectorStore.Deleted);
    }

    [Fact]
    public async Task WithoutAuthentication_UnownedConversationsCanBeDeleted()
    {
        // With auth disabled the current user is null, and so is every stored conversation's owner.
        var h = Create(userId: null);
        h.Conversations.Seed([Imported("conv-1", userId: null)]);

        var result = await h.Service.DeleteAsync("conv-1");

        Assert.Equal(ConversationDeletionResult.Deleted, result);
    }
}
