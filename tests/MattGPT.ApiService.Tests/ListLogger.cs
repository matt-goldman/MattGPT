using Microsoft.Extensions.Logging;

namespace MattGPT.ApiService.Tests;

/// <summary>
/// An <see cref="ILogger{T}"/> that records formatted messages by level, for asserting on what a
/// service logged.
/// </summary>
internal sealed class ListLogger<T> : ILogger<T>
{
    public List<string> Warnings { get; } = [];
    public List<string> Infos { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (logLevel == LogLevel.Warning)
            Warnings.Add(formatter(state, exception));
        else if (logLevel == LogLevel.Information)
            Infos.Add(formatter(state, exception));
    }
}
