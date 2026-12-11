using MattGPT.ApiService.Extensions;
using MattGPT.Contracts;
using MattGPT.Contracts.Models;
using MattGPT.Contracts.Services;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace MattGPT.ApiService.Services;

/// <summary>
/// Past conversations retrieved for a query: the retained conversations (most relevant first), the full
/// stored conversations for them keyed by conversation ID, and the chunks of each that matched. A hit
/// whose conversation could not be loaded has no entry in <see cref="Conversations"/> or
/// <see cref="MatchingChunks"/>.
/// </summary>
/// <param name="Results">
/// One entry per retained conversation, not per chunk: <see cref="VectorSearchResult.Score"/> is the
/// conversation's pooled (or reranked) score, and <see cref="VectorSearchResult.Chunk"/> is its
/// best-matching chunk.
/// </param>
/// <param name="Conversations">The retained conversations, keyed by id.</param>
/// <param name="MatchingChunks">
/// Per conversation, the chunks carried to generation: the matching chunks plus their neighbours, in
/// document order, with overlapping windows merged. Empty for a conversation that could not be loaded.
/// </param>
/// <param name="Diagnostics">
/// What this retrieval did — the models involved, the candidate and chunk counts, the retention
/// thresholds applied, and every candidate's journey — produced by every
/// <see cref="MemoryRetriever.RetrieveAsync"/> exit. Null when no retrieval ran (the empty result a
/// skipped automatic pass returns).
/// </param>
public record MemoryRetrievalResult(
    IReadOnlyList<VectorSearchResult> Results,
    IReadOnlyDictionary<string, StoredConversation> Conversations,
    IReadOnlyDictionary<string, IReadOnlyList<ConversationChunk>> MatchingChunks,
    RetrievalDiagnostics? Diagnostics = null)
{
    /// <summary>A result with no hits.</summary>
    public static MemoryRetrievalResult Empty { get; } = new(
        [],
        new Dictionary<string, StoredConversation>(),
        new Dictionary<string, IReadOnlyList<ConversationChunk>>());
}

/// <summary>
/// Semantic retrieval over the user's past conversations. This is the single retrieval path shared
/// by automatic RAG (<see cref="RagService"/>) and the <c>search_memories</c> tool
/// (<see cref="SearchMemoriesTool"/>); how the search is done is decided here from configuration,
/// so callers only ask for a number of results.
/// </summary>
/// <remarks>
/// <para>
/// The conversation is the unit of retrieval, ranking and citation; the chunk is only evidence of a
/// conversation's relevance (ADR-016). So every path here ends in a set of conversations:
/// </para>
/// <list type="number">
/// <item>embed the query and take the nearest <em>chunks</em> — several per conversation wanted, since
/// chunks of one conversation compete for the same top-k;</item>
/// <item>pool chunk scores to their conversation by <em>maximum</em> (not sum, which would reward
/// length);</item>
/// <item>order the conversations — by pooled score, or by the <see cref="IReranker"/> scoring one
/// document per conversation when <see cref="RagOptions.UseReranking"/> is on;</item>
/// <item>retain several of them (<see cref="RagOptions.RetainedConversations"/> plus
/// <see cref="RagOptions.RetainedRelativeScore"/>) rather than cutting to the best one;</item>
/// <item>expand each retained conversation's matching chunks to their neighbours, so a thought that
/// spans turns survives chunking without storing overlapping vectors.</item>
/// </list>
/// <para>
/// Without reranking, <c>minScore</c> still applies first. With reranking it is ignored, and each
/// result's <see cref="VectorSearchResult.Score"/> is the reranker's relevance score. If the reranker
/// fails, the candidates fall back to the non-reranked behaviour so retrieval keeps working.
/// </para>
/// </remarks>
public class MemoryRetriever(
    IEmbeddingGenerator<string, Embedding<float>> embeddingGenerator,
    IVectorStore vectorStore,
    IConversationRepository repository,
    ICurrentUserService currentUser,
    ConversationChunker chunker,
    IOptions<RagOptions> options,
    ILogger<MemoryRetriever> logger,
    IReranker? reranker = null)
{
    private readonly RagOptions _options = options.Value;

    /// <summary>The model queries are embedded with, or null when the provider does not report one.</summary>
    private readonly string? _queryModelId = embeddingGenerator.GetModelId();

    /// <summary>Whether retrieval reranks candidates: enabled in config and a reranker is registered.</summary>
    private bool UseReranking => _options.UseReranking && reranker is not null;

    /// <summary>
    /// A conversation assembled from the chunk hits that pooled to it: its best chunk hit (the pooled
    /// score and address) and the ordinals of every chunk of it that matched.
    /// </summary>
    private sealed record Candidate(VectorSearchResult Best, List<int> MatchedOrdinals)
    {
        public string ConversationId => Best.ConversationId;
    }

    /// <summary>
    /// The outcome of applying the retained breadth to a ranked list: which candidates were retained,
    /// the cap and relative floor that were applied (null floor: none applied), and the best ranked
    /// score they were measured against (null: nothing was ranked).
    /// </summary>
    private sealed record RetainedBreadth(
        IReadOnlyList<Candidate> Retained,
        int Cap,
        float? TopScore,
        float? Floor);

    /// <summary>
    /// Retrieves past conversations relevant to <paramref name="query"/>.
    /// </summary>
    /// <param name="query">The text to search for, matched by meaning.</param>
    /// <param name="limit">
    /// Minimum number of conversations the caller wants. The number actually retained is
    /// <c>max(limit, <see cref="RagOptions.RetainedConversations"/>)</c>, filtered by
    /// <see cref="RagOptions.RetainedRelativeScore"/>: breadth is a configuration decision, so a small
    /// top-k cannot narrow the context below it.
    /// </param>
    /// <param name="minScore">
    /// Minimum similarity score (0.0–1.0) a conversation's pooled score must have to be returned.
    /// Ignored when reranking.
    /// </param>
    /// <param name="excludeConversationId">
    /// A conversation never to return - the current chat session, so a resumed session does not
    /// retrieve itself.
    /// </param>
    /// <param name="question">
    /// The user's question this retrieval serves, when it differs from <paramref name="query"/>: on the
    /// tool path the model rewrites the question into a search query, and only the question still
    /// identifies the turn. Used by the benchmark row alone — hashed, never logged as text — and
    /// defaults to <paramref name="query"/> when not supplied.
    /// </param>
    /// <param name="runLabel">
    /// The benchmark run label for this request, overriding <see cref="RagOptions.BenchmarkRunLabel"/>
    /// for this retrieval's benchmark row; the configured label applies when not supplied, and no row
    /// is logged when neither is set.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<MemoryRetrievalResult> RetrieveAsync(
        string query, int limit, float minScore, string? excludeConversationId = null,
        string? question = null, string? runLabel = null, CancellationToken ct = default)
    {
        var useReranking = UseReranking;

        var conversationCandidates = Math.Max(
            useReranking ? Math.Max(limit, _options.RerankCandidateCount) : limit,
            _options.RetainedConversations);

        // Ask for several chunks per conversation wanted: with one vector per chunk, a single
        // many-chunk conversation would otherwise fill the candidate set on its own.
        var chunkCandidates = conversationCandidates * Math.Max(1, _options.ChunkCandidateMultiplier);

        var chunkHits = await SearchAsync(query, chunkCandidates, excludeConversationId, ct);
        var pooled = PoolByConversation(chunkHits);

        if (pooled.Count == 0)
        {
            LogBenchmarkRetrieval(runLabel, query, question, [], []);
            return MemoryRetrievalResult.Empty with
            {
                Diagnostics = BuildDiagnostics(
                    RetrievalPath.Empty, chunkCandidates, chunkHits.Count, pooled, null,
                    new RetainedBreadth([], CapFor(limit), null, null),
                    new Dictionary<string, StoredConversation>()),
            };
        }

        if (!useReranking)
        {
            var (nonReranked, vectorBreadth, vectorConversations) = await FilterAndLoadAsync(pooled, limit, minScore, ct);
            LogBenchmarkRetrieval(runLabel, query, question,
                pooled.Select(c => c.ConversationId), nonReranked.Results.Select(r => r.ConversationId));
            return nonReranked with
            {
                Diagnostics = BuildDiagnostics(
                    RetrievalPath.Vector, chunkCandidates, chunkHits.Count, pooled, null,
                    vectorBreadth, vectorConversations),
            };
        }

        // Load every candidate: the reranker reads the conversation's text, not the vector.
        var conversations = (await repository.GetByIdsAsync(pooled.Select(c => c.ConversationId), ct))
            .ToDictionary(c => c.ConversationId);

        IReadOnlyList<RerankResult> reranked;
        try
        {
            var documents = pooled
                .Select(c => BuildRerankDocument(c, conversations.GetValueOrDefault(c.ConversationId)))
                .ToList();

            reranked = await reranker!.RerankAsync(query, documents, Math.Max(limit, _options.RetainedConversations), ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex,
                "Reranking failed; falling back to vector-search order with MinScore={MinScore:F2}.", minScore);
            var (fallback, fallbackBreadth, fallbackConversations) =
                await FilterAndLoadAsync(pooled, limit, minScore, ct, conversations);
            LogBenchmarkRetrieval(runLabel, query, question,
                pooled.Select(c => c.ConversationId), fallback.Results.Select(r => r.ConversationId));
            return fallback with
            {
                Diagnostics = BuildDiagnostics(
                    RetrievalPath.RerankerFallback, chunkCandidates, chunkHits.Count, pooled, null,
                    fallbackBreadth, fallbackConversations),
            };
        }

        var ranked = reranked
            .Where(r => r.Index >= 0 && r.Index < pooled.Count)
            .Select(r => pooled[r.Index] with { Best = pooled[r.Index].Best with { Score = r.Score } })
            .ToList();

        var breadth = ApplyRetainedBreadth(ranked, limit);

        logger.LogInformation(
            "Memory retrieval: {ChunkHits} chunk hit(s) over {Candidates} conversation(s); reranked and retained "
            + "{Retained} (top score {TopScore:F4}).",
            chunkHits.Count, pooled.Count, breadth.Retained.Count,
            breadth.Retained.Count > 0 ? breadth.Retained[0].Best.Score : 0f);

        LogBenchmarkRetrieval(runLabel, query, question,
            pooled.Select(c => c.ConversationId), ranked.Select(c => c.ConversationId));

        var rerankedResult = Build(breadth.Retained, conversations);
        return rerankedResult with
        {
            Diagnostics = BuildDiagnostics(
                RetrievalPath.Reranked, chunkCandidates, chunkHits.Count, pooled, ranked, breadth, conversations),
        };
    }

    /// <summary>
    /// Logs the benchmark retrieval row for this query, when a run label is in effect — the request's
    /// own (<paramref name="runLabel"/>) or the configured one
    /// (<see cref="RagOptions.BenchmarkRunLabel"/>); neither set means no row. The row carries the
    /// conversation ids the embedding search produced, in order, and the ids in the order they ended
    /// in after reranking. No text is logged.
    /// </summary>
    private void LogBenchmarkRetrieval(
        string? runLabel, string query, string? question,
        IEnumerable<string> beforeReranking, IEnumerable<string> afterReranking)
    {
        var label = runLabel ?? _options.BenchmarkRunLabel;
        if (label is not { } runLabelEffective)
            return;

        // The question identifies the turn — the user's message on every path, so rows can be
        // correlated across runs — while the search hash identifies the exact string that was
        // embedded. Automatic retrieval searches the question itself; the tool path searches the
        // model's rewrite of it, and only the question hash still ties those rows to the turn.
        var questionHash = BenchmarkLog.Hash(question ?? query);
        var searchHash = BenchmarkLog.Hash(query);

        BenchmarkLog.LogRetrieval(logger, runLabelEffective, questionHash, searchHash,
            [.. beforeReranking], [.. afterReranking]);
    }

    /// <summary>
    /// Embeds the query and returns the nearest <paramref name="limit"/> chunks, other than those of
    /// <paramref name="excludeConversationId"/>.
    /// </summary>
    private async Task<IReadOnlyList<VectorSearchResult>> SearchAsync(
        string query, int limit, string? excludeConversationId, CancellationToken ct)
    {
        var results = await SearchVectorStoreAsync(query, limit, ct);
        if (excludeConversationId is null)
            return results;

        return [.. results.Where(r => r.ConversationId != excludeConversationId)];
    }

    private async Task<IReadOnlyList<VectorSearchResult>> SearchVectorStoreAsync(string query, int limit, CancellationToken ct)
    {
        // Embed the query with the same model used to embed the stored conversations.
        var embeddings = await embeddingGenerator.GenerateAsync([query], cancellationToken: ct);
        var queryVector = embeddings[0].Vector.ToArray();
        logger.LogDebug("Generated query embedding with {Dimensions} dimensions.", queryVector.Length);

        // Nearest-neighbour search over conversation chunk embeddings, ranked by similarity.
        var searchResults = await vectorStore.SearchAsync(queryVector, limit, currentUser.UserId, ct);

        if (searchResults.Count == 0)
        {
            logger.LogWarning(
                "Vector store returned 0 results for query. Check that embeddings have been generated " +
                "(POST /conversations/embed) and that the vector store collection is populated.");
        }
        else
        {
            foreach (var r in searchResults)
            {
                logger.LogDebug(
                    "Vector result: ConversationId={ConversationId}, Chunk={Chunk}, Score={Score:F4}, Title={Title}",
                    r.ConversationId, r.Chunk?.Ordinal ?? 0, r.Score, r.Title);
            }
        }

        return searchResults;
    }

    /// <summary>
    /// Pools chunk hits to their conversations by <em>maximum</em> score, best conversation first.
    /// </summary>
    /// <remarks>
    /// Max, not sum: summing rewards length, and this corpus's longest conversations are substantive
    /// working sessions that would then dominate unrelated queries. The cost is that corroboration is
    /// discarded — a conversation matching weakly in eight places scores the same as one matching weakly
    /// once — so the number of matching chunks is kept (as <see cref="Candidate.MatchedOrdinals"/>) and
    /// logged, which is what a count-aware tiebreak would need if evaluation shows it matters.
    /// </remarks>
    private static List<Candidate> PoolByConversation(IReadOnlyList<VectorSearchResult> chunkHits)
    {
        var byConversation = new Dictionary<string, Candidate>();
        var order = new List<string>();

        foreach (var hit in chunkHits)
        {
            if (byConversation.TryGetValue(hit.ConversationId, out var candidate))
            {
                candidate.MatchedOrdinals.Add(hit.Chunk?.Ordinal ?? 0);

                if (hit.Score > candidate.Best.Score)
                    byConversation[hit.ConversationId] = candidate with { Best = hit };
            }
            else
            {
                byConversation[hit.ConversationId] = new Candidate(hit, [hit.Chunk?.Ordinal ?? 0]);
                order.Add(hit.ConversationId);
            }
        }

        // OrderByDescending is stable, so conversations with equal pooled scores keep the order the
        // vector store returned them in.
        return [.. order.Select(id => byConversation[id]).OrderByDescending(c => c.Best.Score)];
    }

    /// <summary>
    /// The conversations retained from a ranked list: at most
    /// <c>max(limit, <see cref="RagOptions.RetainedConversations"/>)</c>, and only those scoring at least
    /// <see cref="RagOptions.RetainedRelativeScore"/> of the best score.
    /// </summary>
    /// <remarks>
    /// Breadth is explicit here rather than a side effect of top-k, because cutting to one conversation
    /// is a regression for any question whose answer spans conversations. The relative threshold is the
    /// other half of that bargain: it keeps a query with one clearly dominant conversation from padding
    /// the context with weak matches. It is relative because scores are not comparable across stores or
    /// between the cosine and reranker scales, and it is skipped when the best score is not positive,
    /// where a ratio means nothing.
    /// </remarks>
    private RetainedBreadth ApplyRetainedBreadth(IReadOnlyList<Candidate> ranked, int limit)
    {
        var cap = CapFor(limit);

        if (ranked.Count == 0)
            return new RetainedBreadth([], cap, null, null);

        // The best score, not the first one: the order is the ranker's business, and a reranker that
        // returns its results unsorted must not make the floor meaningless.
        var topScore = ranked.Max(c => c.Best.Score);
        var applyThreshold = _options.RetainedRelativeScore > 0f && topScore > 0f;
        var floor = topScore * _options.RetainedRelativeScore;

        var retained = new List<Candidate>(Math.Min(cap, ranked.Count));

        foreach (var candidate in ranked)
        {
            if (applyThreshold && candidate.Best.Score < floor)
                continue;

            retained.Add(candidate);

            if (retained.Count >= cap)
                break;
        }

        if (retained.Count < ranked.Count)
        {
            logger.LogDebug(
                "Retained {Retained}/{Ranked} conversation(s): cap {Cap}, relative floor {Floor:F4} of top {Top:F4}.",
                retained.Count, ranked.Count, cap, applyThreshold ? floor : 0f, topScore);
        }

        return new RetainedBreadth(retained, cap, topScore, applyThreshold ? floor : null);
    }

    /// <summary>The retention cap for a caller's limit: at least <see cref="RagOptions.RetainedConversations"/>.</summary>
    private int CapFor(int limit) => Math.Max(limit, _options.RetainedConversations);

    /// <summary>
    /// The non-reranked result: the conversations whose pooled score is at or above
    /// <paramref name="minScore"/>, cut to the retained breadth, with their conversations and matching
    /// chunks. Uses <paramref name="loaded"/> when the conversations have already been fetched.
    /// Returns the result together with the breadth that was applied and the conversations it was
    /// measured against, so the caller can assemble the retrieval's diagnostics.
    /// </summary>
    private async Task<(MemoryRetrievalResult Result, RetainedBreadth Breadth, IReadOnlyDictionary<string, StoredConversation> Conversations)> FilterAndLoadAsync(
        IReadOnlyList<Candidate> pooled,
        int limit,
        float minScore,
        CancellationToken ct,
        IReadOnlyDictionary<string, StoredConversation>? loaded = null)
    {
        var cap = CapFor(limit);
        var relevant = pooled.Where(c => c.Best.Score >= minScore).ToList();

        logger.LogInformation(
            "Memory retrieval: {Total} conversation(s) from vector search; {Relevant} meet MinScore threshold of {Threshold:F2}.",
            pooled.Count, relevant.Count, minScore);

        if (pooled.Count > 0 && relevant.Count == 0)
        {
            logger.LogWarning(
                "All {Total} vector results were below MinScore={MinScore:F2}. " +
                "Highest score was {MaxScore:F4}. Consider lowering the MinScore setting in configuration.",
                pooled.Count, minScore, pooled.Max(c => c.Best.Score));
        }

        if (relevant.Count == 0)
            return (MemoryRetrievalResult.Empty, new RetainedBreadth([], cap, null, null),
                loaded ?? new Dictionary<string, StoredConversation>());

        var breadth = ApplyRetainedBreadth(relevant, limit);

        if (loaded is not null)
            return (Build(breadth.Retained, loaded), breadth, loaded);

        // Fetch the full conversations to enrich context.
        var fullConversations = await repository.GetByIdsAsync(breadth.Retained.Select(c => c.ConversationId), ct);

        logger.LogInformation(
            "Fetched {Found}/{Requested} full conversations for context enrichment.",
            fullConversations.Count, breadth.Retained.Count);

        var conversations = fullConversations.ToDictionary(c => c.ConversationId);
        return (Build(breadth.Retained, conversations), breadth, conversations);
    }

    /// <summary>
    /// Assembles the diagnostics for one retrieval: every pooled candidate's journey — pooled score,
    /// matched chunks, the reranker's score and rank when it ran, and retention — plus the retained
    /// conversations, with the candidate counts and thresholds that produced them.
    /// </summary>
    /// <param name="path">Which stage of <see cref="RetrieveAsync"/> produced the retained set.</param>
    /// <param name="chunkCandidates">How many chunk hits were asked of the vector store.</param>
    /// <param name="chunkHits">How many chunk hits the vector store returned.</param>
    /// <param name="pooled">The pooled candidates, in pooled (pre-rerank) order.</param>
    /// <param name="ranked">
    /// The candidates in ranked order with their reranked scores, or null when the reranker did not run.
    /// </param>
    /// <param name="breadth">The breadth that was applied: retained set, cap, floor and top score.</param>
    /// <param name="conversations">The loaded conversations, for resolving each retained hit's source.</param>
    private RetrievalDiagnostics BuildDiagnostics(
        RetrievalPath path,
        int chunkCandidates,
        int chunkHits,
        IReadOnlyList<Candidate> pooled,
        IReadOnlyList<Candidate>? ranked,
        RetainedBreadth breadth,
        IReadOnlyDictionary<string, StoredConversation> conversations)
    {
        // The reranker's score and rank by conversation id: absent for candidates the reranker did not
        // return (outside its top-N), and for every candidate when it did not run.
        var rankById = new Dictionary<string, int>();
        var scoreById = new Dictionary<string, float>();
        if (ranked is not null)
        {
            for (var i = 0; i < ranked.Count; i++)
            {
                rankById[ranked[i].ConversationId] = i + 1;
                scoreById[ranked[i].ConversationId] = ranked[i].Best.Score;
            }
        }

        var retainedIds = breadth.Retained.Select(c => c.ConversationId).ToHashSet();

        var candidates = new List<RetrievalCandidateTrace>(pooled.Count);
        foreach (var candidate in pooled)
        {
            var id = candidate.ConversationId;
            candidates.Add(new RetrievalCandidateTrace(
                id,
                candidate.Best.Title,
                candidate.Best.Score,
                candidate.MatchedOrdinals.Count,
                scoreById.TryGetValue(id, out var postScore) ? postScore : null,
                rankById.TryGetValue(id, out var postRank) ? postRank : null,
                retainedIds.Contains(id)));
        }

        return new RetrievalDiagnostics(
            _queryModelId,
            UseReranking ? reranker?.ModelId : null,
            path,
            chunkCandidates,
            chunkHits,
            breadth.Cap,
            breadth.TopScore,
            breadth.Floor,
            candidates,
            [.. breadth.Retained.Select(c => ChatSource.From(c.Best, conversations))]);
    }

    /// <summary>
    /// Assembles the result for a retained set: one hit per conversation, the conversations that could be
    /// loaded, and each one's matching chunks expanded to their neighbours.
    /// </summary>
    private MemoryRetrievalResult Build(
        IReadOnlyList<Candidate> retained, IReadOnlyDictionary<string, StoredConversation> conversations)
    {
        var results = retained.Select(c => c.Best).ToList();
        var loaded = OnlyFor(results, conversations);

        WarnOnEmbeddingModelMismatch(results, loaded);
        var chunks = new Dictionary<string, IReadOnlyList<ConversationChunk>>();

        foreach (var candidate in retained)
        {
            if (!loaded.TryGetValue(candidate.ConversationId, out var conversation))
                continue;

            var expanded = chunker.Expand(conversation, candidate.MatchedOrdinals);
            if (expanded.Count > 0)
                chunks[candidate.ConversationId] = expanded;
        }

        return new MemoryRetrievalResult(results, loaded, chunks);
    }

    /// <summary>
    /// Logs a warning for each returned conversation whose stored vectors were generated by a different
    /// embedding model than the query's, and one aggregate warning for those that did not record a model.
    /// </summary>
    /// <remarks>
    /// Vectors from different models are not comparable, so such a hit's score — and its place in the
    /// ranking — is meaningless; nothing about the vectors themselves says so. Conversations embedded
    /// before the model was recorded have no <see cref="StoredConversation.EmbeddedModelId"/>; they are
    /// counted rather than logged one by one, because until the corpus is re-embedded that would be
    /// every hit of every query. Skipped when the provider does not report the query's model, since
    /// then there is nothing to compare against.
    /// </remarks>
    private void WarnOnEmbeddingModelMismatch(
        IReadOnlyList<VectorSearchResult> results, IReadOnlyDictionary<string, StoredConversation> loaded)
    {
        if (_queryModelId is null)
        {
            logger.LogDebug(
                "The embedding provider does not report its model; stored embedding models were not checked.");
            return;
        }

        var total   = 0;
        var unknown = 0;

        foreach (var hit in results)
        {
            if (!loaded.TryGetValue(hit.ConversationId, out var conversation))
                continue;

            total++;

            if (conversation.EmbeddedModelId is not { } storedModel)
            {
                unknown++;
                continue;
            }

            if (!string.Equals(storedModel, _queryModelId, StringComparison.OrdinalIgnoreCase))
            {
                logger.LogWarning(
                    "The embeddings model {QueryModel} used in this query does not match the model {StoredModel} "
                    + "used to generate embeddings for result ID {ResultId}.",
                    _queryModelId, storedModel, hit.ConversationId);
            }
        }

        if (unknown > 0)
        {
            logger.LogWarning(
                "{Unknown} of {Total} results returned did not record their embeddings model, so could not be "
                + "checked against the model {QueryModel} used in this query. Re-embed (POST /conversations/reembed) "
                + "to record it.",
                unknown, total, _queryModelId);
        }
    }

    /// <summary>
    /// The text the reranker scores for one candidate conversation. The reranker orders conversations,
    /// never chunks, so there is exactly one document per conversation.
    /// </summary>
    /// <remarks>
    /// The document is, in order of availability, the conversation's record, its digest, or a stitched
    /// window of its matching chunks (ADR-016) — the record is the resolved account of what the
    /// conversation concluded, the digest is the next best thing, and the matching chunks are what the
    /// query actually hit. Capped at <see cref="RagOptions.RerankDocumentChars"/>, because reranking
    /// models have small context windows and every candidate travels in one request. Falls back to the
    /// title and summary from the vector store when the conversation could not be loaded.
    /// </remarks>
    private string BuildRerankDocument(Candidate candidate, StoredConversation? conversation)
    {
        var cap = _options.RerankDocumentChars;
        var hit = candidate.Best;

        if (conversation is null)
        {
            var fromHit = string.Join('\n', new[]
            {
                string.IsNullOrWhiteSpace(hit.Title) ? null : $"Title: {hit.Title}",
                string.IsNullOrWhiteSpace(hit.Summary) ? null : $"Summary: {hit.Summary}",
            }.Where(l => l is not null));

            // Some rerank APIs reject empty documents; keep the candidate's position with a placeholder.
            return Truncate(fromHit.Length > 0 ? fromHit : "(conversation unavailable)", cap);
        }

        var header = string.IsNullOrWhiteSpace(conversation.Title) ? string.Empty : $"Title: {conversation.Title}\n";
        var budget = Math.Max(1, cap - header.Length);

        if (!string.IsNullOrWhiteSpace(conversation.Record))
            return Truncate(header + "Record: " + conversation.Record, cap);

        if (!string.IsNullOrWhiteSpace(conversation.Summary))
            return Truncate(header + "Summary: " + conversation.Summary, cap);

        // No resolved account of this conversation exists, so stitch the evidence that matched. Matched
        // chunks only, not their neighbours: this document decides relevance, and the neighbours are for
        // the model that reads the retained conversation afterwards.
        var matched = ConversationChunker.Expand(chunker.Chunk(conversation), candidate.MatchedOrdinals, window: 0);

        if (matched.Count == 0)
            return Truncate(header.Length > 0 ? header : "(conversation unavailable)", cap);

        if (matched is [{ Strategy: ChunkingStrategy.WholeConversation }])
            return conversation.ToEmbeddingText(cap);

        var stitched = string.Join(
            "\n…\n",
            matched.Select(c => conversation.ToRangeExcerpt(c.StartMessageIndex, c.EndMessageIndex, budget)));

        return Truncate(header + stitched, cap);
    }

    private static string Truncate(string text, int maxChars)
        => text.Length <= maxChars ? text : text[..maxChars];

    /// <summary>The entries of <paramref name="conversations"/> for <paramref name="hits"/>.</summary>
    private static Dictionary<string, StoredConversation> OnlyFor(
        IEnumerable<VectorSearchResult> hits, IReadOnlyDictionary<string, StoredConversation> conversations)
        => hits
            .Where(h => conversations.ContainsKey(h.ConversationId))
            .DistinctBy(h => h.ConversationId)
            .ToDictionary(h => h.ConversationId, h => conversations[h.ConversationId]);
}
