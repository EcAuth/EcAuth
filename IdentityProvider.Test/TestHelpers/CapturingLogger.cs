using Microsoft.Extensions.Logging;

namespace IdentityProvider.Test.TestHelpers
{
    /// <summary>構造化ログの値（App Insights の customDimensions になるもの）を確かめるためのロガー。</summary>
    public sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<IReadOnlyDictionary<string, object?>> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (state is IEnumerable<KeyValuePair<string, object?>> values)
            {
                Entries.Add(values.ToDictionary(v => v.Key, v => v.Value));
            }
        }
    }
}
