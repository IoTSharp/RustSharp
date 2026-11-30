using RustSharp.Semantics;
using RustSharp.Syntax;

namespace RustSharp.Tests;

internal static class P2CoreGenericOwnershipTests
{
    public static IReadOnlyList<TestCase> All { get; } =
    [
        new("P2-01.05 core ownership rejects a second consume", DuplicateConsumptionAsync),
        new("P2-01.05 core ownership preserves independent tuple fields", PartialMoveAsync),
        new("P2-01.05 core ownership tracks joins and reinitialization", BranchesAsync),
        new("P2-01.05 core ownership merges equivalent branch effects within budget", EquivalentBranchesAsync),
        new("P2-01.05 core ownership moves bound enum payloads", MatchAsync),
        new("P2-01.05 core ownership keeps shared receiver calls reusable", SharedReceiverAsync),
    ];

    private const string Values = """
        struct Once<T> { item: T }
        fn once<T>(item: T) -> Once<T> { Once { item: item } }
        fn next<T>(iterator: Once<T>) -> T { iterator.item }
        """;

    private static Task DuplicateConsumptionAsync()
    {
        Reject(Values + """
            fn main() {
                let iterator = once(1);
                next(iterator);
                next(iterator);
            }
            """, SafeCoreOwnershipDiagnosticCodes.UseAfterMove, "iterator");
        return Task.CompletedTask;
    }

    private static Task PartialMoveAsync()
    {
        Accept(Values + """
            fn main() {
                let pair = (once(1), once(2));
                next(pair.0);
                next(pair.1);
            }
            """);
        Reject(Values + """
            fn main() {
                let pair = (once(1), once(2));
                next(pair.0);
                next(pair.0);
            }
            """, SafeCoreOwnershipDiagnosticCodes.UseAfterMove, "pair.0");
        return Task.CompletedTask;
    }

    private static Task BranchesAsync()
    {
        Accept(Values + """
            fn check(flag: bool) {
                let mut value = once(1);
                if flag { next(value); value = once(2); }
                next(value);
            }
            fn main() { check(false); }
            """);
        Accept(Values + """
            fn check(flag: bool) {
                let value = once(1);
                if flag { next(value); return; }
                next(value);
            }
            fn main() { check(false); }
            """);
        Reject(Values + """
            fn check(flag: bool) {
                let value = once(1);
                if flag { next(value); }
                next(value);
            }
            fn main() { check(false); }
            """, SafeCoreOwnershipDiagnosticCodes.UseAfterMove, "value");
        return Task.CompletedTask;
    }

    private static Task MatchAsync()
    {
        const string sum = "enum Choice<T> { Present(T), Absent } fn take(value: Choice<Once<i32>>) {}";
        Accept(Values + sum + """
            fn main() {
                let value = Choice::Present(once(1));
                match value { Choice::Present(_) => (), Choice::Absent => () };
                take(value);
            }
            """);
        Reject(Values + sum + """
            fn main() {
                let value = Choice::Present(once(1));
                match value { Choice::Present(item) => { next(item); }, Choice::Absent => () };
                take(value);
            }
            """, SafeCoreOwnershipDiagnosticCodes.UseAfterMove, "value");
        Reject(Values + "enum Choice<T> { Present(T), Absent }" + """
            fn main() {
                let value = Choice::Present(once(1));
                match value { Choice::Present(item) if next(item) == 1 => (), _ => () };
            }
            """, SafeCoreOwnershipDiagnosticCodes.MoveWhileBorrowed, "item");
        return Task.CompletedTask;
    }

    private static Task EquivalentBranchesAsync()
    {
        const string start = "fn check(flag: bool) { let value = once(1);\n";
        const string end = "next(value); } fn main() { check(false); }";
        string branches = string.Concat(Enumerable.Repeat(
            "if flag { let temporary = once(1); next(temporary); }\n", 13));
        Accept(Values + start + branches + end);
        Reject(Values + start + "if flag { next(value); }\n" + branches + end,
            SafeCoreOwnershipDiagnosticCodes.UseAfterMove, "value");
        return Task.CompletedTask;
    }

    private static Task SharedReceiverAsync()
    {
        Accept("""
            enum Flag { Up, Down }
            impl Flag {
                fn up(&self) -> bool { match self { Flag::Up => true, Flag::Down => false } }
            }
            fn main() {
                let value = Flag::Up;
                value.up();
                Flag::up(&value);
                value;
            }
            """);
        return Task.CompletedTask;
    }

    private static void Accept(string source)
    {
        SafeCoreGenericAnalysisResult result = Check(source);
        AssertEx.True(result.IsSuccessful, string.Join("; ", result.Diagnostics));
    }

    private static void Reject(string source, string code, string offendingPlace)
    {
        SafeCoreGenericAnalysisResult result = Check(source);
        AssertEx.False(result.IsSuccessful);
        int start = source.LastIndexOf(offendingPlace, StringComparison.Ordinal);
        AssertEx.True(result.Diagnostics.Any(diagnostic => diagnostic.Code == code && diagnostic.Span.Start == start),
            string.Join("; ", result.Diagnostics));
    }

    private static SafeCoreGenericAnalysisResult Check(string source) =>
        SafeCoreGenericAnalysis.Check(SafeCoreSyntax.Parse(source, "core-ownership.rs"), new() { EnableCoreEnums = true });
}
