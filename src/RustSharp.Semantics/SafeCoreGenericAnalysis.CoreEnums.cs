using RustSharp.Syntax;
using N = RustSharp.Semantics.SafeCoreHirNodeKind;

namespace RustSharp.Semantics;

public static partial class SafeCoreGenericAnalysis
{
    public static bool IsSharedReceiverType(RustType type) => type.Name == "$shared_receiver" && type.Arguments.Length == 1;

    private static RustType SharedReceiverType(RustType referent) => RustType.Named("$shared_receiver", referent);

    private sealed partial class Checker
    {
        private sealed partial class BodyChecker
        {
            private RustType ReceiverCall(SafeCoreHirNode node, SafeCoreHirNode callee, RustType? expected, int depth)
            {
                SafeCoreHirNode receiver = owner.Child(callee, 0);
                RustType receiverType = Expression(receiver, null, depth + 1);
                if (receiverType.Equals(Never)) return Never;
                string qualified = receiverType.Name + "::" + callee.Name;
                const SafeCoreHirNodeModifiers receiverKinds = SafeCoreHirNodeModifiers.InherentValueReceiver |
                    SafeCoreHirNodeModifiers.InherentSharedReceiver;
                if (!owner.definitions.TryGetValue(qualified, out Declaration? function) ||
                    (function.Node.Modifiers & receiverKinds) == 0)
                    Fail(callee, SafeCoreGenericDiagnosticCodes.InvalidCall, "The receiver type has no inherent method with this name.");

                string? allowed = function.Node.DeclaredSymbol!.VisibilityScopePath;
                string module = definition.Node.DeclaredSymbol!.ScopePath;
                if (allowed is not null && (owner.CrateOf(module) != owner.CrateOf(allowed) ||
                    module != allowed && !module.StartsWith(allowed + "::", StringComparison.Ordinal)))
                    Fail(callee, SafeCoreNameResolutionDiagnosticCodes.PrivateName, "The method is private to its declaring module.");

                return BindFunctionCall(node, callee, function, [receiver, .. owner.Parts(node).Skip(1)],
                    BindAssociatedArguments(callee, function), expected, depth, receiverType);
            }

            private Dictionary<string, RustType> BindAssociatedArguments(SafeCoreHirNode path, Declaration function)
            {
                int ownerCount = owner.definitions[function.Node.DeclaredSymbol!.ScopePath].Parameters.Length;
                int methodCount = function.Parameters.Length - ownerCount;
                var bindings = new Dictionary<string, RustType>(StringComparer.Ordinal);
                if (path.Kind == N.MemberExpression)
                {
                    if (path.Modifiers.HasFlag(SafeCoreHirNodeModifiers.HasGenericArguments))
                        BindGroup(path, path.ChildIds.Count - 1, owner.Parts(path).Skip(1), ownerCount, methodCount);
                }
                else
                {
                    foreach (SafeCoreHirNode segment in owner.Parts(path))
                    {
                        owner.Step(segment);
                        bool method = segment.Span.End == path.Span.End;
                        BindGroup(segment, segment.ChildIds.Count, owner.Parts(segment),
                            method ? ownerCount : 0, method ? methodCount : ownerCount);
                    }
                }
                return bindings;

                void BindGroup(SafeCoreHirNode segment, int count, IEnumerable<SafeCoreHirNode> arguments, int offset, int arity)
                {
                    if (count != arity || arity == 0)
                        Fail(segment, SafeCoreGenericDiagnosticCodes.InvalidCall,
                            "Explicit type arguments must match the parameter group on the owning enum or on the associated function.");
                    foreach (SafeCoreHirNode argument in arguments)
                        bindings.Add(function.Parameters[offset++], ReadType(argument));
                }
            }

            private RustType TryExpression(SafeCoreHirNode node, RustType? expected, int depth)
            {
                if (!owner.enableCoreEnums) Unsupported(node);

                RustType destination = definition.ReturnType;
                Declaration? destinationEnum = TryCoreEnum(destination, node);
                if (destinationEnum is null)
                    Fail(node, SafeCoreGenericDiagnosticCodes.InvalidCall,
                        "The ? operator requires a function returning core::option::Option or core::result::Result.");

                RustType? operandExpected = expected is null || expected.Equals(Never) ? null :
                    RustType.Named(destination.Name, [expected, .. destination.Arguments.Skip(1)]);
                RustType operand = Expression(owner.Child(node, 0), operandExpected, depth + 1);
                if (operand.Equals(Never)) return Never;

                if (operand.Name != destination.Name || operand.Arguments.Length != destination.Arguments.Length ||
                    operand.Arguments.Length == 2 && !operand.Arguments[1].Equals(destination.Arguments[1]))
                    Fail(node, SafeCoreGenericDiagnosticCodes.InvalidCall,
                        "The ? operand and the enclosing function must use the same core enum and Result error type.");
                return operand.Arguments[0];
            }

            private Declaration? TryCoreEnum(RustType type, SafeCoreHirNode use)
            {
                if (type.Kind != RustTypeKind.Named ||
                    !owner.definitions.TryGetValue(type.Name, out Declaration? nominal) || nominal.Node.Kind != N.Enum)
                    return null;
                string scope = owner.CrateOf(type.Name);
                foreach (SafeCoreCrate crate in owner.hir.NameResolution!.Crates)
                {
                    owner.Step(use);
                    if (crate.ScopePath != scope || !crate.Identity.StartsWith("core@", StringComparison.Ordinal)) continue;
                    return type.Name[scope.Length..] switch
                    {
                        "::option::Option" when type.Arguments.Length == 1 && HasTryVariants(nominal, "Some", "None", 0) => nominal,
                        "::result::Result" when type.Arguments.Length == 2 && HasTryVariants(nominal, "Ok", "Err", 1) => nominal,
                        _ => null,
                    };
                }
                return null;
            }

            private static bool HasTryVariants(Declaration nominal, string success, string failure, int failureFields) =>
                nominal.VariantDefinitions.Count == 2 &&
                nominal.VariantDefinitions.Any(variant => variant.Name == success && variant.Kind == SafeCoreEnumVariantKind.Tuple &&
                    variant.Fields.Length == 1 && variant.Fields[0].Type.Equals(RustType.Parameter(nominal.Parameters[0]))) &&
                nominal.VariantDefinitions.Any(variant => variant.Name == failure && (failureFields == 0
                    ? variant.Kind == SafeCoreEnumVariantKind.Unit
                    : variant.Kind == SafeCoreEnumVariantKind.Tuple && variant.Fields.Length == 1 &&
                      variant.Fields[0].Type.Equals(RustType.Parameter(nominal.Parameters[1]))));
        }
    }
}
