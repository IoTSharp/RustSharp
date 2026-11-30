using System.Collections.Immutable;
using N = RustSharp.Semantics.SafeCoreHirNodeKind;

namespace RustSharp.Semantics;

public static partial class SafeCoreGenericAnalysis
{
    private sealed partial class Checker
    {
        private const string ProjectionPrefix = "$associated:";
        private readonly Dictionary<string, Dictionary<string, RustType>> associatedTypes = new(StringComparer.Ordinal);
        private bool hasProjections;

        private sealed record TraitSlotInstance(GenericTraitImplementation Implementation, RustType Self,
            IReadOnlyDictionary<string, RustType> Bindings);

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
            if (assignments.Count != 0) associatedTypes.Add(template.Id, assignments);
        }

        private RustType ProjectionType(SafeCoreHirNode node, Declaration owner, int depth)
        {
            if (owner.Node.Kind is not (N.Function or N.Implementation or N.Trait))
                Fail(node, SafeCoreGenericDiagnosticCodes.Unsupported, "Associated type projections are supported in function and trait method types and associated type assignments.");
            RustType self = Type(Child(node, 0), owner, depth + 1);
            string trait = Trait(Child(node, 1));
            if (!Parts(definitions[trait].Node).Any(part => part.Kind == N.AssociatedType && part.Name == node.Name))
                Fail(node, SafeCoreGenericDiagnosticCodes.Trait, "The selected trait has no associated type with this name.");
            bool traitSelf = owner.Node.Kind == N.Trait && self.Kind == RustTypeKind.Parameter &&
                self.Name == TraitSelfParameter && Key(owner.Node.DeclaredSymbol!) == trait;
            if (!traitSelf && HasParameter(self, depth + 1) && !owner.Bounds.Any(bound => bound.Trait == trait && bound.Target.Equals(self)))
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

        private RustType InstantiateTraitSlot(RustType templateType, string trait, RustType selfType,
            SafeCoreHirNode source, GenericTraitImplementation? implementation = null,
            IReadOnlyDictionary<string, RustType>? implBindings = null)
        {
            Step(source);
            var substitutions = new Dictionary<string, RustType>(StringComparer.Ordinal) { [TraitSelfParameter] = selfType };
            RustType type = GenericTypes.Substitute(templateType, substitutions, budget, 0);
            TraitSlotInstance? context = implementation is not null && implementation.Trait == trait
                ? new(implementation, selfType, implBindings ?? ImmutableDictionary<string, RustType>.Empty)
                : null;
            return NormalizeAssociatedType(type, source, 0, context);
        }

        private RustType NormalizeAssociatedType(RustType type, SafeCoreHirNode node, int depth,
            TraitSlotInstance? context = null)
        {
            if (!hasProjections) return type;
            Step(node, depth);
            if (type.Arguments.Length == 0) return type;
            ImmutableArray<RustType> arguments = [.. type.Arguments.Select(argument => NormalizeAssociatedType(argument, node, depth + 1, context))];
            RustType rebound = arguments.SequenceEqual(type.Arguments) ? type : RustType.Named(type.Name, arguments.ToArray());
            if (!type.Name.StartsWith(ProjectionPrefix, StringComparison.Ordinal)) return rebound;

            int separator = type.Name.LastIndexOf('|');
            string trait = type.Name[ProjectionPrefix.Length..separator];
            string member = type.Name[(separator + 1)..];
            if (context is not null && context.Implementation.Trait == trait && arguments[0].Equals(context.Self))
            {
                RustType assigned = AssociatedAssignment(context.Implementation.Id, member, node);
                RustType instantiated = GenericTypes.Substitute(assigned, context.Bindings, budget, depth + 1);
                return NormalizeAssociatedType(instantiated, node, depth + 1, context);
            }
            if (traits is null || HasParameter(arguments[0], depth + 1)) return rebound;

            GenericTraitSession.Selection selected = traits.SelectImplementation(new(trait, arguments[0]), depth + 1);
            RustType assignment = AssociatedAssignment(selected.ImplementationId, member, node);
            RustType concrete = GenericTypes.Substitute(assignment, selected.Bindings, budget, depth + 1);
            return NormalizeAssociatedType(concrete, node, depth + 1, context);
        }

        private RustType AssociatedAssignment(string id, string member, SafeCoreHirNode node)
        {
            if (!associatedTypes.TryGetValue(id, out Dictionary<string, RustType>? implementation))
                Fail(node, SafeCoreGenericDiagnosticCodes.Trait, "The selected implementation declares no associated types.");
            if (!implementation.TryGetValue(member, out RustType? assignment))
                Fail(node, SafeCoreGenericDiagnosticCodes.Trait, "The selected implementation does not assign the requested associated type.");
            return assignment;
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
