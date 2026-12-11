using MattGPT.ApiService.Services;

namespace MattGPT.ApiService.Tests;

public class BenchmarkLogTests
{
    [Fact]
    public void Hash_IsSha256OfTheTextAsLowercaseHex()
    {
        // Pinned against the SHA-256 of "query" so the algorithm cannot drift silently between runs:
        // a benchmark joins rows across runs on this hash, and a change would orphan every earlier row.
        Assert.Equal(
            "a8b771920b8319e47251d1360f5e880bc18e8d329b0f0d003ea3c7e615558947",
            BenchmarkLog.Hash("query"));
    }

    [Fact]
    public void Hash_IgnoresLeadingAndTrailingWhitespace()
    {
        Assert.Equal(BenchmarkLog.Hash("query"), BenchmarkLog.Hash("  query  "));
        Assert.Equal(BenchmarkLog.Hash("query"), BenchmarkLog.Hash("\tquery\n"));
    }

    [Fact]
    public void Hash_DiffersForDifferentText()
    {
        Assert.NotEqual(BenchmarkLog.Hash("query"), BenchmarkLog.Hash("The query"));
    }
}
