// Build-only witness. Resolves the generator's AssemblyRef in its own compiler load context.
using System;
using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.Loader;
using System.Security.Cryptography;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class PairedWitness : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        ImmutableArray.Create(new DiagnosticDescriptor("PAIR001", "Compiler witness",
            "Missing compiler witness", "Build", DiagnosticSeverity.Error, true));

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationAction(c =>
        {
            var assemblies = AppDomain.CurrentDomain.GetAssemblies();
            var gen = assemblies.Single(a => a.GetName().Name == "SharpLink.Generator");
            var reference = gen.GetReferencedAssemblies().Single(a => a.Name == "System.Text.Json");
            var json = AssemblyLoadContext.GetLoadContext(gen).LoadFromAssemblyName(reference);
            string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
            File.WriteAllLines(Environment.GetEnvironmentVariable("PAIR_WITNESS"), new[] {
                c.Compilation.AssemblyName, Environment.Version.ToString(), Hash(gen.Location),
                reference.FullName, json.Location, FileVersionInfo.GetVersionInfo(json.Location).ProductVersion,
                Hash(json.Location), assemblies.Contains(json).ToString()
            });
        });
    }
}
