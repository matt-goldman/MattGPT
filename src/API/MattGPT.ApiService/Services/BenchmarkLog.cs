using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;

namespace MattGPT.ApiService.Services;

/// <summary>
/// The benchmark log rows, for comparing embedding and reranking setups across runs: one row per
/// retrieval (<see cref="LogRetrieval"/>) and one per chat request (<see cref="LogChat"/>), joined
/// by the question's hash. A row carries a run label (<see cref="Contracts.RagOptions.BenchmarkRunLabel"/>),
/// hashes — never the question's or the conversations' text — and, for a retrieval, the conversation
/// ids before and after reranking. Rows are logged only when a run label is configured.
/// </summary>
internal static class BenchmarkLog
{
    /// <summary>
    /// The hash that identifies a question or a search string across runs: SHA-256 of the text trimmed
    /// of leading and trailing whitespace, as lowercase hex. The same text always hashes the same, so
    /// rows from different runs can be joined on it without the text ever being logged.
    /// </summary>
    public static string Hash(string text)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.Trim())));

    /// <summary>
    /// Logs one retrieval: the candidates the embedding search produced, in order, and the ids in the
    /// order they ended in after reranking (or, without reranking, after filtering). The question hash
    /// identifies the user's question — the turn's stable identity across runs — and the search hash
    /// the exact string that was embedded; the two differ when the search string is a rewrite of the
    /// question, as on the tool path.
    /// </summary>
    public static void LogRetrieval(
        ILogger logger, string runLabel, string questionHash, string searchHash,
        IReadOnlyList<string> beforeReranking, IReadOnlyList<string> afterReranking)
        => logger.LogInformation(
            "Benchmark retrieval: Run={RunLabel} QuestionHash={QuestionHash} SearchHash={SearchHash} "
            + "BeforeReranking=[{BeforeReranking}] AfterReranking=[{AfterReranking}]",
            runLabel, questionHash, searchHash,
            string.Join(",", beforeReranking), string.Join(",", afterReranking));

    /// <summary>
    /// Logs one chat request: the same question hash as the turn's retrieval rows, and the prompt's
    /// token count as the model reported it. Null when the provider did not report usage.
    /// </summary>
    public static void LogChat(ILogger logger, string runLabel, string questionHash, long? promptTokens)
        => logger.LogInformation(
            "Benchmark chat: Run={RunLabel} QuestionHash={QuestionHash} PromptTokens={PromptTokens}",
            runLabel, questionHash, promptTokens);
}
