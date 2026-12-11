using System.Text;
using System.Threading.Channels;
using MattGPT.Contracts.Models;
using MattGPT.ApiService.Services;
using MattGPT.Contracts.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace MattGPT.ApiService.Tests;

/// <summary>Stub ICurrentUserService that returns no user (anonymous/unauthenticated).</summary>
internal sealed class NullCurrentUserService : ICurrentUserService
{
    public string? UserId => null;
}

/// <summary>No-op repository used in unit tests that do not require MongoDB.</summary>
internal sealed class FakeConversationRepository : IConversationRepository{
    public List<StoredConversation> Upserted { get; } = new();
    public List<(string Id, string? Summary, ConversationSummaryStatus SummaryStatus, ConversationProcessingStatus? Status)> SummaryUpdates { get; } = new();
    public List<(string Id, string? Record)> RecordUpdates { get; } = new();
    public List<(string Id, ConversationProcessingStatus Status)> StatusUpdates { get; } = new();
    public List<(string Id, ConversationProcessingStatus Status, ChunkingStrategy? Strategy, int? ChunkCount)> EmbeddingStateUpdates { get; } = new();

    private List<StoredConversation> _conversations = new();

    public void Seed(IEnumerable<StoredConversation> conversations)
        => _conversations.AddRange(conversations);

    public Task UpsertAsync(StoredConversation conversation, CancellationToken ct = default)
    {
        Upserted.Add(conversation);
        _conversations.RemoveAll(c => c.ConversationId == conversation.ConversationId);
        _conversations.Add(conversation);
        return Task.CompletedTask;
    }

    public Task<(List<StoredConversation> Items, long Total)> GetPageAsync(int page, int pageSize, string? userId = null, CancellationToken ct = default)
        => Task.FromResult((new List<StoredConversation>(), 0L));

    public Task<List<StoredConversation>> GetByStatusAsync(ConversationProcessingStatus status, int maxCount, CancellationToken ct = default)
    {
        var items = _conversations
            .Where(c => c.ProcessingStatus == status)
            .Take(maxCount)
            .ToList();
        return Task.FromResult(items);
    }

    public Task<List<StoredConversation>> GetByStatusesAsync(IEnumerable<ConversationProcessingStatus> statuses, int maxCount, IReadOnlyCollection<string>? excludeIds = null, CancellationToken ct = default)
    {
        var statusSet = statuses.ToHashSet();
        var exclude = excludeIds is null ? null : new HashSet<string>(excludeIds);
        var items = _conversations
            .Where(c => statusSet.Contains(c.ProcessingStatus) && (exclude is null || !exclude.Contains(c.ConversationId)))
            .Take(maxCount)
            .ToList();
        return Task.FromResult(items);
    }

    public Task UpdateSummaryAsync(
        string conversationId, string? summary, ConversationSummaryStatus summaryStatus,
        ConversationProcessingStatus? status, CancellationToken ct = default)
    {
        SummaryUpdates.Add((conversationId, summary, summaryStatus, status));
        var conv = _conversations.FirstOrDefault(c => c.ConversationId == conversationId);
        if (conv is not null)
        {
            conv.Summary = summary;
            conv.SummaryStatus = summaryStatus;
            if (status is { } st)
                conv.ProcessingStatus = st;
        }
        return Task.CompletedTask;
    }

    public Task UpdateRecordAsync(string conversationId, string? record, CancellationToken ct = default)
    {
        RecordUpdates.Add((conversationId, record));
        var conv = _conversations.FirstOrDefault(c => c.ConversationId == conversationId);
        if (conv is not null)
        {
            conv.Record = record;
            conv.RecordProgress = null;
        }
        return Task.CompletedTask;
    }

    /// <summary>Every checkpoint saved, as a JSON snapshot (the service mutates the live object).</summary>
    public List<(string Id, string? ProgressJson)> RecordProgressUpdates { get; } = new();

    public Task UpdateRecordProgressAsync(string conversationId, RecordProgress? progress, CancellationToken ct = default)
    {
        RecordProgressUpdates.Add((conversationId, progress is null ? null : System.Text.Json.JsonSerializer.Serialize(progress)));
        var conv = _conversations.FirstOrDefault(c => c.ConversationId == conversationId);
        if (conv is not null)
            conv.RecordProgress = progress is null
                ? null
                : System.Text.Json.JsonSerializer.Deserialize<RecordProgress>(System.Text.Json.JsonSerializer.Serialize(progress));
        return Task.CompletedTask;
    }

    public Task<List<StoredConversation>> GetUnsummarisedAsync(
        int maxCount, IReadOnlyCollection<string>? excludeIds = null, CancellationToken ct = default)
    {
        var items = _conversations
            .Where(c => c.Source == ConversationSource.Import
                && c.Summary is null
                && c.SummaryStatus != ConversationSummaryStatus.Skipped
                && (excludeIds is null || !excludeIds.Contains(c.ConversationId)))
            .Take(maxCount)
            .ToList();
        return Task.FromResult(items);
    }

    public Task<long> CountDigestsAwaitingEmbeddingAsync(string? userId = null, CancellationToken ct = default)
        => Task.FromResult((long)_conversations.Count(c =>
            c.ProcessingStatus == ConversationProcessingStatus.Summarised && c.Summary is not null));

    public Task UpdateProcessingStatusAsync(string conversationId, ConversationProcessingStatus status, CancellationToken ct = default)
    {
        StatusUpdates.Add((conversationId, status));
        var conv = _conversations.FirstOrDefault(c => c.ConversationId == conversationId);
        if (conv is not null)
            conv.ProcessingStatus = status;
        return Task.CompletedTask;
    }

    public Task UpdateEmbeddingStateAsync(
        string conversationId, ConversationProcessingStatus status, ChunkingStrategy? strategy, int? chunkCount,
        string? modelId, CancellationToken ct = default)
    {
        StatusUpdates.Add((conversationId, status));
        EmbeddingStateUpdates.Add((conversationId, status, strategy, chunkCount));
        var conv = _conversations.FirstOrDefault(c => c.ConversationId == conversationId);
        if (conv is not null)
        {
            conv.ProcessingStatus = status;
            conv.EmbeddedChunkingStrategy = strategy;
            conv.EmbeddedChunkCount = chunkCount;
            conv.EmbeddedModelId = modelId;
        }
        return Task.CompletedTask;
    }

    public Task<Dictionary<string, long>> GetEmbeddedChunkingStrategyCountsAsync(
        string? userId = null, string unknownKey = "Unknown", CancellationToken ct = default)
        => Task.FromResult(_conversations
            .Where(c => c.ProcessingStatus == ConversationProcessingStatus.Embedded)
            .GroupBy(c => c.EmbeddedChunkingStrategy?.ToString() ?? unknownKey)
            .ToDictionary(g => g.Key, g => (long)g.Count()));

    public Task<long> ResetEmbeddingStateAsync(string? userId = null, CancellationToken ct = default)
    {
        var embedded = _conversations
            .Where(c => c.ProcessingStatus == ConversationProcessingStatus.Embedded)
            .ToList();

        foreach (var conv in embedded)
        {
            conv.ProcessingStatus = conv.Summary is not null
                ? ConversationProcessingStatus.Summarised
                : ConversationProcessingStatus.Imported;
            conv.EmbeddedChunkingStrategy = null;
            conv.EmbeddedChunkCount = null;
            conv.EmbeddedModelId = null;
        }

        return Task.FromResult((long)embedded.Count);
    }

    public Task<List<StoredConversation>> GetByIdsAsync(IEnumerable<string> conversationIds, CancellationToken ct = default)
    {
        var ids = conversationIds.ToHashSet();
        var items = _conversations.Where(c => ids.Contains(c.ConversationId)).ToList();
        return Task.FromResult(items);
    }

    public Task<bool> DeleteAsync(string conversationId, CancellationToken ct = default)
        => Task.FromResult(_conversations.RemoveAll(c => c.ConversationId == conversationId) > 0);

    public Task<StoredConversation?> GetByIdAsync(string conversationId, CancellationToken ct = default)
    {
        var item = _conversations.FirstOrDefault(c => c.ConversationId == conversationId);
        return Task.FromResult(item);
    }

    public Task<Dictionary<ConversationProcessingStatus, long>> GetStatusCountsAsync(string? userId = null, CancellationToken ct = default)
    {
        var counts = _conversations
            .GroupBy(c => c.ProcessingStatus)
            .ToDictionary(g => g.Key, g => (long)g.Count());
        return Task.FromResult(counts);
    }

    public Task<(IReadOnlyList<ConversationDiagnosticRow> Items, long Total)> GetDiagnosticsPageAsync(
        ConversationProcessingStatus? status, int page, int pageSize,
        string? titleContains = null, string? userId = null, CancellationToken ct = default)
    {
        IEnumerable<StoredConversation> q = _conversations;
        if (status is { } s) q = q.Where(c => c.ProcessingStatus == s);
        if (!string.IsNullOrWhiteSpace(titleContains))
            q = q.Where(c => c.Title is not null && c.Title.Contains(titleContains, StringComparison.OrdinalIgnoreCase));

        var ordered = q.OrderByDescending(c => c.UpdateTime).ToList();
        var items = ordered
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(c => new ConversationDiagnosticRow(
                c.ConversationId, c.Title, c.ProcessingStatus,
                !string.IsNullOrWhiteSpace(c.Summary), c.UpdateTime, c.ImportTimestamp))
            .ToList();
        return Task.FromResult<(IReadOnlyList<ConversationDiagnosticRow>, long)>((items, (long)ordered.Count));
    }

    public Task<List<ConversationProject>> GetProjectsAsync(string? userId = null, CancellationToken ct = default)
        => Task.FromResult(new List<ConversationProject>());

    public Task<(List<StoredConversation> Items, long Total)> GetProjectConversationsAsync(
        string templateId, int page, int pageSize, string? userId = null, CancellationToken ct = default)
        => Task.FromResult((new List<StoredConversation>(), 0L));

    public Task<(List<StoredConversation> Items, long Total)> GetNonProjectConversationsAsync(
        int page, int pageSize, string? userId = null, CancellationToken ct = default)
        => Task.FromResult((_conversations.ToList(), (long)_conversations.Count));

    /// <summary>
    /// Stand-in for the backends' full-text search: case-insensitive substring matching on
    /// any query word, ranked by how many words matched. Deliberately cruder than MongoDB or
    /// Postgres (no stemming, no phrase or exclusion syntax) - enough to exercise callers.
    /// </summary>
    public Task<IReadOnlyList<ConversationTextSearchResult>> SearchTextAsync(
        string query, int maxResults, string? userId = null, CancellationToken ct = default)
    {
        var terms = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        var hits = _conversations
            .Select(c => (Conversation: c, Score: (double)terms.Count(
                t => SearchableText(c).Contains(t, StringComparison.OrdinalIgnoreCase))))
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .Take(maxResults)
            .Select(x => new ConversationTextSearchResult(
                x.Conversation.ConversationId,
                x.Score,
                x.Conversation.Title,
                x.Conversation.Summary,
                ConversationTextSnippets.Build(x.Conversation, query),
                x.Conversation.Source))
            .ToList();

        return Task.FromResult<IReadOnlyList<ConversationTextSearchResult>>(hits);
    }

    private static string SearchableText(StoredConversation conversation)
        => string.Join(" ", new[] { conversation.Title, conversation.Summary }
            .Concat(conversation.LinearisedMessages.SelectMany(m => m.Parts)));
}

/// <summary>In-memory user profile repository for unit tests.</summary>
internal sealed class FakeUserProfileRepository : IUserProfileRepository
{
    public UserProfile? Stored { get; private set; }

    public Task<UserProfile?> GetAsync(CancellationToken ct = default)
        => Task.FromResult(Stored);

    public Task UpsertAsync(UserProfile profile, CancellationToken ct = default)
    {
        Stored = profile;
        return Task.CompletedTask;
    }
}

public class ImportJobStoreTests
{
    [Fact]
    public void CreateJob_ReturnsJobWithQueuedStatus()
    {
        var store = new ImportJobStore();

        var job = store.CreateJob();

        Assert.NotNull(job);
        Assert.NotEmpty(job.JobId);
        Assert.Equal(ImportJobStatus.Queued, job.Status);
        Assert.Equal(0, job.ProcessedConversations);
        Assert.Equal(0, job.ErrorCount);
    }

    [Fact]
    public void GetJob_ExistingJob_ReturnsJob()
    {
        var store = new ImportJobStore();
        var job = store.CreateJob();

        var retrieved = store.GetJob(job.JobId);

        Assert.NotNull(retrieved);
        Assert.Equal(job.JobId, retrieved.JobId);
    }

    [Fact]
    public void GetJob_UnknownId_ReturnsNull()
    {
        var store = new ImportJobStore();

        var result = store.GetJob("nonexistent");

        Assert.Null(result);
    }

    [Fact]
    public void CreateJob_MultipleJobs_EachHasUniqueId()
    {
        var store = new ImportJobStore();

        var job1 = store.CreateJob();
        var job2 = store.CreateJob();

        Assert.NotEqual(job1.JobId, job2.JobId);
        Assert.NotNull(store.GetJob(job1.JobId));
        Assert.NotNull(store.GetJob(job2.JobId));
    }
}

public class ImportProcessingServiceTests
{
    /// <summary>Creates a minimal <see cref="IServiceProvider"/> for tests.
    /// Auto-embed will fail harmlessly because EmbeddingService is not registered.</summary>
    private static IServiceProvider EmptyServiceProvider()
        => new ServiceCollection().BuildServiceProvider();

    [Fact]
    public async Task ProcessesJob_UpdatesStatusToComplete()
    {
        // Arrange
        var channel = Channel.CreateBounded<ImportJobRequest>(10);
        var store = new ImportJobStore();
        var parser = new ConversationParser();
        var repository = new FakeConversationRepository();
        var logger = NullLogger<ImportProcessingService>.Instance;
        var service = new ImportProcessingService(channel, store, parser, repository, new FakeUserProfileRepository(), EmptyServiceProvider(), logger);

        var json = """
            [
              {
                "id": "c1", "title": "T1", "current_node": "n1",
                "mapping": {
                  "n1": { "id": "n1", "parent": null, "children": [],
                    "message": { "id": "n1", "author": { "role": "user" }, "content": { "content_type": "text" } }
                  }
                }
              }
            ]
            """;

        // Write JSON to a temp file.
        var tempPath = Path.GetTempFileName();
        await File.WriteAllTextAsync(tempPath, json);

        var job = store.CreateJob();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // Act
        await service.StartAsync(cts.Token);
        await channel.Writer.WriteAsync(new ImportJobRequest(job.JobId, tempPath), cts.Token);

        // Wait until the job reaches a terminal state.
        while (job.Status is ImportJobStatus.Queued or ImportJobStatus.Processing)
        {
            await Task.Delay(50, cts.Token);
        }

        // StopAsync properly awaits ExecuteAsync (including finally blocks)
        // whereas StartAsync returns immediately.
        cts.Cancel();
        try { await service.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { }

        // Assert
        Assert.Equal(ImportJobStatus.Complete, job.Status);
        Assert.Equal(1, job.ProcessedConversations);
        Assert.Equal(0, job.ErrorCount);
        Assert.NotNull(job.CompletedAt);
    }

    [Fact]
    public async Task ProcessesJob_UpsertCalledForEachConversation()
    {
        // Arrange
        var channel = Channel.CreateBounded<ImportJobRequest>(10);
        var store = new ImportJobStore();
        var parser = new ConversationParser();
        var repository = new FakeConversationRepository();
        var logger = NullLogger<ImportProcessingService>.Instance;
        var service = new ImportProcessingService(channel, store, parser, repository, new FakeUserProfileRepository(), EmptyServiceProvider(), logger);

        var json = """
            [
              {
                "id": "c1", "title": "T1", "current_node": "n1",
                "mapping": {
                  "n1": { "id": "n1", "parent": null, "children": [],
                    "message": { "id": "n1", "author": { "role": "user" }, "content": { "content_type": "text" } }
                  }
                }
              },
              {
                "id": "c2", "title": "T2", "current_node": "n2",
                "mapping": {
                  "n2": { "id": "n2", "parent": null, "children": [],
                    "message": { "id": "n2", "author": { "role": "assistant" }, "content": { "content_type": "text" } }
                  }
                }
              }
            ]
            """;

        var tempPath = Path.GetTempFileName();
        await File.WriteAllTextAsync(tempPath, json);

        var job = store.CreateJob();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // Act
        await service.StartAsync(cts.Token);
        await channel.Writer.WriteAsync(new ImportJobRequest(job.JobId, tempPath), cts.Token);

        while (job.Status is ImportJobStatus.Queued or ImportJobStatus.Processing)
        {
            await Task.Delay(50, cts.Token);
        }

        cts.Cancel();
        try { await service.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { }

        // Assert — repository should have received one upsert per conversation.
        Assert.Equal(2, repository.Upserted.Count);
        Assert.Contains(repository.Upserted, c => c.ConversationId == "c1");
        Assert.Contains(repository.Upserted, c => c.ConversationId == "c2");
        Assert.All(repository.Upserted, c => Assert.Equal(ConversationProcessingStatus.Imported, c.ProcessingStatus));
    }

    [Fact]
    public async Task ProcessesJob_InvalidFile_SetsStatusToFailed()
    {
        // Arrange
        var channel = Channel.CreateBounded<ImportJobRequest>(10);
        var store = new ImportJobStore();
        var parser = new ConversationParser();
        var repository = new FakeConversationRepository();
        var logger = NullLogger<ImportProcessingService>.Instance;
        var service = new ImportProcessingService(channel, store, parser, repository, new FakeUserProfileRepository(), EmptyServiceProvider(), logger);

        var tempPath = Path.GetTempFileName();
        await File.WriteAllTextAsync(tempPath, "NOT VALID JSON {{{{");

        var job = store.CreateJob();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // Act
        await service.StartAsync(cts.Token);
        await channel.Writer.WriteAsync(new ImportJobRequest(job.JobId, tempPath), cts.Token);

        while (job.Status is ImportJobStatus.Queued or ImportJobStatus.Processing)
        {
            await Task.Delay(50, cts.Token);
        }

        cts.Cancel();
        try { await service.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { }

        // Assert
        Assert.Equal(ImportJobStatus.Failed, job.Status);
        Assert.NotNull(job.ErrorMessage);
        Assert.NotNull(job.CompletedAt);
    }

    [Fact]
    public async Task ProcessesJob_TempFileDeletedAfterProcessing()
    {
        // Arrange
        var channel = Channel.CreateBounded<ImportJobRequest>(10);
        var store = new ImportJobStore();
        var parser = new ConversationParser();
        var repository = new FakeConversationRepository();
        var logger = NullLogger<ImportProcessingService>.Instance;
        var service = new ImportProcessingService(channel, store, parser, repository, new FakeUserProfileRepository(), EmptyServiceProvider(), logger);

        var tempPath = Path.GetTempFileName();
        await File.WriteAllTextAsync(tempPath, "[]");

        var job = store.CreateJob();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // Act
        await service.StartAsync(cts.Token);
        await channel.Writer.WriteAsync(new ImportJobRequest(job.JobId, tempPath), cts.Token);

        while (job.Status is ImportJobStatus.Queued or ImportJobStatus.Processing)
        {
            await Task.Delay(50, cts.Token);
        }

        cts.Cancel();
        try { await service.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { }

        // Assert
        Assert.False(File.Exists(tempPath), "Temp file should have been deleted after processing.");
    }
}
