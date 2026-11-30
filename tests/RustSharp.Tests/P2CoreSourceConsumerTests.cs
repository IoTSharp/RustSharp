using RustSharp.Compiler;
using RustSharp.Semantics;

namespace RustSharp.Tests;

internal static class P2CoreSourceConsumerTests
{
    public static IReadOnlyList<TestCase> All { get; } =
    [
        new("core-v1 generated package test executes the emitted PE", RunsCorePackageAsync),
        new("core-v1 generated invalid consumers preserve source diagnostics", RejectsInvalidConsumersAsync),
        new("core-v1 generated package test rejects a changed stdout expectation", RejectsChangedExpectationAsync),
    ];

    private static Task RunsCorePackageAsync() => WithWorkspaceAsync(async (directory, token) =>
    {
        string output = Path.Combine(directory, "out");
        BoundedProcessResult test = await RunDotnetAsync(
            [CliPath, "test", CoreManifest, "--output", output, "--timeout", "10"], directory, token).ConfigureAwait(false);
        AssertEx.True(test.Succeeded, test.StandardOutput + test.StandardError);

        string expectedPath = Path.Combine(Path.GetDirectoryName(CoreManifest)!, "tests", "core.stdout");
        AssertEx.True(new FileInfo(expectedPath).Length < 4096, "The core fixture expectation exceeds its test bound.");
        string expected = Normalize(await File.ReadAllTextAsync(expectedPath, token).ConfigureAwait(false));
        string assembly = Path.Combine(output, "core.dll");
        AssertEx.True(File.Exists(assembly), "The declared test target must emit a core.dll PE.");
        BoundedProcessResult run = await RunDotnetAsync([assembly], output, token).ConfigureAwait(false);
        AssertEx.True(run.Succeeded, run.StandardError);
        AssertEx.Equal(expected, Normalize(run.StandardOutput));
    });

    private static Task RejectsInvalidConsumersAsync() => WithWorkspaceAsync((directory, token) =>
    {
        string manifest = Path.Combine(directory, "Cargo.toml");
        string sourceDirectory = Path.Combine(directory, "src");
        Directory.CreateDirectory(sourceDirectory);
        string sourcePath = Path.Combine(sourceDirectory, "main.rs");
        string output = Path.Combine(directory, "invalid.dll");
        string dependency = Path.GetRelativePath(directory, Path.GetDirectoryName(CoreManifest)!).Replace('\\', '/');
        File.WriteAllText(manifest, $$"""
            [package]
            name = "core-invalid-consumer"
            version = "0.1.0"
            edition = "2024"

            [dependencies]
            core = { path = "{{dependency}}" }
            """);

        Reject("""
            use core::result::Result;
            fn main() { let value: Result<i32, bool> = Result::Err(1); }
            """, SafeCoreGenericDiagnosticCodes.BodyMismatch);
        Reject("""
            use core::option::Option;
            fn main() { let value: Option<i32> = Option::Some(1, 2); }
            """, SafeCoreGenericDiagnosticCodes.InvalidCall);
        Reject("""
            use core::result::Result;
            fn main() {
                let value: Result<i32, bool> = Result::Err(true);
                let selected = match value {
                    Result::Ok(item) => item,
                    Result::Err(error) if error => 0,
                };
                println!("{}", selected);
            }
            """, SafeCoreGenericDiagnosticCodes.BodyMismatch);
        return Task.CompletedTask;

        void Reject(string source, string expectedCode)
        {
            token.ThrowIfCancellationRequested();
            File.WriteAllText(sourcePath, source);
            CompilationResult rejected = CompilerDriver.CompileFile(manifest, output,
                profile: CompilationProfile.SafeCoreGenericsCore, cancellationToken: token);
            AssertEx.False(rejected.Success, "Invalid source consuming the core package must fail compilation.");
            AssertEx.True(rejected.Diagnostics.Any(diagnostic => diagnostic.Code == expectedCode &&
                diagnostic.SourcePath == sourcePath && diagnostic.Span.Length > 0), string.Join("; ", rejected.Diagnostics));
            AssertEx.True(rejected.Output is null && !File.Exists(output), "A rejected consumer must leave no executable.");
        }
    });

    private static Task RejectsChangedExpectationAsync() => WithWorkspaceAsync(async (directory, token) =>
    {
        string manifest = Path.Combine(directory, "Cargo.toml");
        string sourceDirectory = Path.Combine(directory, "src");
        string testDirectory = Path.Combine(directory, "tests");
        Directory.CreateDirectory(sourceDirectory);
        Directory.CreateDirectory(testDirectory);
        await File.WriteAllTextAsync(manifest, """
            [package]
            name = "core-output-check"
            version = "0.1.0"
            edition = "2024"

            [[test]]
            name = "fixture"
            path = "tests/fixture.rs"
            harness = false
            """, token).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(sourceDirectory, "lib.rs"), "pub fn marker() -> i32 { 42 }", token).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(testDirectory, "fixture.rs"), """
            use core_output_check::marker;
            fn main() { println!("{}", marker()); }
            """, token).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(testDirectory, "fixture.stdout"), "41\n", token).ConfigureAwait(false);

        string output = Path.Combine(directory, "out");
        BoundedProcessResult result = await RunDotnetAsync(
            [CliPath, "test", manifest, "--output", output, "--timeout", "10"], directory, token).ConfigureAwait(false);
        AssertEx.Equal(1, result.ExitCode ?? -1, result.StandardOutput + result.StandardError);
        AssertEx.True(File.Exists(Path.Combine(output, "fixture.dll")), "The fixture must pass compilation before comparing output.");
        AssertEx.True(Normalize(result.StandardOutput).Contains("\n42\n", StringComparison.Ordinal), result.StandardOutput);
        AssertEx.True(result.StandardError.Contains("failed its exit or stdout check", StringComparison.Ordinal) &&
            result.StandardError.Contains("fixture.stdout", StringComparison.Ordinal), result.StandardError);
    });

    private static async Task<BoundedProcessResult> RunDotnetAsync(
        IReadOnlyList<string> arguments, string workingDirectory, CancellationToken token)
    {
        string dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
        BoundedProcessResult result = await new BoundedProcessRunner().RunAsync(
            new(dotnet, arguments, workingDirectory, TimeSpan.FromSeconds(15), started => Console.WriteLine(
                $"Core consumer process: pid={started.ProcessId} parent={started.ParentProcessId} start={started.StartedAt:O} command={started.CommandLine}")), token).ConfigureAwait(false);
        AssertEx.Equal(BoundedProcessTermination.Exited, result.Termination, result.StandardError);
        AssertEx.False(result.OutputTruncated || result.OutputReadTimedOut || result.OutputDrainTimedOut || result.ProcessTreeCleanupIncomplete,
            "The complete output and process cleanup are required for the core consumer check.");
        return result;
    }

    private static async Task WithWorkspaceAsync(Func<string, CancellationToken, Task> action)
    {
        string parent = Path.Combine(RepositoryRoot, "artifacts", "tests");
        const string prefix = "p2-core-source-";
        string directory = Path.Combine(parent, prefix + Guid.NewGuid().ToString("N"));
        AssertEx.False(Directory.Exists(directory), "The test requires an exclusive workspace.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Directory.CreateDirectory(directory);
        try
        {
            await action(directory, deadline.Token).ConfigureAwait(false);
        }
        finally
        {
            string fullPath = Path.GetFullPath(directory);
            AssertEx.Equal(parent, Path.GetDirectoryName(fullPath)!);
            AssertEx.True(Path.GetFileName(fullPath).StartsWith(prefix, StringComparison.Ordinal), "Cleanup must stay in the test workspace.");
            Directory.Delete(fullPath, recursive: true);
        }
    }

    private static string Normalize(string value) => value.Replace("\r\n", "\n", StringComparison.Ordinal);
    private static string RepositoryRoot => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));
    private static string CoreManifest => Path.Combine(RepositoryRoot, "library", "core", "Cargo.toml");
    private static string CliPath
    {
        get
        {
            string? configuredPath = Environment.GetEnvironmentVariable("RUSTSHARP_TEST_CLI_PATH");
            string path = string.IsNullOrWhiteSpace(configuredPath)
                ? Path.Combine(RepositoryRoot, "src", "RustSharp.Cli", "bin",
                    new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name, "net10.0", "rsc.dll")
                : Path.GetFullPath(configuredPath);
            AssertEx.True(File.Exists(path), $"The RustSharp CLI was not built at '{path}'.");
            return path;
        }
    }
}
