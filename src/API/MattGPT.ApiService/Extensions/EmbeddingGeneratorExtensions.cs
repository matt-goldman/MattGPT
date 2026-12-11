using Microsoft.Extensions.AI;

namespace MattGPT.ApiService.Extensions;

public static class EmbeddingGeneratorExtensions
{
    /// <summary>
    /// The model the generator embeds with, as it reports it in its <see cref="EmbeddingGeneratorMetadata"/>,
    /// or <c>null</c> when it does not report one.
    /// </summary>
    /// <remarks>
    /// Read from the generator rather than from <c>LLM:EmbeddingModelId</c>, because the generator is what
    /// actually produced the vectors: with an Aspire connection (e.g. <c>LLM:EmbeddingConnectionName</c>)
    /// the model comes from the connection string, and the configured id may be unset or name the chat model.
    /// Indexing and retrieval must read it the same way for their values to be comparable.
    /// </remarks>
    public static string? GetModelId(this IEmbeddingGenerator generator)
        => generator.GetService<EmbeddingGeneratorMetadata>()?.DefaultModelId is { } id && !string.IsNullOrWhiteSpace(id)
            ? id
            : null;
}
