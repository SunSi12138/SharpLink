namespace SharpLink.Server;

// Carry the routing facts by value. Only a partition selector needs the public
// reference snapshot, which it is free to retain after the callback returns.
internal readonly record struct AdmissionRequestContext(
    long ContractId,
    long MethodId,
    RpcMethodKind MethodKind,
    string ConnectionId,
    SharpLinkAuthenticationContext? AuthenticationContext,
    SharpLinkMetadata? Metadata,
    SharpLinkAdmissionContext? Original = null)
{
    internal AdmissionRequestContext(SharpLinkAdmissionContext source)
        : this(source.ContractId, source.MethodId, source.MethodKind, source.ConnectionId, source.AuthenticationContext,
            source.Metadata, source)
    {
    }

    internal SharpLinkAdmissionContext Materialize()
        => Original ?? new(ContractId, MethodId, MethodKind, ConnectionId, AuthenticationContext, Metadata);
}
