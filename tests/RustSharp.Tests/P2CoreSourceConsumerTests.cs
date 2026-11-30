using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using RustSharp.Compiler;
using RustSharp.Semantics;

namespace RustSharp.Tests;

internal static class P2CoreSourceConsumerTests
{
    public static IReadOnlyList<TestCase> All { get; } =
    [
        new("core-v1 generated package test executes the emitted PE", RunsCorePackageAsync),
        new("core-v1 generated public exports respect module and item visibility", PublicExportVisibilityAsync),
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
        using JsonDocument metadata = ReadGenericMetadata(assembly);
        AssertCoreLinkage(metadata.RootElement, token);
        BoundedProcessResult run = await RunDotnetAsync([assembly], output, token,
            new System.Text.UTF8Encoding(false, true)).ConfigureAwait(false);
        AssertEx.True(run.Succeeded, run.StandardError);
        AssertEx.Equal(expected, Normalize(run.StandardOutput));
        if (Environment.GetEnvironmentVariable("RUSTSHARP_CORE_ILVERIFY_DLL") is { } verifier)
            await VerifyOriginalPeAsync(assembly, verifier, output, token).ConfigureAwait(false);
    });

    private static JsonDocument ReadGenericMetadata(string assembly)
    {
        using FileStream stream = File.OpenRead(assembly);
        using var pe = new PEReader(stream);
        MetadataReader metadata = pe.GetMetadataReader();
        AssertEx.True(metadata.ManifestResources.Count <= 16, "The core test PE exceeded its metadata resource bound.");
        ManifestResource resource = metadata.ManifestResources.Select(metadata.GetManifestResource)
            .Single(value => metadata.GetString(value.Name) == "RustSharp.Generics.v1.json");
        AssertEx.True(resource.Implementation.IsNil, "Source-linked metadata must come from the tested PE.");
        var resources = pe.PEHeaders.CorHeader!.ResourcesDirectory;
        int offset = checked((int)resource.Offset);
        AssertEx.True(offset >= 0 && offset <= resources.Size - sizeof(int), "The generic resource offset is invalid.");
        BlobReader reader = pe.GetSectionData(resources.RelativeVirtualAddress).GetReader(offset, resources.Size - offset);
        int length = reader.ReadInt32();
        AssertEx.True(length is > 0 and <= SafeCoreGenericMetadata.MaximumBytes && length <= reader.RemainingBytes,
            "The source-linked core inventory exceeded its resource bound.");
        return JsonDocument.Parse(reader.ReadBytes(length));
    }

    private static void AssertCoreLinkage(JsonElement root, CancellationToken token)
    {
        AssertEx.Equal("source-linked-crates", root.GetProperty("linkage").GetString()!);
        JsonElement crates = root.GetProperty("crates");
        AssertEx.Equal(2, crates.GetArrayLength());
        JsonElement test = crates.EnumerateArray().Single(crate => crate.GetProperty("scope").GetString() == "crate");
        string scope = test.GetProperty("dependencies").GetProperty("core").GetString()!;
        JsonElement library = crates.EnumerateArray().Single(crate => crate.GetProperty("scope").GetString() == scope);
        AssertEx.True(scope != "crate" && library.GetProperty("identity").GetString()!.StartsWith("core@", StringComparison.Ordinal),
            "The Cargo test must consume its distinct core library crate.");

        AssertExports(root, scope,
        [
            "cmp:Module", "cmp::Ordering:Enum", "cmp::Ordering::Less:EnumVariant", "cmp::Ordering::Equal:EnumVariant",
            "cmp::Ordering::Greater:EnumVariant", "cmp::eq_i32:Function", "cmp::cmp_i32:Function", "cmp::cmp_bool:Function",
            "cmp::cmp_u32:Function", "cmp::cmp_usize:Function", "cmp::PartialEq:Trait", "cmp::Eq:Trait", "cmp::Ord:Trait",
            "cmp::PartialEq::eq:Function", "cmp::Ord::cmp:Function",
            "fmt:Module", "fmt::write:Function", "fmt::write_debug:Function", "fmt::write_u32:Function", "fmt::write_usize:Function",
            "fmt::format:Function",
            "fmt::Display:Trait", "fmt::Display::fmt:Function", "fmt::Debug:Trait", "fmt::Debug::fmt:Function",
            "hash:Module", "hash::DefaultHasher:Struct", "hash::new:Function", "hash::finish:Function",
            "hash::Hash:Trait", "hash::Hasher:Trait",
            "hash::Hash::hash:Function", "hash::Hasher::finish:Function",
            "hash::write_bool:Function", "hash::write_i32:Function", "hash::write_u32:Function", "hash::write_usize:Function",
            "iter:Module", "iter::Iterator:Trait", "iter::IntoIterator:Trait", "iter::Once:Struct", "iter::Map:Struct",
            "iter::Iterator::Item:TypeAlias",
            "iter::Iterator::next:Function", "iter::IntoIterator::Item:TypeAlias",
            "iter::IntoIterator::IntoIter:TypeAlias", "iter::IntoIterator::into_iter:Function",
            "iter::empty:Function", "iter::once:Function", "iter::next:Function", "iter::into_iter:Function", "iter::map:Function", "iter::next_map:Function",
            "iter::Chain:Struct", "iter::MapChain:Struct", "iter::chain:Function", "iter::next_chain:Function", "iter::map_chain:Function", "iter::next_map_chain:Function",
            "option:Module", "option::Option:Enum", "option::Option::None:EnumVariant", "option::Option::Some:EnumVariant",
            "option::Option::none:Function", "option::Option::some:Function", "option::Option::is_some:Function",
            "option::Option::map:Function", "option::Option::unwrap_or:Function",
            "option::Option::and_then:Function",
            "option::none:Function", "option::some:Function", "option::is_some:Function", "option::unwrap_or:Function",
            "result:Module", "result::Result:Enum", "result::Result::Ok:EnumVariant", "result::Result::Err:EnumVariant",
            "result::Result::ok:Function", "result::Result::err:Function", "result::Result::is_ok:Function",
            "result::Result::map:Function", "result::Result::unwrap_or:Function",
            "result::Result::and_then:Function", "result::Result::map_err:Function",
            "result::ok:Function", "result::err:Function", "result::is_ok:Function", "result::unwrap_or:Function",
        ]);

        JsonElement nominalTypes = root.GetProperty("nominalTypes");
        AssertEx.True(nominalTypes.GetArrayLength() <= 128, "The linked nominal inventory exceeded its bound.");
        var nominalIds = nominalTypes.EnumerateArray().Select(item => item.GetProperty("id").GetString())
            .ToHashSet(StringComparer.Ordinal);
        AssertEx.True(nominalIds.Contains(scope + "::option::Option"));
        AssertEx.True(nominalIds.Contains(scope + "::result::Result"));
        AssertEx.True(nominalIds.Contains(scope + "::cmp::Ordering"));

        JsonElement instances = root.GetProperty("instances");
        AssertEx.True(instances.GetArrayLength() <= 256, "The specialized function inventory exceeded its bound.");
        var instanceIds = instances.EnumerateArray().Select(item => item.GetProperty("instance").GetProperty("function").GetString())
            .ToHashSet(StringComparer.Ordinal);
        string[] reached = ["option::some", "result::ok", "cmp::cmp_i32", "fmt::write", "iter::next", "iter::next_map_chain", "hash::write_u32"];
        foreach (string symbol in reached)
        {
            token.ThrowIfCancellationRequested();
            AssertEx.True(instanceIds.Contains(scope + "::" + symbol), $"The generated PE did not reach core::{symbol}.");
        }
    }

    private static Task PublicExportVisibilityAsync() => WithWorkspaceAsync((directory, token) =>
    {
        string source = Path.Combine(directory, "main.rs");
        string output = Path.Combine(directory, "visibility.dll");
        File.WriteAllText(source, """
            mod private {
                pub fn hidden() -> i32 { 0 }
                pub fn renamed() -> i32 { 1 }
            }
            pub use private::renamed as exposed;
            pub mod public {
                pub struct Visible { pub field: i32, internal: i32 }
                pub enum State {
                    Ready,
                    Done,
                }
                impl State {
                    pub fn open() -> State { State::Ready }
                    fn closed() -> State { State::Done }
                }
                pub(crate) fn restricted() -> i32 { 0 }
                pub fn callable() -> i32 { 1 }
            }
            fn main() { println!("{}", exposed()); }
            """);
        CompilationResult result = CompilerDriver.CompileFile(source, output,
            profile: CompilationProfile.SafeCoreGenericsCore, cancellationToken: token);
        AssertEx.True(result.Success, string.Join("; ", result.Diagnostics));
        using JsonDocument metadata = ReadGenericMetadata(output);
        string[] expected =
        [
            "exposed:Import",
            "public:Module",
            "public::State:Enum",
            "public::State::Done:EnumVariant",
            "public::State::Ready:EnumVariant",
            "public::State::open:Function",
            "public::Visible:Struct",
            "public::Visible::field:Field",
            "public::callable:Function",
        ];
        AssertExports(metadata.RootElement, "crate", expected);
        JsonElement exposed = metadata.RootElement.GetProperty("publicExports").EnumerateArray()
            .Single(item => item.GetProperty("path").GetString() == "exposed");
        AssertEx.Equal("crate::private::renamed", exposed.GetProperty("target").GetString()!);
        return Task.CompletedTask;
    });

    private static void AssertExports(JsonElement root, string scope, string[] expected)
    {
        JsonElement exports = root.GetProperty("publicExports");
        AssertEx.True(exports.GetArrayLength() <= 128, "The generated consumer export inventory exceeded its bound.");
        string[] actual = exports.EnumerateArray().Where(item => item.GetProperty("crate").GetString() == scope)
            .Select(item => item.GetProperty("path").GetString() + ":" + item.GetProperty("kind").GetString())
            .OrderBy(static path => path, StringComparer.Ordinal).ToArray();
        AssertEx.True(expected.OrderBy(static path => path, StringComparer.Ordinal).SequenceEqual(actual, StringComparer.Ordinal),
            "Missing exports: " + string.Join(", ", expected.Except(actual, StringComparer.Ordinal)) +
            ". Unexpected exports: " + string.Join(", ", actual.Except(expected, StringComparer.Ordinal)) +
            $". Counts: expected {expected.Length}, actual {actual.Length}.");
    }

    private static async Task VerifyOriginalPeAsync(string assembly, string verifier, string directory, CancellationToken token)
    {
        AssertEx.True(Path.IsPathFullyQualified(verifier) && File.Exists(verifier),
            "RUSTSHARP_CORE_ILVERIFY_DLL must identify the installed ILVerify.dll by absolute path.");
        string framework = Environment.GetEnvironmentVariable("RUSTSHARP_CORE_ILVERIFY_FRAMEWORK") ??
            RuntimeEnvironment.GetRuntimeDirectory();
        AssertEx.True(Path.IsPathFullyQualified(framework) && File.Exists(Path.Combine(framework, "System.Private.CoreLib.dll")),
            "The verifier framework directory must contain System.Private.CoreLib.dll.");

        using FileStream original = File.OpenRead(assembly);
        AssertEx.True(original.Length is > 0 and <= 16_777_216, "The original PE is outside its verification byte bound.");
        byte[] hash = SHA256.HashData(original);
        BoundedProcessResult version = await RunDotnetAsync([verifier, "--version"], directory, token).ConfigureAwait(false);
        AssertEx.True(version.Succeeded && version.StandardOutput.Trim().Split(['-', '+'], 2)[0] == "10.0.11",
            "Expected ILVerify 10.0.11. " + version.StandardOutput + version.StandardError);
        BoundedProcessResult verify = await RunDotnetAsync(
            [verifier, assembly, "-s", "System.Private.CoreLib", "-r", Path.Combine(framework, "*.dll"), "--statistics"],
            directory, token).ConfigureAwait(false);
        AssertEx.True(verify.Succeeded && verify.StandardOutput.Contains($"All Classes and Methods in {assembly} Verified.", StringComparison.Ordinal),
            verify.StandardOutput + verify.StandardError);
        using FileStream verified = File.OpenRead(assembly);
        AssertEx.True(verified.Length == original.Length && SHA256.HashData(verified).AsSpan().SequenceEqual(hash),
            "The original PE path or bytes changed during verification.");
        Console.WriteLine($"Core original PE SHA-256 {Convert.ToHexString(hash)}{Environment.NewLine}{verify.StandardOutput.TrimEnd()}");
    }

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
            use core::option::Option;
            fn main() { let value: Option<i32> = Option::<i32>::some(1, 2); }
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
        Reject("""
            fn main() { let overflow: i32 = 2147483648; }
            """, "RSCORE1002");
        Reject("""
            fn main() { let overflow = 4294967295u32 + 1u32; }
            """, "RSCORE1002");
        Reject("""
            fn main() { let overflow = 18446744073709551616usize; }
            """, "RSCORE1002");
        Reject("""
            fn main() { let invalid: bool = 1u32 as bool; }
            """, "RSCORE1001");
        Reject("""
            fn main() { println!("{:x}", 42); }
            """, "RSCORE1004");
        Reject("""
            use core::option::Option;
            fn main() { println!("{}", Option::Some(42)); }
            """, "RSCORE1003");
        Reject("""
            use core::cmp;
            fn main() { cmp::cmp_u32(1u32, 2usize); }
            """, SafeCoreGenericDiagnosticCodes.InvalidCall);
        Reject("""
            use core::hash;
            fn main() { hash::write_i32(hash::new(), true); }
            """, SafeCoreGenericDiagnosticCodes.InvalidCall);
        Reject("""
            use core::iter;
            fn bool_only(item: bool) -> bool { item }
            fn main() { iter::map(iter::once(7), bool_only); }
            """, SafeCoreGenericDiagnosticCodes.InvalidCall);
        Reject("""
            use core::iter;
            fn main() { iter::into_iter(7); }
            """, SafeCoreGenericDiagnosticCodes.Trait);
        Reject("""
            use core::iter;
            fn main() {
                let iterator = iter::once(7);
                iter::next(iterator);
                iter::next(iterator);
            }
            """, SafeCoreOwnershipDiagnosticCodes.UseAfterMove);
        Reject("""
            use core::option::Option;
            fn wrong(value: i32) -> bool { value > 0 }
            fn main() { Option::some(1).and_then(wrong); }
            """, SafeCoreGenericDiagnosticCodes.InvalidCall);
        Reject("""
            use core::result::Result;
            fn wrong(value: i32) -> Result<i32, i32> { Result::Err(value) }
            fn main() { Result::<i32, bool>::Ok(1).and_then(wrong); }
            """, SafeCoreGenericDiagnosticCodes.InvalidCall);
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
        IReadOnlyList<string> arguments, string workingDirectory, CancellationToken token, System.Text.Encoding? stdoutEncoding = null)
    {
        string dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
        BoundedProcessResult result = await new BoundedProcessRunner().RunAsync(
            new(dotnet, arguments, workingDirectory, TimeSpan.FromSeconds(15), started => Console.WriteLine(
                $"Core consumer process: pid={started.ProcessId} parent={started.ParentProcessId} start={started.StartedAt:O} command={started.CommandLine}"))
            { StandardOutputEncoding = stdoutEncoding }, token).ConfigureAwait(false);
        AssertEx.Equal(BoundedProcessTermination.Exited, result.Termination, result.StandardError);
        AssertEx.False(result.OutputTruncated || result.OutputReadTimedOut || result.OutputDrainTimedOut || result.ProcessTreeCleanupIncomplete,
            "The complete output and process cleanup are required for the core consumer check.");
        return result;
    }

    internal static async Task WithWorkspaceAsync(Func<string, CancellationToken, Task> action)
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
    internal static string CoreManifest => Path.Combine(RepositoryRoot, "library", "core", "Cargo.toml");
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
