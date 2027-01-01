namespace SharpLink.Generator;

public partial class RpcGenerator
{
    private static void AppendCollectionCodec(
        StringBuilder sb,
        GeneratedCodecModel model,
        IReadOnlyDictionary<string, string> concreteCodecTypes,
        bool directReadItem)
    {
        sb.AppendLine($"internal sealed class {model.CodecName} : IRpcCodec<{model.TypeName}>, IRpcGeneratedCompositeCodec<{model.TypeName}>");
        sb.AppendLine("{");
        if (model.Kind == GeneratedCodecKind.Dictionary)
        {
            sb.AppendLine($"    private readonly {GetCodecStorageType(model.KeyType!, model.KeyType!, concreteCodecTypes)} __keyCodec;");
            sb.AppendLine($"    private readonly {GetCodecStorageType(model.ValueType!, model.ValueType!, concreteCodecTypes)} __valueCodec;");
        }
        else
        {
            sb.AppendLine($"    private readonly {GetCodecStorageType(model.ElementType!, model.ElementType!, concreteCodecTypes)} __elementCodec;");
        }
        sb.AppendLine();
        sb.AppendLine($"    internal {model.CodecName}(IRpcCodecProvider provider)");
        sb.AppendLine("    {");
        sb.AppendLine("        ArgumentNullException.ThrowIfNull(provider);");
        AppendBindingCache(sb, model.TypeName, model.CodecName, concreteCodecTypes);
        if (model.Kind == GeneratedCodecKind.Dictionary)
        {
            sb.AppendLine($"        __keyCodec = {GetCodecResolveExpression("provider", model.KeyType!, model.KeyType!, concreteCodecTypes, bind: false)};");
            sb.AppendLine($"        __valueCodec = {GetCodecResolveExpression("provider", model.ValueType!, model.ValueType!, concreteCodecTypes, bind: false)};");
        }
        else
        {
            sb.AppendLine($"        __elementCodec = {GetCodecResolveExpression("provider", model.ElementType!, model.ElementType!, concreteCodecTypes, bind: false)};");
        }
        sb.AppendLine("    }");
        sb.AppendLine();
        AppendCollectionBindingConstructor(sb, model.TypeName, model.CodecName, concreteCodecTypes,
            model.Kind == GeneratedCodecKind.Dictionary
                ? [new(model.KeyType!, "__keyCodec", 0), new(model.ValueType!, "__valueCodec", 1)]
                : [new(model.ElementType!, "__elementCodec", 0)], dto: false);
        if (model.CollectionBindings.Any(static u => u.RejectNull) && model.Kind != GeneratedCodecKind.Dictionary)
        {
            sb.AppendLine($"    private {model.ElementType} __ReadItem({model.ElementType}? item)");
            sb.AppendLine("        => item is null && __nullError.HasValue ? throw RpcGeneratedCodecWire.DataLoss(\"Null collection element.\") : item!;");
            sb.AppendLine();
        }
        AppendCompositeWriteSignature(sb, model.TypeName);
        sb.AppendLine("    {");
        sb.AppendLine("        ArgumentNullException.ThrowIfNull(writer);");
        sb.AppendLine("        var rpcWriter = writer as IRpcByteBufferWriter ?? throw new InvalidOperationException(\"Generated collection Codecs require the SharpLink packet writer.\");");
        AppendCollectionWrite(sb, model, directReadItem);
        sb.AppendLine("    }");
        sb.AppendLine();
        var returnType = model.IsReferenceType ? model.TypeName + "?" : model.TypeName;
        AppendCompositeReadSignature(sb, returnType);
        sb.AppendLine("    {");
        AppendCollectionRead(sb, model, directReadItem);
        sb.AppendLine("    }");
        AppendFactory(sb, model);
        sb.AppendLine("}");
        sb.AppendLine();
    }

    private static void AppendCollectionWrite(StringBuilder sb, GeneratedCodecModel model, bool directReadItem)
    {
        var guard = model.CollectionBindings.Any(static u => u.RejectNull);
        if (model.Kind == GeneratedCodecKind.Nullable)
        {
            sb.AppendLine("        if (!value.HasValue)");
            sb.AppendLine("        {");
            sb.AppendLine("            RpcGeneratedCodecWire.WritePresence(writer, false);");
            sb.AppendLine("            return;");
            sb.AppendLine("        }");
            sb.AppendLine("        RpcGeneratedCodecWire.WritePresence(writer, true);");
            sb.AppendLine("        __elementCodec.Serialize(value.Value, writer, ref budget);");
            return;
        }

        var nullCondition = model.Kind switch
        {
            GeneratedCodecKind.Array or GeneratedCodecKind.List or GeneratedCodecKind.Dictionary => "value is null",
            GeneratedCodecKind.ImmutableArray => "value.IsDefault",
            _ => null
        };
        if (nullCondition is not null)
        {
            sb.AppendLine($"        if ({nullCondition})");
            sb.AppendLine("        {");
            sb.AppendLine("            RpcGeneratedCodecWire.WriteCollectionCount(writer, 0, true);");
            sb.AppendLine("            return;");
            sb.AppendLine("        }");
        }
        var countExpression = model.Kind == GeneratedCodecKind.Dictionary ? "value.Count" : "value.Length";
        if (model.Kind == GeneratedCodecKind.List)
            countExpression = "value.Count";
        var itemExpression = model.Kind is GeneratedCodecKind.Memory or GeneratedCodecKind.ReadOnlyMemory
            ? "value.Span[index]"
            : "value[index]";
        sb.AppendLine($"        budget.Charge({countExpression});");
        if (model.ElementIsString && model.Kind != GeneratedCodecKind.Dictionary)
        {
            sb.AppendLine($"        var __countMarker = checked((uint){countExpression} + 1U);");
            sb.AppendLine("        var __encodedSize = 1;");
            sb.AppendLine("        while (__countMarker >= 0x80)");
            sb.AppendLine("        {");
            sb.AppendLine("            __encodedSize++;");
            sb.AppendLine("            __countMarker >>= 7;");
            sb.AppendLine("        }");
            sb.AppendLine($"        for (var __index = 0; __index < {countExpression}; __index++)");
            sb.AppendLine("        {");
            sb.AppendLine($"            var __item = {itemExpression.Replace("index", "__index")};");
            sb.AppendLine("            if (__item is not null && __item.Length > (RpcGeneratedCodecWire.MaximumStringPayloadBytes / 2))");
            sb.AppendLine("                throw new ArgumentOutOfRangeException(nameof(__item), \"Serialized payload exceeds the protocol maximum.\");");
            sb.AppendLine("            __encodedSize = checked(__encodedSize + sizeof(uint) + sizeof(uint) + (__item is null ? 0 : __item.Length * 2));");
            sb.AppendLine("        }");
            sb.AppendLine("        rpcWriter.GetSpan(checked(__encodedSize));");
            sb.AppendLine("        rpcWriter.Advance(0);");
        }
        sb.AppendLine($"        RpcGeneratedCodecWire.WriteCollectionCount(writer, {countExpression}, false);");

        if (model.Kind == GeneratedCodecKind.Dictionary)
        {
            // Custom equality may admit multiple keys that are identical to
            // the receiving dictionary. Reject the input before submission.
            sb.AppendLine($"        var __defaultComparer = global::System.Collections.Generic.EqualityComparer<{model.KeyType!}>.Default;");
            sb.AppendLine("        var __seen = global::System.Object.ReferenceEquals(value.Comparer, __defaultComparer) ||");
            sb.AppendLine("            global::System.Object.ReferenceEquals(value.Comparer, global::System.StringComparer.Ordinal)");
            sb.AppendLine($"            ? null : new global::System.Collections.Generic.HashSet<{model.KeyType!}>(__defaultComparer);");
            sb.AppendLine("        foreach (var pair in value)");
            sb.AppendLine("        {");
            sb.AppendLine("            if (__seen is not null && !__seen.Add(pair.Key))");
            sb.AppendLine("                throw new SharpLinkException(SharpLinkErrorCode.InvalidArgument, \"Duplicate map key.\");");
            if (guard)
                AppendRejectNullWrite(sb, "pair.Value");
            AppendLengthWrappedWrite(sb, "__keyCodec", "pair.Key", "key", 12);
            AppendLengthWrappedWrite(sb, "__valueCodec", guard ? "pair.Value!" : "pair.Value", "value", 12);
            sb.AppendLine("        }");
            return;
        }

        sb.AppendLine($"        for (var index = 0; index < {countExpression}; index++)");
        sb.AppendLine("        {");
        sb.AppendLine($"            var item = {itemExpression};");
        if (guard)
            AppendRejectNullWrite(sb, "item");
        AppendLengthWrappedWrite(sb, "__elementCodec", guard ? "item!" : "item", "item", 12, model.ElementIsString || directReadItem);
        sb.AppendLine("        }");
    }

    private static void AppendRejectNullWrite(StringBuilder sb, string item)
    {
        sb.AppendLine($"            if ({item} is null && __nullError is {{ }} error)");
        sb.AppendLine("                throw new SharpLinkException(error, \"Null collection element.\");");
    }

    private static void AppendLengthWrappedWrite(
        StringBuilder sb,
        string codec,
        string value,
        string suffix,
        int spaces,
        bool scalar = false)
    {
        var budgetArgument = scalar ? "" : ", ref budget";
        var indent = new string(' ', spaces);
        sb.AppendLine($"{indent}var {suffix}LengthToken = RpcGeneratedCodecWire.BeginLength(rpcWriter);");
        sb.AppendLine($"{indent}{codec}.Serialize({value}, writer{budgetArgument});");
        sb.AppendLine($"{indent}RpcGeneratedCodecWire.EndLength(rpcWriter, {suffix}LengthToken);");
    }

    private static void AppendCollectionRead(StringBuilder sb, GeneratedCodecModel model, bool directReadItem)
    {
        sb.AppendLine("        var reader = new SequenceReader<byte>(buffer);");
        if (model.Kind == GeneratedCodecKind.Nullable)
        {
            sb.AppendLine("        if (!RpcGeneratedCodecWire.ReadPresence(ref reader))");
            sb.AppendLine("        {");
            sb.AppendLine("            RpcGeneratedCodecWire.EnsureFullyConsumed(reader);");
            sb.AppendLine("            return default;");
            sb.AppendLine("        }");
            sb.AppendLine("        var item = __elementCodec.Deserialize(reader.Sequence.Slice(reader.Position), ref budget);");
            sb.AppendLine("        return item;");
            return;
        }

        sb.AppendLine("        var count = RpcGeneratedCodecWire.ReadCollectionCount(ref reader);");
        sb.AppendLine("        if (count < 0)");
        sb.AppendLine("        {");
        sb.AppendLine("            RpcGeneratedCodecWire.EnsureFullyConsumed(reader);");
        if (model.Kind is GeneratedCodecKind.Array or GeneratedCodecKind.List or GeneratedCodecKind.Dictionary)
            sb.AppendLine("            return null;");
        else
            sb.AppendLine("            return default;");
        sb.AppendLine("        }");

        if (model.Kind == GeneratedCodecKind.Dictionary)
        {
            // Every entry needs two length prefixes before any key or value bytes.
            sb.AppendLine("        if (count > reader.Remaining / (2 * sizeof(uint)))");
            sb.AppendLine("            throw RpcGeneratedCodecWire.DataLoss(\"Invalid dictionary count.\");");
        }
        sb.AppendLine("        budget.Charge(count);");

        if (model.Kind == GeneratedCodecKind.Dictionary)
        {
            sb.AppendLine($"        var result = new {model.TypeName}(count);");
            sb.AppendLine("        for (var index = 0; index < count; index++)");
            sb.AppendLine("        {");
            sb.AppendLine("            var key = __keyCodec.Deserialize(RpcGeneratedCodecWire.ReadLengthDelimited(ref reader), ref budget);");
            sb.AppendLine("            var value = __valueCodec.Deserialize(RpcGeneratedCodecWire.ReadLengthDelimited(ref reader), ref budget);");
            sb.AppendLine("            if (key is null)");
            sb.AppendLine("                throw RpcGeneratedCodecWire.DataLoss(\"Generated dictionary contains a null key.\");");
            if (model.CollectionBindings.Any(static u => u.RejectNull))
            {
                sb.AppendLine("            if (value is null && __nullError.HasValue)");
                sb.AppendLine("                throw RpcGeneratedCodecWire.DataLoss(\"Null map value.\");");
            }
            sb.AppendLine("            if (!result.TryAdd(key!, value!))");
            sb.AppendLine("                throw RpcGeneratedCodecWire.DataLoss(\"Generated dictionary contains a duplicate key.\");");
            sb.AppendLine("        }");
            sb.AppendLine("        RpcGeneratedCodecWire.EnsureFullyConsumed(reader);");
            sb.AppendLine("        return result;");
            return;
        }

        if (model.Kind == GeneratedCodecKind.List)
        {
            sb.AppendLine($"        var result = new {model.TypeName}(count);");
            AppendCollectionItemsRead(sb, directReadItem, model, isList: true);
            sb.AppendLine("        RpcGeneratedCodecWire.EnsureFullyConsumed(reader);");
            sb.AppendLine("        return result;");
            return;
        }

        if (model.Kind == GeneratedCodecKind.ImmutableArray)
        {
            sb.AppendLine("        if (count == 0)");
            sb.AppendLine("        {");
            sb.AppendLine("            RpcGeneratedCodecWire.EnsureFullyConsumed(reader);");
            sb.AppendLine($"            return {model.TypeName}.Empty;");
            sb.AppendLine("        }");
        }

        if (model.Kind is GeneratedCodecKind.Array or GeneratedCodecKind.Memory or GeneratedCodecKind.ReadOnlyMemory)
            sb.AppendLine($"        var items = count == 0 ? global::System.Array.Empty<{model.ElementType}>() : new {GetArrayCreationType(model.ElementType!, "count")};");
        else
            sb.AppendLine($"        var items = new {GetArrayCreationType(model.ElementType!, "count")};");
        AppendCollectionItemsRead(sb, directReadItem, model, isList: false);
        sb.AppendLine("        RpcGeneratedCodecWire.EnsureFullyConsumed(reader);");
        var returnExpression = model.Kind switch
        {
            GeneratedCodecKind.Array => "items",
            GeneratedCodecKind.Memory => $"new {model.TypeName}(items)",
            GeneratedCodecKind.ReadOnlyMemory => $"new {model.TypeName}(items)",
            // The decoder owns the fresh array and never exposes a mutable alias.
            GeneratedCodecKind.ImmutableArray => "global::System.Runtime.InteropServices.ImmutableCollectionsMarshal.AsImmutableArray(items)",
            _ => "items"
        };
        sb.AppendLine($"        return {returnExpression};");
    }

    private static void AppendCollectionItemsRead(StringBuilder sb, bool directReadItem, GeneratedCodecModel model, bool isList)
    {
        var fallback = model.ElementIsString || directReadItem
            ? "__elementCodec.Deserialize(RpcGeneratedCodecWire.ReadLengthDelimited(ref reader))!"
            : "__elementCodec.Deserialize(RpcGeneratedCodecWire.ReadLengthDelimited(ref reader), ref budget)!";
        if (!directReadItem)
        {
            sb.AppendLine("        for (var index = 0; index < count; index++)");
            sb.AppendLine($"            {Store(fallback)}");
            return;
        }

        // Commit a run of complete frames with one advance. At a segment boundary
        // start a new run, otherwise let the ordinary codec consume one frame.
        sb.AppendLine("        for (var index = 0; index < count;)");
        sb.AppendLine("        {");
        sb.AppendLine("            var batch = reader.UnreadSpan;");
        sb.AppendLine("            while (index < count && batch.Length >= sizeof(uint))");
        sb.AppendLine("            {");
        sb.AppendLine("                var length = global::System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(batch);");
        sb.AppendLine("                if (length > (uint)(batch.Length - sizeof(uint)) ||");
        sb.AppendLine("                    !__elementCodec.TryDeserializeOrdered(batch.Slice(sizeof(uint), (int)length), out var item))");
        sb.AppendLine("                    break;");
        sb.AppendLine($"                {Store("item!")}");
        sb.AppendLine("                index++;");
        sb.AppendLine("                batch = batch.Slice(sizeof(uint) + (int)length);");
        sb.AppendLine("            }");
        sb.AppendLine("            reader.Advance(reader.UnreadSpan.Length - batch.Length);");
        sb.AppendLine("            if (index < count && (!batch.IsEmpty || reader.End))");
        sb.AppendLine("            {");
        sb.AppendLine($"                {Store(fallback)}");
        sb.AppendLine("                index++;");
        sb.AppendLine("            }");
        sb.AppendLine("        }");

        string Store(string value)
        {
            if (model.CollectionBindings.Any(static u => u.RejectNull))
                value = $"__ReadItem({value})";
            return isList ? $"result.Add({value});" : $"items[index] = {value};";
        }
    }

    private static string GetArrayCreationType(string elementType, string lengthExpression)
    {
        // Only the trailing array ranks belong to the element type itself.
        // Ranks inside generic type arguments must not receive the allocation length.
        var suffixStart = elementType.Length;
        while (suffixStart >= 2 &&
               elementType.Substring(suffixStart - 2, 2) == "[]")
            suffixStart -= 2;
        return elementType.Substring(0, suffixStart) + "[" + lengthExpression + "]" +
               elementType.Substring(suffixStart);
    }
}
