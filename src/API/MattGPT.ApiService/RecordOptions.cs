namespace MattGPT.ApiService;

/// <summary>
/// Configuration for conversation record generation (ADR-017). Bound from the <c>"Record"</c>
/// configuration section.
/// </summary>
public class RecordOptions
{
    public const string SectionName = "Record";

    /// <summary>
    /// Maximum characters in a single record-generation prompt. A conversation whose whole transcript
    /// fits is recorded in one call; a longer one is read in windows of this size (less the notes
    /// taken so far), with a checkpoint after each. The default (~3,000 tokens) is safe for small local
    /// models. Raise it for models with a large context, so more conversations fit in one call and
    /// long ones need fewer windows.
    /// </summary>
    public int MaxPromptChars { get; set; } = 12_000;
}
