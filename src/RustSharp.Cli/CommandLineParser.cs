namespace RustSharp.Cli;

internal static class CommandLineParser
{
    private const int MaximumArgumentCount = 64;

    public static CommandLineParseResult Parse(string[] arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        if (arguments.Length > MaximumArgumentCount)
        {
            return Failure($"rsc accepts at most {MaximumArgumentCount} arguments.");
        }

        if (arguments.Length == 0 || arguments[0] is "help" or "--help" or "-h")
        {
            return Success(new CommandLineOptions(CommandKind.Help));
        }

        if (arguments[0] is "--version" or "-V")
        {
            return Success(new CommandLineOptions(CommandKind.Version));
        }

        var command = arguments[0] switch
        {
            "check" => CommandKind.Check,
            "compile" or "build" => CommandKind.Compile,
            "run" => CommandKind.Run,
            "test" => CommandKind.Test,
            "publish" => CommandKind.Publish,
            _ => (CommandKind?)null,
        };

        if (command is null)
        {
            return Failure($"Unknown command '{arguments[0]}'.");
        }

        string? sourcePath = null;
        string? outputPath = null;
        string? runtimeIdentifier = null;
        var timeoutSeconds = 600;
        var profile = RustSharp.Compiler.CompilationProfile.VerticalSlice;
        bool profileSelected = false;
        var dropCleanupProfile = RustSharp.CodeGen.IL.SafeCoreDropCleanupProfile.LegacyV1;
        bool dropProfileSelected = false;
        var metadataReferences = new List<string>();
        var requiredFunctions = new List<string>();

        for (var index = 1; index < arguments.Length; index++)
        {
            var argument = arguments[index];
            switch (argument)
            {
                case "--drop-cleanup-profile":
                    if (dropProfileSelected || !TryTakeValue(arguments, ref index, out var dropName) ||
                        dropName is not ("legacy-v1" or "native-v2"))
                        return Failure("Option '--drop-cleanup-profile' requires legacy-v1 or native-v2 and may occur only once.");
                    dropProfileSelected = true;
                    dropCleanupProfile = dropName == "native-v2"
                        ? RustSharp.CodeGen.IL.SafeCoreDropCleanupProfile.NativeV2
                        : RustSharp.CodeGen.IL.SafeCoreDropCleanupProfile.LegacyV1;
                    break;
                case "--profile":
                    if (!TryTakeValue(arguments, ref index, out var profileName) ||
                        profileName is not ("vertical-slice-v1" or "safe-core-primitives-v1" or "safe-core-types-v1" or "safe-core-generics-v1" or "safe-core-generics-core-v1" or "safe-core-mir-p1-v1" or "safe-core-mir-p1-v2"))
                        return Failure("Option '--profile' requires vertical-slice-v1, safe-core-primitives-v1, safe-core-types-v1, safe-core-generics-v1, safe-core-generics-core-v1, safe-core-mir-p1-v1 or safe-core-mir-p1-v2.");
                    profileSelected = true;
                    profile = profileName switch
                    {
                        "safe-core-primitives-v1" => RustSharp.Compiler.CompilationProfile.SafeCorePrimitives,
                        "safe-core-types-v1" => RustSharp.Compiler.CompilationProfile.SafeCoreTypes,
                        "safe-core-generics-v1" => RustSharp.Compiler.CompilationProfile.SafeCoreGenerics,
                        "safe-core-generics-core-v1" => RustSharp.Compiler.CompilationProfile.SafeCoreGenericsCore,
                        "safe-core-mir-p1-v1" => RustSharp.Compiler.CompilationProfile.SafeCoreMir,
                        "safe-core-mir-p1-v2" => RustSharp.Compiler.CompilationProfile.SafeCoreMirV2,
                        _ => RustSharp.Compiler.CompilationProfile.VerticalSlice,
                    };
                    break;
                case "--output" or "-o":
                    if (!TryTakeValue(arguments, ref index, out outputPath))
                    {
                        return Failure($"Option '{argument}' requires a value.");
                    }

                    break;

                case "--runtime" or "-r":
                    if (!TryTakeValue(arguments, ref index, out runtimeIdentifier))
                    {
                        return Failure($"Option '{argument}' requires a value.");
                    }

                    break;

                case "--timeout":
                    if (!TryTakeValue(arguments, ref index, out var timeoutText)
                        || !int.TryParse(timeoutText, out timeoutSeconds)
                        || timeoutSeconds is < 1 or > 3600)
                    {
                        return Failure("Option '--timeout' requires an integer from 1 to 3600.");
                    }

                    break;

                case "--reference":
                    if (!TryTakeValue(arguments, ref index, out var reference) || metadataReferences.Count >= 32)
                    {
                        return Failure("Option '--reference' requires a path and accepts at most 32 references.");
                    }
                    metadataReferences.Add(reference!);
                    break;

                case "--require":
                    if (!TryTakeValue(arguments, ref index, out var required) || requiredFunctions.Count >= 256)
                    {
                        return Failure("Option '--require' requires a function ID and accepts at most 256 functions.");
                    }
                    requiredFunctions.Add(required!);
                    break;

                default:
                    if (argument.StartsWith('-'))
                    {
                        return Failure($"Unknown option '{argument}'.");
                    }

                    if (sourcePath is not null)
                    {
                        return Failure("Only one source file can be compiled in this milestone.");
                    }

                    sourcePath = argument;
                    break;
            }
        }

        if (sourcePath is null)
        {
            return Failure($"Command '{arguments[0]}' requires a RustSharp source file or Cargo.toml.");
        }

        if (command == CommandKind.Test && (!string.Equals(Path.GetFileName(sourcePath), "Cargo.toml", StringComparison.OrdinalIgnoreCase) ||
            profileSelected || dropProfileSelected || requiredFunctions.Count > 0))
            return Failure("The test command requires Cargo.toml and uses the safe-core-generics-core-v1 profile.");

        if (dropCleanupProfile == RustSharp.CodeGen.IL.SafeCoreDropCleanupProfile.NativeV2 &&
            profile is not (RustSharp.Compiler.CompilationProfile.SafeCoreMir or RustSharp.Compiler.CompilationProfile.SafeCoreMirV2))
            return Failure("NativeV2 Drop cleanup requires --profile safe-core-mir-p1-v1 or safe-core-mir-p1-v2.");
        if (metadataReferences.Count > 0 && string.Equals(Path.GetFileName(sourcePath), "Cargo.toml", StringComparison.OrdinalIgnoreCase))
            return Failure("Combining Cargo source packages with --reference is not supported; compile the source graph or an independent assembly consumer.");

        if (command is not (CommandKind.Publish or CommandKind.Test) && runtimeIdentifier is not null)
        {
            return Failure("Option '--runtime' is valid only for the publish and test commands.");
        }

        if (command == CommandKind.Check && outputPath is not null)
        {
            return Failure("The check command does not produce an output file.");
        }

        return Success(new CommandLineOptions(
            command.Value,
            sourcePath,
            outputPath,
            runtimeIdentifier,
            timeoutSeconds,
            profile,
            metadataReferences.AsReadOnly(),
            requiredFunctions.AsReadOnly(),
            dropCleanupProfile));
    }

    private static bool TryTakeValue(
        string[] arguments,
        ref int index,
        out string? value)
    {
        if (index + 1 >= arguments.Length)
        {
            value = null;
            return false;
        }

        index++;
        value = arguments[index];
        return !string.IsNullOrWhiteSpace(value);
    }

    private static CommandLineParseResult Success(CommandLineOptions options) => new(options, null);

    private static CommandLineParseResult Failure(string error) => new(null, error);
}
