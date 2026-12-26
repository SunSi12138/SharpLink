using System.Collections;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace SharpLink.Sdk;

/// <summary>Represents an immutable, ordered collection of RPC metadata entries.</summary>
/// <example>
/// <code>
/// var metadata = new SharpLinkMetadata(
///     new KeyValuePair&lt;string, string&gt;("tenant", "factory-a"));
/// </code>
/// </example>
public sealed class SharpLinkMetadata : IReadOnlyList<KeyValuePair<string, string>>
{
    // A validated key is never null, so a default first entry denotes an empty snapshot.
    private readonly KeyValuePair<string, string> _first;
    private readonly KeyValuePair<string, string>[] _remaining;

    /// <summary>Creates an immutable metadata snapshot.</summary>
    /// <param name="entries">Ordered metadata entries with non-empty keys and non-null values.</param>
    public SharpLinkMetadata(params KeyValuePair<string, string>[] entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        _remaining = entries.Length > 1 ? new KeyValuePair<string, string>[entries.Length - 1] : [];
        for (var index = 0; index < entries.Length; index++)
        {
            var entry = entries[index];
            if (string.IsNullOrWhiteSpace(entry.Key))
                throw new ArgumentException("Metadata keys cannot be null, empty, or whitespace.", nameof(entries));
            if (entry.Value is null)
                throw new ArgumentException("Metadata values cannot be null.", nameof(entries));
            if (index == 0)
                _first = entry;
            else
                _remaining[index - 1] = entry;
        }
    }

    private SharpLinkMetadata(KeyValuePair<string, string> first, KeyValuePair<string, string>[] remaining)
    {
        _first = first;
        _remaining = remaining;
    }

    // Preserve the internal entry point used by the 3.0.0 Runtime assembly.
    internal static SharpLinkMetadata FromValidatedEntries(KeyValuePair<string, string>[] validatedEntries)
        => new(validatedEntries);

    // The decoder transfers sole ownership of the validated tail.
    internal static SharpLinkMetadata FromValidatedEntries(
        KeyValuePair<string, string> first, KeyValuePair<string, string>[] remaining)
        => new(first, remaining);

    /// <summary>Gets the number of metadata entries.</summary>
    public int Count => _remaining.Length + (_first.Key is null ? 0 : 1);

    /// <summary>Gets one metadata entry by insertion order.</summary>
    /// <param name="index">The zero-based entry index.</param>
    public KeyValuePair<string, string> this[int index]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            // Let the test for a tail entry also prove the array access is in bounds.
            var remaining = _remaining;
            var tailIndex = unchecked(index - 1);
            if (unchecked((uint)tailIndex) < (uint)remaining.Length)
                return remaining[tailIndex];
            if (index == 0 && _first.Key is not null)
                return _first;
            throw new IndexOutOfRangeException();
        }
    }

    /// <summary>Returns an enumerator over the immutable entries.</summary>
    public IEnumerator<KeyValuePair<string, string>> GetEnumerator()
        => Count == 0
            ? ((IEnumerable<KeyValuePair<string, string>>)_remaining).GetEnumerator()
            : new Enumerator(this);

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private sealed class Enumerator : IEnumerator<KeyValuePair<string, string>>
    {
        private readonly SharpLinkMetadata _metadata;
        private readonly int _count;
        private int _index = -1;

        internal Enumerator(SharpLinkMetadata metadata)
        {
            _metadata = metadata;
            _count = metadata.Count;
        }

        public KeyValuePair<string, string> Current => (uint)_index < (uint)_count
            ? _metadata[_index]
            : throw new InvalidOperationException("The enumerator is not positioned on an entry.");

        object IEnumerator.Current => Current;

        public bool MoveNext() => _index < _count && ++_index < _count;

        public void Reset() => _index = -1;

        public void Dispose() { }
    }
}
