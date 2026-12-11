using MattGPT.ApiService.Services;
using MattGPT.Contracts;
using Microsoft.Extensions.Options;

namespace MattGPT.ApiService.Endpoints;

/// <summary>
/// The stateless benchmarking route: one question in, the RAG answer plus the run's diagnostics out.
/// Built for scripts comparing embedding and reranking setups, so it differs from <c>/chat</c> in
/// exactly the ways a benchmark needs: no session (each call stands alone, nothing is persisted),
/// a run label per request (overriding <see cref="RagOptions.BenchmarkRunLabel"/> for that request's
/// benchmark rows), and a response that carries the retrieval's internals — the models, the token
/// counts, the retention thresholds, every candidate's journey and the retained conversations —
/// alongside the answer.
/// </summary>
public static class BenchmarkEndpoints
{
    public static IEndpointRouteBuilder MapBenchmarkEndpoints(this IEndpointRouteBuilder app)
    {
        // Benchmark chat route — runs the full RAG pipeline for one question with no session, and
        // returns the answer with the diagnostics of the run that produced it.
        app.MapPost("/benchmark/chat", async (
            BenchmarkChatRequest request,
            RagService ragService,
            IOptions<RagOptions> ragOptions,
            IOptions<LlmOptions> llmOptions,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(request.Message))
                return Results.BadRequest("'message' is required.");

            // The request's label wins over the configured one for this request's benchmark rows and
            // is echoed back; when neither is set, no rows are logged, as everywhere else.
            var runLabel = string.IsNullOrWhiteSpace(request.RunLabel)
                ? ragOptions.Value.BenchmarkRunLabel
                : request.RunLabel;

            var result = await ragService.ChatAsync(request.Message, runLabel: runLabel, ct: ct);

            // Diagnostics for the turn's automatic retrieval; null when no retrieval ran (ToolsOnly
            // mode), in which case the retrieval-derived fields are null and the arrays empty.
            var retrieval = result.Retrieval;

            return Results.Ok(new BenchmarkChatResponse(
                runLabel,
                result.Answer,
                new BenchmarkDiagnostics(
                    Model: llmOptions.Value.ModelId,
                    EmbeddingModel: retrieval?.EmbeddingModelId,
                    Reranker: retrieval?.RerankerModelId,
                    PromptTokens: result.PromptTokens,
                    CompletionTokens: result.CompletionTokens,
                    RerankedDocumentCount: retrieval?.Candidates.Count,
                    ReturnedDocumentCount: retrieval?.RetainedConversations.Count,
                    Cap: retrieval?.Cap,
                    RelativeFloor: retrieval?.RelativeFloor,
                    TopScore: retrieval?.TopScore,
                    ChunkCount: retrieval?.ChunkCandidates,
                    ChunkHits: retrieval?.ChunkHits,
                    RetrievalPath: retrieval?.Path.ToString(),
                    Candidates: [.. (retrieval?.Candidates ?? []).Select(c => new BenchmarkCandidate(
                        c.ConversationId, c.Title, c.PreRerankScore, c.MatchedChunks,
                        c.PostRerankScore, c.PostRerankRank, c.Retained))],
                    RetainedConversations: [.. (retrieval?.RetainedConversations ?? []).Select(s => new BenchmarkSource(
                        s.ConversationId, s.Title, s.Summary, s.Score, s.Source.ToString()))])));
        })
        .WithName("BenchmarkChat");

        return app;
    }
}

/// <summary>
/// A benchmark question for <c>POST /benchmark/chat</c>.
/// </summary>
/// <param name="Message">The user's question.</param>
/// <param name="RunLabel">
/// The run label for this request's benchmark rows, overriding the configured
/// <see cref="RagOptions.BenchmarkRunLabel"/> for the request. Echoed back in the response; when not
/// set, the configured label applies, and when neither is set no rows are logged.
/// </param>
public record BenchmarkChatRequest(string Message, string? RunLabel = null);

/// <summary>
/// The answer to a benchmark question, with the diagnostics of the run that produced it.
/// </summary>
/// <param name="RunLabel">The run label in effect for the request, echoed back.</param>
/// <param name="Answer">The model's answer to the question.</param>
/// <param name="Diagnostics">Everything needed to compare runs.</param>
public record BenchmarkChatResponse(string? RunLabel, string Answer, BenchmarkDiagnostics Diagnostics);

/// <summary>
/// Everything needed to compare benchmark runs offline: the models that answered and retrieved, the
/// token counts, the retention thresholds, the candidate counts, every retrieval candidate's journey,
/// and the retained conversations. The retrieval-derived fields are null — and the arrays empty —
/// when no automatic retrieval ran for the question.
/// </summary>
/// <param name="Model">The chat model that produced the answer.</param>
/// <param name="EmbeddingModel">The model queries were embedded with, or null when the provider reports none.</param>
/// <param name="Reranker">The reranking model, or null when reranking did not run.</param>
/// <param name="PromptTokens">The prompt's token count, as the model reported it.</param>
/// <param name="CompletionTokens">The answer's token count, as the model reported it.</param>
/// <param name="RerankedDocumentCount">
/// How many candidate conversations entered ranking — the documents sent to the reranker when it ran.
/// </param>
/// <param name="ReturnedDocumentCount">How many candidates were retained for generation.</param>
/// <param name="Cap">The retention cap: <c>max(limit, RAG:RetainedConversations)</c>.</param>
/// <param name="RelativeFloor">
/// The retention floor applied — <c>RAG:RetainedRelativeScore</c> of <see cref="TopScore"/> — or null
/// when no floor was applied.
/// </param>
/// <param name="TopScore">The best score among the ranked candidates.</param>
/// <param name="ChunkCount">How many chunk hits were asked of the vector store.</param>
/// <param name="ChunkHits">How many chunk hits the vector store returned.</param>
/// <param name="RetrievalPath">
/// How the retained set was decided: <c>Empty</c>, <c>Vector</c>, <c>Reranked</c> or
/// <c>RerankerFallback</c>.
/// </param>
/// <param name="Candidates">Every pooled candidate, in pre-rerank order, with its journey.</param>
/// <param name="RetainedConversations">The retained conversations, in retained order.</param>
public record BenchmarkDiagnostics(
    string? Model,
    string? EmbeddingModel,
    string? Reranker,
    long? PromptTokens,
    long? CompletionTokens,
    int? RerankedDocumentCount,
    int? ReturnedDocumentCount,
    int? Cap,
    float? RelativeFloor,
    float? TopScore,
    int? ChunkCount,
    int? ChunkHits,
    string? RetrievalPath,
    IReadOnlyList<BenchmarkCandidate> Candidates,
    IReadOnlyList<BenchmarkSource> RetainedConversations);

/// <summary>
/// One retrieval candidate's journey, as traced in <see cref="BenchmarkDiagnostics.Candidates"/>.
/// </summary>
/// <param name="ConversationId">The candidate conversation.</param>
/// <param name="Title">Its title, as the vector store reported it.</param>
/// <param name="PreRerankScore">Its pooled score: the best score among its chunk hits.</param>
/// <param name="MatchedChunks">How many of its chunk hits matched the query.</param>
/// <param name="PostRerankScore">The reranker's relevance score, or null when it did not score the candidate.</param>
/// <param name="PostRerankRank">Its 1-based position in the reranked order, or null likewise.</param>
/// <param name="Retained">Whether it was retained for generation.</param>
public record BenchmarkCandidate(
    string ConversationId,
    string? Title,
    float PreRerankScore,
    int MatchedChunks,
    float? PostRerankScore,
    int? PostRerankRank,
    bool Retained);

/// <summary>
/// A retained conversation, as reported in <see cref="BenchmarkDiagnostics.RetainedConversations"/> —
/// the same shape the <c>/chat</c> endpoints report their sources in.
/// </summary>
/// <param name="ConversationId">The conversation.</param>
/// <param name="Title">Its title.</param>
/// <param name="Summary">Its summary.</param>
/// <param name="Score">Its final score: pooled or reranked, per the run's path.</param>
/// <param name="Source">Whether it is an imported conversation or an earlier chat session.</param>
public record BenchmarkSource(
    string ConversationId,
    string? Title,
    string? Summary,
    float Score,
    string Source);
