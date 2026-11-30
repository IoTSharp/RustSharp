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
                if (owner.HasParameter(target, 0))
                    Fail(callee, SafeCoreGenericDiagnosticCodes.Unsupported, "Trait method calls require a concrete self type.");
                string trait = owner.Trait(owner.Child(callee, 1));
                if (!owner.definitions[trait].TraitMethods.ContainsKey(callee.Name!))
                    Fail(callee, SafeCoreGenericDiagnosticCodes.Trait, "The selected trait has no method with this name.");
                owner.Step(callee, depth);
                string implementation = owner.traits.Resolve(new(trait, target), 0);
                Declaration method = owner.traitMethodImplementations[implementation][callee.Name!];
                return BindFunctionCall(node, callee, method, [.. owner.Parts(node).Skip(1)], new(StringComparer.Ordinal), expected, depth);
            }
        }
    }
}
