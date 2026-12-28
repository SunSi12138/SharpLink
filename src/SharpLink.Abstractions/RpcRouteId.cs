using System.Runtime.CompilerServices;

namespace SharpLink.Abstractions;

/// <summary>
/// Represents an 8-byte session-local generational route handle for Protocol v3
/// (<c>[40-bit generation | 24-bit slotIndex]</c>), enabling O(1) array indexing
/// with protocol-level ABA protection across dynamic route replacement.
/// </summary>
internal readonly record struct RpcRouteId
{
    /// <summary>Bit mask covering the 24-bit slot index component.</summary>
    public const ulong SlotMask = 0x00FF_FFFFUL;

    /// <summary>Bit shift for the 40-bit monotonic generation component.</summary>
    public const int GenerationShift = 24;

    /// <summary>Maximum valid 24-bit slot index (<c>16,777,215</c>).</summary>
    public const uint MaxSlotIndex = 0x00FF_FFFFU;

    /// <summary>Maximum valid 40-bit generation value (<c>1,099,511,627,775</c>).</summary>
    public const ulong MaxGeneration = 0x0000_00FF_FFFF_FFFFUL;

    /// <summary>The invalid zero route handle.</summary>
    public static RpcRouteId Invalid => default;

    /// <summary>Initializes a route handle directly from its wire 64-bit representation.</summary>
    /// <param name="rawValue">The raw little-endian wire value.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public RpcRouteId(ulong rawValue)
    {
        RawValue = rawValue;
    }

    /// <summary>Gets the 64-bit wire value of this handle.</summary>
    public ulong RawValue { get; }

    /// <summary>Gets the 24-bit route-table slot index (<c>0</c> is reserved as invalid).</summary>
    public uint SlotIndex
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (uint)(RawValue & SlotMask);
    }

    /// <summary>Gets the 40-bit monotonic generation counter (<c>0</c> is reserved as invalid).</summary>
    public ulong Generation
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => RawValue >> GenerationShift;
    }

    /// <summary>Gets a value indicating whether both the slot index and generation are non-zero.</summary>
    public bool IsValid
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => SlotIndex != 0 && Generation != 0;
    }

    /// <summary>Packs a non-zero 24-bit slot index and non-zero 40-bit generation into a route handle.</summary>
    /// <param name="slotIndex">The 24-bit slot index in <c>1..MaxSlotIndex</c>.</param>
    /// <param name="generation">The 40-bit generation in <c>1..MaxGeneration</c>.</param>
    /// <returns>The packed <see cref="RpcRouteId"/>.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when <paramref name="slotIndex"/> or <paramref name="generation"/> is zero or exceeds its bit width.
    /// </exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static RpcRouteId Pack(uint slotIndex, ulong generation)
    {
        if (slotIndex == 0 || slotIndex > MaxSlotIndex)
        {
            throw new ArgumentOutOfRangeException(
                nameof(slotIndex),
                slotIndex,
                $"Route slot index must be in 1..{MaxSlotIndex}.");
        }

        if (generation == 0 || generation > MaxGeneration)
        {
            throw new ArgumentOutOfRangeException(
                nameof(generation),
                generation,
                $"Route generation must be in 1..{MaxGeneration}.");
        }

        return new RpcRouteId((generation << GenerationShift) | slotIndex);
    }

    /// <summary>Attempts to pack a slot index and generation without throwing.</summary>
    /// <param name="slotIndex">The 24-bit slot index in <c>1..MaxSlotIndex</c>.</param>
    /// <param name="generation">The 40-bit generation in <c>1..MaxGeneration</c>.</param>
    /// <param name="routeId">Receives the packed handle when valid, or <see cref="Invalid"/> otherwise.</param>
    /// <returns><see langword="true"/> when both components are within valid non-zero bounds.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryPack(uint slotIndex, ulong generation, out RpcRouteId routeId)
    {
        if (slotIndex == 0 || slotIndex > MaxSlotIndex || generation == 0 || generation > MaxGeneration)
        {
            routeId = default;
            return false;
        }

        routeId = new RpcRouteId((generation << GenerationShift) | slotIndex);
        return true;
    }

    /// <summary>Creates a route handle from its raw 64-bit wire value.</summary>
    /// <param name="rawValue">The raw wire value.</param>
    /// <returns>The wrapped <see cref="RpcRouteId"/>.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static RpcRouteId FromRaw(ulong rawValue) => new(rawValue);
}
