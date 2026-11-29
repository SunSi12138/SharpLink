using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.CompilerServices;

namespace SharpLink.T01OneWayPilot;

internal sealed class OfferLedger
{
    private readonly long[] _submit;
    private readonly long[] _local;
    private readonly long[] _entry;
    private readonly long[] _delivery;

    internal OfferLedger(int offers)
    {
        _submit = Touch(offers);
        _local = Touch(offers);
        _entry = Touch(offers);
        _delivery = Touch(offers);
    }

    private static long[] Touch(int count)
    {
        var row = new long[count];
        Array.Fill(row, -1);
        Array.Clear(row);
        return row;
    }

    internal void Submitted(int id, long when) => _submit[id] = when;
    internal void LocalCompletion(int id, long when) => _local[id] = when;

    internal bool Delivered(long sequence, long entered, long delivered)
    {
        if ((ulong)sequence >= (ulong)_entry.Length)
            return false;
        var id = (int)sequence;
        if (Interlocked.CompareExchange(ref _entry[id], entered, 0) != 0)
            return false;
        Volatile.Write(ref _delivery[id], delivered);
        return true;
    }

    internal readonly record struct Scores(int Planned, int Matched, int MissedSlots, int BadRecords,
        long? CallerCompletionP99Ticks, long? SubmitToEntryP99Ticks, long? SubmitToDeliveryP99Ticks,
        long? IntendedToDeliveryP99ForMatchedTicks, long? FullOfferedPopulationP99Ticks,
        long? SubmitSlipP99Ticks, int HeldOffers, long? MinimumSelectedHoldTicks)
    {
        public double? CallerCompletionP99Microseconds => Microseconds(CallerCompletionP99Ticks);
        public double? SubmitToEntryP99Microseconds => Microseconds(SubmitToEntryP99Ticks);
        public double? SubmitToDeliveryP99Microseconds => Microseconds(SubmitToDeliveryP99Ticks);
        public double? IntendedToDeliveryP99ForMatchedMicroseconds => Microseconds(IntendedToDeliveryP99ForMatchedTicks);
        public double? FullOfferedPopulationP99Microseconds => Microseconds(FullOfferedPopulationP99Ticks);
        public double? SubmitSlipP99Microseconds => Microseconds(SubmitSlipP99Ticks);
        private static double? Microseconds(long? ticks) => ticks * (1_000_000d / Stopwatch.Frequency);
    }

    internal Scores Score(int first, int planned, long start, int offersPerTick, bool positive)
    {
        var caller = new long[planned];
        var ingress = new long[planned];
        var receiver = new long[planned];
        var intendedReceiver = new long[planned];
        var slip = new long[planned];
        var matched = 0;
        var missed = 0;
        var bad = 0;
        var held = 0;
        long? minHeld = null;
        for (var slot = 0; slot < planned; slot++)
        {
            var id = first + slot;
            var intended = Intended(start, slot, offersPerTick);
            var submit = _submit[id];
            var local = _local[id];
            var entry = Volatile.Read(ref _entry[id]);
            var delivery = Volatile.Read(ref _delivery[id]);
            if (submit == 0 && local == 0 && entry == 0 && delivery == 0)
            {
                missed++;
                continue;
            }
            if (submit < intended || local < submit || entry < submit || delivery < entry ||
                submit == 0 || local == 0 || entry == 0 || delivery == 0)
            {
                bad++;
                continue;
            }
            caller[matched] = local - submit; // Keep distinct: local completion can precede OR follow delivery.
            ingress[matched] = entry - submit;
            receiver[matched] = delivery - submit;
            intendedReceiver[matched] = delivery - intended;
            slip[matched] = submit - intended;
            matched++;
            if (positive && id % 25 == 0)
            {
                held++;
                minHeld = Math.Min(minHeld ?? long.MaxValue, delivery - entry);
            }
        }

        var intendedP99 = P99(intendedReceiver, matched);
        return new(planned, matched, missed, bad, P99(caller, matched), P99(ingress, matched),
            P99(receiver, matched), intendedP99, matched == planned ? intendedP99 : null,
            P99(slip, matched), held, minHeld);
    }

    // A slot in the burst is intended at its twenty-ms tick opening. Missing or invalid
    // slots keep their own IDs and zero marks; the caller cannot shift later IDs to fill them.
    private static long Intended(long start, int slot, int offersPerTick) =>
        start + (long)(slot / offersPerTick) * Stopwatch.Frequency / 50;

    private static long? P99(long[] values, int n)
    {
        if (n == 0)
            return null;
        Array.Sort(values, 0, n);
        return values[(int)((99L * n + 99) / 100) - 1];
    }

    internal void WriteRaw(string path, int first, int planned, long start, int offersPerTick)
    {
        // File creation, encoding and compression are after the transport and CPU endpoints.
        using var file = new FileStream(path, FileMode.CreateNew);
        using var compressed = new GZipStream(file, CompressionLevel.Fastest);
        using var w = new BinaryWriter(compressed);
        w.Write(0x54303152); // binary schema marker, little endian
        w.Write(1);
        w.Write(Stopwatch.Frequency);
        w.Write(planned);
        for (var slot = 0; slot < planned; slot++)
        {
            var id = first + slot;
            w.Write((long)id);
            w.Write(Intended(start, slot, offersPerTick));
            w.Write(_submit[id]);
            w.Write(_local[id]);
            w.Write(Volatile.Read(ref _entry[id]));
            w.Write(Volatile.Read(ref _delivery[id]));
        }
    }

    internal static void SelfTest()
    {
        const int offers = 100;
        var ms = Stopwatch.Frequency / 1_000;
        var start = 20L * ms;
        Scores Run(bool positive, bool miss)
        {
            var log = new OfferLedger(offers);
            for (var id = 0; id < offers; id++)
            {
                if (miss && id == 99)
                    continue;
                log.Submitted(id, start + ms);
                log.LocalCompletion(id, start + 2 * ms);
                var entry = start + 3 * ms;
                var delivered = entry + (positive && id % 25 == 0 ? 2 * ms : 0);
                if (!log.Delivered(id, entry, delivered) || log.Delivered(id, entry, delivered))
                    throw new InvalidOperationException("Stable ID duplicate control failed.");
            }
            return log.Score(0, offers, start, offers, positive);
        }
        var usual = Run(false, false);
        var delayed = Run(true, false);
        var incomplete = Run(false, true);
        if (usual.CallerCompletionP99Ticks != delayed.CallerCompletionP99Ticks ||
            delayed.SubmitToDeliveryP99Ticks - usual.SubmitToDeliveryP99Ticks != 2 * ms ||
            delayed.HeldOffers != 4 || delayed.MinimumSelectedHoldTicks != 2 * ms ||
            incomplete.MissedSlots != 1 || incomplete.FullOfferedPopulationP99Ticks is not null)
            throw new InvalidOperationException("Known receiver-tail and missing-offer controls failed.");
        Console.WriteLine("PASS: stable IDs, duplicate rejection, +2 ms known receiver-timestamp P99, caller unchanged, missed offers censored (synthetic).");
    }

    // Calibration is diagnostic; no raw quantile or CPU figure is adjusted by these samples.
    internal static object Calibrate()
    {
        const int n = 65_536;
        var scratch = new long[n * 4];
        _ = CalibrateLoop(scratch, false);
        _ = CalibrateLoop(scratch, true);
        var pairs = new object[6];
        for (var i = 0; i < pairs.Length; i++)
        {
            var firstTimed = i % 2 != 0;
            var first = CalibrateLoop(scratch, firstTimed);
            var second = CalibrateLoop(scratch, !firstTimed);
            pairs[i] = new { firstTimed, first, second };
        }
        return new { iterations = n, stopwatchFrequency = Stopwatch.Frequency,
            writesAndClockReadsPerTimedIteration = 4, pairs };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long CalibrateLoop(long[] row, bool timed)
    {
        var start = Stopwatch.GetTimestamp();
        if (timed)
        {
            for (var i = 0; i < row.Length; i += 4)
            {
                row[i] = Stopwatch.GetTimestamp();
                row[i + 1] = Stopwatch.GetTimestamp();
                row[i + 2] = Stopwatch.GetTimestamp();
                row[i + 3] = Stopwatch.GetTimestamp();
            }
        }
        else
        {
            for (var i = 0; i < row.Length; i += 4)
            {
                row[i] = i;
                row[i + 1] = i + 1;
                row[i + 2] = i + 2;
                row[i + 3] = i + 3;
            }
        }
        var elapsed = Stopwatch.GetTimestamp() - start;
        GC.KeepAlive(row);
        return elapsed;
    }
}
