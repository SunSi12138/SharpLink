using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using SharpPack;

namespace SharpLink.UnitTests.Runtime;

public class CodecSafetyTests
{
    [Test]
    public void EmptyRequestCodecShouldMapTrailingPayloadToDataLoss()
    {
        ExpectDataLoss(() => RpcEmptyRequestCodec.Instance.Deserialize(
            new ReadOnlySequence<byte>(new byte[] { 0xA5 })));
    }

    [Test]
    [Arguments(128 * 1024 - 1, 2)]
    [Arguments(128 * 1024, 2)]
    [Arguments(128 * 1024 + 1, 17)]
    [Arguments(1024 * 1024, 4096)]
    public void LargeByteArraysShouldFullyCopyAndDetachFromEverySegment(int length, int split)
    {
        var expected = new byte[length];
        for (var i = 0; i < expected.Length; i++)
            expected[i] = (byte)(1 + i % 251);
        var encoded = CreateLengthPrefixedPayload(length, expected);
        var first = new TestSequenceSegment(encoded.AsMemory(0, split));
        var empty = new TestSequenceSegment(ReadOnlyMemory<byte>.Empty);
        var last = new TestSequenceSegment(encoded.AsMemory(split));
        first.Append(empty);
        empty.Append(last);
        var segmented = new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
        var copied = Deserialize<byte[]>(segmented);
        var contiguous = Deserialize<byte[]>(new ReadOnlySequence<byte>(encoded));
        ExpectDataLoss(() => Deserialize<byte[]>(segmented.Slice(0, segmented.Length - 1)));
        encoded.AsSpan().Clear();
        Ensure(copied.AsSpan().SequenceEqual(expected) && contiguous.AsSpan().SequenceEqual(expected),
            "a large byte array must own every byte after decoding");
    }

    [Test]
    [Arguments(-1)]
    [Arguments(1)]
    public void LargeByteArraysRejectInconsistentSegmentOffsets(int gap)
    {
        const int length = 128 * 1024;
        var encoded = CreateLengthPrefixedPayload(length, new byte[length - gap]);
        var first = new TestSequenceSegment(encoded.AsMemory(0, 17));
        var last = new TestSequenceSegment(encoded.AsMemory(17));
        first.Append(last, gap);
        var segmented = new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
        Ensure(segmented.Length == length + sizeof(int), "the reported length must pass initial validation");
        ExpectDataLoss(() => Deserialize<byte[]>(segmented));
    }

    private static IRpcCodecProvider SCodecs => RpcSessionTestFixture.RuntimeContext.Codecs;

    [Test]
    public void FixedLengthCodecsShouldRoundTripSingleAndMultiSegmentAndRejectTruncation()
    {
        AssertFixedRoundTrip(true);
        AssertFixedRoundTrip<bool?>(false);
        AssertFixedRoundTrip<byte>(123);
        AssertFixedRoundTrip<byte?>(234);
        AssertFixedRoundTrip<sbyte>(-12);
        AssertFixedRoundTrip<sbyte?>(34);
        AssertFixedRoundTrip<short>(-1234);
        AssertFixedRoundTrip<short?>(2345);
        AssertFixedRoundTrip<ushort>(4567);
        AssertFixedRoundTrip<ushort?>(5678);
        AssertFixedRoundTrip('汉');
        AssertFixedRoundTrip<char?>('A');
        AssertFixedRoundTrip<int>(-1234567);
        AssertFixedRoundTrip<int?>(2345678);
        AssertFixedRoundTrip<uint>(3456789);
        AssertFixedRoundTrip<uint?>(4567890);
        AssertFixedRoundTrip<long>(-1234567890123);
        AssertFixedRoundTrip<long?>(2345678901234);
        AssertFixedRoundTrip<ulong>(3456789012345);
        AssertFixedRoundTrip<ulong?>(4567890123456);
        AssertFixedRoundTrip<Int128>(Int128.Parse("123456789012345678901234"));
        AssertFixedRoundTrip<Int128?>(Int128.Parse("-234567890123456789012345"));
        AssertFixedRoundTrip<UInt128>(UInt128.Parse("345678901234567890123456"));
        AssertFixedRoundTrip<UInt128?>(UInt128.Parse("456789012345678901234567"));
        AssertFixedRoundTrip(12.5f);
        AssertFixedRoundTrip<float?>(-3.25f);
        AssertFixedRoundTrip(123.5d);
        AssertFixedRoundTrip<double?>(-456.25d);
        AssertFixedRoundTrip((Half)1.5f);
        AssertFixedRoundTrip<Half?>((Half)(-2.5f));
        AssertFixedRoundTrip(123456.789m);
        AssertFixedRoundTrip<decimal?>(-98765.4321m);
        AssertFixedRoundTrip(Guid.Parse("9f183a2e-0121-4c82-9fa6-7069cfab1447"));
        AssertFixedRoundTrip<Guid?>(Guid.Parse("11d35724-1157-42c2-b15e-901955d5fc30"));
        AssertFixedRoundTrip(new DateOnly(2026, 7, 16));
        AssertFixedRoundTrip<DateOnly?>(new DateOnly(2000, 1, 2));
        AssertFixedRoundTrip(new DateTime(2026, 7, 16, 12, 34, 56, DateTimeKind.Utc));
        AssertFixedRoundTrip<DateTime?>(new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Local));
        AssertFixedRoundTrip(new DateTimeOffset(2026, 7, 16, 12, 34, 56, TimeSpan.FromHours(8)));
        AssertFixedRoundTrip<DateTimeOffset?>(new DateTimeOffset(2002, 3, 4, 5, 6, 7, TimeSpan.FromHours(-5)));
        AssertFixedRoundTrip(new TimeOnly(12, 34, 56));
        AssertFixedRoundTrip<TimeOnly?>(new TimeOnly(1, 2, 3));
        AssertFixedRoundTrip(TimeSpan.FromHours(123.5));
        AssertFixedRoundTrip<TimeSpan?>(TimeSpan.FromMilliseconds(-4567));
        AssertFixedRoundTrip(new Index(123, fromEnd: false));
        AssertFixedRoundTrip<Index?>(new Index(9, fromEnd: true));
        AssertFixedRoundTrip(new Range(new Index(1), new Index(2, fromEnd: true)));
        AssertFixedRoundTrip<Range?>(new Range(new Index(3), new Index(4)));
        AssertFixedRoundTrip(new Rune('界'));
        AssertFixedRoundTrip<Rune?>(new Rune('Z'));
    }

    [Test]
    public void PortableScalarsUseCanonicalBytesWithoutChangingClrCodecs()
    {
        var instant = new PortableTimestamp(DateTime.UnixEpoch);
        var uuid = new PortableUuid(Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"));
        AssertWire(instant, "0080B5F7F57F9F08");
        AssertWire(uuid, "00112233445566778899AABBCCDDEEFF");
        AssertWire(instant.Value, "0080B5F7F57F9F48");
        AssertWire(uuid.Value, "33221100554477668899AABBCCDDEEFF");
        AssertWire<PortableTimestamp?>(instant, "010080B5F7F57F9F08");
        AssertWire<PortableUuid?>(uuid, "0100112233445566778899AABBCCDDEEFF");
        AssertWire<PortableTimestamp?>(null, "000000000000000000");
        AssertWire<PortableUuid?>(null, "0000000000000000000000000000000000");
        AssertFixedRoundTrip(new PortableTimestamp(DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc)));
        AssertFixedRoundTrip(default(PortableTimestamp));
        Ensure(default(PortableTimestamp).Value.Kind == DateTimeKind.Utc, "default must be UTC");

        static void AssertWire<T>(T value, string hex)
        {
            var writer = new ArrayBufferWriter<byte>();
            Serialize(value, writer);
            Ensure(writer.WrittenSpan.SequenceEqual(Convert.FromHexString(hex)), $"golden vector {typeof(T)}");
            AssertFixedRoundTrip(value);
        }
    }

    [Test]
    public void PortableScalarsRejectInvalidKindsTicksAndNullableEncodings()
    {
        foreach (var kind in new[] { DateTimeKind.Unspecified, DateTimeKind.Local })
        {
            try
            {
                _ = new PortableTimestamp(new DateTime(0, kind));
                throw new InvalidOperationException("Only explicit UTC timestamps are supported.");
            }
            catch (ArgumentException error) when (error.ParamName == "value") { }
        }
        foreach (var ticks in new[] { -1L, DateTime.MaxValue.Ticks + 1, 1L << 62 })
        {
            ExpectDataLoss(() => Deserialize<PortableTimestamp>(Int64Sequence(ticks)));
            ExpectDataLoss(() => Deserialize<PortableTimestamp?>(
                CreateSegmentedSequence([1, .. Int64Sequence(ticks).ToArray()])));
        }
        AssertRejectsInvalidNullableMarker<PortableTimestamp?>(new PortableTimestamp(DateTime.UnixEpoch));
        AssertRejectsInvalidNullableMarker<PortableUuid?>(new PortableUuid(Guid.Empty));
        AssertRejectsNonCanonicalNull<PortableTimestamp?>();
        AssertRejectsNonCanonicalNull<PortableUuid?>();
    }

    [Test]
    public void FixedLengthCodecShouldHandleEmptyLeadingSegment()
    {
        var sequence = CreateSegmentedSequence([1], includeLeadingEmptySegment: true);
        Ensure(Deserialize<bool>(sequence), "bool with empty leading segment");
    }

    [Test]
    public void NullableFixedLengthCodecsShouldRoundTripNull()
    {
        AssertFixedRoundTrip<bool?>(null);
        AssertFixedRoundTrip<byte?>(null);
        AssertFixedRoundTrip<sbyte?>(null);
        AssertFixedRoundTrip<short?>(null);
        AssertFixedRoundTrip<ushort?>(null);
        AssertFixedRoundTrip<char?>(null);
        AssertFixedRoundTrip<int?>(null);
        AssertFixedRoundTrip<uint?>(null);
        AssertFixedRoundTrip<long?>(null);
        AssertFixedRoundTrip<ulong?>(null);
        AssertFixedRoundTrip<Int128?>(null);
        AssertFixedRoundTrip<UInt128?>(null);
        AssertFixedRoundTrip<float?>(null);
        AssertFixedRoundTrip<double?>(null);
        AssertFixedRoundTrip<Half?>(null);
        AssertFixedRoundTrip<decimal?>(null);
        AssertFixedRoundTrip<Guid?>(null);
        AssertFixedRoundTrip<DateOnly?>(null);
        AssertFixedRoundTrip<DateTime?>(null);
        AssertFixedRoundTrip<DateTimeOffset?>(null);
        AssertFixedRoundTrip<TimeOnly?>(null);
        AssertFixedRoundTrip<TimeSpan?>(null);
        AssertFixedRoundTrip<Index?>(null);
        AssertFixedRoundTrip<Range?>(null);
        AssertFixedRoundTrip<Rune?>(null);
    }

    [Test]
    public void NullableFixedLengthCodecsShouldRejectNonCanonicalNullBodies()
    {
        AssertRejectsNonCanonicalNull<int?>();
        AssertRejectsNonCanonicalNull<Guid?>();
        AssertRejectsNonCanonicalNull<DateTimeOffset?>();
    }

    [Test]
    public void BooleanAndNullableCodecsShouldRejectNonCanonicalMarkers()
    {
        ExpectDataLoss(() => Deserialize<bool>(new ReadOnlySequence<byte>(new byte[] { 2 })));
        ExpectDataLoss(() => Deserialize<bool?>(new ReadOnlySequence<byte>(new byte[] { 2 })));

        AssertRejectsInvalidNullableMarker<byte?>(123);
        AssertRejectsInvalidNullableMarker<sbyte?>(-12);
        AssertRejectsInvalidNullableMarker<short?>(-1234);
        AssertRejectsInvalidNullableMarker<ushort?>(4567);
        AssertRejectsInvalidNullableMarker<char?>('A');
        AssertRejectsInvalidNullableMarker<int?>(-1234567);
        AssertRejectsInvalidNullableMarker<uint?>(3456789);
        AssertRejectsInvalidNullableMarker<long?>(-1234567890123);
        AssertRejectsInvalidNullableMarker<ulong?>(3456789012345);
        AssertRejectsInvalidNullableMarker<Int128?>(Int128.Parse("123456789012345678901234"));
        AssertRejectsInvalidNullableMarker<UInt128?>(UInt128.Parse("345678901234567890123456"));
        AssertRejectsInvalidNullableMarker<float?>(12.5f);
        AssertRejectsInvalidNullableMarker<double?>(123.5d);
        AssertRejectsInvalidNullableMarker<Half?>((Half)1.5f);
        AssertRejectsInvalidNullableMarker<decimal?>(123456.789m);
        AssertRejectsInvalidNullableMarker<Guid?>(Guid.Parse("9f183a2e-0121-4c82-9fa6-7069cfab1447"));
        AssertRejectsInvalidNullableMarker<DateOnly?>(new DateOnly(2026, 7, 16));
        AssertRejectsInvalidNullableMarker<DateTime?>(new DateTime(2026, 7, 16, 12, 34, 56, DateTimeKind.Utc));
        AssertRejectsInvalidNullableMarker<DateTimeOffset?>(new DateTimeOffset(2026, 7, 16, 12, 34, 56, TimeSpan.FromHours(8)));
        AssertRejectsInvalidNullableMarker<TimeOnly?>(new TimeOnly(12, 34, 56));
        AssertRejectsInvalidNullableMarker<TimeSpan?>(TimeSpan.FromHours(123.5));
        AssertRejectsInvalidNullableMarker<Index?>(new Index(123, fromEnd: false));
        AssertRejectsInvalidNullableMarker<Range?>(new Range(new Index(1), new Index(2, fromEnd: true)));
        AssertRejectsInvalidNullableMarker<Rune?>(new Rune('界'));
    }

    [Test]
    public void StringCodecShouldValidateLengthsAndDecodeAcrossSegments()
    {
        AssertVariableRoundTrip<string?>(null, static (left, right) => left == right);
        AssertVariableRoundTrip<string?>(string.Empty, static (left, right) => left == right);
        AssertVariableRoundTrip<string?>("SharpLink-汉字", static (left, right) => left == right);

        ExpectDataLoss(() => Deserialize<string>(new ReadOnlySequence<byte>(Array.Empty<byte>())));
        ExpectDataLoss(() => Deserialize<string>(new ReadOnlySequence<byte>(CreateLengthPrefix(-2))));
        ExpectDataLoss(() => Deserialize<string>(new ReadOnlySequence<byte>(CreateLengthPrefix(3))));
        ExpectDataLoss(() => Deserialize<string>(new ReadOnlySequence<byte>(CreateLengthPrefixedPayload(4, [1, 2]))));
    }

    [Test]
    public void BlitCollectionsShouldValidateLengthBeforeAllocationAndRoundTrip()
    {
        AssertSequenceRoundTrip<int[]>([1, 2, 3], static value => value);
        AssertSequenceRoundTrip<int[]>([], static value => value);
        AssertSequenceRoundTrip<List<int>>([4, 5, 6], static value => value);
        AssertSequenceRoundTrip<List<int>>([], static value => value);
        AssertSequenceRoundTrip<Memory<int>>(new[] { 7, 8 }.AsMemory(), static value => value.ToArray());
        AssertSequenceRoundTrip<Memory<int>>(Memory<int>.Empty, static value => value.ToArray());
        AssertSequenceRoundTrip<ReadOnlyMemory<int>>(new ReadOnlyMemory<int>([9, 10]), static value => value.ToArray());
        AssertSequenceRoundTrip<ReadOnlyMemory<int>>(ReadOnlyMemory<int>.Empty, static value => value.ToArray());
        AssertSequenceRoundTrip<ImmutableArray<int>>(ImmutableArray.Create(11, 12), static value => value.AsEnumerable());
        AssertSequenceRoundTrip<ImmutableArray<int>>(ImmutableArray<int>.Empty, static value => value.AsEnumerable());

        Ensure(Deserialize<int[]?>(new ReadOnlySequence<byte>(CreateLengthPrefix(-1))) is null, "null array");
        Ensure(Deserialize<List<int>?>(new ReadOnlySequence<byte>(CreateLengthPrefix(-1))) is null, "null list");
        Ensure(Deserialize<ImmutableArray<int>>(new ReadOnlySequence<byte>(CreateLengthPrefix(-1))).IsDefault, "default immutable array");
        ExpectDataLoss(() => Deserialize<Memory<int>>(new ReadOnlySequence<byte>(CreateLengthPrefix(-1))));
        ExpectDataLoss(() => Deserialize<ReadOnlyMemory<int>>(CreateSegmentedSequence(CreateLengthPrefix(-1))));
        ExpectDataLoss(() => Deserialize<int[]?>(new ReadOnlySequence<byte>(CreateLengthPrefixedPayload(-1, [0xA5]))));
        ExpectDataLoss(() => Deserialize<List<int>?>(CreateSegmentedSequence(CreateLengthPrefixedPayload(-1, [0xA5]))));
        Ensure(Deserialize<int[]>(new ReadOnlySequence<byte>(CreateLengthPrefix(0))) is { Length: 0 }, "empty array");
        ExpectDataLoss(() => Deserialize<int[]>(new ReadOnlySequence<byte>(CreateLengthPrefix(-2))));
        ExpectDataLoss(() => Deserialize<int[]>(new ReadOnlySequence<byte>(CreateLengthPrefix(int.MaxValue))));
        ExpectDataLoss(() => Deserialize<int[]>(new ReadOnlySequence<byte>(CreateLengthPrefixedPayload(2, [1, 2, 3, 4]))));
    }

    [Test]
    public void BooleanBlitCollectionsShouldRejectNonCanonicalElements()
    {
        AssertBlitCollectionShapesReject<bool>([2]);
    }

    [Test]
    public void RuneAndDecimalBlitCollectionsShouldRejectInvalidElements()
    {
        var invalidRune = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(invalidRune, 0x11_0000);
        AssertBlitCollectionShapesReject<Rune>(invalidRune);
        AssertBlitCollectionShapesReject<decimal>(Enumerable.Repeat((byte)0xFF, 16).ToArray());
    }

    [Test]
    public void TemporalBlitCollectionsShouldRejectInvalidElements()
    {
        var invalidDateOnly = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(invalidDateOnly, int.MaxValue);
        AssertBlitCollectionShapesReject<DateOnly>(invalidDateOnly);

        var invalidDateTime = new byte[sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(invalidDateTime, DateTime.MaxValue.Ticks + 1);
        AssertBlitCollectionShapesReject<DateTime>(invalidDateTime);

        var invalidTimeOnly = new byte[sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(invalidTimeOnly, long.MaxValue);
        AssertBlitCollectionShapesReject<TimeOnly>(invalidTimeOnly);
    }

    [Test]
    public void DateTimeOffsetBlitCollectionsShouldValidateValuesAndEmitCanonicalPadding()
    {
        var invalid = new byte[16];
        BinaryPrimitives.WriteInt16LittleEndian(invalid, 0);
        BinaryPrimitives.WriteInt64LittleEndian(invalid.AsSpan(sizeof(long)), long.MaxValue);
        AssertBlitCollectionShapesReject<DateTimeOffset>(invalid);

        var value = new DateTimeOffset(2026, 7, 27, 12, 34, 56, TimeSpan.FromHours(8));
        AssertDateTimeOffsetCollectionPadding(new[] { value });
        AssertDateTimeOffsetCollectionPadding(new List<DateTimeOffset> { value });
        AssertDateTimeOffsetCollectionPadding(new Memory<DateTimeOffset>([value]));
        AssertDateTimeOffsetCollectionPadding(new ReadOnlyMemory<DateTimeOffset>([value]));
        AssertDateTimeOffsetCollectionPadding(ImmutableArray.Create(value));
    }

    [Test]
    public void SharpPackCodecShouldWrapMalformedPayloadAsDataLoss()
    {
        var codec = SharpPackRpcCodec.Create<int>(new SharpPackSerializerContext());
        ExpectDataLoss(() => codec.Deserialize(new ReadOnlySequence<byte>(Array.Empty<byte>())));
    }

    [Test]
    public void SemanticFixedCodecsShouldMapInvalidValuesToDataLoss()
    {
        ExpectDataLoss(() => Deserialize<DateOnly>(Int32Sequence(int.MaxValue)));
        ExpectDataLoss(() => Deserialize<DateTime>(Int64Sequence(DateTime.MaxValue.Ticks + 1)));

        var dateTimeOffset = new byte[10];
        BinaryPrimitives.WriteInt64LittleEndian(dateTimeOffset, long.MaxValue);
        BinaryPrimitives.WriteInt16LittleEndian(dateTimeOffset.AsSpan(sizeof(long)), 0);
        ExpectDataLoss(() => Deserialize<DateTimeOffset>(new ReadOnlySequence<byte>(dateTimeOffset)));

        ExpectDataLoss(() => Deserialize<TimeOnly>(Int64Sequence(long.MaxValue)));
        ExpectDataLoss(() => Deserialize<Rune>(Int32Sequence(0x11_0000)));
        ExpectDataLoss(() => Deserialize<decimal>(new ReadOnlySequence<byte>(Enumerable.Repeat((byte)0xFF, 16).ToArray())));
    }

    [Test]
    public void LargeUnsafeBlitCodecShouldUseBoundedCrossSegmentTemporaryStorage()
    {
        var bytes = new byte[2048];
        new Random(42).NextBytes(bytes);
        // This is a raw codec storage-boundary test, not an implicit resolver test.
        var codec = UnsafeBlitCodec<LargeBlittable>.Instance;
        _ = codec.Deserialize(CreateSegmentedSequence(bytes));
        ExpectDataLoss(() => codec.Deserialize(new ReadOnlySequence<byte>(bytes.AsMemory(0, 2047))));
    }

    [Test]
    public void ParserAndCodecShouldRemainBoundedAcrossOneMillionRandomInputs()
    {
        const int iterations = 1_000_000;
        var random = new Random(0x5A17);
        var scratch = new byte[32];

        for (var index = 0; index < iterations; index++)
        {
            random.NextBytes(scratch);

            var codecInput = new ReadOnlySequence<byte>(scratch.AsMemory(0, sizeof(int)));
            _ = Deserialize<int>(codecInput);

            // A leading v2 magic is rejected even before the complete header arrives.
            if (scratch[0] == ProtocolV2Constants.Magic)
                scratch[0] = ProtocolV3Constants.Magic;
            var incompleteFrame = new ReadOnlySequence<byte>(
                scratch.AsMemory(0, index % ProtocolV3Constants.HeaderBytes));
            Ensure(!ProtocolV2FrameParser.TryReadFrame(
                ref incompleteFrame,
                new SharpLinkProtocolOptions(),
                out _,
                out _), "incomplete random frame");

            if ((index & 1023) != 0)
                continue;

            scratch[0] = ProtocolV3Constants.Magic;
            BinaryPrimitives.WriteInt32LittleEndian(
                scratch.AsSpan(4, sizeof(int)),
                -1);
            var invalidFrame = new ReadOnlySequence<byte>(scratch.AsMemory(0, ProtocolV3Constants.HeaderBytes));
            try
            {
                _ = ProtocolV2FrameParser.TryReadFrame(
                    ref invalidFrame,
                    new SharpLinkProtocolOptions(),
                    out _,
                    out _);
                throw new Exception("expected random protocol violation");
            }
            catch (SharpLinkException ex) when (ex.Code == SharpLinkErrorCode.ProtocolViolation)
            {
            }

            BinaryPrimitives.WriteInt32LittleEndian(scratch, -2);
            var invalidString = new ReadOnlySequence<byte>(scratch.AsMemory(0, sizeof(int)));
            try
            {
                _ = Deserialize<string>(invalidString);
                throw new Exception("expected random data loss");
            }
            catch (SharpLinkException ex) when (ex.Code == SharpLinkErrorCode.DataLoss)
            {
            }
        }
    }

    private static void AssertFixedRoundTrip<T>(T value)
    {
        var writer = new ArrayBufferWriter<byte>();
        Serialize(value, writer);
        var bytes = writer.WrittenSpan.ToArray();

        var single = Deserialize<T>(new ReadOnlySequence<byte>(bytes));
        Ensure(EqualityComparer<T>.Default.Equals(value, single!), $"single segment {typeof(T)}");

        var segmented = Deserialize<T>(CreateSegmentedSequence(bytes));
        Ensure(EqualityComparer<T>.Default.Equals(value, segmented!), $"multi segment {typeof(T)}");

        for (var length = 0; length < bytes.Length; length++)
        {
            var truncated = new ReadOnlySequence<byte>(bytes.AsMemory(0, length));
            ExpectDataLoss(() => Deserialize<T>(truncated));
        }

        var trailing = bytes.Concat(new byte[] { 0xA5 }).ToArray();
        ExpectDataLoss(() => Deserialize<T>(new ReadOnlySequence<byte>(trailing)));
        ExpectDataLoss(() => Deserialize<T>(CreateSegmentedSequence(trailing)));
    }

    private static void AssertRejectsInvalidNullableMarker<T>(T value)
    {
        var writer = new ArrayBufferWriter<byte>();
        Serialize(value, writer);
        var bytes = writer.WrittenSpan.ToArray();
        bytes[0] = 2;
        ExpectDataLoss(() => Deserialize<T>(new ReadOnlySequence<byte>(bytes)));
        ExpectDataLoss(() => Deserialize<T>(CreateSegmentedSequence(bytes)));
    }

    private static void AssertRejectsNonCanonicalNull<T>()
    {
        var writer = new ArrayBufferWriter<byte>();
        Serialize(default(T)!, writer);
        var bytes = writer.WrittenSpan.ToArray();
        Ensure(bytes.Length > 1 && bytes[0] == 0, $"nullable null layout {typeof(T)}");
        bytes[^1] = 0xA5;
        ExpectDataLoss(() => Deserialize<T>(new ReadOnlySequence<byte>(bytes)));
        ExpectDataLoss(() => Deserialize<T>(CreateSegmentedSequence(bytes)));
    }

    private static void AssertBlitCollectionShapesReject<T>(byte[] element) where T : unmanaged
    {
        var payload = CreateLengthPrefixedPayload(1, element);
        ExpectDataLoss(() => Deserialize<T[]>(new ReadOnlySequence<byte>(payload)));
        ExpectDataLoss(() => Deserialize<List<T>>(CreateSegmentedSequence(payload)));
        ExpectDataLoss(() => Deserialize<Memory<T>>(new ReadOnlySequence<byte>(payload)));
        ExpectDataLoss(() => Deserialize<ReadOnlyMemory<T>>(CreateSegmentedSequence(payload)));
        ExpectDataLoss(() => Deserialize<ImmutableArray<T>>(new ReadOnlySequence<byte>(payload)));
    }

    private static void AssertDateTimeOffsetCollectionPadding<T>(T value)
    {
        var writer = new ArrayBufferWriter<byte>();
        Serialize(value, writer);
        Ensure(writer.WrittenSpan.Length == sizeof(int) + 16, $"DateTimeOffset collection size {typeof(T)}");
        Ensure(writer.WrittenSpan.Slice(sizeof(int) + sizeof(short), 6).IndexOfAnyExcept((byte)0) < 0,
            $"DateTimeOffset collection padding {typeof(T)}");
    }

    private static void Serialize<T>(in T value, IBufferWriter<byte> writer)
        => SCodecs.GetCodec<T>().Serialize(value, writer);

    private static T? Deserialize<T>(in ReadOnlySequence<byte> payload)
        => SCodecs.GetCodec<T>().Deserialize(payload);

    private static void AssertVariableRoundTrip<T>(T value, Func<T?, T?, bool> equals)
    {
        var writer = new ArrayBufferWriter<byte>();
        Serialize(value, writer);
        var bytes = writer.WrittenSpan.ToArray();
        var single = Deserialize<T>(new ReadOnlySequence<byte>(bytes));
        var segmented = Deserialize<T>(CreateSegmentedSequence(bytes));
        Ensure(equals(value, single), $"single segment {typeof(T)}");
        Ensure(equals(value, segmented), $"multi segment {typeof(T)}");

        var trailing = bytes.Concat(new byte[] { 0xA5 }).ToArray();
        ExpectDataLoss(() => Deserialize<T>(new ReadOnlySequence<byte>(trailing)));
        ExpectDataLoss(() => Deserialize<T>(CreateSegmentedSequence(trailing)));
    }

    private static void AssertSequenceRoundTrip<T>(T value, Func<T, IEnumerable<int>> values)
    {
        var writer = new ArrayBufferWriter<byte>();
        Serialize(value, writer);
        var expected = values(value).ToArray();
        var bytes = writer.WrittenSpan.ToArray();

        var single = Deserialize<T>(new ReadOnlySequence<byte>(bytes));
        var segmented = Deserialize<T>(CreateSegmentedSequence(bytes));
        Ensure(single is not null && values(single).SequenceEqual(expected), $"single segment {typeof(T)}");
        Ensure(segmented is not null && values(segmented).SequenceEqual(expected), $"multi segment {typeof(T)}");

        var trailing = bytes.Concat(new byte[] { 0xA5 }).ToArray();
        ExpectDataLoss(() => Deserialize<T>(new ReadOnlySequence<byte>(trailing)));
        ExpectDataLoss(() => Deserialize<T>(CreateSegmentedSequence(trailing)));
    }

    private static byte[] CreateLengthPrefix(int length)
    {
        var bytes = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, length);
        return bytes;
    }

    private static ReadOnlySequence<byte> Int32Sequence(int value)
        => new(CreateLengthPrefix(value));

    private static ReadOnlySequence<byte> Int64Sequence(long value)
    {
        var bytes = new byte[sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
        return new ReadOnlySequence<byte>(bytes);
    }

    private static byte[] CreateLengthPrefixedPayload(int length, byte[] payload)
    {
        var bytes = new byte[sizeof(int) + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, length);
        payload.CopyTo(bytes, sizeof(int));
        return bytes;
    }

    private static ReadOnlySequence<byte> CreateSegmentedSequence(
        byte[] bytes,
        bool includeLeadingEmptySegment = false)
    {
        TestSequenceSegment? first = null;
        TestSequenceSegment? last = null;

        if (includeLeadingEmptySegment)
        {
            first = last = new TestSequenceSegment(ReadOnlyMemory<byte>.Empty);
        }

        foreach (var value in bytes)
        {
            var segment = new TestSequenceSegment(new[] { value });
            if (first is null)
                first = segment;
            else
                last!.Append(segment);
            last = segment;
        }

        return new ReadOnlySequence<byte>(first!, 0, last!, last!.Memory.Length);
    }

    private static void ExpectDataLoss(Action action)
    {
        try
        {
            action();
            throw new Exception("expected DataLoss");
        }
        catch (SharpLinkException ex) when (ex.Code == SharpLinkErrorCode.DataLoss)
        {
        }
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new Exception($"assert failed: {message}");
    }

    private sealed class TestSequenceSegment : ReadOnlySequenceSegment<byte>
    {
        public TestSequenceSegment(ReadOnlyMemory<byte> memory)
        {
            Memory = memory;
        }

        public void Append(TestSequenceSegment next, int gap = 0)
        {
            next.RunningIndex = RunningIndex + Memory.Length + gap;
            Next = next;
        }
    }

    [StructLayout(LayoutKind.Sequential, Size = 2048)]
    private struct LargeBlittable
    {
    }
}
