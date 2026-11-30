using N = RustSharp.Semantics.SafeCoreHirNodeKind;

namespace RustSharp.Semantics;

public static partial class SafeCoreGenericAnalysis
{
    public static bool IsFunctionValue(RustType type) => type.Name == "$fn" && type.Arguments.Length == 2;

    private static RustType FunctionValue(RustType parameter, RustType result) => RustType.Named("$fn", parameter, result);

    private sealed partial class Checker
    {
        private RustType FunctionValueType(SafeCoreHirNode node, Declaration declaration, int depth)
        {
            if (node.ChildIds.Count != 2)
                Fail(node, SafeCoreGenericDiagnosticCodes.Unsupported, "A core function value takes exactly one argument.");
            return FunctionValue(Type(Child(node, 0), declaration, depth + 1), Type(Child(node, 1), declaration, depth + 1));
        }

        private sealed partial class BodyChecker
        {
            private bool TryFunctionItem(SafeCoreHirNode node, out RustType type)
            {
                type = null!;
                if (!owner.enableCoreEnums || node.ReferencedSymbol is not { } symbol ||
                    !owner.definitions.TryGetValue(Key(symbol), out Declaration? function) || function.Node.Kind != N.Function)
                    return false;

                if (function.Parameters.Length != 0 || function.ParameterTypes.Length != 1 || node.ChildIds.Count != 0 ||
                    IsSharedReceiverType(function.ParameterTypes[0]))
                    Fail(node, SafeCoreGenericDiagnosticCodes.Unsupported,
                        "A core function value must name a nongeneric function with exactly one argument.");
                type = FunctionValue(function.ParameterTypes[0], function.ReturnType);
                // A function value keeps its target reachable just like a direct call.
                owner.budget.Count(calls.Count + 1);
                calls.Add(node.Id, new GenericFunctionInstance(Key(function.Node.DeclaredSymbol!), []));
                return true;
            }

            private bool TryCallFunctionValue(SafeCoreHirNode call, SafeCoreHirNode callee, int depth, out RustType type)
            {
                type = null!;
                if (!owner.enableCoreEnums || callee.Kind == N.NameExpression &&
                    (callee.ReferencedSymbol is not { } symbol || !locals.ContainsKey(symbol)))
                    return false;

                RustType signature = Expression(callee, null, depth + 1);
                if (!IsFunctionValue(signature)) return false;
                if (call.ChildIds.Count != 2)
                    Fail(call, SafeCoreGenericDiagnosticCodes.InvalidCall, "A core function value call requires exactly one argument.");
                SafeCoreHirNode argument = owner.Child(call, 1);
                try { Expression(argument, signature.Arguments[0], depth + 1); }
                catch (SourceFailure failure) when (failure.Diagnostic.Code == SafeCoreGenericDiagnosticCodes.BodyMismatch)
                {
                    Fail(argument, SafeCoreGenericDiagnosticCodes.InvalidCall, failure.Diagnostic.Message);
                }
                type = signature.Arguments[1];
                return true;
            }
        }
    }
}
