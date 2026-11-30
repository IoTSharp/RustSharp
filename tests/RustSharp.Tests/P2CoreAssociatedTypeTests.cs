using RustSharp.Semantics;
using RustSharp.Syntax;

namespace RustSharp.Tests;

internal static class P2CoreAssociatedTypeTests
{
    public static IReadOnlyList<TestCase> All { get; } =
    [
        new("P2-01.05 associated types resolve concrete and closed generic iterator items", ClosedProjectionAsync),
        new("P2-01.05 associated types reject invalid implementations and missing bounds", RejectedProjectionAsync),
        new("P2-01.05 associated types reject calls with an incompatible projected item", MismatchedArgumentAsync),
    ];

    private const string Iterator = """
        trait Iterator { type Item; }
        struct Once<T> { item: T }
        struct Map<T, U> { source: T, target: U }
        impl<T> Iterator for Once<T> { type Item = T; }
        impl<T, U> Iterator for Map<T, U> { type Item = U; }
        """;

    private static Task ClosedProjectionAsync()
    {
        SafeCoreGenericAnalysisResult result = Check(Iterator + """
            fn item<I: Iterator>(state: I, value: <I as Iterator>::Item) -> <I as Iterator>::Item { value }
            fn main() {
                let first: <Once<i32> as Iterator>::Item = item(Once { item: 7 }, 11);
                let mapped: bool = item(Map { source: 7, target: false }, true);
                println!("{}", first);
                println!("{}", mapped);
            }
            """);
        AssertEx.True(result.IsSuccessful, string.Join("; ", result.Diagnostics));
        var items = result.Program!.Specializations.Where(specialization => specialization.Instance.FunctionId == "crate::item");
        AssertEx.True(items.Any(specialization => specialization.PlannedSignature.ReturnType.Equals(RustType.I32)));
        AssertEx.True(items.Any(specialization => specialization.PlannedSignature.ReturnType.Equals(RustType.Bool)));
        return Task.CompletedTask;
    }

    private static Task RejectedProjectionAsync()
    {
        Reject("trait Iterator { type Item; } struct Once<T> {item:T} impl<T> Iterator for Once<T> {} fn main() {}",
            SafeCoreGenericDiagnosticCodes.Trait);
        Reject("trait Iterator { type Item; } impl Iterator for i32 { type Wrong = i32; } fn main() {}",
            SafeCoreGenericDiagnosticCodes.Trait);
        Reject(Iterator + "fn item<I>(value: <I as Iterator>::Item) {} fn main() {}", SafeCoreGenericDiagnosticCodes.Trait);
        Reject(Iterator + "fn main() { let value: <bool as Iterator>::Item = true; }", SafeCoreGenericDiagnosticCodes.Trait);
        return Task.CompletedTask;
    }

    private static Task MismatchedArgumentAsync()
    {
        Reject(Iterator + """
            fn item<I: Iterator>(value: <I as Iterator>::Item, state: I) -> <I as Iterator>::Item { value }
            fn main() { let result = item(false, Once { item: 7 }); }
            """, SafeCoreGenericDiagnosticCodes.InvalidCall);
        return Task.CompletedTask;
    }

    private static SafeCoreGenericAnalysisResult Check(string source) =>
        SafeCoreGenericAnalysis.Check(SafeCoreSyntax.Parse(source, "core-associated-types.rs"), new() { EnableCoreEnums = true });

    private static void Reject(string source, string code)
    {
        SafeCoreGenericAnalysisResult result = Check(source);
        AssertEx.False(result.IsSuccessful);
        AssertEx.True(result.Diagnostics.Any(diagnostic => diagnostic.Code == code), string.Join("; ", result.Diagnostics));
    }
}
