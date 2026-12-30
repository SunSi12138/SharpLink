namespace SharpLink.Runtime;

// The generated writer owns a snapshot of its invocation generation. This
// property is queried inside admission locks and must only read framework state.
internal interface IGeneratedOutputStop
{
    bool IsStopped { get; }
}

// Only an admitted generated invocation can authorize the static output credit path.
// A contended send resolves this outside the flow gate; ready sends never resolve it.
internal interface IGeneratedOutputCreditRegistration
{
    bool IsStaticRegistration { get; }
}
