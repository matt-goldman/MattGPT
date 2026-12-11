using System.Text.RegularExpressions;
using MattGPT.Contracts.Models;
using MattGPT.Contracts.Services;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;

namespace MattGPT.MongoDBModule.Services;

/// <summary>
/// MongoDB-backed implementation of <see cref="IConversationRepository"/>.
/// Uses <c>ConversationId</c> as the document <c>_id</c> to support idempotent upserts.
/// </summary>
public class ConversationRepository : IConversationRepository
{
    /// <summary>Name of the compound text index backing <see cref="SearchTextAsync"/>.</summary>
    private const string TextIndexName = "conversation_text_idx";

    /// <summary>Projection field holding the per-document relevance rank from a $text query.</summary>
    private const string TextScoreField = "textScore";

    /// <summary>
    /// Excludes chat session projections from browse listings. <c>Ne</c> also matches documents
    /// stored before <see cref="StoredConversation.Source"/> existed, which are all imports.
    /// </summary>
    private static readonly FilterDefinition<StoredConversation> NotChatSession =
        Builders<StoredConversation>.Filter.Ne(x => x.Source, ConversationSource.ChatSession);

    private readonly IMongoCollection<StoredConversation> _collection;
    private readonly ILogger<ConversationRepository> _logger;

    public ConversationRepository(IMongoClient mongoClient, ILogger<ConversationRepository> logger)
    {
        _logger = logger;
        var db = mongoClient.GetDatabase("mattgptdb");
        _collection = db.GetCollection<StoredConversation>("conversations");
        CreateIndexes();
    }

    private void CreateIndexes()
    {
        var keys = Builders<StoredConversation>.IndexKeys;
        _collection.Indexes.CreateMany([
            new CreateIndexModel<StoredConversation>(keys.Ascending(x => x.CreateTime)),
            new CreateIndexModel<StoredConversation>(keys.Descending(x => x.UpdateTime)),
            new CreateIndexModel<StoredConversation>(keys.Ascending(x => x.ProcessingStatus)),
            new CreateIndexModel<StoredConversation>(keys.Ascending(x => x.ConversationTemplateId)),
            new CreateIndexModel<StoredConversation>(keys.Ascending(x => x.GizmoType)),
            new CreateIndexModel<StoredConversation>(keys.Ascending(x => x.UserId)),
        ]);

        CreateTextIndex();
        DropLegacyEmbeddings();
    }

    /// <summary>
    /// One-off migration: unsets the legacy <c>Embedding</c> field. Embeddings used to be written
    /// into the conversation document as well as the vector store; nothing reads them any more.
    /// The field was never indexed. Once every document is clean this matches nothing.
    /// </summary>
    /// <remarks>
    /// Documents that still carry the field also deserialize safely, because the class map ignores
    /// extra elements (see <c>Module.AddMongoDBModule</c>) — this just reclaims the space.
    /// </remarks>
    private void DropLegacyEmbeddings()
    {
        const string legacyField = "Embedding";
        var result = _collection.UpdateMany(
            Builders<StoredConversation>.Filter.Exists(legacyField),
            Builders<StoredConversation>.Update.Unset(legacyField));

        if (result.ModifiedCount > 0)
            _logger.LogInformation("Removed legacy embedding vectors from {Count} conversation documents.", result.ModifiedCount);
    }

    /// <summary>
    /// Creates the text index used for keyword search, weighted so a hit in the title or
    /// summary outranks a passing mention in the message body.
    /// </summary>
    /// <remarks>
    /// Created separately from the other indexes, and failure-tolerant, for two reasons:
    /// a collection may only have ONE text index, so an index left over from a different
    /// field set makes creation fail with IndexOptionsConflict; and this index covers every
    /// message of every conversation, so the initial build on a large collection is the
    /// slowest part of startup. Neither should take the whole repository down - keyword
    /// search degrades to returning nothing while the rest of the app keeps working.
    /// </remarks>
    private void CreateTextIndex()
    {
        try
        {
            _collection.Indexes.CreateOne(new CreateIndexModel<StoredConversation>(
                Builders<StoredConversation>.IndexKeys
                    .Text(x => x.Title)
                    .Text(x => x.Summary)
                    .Text("LinearisedMessages.Parts"),
                new CreateIndexOptions
                {
                    Name = TextIndexName,
                    Weights = new BsonDocument
                    {
                        { "Title", 10 },
                        { "Summary", 5 },
                        { "LinearisedMessages.Parts", 1 },
                    },
                }));
        }
        catch (MongoCommandException ex)
        {
            _logger.LogWarning(ex,
                "Could not create the {IndexName} text index; keyword search will return no results. "
                + "Drop any pre-existing text index on the conversations collection and restart to fix this.",
                TextIndexName);
        }
    }

    /// <inheritdoc/>
    public async Task UpsertAsync(StoredConversation conversation, CancellationToken ct = default)
    {
        var filter = Builders<StoredConversation>.Filter.Eq(x => x.ConversationId, conversation.ConversationId);
        await _collection.ReplaceOneAsync(filter, conversation, new ReplaceOptions { IsUpsert = true }, ct);
    }

    /// <inheritdoc/>
    public async Task<(List<StoredConversation> Items, long Total)> GetPageAsync(
        int page, int pageSize, string? userId = null, CancellationToken ct = default)
    {
        var filter = Builders<StoredConversation>.Filter.And(
            Builders<StoredConversation>.Filter.Eq(x => x.UserId, userId),
            NotChatSession);
        var total = await _collection.CountDocumentsAsync(filter, cancellationToken: ct);
        var items = await _collection
            .Find(filter)
            .SortByDescending(x => x.UpdateTime)
            .Skip((page - 1) * pageSize)
            .Limit(pageSize)
            .ToListAsync(ct);
        return (items, total);
    }

    /// <inheritdoc/>
    public async Task<List<StoredConversation>> GetByStatusAsync(
        ConversationProcessingStatus status, int maxCount, CancellationToken ct = default)
    {
        var filter = Builders<StoredConversation>.Filter.Eq(x => x.ProcessingStatus, status);
        return await _collection
            .Find(filter)
            .Limit(maxCount)
            .ToListAsync(ct);
    }

    /// <inheritdoc/>
    public async Task<List<StoredConversation>> GetByStatusesAsync(
        IEnumerable<ConversationProcessingStatus> statuses, int maxCount, IReadOnlyCollection<string>? excludeIds = null, CancellationToken ct = default)
    {
        var filter = Builders<StoredConversation>.Filter.In(x => x.ProcessingStatus, statuses);
        if (excludeIds is { Count: > 0 })
            filter &= Builders<StoredConversation>.Filter.Nin(x => x.ConversationId, excludeIds);

        return await _collection
            .Find(filter)
            .Limit(maxCount)
            .ToListAsync(ct);
    }

    /// <inheritdoc/>
    public async Task UpdateSummaryAsync(
        string conversationId, string? summary, ConversationSummaryStatus summaryStatus,
        ConversationProcessingStatus? status, CancellationToken ct = default)
    {
        var filter = Builders<StoredConversation>.Filter.Eq(x => x.ConversationId, conversationId);
        var update = Builders<StoredConversation>.Update
            .Set(x => x.Summary, summary)
            .Set(x => x.SummaryStatus, summaryStatus);
        if (status is { } st)
            update = update.Set(x => x.ProcessingStatus, st);
        await _collection.UpdateOneAsync(filter, update, cancellationToken: ct);
    }

    /// <inheritdoc/>
    public async Task UpdateRecordAsync(string conversationId, string? record, CancellationToken ct = default)
    {
        var filter = Builders<StoredConversation>.Filter.Eq(x => x.ConversationId, conversationId);
        var update = Builders<StoredConversation>.Update
            .Set(x => x.Record, record)
            .Set(x => x.RecordProgress, null);
        await _collection.UpdateOneAsync(filter, update, cancellationToken: ct);
    }

    /// <inheritdoc/>
    public async Task UpdateRecordProgressAsync(string conversationId, RecordProgress? progress, CancellationToken ct = default)
    {
        var filter = Builders<StoredConversation>.Filter.Eq(x => x.ConversationId, conversationId);
        var update = Builders<StoredConversation>.Update.Set(x => x.RecordProgress, progress);
        await _collection.UpdateOneAsync(filter, update, cancellationToken: ct);
    }

    /// <inheritdoc/>
    public async Task<List<StoredConversation>> GetUnsummarisedAsync(
        int maxCount, IReadOnlyCollection<string>? excludeIds = null, CancellationToken ct = default)
    {
        // Eq(null) also matches a missing Summary, and Ne(Skipped) a missing SummaryStatus, so
        // documents stored before these fields existed are included.
        var builder = Builders<StoredConversation>.Filter;
        var filter = builder.And(
            NotChatSession,
            builder.Eq(x => x.Summary, null),
            builder.Ne(x => x.SummaryStatus, ConversationSummaryStatus.Skipped));
        if (excludeIds is { Count: > 0 })
            filter &= builder.Nin(x => x.ConversationId, excludeIds);

        return await _collection
            .Find(filter)
            .SortByDescending(x => x.UpdateTime)
            .Limit(maxCount)
            .ToListAsync(ct);
    }

    /// <inheritdoc/>
    public async Task<long> CountDigestsAwaitingEmbeddingAsync(string? userId = null, CancellationToken ct = default)
    {
        var builder = Builders<StoredConversation>.Filter;
        var filter = builder.And(
            builder.Eq(x => x.UserId, userId),
            builder.Eq(x => x.ProcessingStatus, ConversationProcessingStatus.Summarised),
            builder.Ne(x => x.Summary, null));
        return await _collection.CountDocumentsAsync(filter, cancellationToken: ct);
    }

    /// <inheritdoc/>
    public async Task UpdateProcessingStatusAsync(
        string conversationId, ConversationProcessingStatus status, CancellationToken ct = default)
    {
        var filter = Builders<StoredConversation>.Filter.Eq(x => x.ConversationId, conversationId);
        var update = Builders<StoredConversation>.Update
            .Set(x => x.ProcessingStatus, status);
        await _collection.UpdateOneAsync(filter, update, cancellationToken: ct);
    }

    /// <inheritdoc/>
    public async Task UpdateEmbeddingStateAsync(
        string conversationId,
        ConversationProcessingStatus status,
        ChunkingStrategy? strategy,
        int? chunkCount,
        string? modelId,
        CancellationToken ct = default)
    {
        var filter = Builders<StoredConversation>.Filter.Eq(x => x.ConversationId, conversationId);
        var update = Builders<StoredConversation>.Update
            .Set(x => x.ProcessingStatus, status)
            .Set(x => x.EmbeddedChunkingStrategy, strategy)
            .Set(x => x.EmbeddedChunkCount, chunkCount)
            .Set(x => x.EmbeddedModelId, modelId);
        await _collection.UpdateOneAsync(filter, update, cancellationToken: ct);
    }

    /// <inheritdoc/>
    public async Task<Dictionary<string, long>> GetEmbeddedChunkingStrategyCountsAsync(
        string? userId = null, string unknownKey = "Unknown", CancellationToken ct = default)
    {
        var builder = Builders<StoredConversation>.Filter;
        var embedded = builder.And(
            builder.Eq(x => x.ProcessingStatus, ConversationProcessingStatus.Embedded),
            builder.Eq(x => x.UserId, userId));

        var counts = new Dictionary<string, long>();

        foreach (var strategy in Enum.GetValues<ChunkingStrategy>())
        {
            var count = await _collection.CountDocumentsAsync(
                embedded & builder.Eq(x => x.EmbeddedChunkingStrategy, strategy), cancellationToken: ct);
            if (count > 0)
                counts[strategy.ToString()] = count;
        }

        // Embedded before the strategy was recorded: the vectors exist but nothing says what they are
        // comparable with, which is exactly the state the caller needs to see.
        var unknown = await _collection.CountDocumentsAsync(
            embedded & builder.Eq(x => x.EmbeddedChunkingStrategy, null), cancellationToken: ct);
        if (unknown > 0)
            counts[unknownKey] = unknown;

        return counts;
    }

    /// <inheritdoc/>
    public async Task<long> ResetEmbeddingStateAsync(string? userId = null, CancellationToken ct = default)
    {
        var builder = Builders<StoredConversation>.Filter;
        var embedded = builder.And(
            builder.Eq(x => x.ProcessingStatus, ConversationProcessingStatus.Embedded),
            builder.Eq(x => x.UserId, userId));

        // Two updates rather than one, because the status a conversation returns to depends on whether
        // it has a digest: that is what keeps the bulk summariser from redoing work the embed run needs.
        var withDigest = await _collection.UpdateManyAsync(
            embedded & builder.Ne(x => x.Summary, null),
            Builders<StoredConversation>.Update
                .Set(x => x.ProcessingStatus, ConversationProcessingStatus.Summarised)
                .Set(x => x.EmbeddedChunkingStrategy, null)
                .Set(x => x.EmbeddedChunkCount, null)
                .Set(x => x.EmbeddedModelId, null),
            cancellationToken: ct);

        var withoutDigest = await _collection.UpdateManyAsync(
            embedded & builder.Eq(x => x.Summary, null),
            Builders<StoredConversation>.Update
                .Set(x => x.ProcessingStatus, ConversationProcessingStatus.Imported)
                .Set(x => x.EmbeddedChunkingStrategy, null)
                .Set(x => x.EmbeddedChunkCount, null)
                .Set(x => x.EmbeddedModelId, null),
            cancellationToken: ct);

        return withDigest.ModifiedCount + withoutDigest.ModifiedCount;
    }

    /// <inheritdoc/>
    public async Task<bool> DeleteAsync(string conversationId, CancellationToken ct = default)
    {
        var filter = Builders<StoredConversation>.Filter.Eq(x => x.ConversationId, conversationId);
        var result = await _collection.DeleteOneAsync(filter, ct);
        return result.DeletedCount > 0;
    }

    /// <inheritdoc/>
    public async Task<StoredConversation?> GetByIdAsync(string conversationId, CancellationToken ct = default)
    {
        var filter = Builders<StoredConversation>.Filter.Eq(x => x.ConversationId, conversationId);
        return await _collection.Find(filter).FirstOrDefaultAsync(ct);
    }

    /// <inheritdoc/>
    public async Task<List<StoredConversation>> GetByIdsAsync(
        IEnumerable<string> conversationIds, CancellationToken ct = default)
    {
        var filter = Builders<StoredConversation>.Filter.In(x => x.ConversationId, conversationIds);
        return await _collection.Find(filter).ToListAsync(ct);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<ConversationTextSearchResult>> SearchTextAsync(
        string query, int maxResults, string? userId = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query) || maxResults <= 0)
            return [];

        var filter = Builders<StoredConversation>.Filter.And(
            Builders<StoredConversation>.Filter.Text(query),
            Builders<StoredConversation>.Filter.Eq(x => x.UserId, userId));

        // A projection containing only $meta returns the whole document plus the computed
        // score, so the document still deserialises normally once the score is removed.
        var projection = Builders<StoredConversation>.Projection.MetaTextScore(TextScoreField);
        var sort = Builders<StoredConversation>.Sort.MetaTextScore(TextScoreField);

        List<BsonDocument> rows;
        try
        {
            rows = await _collection
                .Find(filter)
                .Project<BsonDocument>(projection)
                .Sort(sort)
                .Limit(maxResults)
                .ToListAsync(ct);
        }
        catch (MongoCommandException ex)
        {
            // Most likely the text index is missing (see CreateTextIndex). Callers treat
            // keyword search as best-effort, so degrade to "no matches" rather than throwing.
            _logger.LogWarning(ex, "Text search failed for query {Query}.", query);
            return [];
        }

        var results = new List<ConversationTextSearchResult>(rows.Count);

        foreach (var row in rows)
        {
            var score = row.TryGetValue(TextScoreField, out var scoreValue) ? scoreValue.ToDouble() : 0d;
            row.Remove(TextScoreField);

            var conversation = BsonSerializer.Deserialize<StoredConversation>(row);

            results.Add(new ConversationTextSearchResult(
                conversation.ConversationId,
                score,
                conversation.Title,
                conversation.Summary,
                ConversationTextSnippets.Build(conversation, query),
                conversation.Source));
        }

        return results;
    }

    /// <inheritdoc/>
    public async Task<Dictionary<ConversationProcessingStatus, long>> GetStatusCountsAsync(string? userId = null, CancellationToken ct = default)
    {
        var counts = new Dictionary<ConversationProcessingStatus, long>();
        foreach (var status in Enum.GetValues<ConversationProcessingStatus>())
        {
            var filter = Builders<StoredConversation>.Filter.And(
                Builders<StoredConversation>.Filter.Eq(x => x.ProcessingStatus, status),
                Builders<StoredConversation>.Filter.Eq(x => x.UserId, userId));
            counts[status] = await _collection.CountDocumentsAsync(filter, cancellationToken: ct);
        }
        return counts;
    }

    /// <inheritdoc/>
    public async Task<(IReadOnlyList<ConversationDiagnosticRow> Items, long Total)> GetDiagnosticsPageAsync(
        ConversationProcessingStatus? status, int page, int pageSize,
        string? titleContains = null, string? userId = null, CancellationToken ct = default)
    {
        if (page < 1) page = 1;
        if (pageSize is < 1 or > 200) pageSize = 20;

        var builder = Builders<StoredConversation>.Filter;
        var filter = builder.Eq(x => x.UserId, userId);
        if (status is { } s)
            filter &= builder.Eq(x => x.ProcessingStatus, s);
        if (!string.IsNullOrWhiteSpace(titleContains))
            filter &= builder.Regex(x => x.Title, new BsonRegularExpression(Regex.Escape(titleContains.Trim()), "i"));

        var total = await _collection.CountDocumentsAsync(filter, cancellationToken: ct);

        // Project only the fields the diagnostic row needs — never the message bodies — so the listing stays cheap over a large collection.
        var projected = await _collection
            .Find(filter)
            .SortByDescending(x => x.UpdateTime)
            .Skip((page - 1) * pageSize)
            .Limit(pageSize)
            .Project(x => new
            {
                x.ConversationId, x.Title, x.ProcessingStatus, x.Summary, x.UpdateTime, x.ImportTimestamp,
                x.EmbeddedChunkingStrategy, x.EmbeddedChunkCount,
            })
            .ToListAsync(ct);

        var items = projected
            .Select(p => new ConversationDiagnosticRow(
                p.ConversationId, p.Title, p.ProcessingStatus,
                !string.IsNullOrWhiteSpace(p.Summary), p.UpdateTime, p.ImportTimestamp,
                p.EmbeddedChunkingStrategy, p.EmbeddedChunkCount))
            .ToList();

        return (items, total);
    }

    /// <inheritdoc/>
    public async Task<List<ConversationProject>> GetProjectsAsync(string? userId = null, CancellationToken ct = default)
    {
        // Aggregate conversations where GizmoType is "snorlax" and ConversationTemplateId is set,
        // grouping by template ID to produce project summaries.
        var filter = Builders<StoredConversation>.Filter.And(
            Builders<StoredConversation>.Filter.Eq(x => x.GizmoType, "snorlax"),
            Builders<StoredConversation>.Filter.Ne(x => x.ConversationTemplateId, null),
            Builders<StoredConversation>.Filter.Eq(x => x.UserId, userId));

        var pipeline = _collection.Aggregate()
            .Match(filter)
            .Group(
                x => x.ConversationTemplateId,
                g => new ConversationProject
                {
                    TemplateId = g.Key!,
                    ConversationCount = g.Count(),
                    MostRecentTitle = g.OrderByDescending(c => c.UpdateTime).First().Title,
                    LatestUpdateTime = g.Max(c => c.UpdateTime),
                    EarliestCreateTime = g.Min(c => c.CreateTime),
                })
            .SortByDescending(p => p.LatestUpdateTime);

        return await pipeline.ToListAsync(ct);
    }

    /// <inheritdoc/>
    public async Task<(List<StoredConversation> Items, long Total)> GetProjectConversationsAsync(
        string templateId, int page, int pageSize, string? userId = null, CancellationToken ct = default)
    {
        var filter = Builders<StoredConversation>.Filter.And(
            Builders<StoredConversation>.Filter.Eq(x => x.GizmoType, "snorlax"),
            Builders<StoredConversation>.Filter.Eq(x => x.ConversationTemplateId, templateId),
            Builders<StoredConversation>.Filter.Eq(x => x.UserId, userId));
        var total = await _collection.CountDocumentsAsync(filter, cancellationToken: ct);
        var items = await _collection
            .Find(filter)
            .SortByDescending(x => x.UpdateTime)
            .Skip((page - 1) * pageSize)
            .Limit(pageSize)
            .ToListAsync(ct);
        return (items, total);
    }

    /// <inheritdoc/>
    public async Task<(List<StoredConversation> Items, long Total)> GetNonProjectConversationsAsync(
        int page, int pageSize, string? userId = null, CancellationToken ct = default)
    {
        // Conversations that don't belong to a project:
        // either GizmoType is not "snorlax" or ConversationTemplateId is null.
        var filter = Builders<StoredConversation>.Filter.And(
            Builders<StoredConversation>.Filter.Or(
                Builders<StoredConversation>.Filter.Ne(x => x.GizmoType, "snorlax"),
                Builders<StoredConversation>.Filter.Eq(x => x.ConversationTemplateId, null)),
            Builders<StoredConversation>.Filter.Eq(x => x.UserId, userId),
            NotChatSession);
        var total = await _collection.CountDocumentsAsync(filter, cancellationToken: ct);
        var items = await _collection
            .Find(filter)
            .SortByDescending(x => x.UpdateTime)
            .Skip((page - 1) * pageSize)
            .Limit(pageSize)
            .ToListAsync(ct);
        return (items, total);
    }
}
