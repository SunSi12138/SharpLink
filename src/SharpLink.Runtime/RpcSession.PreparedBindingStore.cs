namespace SharpLink.Runtime;

internal sealed partial class RpcSession
{
    // All mutations hold _preparedBindingGate. Most sessions have either no
    // generated client binding or one receipt. Only a second distinct contract
    // requires a dictionary. The independent schema table remains separate.
    private struct PreparedBindingStore
    {
        private object? _storage;

        public readonly int Count => _storage switch
        {
            Dictionary<long, PreparedContractRoute> bindings => bindings.Count,
            PreparedContractRoute => 1,
            _ => 0
        };

        public readonly bool TryGetValue(long contract, out PreparedContractRoute route)
        {
            if (_storage is Dictionary<long, PreparedContractRoute> bindings)
                return bindings.TryGetValue(contract, out route!);
            if (_storage is PreparedContractRoute current && current.Acknowledgement.Contract == contract)
            {
                route = current;
                return true;
            }
            route = null!;
            return false;
        }

        public void Add(long contract, PreparedContractRoute route)
        {
            if (TryGetValue(contract, out _))
                throw InvalidContractBindingFrame("Duplicate generated contract.");
            this[contract] = route;
        }

        public PreparedContractRoute this[long contract]
        {
            set
            {
                if (_storage is Dictionary<long, PreparedContractRoute> bindings)
                    bindings[contract] = value;
                else if (_storage is PreparedContractRoute single && single.Acknowledgement.Contract != contract)
                {
                    _storage = new Dictionary<long, PreparedContractRoute>
                    {
                        [single.Acknowledgement.Contract] = single,
                        [contract] = value
                    };
                }
                else
                    _storage = value;
            }
        }

        public void Remove(long contract) => Remove(contract, out _);

        public bool Remove(long contract, out PreparedContractRoute removed)
        {
            if (_storage is Dictionary<long, PreparedContractRoute> bindings)
            {
                if (!bindings.Remove(contract, out removed!))
                    return false;
                if (bindings.Count == 1)
                {
                    foreach (var entry in bindings)
                    {
                        _storage = entry.Value;
                        break;
                    }
                }
                return true;
            }
            if (!TryGetValue(contract, out removed))
                return false;
            _storage = null;
            return true;
        }

        public readonly Enumerator GetEnumerator() => new(_storage);

        // Retirement may remove a binding or promote a candidate while iterating.
        // An existing enumerator keeps its original dictionary through demotion,
        // including the last surviving entry if it has not been visited yet.
        public struct Enumerator
        {
            private readonly PreparedContractRoute? _single;
            private bool _visited;
            private Dictionary<long, PreparedContractRoute>.Enumerator _entries;
            private readonly bool _many;

            public Enumerator(object? storage)
            {
                _single = storage as PreparedContractRoute;
                if (storage is Dictionary<long, PreparedContractRoute> entries)
                {
                    _entries = entries.GetEnumerator();
                    _many = true;
                }
            }

            public KeyValuePair<long, PreparedContractRoute> Current => _single is { } route
                ? new(route.Acknowledgement.Contract, route)
                : _entries.Current;

            public bool MoveNext()
            {
                if (_many)
                    return _entries.MoveNext();
                if (_visited || _single is null)
                    return false;
                _visited = true;
                return true;
            }
        }
    }
}
