using System.Globalization;
using System.Runtime.InteropServices;
using RustSharp.Compiler;
using RustSharp.Syntax;

namespace RustSharp.Cli;

internal static class Program
{
    private const string Version = "0.1.0-dev";
    private const int MaximumDisplayedDiagnostics = 100;

    public static async Task<int> Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "doc")
            return await DocumentationCommand.RunAsync(args, Console.Out, Console.Error).ConfigureAwait(false);
        if (args.Length > 0 && args[0] == "fmt")
            return FormatterCancellationProbe.Run(args);
        var parseResult = CommandLineParser.Parse(args);
        if (!parseResult.Success)
        {
            Console.Error.WriteLine($"rsc: {parseResult.Error}");
            Console.Error.WriteLine("Run 'rsc --help' for usage.");
            return 2;
        }

        var options = parseResult.Options!;
        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler cancelHandler = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };
        Console.CancelKeyPress += cancelHandler;

        try
        {
            return options.Command switch
            {
                CommandKind.Help => WriteHelp(),
                CommandKind.Version => WriteVersion(),
                CommandKind.Check => Check(options, cancellation.Token),
                CommandKind.Compile => Compile(options, cancellation.Token),
                CommandKind.Run => await RunAsync(options, cancellation.Token).ConfigureAwait(false),
                CommandKind.Test => await TestAsync(options, cancellation.Token).ConfigureAwait(false),
                CommandKind.Publish => await PublishAsync(options, cancellation.Token).ConfigureAwait(false),
                _ => 2,
            };
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            Console.Error.WriteLine("rsc: operation cancelled.");
            return 130;
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }
    }

    private static int Check(CommandLineOptions options, CancellationToken cancellationToken)
    {
        CompilationResult result;
        if (options.MetadataReferences is { Count: > 0 })
        {
            string sourcePath = Path.GetFullPath(options.SourcePath!);
            string source = File.ReadAllText(sourcePath);
            result = CompilerDriver.CheckWithMetadataReferences(source, sourcePath, options.Profile,
                options.DropCleanupProfile, options.MetadataReferences, options.RequiredFunctions, cancellationToken);
        }
        else
        {
            result = CompilerDriver.CheckFileWithDropProfile(options.SourcePath!, options.DropCleanupProfile, options.Profile, cancellationToken);
        }
        if (!result.Success)
        {
            WriteDiagnostics(options.SourcePath!, result.Diagnostics);
            return 1;
        }

        Console.WriteLine($"Checked {Path.GetFullPath(options.SourcePath!)}");
        return 0;
    }

    private static int Compile(CommandLineOptions options, CancellationToken cancellationToken)
    {
        var sourcePath = Path.GetFullPath(options.SourcePath!);
        var assemblyName = GetAssemblyName(sourcePath);
        var outputPath = options.OutputPath is null
            ? Path.Combine(Environment.CurrentDirectory, assemblyName + ".dll")
            : Path.GetFullPath(options.OutputPath);

        CompilationResult result;
        if (options.MetadataReferences is { Count: > 0 })
        {
            string source = File.ReadAllText(sourcePath);
            result = CompilerDriver.CompileWithMetadataReferences(source, sourcePath, outputPath,
                assemblyName, options.Profile, options.DropCleanupProfile, options.MetadataReferences, options.RequiredFunctions, cancellationToken);
        }
        else
        {
            result = CompilerDriver.CompileFileWithDropProfile(sourcePath, outputPath, options.DropCleanupProfile,
                assemblyName, options.Profile, cancellationToken);
        }
        if (!result.Success)
        {
            WriteDiagnostics(sourcePath, result.Diagnostics);
            return 1;
        }

        WriteCompilationOutput(result.Output!);
        return 0;
    }

    private static async Task<int> RunAsync(
        CommandLineOptions options,
        CancellationToken cancellationToken)
    {
        var sourcePath = Path.GetFullPath(options.SourcePath!);
        var assemblyName = GetAssemblyName(sourcePath);
        var outputPath = options.OutputPath is null
            ? Path.Combine(
                Environment.CurrentDirectory,
                "artifacts",
                "run",
                assemblyName,
                assemblyName + ".dll")
            : Path.GetFullPath(options.OutputPath);

        CompilationResult result;
        if (options.MetadataReferences is { Count: > 0 })
        {
            string source = File.ReadAllText(sourcePath);
            result = CompilerDriver.CompileWithMetadataReferences(source, sourcePath, outputPath,
                assemblyName, options.Profile, options.DropCleanupProfile, options.MetadataReferences, options.RequiredFunctions, cancellationToken);
        }
        else
        {
            result = CompilerDriver.CompileFileWithDropProfile(sourcePath, outputPath, options.DropCleanupProfile,
                assemblyName, options.Profile, cancellationToken);
        }
        if (!result.Success)
        {
            WriteDiagnostics(sourcePath, result.Diagnostics);
            return 1;
        }

        WriteCompilationOutput(result.Output!);
        var workingDirectory = Path.GetDirectoryName(result.Output!.AssemblyPath)!;
        var processResult = await new BoundedProcessRunner().RunAsync(
            new BoundedProcessRequest(
                "dotnet",
                [result.Output.AssemblyPath],
                workingDirectory,
                TimeSpan.FromSeconds(options.TimeoutSeconds),
                WriteStartedProcess),
            cancellationToken).ConfigureAwait(false);

        WriteProcessOutput(processResult);
        return processResult.Succeeded ? 0 : 1;
    }

    private static async Task<int> TestAsync(CommandLineOptions options, CancellationToken cancellationToken)
    {
        if (options.RuntimeIdentifier is { } runtime &&
            (RuntimeInformation.ProcessArchitecture != Architecture.X64 ||
             !(runtime == "win-x64" && OperatingSystem.IsWindows() || runtime == "linux-x64" && OperatingSystem.IsLinux())))
        {
            Console.Error.WriteLine("rsc: Native AOT tests require win-x64 or linux-x64 matching the current host.");
            return 2;
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var timeout = TimeSpan.FromSeconds(options.TimeoutSeconds);
        deadline.CancelAfter(timeout);
        try
        {
            return await RunCargoTestsAsync(options, timeout, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            Console.Error.WriteLine("rsc: Cargo integration test deadline exceeded.");
            return 1;
        }
    }

    private static async Task<int> RunCargoTestsAsync(CommandLineOptions options, TimeSpan timeout, CancellationToken cancellationToken)
    {
        string manifestPath = Path.GetFullPath(options.SourcePath!);
        CargoWorkspaceResult workspace = CargoWorkspace.LoadTests(manifestPath, cancellationToken);
        if (!workspace.IsSuccessful)
        {
            WriteDiagnostics(manifestPath, workspace.Diagnostics);
            return 1;
        }

        CargoPackage? package = workspace.RootPackageOrNull;
        CargoTarget[] tests = package?.Targets.Where(static target => target.Kind == CargoTargetKind.Test).ToArray() ?? [];
        if (tests.Length == 0)
        {
            Console.Error.WriteLine("rsc: the root Cargo package must declare at least one [[test]] target.");
            return 1;
        }

        string outputDirectory = options.OutputPath is null
            ? Path.Combine(Path.GetDirectoryName(manifestPath)!, "artifacts", "test", options.RuntimeIdentifier ?? "")
            : Path.GetFullPath(options.OutputPath);
        var runner = new BoundedProcessRunner();
        foreach (CargoTarget test in tests)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string expectedPath = Path.ChangeExtension(test.SourcePath, ".stdout");
            string expected;
            try
            {
                const int maximumExpectedBytes = 1_048_576;
                using var stream = new FileStream(expectedPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (stream.Length > maximumExpectedBytes)
                    throw new IOException($"Expected stdout exceeds {maximumExpectedBytes} bytes.");
                var bytes = new byte[(int)stream.Length];
                await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
                if (stream.ReadByte() != -1)
                    throw new IOException("Expected stdout changed while it was read.");
                expected = new System.Text.UTF8Encoding(false, true).GetString(bytes);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.DecoderFallbackException)
            {
                Console.Error.WriteLine($"rsc: cannot read expected stdout '{expectedPath}': {exception.Message}");
                return 1;
            }

            string output = Path.Combine(outputDirectory, test.Name + ".dll");
            CompilationResult result = CompilerDriver.CompileCargoTest(workspace, test.Name, output, cancellationToken);
            if (!result.Success)
            {
                WriteDiagnostics(test.SourcePath, result.Diagnostics);
                return 1;
            }

            string assembly = result.Output!.AssemblyPath;
            WriteCompilationOutput(result.Output);
            BoundedProcessRequest execution = new("dotnet", [assembly], outputDirectory, timeout, WriteStartedProcess);
            if (options.RuntimeIdentifier is { } runtime)
            {
                string nativeDirectory = Path.Combine(outputDirectory, test.Name, runtime);
                NativeAotPublishResult publish = await new NativeAotPublisher(runner)
                    .PublishAsync(new(assembly, test.Name, runtime, nativeDirectory, timeout, WriteStartedProcess),
                        cancellationToken).ConfigureAwait(false);
                WriteProcessOutput(publish.ProcessResult);
                cancellationToken.ThrowIfCancellationRequested();
                if (!publish.Succeeded || !HasCompleteProcessOutput(publish.ProcessResult))
                {
                    Console.Error.WriteLine(publish.HostCleanupDiagnostic ?? $"rsc: Native AOT publish failed for test '{test.Name}'.");
                    return 1;
                }
                Console.WriteLine($"Native AOT executable: {publish.ExecutablePath}");
                execution = new(publish.ExecutablePath!, [], nativeDirectory, timeout, WriteStartedProcess);
            }
            BoundedProcessResult process = await runner.RunAsync(execution with { StandardOutputEncoding = System.Text.Encoding.UTF8 },
                cancellationToken).ConfigureAwait(false);
            WriteProcessOutput(process);
            cancellationToken.ThrowIfCancellationRequested();
            if (!process.Succeeded || !HasCompleteProcessOutput(process) ||
                NormalizeTestOutput(process.StandardOutput) != NormalizeTestOutput(expected))
            {
                Console.Error.WriteLine($"rsc: Cargo integration test '{test.Name}' failed its exit or stdout check against '{expectedPath}'.");
                return 1;
            }
            Console.WriteLine($"Passed Cargo integration test '{test.Name}'.");
        }
        return 0;
    }

    private static string NormalizeTestOutput(string output) => output.Replace("\r\n", "\n", StringComparison.Ordinal);

    private static bool HasCompleteProcessOutput(BoundedProcessResult process) =>
        !process.OutputTruncated && !process.OutputReadLimitReached && !process.OutputReadTimedOut &&
        !process.OutputDrainTimedOut && !process.ProcessTreeCleanupIncomplete;

    private static async Task<int> PublishAsync(
        CommandLineOptions options,
        CancellationToken cancellationToken)
    {
        var sourcePath = Path.GetFullPath(options.SourcePath!);
        var assemblyName = GetAssemblyName(sourcePath);
        var runtimeIdentifier = options.RuntimeIdentifier ?? RuntimeInformation.RuntimeIdentifier;
        var outputDirectory = options.OutputPath is null
            ? Path.Combine(
                Environment.CurrentDirectory,
                "artifacts",
                "publish",
                assemblyName,
                runtimeIdentifier)
            : Path.GetFullPath(options.OutputPath);
        var managedAssemblyPath = Path.Combine(
            outputDirectory,
            ".rsc",
            "managed",
            assemblyName + ".dll");

        CompilationResult compilation;
        if (options.MetadataReferences is { Count: > 0 })
        {
            string source = File.ReadAllText(sourcePath);
            compilation = CompilerDriver.CompileWithMetadataReferences(source, sourcePath,
                managedAssemblyPath, assemblyName, options.Profile, options.DropCleanupProfile, options.MetadataReferences,
                options.RequiredFunctions, cancellationToken);
        }
        else
        {
            compilation = CompilerDriver.CompileFileWithDropProfile(
                sourcePath,
                managedAssemblyPath,
                options.DropCleanupProfile,
                assemblyName,
                options.Profile,
                cancellationToken);
        }
        if (!compilation.Success)
        {
            WriteDiagnostics(sourcePath, compilation.Diagnostics);
            return 1;
        }

        WriteCompilationOutput(compilation.Output!);
        var request = new NativeAotPublishRequest(
            compilation.Output!.AssemblyPath,
            assemblyName,
            runtimeIdentifier,
            outputDirectory,
            TimeSpan.FromSeconds(options.TimeoutSeconds),
            WriteStartedProcess);
        var publishResult = await new NativeAotPublisher()
            .PublishAsync(request, cancellationToken)
            .ConfigureAwait(false);

        WriteProcessOutput(publishResult.ProcessResult);
        if (publishResult.HostCleanupDiagnostic is not null)
        {
            Console.Error.WriteLine($"Native AOT host cleanup: {publishResult.HostCleanupDiagnostic}");
        }

        if (!publishResult.Succeeded)
        {
            if (publishResult.HostCleanupIncomplete)
            {
                Console.Error.WriteLine(
                    "Native AOT publish did not pass the temporary-host cleanup gate; " +
                    "the output is not considered a successful publish.");
            }
            else
            {
                Console.Error.WriteLine($"Native AOT output was not produced at {publishResult.ExpectedExecutablePath}");
            }

            return 1;
        }

        Console.WriteLine($"Native AOT executable: {publishResult.ExecutablePath}");
        return 0;
    }

    private static int WriteHelp()
    {
        Console.WriteLine(
            """
            RustSharp compiler (rsc)

            Usage:
              rsc check <source.rs|Cargo.toml>
              rsc build <source.rs|Cargo.toml> [--output <program.dll>]
              rsc compile <source.rs|Cargo.toml> [--output <program.dll>]
              rsc run <source.rs|Cargo.toml> [--output <program.dll>] [--timeout <seconds>]
              rsc test <Cargo.toml> [--runtime <rid>] [--output <directory>] [--timeout <seconds>]
              rsc publish <source.rs|Cargo.toml> [--runtime <rid>] [--output <directory>] [--timeout <seconds>]
              rsc fmt [--check] <source.rs|directory>
              rsc doc <Cargo.toml> [--output <new-directory>]
              rsc doc <Cargo.toml> --workspace [--output <new-directory>] [--timeout-ms <1..10000>] [--max-output-bytes <1..16777216>]
              rsc --version

            Profiles (Rust 1.98 / Edition 2024):
              --profile vertical-slice-v1         (default: literal println!)
              --profile safe-core-primitives-v1   (i32/bool functions, locals, branches)
              --profile safe-core-types-v1        (check only: aggregates, references, inference)
              --profile safe-core-generics-v1     (closed generic functions, value types and marker traits)
              --profile safe-core-generics-core-v1 (experimental generic core enums/Option/Result)
              --profile safe-core-mir-p1-v1       (bounded typed MIR, source mapping and ownership evidence)
              --profile safe-core-mir-p1-v2       (typed MIR v2 with structural-Copy repeated arrays)
              --drop-cleanup-profile legacy-v1|native-v2 (default: legacy-v1; native-v2 requires typed MIR)

            Package options:
              --reference <assembly.dll>          import a checked Rust# package (repeatable, max 32)
              --require <function-id>              require an exported package function (repeatable, max 256)

            safe-core-types-v1 accepts check; build, compile, run and publish report RSC0009.
            """);
        return 0;
    }

    private static int WriteVersion()
    {
        Console.WriteLine($"rsc {Version} (Rust 1.98 / Edition 2024 vertical-slice-v1)");
        return 0;
    }

    private static void WriteDiagnostics(string sourcePath, IReadOnlyList<Diagnostic> diagnostics)
    {
        var displayed = Math.Min(diagnostics.Count, MaximumDisplayedDiagnostics);
        for (var index = 0; index < displayed; index++)
        {
            var diagnostic = diagnostics[index];
            Console.Error.WriteLine(
                $"{diagnostic.SourcePath ?? sourcePath}[{diagnostic.Span.Start}..{diagnostic.Span.End}]: error {diagnostic.Code}: {diagnostic.Message}");
        }

        if (diagnostics.Count > displayed)
        {
            Console.Error.WriteLine($"{diagnostics.Count - displayed} additional diagnostics were omitted.");
        }
    }

    private static void WriteCompilationOutput(CompilationOutput output)
    {
        Console.WriteLine($"Assembly: {output.AssemblyPath}");
        if (output.PdbPath is not null)
        {
            Console.WriteLine($"Portable PDB: {output.PdbPath}");
        }

        Console.WriteLine($"Runtime config: {output.RuntimeConfigPath}");
    }

    private static void WriteStartedProcess(BoundedProcessStarted process)
    {
        Console.Error.WriteLine(
            $"Started PID {process.ProcessId} at {process.StartedAt:O}; parent PID {process.ParentProcessId}; command: {process.CommandLine}");
    }

    private static void WriteProcessOutput(BoundedProcessResult process)
    {
        if (process.StandardOutput.Length != 0)
        {
            Console.Out.Write(process.StandardOutput);
        }

        if (process.StandardError.Length != 0)
        {
            Console.Error.Write(process.StandardError);
        }

        if (!process.Succeeded)
        {
            Console.Error.WriteLine(
                $"Process {process.StartedProcess.ProcessId} ended as {process.Termination} with exit code {process.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "n/a"}.");
        }
    }

    private static string GetAssemblyName(string sourcePath)
    {
        if (string.Equals(Path.GetFileName(sourcePath), "Cargo.toml", StringComparison.OrdinalIgnoreCase))
        {
            CargoWorkspaceResult manifest = CargoWorkspace.Load(sourcePath);
            if (manifest.IsSuccessful && manifest.RootPackageOrNull is { } rootPackage && rootPackage.Name.Length != 0)
            {
                sourcePath = rootPackage.SourcePath;
                return SanitizeAssemblyName(rootPackage.Name);
            }
        }
        return SanitizeAssemblyName(Path.GetFileNameWithoutExtension(sourcePath));
    }

    private static string SanitizeAssemblyName(string candidate)
    {
        Span<char> buffer = stackalloc char[Math.Min(candidate.Length, 128)];
        var length = 0;

        foreach (var character in candidate)
        {
            if (length == buffer.Length)
            {
                break;
            }

            buffer[length++] = char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-'
                ? character
                : '_';
        }

        return length == 0 ? "program" : new string(buffer[..length]);
    }
}
