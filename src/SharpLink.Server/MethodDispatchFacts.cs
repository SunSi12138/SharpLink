namespace SharpLink.Server;

// Stored with the stub and codecs of one exact registration. A call copies
// this scalar record before admission; a waiting call does not root an ALC.
internal readonly record struct PreparedMethodFacts(RpcMethodDescriptor Descriptor, int ExecutorSlot,
    bool CanOmitCallContext = false, bool UsesCallContextValue = false, bool SupportsUnaryInterception = false);
