using System.IO;
using Microsoft.CodeAnalysis;

namespace SharpLink.Generator.Tests;

// A real Abstractions reference is supplied only to these full-generation
// compilations. The test process and legacy synthetic-SDK Roslyn fixtures must
// NOT reference it, since many fixtures deliberately redefine those types.
internal static class RealAbstractionsCompilationReference
{
    internal static MetadataReference Create()
    {
        var assembly = Path.Combine(BuildPaths.Output("SharpLink.Abstractions", "src"), "SharpLink.Abstractions.dll");
        if (!File.Exists(assembly))
            throw new FileNotFoundException(
                "Build the real SharpLink.Abstractions project before generated-compilation tests.", assembly);

        return MetadataReference.CreateFromFile(assembly);
    }
}
