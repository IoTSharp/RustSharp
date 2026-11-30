using RustSharp.Compiler;
using RustSharp.Semantics;
using RustSharp.Syntax;

namespace RustSharp.Tests;

internal static class P2CoreTraitMethodTests
{
    public static IReadOnlyList<TestCase> All { get; } =
    [
        new("core-v1 generated trait methods execute their selected implementation", RunsSelectedImplementationAsync),
        new("core-v1 generated trait methods specialize a generic implementation head", RunsGenericImplementationAsync),
        new("core-v1 generated trait methods reject invalid declarations and calls", RejectsInvalidImplementationsAsync),
    ];

    private static Task RunsSelectedImplementationAsync() => P2CoreSourceConsumerTests.WithWorkspaceAsync(async (directory, token) =>
    {
        string input = Path.Combine(directory, "traits.rs");
        string output = Path.Combine(directory, "traits.dll");
        const string source = """
            trait Transform { fn apply(value: Self) -> i32; }
            fn apply(value: i32) -> i32 { value + 1 }
            impl Transform for i32 { fn apply(value: i32) -> i32 { apply(value) } }
            impl Transform for bool { fn apply(value: bool) -> i32 { if value { 42 } else { 99 } } }
            impl Transform for u32 { fn apply(value: u32) -> i32 { 100 } }
            fn invoke<T: Transform>(value: T) -> i32 { <T as Transform>::apply(value) }
            fn unreachable() -> i32 { <u32 as Transform>::apply(10u32) }
            fn main() {
                println!("{}", <i32 as Transform>::apply(10));
                println!("{}", <bool as Transform>::apply(true));
                println!("{}", invoke(10));
                println!("{}", invoke(true));
            }
            """;
        SafeCoreSyntaxResult syntax = SafeCoreSyntax.Parse(source, input, null, token);
        SafeCoreGenericAnalysisResult analysis = SafeCoreGenericAnalysis.Check(syntax,
            new SafeCoreGenericAnalysisOptions { EnableCoreEnums = true }, token);
        AssertEx.True(analysis.IsSuccessful, string.Join(" | ", analysis.Diagnostics));
        SafeCoreGenericAnalysisProgram program = analysis.Program!;
        AssertEx.Equal(2, program.Plan.SelectedImplementations.Length);
        AssertEx.False(program.Specializations.Any(static item => item.Declaration.Name == "unreachable"));
        SafeCoreGenericSpecialization integer = program.Specializations.Single(static item =>
            item.Declaration.Name == "invoke" && item.Instance.Arguments.Single().Equals(RustType.I32));
        SafeCoreGenericSpecialization boolean = program.Specializations.Single(static item =>
            item.Declaration.Name == "invoke" && item.Instance.Arguments.Single().Equals(RustType.Bool));
        AssertEx.False(integer.Calls.Values.Single().FunctionId == boolean.Calls.Values.Single().FunctionId);

        await RunGeneratedAsync(source, input, output, directory, "11\n42\n11\n42\n", token).ConfigureAwait(false);
    });

    private static Task RunsGenericImplementationAsync() => P2CoreSourceConsumerTests.WithWorkspaceAsync(async (directory, token) =>
    {
        string input = Path.Combine(directory, "impl.rs");
        string output = Path.Combine(directory, "impl.dll");
        const string source = """
            struct Pair<A, B> { first: A, second: B }
            trait RoundTrip { fn round_trip(value: Self) -> Self; }
            fn identity<T>(value: T) -> T { value }
            impl<B, A> RoundTrip for Pair<A, B> {
                fn round_trip(value: Pair<A, B>) -> Pair<A, B> { identity(value) }
            }
            fn relay<T: RoundTrip>(value: T) -> T { <T as RoundTrip>::round_trip(value) }
            fn main() {
                let a = relay(Pair { first: 25, second: true });
                let b = relay(Pair { first: false, second: 74 });
                println!("{}", a.first);
                println!("{}", a.second);
                println!("{}", b.first);
                println!("{}", b.second);
            }
            """;
        SafeCoreSyntaxResult syntax = SafeCoreSyntax.Parse(source, input, null, token);
        SafeCoreGenericAnalysisResult analysis = SafeCoreGenericAnalysis.Check(syntax,
            new SafeCoreGenericAnalysisOptions { EnableCoreEnums = true }, token);
        AssertEx.True(analysis.IsSuccessful, string.Join(" | ", analysis.Diagnostics));
        SafeCoreGenericSpecialization[] methods = analysis.Program!.Specializations.Where(static item =>
            item.Declaration.Name == "round_trip").ToArray();
        AssertEx.Equal(2, methods.Length);
        AssertEx.True(methods.Any(static method => method.Instance.Arguments.SequenceEqual([RustType.Bool, RustType.I32])));
        AssertEx.True(methods.Any(static method => method.Instance.Arguments.SequenceEqual([RustType.I32, RustType.Bool])));
        AssertEx.True(methods.All(static method => method.Calls.Values.Single().FunctionId == "crate::identity"));
        await RunGeneratedAsync(source, input, output, directory, "25\ntrue\nfalse\n74\n", token).ConfigureAwait(false);
    });

    private static async Task RunGeneratedAsync(string source, string input, string output, string directory, string expected,
        CancellationToken token)
    {
        File.WriteAllText(input, source);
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
        AssertEx.Equal(expected, process.StandardOutput.Replace("\r\n", "\n", StringComparison.Ordinal));
    }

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
        Reject("""
            trait Probe { fn probe(value: Self) -> bool; }
            impl Probe for i32 { fn probe(value: i32) -> bool { true } }
            fn invoke<T>(value: T) -> bool { <T as Probe>::probe(value) }
            fn main() {}
            """, SafeCoreGenericDiagnosticCodes.Trait, "bound");
        Reject("""
            trait Probe { fn probe(value: Self) -> bool; }
            impl Probe for i32 { fn probe(value: i32) -> bool { true } }
            fn invoke<T: Probe>(value: T) -> bool { <T as Probe>::probe(value) }
            fn main() { invoke(true); }
            """, SafeCoreGenericDiagnosticCodes.Trait, "cannot prove");
        Reject("""
            struct Pair<A, B> { first: A, second: B }
            trait Probe { fn probe(value: Self) -> bool; }
            impl<B, A> Probe for Pair<A, B> {
                fn probe(value: Pair<B, A>) -> bool { true }
            }
            fn main() {}
            """, SafeCoreGenericDiagnosticCodes.Trait, "parameter");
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
