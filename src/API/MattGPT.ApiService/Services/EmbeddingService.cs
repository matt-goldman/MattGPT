using System.Net;
using MattGPT.ApiService.Extensions;
using MattGPT.Contracts;
using MattGPT.Contracts.Models;
using MattGPT.Contracts.Services;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace MattGPT.ApiService.Services;

/// <summary>
/// Result of an embedding generation run.
/// </summary>
public record EmbeddingResult(int Embedded, int Errors, int Skipped);

/// <summary>
/// Progress snapshot reported after each conversation is processed during embedding.
/// </summary>
public record EmbeddingProgress(int Embedded, int Errors, int Skipped);

/// <summary>
/// Generates embedding vectors for imported conversations and stores them in the configured vector store.
/// Embeds directly from conversation content (title + messages), so LLM summarisation is
/// NOT required before embedding. Conversations with a summary use the summary as part of
/// the embedding text for better quality; conversations without one are still embedded.
/// </summary>
/// <remarks>
/// A conversation is embedded as one or more chunks, decided by <see cref="ConversationChunker"/> from
/// the configured <see cref="ChunkingStrategy"/>. Each chunk gets its own vector, all of a
/// conversation's chunks are written in one replace (so a re-embed cannot leave chunks of a previous
/// strategy behind), and the strategy and chunk count are recorded on the conversation so a corpus
/// embedded under mixed strategies is detectable.
/// </remarks>
public class EmbeddingService(
    IConversationRepository repository,
    IEmbeddingGenerator<string, Embedding<float>> embeddingGenerator,
    IVectorStore vectorStore,
    ConversationChunker chunker,
    TimeProvider timeProvider,
    IOptions<RagOptions> ragOptions,
    ILogger<EmbeddingService> logger)
{
    /// <summary>
    /// Provider/endpoint/model metadata for the configured embedding generator, captured once so
    /// failures can be logged with the destination (provider name, endpoint URI, model) the request
    /// was sent to. Null when the generator does not expose <see cref="EmbeddingGeneratorMetadata"/>.
    /// </summary>
    private readonly EmbeddingGeneratorMetadata? generatorMetadata =
        embeddingGenerator.GetService(typeof(EmbeddingGeneratorMetadata)) as EmbeddingGeneratorMetadata;

    /// <summary>
    /// The embedding model recorded on each conversation as its vectors' provenance
    /// (<see cref="StoredConversation.EmbeddedModelId"/>), so retrieval can detect vectors that are not
    /// comparable with the query's. Null when the provider does not report a model.
    /// </summary>
    private readonly string? modelId = embeddingGenerator.GetModelId();

    /// <summary>Number of conversations to load per batch from MongoDB.</summary>
    private const int BatchSize = 50;

    /// <summary>
    /// Maximum characters of a server error body to include in a diagnostic log line. Provider
    /// error responses are small JSON documents, but cap them so a pathological response cannot
    /// flood the logs.
    /// </summary>
    private const int MaxServerErrorChars = 2_000;

    /// <summary>
    /// Standard maximum characters of conversation content to include for embedding. Also the size the
    /// text is trimmed to when a longer text is rejected for exceeding the model's context window.
    /// </summary>
    internal const int MaxEmbeddingTextChars = RagOptions.DefaultMaxEmbeddingChars;

    /// <summary>
    /// Default maximum characters of conversation content to include for embedding when
    /// <see cref="RagOptions.UseReranking"/> is enabled, which is paired with a long-context
    /// embedding model (~8k tokens).
    /// </summary>
    internal const int LongContextMaxEmbeddingTextChars = RagOptions.LongContextMaxEmbeddingChars;

    /// <summary>
    /// Number of chunk texts sent to the embedding model in one request. Batching matters once a
    /// conversation is many chunks: a per-message corpus is an order of magnitude more requests than a
    /// per-conversation one. A batch that fails falls back to embedding its chunks one at a time, where
    /// the context-length fallbacks below apply.
    /// </summary>
    private const int EmbeddingBatchSize = 16;

    /// <summary>
    /// Fallback chunk size (in characters) used when the embedding model rejects the full
    /// text because it exceeds the model's context window. Conservative enough (~500 tokens)
    /// to fit most embedding models.
    /// </summary>
    internal const int FallbackChunkChars = 2_000;

    /// <summary>
    /// Statuses eligible for embedding: freshly imported and summarised conversations, plus
    /// conversations whose embedding previously failed (<see cref="ConversationProcessingStatus.EmbeddingError"/>)
    /// so a re-run retries them. Note that failures are re-marked <c>EmbeddingError</c>, so within a
    /// single run each conversation is attempted at most once (see the <c>attempted</c> set in
    /// <see cref="EmbedAsync"/>) to avoid re-fetching a persistently-failing conversation forever.
    /// </summary>
    private const int MaxRetries = 3;

    /// <summary>Base delay (in seconds) for exponential backoff between retries.</summary>
    private const int BaseDelaySeconds = 2;

    /// <summary>
    /// Statuses eligible for embedding: freshly imported conversations, conversations whose digest is
    /// newer than their embedding (Summarised), and earlier embedding failures. SummaryError is a
    /// legacy status: summarisation failures used to be marked with it, which left the conversation
    /// never embedded. Digest failures no longer change the processing status.
    /// </summary>
    private static readonly ConversationProcessingStatus[] EmbeddableStatuses =
    [
        ConversationProcessingStatus.Imported,
        ConversationProcessingStatus.Summarised,
        ConversationProcessingStatus.EmbeddingError,
        ConversationProcessingStatus.SummaryError,
    ];

    /// <summary>
    /// Processes all conversations with <see cref="ConversationProcessingStatus.Imported"/> or
    /// <see cref="ConversationProcessingStatus.Summarised"/> status, generates an embedding
    /// vector from conversation content, and stores it in the configured vector store.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="progress">Optional progress reporter, invoked after each conversation.</param>
    /// <returns>An <see cref="EmbeddingResult"/> with counts of successes and errors.</returns>
    public async Task<EmbeddingResult> EmbedAsync(CancellationToken ct = default, IProgress<EmbeddingProgress>? progress = null)
    {
        var embedded = 0;
        var errors = 0;
        var skipped = 0;

        // Failed embeddings are re-marked EmbeddingError, which keeps them in the eligible set.
        // Track the conversations we've already attempted this run and exclude them from the next
        // fetch, so each conversation is attempted at most once — otherwise a persistent failure
        // would be re-fetched batch after batch and spin this loop forever.
        var attempted = new HashSet<string>();

        while (!ct.IsCancellationRequested)
        {
            var batch = await repository.GetByStatusesAsync(EmbeddableStatuses, BatchSize, attempted, ct);

            if (batch.Count == 0)
            {
                if (attempted.Count == 0)
                    logger.LogInformation("No embeddable conversations found in repository.");
                break;
            }

            logger.LogInformation("Embedding batch: {Count} conversations to process.", batch.Count);

            foreach (var conversation in batch)
            {
                if (ct.IsCancellationRequested)
                    break;

                attempted.Add(conversation.ConversationId);

                // Chat session projections are owned by the session pipeline (ADR-013), which
                // embeds them and tracks the outcome on the session.
                if (conversation.Source == ConversationSource.ChatSession)
                    continue;

                var outcome = await EmbedConversationAsync(conversation, ct);
                switch (outcome)
                {
                    case EmbedOutcome.Success: embedded++; break;
                    case EmbedOutcome.Error:   errors++;   break;
                    case EmbedOutcome.Skipped: skipped++;  break;
                }

                progress?.Report(new EmbeddingProgress(embedded, errors, skipped));
            }
        }

        if (ct.IsCancellationRequested)
        {
            logger.LogInformation("Embedding cancelled");
        }

        logger.LogInformation(
            "Embedding complete: {Embedded} embedded, {Errors} errors, {Skipped} skipped.",
            embedded, errors, skipped);

        return new EmbeddingResult(embedded, errors, skipped);
    }

    private enum EmbedOutcome { Success, Error, Skipped }

    /// <summary>
    /// Embeds a single conversation, whatever its status, and records the outcome on it
    /// (<see cref="ConversationProcessingStatus.Embedded"/> or
    /// <see cref="ConversationProcessingStatus.EmbeddingError"/>). A conversation with no embeddable
    /// content counts as success.
    /// </summary>
    /// <returns>Whether the conversation is now embedded.</returns>
    public async Task<bool> EmbedOneAsync(StoredConversation conversation, CancellationToken ct = default)
        => await EmbedConversationAsync(conversation, ct) != EmbedOutcome.Error;

    private async Task<EmbedOutcome> EmbedConversationAsync(
        StoredConversation conversation, CancellationToken ct)
    {
        var chunks = chunker.Chunk(conversation);

        if (chunks.Count == 0)
        {
            logger.LogDebug(
                "Conversation {Id} has no embeddable content; marking as Embedded with no vectors.",
                conversation.ConversationId);

            await repository.UpdateEmbeddingStateAsync(
                conversation.ConversationId,
                ConversationProcessingStatus.Embedded,
                chunker.Strategy,
                chunkCount: 0,
                modelId,
                ct);
            return EmbedOutcome.Skipped;
        }

        var totalChars = chunks.Sum(c => c.EmbeddingText.Length);

        List<ChunkVector> vectors;
        try
        {
            vectors = await GenerateChunkVectorsAsync(conversation, chunks, ct);
        }
        catch (Exception ex)
        {
            LogEmbeddingFailure(ex, conversation, totalChars);

            await TryMarkErrorAsync(conversation.ConversationId, ct);
            return EmbedOutcome.Error;
        }

        // The vector store is the only place the vectors live, so the conversation is only
        // Embedded once the upsert succeeds. A failed upsert is marked EmbeddingError so the
        // next run retries it, rather than leaving an "Embedded" conversation that search
        // can never find.
        try
        {
            await vectorStore.UpsertAsync(conversation, vectors, ct);

            await repository.UpdateEmbeddingStateAsync(
                conversation.ConversationId,
                ConversationProcessingStatus.Embedded,
                chunker.Strategy,
                vectors.Count,
                modelId,
                ct);

            logger.LogDebug(
                "Embedded conversation {Id} ({Title}) as {Chunks} {Strategy} chunk(s) with model {Model}, "
                + "dimensions: {Dims}, text length: {TextLen}.",
                conversation.ConversationId, conversation.Title, vectors.Count, chunker.Strategy, modelId ?? "(unknown)",
                vectors.Count > 0 ? vectors[0].Vector.Length : 0, totalChars);

            return EmbedOutcome.Success;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to store the embedding for conversation {Id}; marking it EmbeddingError for retry.",
                conversation.ConversationId);

            await TryMarkErrorAsync(conversation.ConversationId, ct);
            return EmbedOutcome.Error;
        }
    }

    /// <summary>
    /// Embeds every chunk of a conversation. Chunks are sent in batches of
    /// <see cref="EmbeddingBatchSize"/>; a batch that fails for any reason is retried chunk by chunk,
    /// where the context-length fallbacks in <see cref="GenerateChunkEmbeddingAsync"/> apply. A single
    /// chunk goes straight down the single-chunk path.
    /// </summary>
    private async Task<List<ChunkVector>> GenerateChunkVectorsAsync(
        StoredConversation conversation, IReadOnlyList<ConversationChunk> chunks, CancellationToken ct)
    {
        var vectors = new List<ChunkVector>(chunks.Count);

        for (var offset = 0; offset < chunks.Count; offset += EmbeddingBatchSize)
        {
            var batch = chunks.Skip(offset).Take(EmbeddingBatchSize).ToList();

            if (batch.Count > 1)
            {
                try
                {
                    var generated = await GenerateWithRetryAsync([.. batch.Select(c => c.EmbeddingText)], ct);

                    if (generated.Count == batch.Count)
                    {
                        vectors.AddRange(batch.Select((c, i) => new ChunkVector(c, generated[i].Vector.ToArray())));
                        continue;
                    }

                    logger.LogDebug(
                        "Embedding model returned {Returned} vectors for a batch of {Sent}; "
                        + "falling back to per-chunk embedding.",
                        generated.Count, batch.Count);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    logger.LogDebug(
                        ex, "Batch embedding of {Count} chunk(s) failed; falling back to per-chunk embedding.",
                        batch.Count);
                }
            }

            foreach (var chunk in batch)
                vectors.Add(new ChunkVector(chunk, await GenerateChunkEmbeddingAsync(conversation, chunk, ct)));
        }

        return vectors;
    }

    /// <summary>
    /// Generates the embedding for one chunk. Tries the chunk's text first; if the model reports a
    /// context-length error on a whole-conversation chunk longer than
    /// <see cref="MaxEmbeddingTextChars"/>, retries with the conversation rebuilt to that length. If
    /// that is still too long, falls back to splitting the text into <see cref="FallbackChunkChars"/>
    /// pieces and averaging the resulting vectors. This keeps quality high for models with large
    /// context windows while still working with smaller models, and bounds the number of requests.
    /// Transient failures are retried with exponential backoff.
    /// </summary>
    private async Task<float[]> GenerateChunkEmbeddingAsync(
        StoredConversation conversation, ConversationChunk chunk, CancellationToken ct)
    {
        var text = chunk.EmbeddingText;

        // Fast path — try the full text first.
        try
        {
            var result = await GenerateWithRetryAsync([text], ct);
            return result[0].Vector.ToArray();
        }
        catch (Exception ex) when (IsContextLengthError(ex))
        {
            logger.LogDebug(
                "Embedding model rejected full text ({Len} chars); falling back to shorter text.",
                text.Length);
        }

        // Trim path — long-context text was too long for the model; retry at the standard length,
        // trimmed on message boundaries. Chunking below then works from the trimmed text, so a very
        // long conversation can't fan out into hundreds of chunk requests. Only meaningful for a
        // whole-conversation chunk: a per-unit chunk is already bounded by the chunk budget, so there
        // is no shorter rendering of it to fall back to.
        if (chunk.Strategy == ChunkingStrategy.WholeConversation && text.Length > MaxEmbeddingTextChars)
        {
            text = conversation.ToEmbeddingText(MaxEmbeddingTextChars);

            try
            {
                var result = await GenerateWithRetryAsync([text], ct);
                return result[0].Vector.ToArray();
            }
            catch (Exception ex) when (IsContextLengthError(ex))
            {
                logger.LogDebug(
                    "Embedding model rejected trimmed text ({Len} chars); falling back to chunked embedding.",
                    text.Length);
            }
        }

        // Slow path — split, embed each piece, and average.
        var pieces = ChunkText(text, FallbackChunkChars);
        logger.LogDebug(
            "Splitting text ({Len} chars) into {Pieces} pieces of ~{PieceSize} chars.",
            text.Length, pieces.Count, FallbackChunkChars);

        float[]? averaged = null;

        foreach (var piece in pieces)
        {
            var result = await GenerateWithRetryAsync([piece], ct);
            var vec = result[0].Vector.ToArray();

            averaged ??= new float[vec.Length];

            for (var i = 0; i < vec.Length; i++)
                averaged[i] += vec[i];
        }

        // Average and L2-normalise so similarity searches behave consistently.
        if (averaged is null) return averaged ?? [];
        {
            var norm = 0f;
            for (var i = 0; i < averaged.Length; i++)
            {
                averaged[i] /= pieces.Count;
                norm += averaged[i] * averaged[i];
            }

            norm = MathF.Sqrt(norm);
            if (!(norm > 0f)) return averaged;
            
            for (var i = 0; i < averaged.Length; i++)
                averaged[i] /= norm;
        }

        return averaged;
    }

    /// <summary>
    /// Wraps <see cref="IEmbeddingGenerator{TInput,TEmbedding}.GenerateAsync"/> with
    /// exponential-backoff retry for transient failures (HTTP errors, timeouts).
    /// Context-length errors are never retried — they are rethrown immediately so the
    /// caller can fall back to a shorter text or to per-chunk requests.
    /// </summary>
    private async Task<GeneratedEmbeddings<Embedding<float>>> GenerateWithRetryAsync(
        IReadOnlyList<string> texts, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await embeddingGenerator.GenerateAsync(texts, cancellationToken: ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested
                                       && !IsContextLengthError(ex)
                                       && IsTransientError(ex)
                                       && attempt < MaxRetries)
            {
                var delay = TimeSpan.FromSeconds(BaseDelaySeconds * Math.Pow(2, attempt));
                var status = GetHttpStatusCode(ex);
                TryGetServerErrorBody(ex, out var serverError);
                logger.LogWarning(
                    ex,
                    "Transient embedding failure (attempt {Attempt}/{MaxRetries}); HTTP status: {Status}; "
                    + "server error: {ServerError}; endpoint: {Endpoint}; model: {Model}. Retrying in {Delay}s.",
                    attempt + 1,
                    MaxRetries,
                    status == 0 ? "(none)" : status,
                    serverError ?? "(none)",
                    generatorMetadata?.ProviderUri?.ToString() ?? "(unknown)",
                    generatorMetadata?.DefaultModelId ?? "(unknown)",
                    delay.TotalSeconds);
                await Task.Delay(delay, timeProvider, ct);
            }
            // Anything else (a permanent rejection, a context-length error, or retries exhausted)
            // must propagate: the caller falls back to per-chunk requests or marks the conversation
            // EmbeddingError and logs it. Catching it here would spin this loop forever.
        }
    }

    /// <summary>
    /// Returns <c>true</c> when the exception (or an inner exception) looks like a
    /// <em>transient</em> failure worth retrying — a connection-level network error, an I/O
    /// error, a timeout, or an HTTP response whose status a retry could plausibly clear
    /// (see <see cref="IsRetryableStatus"/>). Permanent rejections — authentication (401),
    /// authorisation (403), bad request (400), not found (404) and the other 4xx — return
    /// <c>false</c>: an identical retry cannot fix them, so retrying only wastes time and quota.
    /// Anything unrecognised is treated as non-transient (the conservative default).
    /// </summary>
    /// <remarks>
    /// This service is provider-agnostic, so it must classify failures from every embedding
    /// backend. The BCL <see cref="HttpRequestException"/> is matched directly; provider SDKs
    /// (OpenAI / Azure OpenAI via System.ClientModel, Azure via Azure.Core) instead throw their
    /// own exception types that carry the HTTP status on an <c>int Status</c> property, which
    /// <see cref="TryGetHttpStatusCode"/> reads reflectively so this assembly need not reference
    /// each provider SDK.
    /// </remarks>
    internal static bool IsTransientError(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            switch (current)
            {
                case HttpRequestException httpEx:
                    // No status => the request never got an HTTP response (DNS failure,
                    // connection refused/reset): a classic transient network fault.
                    return httpEx.StatusCode is not { } status || IsRetryableStatus((int)status);

                case IOException:
                // TaskCanceledException wraps HttpClient timeouts but should NOT be treated
                // as transient when it comes from an explicit cancellation token.
                case TaskCanceledException tce when tce.CancellationToken == CancellationToken.None:
                    return true;
            }

            // Provider SDK exceptions that are not HttpRequestException but expose an HTTP status.
            if (TryGetHttpStatusCode(current, out var sdkStatus))
                return IsRetryableStatus(sdkStatus);
        }

        return false;
    }

    /// <summary>
    /// Classifies an HTTP status code as retryable. Only timeouts (408), rate limiting (429)
    /// and the transient server-side faults (500, 502, 503, 504) are retried; every other
    /// status — including all other 4xx — is permanent for an identical request.
    /// </summary>
    internal static bool IsRetryableStatus(int statusCode) => statusCode switch
    {
        408 => true,                      // Request Timeout
        429 => true,                      // Too Many Requests (rate limited / quota)
        500 or 502 or 503 or 504 => true, // server faults and gateway errors
        _ => false,
    };

    /// <summary>
    /// Attempts to read an HTTP status code from a provider SDK exception that is not an
    /// <see cref="HttpRequestException"/> but exposes a public <c>int Status</c> property — e.g.
    /// System.ClientModel's <c>ClientResultException</c> (OpenAI / Azure OpenAI) or Azure.Core's
    /// <c>RequestFailedException</c>. Read reflectively so this provider-agnostic service need
    /// not take a reference on each provider SDK.
    /// </summary>
    private static bool TryGetHttpStatusCode(Exception ex, out int statusCode)
    {
        if (ex.GetType().GetProperty("Status", typeof(int))?.GetValue(ex) is int status and > 0)
        {
            statusCode = status;
            return true;
        }

        statusCode = 0;
        return false;
    }

    /// <summary>
    /// Walks the exception chain and returns the first HTTP status code it finds — from a BCL
    /// <see cref="HttpRequestException"/> or, reflectively, from a provider SDK exception's
    /// <c>int Status</c> property (see <see cref="TryGetHttpStatusCode"/>). Returns <c>0</c> when
    /// no HTTP status is present (e.g. a connection-level failure that never got a response).
    /// </summary>
    internal static int GetHttpStatusCode(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is HttpRequestException { StatusCode: { } code })
                return (int)code;

            if (TryGetHttpStatusCode(current, out var status))
                return status;
        }

        return 0;
    }

    /// <summary>
    /// Attempts to extract the raw error body the server returned — the most useful field for
    /// diagnosing a 400, since it carries the provider's own explanation (an unknown model, an
    /// input that is too long, a bad dimension, an invalid API key, and so on). Walks the
    /// exception chain and reflectively invokes <c>GetRawResponse()</c> — exposed by System.ClientModel's
    /// <c>ClientResultException</c> (OpenAI / Azure OpenAI) and Azure.Core's <c>RequestFailedException</c> —
    /// then reads the response's <c>Content</c>. Read reflectively so this provider-agnostic service
    /// need not reference each provider SDK. The body is truncated to <see cref="MaxServerErrorChars"/>.
    /// </summary>
    internal static bool TryGetServerErrorBody(Exception ex, out string? body)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            var response = current.GetType()
                .GetMethod("GetRawResponse", Type.EmptyTypes)?
                .Invoke(current, null);

            var content = response?.GetType().GetProperty("Content")?.GetValue(response)?.ToString();
            if (!string.IsNullOrWhiteSpace(content))
            {
                body = content!.Length > MaxServerErrorChars
                    ? string.Concat(content.AsSpan(0, MaxServerErrorChars), "…(truncated)")
                    : content;
                return true;
            }
        }

        body = null;
        return false;
    }

    /// <summary>
    /// Logs a rich diagnostic record for a failed embedding: the HTTP status, the raw error body
    /// returned by the server, and the destination the request was sent to (provider, endpoint,
    /// model), plus the size of the input. The conversation text itself is never logged — only its
    /// length — to keep conversation content out of the logs.
    /// </summary>
    private void LogEmbeddingFailure(Exception ex, StoredConversation conversation, int textLength)
    {
        var status = GetHttpStatusCode(ex);
        TryGetServerErrorBody(ex, out var serverError);

        logger.LogWarning(
            ex,
            "Failed to embed conversation {Id} ({Title}); marking as EmbeddingError. "
            + "Cause: {Cause}; HTTP status: {Status}; server error: {ServerError}; "
            + "provider: {Provider}; endpoint: {Endpoint}; model: {Model}; input chars: {TextLength}.",
            conversation.ConversationId,
            conversation.Title,
            ex.GetBaseException().Message,
            status == 0 ? "(none)" : status,
            serverError ?? "(none)",
            generatorMetadata?.ProviderName ?? "(unknown)",
            generatorMetadata?.ProviderUri?.ToString() ?? "(unknown)",
            generatorMetadata?.DefaultModelId ?? "(unknown)",
            textLength);
    }

    /// <summary>
    /// Returns <c>true</c> when the exception (or an inner exception) indicates the
    /// embedding model rejected the input because it exceeded the context length.
    /// Checks both the Ollama-specific exception type and common error message patterns
    /// so this works across providers.
    /// </summary>
    private static bool IsContextLengthError(Exception ex)
    {
        // Walk the exception chain — some providers wrap the real error.
        for (var current = ex; current is not null; current = current.InnerException)
        {
            var msg = current.Message;
            if (string.IsNullOrEmpty(msg))
                continue;

            // Ollama: "the input length exceeds the context length"
            // OpenAI / Azure OpenAI: "maximum context length", "too many tokens"
            if (msg.Contains("context length", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("too many tokens", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("token limit", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("input is too long", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Splits <paramref name="text"/> into chunks of at most <paramref name="maxChars"/>,
    /// breaking on the last newline within each window when possible.
    /// </summary>
    internal static List<string> ChunkText(string text, int maxChars)
    {
        var chunks = new List<string>();
        var start = 0;

        while (start < text.Length)
        {
            var end = Math.Min(start + maxChars, text.Length);

            // Try to break on a newline boundary to avoid splitting mid-sentence.
            if (end < text.Length)
            {
                var newline = text.LastIndexOf('\n', end - 1, end - start);
                if (newline > start)
                    end = newline + 1; // include the newline in this chunk
            }

            chunks.Add(text[start..end]);
            start = end;
        }

        return chunks;
    }

    private async Task TryMarkErrorAsync(string conversationId, CancellationToken ct)
    {
        try
        {
            await repository.UpdateProcessingStatusAsync(
                conversationId,
                ConversationProcessingStatus.EmbeddingError,
                ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not update EmbeddingError status for conversation {Id}.", conversationId);
        }
    }
}
