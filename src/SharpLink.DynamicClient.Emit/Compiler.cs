using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using SharpLink.Abstractions;
using SharpLink.Abstractions.Generated;
using SharpLink.Schema;
using K = SharpLink.Schema.SchemaTypeKind;
using Wire = SharpLink.Abstractions.Generated.RpcGeneratedCodecWire;

namespace SharpLink.DynamicClient.Emit;

[RequiresDynamicCode("Generates types and typed delegates from the validated schema.")]
[RequiresUnreferencedCode("Reflects over local codec helpers and freshly generated types.")]
internal static class Compiler
{
    // Traverse the selected graph after full schema validation. Report the first
    // failing path before allocating a collectible assembly or a dynamic method.
    internal static bool[] Reachable(SharpLinkDynamicClient client, IEnumerable<string> methods)
    {
        var types = client.Schema.Types;
        var included = new bool[types.Count];
        int slots = 0;
        foreach (var name in methods)
        {
            var method = client.Lookup(name);
            Visit(method.RequestTypeIndex, $"{name}.request");
            Visit(method.ResponseTypeIndex, $"{name}.response");
            if (method.Streams is { } streams)
                foreach (var stream in streams)
                    Visit(stream.TypeIndex, $"{name}.streams[{stream.Name}]");
        }
        return included;

        void Visit(int index, string path)
        {
            if (index < 0 || included[index]) return;
            included[index] = true;
            var type = types[index];
            slots += type.Fields?.Count ?? 0;
            if (type.Fields is { Count: > 128 } || slots > 1024)
                throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted,
                    $"Emit field budget exceeded at {path} (type {index}).");
            if (type.Kind == K.GeneratedNullable && IsOptional(types[type.ElementTypeIndex].Kind))
                throw new NotSupportedException($"Nested nullable at {path} (type {index}).");
            Visit(type.ElementTypeIndex, path + ".element");
            Visit(type.KeyTypeIndex, path + ".key");
            if (type.Fields is not { } fields) return;
            foreach (var field in fields)
            {
                var child = types[field.TypeIndex];
                var payload = IsOptional(child.Kind) ? types[child.ElementTypeIndex].Kind : child.Kind;
                if (type.Kind is K.GeneratedClass or K.GeneratedStruct && !field.IsLengthDelimited &&
                    child.Kind != K.GeneratedString && payload is not (K.Bool or K.UInt8 or K.Int8 or
                    K.UInt16 or K.Int16 or K.UInt32 or K.Int32 or K.UInt64 or K.Int64 or K.Float32 or
                    K.Float64 or K.Enum or K.Timestamp or K.Uuid or K.DotNetDateTime or K.DotNetGuid))
                    throw new NotSupportedException($"Missing tagged framing at {path}.{field.Name} (type {field.TypeIndex}).");
                Visit(field.TypeIndex, path + "." + field.Name);
            }
        }

        static bool IsOptional(K kind) => kind is K.Nullable or K.BuiltInNullable or K.GeneratedNullable;
    }

    private static Codec Optional(Codec inner, WireShape shape)
    {
        var scalar = inner.ValueType.IsValueType;
        var name = scalar ? nameof(OptionalCodecs.Scalar) : inner.ImmutableResponse is null
            ? nameof(OptionalCodecs.Reference) : nameof(OptionalCodecs.Immutable);
        var factory = typeof(OptionalCodecs).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(inner.ValueType);
        return scalar ? factory.CreateDelegate<Func<Codec, WireShape, Codec>>()(inner, shape)
            : factory.CreateDelegate<Func<Codec, Codec>>()(inner);
    }

    internal static Codec?[] Compile(ModuleBuilder module, SharpLinkContractSchema schema, bool[]? included)
    {
        var types = schema.Types;
        var cache = new Codec?[types.Count];
        for (var i = 0; i < cache.Length; i++)
            if (included is null || included[i]) Resolve(i);
        return cache;

        Codec Resolve(int index)
        {
            if (included is not null && !included[index])
                throw new InvalidOperationException("Incomplete Emit type selection.");
            if (cache[index] is { } existing) return existing;
            var shape = WireShape.Get(schema, index);
            var t = shape.Descriptor;
            Codec codec = t.Kind switch
            {
                K.Bool => new Codec<bool>(Wire.WriteBoolean, Wire.ReadBoolean, RpcGeneratedWireType.Fixed1),
                K.UInt8 => Scalars.Fixed<byte>(),
                K.Int8 => Scalars.Fixed<sbyte>(),
                K.UInt16 => Scalars.Fixed<ushort>(),
                K.Int16 => Scalars.Fixed<short>(),
                K.UInt32 => Scalars.Fixed<uint>(),
                K.Int32 => Scalars.Fixed<int>(),
                K.UInt64 => Scalars.Fixed<ulong>(),
                K.Int64 => Scalars.Fixed<long>(),
                K.Float32 => Scalars.Floating<float>(),
                K.Float64 => Scalars.Floating<double>(),
                K.DotNetDateTime => new Codec<DateTime>(Wire.WriteDateTime, Wire.ReadDateTime, RpcGeneratedWireType.Fixed8),
                K.DotNetGuid => Scalars.Fixed<Guid>(),
                K.Nullable or K.GeneratedNullable or K.BuiltInNullable => Optional(Resolve(t.ElementTypeIndex), shape),
                K.Map or K.GeneratedMap => Resolve(t.ElementTypeIndex).Map(
                    Resolve(t.KeyTypeIndex), shape),
                K.Timestamp => Scalars.Timestamp(),
                K.Uuid => Scalars.Uuid(),
                K.Enum => Resolve(t.ElementTypeIndex),
                K.String or K.GeneratedString => Scalars.Text(t.Kind == K.GeneratedString),
                K.Bytes => Scalars.Bytes(),
                K.Array or K.GeneratedArray =>
                    Resolve(t.ElementTypeIndex).Collection(shape),
                K.Struct or K.Arguments or K.GeneratedClass or K.GeneratedStruct =>
                    Record(module, index, t, t.Fields!.Select(f => Resolve(f.TypeIndex)).ToArray()),
                _ => throw new NotSupportedException()
            };
            if (shape.IsImmutableArray)
                codec.EnableArrayDefault();
            return cache[index] = codec;
        }
    }

    private delegate Codec Bind(SchemaTypeDescriptor descriptor, object[] edges);

    private static Codec Record(ModuleBuilder module, int index, SchemaTypeDescriptor descriptor, Codec[] members)
    {
        // All CLR names are local ordinals. No schema string participates in type resolution,
        // member lookup, module creation, IL generation or method selection.
        var type = module.DefineType($"Dto{index}", TypeAttributes.Public | TypeAttributes.Sealed,
            typeof(object), [typeof(ITuple)]);
        var fields = new FieldBuilder[members.Length];
        var edges = new object[members.Length];
        for (var i = 0; i < members.Length; i++)
        {
            fields[i] = type.DefineField($"F{i}", members[i].ValueType, FieldAttributes.Public | FieldAttributes.InitOnly);
            edges[i] = members[i].Field(descriptor.Fields![i]);
        }

        var ctor = type.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard,
            members.Select(m => m.ValueType).ToArray()).GetILGenerator();
        ctor.Emit(OpCodes.Ldarg_0);
        ctor.Emit(OpCodes.Call, typeof(object).GetConstructor(Type.EmptyTypes)!);
        for (var i = 0; i < fields.Length; i++)
        {
            ctor.Emit(OpCodes.Ldarg_0);
            ctor.Emit(OpCodes.Ldarg, (short)(i + 1));
            ctor.Emit(OpCodes.Stfld, fields[i]);
        }
        ctor.Emit(OpCodes.Ret);

        var length = Getter(nameof(ITuple.Length), typeof(int), []);
        length.Emit(OpCodes.Ldc_I4, fields.Length);
        length.Emit(OpCodes.Ret);
        var item = Getter("Item", typeof(object), [typeof(int)]);
        var labels = fields.Select(_ => item.DefineLabel()).ToArray();
        if (labels.Length != 0)
        {
            item.Emit(OpCodes.Ldarg_1);
            item.Emit(OpCodes.Switch, labels);
        }
        item.Emit(OpCodes.Newobj, typeof(IndexOutOfRangeException).GetConstructor(Type.EmptyTypes)!);
        item.Emit(OpCodes.Throw);
        for (var i = 0; i < fields.Length; i++)
        {
            item.MarkLabel(labels[i]);
            item.Emit(OpCodes.Ldarg_0);
            item.Emit(OpCodes.Ldfld, fields[i]);
            if (fields[i].FieldType.IsValueType) item.Emit(OpCodes.Box, fields[i].FieldType);
            item.Emit(OpCodes.Ret);
        }

        var bind = typeof(Compiler).GetMethod(nameof(CompileRecord), BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(type.CreateType()!).CreateDelegate<Bind>();
        return bind(descriptor, edges);

        ILGenerator Getter(string name, Type result, Type[] args)
        {
            var getter = type.DefineMethod("get_" + name,
                MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final |
                MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.NewSlot, result, args);
            type.DefineMethodOverride(getter, typeof(ITuple).GetProperty(name)!.GetMethod!);
            return getter.GetILGenerator();
        }
    }

    private static Codec CompileRecord<T>(SchemaTypeDescriptor descriptor, object[] edges) where T : class, ITuple
    {
        var kind = descriptor.Kind;
        var tagged = kind is K.GeneratedClass or K.GeneratedStruct;
        var fields = descriptor.Fields!;
        var create = Method("Create", typeof(ITuple), [typeof(ReadOnlySpan<object?>)]);
        var read = Method("Read", typeof(T), [typeof(SequenceReader<byte>).MakeByRefType()]);
        var write = Method("Write", typeof(void), [typeof(IBufferWriter<byte>), typeof(T)]);
        var factory = create.GetILGenerator();
        var decoder = read.GetILGenerator();
        var encoder = write.GetILGenerator();
        var values = new LocalBuilder[fields.Count];

        // The parameter vector transmits all inline arguments before its framed arguments.
        // Store the results in locals so the immutable constructor still receives slot order.
        var order = kind == K.Arguments ? fields.OrderBy(f => f.IsLengthDelimited) : fields.AsEnumerable();
        foreach (var field in order)
        {
            var slot = field.Slot;
            var member = typeof(T).GetField($"F{slot}")!;
            var edge = edges[slot].GetType();
            LoadEdge(encoder, slot, edge);
            encoder.Emit(OpCodes.Ldarg_2);
            encoder.Emit(OpCodes.Ldfld, member);
            encoder.Emit(OpCodes.Call, edge.GetMethod(nameof(Edge<int>.Write))!);

            LoadEdge(decoder, slot, edge);
            decoder.Emit(OpCodes.Call, edge.GetMethod(nameof(Edge<int>.Read))!);
            values[slot] = decoder.DeclareLocal(member.FieldType);
            decoder.Emit(OpCodes.Stloc, values[slot]);
        }
        encoder.Emit(OpCodes.Ret);
        for (var i = 0; i < fields.Count; i++)
        {
            var edge = edges[i].GetType();
            LoadEdge(factory, i, edge);
            factory.Emit(OpCodes.Call, edge.GetMethod(nameof(Edge<int>.Extract))!);
            decoder.Emit(OpCodes.Ldloc, values[i]);
        }
        var ctor = typeof(T).GetConstructors().Single();
        factory.Emit(OpCodes.Newobj, ctor);
        factory.Emit(OpCodes.Ret);
        decoder.Emit(OpCodes.Newobj, ctor);
        decoder.Emit(OpCodes.Ret);

        var encode = write.CreateDelegate<Action<IBufferWriter<byte>, T>>(edges);
        var decode = read.CreateDelegate<Reader<T>>(edges);
        return new Codec<T?>(Write, Read)
        {
            CreateRecord = create.CreateDelegate<RecordFactory>(edges),
            FieldCount = fields.Count
        };

        void Write(IBufferWriter<byte> output, T? value)
        {
            if (kind == K.Struct) Wire.WriteUnmanaged(output, value is null ? byte.MaxValue : (byte)fields.Count);
            else if (kind == K.GeneratedClass) Wire.WritePresence(output, value is not null);
            else if (value is null) throw Codec.Invalid("Null argument vector or value type.");
            if (value is null) return;
            encode(output, value);
            if (tagged) Wire.WriteObjectEnd(output);
        }

        T? Read(ref SequenceReader<byte> input)
        {
            if (kind == K.Struct)
            {
                var count = Wire.ReadUnmanaged<byte>(ref input);
                if (count == byte.MaxValue) return null;
                if (count != fields.Count) throw Wire.DataLoss("Unexpected SharpPack field count.");
            }
            if (kind == K.GeneratedClass && !Wire.ReadPresence(ref input)) return null;
            var result = decode(ref input);
            if (tagged && (!input.TryRead(out var end) || end != 0))
                throw Wire.DataLoss("Expected the tagged object terminator.");
            return result;
        }

        static DynamicMethod Method(string name, Type result, Type[] parameters)
            => new(name, result, [typeof(object[]), .. parameters], typeof(Compiler));

        static void LoadEdge(ILGenerator il, int slot, Type edge)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4, slot);
            il.Emit(OpCodes.Ldelem_Ref);
            il.Emit(OpCodes.Castclass, edge);
            il.Emit(OpCodes.Ldarg_1);
        }
    }
}
