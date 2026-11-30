using RustSharp.Compiler;
using RustSharp.Semantics;
using RustSharp.Syntax;

namespace RustSharp.Tests;

internal static class P2CoreEnumMethodAndTryTests
{
    public static IReadOnlyList<TestCase> All { get; } =
    [
        new("core-v1 generated enum methods and propagation reject invalid source", RejectsInvalidSourceAsync),
    ];

    private static Task RejectsInvalidSourceAsync() => P2CoreSourceConsumerTests.WithWorkspaceAsync((directory, token) =>
    {
        string manifest = Path.Combine(directory, "Cargo.toml");
        string sourceDirectory = Path.Combine(directory, "src");
        Directory.CreateDirectory(sourceDirectory);
        string source = Path.Combine(sourceDirectory, "main.rs");
        string output = Path.Combine(directory, "invalid.dll");
        string dependency = Path.GetRelativePath(directory, Path.GetDirectoryName(P2CoreSourceConsumerTests.CoreManifest)!).Replace('\\', '/');
        File.WriteAllText(manifest, $$"""
            [package]
            name = "core-enum-invalid-consumer"
            version = "0.1.0"
            edition = "2024"

            [dependencies]
            core = { path = "{{dependency}}" }
            """);

        Reject("""
            use core::option::Option;
            fn main() { Option::some(1).unwrap_or(true); }
            """, SafeCoreGenericDiagnosticCodes.InvalidCall);
        Reject("""
            use core::option::Option;
            fn main() { Option::some(1).some(2); }
            """, SafeCoreGenericDiagnosticCodes.InvalidCall);
        Reject("""
            use core::option::Option;
            fn wrong_input(value: bool) -> i32 { 0 }
            fn main() { Option::some(1).map(wrong_input); }
            """, SafeCoreGenericDiagnosticCodes.InvalidCall);
        Reject("""
            use core::result::Result;
            fn convert(value: i32) -> bool { true }
            fn main() { Result::<i32, bool>::ok(1).map::<i32>(convert); }
            """, SafeCoreGenericDiagnosticCodes.InvalidCall);
        Reject("""
            mod internal {
                pub enum State { Empty }
                impl State { fn code(self) -> i32 { 0 } }
            }
            fn main() { internal::State::Empty.code(); }
            """, SafeCoreNameResolutionDiagnosticCodes.PrivateName);
        Reject("""
            enum Secret { Seen(i32) }
            impl Secret {
                fn reveal(&self) -> i32 { match self { Secret::Seen(payload) => payload } }
            }
            fn main() {}
            """, SafeCoreGenericDiagnosticCodes.Unsupported);
        Reject("""
            enum State { Ready }
            impl State { fn escape(&self) -> State { self } }
            fn main() {}
            """, SafeCoreGenericDiagnosticCodes.Unsupported);
        Reject("""
            use core::option::Option;
            fn invalid(input: bool) -> Option<bool> {
                let payload = input?;
                Option::Some(payload)
            }
            fn main() {}
            """, SafeCoreGenericDiagnosticCodes.InvalidCall);
        Reject("""
            use core::option::Option;
            fn invalid(input: Option<i32>) -> i32 { input? }
            fn main() {}
            """, SafeCoreGenericDiagnosticCodes.InvalidCall);
        Reject("""
            use core::option::Option;
            use core::result::Result;
            fn invalid(input: Option<i32>) -> Result<i32, bool> {
                let payload = input?;
                Result::Ok(payload)
            }
            fn main() {}
            """, SafeCoreGenericDiagnosticCodes.InvalidCall);
        Reject("""
            use core::result::Result;
            fn invalid(input: Result<i32, bool>) -> Result<i32, i32> {
                let payload = input?;
                Result::Ok(payload)
            }
            fn main() {}
            """, SafeCoreGenericDiagnosticCodes.InvalidCall);
        Reject("""
            enum Option<T> { Some(T), None }
            fn invalid(input: Option<i32>) -> Option<i32> {
                let payload = input?;
                Option::Some(payload)
            }
            fn main() {}
            """, SafeCoreGenericDiagnosticCodes.InvalidCall);
        return Task.CompletedTask;

        void Reject(string text, string code)
        {
            token.ThrowIfCancellationRequested();
            File.WriteAllText(source, text);
            CompilationResult result = CompilerDriver.CompileFile(manifest, output,
                profile: CompilationProfile.SafeCoreGenericsCore, cancellationToken: token);
            AssertEx.False(result.Success, "An invalid receiver or ? expression must fail compilation.");
            AssertEx.True(result.Diagnostics.Any(diagnostic => diagnostic.Code == code &&
                diagnostic.SourcePath == source && diagnostic.Span.Length > 0), string.Join(" | ", result.Diagnostics));
            AssertEx.True(result.Output is null && !File.Exists(output), "Invalid source must leave no emitted assembly.");
        }
    });
}
