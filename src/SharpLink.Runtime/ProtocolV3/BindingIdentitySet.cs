namespace SharpLink.Runtime;

// Short-lived duplicate detection while reading a Bind or handshake. The
// common single-contract exchange needs no extra collections. Larger offers
// retain hash-based lookup rather than quadratic scans of untrusted input.
internal struct BindingIdentitySet<T> where T : unmanaged, IEquatable<T>
{
    private const int InlineCapacity = 4;

    [InlineArray(InlineCapacity)]
    private struct InlineValues
    {
        private T _element0;
    }

    private InlineValues _values;
    private int _count;
    private HashSet<T>? _many;

    internal readonly int Count => _many?.Count ?? _count;

    internal readonly bool Contains(T value)
    {
        if (_many is not null)
            return _many.Contains(value);
        for (var i = 0; i < _count; i++)
            if (_values[i].Equals(value))
                return true;
        return false;
    }

    internal bool Add(T value)
    {
        if (_many is not null)
            return _many.Add(value);
        if (Contains(value))
            return false;
        if (_count < InlineCapacity)
        {
            _values[_count++] = value;
            return true;
        }

        var many = new HashSet<T>(InlineCapacity + 1);
        for (var i = 0; i < _count; i++)
            many.Add(_values[i]);
        _many = many;
        return many.Add(value);
    }

    internal void Clear()
    {
        _count = 0;
        _many?.Clear();
    }
}
