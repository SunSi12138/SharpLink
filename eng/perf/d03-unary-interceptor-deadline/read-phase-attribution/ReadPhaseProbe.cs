using System;
using System.IO;
using System.Text.Json;

namespace SharpLink.UnitTests.Runtime;

// Diagnostic-only file copied into a temporary Unit worktree. All storage is
// allocated before the original forced collection/no-GC reservation.
internal sealed class ReadPhaseProbe
{
    private const int Rounds = 10_000;
    private readonly string _name;
    private readonly string[] _boundaries;
    private readonly long[] _samples;
    private int _position;
    private int _thread;
    private bool _active;
    private bool _wrongThread;
    private bool _overflow;

    internal ReadPhaseProbe(string name, params string[] boundaries)
    {
        _name = name;
        _boundaries = boundaries;
        _samples = new long[checked(Rounds * boundaries.Length)];
    }

    internal void Start()
    {
        _thread = Environment.CurrentManagedThreadId;
        _active = true;
    }

    internal void Record()
    {
        if (!_active) return;
        if (Environment.CurrentManagedThreadId != _thread)
        {
            _wrongThread = true;
            return;
        }
        if ((uint)_position >= (uint)_samples.Length)
        {
            _overflow = true;
            return;
        }
        _samples[_position++] = GC.GetAllocatedBytesForCurrentThread();
    }

    internal void Stop() => _active = false;

    internal void Write(long before, long after, long processBefore, long processAfter,
        int gen0Before, int gen1Before, int gen2Before, long positiveBytes)
    {
        var path = Environment.GetEnvironmentVariable("SHARPLINK_READ_PHASE_OUTPUT")
            ?? throw new InvalidOperationException("diagnostic receipt directory missing");
        // Even an invalid witness is persisted, and the runner fails closed.
        var receipt = new
        {
            name = _name, rounds = Rounds, thread = _thread,
            wrongThread = _wrongThread || Environment.CurrentManagedThreadId != _thread,
            overflow = _overflow, recorded = _position, boundaries = _boundaries,
            samples = _samples, threadBefore = before, threadAfter = after,
            processBefore, processAfter, gen0Before, gen1Before, gen2Before,
            // Original helper independently verifies the no-GC region and
            // collections before it exits; these post-region counts are descriptive.
            gen0AfterRegion = GC.CollectionCount(0),
            gen1AfterRegion = GC.CollectionCount(1),
            gen2AfterRegion = GC.CollectionCount(2),
            positiveBytes
        };
        File.WriteAllText(Path.Combine(path, _name + ".phase.json"), JsonSerializer.Serialize(receipt));
    }
}
