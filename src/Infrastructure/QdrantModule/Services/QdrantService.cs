using System.Collections.Concurrent;
using MattGPT.Contracts.Models;
using MattGPT.Contracts.Services;
using Microsoft.Extensions.Logging;
using Qdrant.Client;
using Qdrant.Client.Grpc;

namespace MattGPT.QdrantModule.Services;

/// <summary>
/// Qdrant-backed implementation of <see cref="IVectorStore"/>.
/// Stores one point per conversation chunk, keyed by a deterministic UUID derived from the
/// conversation id and the chunk ordinal, in a collection chosen by the vectors' dimension.
/// </summary>
/// <remarks>
/// <para>
/// Qdrant returns raw cosine similarity as the score, so values are directly comparable within this
/// store and not with any other store's scores.
/// </para>
/// <para>
/// A Qdrant collection's vector size is fixed when it is created, so changing to an embedding model
/// with a different dimension cannot reuse the existing collection. Rather than dropping it (which
/// would discard every user's vectors on one misconfigured embed), each dimension gets its own
/// collection: the original <c>conversations</c> collection while its size matches, otherwise
/// <c>conversations_{dimensions}</c>. Upserts and searches go to the collection for their vectors'
/// dimension; deletes remove a conversation from every collection, so a re-embed drains the old one.
/// </para>
/// </remarks>
public class QdrantVectorStore(QdrantClient client, ILogger<QdrantVectorStore> logger) : IVectorStore
{
    /// <summary>The collection used before collections were per dimension, and its naming prefix.</summary>
    private const string LegacyCollectionName = "conversations";

    /// <summary>Resolved (and, once created, existing) collection names keyed by vector dimension.</summary>
    private readonly ConcurrentDictionary<ulong, string> _collections = new();
    private readonly SemaphoreSlim _initLock = new(1, 1);

    /// <inheritdoc/>
    public async Task UpsertAsync(
        StoredConversation conversation, IReadOnlyList<ChunkVector> chunks, CancellationToken ct = default)
    {
        if (chunks.Count == 0)
        {
            await DeleteAsync(conversation.ConversationId, ct);
            return;
        }

        var collection = await EnsureCollectionAsync((ulong)chunks[0].Vector.Length, ct);

        // Replace, not merge: a conversation re-embedded into fewer chunks, under another strategy or
        // with another model must not leave the previous points behind to be matched against — in this
        // collection or in the collection of a previous dimension.
        await DeleteAsync(conversation.ConversationId, ct);

        var points = chunks.Select(c => new PointStruct
        {
            Id = new PointId { Uuid = ChunkPointId.Uuid(conversation.ConversationId, c.Chunk.Ordinal).ToString("D") },
            Vectors = c.Vector,
            Payload =
            {
                ["conversation_id"] = conversation.ConversationId,
                ["title"] = conversation.Title ?? string.Empty,
                ["summary"] = conversation.Summary ?? string.Empty,
                ["create_time"] = conversation.CreateTime ?? 0.0,
                ["update_time"] = conversation.UpdateTime ?? 0.0,
                ["default_model_slug"] = conversation.DefaultModelSlug ?? string.Empty,
                ["gizmo_id"] = conversation.GizmoId ?? string.Empty,
                ["is_archived"] = conversation.IsArchived ?? false,
                ["user_id"] = conversation.UserId ?? string.Empty,
                ["chunk_ordinal"] = c.Chunk.Ordinal,
                ["chunk_count"] = chunks.Count,
                ["chunk_start_message"] = c.Chunk.StartMessageIndex,
                ["chunk_end_message"] = c.Chunk.EndMessageIndex,
                ["chunk_strategy"] = c.Chunk.Strategy.ToString(),
            }
        }).ToList();

        await client.UpsertAsync(collection, points, cancellationToken: ct);

        logger.LogDebug(
            "Upserted conversation {Id} ({Title}) to Qdrant collection '{Collection}' as {Chunks} chunk(s).",
            conversation.ConversationId, conversation.Title, collection, points.Count);
    }

    /// <inheritdoc/>
    public async Task DeleteAsync(string conversationId, CancellationToken ct = default)
    {
        // Every collection, not just the current dimension's: a conversation deleted (or re-embedded)
        // after a model change still has points in the collection of the old dimension.
        foreach (var collection in await ListConversationCollectionsAsync(ct))
            await client.DeleteAsync(collection, ConversationFilter(conversationId), cancellationToken: ct);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<VectorSearchResult>> SearchAsync(
        float[] queryVector, int limit = 5, string? userId = null, CancellationToken ct = default)
    {
        var dimensions = (ulong)queryVector.Length;
        var collection = await FindCollectionAsync(dimensions, ct);

        if (collection is null)
        {
            var existing = await ListConversationCollectionsAsync(ct);
            if (existing.Count > 0)
            {
                // Searching a collection of another size would throw; this is the state right after the
                // embedding model changes, before anything has been re-embedded with it.
                logger.LogWarning(
                    "No Qdrant collection holds {Dims}-dimension vectors, the size the current embedding model "
                    + "produces; existing collection(s): {Collections}. The embedding model has probably changed: "
                    + "re-embed (POST /conversations/reembed) to make conversations searchable with it.",
                    dimensions, string.Join(", ", existing));
            }

            return [];
        }

        Filter? filter = userId is not null
            ? new Filter
            {
                Must =
                {
                    new Condition { Field = new FieldCondition
                    {
                        Key = "user_id",
                        Match = new Match { Text = userId }
                    }}
                }
            }
            : null;

        var results = await client.SearchAsync(
            collection,
            queryVector,
            filter: filter,
            limit: (ulong)limit,
            cancellationToken: ct);

        return [.. results.Select(r => new VectorSearchResult(
            ConversationId: GetPayloadString(r.Payload, "conversation_id") ?? string.Empty,
            Score: r.Score,
            Title: GetPayloadString(r.Payload, "title"),
            Summary: GetPayloadString(r.Payload, "summary"),
            Chunk: ReadChunk(r.Payload)
        ))];
    }

    /// <summary>A filter matching every point of one conversation.</summary>
    private static Filter ConversationFilter(string conversationId) => new()
    {
        Must =
        {
            new Condition { Field = new FieldCondition
            {
                Key = "conversation_id",
                Match = new Match { Keyword = conversationId }
            }}
        }
    };

    /// <summary>
    /// The chunk address stored with a point, or null for a point written before chunking existed
    /// (which is treated as the whole conversation).
    /// </summary>
    private static ChunkHit? ReadChunk(IReadOnlyDictionary<string, Value> payload)
    {
        if (GetPayloadInt(payload, "chunk_ordinal") is not { } ordinal)
            return null;

        var strategy = Enum.TryParse<ChunkingStrategy>(GetPayloadString(payload, "chunk_strategy"), out var parsed)
            ? parsed
            : ChunkingStrategy.WholeConversation;

        return new ChunkHit(
            Ordinal:           (int)ordinal,
            ChunkCount:        (int)(GetPayloadInt(payload, "chunk_count") ?? 1),
            StartMessageIndex: (int)(GetPayloadInt(payload, "chunk_start_message") ?? 0),
            EndMessageIndex:   (int)(GetPayloadInt(payload, "chunk_end_message") ?? -1),
            Strategy:          strategy);
    }

    private static string? GetPayloadString(IReadOnlyDictionary<string, Value> payload, string key)
    {
        return payload.TryGetValue(key, out var value) && value.KindCase == Value.KindOneofCase.StringValue
            ? value.StringValue
            : null;
    }

    private static long? GetPayloadInt(IReadOnlyDictionary<string, Value> payload, string key)
    {
        return payload.TryGetValue(key, out var value) && value.KindCase == Value.KindOneofCase.IntegerValue
            ? value.IntegerValue
            : null;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Summed across every dimension's collection, so it counts stored chunk vectors whichever model
    /// built them; points of an old dimension disappear as their conversations are re-embedded.
    /// </remarks>
    public async Task<ulong?> GetPointCountAsync(CancellationToken ct = default)
    {
        var collections = await ListConversationCollectionsAsync(ct);
        if (collections.Count == 0)
            return null;

        ulong total = 0;
        foreach (var collection in collections)
            total += (await client.GetCollectionInfoAsync(collection, ct)).PointsCount;

        return total;
    }

    /// <summary>The conversation collections that exist, whatever their dimension.</summary>
    private async Task<IReadOnlyList<string>> ListConversationCollectionsAsync(CancellationToken ct)
        => [.. (await client.ListCollectionsAsync(ct))
            .Where(name => name == LegacyCollectionName || name.StartsWith(LegacyCollectionName + "_", StringComparison.Ordinal))];

    /// <summary>The name a collection of <paramref name="dimensions"/> gets when it is created.</summary>
    private static string CollectionNameFor(ulong dimensions) => $"{LegacyCollectionName}_{dimensions}";

    /// <summary>
    /// The existing collection holding vectors of <paramref name="dimensions"/>, or null when there is none:
    /// the legacy collection if its size matches (so stores created before collections were per dimension
    /// keep working without a re-embed), otherwise the dimension's own collection.
    /// </summary>
    private async Task<string?> FindCollectionAsync(ulong dimensions, CancellationToken ct)
    {
        if (_collections.TryGetValue(dimensions, out var known))
            return known;

        if (await client.CollectionExistsAsync(LegacyCollectionName, ct)
            && await GetVectorSizeAsync(LegacyCollectionName, ct) == dimensions)
        {
            return _collections[dimensions] = LegacyCollectionName;
        }

        var name = CollectionNameFor(dimensions);
        return await client.CollectionExistsAsync(name, ct)
            ? _collections[dimensions] = name
            : null;
    }

    /// <summary>
    /// The collection for vectors of <paramref name="dimensions"/>, created if there is none yet.
    /// </summary>
    private async Task<string> EnsureCollectionAsync(ulong dimensions, CancellationToken ct)
    {
        if (_collections.TryGetValue(dimensions, out var known))
            return known;

        await _initLock.WaitAsync(ct);
        try
        {
            if (await FindCollectionAsync(dimensions, ct) is { } existing)
                return existing;

            var name = CollectionNameFor(dimensions);

            await client.CreateCollectionAsync(
                name,
                new VectorParams { Size = dimensions, Distance = Distance.Cosine },
                cancellationToken: ct);

            var others = await ListConversationCollectionsAsync(ct);
            if (others.Any(o => o != name))
            {
                logger.LogWarning(
                    "Created Qdrant collection '{Collection}' for {Dims}-dimension vectors alongside existing "
                    + "collection(s) {Others}: the embedding model has changed dimension. Conversations not yet "
                    + "re-embedded stay in the old collection and are not found by searches with the new model.",
                    name, dimensions, string.Join(", ", others.Where(o => o != name)));
            }
            else
            {
                logger.LogInformation(
                    "Created Qdrant collection '{Collection}' with {Dims} dimensions.", name, dimensions);
            }

            return _collections[dimensions] = name;
        }
        finally
        {
            _initLock.Release();
        }
    }

    /// <summary>The vector size a collection was created with, or null when it has named or no vectors.</summary>
    private async Task<ulong?> GetVectorSizeAsync(string collection, CancellationToken ct)
    {
        var info = await client.GetCollectionInfoAsync(collection, ct);
        return info.Config?.Params?.VectorsConfig?.Params?.Size;
    }
}
