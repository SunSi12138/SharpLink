using System;
using System.Text.Json.Serialization;
using SharpLink.Abstractions;

namespace SharpLink.Benchmarks;

// A separate, functional-only mode. The ordinary split profile still owns
// all Retry, Meter, method, connection and original typed-hook assertions.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record RpcSplitScopeEvidence(
    [property: JsonRequired] bool CaptureScopes,
    [property: JsonRequired] int ProviderMarkers,
    [property: JsonRequired] int PhysicalEntries,
    [property: JsonRequired] int RequestsStarted,
    [property: JsonRequired] int DistinctRequests,
    [property: JsonRequired] int Nested,
    [property: JsonRequired] int RequestsDisposed,
    [property: JsonRequired] int Remaining,
    [property: JsonRequired] int SessionScopeLifetimes)
{
    internal const string Off = "log-scope-off";
    internal const string On = "log-scope-on";

    // Null defers to the existing mode parser, including rejection of unknown modes.
    internal static bool? Select(string mode, bool recovered) => mode switch
    {
        Off or On when !recovered => throw new ArgumentException("Log scopes require the recovered split profile."),
        Off => false,
        On => true,
        _ => null
    };

    // Server-only; never constructed for existing modes. Check ambient scope
    // only in the two cold calls. Keep the original hook and its counters.
    internal sealed class Response(ISharpLinkResponseInterceptor<int> original, RpcSplitLoggingWitness witness,
        int canary, int reuse) : ISharpLinkResponseInterceptor<int>
    {
        public int OnResponse(int response, SharpLinkUnaryCallContext context)
        {
            if (response == canary || response == reuse)
                witness.VerifyAmbient();
            return original.OnResponse(response, context);
        }
    }

    // The server sends this extra frame only after the original Stop/Session
    // exchange and successful teardown; never put a raw identifier in this frame.
    internal static RpcSplitScopeEvidence Complete(RpcSplitLoggingWitness witness,
        RpcSplitLoggingWitness.Receipt window)
    {
        witness.VerifyStopped();
        return new(window.CaptureScopes, window.ProviderMarkers, window.PhysicalEntries, window.RequestsStarted,
            window.DistinctRequests, window.Nested, window.RequestsDisposed, window.Remaining,
            window.CaptureScopes ? 1 : 0);
    }

    // Called on the client before publishing the count-only result. Retain
    // all the normal split checks before accepting the additional observations.
    internal void Verify(bool capture, int warmup, int logical, int attempts, int unavailable)
    {
        var expected = capture ? attempts : 0;
        if (warmup != 2 || logical != 4 || attempts != 2 * logical || unavailable != logical ||
            CaptureScopes != capture || PhysicalEntries != attempts || ProviderMarkers != 2 ||
            RequestsStarted != expected || DistinctRequests != expected || Nested != expected ||
            RequestsDisposed != expected || Remaining != 0 || SessionScopeLifetimes != (capture ? 1 : 0))
            throw new InvalidOperationException("Invalid split logging evidence.");
    }
}
