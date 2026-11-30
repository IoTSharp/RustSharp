using System.Collections.Immutable;
using System.Text;
using RustSharp.Syntax;
using N = RustSharp.Semantics.SafeCoreHirNodeKind;

namespace RustSharp.Semantics;

public static partial class SafeCoreGenericAnalysis
{
    private sealed partial class Checker
    {
        private sealed partial class BodyChecker(Checker owner, Declaration definition)
        {
            private readonly Dictionary<SafeCoreSymbol, (RustType Type, bool Mutable)> locals = [];
            private readonly Dictionary<int, RustType> types = [];
            private readonly Dictionary<int, GenericFunctionInstance> calls = [];
            private readonly List<GenericTraitMethodCall> traitCalls = [];
            private readonly Dictionary<int, int> constants = [];
            private readonly Dictionary<int, ulong> unsignedConstants = [];
            private readonly HashSet<int> diverges = [];

            public SafeCoreGenericFunctionDefinition Run()
            {
                int index = 0;
                foreach (SafeCoreHirNode parameter in owner.Parts(definition.Node).Where(static p => p.Kind == N.Parameter))
                {
                    owner.Step(parameter);
                    Bind(owner.Child(parameter, 0), definition.ParameterTypes[index++]);
                }
                Expression(definition.Body, definition.ReturnType, 0);
                CollectSignatureEvidence(definition.Node, 0);
                var plan = new GenericFunctionDefinition(Key(definition.Node.DeclaredSymbol!), definition.Parameters,
                    definition.ParameterTypes, definition.ReturnType,
                    [.. calls.OrderBy(static entry => entry.Key).Select(static entry => entry.Value)], definition.Bounds)
                {
                    TraitCalls = [.. traitCalls],
                };
                return new(plan.Id, definition.Node, definition.Body, plan,
                    types.ToImmutableDictionary(), calls.ToImmutableDictionary());
            }

            private void CollectSignatureEvidence(SafeCoreHirNode node, int depth)
            {
                owner.Step(node, depth);
                if (owner.signatureTypes.TryGetValue(node.Id, out RustType? type)) types[node.Id] = type;
                foreach (SafeCoreHirNode child in owner.Parts(node)) CollectSignatureEvidence(child, depth + 1);
            }

            private RustType Expression(SafeCoreHirNode node, RustType? expected, int depth, bool readSharedReceiver = false)
            {
                owner.Step(node, depth);
                RustType type;
                switch (node.Kind)
                {
                    case N.Block:
                        type = RustType.Unit;
                        bool terminated = false;
                        for (int index = 0; index < node.ChildIds.Count; index++)
                        {
                            SafeCoreHirNode child = owner.Child(node, index);
                            bool tail = index == node.ChildIds.Count - 1 && !Statement(child);
                            type = Expression(child, tail ? expected : null, depth + 1);
                            terminated |= diverges.Contains(child.Id);
                        }
                        if (node.ChildIds.Count == 0 || Statement(owner.Child(node, node.ChildIds.Count - 1)))
                            type = terminated ? Never : RustType.Unit;
                        if (terminated) diverges.Add(node.Id);
                        break;
                    case N.Attribute:
                        Documentation(node);
                        type = RustType.Unit;
                        break;
                    case N.BlockExpression:
                        type = Expression(owner.Child(node, 0), expected, depth + 1);
                        if (diverges.Contains(node.ChildIds[0])) diverges.Add(node.Id);
                        break;
                    case N.LetStatement:
                        if (node.Modifiers.HasFlag(SafeCoreHirNodeModifiers.HasElse)) Unsupported(node);
                        SafeCoreHirNode pattern = owner.Child(node, 0);
                        CheckPattern(pattern);
                        int valueIndex = node.ChildIds.Count > 1 && IsType(owner.Child(node, 1)) ? 2 : 1;
                        if (valueIndex >= node.ChildIds.Count) Unsupported(node);
                        RustType? annotation = valueIndex == 2 ? ReadType(owner.Child(node, 1)) : null;
                        RustType value = Expression(owner.Child(node, valueIndex), annotation, depth + 1);
                        if (value.Equals(Never) && annotation is null)
                            Fail(node, SafeCoreGenericDiagnosticCodes.InvalidCall, "A diverging initializer requires an explicit binding type in this profile.");
                        Bind(pattern, annotation ?? value);
                        type = diverges.Contains(node.ChildIds[valueIndex]) ? Never : RustType.Unit;
                        break;
                    case N.ReturnStatement:
                    case N.ReturnExpression:
                        if (node.ChildIds.Count == 0) Require(RustType.Unit, definition.ReturnType, node);
                        else Expression(owner.Child(node, 0), definition.ReturnType, depth + 1);
                        type = Never;
                        break;
                    case N.ExpressionStatement:
                        Expression(owner.Child(node, 0),
                            node.Modifiers.HasFlag(SafeCoreHirNodeModifiers.HasSemicolon) ? null : RustType.Unit, depth + 1);
                        type = diverges.Contains(node.ChildIds[0]) ? Never : RustType.Unit;
                        break;
                    case N.NameExpression:
                        if (node.ReferencedSymbol is not null && TryGetEnumVariant(node, out _, out _))
                        {
                            type = ConstructEnumVariant(node, node, [], expected, depth);
                            break;
                        }
                        if (node.ReferencedSymbol is not null && owner.definitions.TryGetValue(Key(node.ReferencedSymbol), out Declaration? nominal) &&
                            nominal.Node.Kind == N.Struct && nominal.Node.Modifiers.HasFlag(SafeCoreHirNodeModifiers.UnitStruct))
                        {
                            type = Construct(node, nominal, [], expected, depth);
                            break;
                        }
                        if (TryFunctionItem(node, out RustType functionItem))
                        {
                            type = functionItem;
                            break;
                        }
                        if (node.ChildIds.Count != 0) Unsupported(node);
                        if (node.ReferencedSymbol is null || !locals.TryGetValue(node.ReferencedSymbol, out var local))
                            Fail(node, SafeCoreGenericDiagnosticCodes.Unsupported, "Only bound local and parameter values are supported here.");
                        type = locals[node.ReferencedSymbol!].Type;
                        if (IsSharedReceiverType(type) && !readSharedReceiver)
                            Fail(node, SafeCoreGenericDiagnosticCodes.Unsupported,
                                "A shared enum receiver may only be used as the direct scrutinee of a discriminant match.");
                        break;
                    case N.LiteralExpression:
                        if (node.Value is "true" or "false") type = RustType.Bool;
                        else if (owner.enableCoreEnums && SyntaxTree.TryDecodeStringLiteral(node.Value ?? string.Empty, out _))
                            type = RustType.Text;
                        else
                        {
                            type = owner.enableCoreEnums ? IntegerType(node, expected) : RustType.I32;
                            if (type.Equals(RustType.I32)) constants[node.Id] = Integer(node, false);
                            else unsignedConstants[node.Id] = UnsignedInteger(node, type);
                        }
                        break;
                    case N.TupleExpression:
                        if (node.ChildIds.Count == 1 && !node.Modifiers.HasFlag(SafeCoreHirNodeModifiers.HasTrailingComma))
                        {
                            type = Expression(owner.Child(node, 0), expected, depth + 1);
                            if (constants.TryGetValue(node.ChildIds[0], out int constant)) constants[node.Id] = constant;
                            if (unsignedConstants.TryGetValue(node.ChildIds[0], out ulong unsignedConstant))
                                unsignedConstants[node.Id] = unsignedConstant;
                        }
                        else
                        {
                            if (node.ChildIds.Count > 16) Unsupported(node);
                            var elements = new List<RustType>();
                            for (int index = 0; index < node.ChildIds.Count; index++)
                            {
                                RustType? target = expected?.Name == "$tuple" && expected.Arguments.Length == node.ChildIds.Count
                                    ? expected.Arguments[index] : null;
                                elements.Add(Expression(owner.Child(node, index), target, depth + 1));
                            }
                            type = Tuple([.. elements]);
                        }
                        if (node.ChildIds.Any(diverges.Contains)) type = Never;
                        break;
                    case N.IfExpression:
                        Expression(owner.Child(node, 0), RustType.Bool, depth + 1);
                        RustType then = Expression(owner.Child(node, 1), node.ChildIds.Count == 2 ? RustType.Unit : expected, depth + 1);
                        RustType other = node.ChildIds.Count == 3 ? Expression(owner.Child(node, 2), expected, depth + 1) : RustType.Unit;
                        type = then.Equals(Never) ? other : then;
                        Require(other, type, node);
                        if (diverges.Contains(node.ChildIds[0]) || node.ChildIds.Count == 3 &&
                            diverges.Contains(node.ChildIds[1]) && diverges.Contains(node.ChildIds[2])) diverges.Add(node.Id);
                        break;
                    case N.UnaryExpression:
                        type = Unary(node, expected, depth);
                        if (diverges.Contains(node.ChildIds[0])) type = Never;
                        break;
                    case N.BinaryExpression:
                        type = Binary(node, expected, depth);
                        if (diverges.Contains(node.ChildIds[0]) || node.Value is not ("&&" or "||") && diverges.Contains(node.ChildIds[1]))
                            type = Never;
                        break;
                    case N.CastExpression when owner.enableCoreEnums:
                        RustType source = Expression(owner.Child(node, 0), null, depth + 1);
                        type = owner.Type(owner.Child(node, 1), definition, depth + 1);
                        if (source.Equals(Never)) type = Never;
                        else if ((!Numeric(source) && !source.Equals(RustType.Bool)) || !Numeric(type))
                            Fail(node, "RSCORE1001", "A core-v1 cast requires a scalar integer target and an integer or boolean source.");
                        break;
                    case N.CallExpression:
                        type = Call(node, expected, depth);
                        if (node.ChildIds.Skip(1).Any(diverges.Contains)) type = Never;
                        break;
                    case N.MatchExpression:
                        type = Match(node, expected, depth);
                        break;
                    case N.TryExpression:
                        type = TryExpression(node, expected, depth);
                        break;
                    case N.StructExpression:
                        if (node.Modifiers.HasFlag(SafeCoreHirNodeModifiers.StructUpdate) || node.ReferencedSymbol is null ||
                            !owner.definitions.TryGetValue(Key(node.ReferencedSymbol), out Declaration? structure) || structure.Node.Kind != N.Struct ||
                            structure.Node.Modifiers.HasFlag(SafeCoreHirNodeModifiers.TupleStruct) || structure.Node.Modifiers.HasFlag(SafeCoreHirNodeModifiers.UnitStruct))
                            Unsupported(node);
                        type = Construct(node, owner.definitions[Key(node.ReferencedSymbol!)],
                            [.. owner.Parts(node).Where(static part => part.Kind == N.StructExpressionField)], expected, depth);
                        if (node.ChildIds.Any(diverges.Contains)) type = Never;
                        break;
                    case N.MemberExpression:
                        type = Member(node, depth);
                        if (diverges.Contains(node.ChildIds[0])) type = Never;
                        break;
                    case N.PrintExpression:
                        type = Print(node, depth);
                        break;
                    default: Unsupported(node); return null!;
                }
                if (type.Equals(Never)) diverges.Add(node.Id);
                if (expected is not null) Require(type, expected, node);
                owner.budget.Count(types.Count + (types.ContainsKey(node.Id) ? 0 : 1));
                types[node.Id] = type;
                return type;
            }

            private RustType Call(SafeCoreHirNode node, RustType? expected, int depth)
            {
                SafeCoreHirNode callee = owner.Child(node, 0);
                owner.Step(callee, depth);
                if (callee.Kind == N.QualifiedTraitMethod)
                    return TraitCall(node, callee, expected, depth);
                if (owner.enableCoreEnums && callee.Kind == N.MemberExpression)
                    return ReceiverCall(node, callee, expected, depth);
                if (callee.Kind == N.NameExpression && callee.ReferencedSymbol is not null &&
                    TryGetEnumVariant(callee, out _, out _))
                    return ConstructEnumVariant(node, callee, [.. owner.Parts(node).Skip(1)], expected, depth);
                if (callee.Kind == N.NameExpression && callee.ReferencedSymbol is not null &&
                    owner.definitions.TryGetValue(Key(callee.ReferencedSymbol), out Declaration? constructor) && constructor.Node.Kind == N.Struct &&
                    constructor.Node.Modifiers.HasFlag(SafeCoreHirNodeModifiers.TupleStruct))
                    return Construct(node, constructor, [.. owner.Parts(node).Skip(1)], expected, depth);
                if (callee.Kind != N.NameExpression || callee.ReferencedSymbol is null ||
                    !owner.definitions.TryGetValue(Key(callee.ReferencedSymbol), out Declaration? target) || target.Node.Kind != N.Function)
                {
                    if (TryCallFunctionValue(node, callee, depth, out RustType result)) return result;
                    Fail(callee, SafeCoreGenericDiagnosticCodes.InvalidCall, "Only direct calls to declared functions are supported.");
                }
                Declaration function = owner.definitions[Key(callee.ReferencedSymbol!)];
                Dictionary<string, RustType> bindings = function.Node.Modifiers.HasFlag(SafeCoreHirNodeModifiers.InherentAssociatedFunction)
                    ? BindAssociatedArguments(callee, function)
                    : BindExplicitArguments(callee, function.Parameters);
                return BindFunctionCall(node, callee, function, [.. owner.Parts(node).Skip(1)], bindings, expected, depth);
            }

            private RustType BindFunctionCall(SafeCoreHirNode node, SafeCoreHirNode callee, Declaration function,
                IReadOnlyList<SafeCoreHirNode> arguments, Dictionary<string, RustType> bindings, RustType? expected,
                int depth, RustType? receiverType = null)
            {
                if (arguments.Count != function.ParameterTypes.Length)
                    Fail(node, SafeCoreGenericDiagnosticCodes.InvalidCall, "The argument count does not match the function signature.");
                // Rigid caller parameters and callee variables have distinct qualified identities.
                if (expected is not null && !expected.Equals(Never))
                    InferAssociatedCallType(function.ReturnType, expected, bindings, node);
                for (int index = 0; index < function.ParameterTypes.Length; index++)
                {
                    RustType template = function.ParameterTypes[index];
                    RustType substituted = owner.Substitute(template, bindings);
                    bool resolved = !ContainsCalleeParameter(substituted, function.Parameters, 0);
                    SafeCoreHirNode originalArgument = arguments[index];
                    bool sharedReceiver = index == 0 && IsSharedReceiverType(template);
                    SafeCoreHirNode argumentNode = sharedReceiver && originalArgument.Kind == N.UnaryExpression && originalArgument.Value == "&"
                        ? owner.Child(originalArgument, 0) : originalArgument;
                    RustType? argumentExpected = resolved ? substituted : null;
                    if (sharedReceiver && argumentExpected is not null) argumentExpected = argumentExpected.Arguments[0];
                    RustType actual;
                    try
                    {
                        actual = index == 0 && receiverType is not null
                            ? receiverType
                            : Expression(argumentNode, argumentExpected, depth + 1);
                    }
                    catch (SourceFailure failure) when (resolved &&
                        failure.Diagnostic.Code == SafeCoreGenericDiagnosticCodes.BodyMismatch)
                    {
                        // An argument that fails against an already-bound
                        // parameter is a call-site mismatch. Preserve the
                        // generic profile's InvalidCall contract instead of
                        // leaking the expression-level BodyMismatch code.
                        Fail(argumentNode, SafeCoreGenericDiagnosticCodes.InvalidCall, failure.Diagnostic.Message);
                        throw;
                    }
                    if (sharedReceiver && !actual.Equals(Never)) actual = SharedReceiverType(actual);
                    if (argumentNode.Id != originalArgument.Id && diverges.Contains(argumentNode.Id)) diverges.Add(originalArgument.Id);
                    if (!actual.Equals(Never)) InferAssociatedCallType(template, actual, bindings, argumentNode);
                    if (resolved) Require(actual, substituted, argumentNode);
                }
                if (function.Parameters.Any(parameter => !bindings.ContainsKey(parameter)))
                    Fail(callee, SafeCoreGenericDiagnosticCodes.InvalidCall, "Type arguments cannot be inferred; supply explicit arguments or a result type.");
                if (owner.enableCoreEnums) CheckAssociatedCallArguments(function.ParameterTypes, arguments, bindings);
                var instance = new GenericFunctionInstance(Key(function.Node.DeclaredSymbol!),
                    [.. function.Parameters.Select(parameter => bindings[parameter])]);
                foreach (RustType argument in instance.Arguments) owner.WellFormed(argument, definition.Bounds, 0);
                foreach (GenericTraitObligation bound in function.Bounds)
                {
                    owner.Step(node);
                    owner.traits.Prove(new(bound.Trait, owner.Substitute(bound.Target, bindings)), definition.Bounds);
                }
                owner.budget.Count(calls.Count + 1);
                calls.Add(node.Id, instance);
                return owner.Substitute(function.ReturnType, bindings);
            }

            private RustType ConstructEnumVariant(SafeCoreHirNode node, SafeCoreHirNode symbolNode,
                IReadOnlyList<SafeCoreHirNode> values, RustType? expected, int depth)
            {
                owner.Step(node, depth);
                Declaration? enumeration = null;
                SafeCoreGenericEnumVariantDefinition? variant = null;
                if (!TryGetEnumVariant(symbolNode, out enumeration, out variant) || enumeration is null || variant is null)
                    Fail(symbolNode, SafeCoreGenericDiagnosticCodes.InvalidCall, "The enum variant is not declared in the generic profile.");
                Declaration enumDefinition = enumeration;
                SafeCoreGenericEnumVariantDefinition variantDefinition = variant;
                if (values.Count != variantDefinition.Fields.Length)
                    Fail(node, SafeCoreGenericDiagnosticCodes.InvalidCall, "The enum variant payload count does not match its declaration.");

                Dictionary<string, RustType> bindings = BindExplicitArguments(symbolNode, enumDefinition.Parameters);
                RustType template = RustType.Named(Key(enumDefinition.Node.DeclaredSymbol!),
                    [.. enumDefinition.Parameters.Select(RustType.Parameter)]);
                if (expected is not null && !expected.Equals(Never)) Infer(template, expected, bindings, node, 0);
                for (int index = 0; index < values.Count; index++)
                {
                    RustType fieldTemplate = owner.Substitute(variantDefinition.Fields[index].Type, bindings);
                    bool resolved = !ContainsCalleeParameter(fieldTemplate, enumDefinition.Parameters, 0);
                    RustType actual = Expression(values[index], resolved ? fieldTemplate : null, depth + 1);
                    if (!actual.Equals(Never)) Infer(variantDefinition.Fields[index].Type, actual, bindings, values[index], 0);
                    if (resolved) Require(actual, fieldTemplate, values[index]);
                }
                if (enumDefinition.Parameters.Any(parameter => !bindings.ContainsKey(parameter)))
                    Fail(node, SafeCoreGenericDiagnosticCodes.InvalidCall,
                        "Enum variant type arguments cannot be inferred; add an expected enum type.");
                RustType result = owner.Substitute(template, bindings);
                owner.WellFormed(result, enumDefinition.Bounds, 0);
                return result;
            }

            private RustType Match(SafeCoreHirNode node, RustType? expected, int depth)
            {
                if (node.ChildIds.Count < 2) Unsupported(node);
                RustType scrutinee = Expression(owner.Child(node, 0), null, depth + 1, readSharedReceiver: true);
                bool sharedReceiver = IsSharedReceiverType(scrutinee);
                if (sharedReceiver) scrutinee = scrutinee.Arguments[0];
                Declaration? enumeration = null;
                if (scrutinee.Kind != RustTypeKind.Named ||
                    !owner.definitions.TryGetValue(scrutinee.Name, out enumeration) ||
                    enumeration is null || enumeration.Node.Kind != N.Enum)
                    Fail(node, SafeCoreGenericDiagnosticCodes.BodyMismatch, "Only declared enum values may be matched in this profile.");
                Declaration enumDefinition = enumeration!;

                var covered = new HashSet<string>(StringComparer.Ordinal);
                RustType? result = expected;
                bool wildcard = false;
                for (int index = 1; index < node.ChildIds.Count; index++)
                {
                    SafeCoreHirNode arm = owner.Child(node, index);
                    if (arm.Kind != N.MatchArm || arm.ChildIds.Count < 2) Unsupported(arm);
                    SafeCoreHirNode pattern = owner.Child(arm, 0);
                    bool guarded = arm.ChildIds.Count == 3;
                    var saved = locals.ToArray();
                    try
                    {
                        if (pattern.Kind == N.WildcardPattern)
                        {
                            if (!guarded) wildcard = true;
                        }
                        else if (pattern.Kind == N.PathPattern)
                        {
                            if (sharedReceiver && owner.Parts(pattern).Any(static payload => payload.Kind != N.WildcardPattern))
                                Fail(pattern, SafeCoreGenericDiagnosticCodes.Unsupported,
                                    "A discriminant match on a shared receiver cannot bind or move its payload.");
                            string variantName = BindEnumPattern(pattern, scrutinee, depth + 1);
                            if (!guarded) covered.Add(variantName);
                        }
                        else Unsupported(pattern);

                        if (guarded)
                        {
                            Require(Expression(owner.Child(arm, 1), RustType.Bool, depth + 1), RustType.Bool, owner.Child(arm, 1));
                        }
                        int bodyIndex = guarded ? 2 : 1;
                        RustType armType = Expression(owner.Child(arm, bodyIndex), result, depth + 1);
                        if (result is null) result = armType;
                        else Require(armType, result, owner.Child(arm, bodyIndex));
                    }
                    finally
                    {
                        locals.Clear();
                        foreach ((SafeCoreSymbol symbol, (RustType Type, bool Mutable) binding) in saved)
                            locals.Add(symbol, binding);
                    }
                }

                if (!wildcard && enumDefinition.VariantDefinitions.Any(variant => !covered.Contains(variant.Name)))
                    Fail(node, SafeCoreGenericDiagnosticCodes.BodyMismatch, "Enum match must cover every declared variant or use a wildcard.");
                return result ?? RustType.Unit;
            }

            private string BindEnumPattern(SafeCoreHirNode pattern, RustType scrutinee, int depth)
            {
                Declaration? enumeration = null;
                SafeCoreGenericEnumVariantDefinition? variant = null;
                if (pattern.ReferencedSymbol is null ||
                    !TryGetEnumVariant(pattern, out enumeration, out variant) || enumeration is null || variant is null ||
                    scrutinee.Name != Key(enumeration.Node.DeclaredSymbol!))
                    Fail(pattern, SafeCoreGenericDiagnosticCodes.BodyMismatch, "The enum pattern does not match the scrutinee type.");
                Declaration enumDefinition = enumeration;
                SafeCoreGenericEnumVariantDefinition variantDefinition = variant;
                if (pattern.ChildIds.Count != variantDefinition.Fields.Length)
                    Fail(pattern, SafeCoreGenericDiagnosticCodes.BodyMismatch, "The enum pattern payload count does not match its variant.");
                var bindings = owner.BindArguments(enumDefinition.Parameters, scrutinee.Arguments);
                for (int index = 0; index < variantDefinition.Fields.Length; index++)
                {
                    RustType fieldType = owner.Substitute(variantDefinition.Fields[index].Type, bindings);
                    SafeCoreHirNode child = owner.Child(pattern, index);
                    if (child.Kind is not (N.IdentifierPattern or N.WildcardPattern)) Unsupported(child);
                    Bind(child, fieldType);
                }
                return variantDefinition.Name;
            }

            private bool TryGetEnumVariant(SafeCoreHirNode node, out Declaration? enumeration,
                out SafeCoreGenericEnumVariantDefinition? variant)
            {
                enumeration = null;
                variant = null;
                SafeCoreSymbol? symbol = node.ReferencedSymbol;
                if (symbol is null || symbol.Kind != SafeCoreSymbolKind.EnumVariant) return false;
                string ownerId = symbol.ScopePath;
                if (!owner.definitions.TryGetValue(ownerId, out Declaration? candidate) || candidate.Node.Kind != N.Enum)
                {
                    string qualified = Key(symbol);
                    int separator = qualified.LastIndexOf("::", StringComparison.Ordinal);
                    if (separator <= 0 || !owner.definitions.TryGetValue(qualified[..separator], out candidate) || candidate.Node.Kind != N.Enum)
                        return false;
                }
                string name = symbol.Name;
                SafeCoreGenericEnumVariantDefinition? found = candidate.VariantDefinitions.FirstOrDefault(item => item.Name == name);
                if (found is null) return false;
                enumeration = candidate;
                variant = found;
                return true;
            }

            private void Infer(RustType template, RustType actual, Dictionary<string, RustType> bindings, SafeCoreHirNode node, int depth)
            {
                owner.Step(node, depth);
                if (!GenericTypes.Match(template, actual, bindings, owner.budget, depth))
                    Fail(node, SafeCoreGenericDiagnosticCodes.InvalidCall, $"Call argument type '{actual}' does not match '{template}'.");
            }

            private Dictionary<string, RustType> BindExplicitArguments(SafeCoreHirNode path, ImmutableArray<string> parameters)
            {
                var bindings = new Dictionary<string, RustType>(StringComparer.Ordinal);
                var explicitTypes = new List<RustType>();
                foreach (SafeCoreHirNode segment in owner.Parts(path))
                {
                    foreach (SafeCoreHirNode argument in owner.Parts(segment)) explicitTypes.Add(ReadType(argument));
                }
                if (explicitTypes.Count == 0) return bindings;
                if (explicitTypes.Count != parameters.Length)
                    Fail(path, SafeCoreGenericDiagnosticCodes.InvalidCall, "Incorrect number of explicit type arguments.");
                for (int index = 0; index < explicitTypes.Count; index++) bindings.Add(parameters[index], explicitTypes[index]);
                return bindings;
            }

            private bool ContainsCalleeParameter(RustType type, ImmutableArray<string> parameters, int depth)
            {
                owner.budget.Step(depth);
                return type.Kind == RustTypeKind.Parameter && parameters.Contains(type.Name) ||
                    type.Arguments.Any(argument => ContainsCalleeParameter(argument, parameters, depth + 1));
            }

            private RustType ReadType(SafeCoreHirNode node)
            {
                RustType type = owner.Type(node, definition, 0);
                owner.Step(node);
                owner.WellFormed(type, definition.Bounds, 0);
                return type;
            }

            private void Bind(SafeCoreHirNode pattern, RustType type)
            {
                owner.Step(pattern);
                CheckPattern(pattern);
                types[pattern.Id] = type;
                if (pattern.Kind == N.IdentifierPattern)
                {
                    owner.budget.Count(locals.Count + 1);
                    locals.Add(pattern.DeclaredSymbol!, (type, pattern.Modifiers.HasFlag(SafeCoreHirNodeModifiers.Mutable)));
                }
            }

            private RustType Unary(SafeCoreHirNode node, RustType? expected, int depth)
            {
                if (node.Value == "-" && owner.Child(node, 0).Kind == N.LiteralExpression && owner.Child(node, 0).Value is not ("true" or "false"))
                {
                    constants[node.Id] = Integer(owner.Child(node, 0), true);
                    types[node.ChildIds[0]] = RustType.I32;
                    return RustType.I32;
                }
                if (node.Value is not ("-" or "!")) Unsupported(node);
                RustType type = Expression(owner.Child(node, 0), node.Value == "!" && owner.enableCoreEnums ? expected : null, depth + 1);
                if (node.Value == "-") Require(type, RustType.I32, node);
                else if (!Scalar(type)) Fail(node, SafeCoreGenericDiagnosticCodes.BodyMismatch, "The ! operator requires bool or integer.");
                if (constants.TryGetValue(node.ChildIds[0], out int value))
                {
                    if (node.Value == "-" && value == int.MinValue)
                        Fail(node, OverflowDiagnostic, "Constant negation overflows i32.");
                    constants[node.Id] = node.Value == "-" ? -value : ~value;
                }
                if (node.Value == "!" && unsignedConstants.TryGetValue(node.ChildIds[0], out ulong unsigned))
                    unsignedConstants[node.Id] = ~unsigned & UnsignedMaximum(type);
                return type;
            }

            private RustType Binary(SafeCoreHirNode node, RustType? expected, int depth)
            {
                SafeCoreHirNode left = owner.Child(node, 0);
                SafeCoreHirNode right = owner.Child(node, 1);
                if (node.Value == "=")
                {
                    if (left.Kind != N.NameExpression || left.ReferencedSymbol is null ||
                        !locals.TryGetValue(left.ReferencedSymbol, out var local) || !local.Mutable)
                        Fail(left, SafeCoreGenericDiagnosticCodes.BodyMismatch, "Assignment requires a mutable local or parameter.");
                    if (left.ChildIds.Count != 0) Unsupported(left);
                    RustType target = locals[left.ReferencedSymbol!].Type;
                    types[left.Id] = target;
                    Expression(right, target, depth + 1);
                    return RustType.Unit;
                }
                bool arithmetic = node.Value is "+" or "-" or "*" ||
                    owner.enableCoreEnums && node.Value is "/" or "%";
                bool bitwise = owner.enableCoreEnums && node.Value is "&" or "|" or "^";
                if (!arithmetic && !bitwise &&
                    node.Value is not ("==" or "!=" or "<" or "<=" or ">" or ">=" or "&&" or "||")) Unsupported(node);
                RustType? hint = owner.enableCoreEnums && (arithmetic || bitwise) && expected is not null &&
                    (Numeric(expected) || bitwise && expected.Equals(RustType.Bool)) ? expected : null;
                RustType lhs;
                RustType rhs;
                if (owner.enableCoreEnums && IsUnsuffixedInteger(left) && !IsUnsuffixedInteger(right))
                {
                    rhs = Expression(right, hint, depth + 1);
                    lhs = Expression(left, hint ?? rhs, depth + 1);
                }
                else
                {
                    lhs = Expression(left, hint, depth + 1);
                    rhs = Expression(right, owner.enableCoreEnums && !lhs.Equals(Never) ? hint ?? lhs : hint, depth + 1);
                }
                if (node.Value is "&&" or "||")
                {
                    Require(lhs, RustType.Bool, left); Require(rhs, RustType.Bool, right);
                }
                else if (node.Value is "==" or "!=")
                {
                    if (!Scalar(lhs) || !Scalar(rhs))
                        Fail(node, SafeCoreGenericDiagnosticCodes.BodyMismatch, "Equality on this type requires unsupported trait operations.");
                    Require(lhs, rhs.Equals(Never) ? lhs : rhs, node);
                }
                else if (owner.enableCoreEnums)
                {
                    RustType operand = lhs.Equals(Never) ? rhs : lhs;
                    bool valid = operand.Equals(Never) || Numeric(operand) ||
                        (bitwise || !arithmetic) && operand.Equals(RustType.Bool);
                    if (!valid)
                        Fail(node, "RSCORE1005", "The operator requires compatible scalar operands.");
                    Require(lhs, operand, left);
                    Require(rhs, operand, right);
                }
                else { Require(lhs, RustType.I32, left); Require(rhs, RustType.I32, right); }
                if (node.Value is "+" or "-" or "*" && constants.TryGetValue(left.Id, out int a) && constants.TryGetValue(right.Id, out int b))
                {
                    long result = node.Value switch { "+" => (long)a + b, "-" => (long)a - b, _ => (long)a * b };
                    if (result is < int.MinValue or > int.MaxValue) Fail(node, OverflowDiagnostic, "Constant arithmetic overflows i32.");
                    constants[node.Id] = (int)result;
                }
                if (node.Value is "+" or "-" or "*" && unsignedConstants.TryGetValue(left.Id, out ulong first) &&
                    unsignedConstants.TryGetValue(right.Id, out ulong second))
                    unsignedConstants[node.Id] = FoldUnsigned(node, lhs, first, second);
                return arithmetic || bitwise ? lhs.Equals(Never) ? rhs : lhs : RustType.Bool;
            }

            private RustType Print(SafeCoreHirNode node, int depth)
            {
                bool returnsText = node.Value == "format";
                if (returnsText && !owner.enableCoreEnums) Unsupported(node);
                if (node.ChildIds.Count is < 1 or > 2)
                {
                    if (owner.enableCoreEnums)
                        Fail(node, "RSCORE1004", "Core-v1 format expressions allow one literal and at most one value.");
                    Unsupported(node);
                }
                SafeCoreHirNode format = owner.Child(node, 0);
                string text = string.Empty;
                if (format.Kind != N.LiteralExpression || format.Value is null ||
                    !SyntaxTree.TryDecodeStringLiteral(format.Value, out text))
                {
                    if (owner.enableCoreEnums)
                        Fail(format, "RSCORE1004", "Core-v1 format strings must be regular string literals.");
                    Unsupported(format);
                }
                if (node.ChildIds.Count == 1)
                {
                    if (text.Contains('{', StringComparison.Ordinal) || text.Contains('}', StringComparison.Ordinal))
                    {
                        if (owner.enableCoreEnums) Fail(format, "RSCORE1004", "A literal-only format expression cannot contain format fields.");
                        Unsupported(format);
                    }

                    if (returnsText) CheckFormatLiteralBudget(format, text);
                }
                else
                {
                    string trait;
                    if (text == "{}") trait = ResolveFormattingTrait("Display", format);
                    else if (text == "{:?}") trait = ResolveFormattingTrait("Debug", format);
                    else
                    {
                        if (owner.enableCoreEnums) Fail(format, "RSCORE1004", "Core-v1 format expressions support exactly one {} or {:?} field.");
                        Unsupported(format);
                        return RustType.Unit;
                    }
                    SafeCoreHirNode argument = owner.Child(node, 1);
                    RustType value = Expression(argument, null, depth + 1);
                    bool displayText = owner.enableCoreEnums && text == "{}" &&
                        value.Kind is RustTypeKind.Text or RustTypeKind.OwnedText;
                    if (displayText && returnsText && argument.Kind == N.LiteralExpression &&
                        SyntaxTree.TryDecodeStringLiteral(argument.Value!, out string literal))
                        CheckFormatLiteralBudget(argument, literal);
                    if (!displayText)
                    {
                        if (owner.enableCoreEnums && !Scalar(value) && value.Kind != RustTypeKind.Parameter)
                            Fail(argument, "RSCORE1003", "Core-v1 formatting requires a supported scalar or a display string.");
                        RequireFormattingTrait(value, trait);
                    }
                    if (diverges.Contains(node.ChildIds[1])) return Never;
                }
                return returnsText ? RustType.OwnedText : RustType.Unit;
            }

            private static void CheckFormatLiteralBudget(SafeCoreHirNode node, string text)
            {
                if (Encoding.UTF8.GetByteCount(text) > CoreFormattingMaximumUtf8Bytes)
                    Fail(node, "RSCORE0001", "Formatted output exceeds the core-v1 UTF-8 byte budget.");
            }

            private string ResolveFormattingTrait(string shortName, SafeCoreHirNode format)
            {
                owner.Step(format);
                string suffix = "::" + shortName;
                string? declared = owner.declarations.Keys
                    .Where(key => string.Equals(key, shortName, StringComparison.Ordinal) || key.EndsWith(suffix, StringComparison.Ordinal))
                    .OrderBy(key => key, StringComparer.Ordinal)
                    .FirstOrDefault();
                if (declared is not null) return declared;

                // Keep the diagnostic deterministic when a caller uses the
                // built-in spelling without declaring the corresponding trait.
                // The subsequent proof reports the missing implementation while
                // preserving the source-level formatting boundary.
                return "core::fmt::" + shortName;
            }

            private void RequireFormattingTrait(RustType value, string trait)
            {
                if (value.Equals(Never) || Scalar(value)) return;
                owner.traits.Prove(new GenericTraitObligation(trait, value), definition.Bounds);
            }

            private string OverflowDiagnostic => owner.enableCoreEnums ? "RSCORE1002" : SafeCoreGenericDiagnosticCodes.BodyMismatch;

            private int Integer(SafeCoreHirNode node, bool negative)
            {
                string text = node.Value ?? string.Empty;
                if (text.Length > 128) Unsupported(node);
                if (text.EndsWith("i32", StringComparison.Ordinal)) text = text[..^3];
                text = text.Replace("_", string.Empty, StringComparison.Ordinal);
                int radix = 10;
                if (text.StartsWith("0x", StringComparison.Ordinal)) { radix = 16; text = text[2..]; }
                else if (text.StartsWith("0o", StringComparison.Ordinal)) { radix = 8; text = text[2..]; }
                else if (text.StartsWith("0b", StringComparison.Ordinal)) { radix = 2; text = text[2..]; }
                if (text.Length == 0) Unsupported(node);
                long value = 0;
                foreach (char character in text)
                {
                    owner.Step(node);
                    int digit = character is >= '0' and <= '9' ? character - '0' : character is >= 'a' and <= 'f' ? character - 'a' + 10 :
                        character is >= 'A' and <= 'F' ? character - 'A' + 10 : -1;
                    if (digit < 0 || digit >= radix) Unsupported(node);
                    value = value * radix + digit;
                    if (value > (negative ? 2147483648L : int.MaxValue))
                        Fail(node, OverflowDiagnostic, "Integer literal is outside i32 range.");
                }
                return (int)(negative ? -value : value);
            }

            private static void Require(RustType actual, RustType expected, SafeCoreHirNode node)
            {
                if (!actual.Equals(Never) && !actual.Equals(expected))
                    Fail(node, SafeCoreGenericDiagnosticCodes.BodyMismatch, $"Expected '{expected}', found '{actual}'.");
            }
            private static bool Scalar(RustType type) => Numeric(type) || type.Equals(RustType.Bool) || type.Equals(Never);

            private static bool Numeric(RustType type) =>
                type.Kind is RustTypeKind.I32 or RustTypeKind.U32 or RustTypeKind.U64 or RustTypeKind.Usize;

            private static bool IsUnsuffixedInteger(SafeCoreHirNode node) =>
                node.Kind == N.LiteralExpression && node.Value is { Length: > 0 } value &&
                char.IsAsciiDigit(value[0]) && IntegerSuffix(value) is null;

            private static RustType IntegerType(SafeCoreHirNode node, RustType? expected) =>
                IntegerSuffix(node.Value ?? string.Empty) ??
                (expected is not null && Numeric(expected) ? expected : RustType.I32);

            private static RustType? IntegerSuffix(string text) =>
                text.EndsWith("usize", StringComparison.Ordinal) ? RustType.Usize :
                text.EndsWith("u64", StringComparison.Ordinal) ? RustType.U64 :
                text.EndsWith("u32", StringComparison.Ordinal) ? RustType.U32 :
                text.EndsWith("i32", StringComparison.Ordinal) ? RustType.I32 : null;

            private static ulong UnsignedInteger(SafeCoreHirNode node, RustType type)
            {
                string text = node.Value ?? string.Empty;
                if (text.Length is 0 or > 128) Unsupported(node);
                if (IntegerSuffix(text) is not null) text = text[..^type.Name.Length];
                text = text.Replace("_", string.Empty, StringComparison.Ordinal);
                int radix = 10;
                if (text.StartsWith("0x", StringComparison.Ordinal)) { radix = 16; text = text[2..]; }
                else if (text.StartsWith("0o", StringComparison.Ordinal)) { radix = 8; text = text[2..]; }
                else if (text.StartsWith("0b", StringComparison.Ordinal)) { radix = 2; text = text[2..]; }
                try
                {
                    ulong value = Convert.ToUInt64(text, radix);
                    if (value > UnsignedMaximum(type))
                        Fail(node, "RSCORE1002", $"Integer literal is outside {type} range.");
                    return value;
                }
                catch (OverflowException)
                {
                    Fail(node, "RSCORE1002", $"Integer literal is outside {type} range.");
                    return 0;
                }
                catch (FormatException) { Unsupported(node); return 0; }
            }

            private static ulong UnsignedMaximum(RustType type) => type.Equals(RustType.U32) ? uint.MaxValue : ulong.MaxValue;

            private static ulong FoldUnsigned(SafeCoreHirNode node, RustType type, ulong left, ulong right)
            {
                try
                {
                    ulong result = node.Value switch
                    {
                        "+" => checked(left + right),
                        "-" => checked(left - right),
                        _ => checked(left * right),
                    };
                    if (result > UnsignedMaximum(type))
                        Fail(node, "RSCORE1002", $"Constant arithmetic overflows {type}.");
                    return result;
                }
                catch (OverflowException)
                {
                    Fail(node, "RSCORE1002", $"Constant arithmetic overflows {type}.");
                    return 0;
                }
            }
            private static bool Statement(SafeCoreHirNode node) => node.Kind is N.LetStatement or N.ReturnStatement or N.ExpressionStatement or N.Attribute;
        }
    }
}
