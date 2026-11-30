using RustSharp.Compiler;
using RustSharp.Semantics;
using RustSharp.Syntax;

namespace RustSharp.Tests;

internal static class P2CoreTraitMethodTests
{
    public static IReadOnlyList<TestCase> All { get; } =
    [
        new("core-v1 generated trait methods execute their selected implementation", RunsSelectedImplementationAsync),
        new("core-v1 generated trait methods reject invalid declarations and calls", RejectsInvalidImplementationsAsync),
    ];

    private static Task RunsSelectedImplementationAsync() => P2CoreSourceConsumerTests.WithWorkspaceAsync(async (directory, token) =>
    {
        string input = Path.Combine(directory, "traits.rs");
        string output = Path.Combine(directory, "traits.dll");
        File.WriteAllText(input, """
            trait Transform { fn apply(value: Self) -> i32; }
            fn apply(value: i32) -> i32 { value + 1 }
            impl Transform for i32 { fn apply(value: i32) -> i32 { apply(value) } }
            impl Transform for bool { fn apply(value: bool) -> i32 { if value { 42 } else { 99 } } }
            fn main() {
                println!("{}", <i32 as Transform>::apply(10));
                println!("{}", <bool as Transform>::apply(true));
            }
            """);
        CompilationResult result = CompilerDriver.CompileFile(input, output,
            profile: CompilationProfile.SafeCoreGenericsCore, cancellationToken: token);
        AssertEx.True(result.Success, string.Join(" | ", result.Diagnostics));
        string dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
        BoundedProcessResult process = await new BoundedProcessRunner().RunAsync(
            new(dotnet, [output], directory, TimeSpan.FromSeconds(10), started => Console.WriteLine(
                $"Core trait process: pid={started.ProcessId} parent={started.ParentProcessId} start={started.StartedAt:O} command={started.CommandLine}")),
            token).ConfigureAwait(false);
        AssertEx.True(process.Succeeded && !process.OutputTruncated && !process.OutputReadTimedOut &&
            !process.OutputDrainTimedOut && !process.ProcessTreeCleanupIncomplete, process.StandardOutput + process.StandardError);
        AssertEx.Equal("11\n42\n", process.StandardOutput.Replace("\r\n", "\n", StringComparison.Ordinal));
    });

    private static Task RejectsInvalidImplementationsAsync() => P2CoreSourceConsumerTests.WithWorkspaceAsync((directory, token) =>
    {
        string input = Path.Combine(directory, "invalid.rs");
        string output = Path.Combine(directory, "invalid.dll");

        Reject("""
            trait Probe { fn probe(value: Self) -> bool; }
            fn main() { <i32 as Probe>::probe(1); }
            """, SafeCoreGenericDiagnosticCodes.Trait, "implementation");
        Reject("""
            trait Probe { fn probe(value: Self) -> bool; }
            impl Probe for i32 {}
            fn main() {}
            """, SafeCoreGenericDiagnosticCodes.Trait, "every method");
        Reject("""
            trait Probe { fn probe(value: Self) -> bool; }
            impl Probe for i32 { fn probe(value: bool) -> bool { value } }
            fn main() {}
            """, SafeCoreGenericDiagnosticCodes.Trait, "parameter");
        Reject("""
            trait Probe { fn probe(value: Self) -> bool; }
            impl Probe for i32 { fn probe(value: i32) -> i32 { value } }
            fn main() {}
            """, SafeCoreGenericDiagnosticCodes.Trait, "signature");
        Reject("""
            trait Probe { fn probe(value: Self) -> bool; }
            impl Probe for i32 { fn probe(value: i32) -> bool { true } }
            impl Probe for i32 { fn probe(value: i32) -> bool { false } }
            fn main() {}
            """, SafeCoreGenericDiagnosticCodes.Trait, "overlapping");
        Reject("""
            trait Probe { fn probe(value: Self) -> bool; }
            impl Probe for i32 { fn probe(value: i32) -> bool { true } }
            fn main() { <i32 as Probe>::unknown(1); }
            """, SafeCoreGenericDiagnosticCodes.Trait, "no method");
        Reject("""
            trait Probe { fn probe(value: Self) -> bool; }
            impl Probe for i32 { fn probe(value: i32) -> bool { true } }
            fn main() { <i32 as Probe>::probe(true); }
            """, SafeCoreGenericDiagnosticCodes.InvalidCall, "bool");
        Reject("""
            mod hidden { trait Probe { fn probe(value: Self) -> bool; } }
            fn main() { <i32 as hidden::Probe>::probe(1); }
            """, SafeCoreNameResolutionDiagnosticCodes.PrivateName, "private");
        Reject("""
            trait Parent {}
            trait Child: Parent {}
            impl Child for i32 {}
            fn main() {}
            """, SafeCoreGenericDiagnosticCodes.Trait, "parent");
        Reject("""
            trait A: B {}
            trait B: A {}
            fn main() {}
            """, SafeCoreGenericDiagnosticCodes.Trait, "acyclic");
        return Task.CompletedTask;

        void Reject(string source, string code, string message)
        {
            token.ThrowIfCancellationRequested();
            File.WriteAllText(input, source);
            CompilationResult result = CompilerDriver.CompileFile(input, output,
                profile: CompilationProfile.SafeCoreGenericsCore, cancellationToken: token);
            AssertEx.False(result.Success, "Invalid trait source must fail compilation.");
            AssertEx.True(result.Diagnostics.Any(diagnostic => diagnostic.Code == code &&
                diagnostic.Message.Contains(message, StringComparison.OrdinalIgnoreCase) &&
                diagnostic.SourcePath == input && diagnostic.Span.Length > 0), string.Join(" | ", result.Diagnostics));
            AssertEx.True(result.Output is null && !File.Exists(output), "A rejected trait program must leave no emitted assembly.");
        }
    });
}
