namespace SharpLink.Runtime;

// Only an admitted generated invocation can authorize the static output credit path.
internal interface IGeneratedOutputCreditRegistration
{
    bool IsStaticRegistration { get; }
}
