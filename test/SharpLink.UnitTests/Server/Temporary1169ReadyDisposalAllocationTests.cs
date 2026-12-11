using System.IO;
using System.Threading.Tasks.Sources;
using Microsoft.Extensions.DependencyInjection;
using SharpLink.Server;

namespace SharpLink.UnitTests.Server;

public sealed class Temporary1169ReadyDisposalAllocationTests
{
    [Test]
    public void CompareTheOnlyDisposalReceiptInMatchedOrder()
    {
        var scope = new HeldAsyncScope();
        var instance = new object();
        const int count = 65_536;
        for (var i = 0; i < 8192; i++)
        {
            Consume(false);
            Consume(true);
        }
        var a1 = Arm(false);
        var b1 = Arm(true);
        var b2 = Arm(true);
        var a2 = Arm(false);
        if (!(a1 > b1 && a2 > b2))
            throw new InvalidOperationException("the genuinely pending private ready receipt must remove an allocation in both orders");
        var receipt = $"READY_DISPOSAL_RECEIPT count={count} A1={a1} B1={b1} B2={b2} A2={a2}";
        File.WriteAllText(Environment.GetEnvironmentVariable("SHARPLINK_READY_ALLOCATION_RECEIPT")!, receipt);

        long Arm(bool usePool)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < count; i++)
                Consume(usePool);
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }

        void Consume(bool usePool)
        {
            scope.Prepare();
            var lease = new ServiceLease(instance, scope);
            var receipt = SharpLinkServer.ConsumeDeferredServiceScope(default, lease, canPoolDisposal: usePool);
            if (receipt.IsCompleted)
                throw new InvalidOperationException("the disposable scope must really suspend");
            scope.Publish();
            if (!receipt.IsCompleted)
                throw new InvalidOperationException("the micro witness must publish and consume on one thread");
            receipt.GetAwaiter().GetResult();
            if (scope.GetCount != 1)
                throw new InvalidOperationException("the provider must be consumed once before retiring the receipt");
        }
    }

    private sealed class HeldAsyncScope : IServiceScope, IAsyncDisposable, IValueTaskSource
    {
        private ManualResetValueTaskSourceCore<bool> _source;
        internal int GetCount { get; private set; }
        public IServiceProvider ServiceProvider => throw new InvalidOperationException("unused provider");
        public void Dispose() => throw new InvalidOperationException("expected async disposal only");
        public ValueTask DisposeAsync() => new(this, _source.Version);
        internal void Publish() => _source.SetResult(true);
        internal void Prepare() { GetCount = 0; _source.Reset(); }
        public ValueTaskSourceStatus GetStatus(short token) => _source.GetStatus(token);
        public void OnCompleted(Action<object?> continuation, object? state, short token,
            ValueTaskSourceOnCompletedFlags flags) => _source.OnCompleted(continuation, state, token, flags);
        public void GetResult(short token)
        {
            ++GetCount;
            _source.GetResult(token);
        }
    }
}