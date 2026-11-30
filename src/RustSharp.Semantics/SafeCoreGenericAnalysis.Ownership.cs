using System.Globalization;
using RustSharp.Syntax;
using K = RustSharp.Semantics.SafeCoreSemanticTypeKind;
using N = RustSharp.Semantics.SafeCoreHirNodeKind;

namespace RustSharp.Semantics;

public static partial class SafeCoreGenericAnalysis
{
    private sealed partial class Checker
    {
        private void CheckOwnership(IEnumerable<SafeCoreGenericSpecialization> instances,
            Dictionary<string, SafeCoreGenericFunctionDefinition> functions)
        {
            var effects = new List<SafeCoreOwnershipFunction>();
            foreach (SafeCoreGenericSpecialization instance in instances)
            {
                Step(instance.Declaration);
                budget.Count(effects.Count + 1);
                effects.Add(new OwnershipEffects(this, instance).Build(functions[instance.Instance.FunctionId].Body, effects.Count));
            }

            SafeCoreOwnershipAnalysisResult result = SafeCoreOwnershipAnalysis.Analyze(new(effects), new()
            {
                Timeout = budget.RemainingTime,
                MaximumOperations = budget.RemainingOperations,
                CancellationToken = budget.CancellationToken,
            });
            if (result.IsSuccessful) return;
            if (result.IsTruncated)
                Fail(Current, SafeCoreGenericDiagnosticCodes.LimitReached,
                    result.Diagnostics.FirstOrDefault(diagnostic => diagnostic.Code == SafeCoreOwnershipDiagnosticCodes.LimitReached)?.Message ??
                    "Closed generic ownership exceeded its analysis budget.");
            if (result.Diagnostics.IsEmpty)
                Fail(Current, SafeCoreOwnershipDiagnosticCodes.InvalidInput, "Closed generic ownership produced no complete path.");
            SafeCoreOwnershipDiagnostic diagnostic = result.Diagnostics[0];
            throw new SourceFailure(new Diagnostic(diagnostic.Code, diagnostic.Message, diagnostic.Source.Span));
        }

        /// <summary>Projects closed generic value operations into the existing ownership CFG.</summary>
        private sealed class OwnershipEffects(Checker owner, SafeCoreGenericSpecialization instance)
        {
            private readonly List<SafeCoreOwnershipLocal> locals = [];
            private readonly Dictionary<SafeCoreSymbol, int> bindings = [];
            private readonly HashSet<int> guardBindings = [];
            private readonly List<Block> blocks = [];
            private Block? current;

            public SafeCoreOwnershipFunction Build(SafeCoreHirNode body, int index)
            {
                SafeCoreHirNode declaration = instance.Declaration;
                SafeCoreMirSource source = Source(declaration);
                Start(NewBlock(declaration));
                foreach (SafeCoreHirNode parameter in owner.Parts(declaration).Where(static part => part.Kind == N.Parameter))
                    Bind(owner.Child(parameter, 0), initialized: true);
                Visit(body, 0);
                if (current is not null) End(SafeCoreOwnershipTerminator.ReturnUnit(Source(body)));
                return new("generic#" + index.ToString(CultureInfo.InvariantCulture), locals, [new(0, -1, source)],
                    [.. blocks.Select(static block => block.Freeze())], 0, SafeCorePanicStrategy.Unwind, source)
                {
                    MergeEquivalentBranches = true,
                };
            }

            private void Visit(SafeCoreHirNode node, int depth, bool read = false)
            {
                owner.Step(node, depth);
                if (current is null) return;
                if (Place(node, depth) is { } place)
                {
                    Access(place, node, read || IsCopy(Type(node), depth));
                    return;
                }

                switch (node.Kind)
                {
                    case N.NameExpression: // A constructor or a checked named function value.
                    case N.LiteralExpression:
                    case N.Attribute:
                        return;
                    case N.LetStatement:
                        SafeCoreHirNode pattern = owner.Child(node, 0);
                        SafeCoreHirNode initializer = owner.Child(node, node.ChildIds.Count - 1);
                        if (pattern.Kind != N.WildcardPattern || Place(initializer, depth + 1) is null)
                            Visit(initializer, depth + 1);
                        if (current is not null) Bind(pattern, initialized: false);
                        return;
                    case N.Block:
                        foreach (SafeCoreHirNode child in owner.Parts(node)) Visit(child, depth + 1);
                        return;
                    case N.BlockExpression:
                    case N.MemberExpression: // Field of a temporary.
                    case N.ExpressionStatement:
                    case N.UnaryExpression:
                    case N.CastExpression:
                        Visit(owner.Child(node, 0), depth + 1);
                        return;
                    case N.PrintExpression:
                        foreach (SafeCoreHirNode operand in owner.Parts(node).Skip(1)) Visit(operand, depth + 1, read: true);
                        return;
                    case N.TupleExpression:
                        foreach (SafeCoreHirNode operand in owner.Parts(node)) Visit(operand, depth + 1);
                        return;
                    case N.StructExpression:
                        foreach (SafeCoreHirNode field in owner.Parts(node).Where(static part => part.Kind == N.StructExpressionField))
                            Visit(owner.Child(field, 0), depth + 1);
                        return;
                    case N.ReturnStatement:
                    case N.ReturnExpression:
                        if (node.ChildIds.Count != 0) Visit(owner.Child(node, 0), depth + 1);
                        if (current is not null) End(SafeCoreOwnershipTerminator.ReturnUnit(Source(node)));
                        return;
                    case N.BinaryExpression:
                        Binary(node, depth);
                        return;
                    case N.IfExpression:
                        If(node, depth);
                        return;
                    case N.MatchExpression:
                        Match(node, depth);
                        return;
                    case N.TryExpression:
                        Visit(owner.Child(node, 0), depth + 1);
                        if (current is null) return;
                        Block success = NewBlock(node);
                        Block residual = NewBlock(node);
                        Branch(node, success, residual);
                        Start(residual);
                        End(SafeCoreOwnershipTerminator.ReturnUnit(Source(node)));
                        Start(success);
                        return;
                    case N.CallExpression:
                        Call(node, depth);
                        return;
                    default:
                        Fail(node, SafeCoreGenericDiagnosticCodes.Unsupported, "This operation has no closed generic ownership lowering.");
                        return;
                }
            }

            private void Binary(SafeCoreHirNode node, int depth)
            {
                SafeCoreHirNode left = owner.Child(node, 0);
                SafeCoreHirNode right = owner.Child(node, 1);
                if (node.Value == "=")
                {
                    Visit(right, depth + 1);
                    if (current is not null && Place(left, depth + 1) is { } target)
                        Emit(SafeCoreOwnershipInstruction.Assign(target, Source(left)));
                    return;
                }

                Visit(left, depth + 1);
                if (current is null) return;
                if (node.Value is not ("&&" or "||"))
                {
                    Visit(right, depth + 1);
                    return;
                }
                Block evaluate = NewBlock(right);
                Block join = NewBlock(node);
                Branch(left, node.Value == "&&" ? evaluate : join, node.Value == "&&" ? join : evaluate);
                Start(evaluate);
                Visit(right, depth + 1);
                Connect(join, node);
                Start(join);
            }

            private void If(SafeCoreHirNode node, int depth)
            {
                SafeCoreHirNode condition = owner.Child(node, 0);
                Visit(condition, depth + 1);
                if (current is null) return;

                Block whenTrue = NewBlock(node);
                Block whenFalse = NewBlock(node);
                Block join = NewBlock(node);
                Branch(condition, whenTrue, whenFalse);
                Start(whenTrue);
                Visit(owner.Child(node, 1), depth + 1);
                bool continues = Connect(join, node);
                Start(whenFalse);
                if (node.ChildIds.Count == 3) Visit(owner.Child(node, 2), depth + 1);
                if (Connect(join, node) || continues) Start(join);
            }

            private void Call(SafeCoreHirNode node, int depth)
            {
                SafeCoreHirNode callee = owner.Child(node, 0);
                bool shared = instance.Calls.TryGetValue(node.Id, out GenericFunctionInstance? target) &&
                    owner.definitions[target.FunctionId].ParameterTypes is { Length: > 0 } parameters &&
                    IsSharedReceiverType(parameters[0]);
                int loan = -1;
                if (callee.Kind == N.MemberExpression)
                {
                    SafeCoreHirNode receiver = owner.Child(callee, 0);
                    if (shared) loan = Borrow(receiver, depth + 1);
                    else Visit(receiver, depth + 1);
                }
                else if (instance.Types.TryGetValue(callee.Id, out RustType? signature) && IsFunctionValue(signature))
                    Visit(callee, depth + 1);

                for (int index = 1; index < node.ChildIds.Count && current is not null; index++)
                {
                    SafeCoreHirNode argument = owner.Child(node, index);
                    if (!shared || callee.Kind == N.MemberExpression || index != 1)
                    {
                        Visit(argument, depth + 1);
                        continue;
                    }
                    if (argument.Kind == N.UnaryExpression && argument.Value == "&") argument = owner.Child(argument, 0);
                    loan = Borrow(argument, depth + 1);
                }
                if (current is null) return;
                if (loan >= 0) Emit(SafeCoreOwnershipInstruction.EndBorrow(loan, Source(node)));
                if (Type(node).Equals(Never)) End(SafeCoreOwnershipTerminator.Unreachable(Source(node)));
            }

            private int Borrow(SafeCoreHirNode value, int depth)
            {
                if (current is null) return -1;
                if (Place(value, depth) is not { } ownerPlace)
                {
                    Visit(value, depth);
                    return -1;
                }
                SafeCoreType referent = OwnershipType(Type(value), depth);
                return Borrow(ownerPlace, value, referent);
            }

            private int Borrow(SafeCoreOwnershipPlace place, SafeCoreHirNode value, SafeCoreType referent)
            {
                int loan = AddLocal(value, "$loan", SafeCoreType.Reference(referent, false), SafeCoreOwnershipKind.Copy, false, reference: true);
                Emit(SafeCoreOwnershipInstruction.Borrow(place, SafeCoreOwnershipPlace.Root(loan), false, Source(value)));
                return loan;
            }

            private void Match(SafeCoreHirNode node, int depth)
            {
                SafeCoreHirNode scrutinee = owner.Child(node, 0);
                RustType type = Type(scrutinee);
                bool shared = IsSharedReceiverType(type);
                SafeCoreOwnershipPlace? place = Place(scrutinee, depth + 1);
                if (place is null) Visit(scrutinee, depth + 1);
                else if (shared) Access(place, scrutinee, read: true);
                else Access(place.Append(SafeCoreOwnershipProjection.Field("$tag")), scrutinee, read: true);
                if (current is null) return;

                RustType enumeration = shared ? type.Arguments[0] : type;
                List<SafeCoreGenericEnumVariantDefinition> variants = owner.definitions[enumeration.Name].VariantDefinitions;
                Block join = NewBlock(node);
                bool continues = false;
                for (int index = 0; index < variants.Count; index++)
                {
                    owner.Step(node, depth);
                    Block? next = null;
                    if (index < variants.Count - 1)
                    {
                        Block test = NewBlock(scrutinee);
                        next = NewBlock(scrutinee);
                        Branch(scrutinee, test, next);
                        Start(test);
                    }

                    foreach (SafeCoreHirNode arm in owner.Parts(node).Skip(1))
                    {
                        owner.Step(arm, depth);
                        if (current is null) break;
                        SafeCoreHirNode pattern = owner.Child(arm, 0);
                        if (pattern.Kind != N.WildcardPattern && pattern.ReferencedSymbol?.Name != variants[index].Name) continue;
                        bool guarded = arm.ChildIds.Count == 3;
                        Block? rejected = guarded ? NewBlock(arm) : null;
                        if (guarded) Guard(arm, pattern, place, type, rejected!, depth);
                        if (current is not null)
                        {
                            for (int payloadIndex = 0; payloadIndex < pattern.ChildIds.Count; payloadIndex++)
                            {
                                SafeCoreHirNode binding = owner.Child(pattern, payloadIndex);
                                if (binding.Kind != N.IdentifierPattern) continue;
                                if (place is not null)
                                    Access(place.Append(SafeCoreOwnershipProjection.Field($"${index}${payloadIndex}")), binding,
                                        read: IsCopy(Type(binding), depth));
                                Bind(binding, initialized: false);
                            }
                            Visit(owner.Child(arm, arm.ChildIds.Count - 1), depth + 1);
                            continues |= Connect(join, arm);
                        }
                        if (rejected is not null) Start(rejected);
                    }

                    if (current is not null) End(SafeCoreOwnershipTerminator.Unreachable(Source(node)));
                    if (next is not null) Start(next);
                }
                if (continues) Start(join);
            }

            private void Guard(SafeCoreHirNode arm, SafeCoreHirNode pattern, SafeCoreOwnershipPlace? place,
                RustType ownerType, Block rejected, int depth)
            {
                SafeCoreHirNode guard = owner.Child(arm, 1);
                var borrowedBindings = new List<int>();
                foreach (SafeCoreHirNode binding in owner.Parts(pattern))
                {
                    int id = Bind(binding, initialized: false);
                    if (id >= 0 && guardBindings.Add(id)) borrowedBindings.Add(id);
                }
                int loan = place is not null && !IsSharedReceiverType(ownerType)
                    ? Borrow(place, guard, OwnershipType(ownerType, depth)) : -1;
                Visit(guard, depth + 1);
                foreach (int binding in borrowedBindings) guardBindings.Remove(binding);
                if (current is null) return;
                if (loan >= 0) Emit(SafeCoreOwnershipInstruction.EndBorrow(loan, Source(guard)));
                Block accepted = NewBlock(arm);
                Branch(guard, accepted, rejected);
                Start(accepted);
            }

            private SafeCoreOwnershipPlace? Place(SafeCoreHirNode node, int depth)
            {
                owner.Step(node, depth);
                if (node.Kind == N.NameExpression && node.ReferencedSymbol is { } symbol && bindings.TryGetValue(symbol, out int id))
                    return SafeCoreOwnershipPlace.Root(id);
                if (node.Kind == N.MemberExpression && Place(owner.Child(node, 0), depth + 1) is { } receiver)
                    return receiver.Append(SafeCoreOwnershipProjection.Field(node.Name!));
                if (node.Kind == N.TupleExpression && node.ChildIds.Count == 1 && !node.Modifiers.HasFlag(SafeCoreHirNodeModifiers.HasTrailingComma))
                    return Place(owner.Child(node, 0), depth + 1);
                return null;
            }

            private void Access(SafeCoreOwnershipPlace place, SafeCoreHirNode node, bool read)
            {
                if (!read && guardBindings.Contains(place.LocalId))
                    Fail(node, SafeCoreOwnershipDiagnosticCodes.MoveWhileBorrowed, "Cannot move a pattern binding in a match guard.");
                Emit(read ? SafeCoreOwnershipInstruction.Use(place, Source(node)) : SafeCoreOwnershipInstruction.Consume(place, Source(node)));
            }

            private int Bind(SafeCoreHirNode pattern, bool initialized)
            {
                owner.Step(pattern);
                if (pattern.DeclaredSymbol is not { } symbol) return -1;
                if (!bindings.TryGetValue(symbol, out int id))
                {
                    RustType type = Type(pattern);
                    id = AddLocal(pattern, symbol.Name, OwnershipType(type, 0),
                        IsCopy(type, 0) ? SafeCoreOwnershipKind.Copy : SafeCoreOwnershipKind.Move, initialized);
                    bindings.Add(symbol, id);
                }
                if (!initialized) Emit(SafeCoreOwnershipInstruction.Assign(id, Source(pattern)));
                return id;
            }

            private bool IsCopy(RustType type, int depth)
            {
                owner.budget.Step(depth);
                return type.Kind is RustTypeKind.Unit or RustTypeKind.Bool or RustTypeKind.I32 or RustTypeKind.U32 or
                    RustTypeKind.U64 or RustTypeKind.Usize or RustTypeKind.Text || IsFunctionValue(type) ||
                    IsSharedReceiverType(type) || type.Name == "$tuple" && type.Arguments.All(element => IsCopy(element, depth + 1));
            }

            private SafeCoreType OwnershipType(RustType type, int depth)
            {
                owner.budget.Step(depth);
                return type.Kind switch
                {
                    RustTypeKind.Unit => SafeCoreType.Primitive(K.Unit),
                    RustTypeKind.Bool => SafeCoreType.Primitive(K.Bool),
                    RustTypeKind.I32 => SafeCoreType.Primitive(K.I32),
                    RustTypeKind.U32 => SafeCoreType.Primitive(K.U32),
                    RustTypeKind.U64 => SafeCoreType.Primitive(K.U64),
                    RustTypeKind.Usize => SafeCoreType.Primitive(K.Usize),
                    RustTypeKind.Text => SafeCoreType.Primitive(K.Str),
                    _ when IsFunctionValue(type) || IsSharedReceiverType(type) => SafeCoreType.Primitive(K.I32),
                    _ when type.Name == "$tuple" => SafeCoreType.Tuple([.. type.Arguments.Select(element => OwnershipType(element, depth + 1))]),
                    _ => SafeCoreType.Adt(type.Name),
                };
            }

            private RustType Type(SafeCoreHirNode node) => instance.Types[node.Id];
            private SafeCoreMirSource Source(SafeCoreHirNode node) => new(owner.hir.SourcePath, node.Span, node.Id, owner.hir.Root!.Span.End);

            private int AddLocal(SafeCoreHirNode node, string name, SafeCoreType type, SafeCoreOwnershipKind kind,
                bool initialized, bool reference = false)
            {
                owner.budget.Count(locals.Count + 1);
                int id = locals.Count;
                locals.Add(new(id, name, type, kind, false, 0, reference, initialized, Source(node)));
                return id;
            }

            private Block NewBlock(SafeCoreHirNode node)
            {
                owner.budget.Count(blocks.Count + 1);
                var block = new Block(blocks.Count, Source(node));
                blocks.Add(block);
                return block;
            }

            private void Emit(SafeCoreOwnershipInstruction instruction)
            {
                owner.budget.Count(current!.Instructions.Count + 1);
                current.Instructions.Add(instruction);
            }

            private void Start(Block block) => current = block;

            private void End(SafeCoreOwnershipTerminator terminator)
            {
                current!.Terminator = terminator;
                current = null;
            }

            private bool Connect(Block target, SafeCoreHirNode source)
            {
                if (current is null) return false;
                End(SafeCoreOwnershipTerminator.Goto(target.Id, Source(source)));
                return true;
            }

            private void Branch(SafeCoreHirNode condition, Block whenTrue, Block whenFalse)
            {
                int predicate = AddLocal(condition, "$condition", SafeCoreType.Primitive(K.Bool), SafeCoreOwnershipKind.Copy, false);
                Emit(SafeCoreOwnershipInstruction.Assign(predicate, Source(condition)));
                End(SafeCoreOwnershipTerminator.Branch(predicate, whenTrue.Id, whenFalse.Id, Source(condition)));
            }

            private sealed class Block(int id, SafeCoreMirSource source)
            {
                public int Id { get; } = id;
                public List<SafeCoreOwnershipInstruction> Instructions { get; } = [];
                public SafeCoreOwnershipTerminator? Terminator { get; set; }
                public SafeCoreOwnershipBlock Freeze() => new(Id, 0, Instructions,
                    Terminator ?? SafeCoreOwnershipTerminator.Unreachable(source), source);
            }
        }
    }
}
