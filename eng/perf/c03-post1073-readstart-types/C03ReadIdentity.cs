// Diagnostic-only read-only runtime identity inspection, copied into a detached worktree.
// Never shipped, never mutates private runtime state, never used for performance qualification.
using System;
using System.Collections.Generic;
using System.IO.Pipelines;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using System.Threading.Tasks;

namespace SharpLink.Runtime;

internal readonly record struct C03TokenNodes(
    object? Source, object? Registrations, object? FreeHead, object? ActiveHead);

internal readonly record struct C03BeforeRead(C03TokenNodes External, C03TokenNodes Internal);

internal readonly record struct C03ObservedReadSource(object? Source, bool FirstOnReader, bool Complete);

internal sealed record C03NodeWitness(
    bool SourcePresentBefore, bool SourcePresentAfter, bool SameSource, bool SameRegistrations,
    bool FreeListWasEmpty, bool ActiveHeadChanged, bool ActiveHeadWasPriorFreeHead,
    bool HeadNextWasPriorHead, bool CallbackStateIsReader,
    string? ActiveHeadType, string? CallbackStateType);

internal sealed record C03ReadWitness(
    string? ReturnedSourceType, bool FirstSourceObservationOnReader, bool IdentityTrackingComplete,
    C03NodeWitness External, C03NodeWitness Internal);

internal static class C03ReadIdentity
{
    private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly Type s_readerType =
        typeof(PipeReader).Assembly.GetType("System.IO.Pipelines.StreamPipeReader", throwOnError: true)!;
    private static readonly Type s_registrationsType =
        typeof(CancellationTokenSource).GetNestedType("Registrations", BindingFlags.NonPublic)!;
    private static readonly Type s_nodeType =
        typeof(CancellationTokenSource).GetNestedType("CallbackNode", BindingFlags.NonPublic)!;

    private static readonly Func<ValueTask<ReadResult>, object?> s_readObject =
        Getter<ValueTask<ReadResult>>(typeof(ValueTask<ReadResult>), "_obj");
    private static readonly Func<CancellationToken, object?> s_tokenSource =
        Getter<CancellationToken>(typeof(CancellationToken), "_source");
    private static readonly Func<object, object?> s_internalSource =
        Getter<object>(s_readerType, "_internalTokenSource");
    private static readonly Func<object, object?> s_registrations =
        Getter<object>(typeof(CancellationTokenSource), "_registrations");
    private static readonly Func<object, object?> s_free =
        Getter<object>(s_registrationsType, "FreeNodeList");
    private static readonly Func<object, object?> s_active =
        Getter<object>(s_registrationsType, "Callbacks");
    private static readonly Func<object, object?> s_next =
        Getter<object>(s_nodeType, "Next");
    private static readonly Func<object, object?> s_state =
        Getter<object>(s_nodeType, "CallbackState");

    // Emit typed field getters once, rather than boxing a ValueTask or token on every read.
    // Only diagnostic binaries use DynamicMethod; no NativeAOT/product dependence.
    private static Func<T, object?> Getter<T>(Type declaringType, string name)
    {
        var field = declaringType.GetField(name, Fields)
            ?? throw new MissingFieldException(declaringType.FullName, name);
        if (field.FieldType.IsValueType)
            throw new InvalidOperationException("Diagnostic field must be a reference.");
        var method = new DynamicMethod("C03_Read_" + name, typeof(object),
            [typeof(T)], typeof(C03ReadIdentity).Module, skipVisibility: true);
        var il = method.GetILGenerator();
        if (typeof(T).IsValueType)
            il.Emit(OpCodes.Ldarga_S, (byte)0);
        else
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, declaringType);
        }
        il.Emit(OpCodes.Ldfld, field);
        il.Emit(OpCodes.Ret);
        return (Func<T, object?>)method.CreateDelegate(typeof(Func<T, object>));
    }

    internal static object? ReadSource(ValueTask<ReadResult> read) => s_readObject(read);

    internal static CancellationTokenSource? InternalSource(PipeReader reader)
    {
        if (reader.GetType() != s_readerType)
            throw new InvalidOperationException("Expected the actual StreamPipeReader.");
        return (CancellationTokenSource?)s_internalSource(reader);
    }

    internal static C03TokenNodes CaptureSource(object? source)
    {
        if (source is null)
            return default;
        var registrations = s_registrations(source);
        return new(source, registrations,
            registrations is null ? null : s_free(registrations),
            registrations is null ? null : s_active(registrations));
    }

    internal static C03BeforeRead CaptureBefore(PipeReader reader, CancellationToken external)
        => new(CaptureSource(s_tokenSource(external)), CaptureSource(InternalSource(reader)));

    internal static C03ReadWitness Describe(PipeReader reader, CancellationToken external,
        C03BeforeRead before, C03ObservedReadSource source)
    {
        var after = CaptureBefore(reader, external);
        return new(source.Source?.GetType().FullName, source.FirstOnReader, source.Complete,
            DescribeNodes(reader, before.External, after.External),
            DescribeNodes(reader, before.Internal, after.Internal));
    }

    internal static C03NodeWitness DescribeNodes(PipeReader reader, C03TokenNodes before, C03TokenNodes after)
    {
        var head = after.ActiveHead;
        var state = head is null ? null : s_state(head);
        return new(before.Source is not null, after.Source is not null,
            before.Source is not null && ReferenceEquals(before.Source, after.Source),
            before.Registrations is not null && ReferenceEquals(before.Registrations, after.Registrations),
            before.Registrations is not null && before.FreeHead is null,
            head is not null && !ReferenceEquals(before.ActiveHead, head),
            head is not null && ReferenceEquals(before.FreeHead, head),
            head is not null && ReferenceEquals(before.ActiveHead, s_next(head)),
            ReferenceEquals(state, reader), head?.GetType().FullName, state?.GetType().FullName);
    }
}

internal sealed class C03ReadIdentityTracker
{
    private const int Capacity = 4096;
    // Retained references let us compare identity, rather than rely on hash-code uniqueness.
    // Per-reader, single consumer only. Not a global allocation tracker: a first observation
    // on this reader might be a box previously cached or used by a different reader.
    private readonly HashSet<object> _seen = new(Capacity, ReferenceEqualityComparer.Instance);
    private bool _complete = true;

    internal C03ObservedReadSource Observe(ValueTask<ReadResult> read)
    {
        var source = C03ReadIdentity.ReadSource(read);
        if (source is null)
            return new(null, false, _complete);
        if (_seen.Contains(source))
            return new(source, false, _complete);
        if (_seen.Count >= Capacity)
        {
            _complete = false;
            return new(source, false, false);
        }
        _seen.Add(source);
        return new(source, true, _complete);
    }
}
