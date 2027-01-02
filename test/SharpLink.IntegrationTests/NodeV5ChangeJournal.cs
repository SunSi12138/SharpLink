using System.Collections.Concurrent;
using System.Text.Json;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    // TUnit attaches console output to the individual test, including its
    // generated ID and argument list. Keep observations in memory until the
    // fixture exits so that no formatter or console runs inside a barrier.
    private sealed class ChangeJournal : IDisposable
    {
        private static readonly AsyncLocal<ChangeJournal?> Active = new();
        private readonly ConcurrentQueue<Entry> _entries = new();
        private int _sequence;

        private sealed record Entry(int Order, string Step, object? Data);

        internal ChangeJournal()
        {
            Check(Current == null, "Nested change journals would misattribute a test observation.");
            var metadata = TUnit.Core.TestContext.Current!.Metadata;
            Step("case", new { metadata.TestDetails.Identity.TestId, metadata.DisplayName });
            Active.Value = this;
        }

        internal static ChangeJournal? Current => Active.Value;

        // Capture only scalar snapshots. Never keep the handle, provider,
        // exception or retirement alive through the evidence collector.
        internal void Step(string step, object? data = null)
            => _entries.Enqueue(new(Interlocked.Increment(ref _sequence), step, data));

        internal void Stamp(string step, RpcChangeRevision revision) => Step(step, revision);

        private static object Snapshot(Retirement retirement) => new
        {
            retirement.RemainingCalls,
            retirement.RemainingStreams,
            retirement.ReferencesReleased,
            Status = retirement.WhenReleased.Status.ToString()
        };

        internal void Drain(string step, Retirement retirement) => Step(step, Snapshot(retirement));

        internal void Receipt(string step, ChangeReceipt? receipt)
            => Step(step, receipt == null ? null : new
            {
                receipt.OperationId,
                receipt.RevisionStamp,
                AffectedContracts = receipt.AffectedContracts.ToArray(),
                Retirement = Snapshot(receipt.Retirement)
            });

        internal void Error(string step, Exception error) => Step(step, new
        {
            Type = error.GetType().Name,
            Code = error switch
            {
                RpcChangeException change => change.Code.ToString(),
                SharpLinkException rpc => rpc.Code.ToString(),
                _ => null
            },
            Cancelled = error is OperationCanceledException cancellation &&
                cancellation.CancellationToken.IsCancellationRequested
        });

        internal void Published(object value, bool useTry)
        {
            var step = useTry ? "tryResult" : "directResult";
            switch (value)
            {
                case ChangeReceipt receipt: Receipt(step, receipt); break;
                case RpcRegistration service: Stamp(step, service.RevisionStamp); break;
                case RpcRollout rollout: Stamp(step, rollout.RevisionStamp); break;
                case RpcTarget target: Stamp(step, target.RevisionStamp); break;
                default: Step(step, value.GetType().Name); break;
            }
        }

        public void Dispose()
        {
            Active.Value = null;
            Console.WriteLine("RPC_CHANGE_V1 " + JsonSerializer.Serialize(_entries.OrderBy(item => item.Order)));
        }
    }
}
