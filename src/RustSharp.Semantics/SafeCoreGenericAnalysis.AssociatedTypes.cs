using System.Collections.Immutable;
using N = RustSharp.Semantics.SafeCoreHirNodeKind;

namespace RustSharp.Semantics;

public static partial class SafeCoreGenericAnalysis
{
    private sealed partial class Checker
    {
        private const string ProjectionPrefix = "$associated:";
        private readonly Dictionary<string, AssociatedImplementation> associatedTypes = new(StringComparer.Ordinal);
        private bool hasProjections;

        private sealed record AssociatedImplementation(GenericTraitImplementation Template, Dictionary<string, RustType> Types);

        private void BindAssociatedTypes(SafeCoreHirNode implementation, Declaration owner,
            Declaration trait, GenericTraitImplementation template)
        {
            var slots = new HashSet<string>(StringComparer.Ordinal);
            foreach (SafeCoreHirNode member in Parts(trait.Node).Where(static part => part.Kind == N.AssociatedType))
            {
                Step(member);
                slots.Add(member.Name!);
            }

            var assignments = new Dictionary<string, RustType>(StringComparer.Ordinal);
            foreach (SafeCoreHirNode assignment in Parts(implementation).Where(static part => part.Kind == N.AssociatedType))
            {
                Step(assignment);
                if (assignment.ChildIds.Count != 1 || !slots.Contains(assignment.Name!))
                    Fail(assignment, SafeCoreGenericDiagnosticCodes.Trait, "The implementation assigns an unknown associated type.");
                RustType type = Type(Child(assignment, 0), owner, 0);
                if (!assignments.TryAdd(assignment.Name!, type))
                    Fail(assignment, SafeCoreGenericDiagnosticCodes.Trait, "An associated type can be assigned only once.");
            }
            if (assignments.Count != slots.Count)
                Fail(implementation, SafeCoreGenericDiagnosticCodes.Trait, "The implementation must assign each associated type declared by its trait.");
            if (assignments.Count != 0) associatedTypes.Add(template.Id, new(template, assignments));
        }

        private RustType ProjectionType(SafeCoreHirNode node, Declaration owner, int depth)
        {
            if (owner.Node.Kind is not (N.Function or N.Implementation))
                Fail(node, SafeCoreGenericDiagnosticCodes.Unsupported, "Associated type projections are supported in function types and associated type assignments.");
            RustType self = Type(Child(node, 0), owner, depth + 1);
            string trait = Trait(Child(node, 1));
            if (!Parts(definitions[trait].Node).Any(part => part.Kind == N.AssociatedType && part.Name == node.Name))
                Fail(node, SafeCoreGenericDiagnosticCodes.Trait, "The selected trait has no associated type with this name.");
            if (HasParameter(self, depth + 1) && !owner.Bounds.Any(bound => bound.Trait == trait && bound.Target.Equals(self)))
                Fail(node, SafeCoreGenericDiagnosticCodes.Trait, "The projected self type requires the associated type's trait bound.");

            hasProjections = true;
            RustType result = RustType.Named(ProjectionPrefix + trait + "|" + node.Name, self);
            return traits is null ? result : NormalizeAssociatedType(result, node, depth);
        }

        private void NormalizeAssociatedSignatures()
        {
            if (!hasProjections) return;
            foreach (Declaration declaration in definitions.Values.Where(static entry => entry.Node.Kind == N.Function))
            {
                Step(declaration.Node);
                declaration.ParameterTypes = [.. declaration.ParameterTypes.Select(type => NormalizeAssociatedType(type, declaration.Node, 0))];
                declaration.ReturnType = NormalizeAssociatedType(declaration.ReturnType, declaration.Node, 0);
            }
            foreach (int nodeId in signatureTypes.Keys.ToArray())
            {
                SafeCoreHirNode node = hir.GetNode(nodeId);
                Step(node);
                signatureTypes[nodeId] = NormalizeAssociatedType(signatureTypes[nodeId], node, 0);
            }
        }

        private RustType NormalizeAssociatedType(RustType type, SafeCoreHirNode node, int depth)
        {
            if (!hasProjections) return type;
            Step(node, depth);
            if (type.Arguments.Length == 0) return type;
            ImmutableArray<RustType> arguments = [.. type.Arguments.Select(argument => NormalizeAssociatedType(argument, node, depth + 1))];
            if (!type.Name.StartsWith(ProjectionPrefix, StringComparison.Ordinal) || HasParameter(arguments[0], depth + 1))
                return arguments.SequenceEqual(type.Arguments) ? type : RustType.Named(type.Name, arguments.ToArray());

            int separator = type.Name.LastIndexOf('|');
            string trait = type.Name[ProjectionPrefix.Length..separator];
            string member = type.Name[(separator + 1)..];
            string id = traits.Resolve(new(trait, arguments[0]), depth + 1);
            if (!associatedTypes.TryGetValue(id, out AssociatedImplementation? implementation))
                Fail(node, SafeCoreGenericDiagnosticCodes.Trait, "The selected implementation declares no associated types.");
            if (!implementation.Types.TryGetValue(member, out RustType? assignment))
                Fail(node, SafeCoreGenericDiagnosticCodes.Trait, "The selected implementation does not assign the requested associated type.");

            var bindings = new Dictionary<string, RustType>(StringComparer.Ordinal);
            if (!GenericTypes.Match(implementation.Template.Target, arguments[0], bindings, budget, depth + 1))
                Fail(node, SafeCoreGenericDiagnosticCodes.Trait, "The selected implementation does not match the projected self type.");
            RustType concrete = GenericTypes.Substitute(assignment, bindings, budget, depth + 1);
            return NormalizeAssociatedType(concrete, node, depth + 1);
        }

        private bool ContainsProjection(RustType type, int depth)
        {
            budget.Step(depth);
            return type.Name.StartsWith(ProjectionPrefix, StringComparison.Ordinal) ||
                type.Arguments.Any(argument => ContainsProjection(argument, depth + 1));
        }

        private sealed partial class BodyChecker
        {
            private void InferAssociatedCallType(RustType template, RustType actual,
                Dictionary<string, RustType> bindings, SafeCoreHirNode node)
            {
                if (owner.hasProjections && owner.ContainsProjection(template, 0))
                {
                    template = owner.Substitute(template, bindings);
                    if (owner.ContainsProjection(template, 0) && !template.Equals(actual)) return;
                }
                Infer(template, actual, bindings, node, 0);
            }

            private void CheckAssociatedCallArguments(ImmutableArray<RustType> parameterTypes,
                IReadOnlyList<SafeCoreHirNode> arguments, Dictionary<string, RustType> bindings)
            {
                if (!owner.hasProjections) return;
                for (int index = 0; index < parameterTypes.Length; index++)
                {
                    if (!owner.ContainsProjection(parameterTypes[index], 0)) continue;
                    SafeCoreHirNode argument = arguments[index];
                    RustType parameter = owner.Substitute(parameterTypes[index], bindings);
                    if (!types[argument.Id].Equals(Never) && !types[argument.Id].Equals(parameter))
                        Fail(argument, SafeCoreGenericDiagnosticCodes.InvalidCall, "The call argument does not match the projected associated type.");
                }
            }
        }
    }
}
