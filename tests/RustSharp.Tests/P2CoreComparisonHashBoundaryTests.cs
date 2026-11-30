using System.Numerics;
using RustSharp.Compiler;
using RustSharp.Runtime.Core;
using RustSharp.Semantics;

namespace RustSharp.Tests;

internal static class P2CoreComparisonHashBoundaryTests
{
    public static IReadOnlyList<TestCase> All { get; } =
    [
        new("P2-01.04 core-v1 managed partial comparison handles NaN, signed zero and infinity", ManagedFloatBoundaryAsync),
        new("P2-01.04 core-v1 generated consumers reject floating point total ordering before emission", RejectsGeneratedFloatOrderingAsync),
        new("P2-01.04 core-v1 FNV-1a has a fixed collision for distinct byte sequences", ManagedHashCollisionAsync),
    ];

    private static Task ManagedFloatBoundaryAsync()
    {
        AssertEx.True(CoreComparison.PartialCompare(double.NaN, 1.0).IsNone);
        AssertEx.True(CoreComparison.PartialCompare(1.0, double.NaN).IsNone);
        AssertEx.True(CoreComparison.PartialCompare(double.NaN, double.NaN).IsNone);
        AssertEx.Equal(Ordering.Equal, CoreComparison.PartialCompare(-0.0, +0.0).Unwrap());
        AssertEx.Equal(Ordering.Less, CoreComparison.PartialCompare(double.NegativeInfinity, double.PositiveInfinity).Unwrap());
        AssertEx.Equal(Ordering.Equal, CoreComparison.PartialCompare(double.PositiveInfinity, double.PositiveInfinity).Unwrap());
        AssertEx.Equal(Ordering.Greater, CoreComparison.PartialCompare(double.PositiveInfinity, 1.0).Unwrap());
        return Task.CompletedTask;
    }

    private static Task RejectsGeneratedFloatOrderingAsync() => P2CoreSourceConsumerTests.WithWorkspaceAsync((directory, token) =>
    {
        string manifest = Path.Combine(directory, "Cargo.toml");
        string sourceDirectory = Path.Combine(directory, "src");
        Directory.CreateDirectory(sourceDirectory);
        string sourcePath = Path.Combine(sourceDirectory, "main.rs");
        string output = Path.Combine(directory, "float-order.dll");
        string dependency = Path.GetRelativePath(directory, Path.GetDirectoryName(P2CoreSourceConsumerTests.CoreManifest)!).Replace('\\', '/');
        File.WriteAllText(manifest, $$"""
            [package]
            name = "core-float-order"
            version = "0.1.0"
            edition = "2024"

            [dependencies]
            core = { path = "{{dependency}}" }
            """);
        const string source = """
            use core::cmp::Ord;
            fn main() { <f64 as Ord>::cmp(0.0f64, 1.0f64); }
            """;
        File.WriteAllText(sourcePath, source);

        CompilationResult result = CompilerDriver.CompileFile(manifest, output,
            profile: CompilationProfile.SafeCoreGenericsCore, cancellationToken: token);
        AssertEx.False(result.Success);
        AssertEx.True(result.Diagnostics.Any(diagnostic =>
            diagnostic.Code == SafeCoreGenericDiagnosticCodes.Unsupported &&
            diagnostic.SourcePath == sourcePath && diagnostic.Span.Length == 3 &&
            diagnostic.Span.Start >= 0 && diagnostic.Span.Start <= source.Length - 3 &&
            source.AsSpan(diagnostic.Span.Start, 3).SequenceEqual("f64")),
            string.Join("; ", result.Diagnostics));
        AssertEx.True(result.Output is null && !File.Exists(output));
        return Task.CompletedTask;
    });

    private static Task ManagedHashCollisionAsync()
    {
        const int BodyLength = 1_024;
        const ulong ExpectedDigest = 3_416_593_423_595_829_504UL;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var first = new byte[BodyLength + 1];
        first[0] = 37;
        // The intervening bytes toggle the high bit on each change in set-bit parity.
        // A distinct starting byte and final byte give a second stream with the same digest.
        for (int index = 1; index < BodyLength; index++)
        {
            deadline.Token.ThrowIfCancellationRequested();
            int parityChange = BitOperations.PopCount((uint)(index ^ (index - 1))) & 1;
            first[index] = (byte)(parityChange * 128);
        }
        byte[] second = (byte[])first.Clone();
        second[0] = 165;
        second[^1] = 128;

        AssertEx.False(first.AsSpan().SequenceEqual(second));
        AssertEx.Equal(ExpectedDigest, CoreHashing.Fnv1a(first));
        AssertEx.Equal(ExpectedDigest, CoreHashing.Fnv1a(second));

        var incremental = new DefaultHasher();
        incremental.Write(second.AsSpan(0, 512));
        incremental.Write(second.AsSpan(512));
        AssertEx.Equal(ExpectedDigest, incremental.Finish());
        return Task.CompletedTask;
    }
}
