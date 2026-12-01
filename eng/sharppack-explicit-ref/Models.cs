using SharpPack;

namespace SharpPackRefExperiment;

// Exact SharpPack 2.0.0 source generator and ordinary object-member format.
[SharpPackable]
public sealed partial class Reading
{
    public int Id { get; set; }
    public long Stamp { get; set; }
    public List<int>? Samples { get; set; }
    public string? Tag { get; set; }
}

[SharpPackable]
public sealed partial class ReadingV1
{
    public int Id { get; set; }
    public long Stamp { get; set; }
}

[SharpPackable]
public sealed partial class ConstructorReading(int id)
{
    public int Id { get; } = id;
}

[SharpPackable]
public partial struct ValueReading
{
    public int Id { get; set; }
    public long Stamp { get; set; }
}
