using System.Text;
using SharpLink.Abstractions;
using SharpLink.Schema;

namespace SharpLink.Cli;

internal sealed partial class ContractSource
{
    // Share DTOs between contracts only when their complete generated declarations match.
    // Keep a single bounded output buffer and consume schema documents sequentially.
    internal sealed class AssemblySource(RpcHash128 expected)
    {
        private readonly StringBuilder _source = new();
        private readonly Dictionary<string, string> _dtos = new(StringComparer.Ordinal);
        private readonly SortedDictionary<long, string> _contracts = [];
        private string? _assemblyName;

        internal HashSet<string> Names { get; } = new(StringComparer.Ordinal);
        internal bool IsEmpty => _contracts.Count == 0;
        internal bool HasDto(string name) => _dtos.ContainsKey(name);

        internal bool AlreadyDeclared(string name, string declaration)
        {
            if (_dtos.TryAdd(name, declaration))
                return false;
            Require(declaration == _dtos[name], "Incompatible declarations for a shared DTO.");
            return true;
        }

        internal void Add(SharpLinkContractSchema schema)
        {
            try
            {
                SharpLinkSchemaValidator.Validate(schema);
                _assemblyName ??= schema.AssemblyName;
                Require(schema.AssemblyName == _assemblyName, "Inconsistent assembly names.", "assemblyName");
                Require(!_contracts.ContainsKey(schema.ContractId), "Duplicate contract.", "contractId");
                var contract = new ContractSource(schema, this);
                var source = contract.Render();
                if (source.Length > MaxSourceLength - _source.Length)
                    throw SourceLimit("Generated assembly exceeds 1 MiB.");
                _contracts.Add(schema.ContractId, Hash(contract._contractParts));
                _source.Append(source);
            }
            catch (Exception error) when (error is InvalidDataException or SharpLinkException)
            {
                // Paths refer to the failing document, which may differ from the selected contract.
                error.Data["ContractId"] = schema.ContractId;
                error.Data["SchemaPath"] ??= "$";
                throw;
            }
        }

        internal string Finish()
        {
            var parts = new List<string>
            {
                "rpc-assembly/v1", _assemblyName ?? "", _contracts.Count.ToString(Invariant)
            };
            foreach (var (id, hash) in _contracts)
            {
                parts.Add(id.ToString(Invariant));
                parts.Add(hash);
            }
            Require(!IsEmpty && Hash(parts) == expected.ToString(),
                "Cannot reproduce the original assembly identity. Some contracts may be hidden or unavailable.", "assemblyHash");
            return _source.ToString();
        }
    }
}
