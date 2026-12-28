using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace SharpLink.Transport.Quic.Tests;

// Observe the established TCP connection without replacing certificate validation
// or adding another network stream. Only startup events are used for evidence.
internal sealed class ProbeTlsLog : ILoggerFactory, ILogger
{
    internal ConcurrentQueue<string> Suites { get; } = new();

    public ILogger CreateLogger(string categoryName) => this;
    public void AddProvider(ILoggerProvider provider) => throw new NotSupportedException();
    public void Dispose() { }
    public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Information;
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (eventId.Id != SharpLink.Abstractions.LogEvents.Transport.TlsEstablished ||
            state is not IEnumerable<KeyValuePair<string, object?>> fields)
            return;

        var tls13 = false;
        string? suite = null;
        foreach (var (name, value) in fields)
        {
            if (name == "Protocol" && value is System.Security.Authentication.SslProtocols.Tls13)
                tls13 = true;
            if (name == "CipherSuite" && value is System.Net.Security.TlsCipherSuite cipher)
                suite = cipher.ToString();
        }
        if (tls13 && suite is not null)
            Suites.Enqueue(suite);
    }
}
