using Microsoft.Extensions.Logging;
using System.Text;
using System.Text.Json;
using MattGPT.Contracts.Models;
using MattGPT.Contracts.Services;
using Npgsql;

namespace MattGPT.PostgresModule.Services;

/// <summary>
/// PostgreSQL-backed implementation of <see cref="IConversationRepository"/>.
/// Stores conversations as JSONB documents in a <c>conversations</c> table, with
/// key scalar fields promoted to indexed columns for efficient querying.
/// </summary>
public class PostgresConversationRepository(NpgsqlDataSource dataSource, ILogger<PostgresConversationRepository> logger)
    : IConversationRepository
{
    private const string TableName = "conversations";

    /// <summary>
    /// The tsvector expression backing keyword search. Built over every string value in the
    /// JSONB document (titles, summaries, and message parts; numeric fields are skipped
    /// because of the <c>["string"]</c> filter). The regconfig cast is what makes the
    /// expression IMMUTABLE, which is what lets it be indexed - keep the query and the index
    /// definition character-for-character identical or Postgres will not use the index.
    /// </summary>
    private const string TextVectorExpression = "jsonb_to_tsvector('english'::regconfig, data, '[\"string\"]')";
    /// <summary>
    /// Excludes chat session projections from browse listings, via the promoted <c>source</c> column.
    /// </summary>
    private const string NotChatSession = "source <> 'ChatSession'";

    private volatile bool _schemaEnsured;
    private readonly SemaphoreSlim _initLock = new(1, 1);

    // The UPDATE paths (UpdateSummaryAsync / UpdateProcessingStatusAsync) write data.processingStatus into
    // the JSONB as a string via jsonb_set, while a plain insert serialises the whole document, so
    // the two must agree on the enum's JSON shape. That contract is enforced on the model —
    // ConversationProcessingStatus carries [JsonStringEnumConverter] — so no converter is needed
    // here. Removing the attribute would silently reintroduce the drop-on-read bug.
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    /// <inheritdoc/>
    public async Task UpsertAsync(StoredConversation conversation, CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct);

        var data = JsonSerializer.Serialize(conversation, SerializerOptions);

        await using var cmd = dataSource.CreateCommand(
            $"""
            INSERT INTO {TableName}
                (conversation_id, processing_status, create_time, update_time,
                 gizmo_type, conversation_template_id, user_id, source, data)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9::jsonb)
            ON CONFLICT (conversation_id) DO UPDATE SET
                processing_status        = EXCLUDED.processing_status,
                create_time              = EXCLUDED.create_time,
                update_time              = EXCLUDED.update_time,
                gizmo_type               = EXCLUDED.gizmo_type,
                conversation_template_id = EXCLUDED.conversation_template_id,
                user_id                  = EXCLUDED.user_id,
                source                   = EXCLUDED.source,
                data                     = EXCLUDED.data
            """);

        cmd.Parameters.AddWithValue(conversation.ConversationId);
        cmd.Parameters.AddWithValue(conversation.ProcessingStatus.ToString());
        cmd.Parameters.AddWithValue((object?)conversation.CreateTime ?? DBNull.Value);
        cmd.Parameters.AddWithValue((object?)conversation.UpdateTime ?? DBNull.Value);
        cmd.Parameters.AddWithValue((object?)conversation.GizmoType ?? DBNull.Value);
        cmd.Parameters.AddWithValue((object?)conversation.ConversationTemplateId ?? DBNull.Value);
        cmd.Parameters.AddWithValue((object?)conversation.UserId ?? DBNull.Value);
        cmd.Parameters.AddWithValue(conversation.Source.ToString());
        cmd.Parameters.AddWithValue(data);

        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <inheritdoc/>
    public async Task<(List<StoredConversation> Items, long Total)> GetPageAsync(
        int page, int pageSize, string? userId = null, CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct);

        await using var countCmd = dataSource.CreateCommand(
            $"SELECT COUNT(*) FROM {TableName} WHERE user_id IS NOT DISTINCT FROM $1 AND {NotChatSession}");
        countCmd.Parameters.AddWithValue((object?)userId ?? DBNull.Value);
        var total = (long)(await countCmd.ExecuteScalarAsync(ct))!;

        await using var cmd = dataSource.CreateCommand(
            $"""
            SELECT data FROM {TableName}
            WHERE user_id IS NOT DISTINCT FROM $1 AND {NotChatSession}
            ORDER BY update_time DESC NULLS LAST
            LIMIT $2 OFFSET $3
            """);
        cmd.Parameters.AddWithValue((object?)userId ?? DBNull.Value);
        cmd.Parameters.AddWithValue(pageSize);
        cmd.Parameters.AddWithValue((page - 1) * pageSize);

        return (await ReadConversationsAsync(cmd, ct), total);
    }

    /// <inheritdoc/>
    public async Task<List<StoredConversation>> GetByStatusAsync(
        ConversationProcessingStatus status, int maxCount, CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct);

        await using var cmd = dataSource.CreateCommand(
            $"""
            SELECT data FROM {TableName}
            WHERE processing_status = $1
            LIMIT $2
            """);
        cmd.Parameters.AddWithValue(status.ToString());
        cmd.Parameters.AddWithValue(maxCount);

        return await ReadConversationsAsync(cmd, ct);
    }

    /// <inheritdoc/>
    public async Task<List<StoredConversation>> GetByStatusesAsync(
        IEnumerable<ConversationProcessingStatus> statuses, int maxCount, IReadOnlyCollection<string>? excludeIds = null, CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct);

        var statusStrings = statuses.Select(s => s.ToString()).ToArray();
        var hasExclusions = excludeIds is { Count: > 0 };

        await using var cmd = dataSource.CreateCommand(
            $"""
            SELECT data FROM {TableName}
            WHERE processing_status = ANY($1)
            {(hasExclusions ? "AND conversation_id != ALL($3)" : string.Empty)}
            LIMIT $2
            """);
        cmd.Parameters.AddWithValue(statusStrings);
        cmd.Parameters.AddWithValue(maxCount);
        if (hasExclusions)
            cmd.Parameters.AddWithValue(excludeIds!.ToArray());

        return await ReadConversationsAsync(cmd, ct);
    }

    /// <inheritdoc/>
    public async Task UpdateSummaryAsync(
        string conversationId, string? summary, ConversationSummaryStatus summaryStatus,
        ConversationProcessingStatus? status, CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct);

        // Merge the changed members into the document; processingStatus only when it changes.
        var patch = new Dictionary<string, object?>
        {
            ["summary"] = summary,
            ["summaryStatus"] = summaryStatus,
        };
        if (status is { } st)
            patch["processingStatus"] = st;

        await using var cmd = dataSource.CreateCommand(
            $"""
            UPDATE {TableName}
            SET processing_status = COALESCE($2, processing_status),
                data = data || $3::jsonb
            WHERE conversation_id = $1
            """);
        cmd.Parameters.AddWithValue(conversationId);
        cmd.Parameters.AddWithValue((object?)status?.ToString() ?? DBNull.Value);
        cmd.Parameters.AddWithValue(JsonSerializer.Serialize(patch, SerializerOptions));

        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <inheritdoc/>
    public async Task UpdateRecordAsync(string conversationId, string? record, CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct);

        await using var cmd = dataSource.CreateCommand(
            $"UPDATE {TableName} SET data = data || $2::jsonb WHERE conversation_id = $1");
        cmd.Parameters.AddWithValue(conversationId);
        cmd.Parameters.AddWithValue(JsonSerializer.Serialize(new { record, recordProgress = (RecordProgress?)null }, SerializerOptions));

        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <inheritdoc/>
    public async Task UpdateRecordProgressAsync(string conversationId, RecordProgress? progress, CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct);

        await using var cmd = dataSource.CreateCommand(
            $"UPDATE {TableName} SET data = data || $2::jsonb WHERE conversation_id = $1");
        cmd.Parameters.AddWithValue(conversationId);
        cmd.Parameters.AddWithValue(JsonSerializer.Serialize(new { recordProgress = progress }, SerializerOptions));

        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <inheritdoc/>
    public async Task<List<StoredConversation>> GetUnsummarisedAsync(
        int maxCount, IReadOnlyCollection<string>? excludeIds = null, CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct);

        var hasExclusions = excludeIds is { Count: > 0 };

        // Documents written before summaryStatus existed have no member; they read as None.
        await using var cmd = dataSource.CreateCommand(
            $"""
            SELECT data FROM {TableName}
            WHERE {NotChatSession}
              AND COALESCE(jsonb_typeof(data->'summary'), 'null') = 'null'
              AND COALESCE(data->>'summaryStatus', 'None') <> 'Skipped'
              {(hasExclusions ? "AND conversation_id <> ALL($2)" : string.Empty)}
            ORDER BY update_time DESC NULLS LAST
            LIMIT $1
            """);
        cmd.Parameters.AddWithValue(maxCount);
        if (hasExclusions)
            cmd.Parameters.AddWithValue(excludeIds!.ToArray());

        return await ReadConversationsAsync(cmd, ct);
    }

    /// <inheritdoc/>
    public async Task<long> CountDigestsAwaitingEmbeddingAsync(string? userId = null, CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct);

        await using var cmd = dataSource.CreateCommand(
            $"""
            SELECT COUNT(*) FROM {TableName}
            WHERE user_id IS NOT DISTINCT FROM $1
              AND processing_status = 'Summarised'
              AND jsonb_typeof(data->'summary') = 'string'
            """);
        cmd.Parameters.AddWithValue((object?)userId ?? DBNull.Value);

        return (long)(await cmd.ExecuteScalarAsync(ct))!;
    }

    /// <inheritdoc/>
    public async Task UpdateProcessingStatusAsync(
        string conversationId, ConversationProcessingStatus status, CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct);

        await using var cmd = dataSource.CreateCommand(
            $$"""
            UPDATE {{TableName}}
            SET processing_status = $2,
                data = jsonb_set(data, '{processingStatus}', $3::jsonb)
            WHERE conversation_id = $1
            """);
        cmd.Parameters.AddWithValue(conversationId);
        cmd.Parameters.AddWithValue(status.ToString());
        cmd.Parameters.AddWithValue(JsonSerializer.Serialize(status.ToString()));

        await cmd.ExecuteNonQueryAsync(ct);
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
        await EnsureSchemaAsync(ct);

        // jsonb_set on each key, like UpdateProcessingStatusAsync: the promoted column and the document
        // must agree, and rewriting the whole document here would lose concurrent writes to it.
        await using var cmd = dataSource.CreateCommand(
            $$"""
            UPDATE {{TableName}}
            SET processing_status = $2,
                data = jsonb_set(
                           jsonb_set(
                               jsonb_set(
                                   jsonb_set(data, '{processingStatus}', $3::jsonb),
                                   '{embeddedChunkingStrategy}', $4::jsonb),
                               '{embeddedChunkCount}', $5::jsonb),
                           '{embeddedModelId}', $6::jsonb)
            WHERE conversation_id = $1
            """);
        cmd.Parameters.AddWithValue(conversationId);
        cmd.Parameters.AddWithValue(status.ToString());
        cmd.Parameters.AddWithValue(JsonSerializer.Serialize(status.ToString()));
        cmd.Parameters.AddWithValue(JsonSerializer.Serialize(strategy?.ToString()));
        cmd.Parameters.AddWithValue(JsonSerializer.Serialize(chunkCount));
        cmd.Parameters.AddWithValue(JsonSerializer.Serialize(modelId));

        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <inheritdoc/>
    public async Task<Dictionary<string, long>> GetEmbeddedChunkingStrategyCountsAsync(
        string? userId = null, string unknownKey = "Unknown", CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct);

        await using var cmd = dataSource.CreateCommand(
            $"""
            SELECT COALESCE(data->>'embeddedChunkingStrategy', $2) AS strategy, COUNT(*)
            FROM {TableName}
            WHERE user_id IS NOT DISTINCT FROM $1
              AND processing_status = 'Embedded'
            GROUP BY 1
            """);
        cmd.Parameters.AddWithValue((object?)userId ?? DBNull.Value);
        cmd.Parameters.AddWithValue(unknownKey);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var counts = new Dictionary<string, long>();

        while (await reader.ReadAsync(ct))
            counts[reader.GetString(0)] = reader.GetInt64(1);

        return counts;
    }

    /// <inheritdoc/>
    public async Task<long> ResetEmbeddingStateAsync(string? userId = null, CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct);

        // The status a conversation returns to depends on whether it has a digest, which is what keeps
        // the bulk summariser from redoing work the embed run needs.
        await using var cmd = dataSource.CreateCommand(
            $$"""
            UPDATE {{TableName}}
            SET processing_status = CASE WHEN jsonb_typeof(data->'summary') = 'string'
                                        THEN 'Summarised' ELSE 'Imported' END,
                data = jsonb_set(
                           jsonb_set(
                               jsonb_set(
                                   jsonb_set(
                                       data,
                                       '{processingStatus}',
                                       CASE WHEN jsonb_typeof(data->'summary') = 'string'
                                            THEN '"Summarised"'::jsonb ELSE '"Imported"'::jsonb END),
                                   '{embeddedChunkingStrategy}', 'null'::jsonb),
                               '{embeddedChunkCount}', 'null'::jsonb),
                           '{embeddedModelId}', 'null'::jsonb)
            WHERE user_id IS NOT DISTINCT FROM $1
              AND processing_status = 'Embedded'
            """);
        cmd.Parameters.AddWithValue((object?)userId ?? DBNull.Value);

        return await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <inheritdoc/>
    public async Task<bool> DeleteAsync(string conversationId, CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct);

        await using var cmd = dataSource.CreateCommand($"DELETE FROM {TableName} WHERE conversation_id = $1");
        cmd.Parameters.AddWithValue(conversationId);

        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    /// <inheritdoc/>
    public async Task<StoredConversation?> GetByIdAsync(string conversationId, CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct);

        await using var cmd = dataSource.CreateCommand(
            $"SELECT data FROM {TableName} WHERE conversation_id = $1");
        cmd.Parameters.AddWithValue(conversationId);

        var rows = await ReadConversationsAsync(cmd, ct);
        return rows.FirstOrDefault();
    }

    /// <inheritdoc/>
    public async Task<List<StoredConversation>> GetByIdsAsync(
        IEnumerable<string> conversationIds, CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct);

        var ids = conversationIds.ToArray();

        await using var cmd = dataSource.CreateCommand(
            $"SELECT data FROM {TableName} WHERE conversation_id = ANY($1)");
        cmd.Parameters.AddWithValue(ids);

        return await ReadConversationsAsync(cmd, ct);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<ConversationTextSearchResult>> SearchTextAsync(
        string query, int maxResults, string? userId = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query) || maxResults <= 0)
            return [];

        await EnsureSchemaAsync(ct);

        // websearch_to_tsquery accepts the syntax users already know from search engines:
        // bare words (all required), "quoted phrases", -exclusions, and OR. Unlike to_tsquery
        // it never errors on malformed input, so LLM-authored queries are safe to pass through.
        await using var cmd = dataSource.CreateCommand(
            $"""
            SELECT data, ts_rank_cd({TextVectorExpression}, q)::double precision AS rank
            FROM {TableName}, websearch_to_tsquery('english', $1) AS q
            WHERE user_id IS NOT DISTINCT FROM $2
              AND {TextVectorExpression} @@ q
            ORDER BY rank DESC
            LIMIT $3
            """);
        cmd.Parameters.AddWithValue(query);
        cmd.Parameters.AddWithValue((object?)userId ?? DBNull.Value);
        cmd.Parameters.AddWithValue(maxResults);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var results = new List<ConversationTextSearchResult>();

        while (await reader.ReadAsync(ct))
        {
            var conversation = JsonSerializer.Deserialize<StoredConversation>(reader.GetString(0), SerializerOptions);
            if (conversation is null) continue;

            results.Add(new ConversationTextSearchResult(
                conversation.ConversationId,
                reader.GetDouble(1),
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
        await EnsureSchemaAsync(ct);

        await using var cmd = dataSource.CreateCommand(
            $"SELECT processing_status, COUNT(*) FROM {TableName} WHERE user_id IS NOT DISTINCT FROM $1 GROUP BY processing_status");
        cmd.Parameters.AddWithValue((object?)userId ?? DBNull.Value);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var counts = new Dictionary<ConversationProcessingStatus, long>();

        while (await reader.ReadAsync(ct))
        {
            if (Enum.TryParse<ConversationProcessingStatus>(reader.GetString(0), out var status))
                counts[status] = reader.GetInt64(1);
        }

        // Ensure all statuses are present.
        foreach (var status in Enum.GetValues<ConversationProcessingStatus>())
            counts.TryAdd(status, 0);

        return counts;
    }

    /// <inheritdoc/>
    public async Task<(IReadOnlyList<ConversationDiagnosticRow> Items, long Total)> GetDiagnosticsPageAsync(
        ConversationProcessingStatus? status, int page, int pageSize,
        string? titleContains = null, string? userId = null, CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct);

        if (page < 1) page = 1;
        if (pageSize is < 1 or > 200) pageSize = 20;

        // Build the filter once (with positional params in add-order) so the count and page agree.
        var filter = new StringBuilder("WHERE user_id IS NOT DISTINCT FROM $1");
        var args = new List<object> { (object?)userId ?? DBNull.Value };

        if (status is { } s)
        {
            args.Add(s.ToString());
            filter.Append($" AND processing_status = ${args.Count}");
        }
        if (!string.IsNullOrWhiteSpace(titleContains))
        {
            args.Add($"%{titleContains.Trim()}%");
            filter.Append($" AND data->>'title' ILIKE ${args.Count}");
        }

        await using var countCmd = dataSource.CreateCommand($"SELECT COUNT(*) FROM {TableName} {filter}");
        foreach (var a in args) countCmd.Parameters.AddWithValue(a);
        var total = (long)(await countCmd.ExecuteScalarAsync(ct))!;

        // Project from promoted columns + JSONB field access only — never a full document
        // deserialize — so a document that fails to deserialize still shows up here.
        await using var cmd = dataSource.CreateCommand(
            $"""
            SELECT conversation_id,
                   data->>'title',
                   processing_status,
                   COALESCE(jsonb_typeof(data->'summary') = 'string', false),
                   update_time,
                   data->>'importTimestamp',
                   data->>'embeddedChunkingStrategy',
                   data->>'embeddedChunkCount'
            FROM {TableName}
            {filter}
            ORDER BY update_time DESC NULLS LAST
            LIMIT ${args.Count + 1} OFFSET ${args.Count + 2}
            """);
        foreach (var a in args) cmd.Parameters.AddWithValue(a);
        cmd.Parameters.AddWithValue(pageSize);
        cmd.Parameters.AddWithValue((page - 1) * pageSize);

        var items = new List<ConversationDiagnosticRow>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var statusText = reader.GetString(2);
            var parsedStatus = Enum.TryParse<ConversationProcessingStatus>(statusText, out var st)
                ? st
                : ConversationProcessingStatus.Imported;

            DateTimeOffset? importTs = null;
            if (!reader.IsDBNull(5) && DateTimeOffset.TryParse(reader.GetString(5), out var ts))
                importTs = ts;

            ChunkingStrategy? strategy = !reader.IsDBNull(6)
                && Enum.TryParse<ChunkingStrategy>(reader.GetString(6), out var parsedStrategy)
                    ? parsedStrategy
                    : null;

            int? chunkCount = !reader.IsDBNull(7) && int.TryParse(reader.GetString(7), out var parsedCount)
                ? parsedCount
                : null;

            items.Add(new ConversationDiagnosticRow(
                reader.GetString(0),
                reader.IsDBNull(1) ? null : reader.GetString(1),
                parsedStatus,
                !reader.IsDBNull(3) && reader.GetBoolean(3),
                reader.IsDBNull(4) ? null : reader.GetDouble(4),
                importTs,
                strategy,
                chunkCount));
        }

        return (items, total);
    }

    /// <inheritdoc/>
    public async Task<List<ConversationProject>> GetProjectsAsync(string? userId = null, CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct);

        // Single query using DISTINCT ON to get both the aggregate stats and the most recent
        // title in one pass, avoiding an N+1 round trip per project.
        await using var cmd = dataSource.CreateCommand(
            $"""
            SELECT
                agg.conversation_template_id,
                agg.conversation_count,
                agg.latest_update_time,
                agg.earliest_create_time,
                recent.title
            FROM (
                SELECT
                    conversation_template_id,
                    COUNT(*)    AS conversation_count,
                    MAX(update_time) AS latest_update_time,
                    MIN(create_time) AS earliest_create_time
                FROM {TableName}
                WHERE gizmo_type = 'snorlax'
                  AND conversation_template_id IS NOT NULL
                  AND user_id IS NOT DISTINCT FROM $1
                GROUP BY conversation_template_id
            ) agg
            JOIN LATERAL (
                SELECT data->>'title' AS title
                FROM {TableName}
                WHERE gizmo_type = 'snorlax'
                  AND conversation_template_id = agg.conversation_template_id
                  AND user_id IS NOT DISTINCT FROM $1
                ORDER BY update_time DESC NULLS LAST
                LIMIT 1
            ) recent ON true
            ORDER BY agg.latest_update_time DESC NULLS LAST
            """);
        cmd.Parameters.AddWithValue((object?)userId ?? DBNull.Value);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var projects = new List<ConversationProject>();

        while (await reader.ReadAsync(ct))
        {
            projects.Add(new ConversationProject
            {
                TemplateId = reader.GetString(0),
                ConversationCount = (int)reader.GetInt64(1),
                LatestUpdateTime = reader.IsDBNull(2) ? null : reader.GetDouble(2),
                EarliestCreateTime = reader.IsDBNull(3) ? null : reader.GetDouble(3),
                MostRecentTitle = reader.IsDBNull(4) ? null : reader.GetString(4),
            });
        }

        return projects;
    }

    /// <inheritdoc/>
    public async Task<(List<StoredConversation> Items, long Total)> GetProjectConversationsAsync(
        string templateId, int page, int pageSize, string? userId = null, CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct);

        await using var countCmd = dataSource.CreateCommand(
            $"""
            SELECT COUNT(*) FROM {TableName}
            WHERE gizmo_type = 'snorlax' AND conversation_template_id = $1
              AND user_id IS NOT DISTINCT FROM $2
            """);
        countCmd.Parameters.AddWithValue(templateId);
        countCmd.Parameters.AddWithValue((object?)userId ?? DBNull.Value);
        var total = (long)(await countCmd.ExecuteScalarAsync(ct))!;

        await using var cmd = dataSource.CreateCommand(
            $"""
            SELECT data FROM {TableName}
            WHERE gizmo_type = 'snorlax' AND conversation_template_id = $1
              AND user_id IS NOT DISTINCT FROM $2
            ORDER BY update_time DESC NULLS LAST
            LIMIT $3 OFFSET $4
            """);
        cmd.Parameters.AddWithValue(templateId);
        cmd.Parameters.AddWithValue((object?)userId ?? DBNull.Value);
        cmd.Parameters.AddWithValue(pageSize);
        cmd.Parameters.AddWithValue((page - 1) * pageSize);

        return (await ReadConversationsAsync(cmd, ct), total);
    }

    /// <inheritdoc/>
    public async Task<(List<StoredConversation> Items, long Total)> GetNonProjectConversationsAsync(
        int page, int pageSize, string? userId = null, CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct);

        await using var countCmd = dataSource.CreateCommand(
            $"""
            SELECT COUNT(*) FROM {TableName}
            WHERE (gizmo_type IS DISTINCT FROM 'snorlax'
               OR conversation_template_id IS NULL)
              AND user_id IS NOT DISTINCT FROM $1
              AND {NotChatSession}
            """);
        countCmd.Parameters.AddWithValue((object?)userId ?? DBNull.Value);
        var total = (long)(await countCmd.ExecuteScalarAsync(ct))!;

        await using var cmd = dataSource.CreateCommand(
            $"""
            SELECT data FROM {TableName}
            WHERE (gizmo_type IS DISTINCT FROM 'snorlax'
               OR conversation_template_id IS NULL)
              AND user_id IS NOT DISTINCT FROM $1
              AND {NotChatSession}
            ORDER BY update_time DESC NULLS LAST
            LIMIT $2 OFFSET $3
            """);
        cmd.Parameters.AddWithValue((object?)userId ?? DBNull.Value);
        cmd.Parameters.AddWithValue(pageSize);
        cmd.Parameters.AddWithValue((page - 1) * pageSize);

        return (await ReadConversationsAsync(cmd, ct), total);
    }

    private async Task<List<StoredConversation>> ReadConversationsAsync(
        NpgsqlCommand cmd, CancellationToken ct)
    {
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var results = new List<StoredConversation>();

        while (await reader.ReadAsync(ct))
        {
            // Hoisted out of the try so the catch blocks can recover the conversation id from the
            // raw document for diagnostics. Stored data is always valid JSON (Postgres validates
            // the ::jsonb cast on insert), so a failure here is model drift — the document no
            // longer matches StoredConversation — not a corrupt row.
            var json = reader.GetString(0);
            try
            {
                var conv = JsonSerializer.Deserialize<StoredConversation>(json, SerializerOptions);
                if (conv is null) continue;

                results.Add(conv);
            }
            catch (JsonException ex)
            {
                // ex.Path pinpoints the exact JSON member that failed (e.g.
                // "$.linearisedMessages[3].weight") — the fastest route to the root cause.
                logger.LogError(ex, "Skipping conversation {ConversationId}: stored document could not be " +
                    "deserialized into StoredConversation at JSON path {JsonPath}. {Message}",
                    TryReadConversationId(json), ex.Path ?? "(unknown)", ex.Message);
            }
            catch (Exception e)
            {
                logger.LogError(e, "Unexpected error reading conversation {ConversationId}. {Message}",
                    TryReadConversationId(json), e.Message);
            }
        }

        return results;
    }

    /// <summary>
    /// Best-effort extraction of the conversation id from a raw JSONB document, used for
    /// diagnostics when the document cannot be deserialized into <see cref="StoredConversation"/>.
    /// Returns <c>"(unknown)"</c> if the id cannot be read.
    /// </summary>
    private static string TryReadConversationId(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("conversationId", out var id) &&
                id.ValueKind == JsonValueKind.String)
            {
                return id.GetString() ?? "(unknown)";
            }
        }
        catch
        {
            // Fall through — diagnostics only; never throw from the read path.
        }

        return "(unknown)";
    }

    /// <summary>
    /// One-off migration: removes the legacy <c>embedding</c> member from stored documents.
    /// Embeddings used to be written into the conversation document as well as the vector store;
    /// nothing reads them any more, but they bloat every row (TOAST) and every full-document read.
    /// The <c>?</c> test is a no-op scan once all rows are clean. It was never indexed: the
    /// full-text index only covers string values.
    /// </summary>
    private async Task DropLegacyEmbeddingsAsync(CancellationToken ct)
    {
        await using var cmd = dataSource.CreateCommand(
            $"UPDATE {TableName} SET data = data - 'embedding' WHERE data ? 'embedding'");
        var updated = await cmd.ExecuteNonQueryAsync(ct);

        if (updated > 0)
            logger.LogInformation("Removed legacy embedding vectors from {Count} conversation documents.", updated);
    }

    private async Task EnsureSchemaAsync(CancellationToken ct)
    {
        if (_schemaEnsured) return;

        await _initLock.WaitAsync(ct);
        try
        {
            if (_schemaEnsured) return;

            await using var cmd = dataSource.CreateCommand(
                $"""
                CREATE TABLE IF NOT EXISTS {TableName} (
                    conversation_id          TEXT PRIMARY KEY,
                    processing_status        TEXT NOT NULL DEFAULT 'Imported',
                    create_time              DOUBLE PRECISION,
                    update_time              DOUBLE PRECISION,
                    gizmo_type               TEXT,
                    conversation_template_id TEXT,
                    user_id                  TEXT,
                    data                     JSONB NOT NULL
                );

                ALTER TABLE {TableName} ADD COLUMN IF NOT EXISTS user_id TEXT;

                -- Existing rows predate chat session projections, so they are all imports.
                ALTER TABLE {TableName} ADD COLUMN IF NOT EXISTS source TEXT NOT NULL DEFAULT 'Import';

                CREATE INDEX IF NOT EXISTS {TableName}_processing_status_idx
                    ON {TableName} (processing_status);

                CREATE INDEX IF NOT EXISTS {TableName}_update_time_idx
                    ON {TableName} (update_time DESC NULLS LAST);

                CREATE INDEX IF NOT EXISTS {TableName}_create_time_idx
                    ON {TableName} (create_time);

                CREATE INDEX IF NOT EXISTS {TableName}_gizmo_type_idx
                    ON {TableName} (gizmo_type);

                CREATE INDEX IF NOT EXISTS {TableName}_template_id_idx
                    ON {TableName} (conversation_template_id);

                CREATE INDEX IF NOT EXISTS {TableName}_user_id_idx
                    ON {TableName} (user_id);

                CREATE INDEX IF NOT EXISTS {TableName}_fts_idx
                    ON {TableName} USING GIN ({TextVectorExpression});
                """);

            await cmd.ExecuteNonQueryAsync(ct);

            await DropLegacyEmbeddingsAsync(ct);

            logger.LogInformation("Ensured Postgres conversations table schema.");
            _schemaEnsured = true;
        }
        finally
        {
            _initLock.Release();
        }
    }
}
