namespace SharpLink.Runtime;

// Only an admitted generated invocation can authorize the static output credit path.
// A contended send resolves this outside the flow gate; ready sends never resolve it.
internal interface IGeneratedOutputCreditRegistration
{
    bool IsStaticRegistration { get; }
}
