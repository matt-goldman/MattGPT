namespace MattGPT.ApiService.Services;

/// <summary>
/// How a retrieval's retained set was decided: which stage of <see cref="MemoryRetriever.RetrieveAsync"/>
/// produced it.
/// </summary>
public enum RetrievalPath
{
    /// <summary>The vector search returned no hits at all.</summary>
    Empty,

    /// <summary>
    /// Candidates were filtered by <see cref="Contracts.RagOptions.MinScore"/> and retained breadth;
    /// no reranker ran.
    /// </summary>
    Vector,

    /// <summary>The reranker scored and ordered the candidates.</summary>
    Reranked,

    /// <summary>
    /// The reranker failed and the candidates fell back to the vector path (MinScore filter).
    /// </summary>
    RerankerFallback,
}

/// <summary>
/// One candidate conversation's journey through a retrieval: its pooled (pre-rerank) score, how many
/// of its chunk hits matched, the reranker's score and rank when it ran, and whether it was retained.
/// </summary>
/// <param name="ConversationId">The candidate conversation.</param>
/// <param name="Title">Its title, as the vector store reported it.</param>
/// <param name="PreRerankScore">The conversation's pooled score: the best score among its chunk hits.</param>
/// <param name="MatchedChunks">How many of the conversation's chunk hits pooled into it.</param>
/// <param name="PostRerankScore">
/// The reranker's relevance score, or null when the reranker did not score this candidate (reranking
/// off, the candidate outside the reranker's returned set, or a fallback).
/// </param>
/// <param name="PostRerankRank">
/// The candidate's 1-based position in the reranked order, or null under the same conditions as
/// <see cref="PostRerankScore"/>.
/// </param>
/// <param name="Retained">Whether the candidate was retained for generation.</param>
public record RetrievalCandidateTrace(
    string ConversationId,
    string? Title,
    float PreRerankScore,
    int MatchedChunks,
    float? PostRerankScore,
    int? PostRerankRank,
    bool Retained);

/// <summary>
/// What a single <see cref="MemoryRetriever.RetrieveAsync"/> call did, so a benchmark run can be
/// analysed offline: the models involved, the chunk and candidate counts, the retention thresholds
/// applied, every candidate's journey, and the retained conversations.
/// </summary>
/// <remarks>
/// This is diagnostics for analysis, not telemetry: it carries conversation titles and summaries as
/// the vector store reported them, so unlike the benchmark log rows it is not hash-only. It is
/// returned to the caller of the retrieval and never logged.
/// </remarks>
/// <param name="EmbeddingModelId">The model queries were embedded with, or null when the provider reports none.</param>
/// <param name="RerankerModelId">The reranking model's identifier, or null when reranking did not run.</param>
/// <param name="Path">Which stage produced the retained set.</param>
/// <param name="ChunkCandidates">How many chunk hits were asked of the vector store.</param>
/// <param name="ChunkHits">How many chunk hits the vector store returned.</param>
/// <param name="Cap">The retention cap: <c>max(limit, RagOptions.RetainedConversations)</c>.</param>
/// <param name="TopScore">The best score among the ranked candidates, or null when nothing was ranked.</param>
/// <param name="RelativeFloor">
/// The retention floor actually applied — <see cref="Contracts.RagOptions.RetainedRelativeScore"/> of
/// <see cref="TopScore"/> — or null when no floor was applied (ratio 0, or a non-positive top score).
/// </param>
/// <param name="Candidates">Every pooled candidate, in pooled (pre-rerank) order.</param>
/// <param name="RetainedConversations">The retained conversations, in retained order.</param>
public record RetrievalDiagnostics(
    string? EmbeddingModelId,
    string? RerankerModelId,
    RetrievalPath Path,
    int ChunkCandidates,
    int ChunkHits,
    int Cap,
    float? TopScore,
    float? RelativeFloor,
    IReadOnlyList<RetrievalCandidateTrace> Candidates,
    IReadOnlyList<ChatSource> RetainedConversations);
