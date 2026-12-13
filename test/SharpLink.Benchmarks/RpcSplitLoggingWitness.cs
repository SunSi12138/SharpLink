using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace SharpLink.Benchmarks;

// Server-only observer for a single connection and recovered c1 RetryAsync.
// A scoped request is a physical dispatch, not a logical call. No message,
// argument, exception, identifier or fingerprint is included in a receipt.
internal sealed class RpcSplitLoggingWitness : ILoggerProvider, ILogger
{
    private const string Category = "SharpLink.Server.SharpLinkServer";
    private const string RequestTemplate = "RequestId:{RequestId}";
    private const string SessionTemplate = "SessionId:{SessionId}";
    private static readonly object Marker = new();
    private readonly object _gate = new();
    private readonly AsyncLocal<Scope?> _ambient = new();
    private readonly byte[] _salt = RandomNumberGenerator.GetBytes(32);
    private readonly HashSet<Guid> _seen = new();
    private readonly bool _capture;
    private ILogger? _logger;
    private Scope? _session;
    private Guid _connection;
    private int _sessionStarts, _sessionStops, _requests, _releases, _markers;
    private int _start, _expected, _nested, _invalid;
    private bool _activated, _reused;
    private Phase _phase;

    private enum Phase { Activating, Measuring, Reuse, Ended }

    internal readonly record struct Receipt(bool CaptureScopes, int ProviderMarkers, int PhysicalEntries,
        int RequestsStarted, int DistinctRequests, int Nested, int RequestsDisposed, int Remaining);

    internal RpcSplitLoggingWitness(bool captureScopes) => _capture = captureScopes;

    internal ILoggerFactory CreateFactory()
    {
        Require(_logger is null);
        var factory = LoggerFactory.Create(builder =>
        {
            builder.ClearProviders().SetMinimumLevel(LogLevel.Information).AddProvider(this);
            builder.Services.Configure<LoggerFilterOptions>(options => options.CaptureScopes = _capture);
        });
        _logger = factory.CreateLogger(Category);
        return factory;
    }

    ILogger ILoggerProvider.CreateLogger(string categoryName) =>
        categoryName == Category ? this : NullLogger.Instance;

    bool ILogger.IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information && logLevel < LogLevel.None;

    void ILogger.Log<TState>(LogLevel level, EventId id, TState state, Exception? error,
        Func<TState, Exception?, string> formatter)
    {
        // Do not render, inspect or retain application log state.
        if (level == LogLevel.Information && ReferenceEquals(state, Marker))
            Interlocked.Increment(ref _markers);
    }

    private void ProveProvider(int expected)
    {
        _logger!.Log(LogLevel.Information, default, Marker, null, static (_, _) => string.Empty);
        Require(Volatile.Read(ref _markers) == expected);
    }

    // Equality only for the current process and window. Collision rejects evidence.
    private Guid Fingerprint(ReadOnlySpan<byte> bytes)
    {
        Span<byte> digest = stackalloc byte[32];
        HMACSHA256.HashData(_salt, bytes, digest);
        return new Guid(digest[..16]);
    }

    private Guid Identity(string id) => Fingerprint(MemoryMarshal.AsBytes(id.AsSpan()));

    IDisposable? ILogger.BeginScope<TState>(TState state)
    {
        lock (_gate)
        {
            if (!_capture || _phase == Phase.Ended ||
                state is not IReadOnlyList<KeyValuePair<string, object?>> { Count: 2 } fields ||
                fields[1].Key != "{OriginalFormat}")
                return Reject();
            var parent = _ambient.Value;
            var field = fields[0];
            if (field is { Key: "SessionId", Value: string { Length: > 0 } id } &&
                fields[1].Value is SessionTemplate && parent is null && _sessionStarts == 0 &&
                _phase == Phase.Activating)
            {
                _connection = Identity(id);
                _sessionStarts++;
                return _ambient.Value = _session = new Scope(this, null);
            }
            if (field is not { Key: "RequestId", Value: long request } || request <= 0 ||
                fields[1].Value is not RequestTemplate || parent is null || parent != _session || parent.Closed)
                return Reject();
            if (_phase == Phase.Measuring)
            {
                var value = MemoryMarshal.AsBytes(new ReadOnlySpan<long>(in request));
                if (_seen.Count >= _expected || !_seen.Add(Fingerprint(value)))
                    return Reject();
                _nested++;
            }
            _requests++;
            return _ambient.Value = new Scope(this, parent);
        }
    }

    private IDisposable? Reject()
    {
        _invalid++;
        return null;
    }

    private sealed class Scope(RpcSplitLoggingWitness owner, Scope? parent) : IDisposable
    {
        internal readonly Scope? Parent = parent;
        internal bool Closed;
        public void Dispose() => owner.Close(this);
    }

    private void Close(Scope scope)
    {
        lock (_gate)
        {
            if (scope.Closed)
            {
                Reject();
                return;
            }
            scope.Closed = true;
            // Detached dispatch can release from another context. The physical
            // lease, not the ambient frame on that continuation, owns disposal.
            if (_ambient.Value == scope)
                _ambient.Value = scope.Parent;
            if (scope == _session)
            {
                if (_phase != Phase.Reuse || _requests != _releases)
                    Reject();
                _sessionStops++;
            }
            else
                _releases++;
        }
    }

    internal bool RequestsDrained
    {
        get { lock (_gate) return _requests == _releases; }
    }

    // Use the existing activation and reuse response hook. Neither
    // observation is a substitute for the two physical entries per measured key.
    internal void VerifyAmbient()
    {
        lock (_gate)
        {
            var frame = _ambient.Value;
            Require((_phase is Phase.Activating or Phase.Reuse) &&
                (_capture ? frame is { Closed: false, Parent: { Closed: false } } && frame.Parent == _session : frame is null));
            if (_phase == Phase.Activating)
                _activated = true;
            else
                _reused = true;
        }
    }

    private void RequireReady(string sessionId)
    {
        Require(_invalid == 0 && _requests == _releases && _sessionStops == 0 &&
            (_capture ? _sessionStarts == 1 && _session is { Closed: false } && _connection == Identity(sessionId)
                      : _sessionStarts == 0 && _requests == 0));
    }

    internal void BeginWindow(string sessionId, int logicalCount)
    {
        ProveProvider(1);
        lock (_gate)
        {
            Require(_phase == Phase.Activating && _activated && logicalCount > 0 && !string.IsNullOrEmpty(sessionId));
            if (!_capture)
                _connection = Identity(sessionId);
            RequireReady(sessionId);
            _expected = checked(2 * logicalCount);
            _seen.EnsureCapacity(_expected);
            _start = _requests;
            _phase = Phase.Measuring;
        }
    }

    // Invoke only after the existing key/attempt/outcome and Session checks.
    internal Receipt EndWindow(string sessionId, int physicalEntries)
    {
        ProveProvider(2);
        lock (_gate)
        {
            Require(_phase == Phase.Measuring && physicalEntries == _expected && _connection == Identity(sessionId));
            RequireReady(sessionId);
            int started = _requests - _start, disposed = _releases - _start;
            Require(started == (_capture ? _expected : 0) && _seen.Count == started &&
                    _nested == started && disposed == started);
            _phase = Phase.Reuse;
            return new(_capture, _markers, physicalEntries, started, _seen.Count, _nested, disposed, started - disposed);
        }
    }

    // The service connection outlives the measured window; call after peer teardown.
    internal void VerifyStopped()
    {
        lock (_gate)
        {
            Require(_phase == Phase.Reuse && _reused && _markers == 2 && _invalid == 0 && _requests == _releases &&
                    _sessionStarts == _sessionStops && _sessionStops == (_capture ? 1 : 0));
            _phase = Phase.Ended;
        }
    }

    private static void Require(bool condition)
    {
        if (!condition)
            throw new InvalidOperationException("Logging scope witness was incomplete or inconsistent.");
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _seen.Clear();
            CryptographicOperations.ZeroMemory(_salt);
        }
    }
}
