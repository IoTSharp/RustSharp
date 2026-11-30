using RustSharp.Compiler;
using RustSharp.Semantics;
using RustSharp.Syntax;

namespace RustSharp.Tests;

internal static class P2CoreOwnedFormattingTests
{
    public static IReadOnlyList<TestCase> All { get; } =
    [
        new("P2-01.03 core-v1 format returns an owned String and accepts shared output reads", OwnedTypeAsync),
        new("P2-01.03 core-v1 format diagnoses invalid fields and UTF-8 literal overflow", StaticFormatDiagnosticsAsync),
        new("P2-01.03 core-v1 format checks UTF-8 bytes in the generated PE", DynamicBudgetAsync),
    ];

    private static Task OwnedTypeAsync()
    {
        const string source = """
            mod shadow {
                pub struct String { pub value: i32 }
                pub fn local() -> String { String { value: 7 } }
            }
            fn render(value: i32) -> String { format!("{}", value) }
            fn main() {
                let text = render(-17);
                println!("{}", text);
                println!("{}", text);
            }
            """;
        SafeCoreGenericAnalysisResult result = Check(source);
        AssertEx.True(result.IsSuccessful, string.Join("; ", result.Diagnostics));
        AssertEx.Equal(RustType.OwnedText, result.Program!.Functions
            .Single(function => function.Id.EndsWith("::render", StringComparison.Ordinal))
            .PlanDefinition.ReturnType);
        AssertEx.Equal(RustTypeKind.Named, result.Program.Functions
            .Single(function => function.Id.EndsWith("::shadow::local", StringComparison.Ordinal))
            .PlanDefinition.ReturnType.Kind);
        return Task.CompletedTask;
    }

    private static Task StaticFormatDiagnosticsAsync()
    {
        Reject("fn main() { let rendered = format!(\"{:x}\", 7); }", "RSCORE1004");
        Reject("fn main() { let spec = \"{}\"; let rendered = format!(spec, 7); }", "RSCORE1004");
        Reject("fn main() { let rendered = format!(\"{}\", (1, 2)); }", "RSCORE1003");
        string accepted = new string('你', SafeCoreGenericAnalysis.CoreFormattingMaximumUtf8Bytes / 3) + "a";
        SafeCoreGenericAnalysisResult atLimit = Check(FormatLiteral(accepted));
        AssertEx.True(atLimit.IsSuccessful, string.Join("; ", atLimit.Diagnostics));
        Reject(FormatLiteral(OversizedUtf8()), "RSCORE0001");
        return Task.CompletedTask;

        static string FormatLiteral(string text) => "fn main() { let rendered = format!(\"{}\", \"" + text + "\"); }";

        static void Reject(string source, string expectedCode)
        {
            SafeCoreGenericAnalysisResult result = Check(source);
            AssertEx.False(result.IsSuccessful);
            AssertEx.True(result.Diagnostics.Any(diagnostic => diagnostic.Code == expectedCode),
                string.Join("; ", result.Diagnostics));
        }
    }

    private static Task DynamicBudgetAsync() => P2CoreSourceConsumerTests.WithWorkspaceAsync(async (directory, token) =>
    {
        string sourcePath = Path.Combine(directory, "main.rs");
        string output = Path.Combine(directory, "format.dll");
        string source = "fn main() { let input = \"" + OversizedUtf8() +
            "\"; let rendered = format!(\"{}\", input); println!(\"{}\", rendered); }";
        await File.WriteAllTextAsync(sourcePath, source, token).ConfigureAwait(false);
        CompilationResult compiled = CompilerDriver.CompileFile(sourcePath, output,
            profile: CompilationProfile.SafeCoreGenericsCore, cancellationToken: token);
        AssertEx.True(compiled.Success, string.Join("; ", compiled.Diagnostics));
        string dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
        BoundedProcessResult result = await new BoundedProcessRunner().RunAsync(
            new(dotnet, [output], directory, TimeSpan.FromSeconds(10), started => Console.WriteLine(
                $"Format consumer process pid={started.ProcessId} parent={started.ParentProcessId} start={started.StartedAt:O} command={started.CommandLine}")),
            token).ConfigureAwait(false);
        AssertEx.Equal(BoundedProcessTermination.Exited, result.Termination, result.StandardError);
        AssertEx.False(result.OutputTruncated || result.OutputReadTimedOut || result.OutputDrainTimedOut || result.ProcessTreeCleanupIncomplete);
        AssertEx.False(result.Succeeded);
        AssertEx.Equal(string.Empty, result.StandardOutput);
        AssertEx.True(result.StandardError.Contains("RSCORE0001", StringComparison.Ordinal), result.StandardError);
    });

    private static SafeCoreGenericAnalysisResult Check(string source)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        SafeCoreSyntaxResult syntax = SafeCoreSyntax.Parse(source, "p2-core-owned-format.rs", null, deadline.Token);
        AssertEx.True(syntax.IsSuccessful, string.Join("; ", syntax.Diagnostics));
        return SafeCoreGenericAnalysis.Check(syntax, new() { EnableCoreEnums = true }, deadline.Token);
    }

    private static string OversizedUtf8() => new('你', SafeCoreGenericAnalysis.CoreFormattingMaximumUtf8Bytes / 3 + 1);
}
