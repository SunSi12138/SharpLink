using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Text.Json.Serialization;
using SharpLink.Abstractions;
using SharpLink.Runtime;

namespace SharpLink.Benchmarks;

// Capture only preallocated counters on measurement threads. Other instruments are
// enabled, not polled. No tag copying, Task adapters, string formatting or exporter.
internal sealed class RpcAllocationMeterWitness : IDisposable
{
    private readonly MeterListener _listener = new();
    private readonly List<Instrument> _instruments = new();
    private readonly bool _enabled;
    private readonly long _contractId;
    private readonly long _methodId;
    private readonly Side _client = new();
    private readonly Side _server = new();
    private readonly bool _retryOutcomes;
    private long _retries;
    private long _attempts;
    private long _unexpected;
    private bool _otherObserver;

    internal RpcAllocationMeterWitness(bool enabled)
        : this(enabled, typeof(IRpcAllocationBaseline), nameof(IRpcAllocationBaseline.AddAsync)) { }

    internal RpcAllocationMeterWitness(bool enabled, Type contractType, string methodName, bool retryOutcomes = false)
    {
        _retryOutcomes = retryOutcomes;
        _enabled = enabled;
        var load = SharpLinkAssemblyManifestLoader.TryLoad(contractType.Assembly, out var manifest);
        if (!load.Succeeded)
            throw new InvalidOperationException("Cannot resolve the prepared RPC metric identity.");
        var contract = manifest!.Contracts.Single(c => c.ContractType == contractType);
        _contractId = contract.ContractId;
        _methodId = contract.Methods.Single(m => m.Name == methodName).MethodId;
        var meter = SharpLinkTelemetry.Meter;
        _listener.InstrumentPublished = (instrument, owner) =>
        {
            if (!ReferenceEquals(instrument.Meter, meter))
                return;
            _otherObserver |= instrument.Enabled;
            _instruments.Add(instrument);
            if (_enabled)
                owner.EnableMeasurementEvents(instrument);
        };
        _listener.SetMeasurementEventCallback<long>(OnLong);
        _listener.SetMeasurementEventCallback<double>(OnDouble);
        try
        {
            _listener.Start();
            if (_otherObserver || _instruments.Count == 0 || !IsValidMode())
                throw new InvalidOperationException("M01 requires its own exclusive Meter mode and no Activity listeners.");
        }
        catch
        {
            _listener.Dispose();
            throw;
        }
    }

    internal int InstrumentCount => _instruments.Count;

    internal bool IsValidMode() => IsValidMode(null);

    internal bool IsValidMode(RpcRetryActivityWitness? activity)
    {
        if (activity is null
                ? SharpLinkTelemetry.ClientActivitySource.HasListeners() || SharpLinkTelemetry.ServerActivitySource.HasListeners()
                : !_enabled || !_retryOutcomes || !activity.IsAttached)
            return false;
        if (SharpLinkTelemetry.ClientCallsEnabled != _enabled || SharpLinkTelemetry.ServerCallsEnabled != _enabled)
            return false;
        foreach (var instrument in _instruments)
            if (instrument.Enabled != _enabled)
                return false;
        return true;
    }

    private void OnLong(Instrument instrument, long value, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state)
    {
        switch (instrument.Name)
        {
            case "sharplink.client.attempts":
                if (value == 1 && tags.IsEmpty)
                    Interlocked.Increment(ref _attempts);
                else
                    Interlocked.Increment(ref _unexpected);
                return;
            case "sharplink.client.retries":
                if (_retryOutcomes && value == 1 && tags.IsEmpty)
                    Interlocked.Increment(ref _retries);
                else
                    Interlocked.Increment(ref _unexpected);
                return;
            case "sharplink.calls.failed":
                var failed = MatchCallTags(tags, withStatus: true, out var unavailable);
                if (failed is not null && unavailable && value == 1)
                    Interlocked.Increment(ref failed.FailedUnavailable);
                else
                    Interlocked.Increment(ref _unexpected);
                return;
            case "sharplink.calls.abandoned":
            case "sharplink.resource_exhausted":
            case "sharplink.responses.late_dropped":
                Interlocked.Increment(ref _unexpected);
                return;
            case "sharplink.calls.started":
            case "sharplink.calls.completed":
            case "sharplink.calls.active":
                break;
            default:
                return;
        }

        var side = MatchCallTags(tags, withStatus: false, out _);
        if (side is null)
            return;
        switch (instrument.Name)
        {
            case "sharplink.calls.started" when value == 1:
                Interlocked.Increment(ref side.Started);
                break;
            case "sharplink.calls.completed" when value == 1:
                Interlocked.Increment(ref side.Completed);
                break;
            case "sharplink.calls.active" when value == 1:
                Interlocked.Increment(ref side.ActiveAdded);
                break;
            case "sharplink.calls.active" when value == -1:
                Interlocked.Increment(ref side.ActiveRemoved);
                break;
            default:
                Interlocked.Increment(ref _unexpected);
                break;
        }
    }

    private void OnDouble(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state)
    {
        if (instrument.Name != "sharplink.calls.duration")
            return;
        var side = MatchCallTags(tags, withStatus: true, out var unavailable);
        if (side is null)
            return;
        if (!double.IsFinite(value) || value < 0)
            Interlocked.Increment(ref _unexpected);
        else if (unavailable)
            Interlocked.Increment(ref side.UnavailableDuration);
        else
            Interlocked.Increment(ref side.Duration);
    }

    private Side? MatchCallTags(ReadOnlySpan<KeyValuePair<string, object?>> tags, bool withStatus, out bool unavailable)
    {
        string? sideName = null;
        object? contract = null;
        object? method = null;
        string? status = null;
        foreach (var tag in tags)
        {
            switch (tag.Key)
            {
                case "rpc.side": sideName = tag.Value as string; break;
                case "rpc.sharplink.contract_id": contract = tag.Value; break;
                case "rpc.sharplink.method_id": method = tag.Value; break;
                case "rpc.sharplink.status": status = tag.Value as string; break;
            }
        }

        var side = sideName switch { "client" => _client, "server" => _server, _ => null };
        unavailable = _retryOutcomes && withStatus && status == "Unavailable";
        if (side is null || tags.Length != (withStatus ? 4 : 3) ||
            contract is not long contractId || contractId != _contractId ||
            method is not long methodId || methodId != _methodId ||
            (withStatus ? status != "Ok" && !unavailable : status is not null))
        {
            Interlocked.Increment(ref _unexpected);
            return null;
        }

        // Every measurement in this prepared profile must use the same boxes on
        // its side. CompareExchange is allocation-free even on concurrent first use.
        var oldContract = Interlocked.CompareExchange(ref side.Contract, contract, null);
        var oldMethod = Interlocked.CompareExchange(ref side.Method, method, null);
        if ((oldContract is not null && !ReferenceEquals(oldContract, contract)) ||
            (oldMethod is not null && !ReferenceEquals(oldMethod, method)))
            Interlocked.Increment(ref _unexpected);
        return side;
    }

    internal RpcMeterReceipt Capture() => new(_client.Capture(), _server.Capture(),
        Volatile.Read(ref _attempts), Volatile.Read(ref _unexpected), Volatile.Read(ref _retries));

    public void Dispose() => _listener.Dispose();

    private sealed class Side
    {
        internal object? Contract;
        internal object? Method;
        internal long Started;
        internal long Completed;
        internal long ActiveAdded;
        internal long ActiveRemoved;
        internal long Duration;
        internal long FailedUnavailable;
        internal long UnavailableDuration;

        internal RpcMeterSideReceipt Capture() => new(Volatile.Read(ref Started), Volatile.Read(ref Completed),
            Volatile.Read(ref ActiveAdded), Volatile.Read(ref ActiveRemoved), Volatile.Read(ref Duration),
            Volatile.Read(ref FailedUnavailable), Volatile.Read(ref UnavailableDuration));
    }
}

internal readonly record struct RpcMeterSideReceipt(long Started, long Completed, long ActiveAdded, long ActiveRemoved, long Duration,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] long FailedUnavailable = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] long UnavailableDuration = 0)
{
    internal RpcMeterSideReceipt Since(RpcMeterSideReceipt before) => new(Started - before.Started,
        Completed - before.Completed, ActiveAdded - before.ActiveAdded, ActiveRemoved - before.ActiveRemoved,
        Duration - before.Duration, FailedUnavailable - before.FailedUnavailable,
        UnavailableDuration - before.UnavailableDuration);

    internal bool Matches(int count, int failed = 0) => Started == count && Completed == count - failed &&
        ActiveAdded == count && ActiveRemoved == count && Duration == count - failed &&
        FailedUnavailable == failed && UnavailableDuration == failed;
}

internal readonly record struct RpcMeterReceipt(RpcMeterSideReceipt Client, RpcMeterSideReceipt Server, long Attempts, long Unexpected,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] long Retries = 0)
{
    internal RpcMeterReceipt Since(RpcMeterReceipt before) => new(Client.Since(before.Client),
        Server.Since(before.Server), Attempts - before.Attempts, Unexpected - before.Unexpected, Retries - before.Retries);

    internal bool Matches(int count) => Client.Matches(count) && Server.Matches(count) &&
        Attempts == count && Unexpected == 0 && Retries == 0;

    internal bool MatchesRetry(int logical, int successes) => Attempts == 2 * logical && Retries == logical &&
        Unexpected == 0 && Client.Matches(logical, logical - successes) &&
        Server.Matches(2 * logical, 2 * logical - successes);
}
