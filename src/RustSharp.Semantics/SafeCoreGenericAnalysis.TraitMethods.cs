using System.Collections.Immutable;
using N = RustSharp.Semantics.SafeCoreHirNodeKind;

namespace RustSharp.Semantics;

public static partial class SafeCoreGenericAnalysis
{
    private sealed partial class Checker
    {
        private const string TraitSelfParameter = "$trait_self";
        private readonly Dictionary<string, Dictionary<string, Declaration>> traitMethodImplementations = new(StringComparer.Ordinal);

        private sealed record TraitMethod(ImmutableArray<RustType> Parameters, RustType ReturnType);

        private void DefineTraitMethods(Declaration trait)
        {
            foreach (SafeCoreHirNode member in Parts(trait.Node))
            {
                Step(member);
                if (member.Kind == N.Attribute)
                {
                    Documentation(member);
                    continue;
                }
                if (member.Kind == N.TraitBound)
                {
                    trait.SuperTraits.Add(Trait(Child(member, 0)));
                    continue;
                }
                if (member.Kind == N.AssociatedType) continue;
                if (member.Kind != N.TraitMethod || member.ChildIds.Count == 0) Unsupported(member);

                var signature = ImmutableArray.CreateBuilder<RustType>(member.ChildIds.Count);
                foreach (SafeCoreHirNode type in Parts(member))
                {
                    Step(type);
                    signature.Add(type.Name == TraitSelfParameter && type.Kind == N.PathType && type.ChildIds.Count == 0
                        ? RustType.Parameter(TraitSelfParameter)
                        : Type(type, trait, 0));
                }
                RustType returnType = signature[^1];
                signature.RemoveAt(signature.Count - 1);
                if (!trait.TraitMethods.TryAdd(member.Name!, new(signature.ToImmutable(), returnType)))
                    Fail(member, SafeCoreGenericDiagnosticCodes.Trait, "A trait method name must be unique.");
            }
        }

        private void ValidateSuperTraits()
        {
            var completed = new HashSet<string>(StringComparer.Ordinal);
            var active = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (id, declaration) in definitions)
            {
                Step(declaration.Node);
                if (declaration.Node.Kind == N.Trait && declaration.SuperTraits.Count > 0) Visit(id, 0);
            }

            void Visit(string id, int depth)
            {
                Declaration declaration = definitions[id];
                Step(declaration.Node, depth);
                if (completed.Contains(id)) return;
                if (!active.Add(id)) Fail(declaration.Node, SafeCoreGenericDiagnosticCodes.Trait, "Supertrait declarations must be acyclic.");
                foreach (string parent in declaration.SuperTraits) Visit(parent, depth + 1);
                active.Remove(id);
                completed.Add(id);
            }
        }

        private void BindTraitMethods(SafeCoreHirNode implementation, string id, Declaration trait, RustType target, bool genericHead)
        {
            var methods = new Dictionary<string, Declaration>(StringComparer.Ordinal);
            var self = new Dictionary<string, RustType>(StringComparer.Ordinal) { [TraitSelfParameter] = target };
            foreach (SafeCoreHirNode method in Parts(implementation).Where(static part => part.Kind == N.Function))
            {
                Step(method);
                if (genericHead) Fail(method, SafeCoreGenericDiagnosticCodes.Unsupported, "Callable trait implementations require a concrete self type.");
                if (!trait.TraitMethods.TryGetValue(method.DeclaredSymbol!.Name, out TraitMethod? slot))
                    Fail(method, SafeCoreGenericDiagnosticCodes.Trait, "The implementation defines a method that is not declared by its trait.");
                Declaration definition = definitions[Key(method.DeclaredSymbol!)];
                if (definition.ParameterTypes.Length != slot.Parameters.Length ||
                    !definition.ReturnType.Equals(Substitute(slot.ReturnType, self)))
                    Fail(method, SafeCoreGenericDiagnosticCodes.Trait, "The implementation method signature does not match its trait declaration.");
                for (int index = 0; index < slot.Parameters.Length; index++)
                {
                    Step(method);
                    if (!definition.ParameterTypes[index].Equals(Substitute(slot.Parameters[index], self)))
                        Fail(method, SafeCoreGenericDiagnosticCodes.Trait, "The implementation method parameter does not match its trait declaration.");
                }
                methods.Add(method.DeclaredSymbol!.Name, definition);
            }
            if (methods.Count != trait.TraitMethods.Count)
                Fail(implementation, SafeCoreGenericDiagnosticCodes.Trait, "The implementation must define every method declared by its trait.");
            if (methods.Count != 0) traitMethodImplementations.Add(id, methods);
        }

        private sealed partial class BodyChecker
        {
            private RustType TraitCall(SafeCoreHirNode node, SafeCoreHirNode callee, RustType? expected, int depth)
            {
                if (!owner.enableCoreEnums || callee.ChildIds.Count != 2) Unsupported(callee);
                RustType target = ReadType(owner.Child(callee, 0));
                string trait = owner.Trait(owner.Child(callee, 1));
                string method = callee.Name!;
                if (!owner.definitions[trait].TraitMethods.TryGetValue(method, out TraitMethod? slot))
                    Fail(callee, SafeCoreGenericDiagnosticCodes.Trait, "The selected trait has no method with this name.");
                owner.Step(callee, depth);
                try
                {
                    owner.traits.Prove(new(trait, target), definition.Bounds);
                }
                catch (GenericFailure failure) when (failure.Status == GenericAnalysisStatus.MissingImplementation)
                {
                    Fail(callee, SafeCoreGenericDiagnosticCodes.Trait,
                        owner.HasParameter(target, 0) ? failure.Message : $"The trait '{trait}' has no implementation for '{target}'.");
                }

                if (node.ChildIds.Count - 1 != slot.Parameters.Length)
                    Fail(node, SafeCoreGenericDiagnosticCodes.InvalidCall, "The argument count does not match the trait method signature.");
                var self = new Dictionary<string, RustType>(StringComparer.Ordinal) { [TraitSelfParameter] = target };
                RustType result = owner.Substitute(slot.ReturnType, self);
                if (expected is not null && !expected.Equals(Never) && !result.Equals(expected))
                    Fail(node, SafeCoreGenericDiagnosticCodes.InvalidCall, $"The trait method returns '{result}', but '{expected}' was expected.");
                for (int index = 0; index < slot.Parameters.Length; index++)
                {
                    SafeCoreHirNode argument = owner.Child(node, index + 1);
                    RustType parameter = owner.Substitute(slot.Parameters[index], self);
                    try { Expression(argument, parameter, depth + 1); }
                    catch (SourceFailure failure) when (failure.Diagnostic.Code == SafeCoreGenericDiagnosticCodes.BodyMismatch)
                    {
                        Fail(argument, SafeCoreGenericDiagnosticCodes.InvalidCall, failure.Diagnostic.Message);
                    }
                }
                owner.budget.Count(traitCalls.Count + 1);
                traitCalls.Add(new(node.Id, trait, method, target));
                return result;
            }
        }

        private GenericFunctionInstance ResolveTraitMethod(GenericTraitMethodCall call)
        {
            Step(hir.GetNode(call.NodeId));
            string implementation = traits.Resolve(new(call.Trait, call.Target), 0);
            Declaration method = traitMethodImplementations[implementation][call.Method];
            return new(Key(method.Node.DeclaredSymbol!), []);
        }
    }
}
