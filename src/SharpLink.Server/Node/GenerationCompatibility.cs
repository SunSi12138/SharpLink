using System.Text.Json;
using SharpLink.Server;

namespace SharpLink;

internal sealed partial class ServiceGeneration
{
    // Only scalar identities cross generations. Each entry is a proven old
    // projection. Schema callers additionally need a continuous owner identity.
    private Dictionary<(long Method, ulong Signature), bool>? _priorViews;

    internal bool Accepts(SharpLinkGeneratedMethodDescriptor method, ulong signature, RpcHash128 owner)
        => signature == method.SignatureHash ||
           _priorViews != null && _priorViews.TryGetValue((method.MethodId, signature), out var sameOwner)
                               && (owner.IsEmpty || sameOwner);

    // Only a successful Preserves check can publish a staged generation.
    // Offers must describe that check without calling the manifest again.
    internal RpcHash128 StagedOwnerHash { get; private set; }

    // Runs once, before the candidate is visible. Equal native codec policies
    // are necessary but erase some optional tagged reference annotations.
    internal bool Preserves(ServiceGeneration primary)
    {
        StagedOwnerHash = Manifest.RpcAssemblyHash;
        var sameOwner = StagedOwnerHash == primary.Manifest.RpcAssemblyHash;
        foreach (var old in primary.Contract.Methods)
        {
            var next = Contract.Methods.FirstOrDefault(m => m.MethodId == old.MethodId);
            if (next == null || next.Kind != old.Kind || next.NativeBinding != old.NativeBinding ||
                old.NativeBinding == 0 || old.SignatureHash == 0 || next.SignatureHash == 0)
                return false;
            if (next.SignatureHash != old.SignatureHash)
                (_priorViews ??= []).Add((old.MethodId, old.SignatureHash), sameOwner);
        }

        if (_priorViews != null && !PreservesProjection(primary)) return false;

        // A -> B -> C preserves A by transitivity even when B and C have
        // identical signatures. Ordinary replacement starts a fresh history.
        if (primary._priorViews != null)
            foreach (var (key, continuous) in primary._priorViews)
                (_priorViews ??= []).TryAdd(key, continuous && sameOwner);
        return true;
    }

    private bool PreservesProjection(ServiceGeneration primary)
    {
        if (primary.Manifest is not ISharpLinkGeneratedSchemaManifest before ||
            Manifest is not ISharpLinkGeneratedSchemaManifest after) return false;
        var original = before.GetSchema(primary.Contract.ContractType);
        var candidate = after.GetSchema(Contract.ContractType);
        if (original.IsEmpty || original.Length > ContractBindingWire.MaxSchemaBytes ||
            candidate.IsEmpty || candidate.Length > ContractBindingWire.MaxSchemaBytes) return false;
        try
        {
            return CanarySchema.Preserves(primary.Contract, Contract, original, candidate, requireSymmetry: false);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException
                                      or FormatException or ArgumentException)
        {
            // Missing or malformed local graphs cannot prove compatibility.
            return false;
        }
    }
}
