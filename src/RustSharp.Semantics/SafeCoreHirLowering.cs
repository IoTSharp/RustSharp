using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using RustSharp.Syntax;

namespace RustSharp.Semantics;

/// <summary>
/// Lowers the bounded safe-core syntax model into a flat, name-bound HIR arena.
/// Used by the opt-in safe-core compilation profile.
/// </summary>
public static class SafeCoreHirLowering
{
    private const int AbsoluteMaximumNodes = 500_000;
    private const int AbsoluteMaximumNestingDepth = 512;
    private const int AbsoluteMaximumOperations = 4_000_000;
    private const int AbsoluteMaximumDiagnostics = 1024;
    private const int AbsoluteMaximumDiagnosticMessageLength = 4096;

    public static SafeCoreHirResult Lower(
        SafeCoreSyntaxResult syntax,
        SafeCoreHirLoweringOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(syntax);
        SafeCoreHirLoweringOptions normalized = NormalizeOptions(options);
        normalized.CancellationToken.ThrowIfCancellationRequested();
        long startedAt = Stopwatch.GetTimestamp();
        if (!syntax.IsSuccessful || syntax.Root is null)
        {
            return RejectInvalidSyntax(syntax, normalized);
        }

        using var resolutionCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            normalized.CancellationToken, normalized.NameResolution.CancellationToken);
        SafeCoreNameResolutionResult resolution = SafeCoreNameResolution.Resolve(syntax,
            normalized.NameResolution with
            {
                Timeout = normalized.NameResolution.Timeout > TimeSpan.Zero &&
                    normalized.NameResolution.Timeout < normalized.Timeout
                    ? normalized.NameResolution.Timeout : normalized.Timeout,
                CancellationToken = resolutionCancellation.Token,
            });
        if (!resolution.IsSuccessful)
        {
            return RejectInvalidResolution(syntax, resolution, normalized);
        }

        normalized.CancellationToken.ThrowIfCancellationRequested();
        TimeSpan remaining = normalized.Timeout - Stopwatch.GetElapsedTime(startedAt);
        if (remaining <= TimeSpan.Zero)
            return RejectedResult(syntax.SourcePath, resolution,
                [new Diagnostic(SafeCoreHirDiagnosticCodes.LimitReached,
                    "HIR lowering exceeded its time budget.", syntax.Root.Span)], isTruncated: true, normalized);
        return new Lowerer(syntax.SourcePath, resolution, normalized with { Timeout = remaining }).Run(syntax.Root);
    }

    private static SafeCoreHirLoweringOptions NormalizeOptions(SafeCoreHirLoweringOptions? options)
    {
        options ??= new SafeCoreHirLoweringOptions();
        if (options.Timeout <= TimeSpan.Zero || options.Timeout > TimeSpan.FromMinutes(1))
            throw new ArgumentOutOfRangeException(nameof(options), "HIR timeout must be positive and at most one minute.");
        return options with
        {
            MaximumNodes = Math.Clamp(options.MaximumNodes, 1, AbsoluteMaximumNodes),
            MaximumNestingDepth = Math.Clamp(
                options.MaximumNestingDepth,
                1,
                AbsoluteMaximumNestingDepth),
            MaximumOperations = Math.Clamp(
                options.MaximumOperations,
                1,
                AbsoluteMaximumOperations),
            MaximumDiagnostics = Math.Clamp(
                options.MaximumDiagnostics,
                1,
                AbsoluteMaximumDiagnostics),
            MaximumDiagnosticMessageLength = Math.Clamp(
                options.MaximumDiagnosticMessageLength,
                1,
                AbsoluteMaximumDiagnosticMessageLength),
            NameResolution = options.NameResolution ?? new SafeCoreNameResolutionOptions(),
        };
    }

    private static SafeCoreHirResult RejectInvalidSyntax(
        SafeCoreSyntaxResult syntax,
        SafeCoreHirLoweringOptions options)
    {
        IReadOnlyList<Diagnostic> diagnostics = syntax.Diagnostics.Count == 0
            ? [new Diagnostic(
                SafeCoreHirDiagnosticCodes.InvalidInput,
                "HIR lowering requires a successful safe-core syntax result.",
                new TextSpan(0, 0))]
            : syntax.Diagnostics;
        return RejectedResult(
            syntax.SourcePath,
            nameResolution: null,
            diagnostics,
            syntax.IsTruncated,
            options);
    }

    private static SafeCoreHirResult RejectInvalidResolution(
        SafeCoreSyntaxResult syntax,
        SafeCoreNameResolutionResult resolution,
        SafeCoreHirLoweringOptions options)
    {
        IReadOnlyList<Diagnostic> diagnostics = resolution.Diagnostics.Count == 0
            ? [new Diagnostic(
                SafeCoreHirDiagnosticCodes.InvalidInput,
                "HIR lowering requires successful safe-core name resolution.",
                syntax.Root?.Span ?? new TextSpan(0, 0))]
            : resolution.Diagnostics;
        return RejectedResult(
            syntax.SourcePath,
            resolution,
            diagnostics,
            resolution.IsTruncated,
            options);
    }

    private static SafeCoreHirResult RejectedResult(
        string sourcePath,
        SafeCoreNameResolutionResult? nameResolution,
        IReadOnlyList<Diagnostic> inputDiagnostics,
        bool isTruncated,
        SafeCoreHirLoweringOptions options)
    {
        var diagnostics = new List<Diagnostic>(
            Math.Min(inputDiagnostics.Count, options.MaximumDiagnostics));
        int retained = Math.Min(inputDiagnostics.Count, options.MaximumDiagnostics);
        for (var index = 0; index < retained; index++)
        {
            Diagnostic diagnostic = inputDiagnostics[index];
            diagnostics.Add(diagnostic with
            {
                Message = LimitText(diagnostic.Message, options.MaximumDiagnosticMessageLength),
            });
        }

        bool diagnosticsTruncated = inputDiagnostics.Count > retained;
        if (diagnosticsTruncated && diagnostics.Count != 0)
        {
            diagnostics[^1] = new Diagnostic(
                SafeCoreHirDiagnosticCodes.LimitReached,
                LimitText(
                    "HIR lowering stopped after reaching the configured diagnostic limit.",
                    options.MaximumDiagnosticMessageLength),
                diagnostics[^1].Span);
        }

        return new SafeCoreHirResult(
            sourcePath ?? string.Empty,
            null,
            Array.Empty<SafeCoreHirNode>(),
            nameResolution,
            diagnostics,
            isTruncated || diagnosticsTruncated);
    }

    private static string LimitText(string value, int maximumLength) =>
        value.Length <= maximumLength ? value : value[..maximumLength];

    private sealed class Lowerer
    {
        private static readonly HashSet<string> PrimitiveTypeNames = new(StringComparer.Ordinal)
        {
            "bool", "char", "str",
            "i8", "i16", "i32", "i64", "i128", "isize",
            "u8", "u16", "u32", "u64", "u128", "usize",
            "f32", "f64",
        };

        private readonly string _sourcePath;
        private readonly SafeCoreNameResolutionResult _resolution;
        private readonly SafeCoreHirLoweringOptions _options;
        private SafeCoreSymbol? _traitSlotOwner;
        private readonly long _startedAt = Stopwatch.GetTimestamp();
        private readonly List<NodeBuilder> _nodes = [];
        private readonly List<Diagnostic> _diagnostics = [];
        private readonly Dictionary<DeclarationKey, List<SafeCoreSymbol>> _declarations = [];
        private readonly Dictionary<ReferenceKey, List<SafeCorePathResolution>> _references = [];
        private int _operations;
        private int _depth;
        private bool _truncated;
        private bool _limitReported;

        public Lowerer(
            string sourcePath,
            SafeCoreNameResolutionResult resolution,
            SafeCoreHirLoweringOptions options)
        {
            _sourcePath = sourcePath ?? string.Empty;
            _resolution = resolution;
            _options = options;
        }

        public SafeCoreHirResult Run(SafeCoreCompilationUnitSyntax root)
        {
            BuildIndexes(root.Span);
            int rootId = _truncated ? -1 : LowerCompilationUnit(root);
            var nodes = new List<SafeCoreHirNode>(_nodes.Count);
            for (var index = 0; index < _nodes.Count; index++)
            {
                NodeBuilder node = _nodes[index];
                nodes.Add(new SafeCoreHirNode(
                    node.Id,
                    node.Kind,
                    node.Span,
                    node.Name,
                    node.Value,
                    node.Flags,
                    node.DeclaredSymbol,
                    node.ReferencedSymbol,
                    node.ChildIds));
            }

            SafeCoreHirNode? publicRoot = rootId >= 0 && rootId < nodes.Count
                ? nodes[rootId]
                : null;
            return new SafeCoreHirResult(
                _sourcePath,
                publicRoot,
                nodes,
                _resolution,
                _diagnostics,
                _truncated);
        }

        private void BuildIndexes(TextSpan span)
        {
            for (var index = 0; index < _resolution.Symbols.Count; index++)
            {
                SafeCoreSymbol symbol = _resolution.Symbols[index];
                if (!Step(span))
                {
                    return;
                }

                var key = new DeclarationKey(symbol.Span, symbol.Kind);
                if (!_declarations.TryGetValue(key, out List<SafeCoreSymbol>? candidates))
                {
                    candidates = [];
                    _declarations.Add(key, candidates);
                }

                candidates.Add(symbol);
            }

            for (var index = 0; index < _resolution.Resolutions.Count; index++)
            {
                SafeCorePathResolution resolution = _resolution.Resolutions[index];
                if (!Step(span))
                {
                    return;
                }

                var key = new ReferenceKey(resolution.Span, resolution.Path);
                if (!_references.TryGetValue(key, out List<SafeCorePathResolution>? candidates))
                {
                    candidates = [];
                    _references.Add(key, candidates);
                }

                candidates.Add(resolution);
            }
        }

        private int LowerCompilationUnit(SafeCoreCompilationUnitSyntax syntax)
        {
            if (!TryCreateNode(SafeCoreHirNodeKind.CompilationUnit, syntax.Span, out NodeBuilder? node))
            {
                return -1;
            }

            try
            {
                LowerAttributes(syntax.Attributes, node);
                for (var index = 0; index < syntax.Items.Count && !_truncated; index++)
                {
                    AddChild(node, LowerItem(syntax.Items[index]));
                }

                return node.Id;
            }
            finally
            {
                Exit();
            }
        }

        private int LowerItem(SafeCoreItemSyntax syntax) => syntax switch
        {
            SafeCoreModuleSyntax module => LowerModule(module),
            SafeCoreUseSyntax use => LowerUse(use),
            SafeCoreFunctionSyntax function => LowerFunction(function),
            SafeCoreTraitSyntax trait => LowerTrait(trait),
            SafeCoreImplSyntax implementation => LowerImplementation(implementation),
            SafeCoreStructSyntax structure => LowerStruct(structure),
            SafeCoreEnumSyntax enumeration => LowerEnum(enumeration),
            SafeCoreTypeAliasSyntax alias => LowerTypeAlias(alias),
            SafeCoreConstSyntax constant => LowerConst(constant),
            _ => Unsupported(syntax.Span, "item"),
        };

        private int LowerModule(SafeCoreModuleSyntax syntax)
        {
            if (!TryCreateNode(
                    SafeCoreHirNodeKind.Module,
                    syntax.Span,
                    out NodeBuilder? node,
                    syntax.Name,
                    flags: VisibilityFlag(syntax.IsPublic),
                    declaredSymbol: FindDeclaration(
                        syntax.Span,
                        SafeCoreSymbolKind.Module,
                        syntax.Name)))
            {
                return -1;
            }

            try
            {
                LowerAttributes(syntax.Attributes, node);
                LowerAttributes(syntax.InnerAttributes, node);
                for (var index = 0; index < syntax.Items.Count && !_truncated; index++)
                {
                    AddChild(node, LowerItem(syntax.Items[index]));
                }

                return node.Id;
            }
            finally
            {
                Exit();
            }
        }

        private int LowerUse(SafeCoreUseSyntax syntax)
        {
            if (syntax.Tree is { Kind: SafeCoreUseTreeKind.Group or SafeCoreUseTreeKind.Glob } ||
                _declarations.TryGetValue(new(syntax.Span, SafeCoreSymbolKind.Import), out var bindings) && bindings.Count > 1)
            {
                if (!TryCreateNode(SafeCoreHirNodeKind.ImportGroup, syntax.Span, out NodeBuilder? group,
                    flags: VisibilityFlag(syntax.IsPublic))) return -1;
                try
                {
                    LowerAttributes(syntax.Attributes, group);
                    foreach (SafeCoreSymbol symbol in _resolution.Symbols)
                    {
                        if (!Step(syntax.Span)) return -1;
                        if (symbol.Kind == SafeCoreSymbolKind.Import && symbol.Span.Start >= syntax.Span.Start &&
                            symbol.Span.End <= syntax.Span.End)
                            AddChild(group, LowerImportSymbol(symbol));
                    }
                    return group.Id;
                }
                finally { Exit(); }
            }

            string declaredName = syntax.Alias ?? GetLastPathSegment(syntax.Path);
            if (!TryCreateNode(
                    SafeCoreHirNodeKind.Import,
                    syntax.Span,
                    out NodeBuilder? node,
                    declaredName,
                    syntax.Path,
                    VisibilityFlag(syntax.IsPublic),
                    FindDeclaration(syntax.Span, SafeCoreSymbolKind.Import, declaredName)))
            {
                return -1;
            }

            try
            {
                LowerAttributes(syntax.Attributes, node);
                return node.Id;
            }
            finally
            {
                Exit();
            }
        }

        private int LowerImportSymbol(SafeCoreSymbol symbol)
        {
            if (!TryCreateNode(SafeCoreHirNodeKind.Import, symbol.Span, out NodeBuilder? node,
                symbol.Name, symbol.TargetPath, VisibilityFlag(symbol.IsPublic), symbol)) return -1;
            try { return node.Id; }
            finally { Exit(); }
        }

        private int LowerFunction(SafeCoreFunctionSyntax syntax, bool inherent = false, SafeCoreReceiverSyntax? receiver = null)
        {
            SafeCoreHirNodeModifiers functionFlags = VisibilityFlag(syntax.IsPublic);
            if (inherent) functionFlags |= SafeCoreHirNodeModifiers.InherentAssociatedFunction;
            if (receiver is not null) functionFlags |= receiver.IsByReference
                ? SafeCoreHirNodeModifiers.InherentSharedReceiver : SafeCoreHirNodeModifiers.InherentValueReceiver;
            if (syntax.IsConst)
            {
                functionFlags |= SafeCoreHirNodeModifiers.ConstFunction;
            }

            if (!TryCreateNode(
                    SafeCoreHirNodeKind.Function,
                    syntax.Span,
                    out NodeBuilder? node,
                    syntax.Name,
                    flags: functionFlags,
                    declaredSymbol: FindDeclaration(
                        syntax.Span,
                        SafeCoreSymbolKind.Function,
                        syntax.Name)))
            {
                return -1;
            }

            try
            {
                LowerAttributes(syntax.Attributes, node);
                LowerGenericParameters(syntax.GenericParameters, node, inherent ? node.DeclaredSymbol?.QualifiedName : null);
                LowerWhereBounds(syntax.WhereClause, node);
                for (var index = 0; index < syntax.Parameters.Count && !_truncated; index++)
                {
                    AddChild(node, LowerParameter(syntax.Parameters[index]));
                }

                if (syntax.ReturnType is not null)
                {
                    AddChild(node, LowerType(syntax.ReturnType, requireBinding: true));
                }

                AddChild(node, LowerBlock(syntax.Body));
                return node.Id;
            }
            finally
            {
                Exit();
            }
        }

        private int LowerTrait(SafeCoreTraitSyntax syntax)
        {
            if (!TryCreateNode(SafeCoreHirNodeKind.Trait, syntax.Span, out NodeBuilder? node,
                syntax.Name, flags: VisibilityFlag(syntax.IsPublic),
                declaredSymbol: FindDeclaration(syntax.Span, SafeCoreSymbolKind.Trait, syntax.Name))) return -1;
            try
            {
                LowerAttributes(syntax.Attributes, node);
                LowerAttributes(syntax.InnerAttributes, node);
                foreach (SafeCoreTypeBoundSyntax bound in syntax.Bounds)
                {
                    if (!Step(bound.Span)) return node.Id;
                    AddChild(node, LowerTraitBound(null, ((SafeCoreTraitBoundSyntax)bound).Type, bound.Span));
                }
                foreach (SafeCoreAssociatedFunctionSyntax method in syntax.Items.OfType<SafeCoreAssociatedFunctionSyntax>())
                    AddChild(node, LowerTraitMethod(method, node.DeclaredSymbol!));
                foreach (SafeCoreAssociatedTypeSyntax associatedType in syntax.Items.OfType<SafeCoreAssociatedTypeSyntax>())
                    AddChild(node, LowerAssociatedType(associatedType));
                return node.Id;
            }
            finally { Exit(); }
        }

        private int LowerTraitMethod(SafeCoreAssociatedFunctionSyntax syntax, SafeCoreSymbol trait)
        {
            if (!TryCreateNode(SafeCoreHirNodeKind.TraitMethod, syntax.Span, out NodeBuilder? node,
                CanonicalGenericField(syntax.Name), declaredSymbol: FindDeclaration(syntax.Span, SafeCoreSymbolKind.Function, syntax.Name)))
                return -1;
            _traitSlotOwner = trait;
            try
            {
                foreach (SafeCoreParameterSyntax parameter in syntax.Parameters)
                {
                    if (!Step(parameter.Span)) return node.Id;
                    AddChild(node, LowerType(parameter.Type, requireBinding: true));
                }
                AddChild(node, syntax.ReturnType is null
                    ? LowerLeaf(SafeCoreHirNodeKind.UnitType, new TextSpan(syntax.Span.End, 0))
                    : LowerType(syntax.ReturnType, requireBinding: true));
                return node.Id;
            }
            finally { _traitSlotOwner = null; Exit(); }
        }

        private int LowerImplementation(SafeCoreImplSyntax syntax)
        {
            bool inherent = _resolution.InherentFunctions.TryGetValue(syntax.Span, out IReadOnlyList<SafeCoreFunctionSyntax>? methods);
            if (!TryCreateNode(SafeCoreHirNodeKind.Implementation, syntax.Span, out NodeBuilder? node,
                flags: inherent ? SafeCoreHirNodeModifiers.InherentImplementation : SafeCoreHirNodeModifiers.None)) return -1;
            try
            {
                LowerAttributes(syntax.Attributes, node);
                LowerAttributes(syntax.InnerAttributes, node);
                if (inherent)
                {
                    for (int index = 0; index < methods!.Count; index++)
                    {
                        SafeCoreFunctionSyntax method = methods[index];
                        if (!Step(method.Span)) return node.Id;
                        var original = (SafeCoreAssociatedFunctionSyntax)syntax.Items[index];
                        AddChild(node, LowerFunction(method, inherent: true,
                            receiver: original.Parameters.Count != 0 ? original.Parameters[0].Receiver : null));
                    }
                    return node.Id;
                }
                LowerGenericParameters(syntax.GenericParameters, node);
                bool isDrop = _options.NameResolution.EnableDropImplementations &&
                    syntax.Trait is SafeCorePathTypeSyntax { IsAbsolute: false, Segments.Count: 1 } traitPath &&
                    traitPath.Segments[0].Name == "Drop";
                if (!isDrop)
                {
                    AddChild(node, LowerTraitBound(null, syntax.Trait!, syntax.Trait!.Span));
                    AddChild(node, LowerType(syntax.SelfType, requireBinding: true));
                }
                else
                {
                    AddChild(node, LowerType(syntax.SelfType, requireBinding: true));
                }
                LowerWhereBounds(syntax.WhereClause, node);
                foreach (SafeCoreAssociatedTypeSyntax associatedType in syntax.Items.OfType<SafeCoreAssociatedTypeSyntax>())
                    AddChild(node, LowerAssociatedType(associatedType));
                if (isDrop &&
                    syntax.Items.Count == 1 && syntax.Items[0] is SafeCoreAssociatedFunctionSyntax associated &&
                    associated.Name == "drop" && associated.Body is not null)
                {
                    AddChild(node, LowerFunction(NormalizeDropMethod(syntax, associated)));
                }
                else if (_resolution.TraitImplementationFunctions.TryGetValue(syntax.Span, out IReadOnlyList<SafeCoreFunctionSyntax>? traitMethods))
                {
                    foreach (SafeCoreFunctionSyntax method in traitMethods)
                    {
                        if (!Step(method.Span)) return node.Id;
                        AddChild(node, LowerFunction(method));
                    }
                }
                return node.Id;
            }
            finally { Exit(); }
        }

        private static SafeCoreFunctionSyntax NormalizeDropMethod(
            SafeCoreImplSyntax implementation,
            SafeCoreAssociatedFunctionSyntax associated)
        {
            var parameters = new List<SafeCoreParameterSyntax>(associated.Parameters.Count);
            foreach (SafeCoreParameterSyntax parameter in associated.Parameters)
            {
                SafeCoreTypeSyntax type = parameter.Receiver is { } receiver
                    ? receiver.IsByReference
                        ? new SafeCoreReferenceTypeSyntax(receiver.Lifetime, receiver.IsMutable,
                            implementation.SelfType, receiver.Span)
                        : implementation.SelfType
                    : parameter.Type;
                parameters.Add(parameter with { Type = type, Receiver = null, Attributes = [] });
            }
            return new SafeCoreFunctionSyntax(associated.Name, associated.GenericParameters,
                parameters.AsReadOnly(), associated.ReturnType, associated.Body!, false, [], associated.Span)
            {
                WhereClause = associated.WhereClause,
                IsConst = associated.IsConst,
            };
        }

        private int LowerTraitBound(SafeCoreTypeSyntax? target, SafeCoreTypeSyntax trait, TextSpan span,
            SafeCoreSymbol? parameter = null)
        {
            if (!TryCreateNode(SafeCoreHirNodeKind.TraitBound, span, out NodeBuilder? node)) return -1;
            try
            {
                if (target is not null) AddChild(node, LowerType(target, requireBinding: true));
                else if (parameter is not null)
                    AddChild(node, LowerLeaf(SafeCoreHirNodeKind.PathType, parameter.Span,
                        parameter.Name, referencedSymbol: parameter));
                AddChild(node, LowerType(trait, requireBinding: true));
                return node.Id;
            }
            finally { Exit(); }
        }

        private void LowerWhereBounds(SafeCoreWhereClauseSyntax? syntax, NodeBuilder parent)
        {
            if (!_options.NameResolution.EnableGenericExtensions || syntax is null) return;
            foreach (SafeCoreWherePredicateSyntax predicate in syntax.Predicates)
            {
                if (!Step(predicate.Span)) return;
                var type = (SafeCoreTypeWherePredicateSyntax)predicate;
                foreach (SafeCoreTypeBoundSyntax bound in type.Bounds)
                {
                    if (!Step(bound.Span)) return;
                    var trait = (SafeCoreTraitBoundSyntax)bound;
                    AddChild(parent, LowerTraitBound(type.Type, trait.Type, predicate.Span));
                }
            }
        }

        private int LowerStruct(SafeCoreStructSyntax syntax)
        {
            SafeCoreHirNodeModifiers flags = VisibilityFlag(syntax.IsPublic);
            if (syntax.IsTupleStruct)
            {
                flags |= SafeCoreHirNodeModifiers.TupleStruct;
            }
            if (syntax.IsUnitStruct)
            {
                flags |= SafeCoreHirNodeModifiers.UnitStruct;
            }

            if (!TryCreateNode(
                    SafeCoreHirNodeKind.Struct,
                    syntax.Span,
                    out NodeBuilder? node,
                    syntax.Name,
                    flags: flags,
                    declaredSymbol: FindDeclaration(
                        syntax.Span,
                        SafeCoreSymbolKind.Struct,
                        syntax.Name)))
            {
                return -1;
            }

            try
            {
                LowerAttributes(syntax.Attributes, node);
                LowerGenericParameters(syntax.GenericParameters, node);
                LowerWhereBounds(syntax.WhereClause, node);
                for (var index = 0; index < syntax.Fields.Count && !_truncated; index++)
                {
                    AddChild(node, LowerField(syntax.Fields[index], index));
                }

                return node.Id;
            }
            finally
            {
                Exit();
            }
        }

        private int LowerEnum(SafeCoreEnumSyntax syntax)
        {
            if (!TryCreateNode(
                    SafeCoreHirNodeKind.Enum,
                    syntax.Span,
                    out NodeBuilder? node,
                    syntax.Name,
                    flags: VisibilityFlag(syntax.IsPublic),
                    declaredSymbol: FindDeclaration(
                        syntax.Span,
                        SafeCoreSymbolKind.Enum,
                        syntax.Name)))
            {
                return -1;
            }

            try
            {
                LowerAttributes(syntax.Attributes, node);
                LowerGenericParameters(syntax.GenericParameters, node);
                LowerWhereBounds(syntax.WhereClause, node);
                for (var index = 0; index < syntax.Variants.Count && !_truncated; index++)
                {
                    AddChild(node, LowerEnumVariant(syntax.Variants[index]));
                }

                return node.Id;
            }
            finally
            {
                Exit();
            }
        }

        private int LowerEnumVariant(SafeCoreEnumVariantSyntax syntax)
        {
            SafeCoreHirNodeModifiers flags = _options.NameResolution.EnableTypeSystemExtensions
                ? syntax.Kind switch
                {
                    SafeCoreEnumVariantKind.Unit => SafeCoreHirNodeModifiers.UnitStruct,
                    SafeCoreEnumVariantKind.Tuple => SafeCoreHirNodeModifiers.TupleStruct,
                    _ => SafeCoreHirNodeModifiers.None,
                }
                : SafeCoreHirNodeModifiers.None;
            if (!TryCreateNode(
                    SafeCoreHirNodeKind.EnumVariant,
                    syntax.Span,
                    out NodeBuilder? node,
                    syntax.Name,
                    flags: flags,
                    declaredSymbol: FindDeclaration(
                        syntax.Span,
                        SafeCoreSymbolKind.EnumVariant,
                        syntax.Name)))
            {
                return -1;
            }

            try
            {
                LowerAttributes(syntax.Attributes, node);
                for (var index = 0; index < syntax.Fields.Count && !_truncated; index++)
                {
                    AddChild(node, LowerField(syntax.Fields[index], index));
                }

                if (syntax.Discriminant is not null && !_truncated)
                    AddChild(node, LowerExpression(syntax.Discriminant));

                return node.Id;
            }
            finally
            {
                Exit();
            }
        }

        private int LowerTypeAlias(SafeCoreTypeAliasSyntax syntax)
        {
            if (!TryCreateNode(
                    SafeCoreHirNodeKind.TypeAlias,
                    syntax.Span,
                    out NodeBuilder? node,
                    syntax.Name,
                    flags: VisibilityFlag(syntax.IsPublic),
                    declaredSymbol: FindDeclaration(
                        syntax.Span,
                        SafeCoreSymbolKind.TypeAlias,
                        syntax.Name)))
            {
                return -1;
            }

            try
            {
                LowerAttributes(syntax.Attributes, node);
                LowerGenericParameters(syntax.GenericParameters, node);
                LowerWhereBounds(syntax.WhereClause, node);
                AddChild(node, LowerType(syntax.Type, requireBinding: true));
                return node.Id;
            }
            finally
            {
                Exit();
            }
        }

        private int LowerConst(SafeCoreConstSyntax syntax)
        {
            if (!TryCreateNode(
                    SafeCoreHirNodeKind.Const,
                    syntax.Span,
                    out NodeBuilder? node,
                    syntax.Name,
                    flags: VisibilityFlag(syntax.IsPublic),
                    declaredSymbol: FindDeclaration(
                        syntax.Span,
                        SafeCoreSymbolKind.Const,
                        syntax.Name)))
            {
                return -1;
            }

            try
            {
                LowerAttributes(syntax.Attributes, node);
                AddChild(node, LowerType(syntax.Type, requireBinding: true));
                AddChild(node, LowerExpression(syntax.Value));
                return node.Id;
            }
            finally
            {
                Exit();
            }
        }

        private int LowerGenericParameter(SafeCoreGenericParameterSyntax syntax, string? scopePath)
        {
            if (!TryCreateNode(
                    SafeCoreHirNodeKind.GenericParameter,
                    syntax.Span,
                    out NodeBuilder? node,
                    syntax.Name,
                    declaredSymbol: FindDeclaration(
                        syntax.Span,
                        SafeCoreSymbolKind.GenericParameter,
                        syntax.Name, scopePath)))
            {
                return -1;
            }

            try
            {
                if (_options.NameResolution.EnableGenericExtensions)
                {
                    SafeCoreSymbol? parameter = node.DeclaredSymbol;
                    var seen = new HashSet<(TextSpan Span, string Path)>();
                    foreach (SafeCoreTypeSyntax bound in syntax.Bounds)
                    {
                        if (!Step(bound.Span)) return node.Id;
                        LowerBound(bound);
                    }
                    foreach (SafeCoreTypeBoundSyntax bound in syntax.Constraints)
                    {
                        if (!Step(bound.Span)) return node.Id;
                        LowerBound(((SafeCoreTraitBoundSyntax)bound).Type);
                    }
                    return node.Id;

                    void LowerBound(SafeCoreTypeSyntax bound)
                    {
                        if (!Step(bound.Span)) return;
                        var path = (SafeCorePathTypeSyntax)bound;
                        string name = string.Join("::", path.Segments.Select(static segment => segment.Name));
                        if (seen.Add((bound.Span, name)))
                            AddChild(node, LowerTraitBound(null, bound, bound.Span, parameter));
                    }
                }
                // Legacy HIR retains deferred bounds without claiming trait resolution.
                for (var index = 0; index < syntax.Bounds.Count && !_truncated; index++)
                {
                    AddChild(node, LowerType(syntax.Bounds[index], requireBinding: false));
                }

                return node.Id;
            }
            finally
            {
                Exit();
            }
        }

        private int LowerParameter(SafeCoreParameterSyntax syntax)
        {
            if (!TryCreateNode(SafeCoreHirNodeKind.Parameter, syntax.Span, out NodeBuilder? node))
            {
                return -1;
            }

            try
            {
                AddChild(node, LowerPattern(syntax.Pattern, SafeCoreSymbolKind.Parameter));
                AddChild(node, LowerType(syntax.Type, requireBinding: true));
                return node.Id;
            }
            finally
            {
                Exit();
            }
        }

        private int LowerField(SafeCoreFieldSyntax syntax, int fieldIndex)
        {
            string? declarationName = syntax.Name ?? (_options.NameResolution.EnableTypeSystemExtensions || _options.NameResolution.EnableGenericExtensions
                ? fieldIndex.ToString(System.Globalization.CultureInfo.InvariantCulture) : null);
            SafeCoreSymbol? declaration = declarationName is null
                ? null
                : FindDeclaration(syntax.Span, SafeCoreSymbolKind.Field, declarationName);
            if (!TryCreateNode(
                    SafeCoreHirNodeKind.Field,
                    syntax.Span,
                    out NodeBuilder? node,
                    _options.NameResolution.EnableGenericExtensions && syntax.Name is not null ? CanonicalGenericField(syntax.Name) : syntax.Name,
                    flags: VisibilityFlag(syntax.IsPublic),
                    declaredSymbol: declaration))
            {
                return -1;
            }

            try
            {
                LowerAttributes(syntax.Attributes, node);
                AddChild(node, LowerType(syntax.Type, requireBinding: true));
                return node.Id;
            }
            finally
            {
                Exit();
            }
        }

        private int LowerBlock(SafeCoreBlockSyntax syntax)
        {
            if (!TryCreateNode(SafeCoreHirNodeKind.Block, syntax.Span, out NodeBuilder? node))
            {
                return -1;
            }

            try
            {
                LowerAttributes(syntax.Attributes, node);
                for (var index = 0; index < syntax.Statements.Count && !_truncated; index++)
                {
                    AddChild(node, LowerStatement(syntax.Statements[index]));
                }

                if (syntax.TailExpression is not null)
                {
                    AddChild(node, LowerExpression(syntax.TailExpression));
                }

                return node.Id;
            }
            finally
            {
                Exit();
            }
        }

        private int LowerStatement(SafeCoreStatementSyntax syntax) => syntax switch
        {
            SafeCoreLetStatementSyntax let => LowerLet(let),
            SafeCoreReturnStatementSyntax @return => LowerReturn(@return),
            SafeCoreExpressionStatementSyntax expression => LowerExpressionStatement(expression),
            _ => Unsupported(syntax.Span, "statement"),
        };

        private int LowerLet(SafeCoreLetStatementSyntax syntax)
        {
            if (!TryCreateNode(SafeCoreHirNodeKind.LetStatement, syntax.Span, out NodeBuilder? node,
                flags: syntax.ElseBlock is null ? SafeCoreHirNodeModifiers.None : SafeCoreHirNodeModifiers.HasElse))
            {
                return -1;
            }

            try
            {
                AddChild(node, LowerPattern(syntax.Pattern, SafeCoreSymbolKind.Local));
                if (syntax.Type is not null)
                {
                    AddChild(node, LowerType(syntax.Type, requireBinding: true));
                }

                if (syntax.Initializer is not null)
                {
                    AddChild(node, LowerExpression(syntax.Initializer));
                }
                if (syntax.ElseBlock is not null) AddChild(node, LowerBlock(syntax.ElseBlock));

                return node.Id;
            }
            finally
            {
                Exit();
            }
        }

        private int LowerReturn(SafeCoreReturnStatementSyntax syntax)
        {
            if (!TryCreateNode(SafeCoreHirNodeKind.ReturnStatement, syntax.Span, out NodeBuilder? node))
            {
                return -1;
            }

            try
            {
                if (syntax.Value is not null)
                {
                    AddChild(node, LowerExpression(syntax.Value));
                }

                return node.Id;
            }
            finally
            {
                Exit();
            }
        }

        private int LowerExpressionStatement(SafeCoreExpressionStatementSyntax syntax)
        {
            SafeCoreHirNodeModifiers flags = syntax.HasSemicolon
                ? SafeCoreHirNodeModifiers.HasSemicolon
                : SafeCoreHirNodeModifiers.None;
            if (!TryCreateNode(
                    SafeCoreHirNodeKind.ExpressionStatement,
                    syntax.Span,
                    out NodeBuilder? node,
                    flags: flags))
            {
                return -1;
            }

            try
            {
                AddChild(node, LowerExpression(syntax.Expression));
                return node.Id;
            }
            finally
            {
                Exit();
            }
        }

        private int LowerPattern(SafeCorePatternSyntax syntax, SafeCoreSymbolKind bindingKind) => syntax switch
        {
            SafeCoreIdentifierPatternSyntax identifier => LowerIdentifierPattern(identifier, bindingKind),
            SafeCoreWildcardPatternSyntax wildcard => LowerLeaf(SafeCoreHirNodeKind.WildcardPattern, wildcard.Span),
            SafeCoreLiteralPatternSyntax literal => LowerLeaf(
                SafeCoreHirNodeKind.LiteralPattern,
                literal.Span,
                name: _options.NameResolution.EnableTypeSystemExtensions ? literal.LiteralKind.ToString() : null,
                value: literal.RawText),
            SafeCoreTuplePatternSyntax tuple => LowerTuplePattern(tuple, bindingKind),
            SafeCorePathPatternSyntax path => LowerPathPattern(path, bindingKind),
            SafeCoreReferencePatternSyntax reference => LowerCompositePattern(SafeCoreHirNodeKind.ReferencePattern,
                reference.Span, [reference.Pattern], bindingKind,
                reference.IsMutable ? SafeCoreHirNodeModifiers.MutableReference : SafeCoreHirNodeModifiers.None),
            SafeCoreSlicePatternSyntax slice => LowerCompositePattern(SafeCoreHirNodeKind.SlicePattern, slice.Span, slice.Elements, bindingKind),
            SafeCoreRestPatternSyntax rest => LowerLeaf(SafeCoreHirNodeKind.RestPattern, rest.Span),
            SafeCoreAtPatternSyntax at => LowerCompositePattern(SafeCoreHirNodeKind.AtPattern, at.Span, [at.Binding, at.Pattern], bindingKind),
            SafeCoreOrPatternSyntax alternatives => LowerCompositePattern(SafeCoreHirNodeKind.OrPattern,
                alternatives.Span, alternatives.Alternatives, bindingKind),
            SafeCoreRangePatternSyntax range => LowerRangePattern(range, bindingKind),
            SafeCoreStructPatternSyntax structure => LowerStructPattern(structure, bindingKind),
            _ => Unsupported(syntax.Span, "pattern"),
        };

        private int LowerIdentifierPattern(
            SafeCoreIdentifierPatternSyntax syntax,
            SafeCoreSymbolKind bindingKind)
        {
            SafeCoreHirNodeModifiers flags = syntax.IsMutable
                ? SafeCoreHirNodeModifiers.Mutable
                : SafeCoreHirNodeModifiers.None;
            if (syntax.IsByReference) flags |= SafeCoreHirNodeModifiers.ByReference;
            if (_options.NameResolution.EnableTypeSystemExtensions &&
                _references.ContainsKey(new ReferenceKey(syntax.Span, syntax.Name)))
                return LowerLeaf(SafeCoreHirNodeKind.PathPattern, syntax.Span, syntax.Name,
                    referencedSymbol: FindReference(syntax.Name, syntax.Span));
            SafeCoreSymbol? declaration = _options.NameResolution.EnableTypeSystemExtensions &&
                _resolution.PatternBindings.TryGetValue(syntax.Span, out SafeCoreSymbol? shared)
                ? shared : FindDeclaration(syntax.Span, bindingKind, syntax.Name);
            return LowerLeaf(
                SafeCoreHirNodeKind.IdentifierPattern,
                syntax.Span,
                syntax.Name,
                flags: flags,
                declaredSymbol: declaration);
        }

        private int LowerTuplePattern(
            SafeCoreTuplePatternSyntax syntax,
            SafeCoreSymbolKind bindingKind)
        {
            SafeCoreHirNodeModifiers flags = syntax.HasTrailingComma
                ? SafeCoreHirNodeModifiers.HasTrailingComma
                : SafeCoreHirNodeModifiers.None;
            if (!TryCreateNode(
                    SafeCoreHirNodeKind.TuplePattern,
                    syntax.Span,
                    out NodeBuilder? node,
                    flags: flags))
            {
                return -1;
            }

            try
            {
                for (var index = 0; index < syntax.Elements.Count && !_truncated; index++)
                {
                    AddChild(node, LowerPattern(syntax.Elements[index], bindingKind));
                }

                return node.Id;
            }
            finally
            {
                Exit();
            }
        }

        private int LowerPathPattern(
            SafeCorePathPatternSyntax syntax,
            SafeCoreSymbolKind bindingKind)
        {
            if (!TryCreateNode(
                    SafeCoreHirNodeKind.PathPattern,
                    syntax.Span,
                    out NodeBuilder? node,
                    syntax.Path,
                    flags: _options.NameResolution.EnableTypeSystemExtensions && syntax.HasArguments
                        ? SafeCoreHirNodeModifiers.TupleStruct : SafeCoreHirNodeModifiers.None,
                    referencedSymbol: FindReference(syntax.Path, syntax.Span)))
            {
                return -1;
            }

            try
            {
                for (var index = 0; index < syntax.Arguments.Count && !_truncated; index++)
                {
                    AddChild(node, LowerPattern(syntax.Arguments[index], bindingKind));
                }

                return node.Id;
            }
            finally
            {
                Exit();
            }
        }

        private int LowerCompositePattern(SafeCoreHirNodeKind kind, TextSpan span,
            IReadOnlyList<SafeCorePatternSyntax> patterns, SafeCoreSymbolKind bindingKind,
            SafeCoreHirNodeModifiers flags = SafeCoreHirNodeModifiers.None)
        {
            if (!TryCreateNode(kind, span, out NodeBuilder? node, flags: flags)) return -1;
            try
            {
                for (var index = 0; index < patterns.Count && !_truncated; index++)
                    AddChild(node, LowerPattern(patterns[index], bindingKind));
                return node.Id;
            }
            finally { Exit(); }
        }

        private int LowerRangePattern(SafeCoreRangePatternSyntax syntax, SafeCoreSymbolKind bindingKind)
        {
            SafeCoreHirNodeModifiers flags = syntax.IsInclusive ? SafeCoreHirNodeModifiers.InclusiveRange : SafeCoreHirNodeModifiers.None;
            if (syntax.Start is not null) flags |= SafeCoreHirNodeModifiers.HasRangeStart;
            if (syntax.End is not null) flags |= SafeCoreHirNodeModifiers.HasRangeEnd;
            if (!TryCreateNode(SafeCoreHirNodeKind.RangePattern, syntax.Span, out NodeBuilder? node, flags: flags)) return -1;
            try
            {
                if (syntax.Start is not null) AddChild(node, LowerPattern(syntax.Start, bindingKind));
                if (syntax.End is not null) AddChild(node, LowerPattern(syntax.End, bindingKind));
                return node.Id;
            }
            finally { Exit(); }
        }

        private int LowerStructPattern(SafeCoreStructPatternSyntax syntax, SafeCoreSymbolKind bindingKind)
        {
            if (!TryCreateNode(SafeCoreHirNodeKind.StructPattern, syntax.Span, out NodeBuilder? node, syntax.Path,
                flags: syntax.HasRest ? SafeCoreHirNodeModifiers.HasRest : SafeCoreHirNodeModifiers.None,
                referencedSymbol: FindReference(syntax.Path, syntax.Span))) return -1;
            try
            {
                for (var index = 0; index < syntax.Fields.Count && !_truncated; index++)
                    AddChild(node, LowerStructPatternField(syntax.Fields[index], bindingKind));
                return node.Id;
            }
            finally { Exit(); }
        }

        private int LowerStructPatternField(SafeCoreStructPatternFieldSyntax syntax, SafeCoreSymbolKind bindingKind)
        {
            if (!TryCreateNode(SafeCoreHirNodeKind.StructPatternField, syntax.Span, out NodeBuilder? node, syntax.Name)) return -1;
            try
            {
                AddChild(node, LowerPattern(syntax.Pattern, bindingKind));
                return node.Id;
            }
            finally { Exit(); }
        }

        private int LowerClosure(SafeCoreClosureExpressionSyntax syntax)
        {
            if (!TryCreateNode(SafeCoreHirNodeKind.ClosureExpression, syntax.Span, out NodeBuilder? node,
                flags: syntax.IsMove ? SafeCoreHirNodeModifiers.MoveCapture : SafeCoreHirNodeModifiers.None)) return -1;
            try
            {
                for (var index = 0; index < syntax.Parameters.Count && !_truncated; index++)
                    AddChild(node, LowerClosureParameter(syntax.Parameters[index]));
                if (syntax.ReturnType is not null) AddChild(node, LowerType(syntax.ReturnType, requireBinding: true));
                AddChild(node, LowerExpression(syntax.Body));
                return node.Id;
            }
            finally { Exit(); }
        }

        private int LowerClosureParameter(SafeCoreClosureParameterSyntax syntax)
        {
            if (!TryCreateNode(SafeCoreHirNodeKind.Parameter, syntax.Span, out NodeBuilder? node)) return -1;
            try
            {
                AddChild(node, LowerPattern(syntax.Pattern, SafeCoreSymbolKind.Parameter));
                if (syntax.Type is not null) AddChild(node, LowerType(syntax.Type, requireBinding: true));
                return node.Id;
            }
            finally { Exit(); }
        }

        private int LowerMatch(SafeCoreMatchExpressionSyntax syntax)
        {
            if (!TryCreateNode(SafeCoreHirNodeKind.MatchExpression, syntax.Span, out NodeBuilder? node)) return -1;
            try
            {
                AddChild(node, LowerExpression(syntax.Scrutinee));
                for (var index = 0; index < syntax.Arms.Count && !_truncated; index++) AddChild(node, LowerMatchArm(syntax.Arms[index]));
                return node.Id;
            }
            finally { Exit(); }
        }

        private int LowerMatchArm(SafeCoreMatchArmSyntax syntax)
        {
            if (!TryCreateNode(SafeCoreHirNodeKind.MatchArm, syntax.Span, out NodeBuilder? node,
                flags: syntax.Guard is null ? SafeCoreHirNodeModifiers.None : SafeCoreHirNodeModifiers.HasGuard)) return -1;
            try
            {
                AddChild(node, LowerPattern(syntax.Pattern, SafeCoreSymbolKind.Local));
                if (syntax.Guard is not null) AddChild(node, LowerExpression(syntax.Guard));
                AddChild(node, LowerExpression(syntax.Body));
                return node.Id;
            }
            finally { Exit(); }
        }

        private int LowerConstBlock(SafeCoreConstBlockExpressionSyntax syntax)
        {
            if (!TryCreateNode(SafeCoreHirNodeKind.ConstBlockExpression, syntax.Span, out NodeBuilder? node)) return -1;
            try
            {
                AddChild(node, LowerBlock(syntax.Block));
                return node.Id;
            }
            finally { Exit(); }
        }

        private int LowerExpression(SafeCoreExpressionSyntax syntax) => syntax switch
        {
            SafeCoreNameExpressionSyntax name => LowerNameExpression(name),
            SafeCoreQualifiedNameExpressionSyntax qualified when _options.NameResolution.EnableInherentAssociatedFunctions =>
                LowerQualifiedTraitMethod(qualified),
            SafeCoreLiteralExpressionSyntax literal => LowerLeaf(
                SafeCoreHirNodeKind.LiteralExpression,
                literal.Span,
                name: _options.NameResolution.EnableTypeSystemExtensions ? literal.LiteralKind.ToString() : null,
                value: literal.RawText),
            SafeCoreUnaryExpressionSyntax unary => LowerUnary(unary),
            SafeCoreBinaryExpressionSyntax binary => LowerBinary(binary),
            SafeCoreCallExpressionSyntax call => LowerCall(call),
            SafeCorePrintExpressionSyntax print => LowerPrint(print),
            SafeCoreTupleExpressionSyntax tuple => LowerTupleExpression(tuple),
            SafeCoreArrayExpressionSyntax array => LowerArrayExpression(array),
            SafeCoreBlockExpressionSyntax block => LowerBlockExpression(block),
            SafeCoreIfExpressionSyntax conditional => LowerIf(conditional),
            SafeCoreIndexExpressionSyntax index => LowerIndex(index),
            SafeCoreRangeExpressionSyntax range => LowerRangeExpression(range),
            SafeCoreStructExpressionSyntax structure => LowerStructExpression(structure),
            SafeCoreMemberExpressionSyntax member => LowerMember(member),
            SafeCoreCastExpressionSyntax cast => LowerCast(cast),
            SafeCoreLoopExpressionSyntax loop => LowerLoop(loop),
            SafeCoreWhileExpressionSyntax loop => LowerWhile(loop),
            SafeCoreBreakExpressionSyntax result => LowerControlExpression(
                SafeCoreHirNodeKind.BreakExpression, result.Span, result.Label, result.Value),
            SafeCoreContinueExpressionSyntax result => LowerLeaf(
                SafeCoreHirNodeKind.ContinueExpression, result.Span, result.Label),
            SafeCoreReturnExpressionSyntax result => LowerControlExpression(
                SafeCoreHirNodeKind.ReturnExpression, result.Span, null, result.Value),
            SafeCoreTryExpressionSyntax attempt when _options.NameResolution.EnableInherentAssociatedFunctions =>
                LowerControlExpression(SafeCoreHirNodeKind.TryExpression, attempt.Span, null, attempt.Operand),
            SafeCoreClosureExpressionSyntax closure => LowerClosure(closure),
            SafeCoreMatchExpressionSyntax match => LowerMatch(match),
            SafeCoreConstBlockExpressionSyntax block => LowerConstBlock(block),
            _ => Unsupported(syntax.Span, "expression"),
        };

        private int LowerNameExpression(SafeCoreNameExpressionSyntax syntax)
        {
            if (!TryCreateNode(SafeCoreHirNodeKind.NameExpression, syntax.Span, out NodeBuilder? node,
                syntax.Path, referencedSymbol: FindReference(syntax.Path, syntax.Span))) return -1;
            try
            {
                if (_options.NameResolution.EnableGenericExtensions)
                    LowerExpressionTypeArguments(syntax, node);
                return node.Id;
            }
            finally { Exit(); }
        }

        private int LowerQualifiedTraitMethod(SafeCoreQualifiedNameExpressionSyntax syntax)
        {
            if (!TryCreateNode(SafeCoreHirNodeKind.QualifiedTraitMethod, syntax.Span, out NodeBuilder? node,
                CanonicalGenericField(syntax.Path.Path))) return -1;
            try
            {
                AddChild(node, LowerType(syntax.SelfType, requireBinding: true));
                AddChild(node, LowerType(syntax.TraitType!, requireBinding: true));
                return node.Id;
            }
            finally { Exit(); }
        }

        private void LowerExpressionTypeArguments(SafeCoreNameExpressionSyntax syntax, NodeBuilder node)
        {
            foreach (SafeCoreExpressionPathSegmentSyntax segment in syntax.Segments)
            {
                if (!Step(segment.Span)) return;
                if (!segment.HasGenericArguments && segment.GenericArguments.Count == 0) continue;
                if (!TryCreateNode(SafeCoreHirNodeKind.PathSegment, segment.Span, out NodeBuilder? part,
                    segment.Name, flags: SafeCoreHirNodeModifiers.HasGenericArguments)) return;
                try
                {
                    foreach (SafeCoreGenericArgumentSyntax argument in segment.GenericArguments)
                    {
                        if (!Step(argument.Span)) break;
                        AddChild(part, LowerType(((SafeCoreTypeArgumentSyntax)argument).Type, requireBinding: true));
                    }
                    AddChild(node, part.Id);
                }
                finally { Exit(); }
            }
        }

        private int LowerStructExpression(SafeCoreStructExpressionSyntax syntax)
        {
            if (!TryCreateNode(SafeCoreHirNodeKind.StructExpression, syntax.Span, out NodeBuilder? node,
                syntax.Path.Path,
                flags: syntax.Base is null ? SafeCoreHirNodeModifiers.None : SafeCoreHirNodeModifiers.StructUpdate,
                referencedSymbol: FindReference(syntax.Path.Path, syntax.Path.Span))) return -1;
            try
            {
                if (_options.NameResolution.EnableGenericExtensions)
                    LowerExpressionTypeArguments(syntax.Path, node);
                for (var index = 0; index < syntax.Fields.Count && !_truncated; index++)
                    AddChild(node, LowerStructExpressionField(syntax.Fields[index]));
                if (syntax.Base is not null) AddChild(node, LowerExpression(syntax.Base));
                return node.Id;
            }
            finally { Exit(); }
        }

        private int LowerStructExpressionField(SafeCoreStructExpressionFieldSyntax syntax)
        {
            if (!TryCreateNode(SafeCoreHirNodeKind.StructExpressionField, syntax.Span, out NodeBuilder? node,
                _options.NameResolution.EnableGenericExtensions ? CanonicalGenericField(syntax.Name) : syntax.Name)) return -1;
            try
            {
                AddChild(node, LowerExpression(syntax.Value));
                return node.Id;
            }
            finally { Exit(); }
        }

        private int LowerMember(SafeCoreMemberExpressionSyntax syntax)
        {
            if (!TryCreateNode(SafeCoreHirNodeKind.MemberExpression, syntax.Span, out NodeBuilder? node,
                _options.NameResolution.EnableGenericExtensions ? CanonicalGenericField(syntax.Member) : syntax.Member,
                flags: syntax.HasGenericArguments ? SafeCoreHirNodeModifiers.HasGenericArguments : SafeCoreHirNodeModifiers.None)) return -1;
            try
            {
                AddChild(node, LowerExpression(syntax.Target));
                foreach (SafeCoreGenericArgumentSyntax argument in syntax.GenericArguments)
                {
                    if (!Step(argument.Span)) break;
                    AddChild(node, LowerType(((SafeCoreTypeArgumentSyntax)argument).Type, requireBinding: true));
                }
                return node.Id;
            }
            finally { Exit(); }
        }

        private static string CanonicalGenericField(string name) =>
            (name.StartsWith("r#", StringComparison.Ordinal) ? name[2..] : name).Normalize(System.Text.NormalizationForm.FormC);

        private int LowerCast(SafeCoreCastExpressionSyntax syntax)
        {
            if (!TryCreateNode(SafeCoreHirNodeKind.CastExpression, syntax.Span, out NodeBuilder? node)) return -1;
            try
            {
                AddChild(node, LowerExpression(syntax.Expression));
                AddChild(node, LowerType(syntax.Type, requireBinding: true));
                return node.Id;
            }
            finally { Exit(); }
        }

        private int LowerLoop(SafeCoreLoopExpressionSyntax syntax)
        {
            if (!TryCreateNode(SafeCoreHirNodeKind.LoopExpression, syntax.Span, out NodeBuilder? node,
                syntax.Label)) return -1;
            try
            {
                AddChild(node, LowerBlock(syntax.Body));
                return node.Id;
            }
            finally { Exit(); }
        }

        private int LowerWhile(SafeCoreWhileExpressionSyntax syntax)
        {
            if (!TryCreateNode(SafeCoreHirNodeKind.WhileExpression, syntax.Span, out NodeBuilder? node,
                syntax.Label)) return -1;
            try
            {
                AddChild(node, LowerExpression(syntax.Condition));
                AddChild(node, LowerBlock(syntax.Body));
                return node.Id;
            }
            finally { Exit(); }
        }

        private int LowerControlExpression(SafeCoreHirNodeKind kind, TextSpan span, string? label,
            SafeCoreExpressionSyntax? value)
        {
            if (!TryCreateNode(kind, span, out NodeBuilder? node, label)) return -1;
            try
            {
                if (value is not null) AddChild(node, LowerExpression(value));
                return node.Id;
            }
            finally { Exit(); }
        }

        private int LowerUnary(SafeCoreUnaryExpressionSyntax syntax)
        {
            if (!TryCreateNode(
                    SafeCoreHirNodeKind.UnaryExpression,
                    syntax.Span,
                    out NodeBuilder? node,
                    value: syntax.Operator))
            {
                return -1;
            }

            try
            {
                AddChild(node, LowerExpression(syntax.Operand));
                return node.Id;
            }
            finally
            {
                Exit();
            }
        }

        private int LowerBinary(SafeCoreBinaryExpressionSyntax syntax)
        {
            if (!TryCreateNode(
                    SafeCoreHirNodeKind.BinaryExpression,
                    syntax.Span,
                    out NodeBuilder? node,
                    value: syntax.Operator))
            {
                return -1;
            }

            try
            {
                AddChild(node, LowerExpression(syntax.Left));
                AddChild(node, LowerExpression(syntax.Right));
                return node.Id;
            }
            finally
            {
                Exit();
            }
        }

        private int LowerCall(SafeCoreCallExpressionSyntax syntax)
        {
            if (!TryCreateNode(SafeCoreHirNodeKind.CallExpression, syntax.Span, out NodeBuilder? node))
            {
                return -1;
            }

            try
            {
                AddChild(node, LowerExpression(syntax.Callee));
                for (var index = 0; index < syntax.Arguments.Count && !_truncated; index++)
                {
                    AddChild(node, LowerExpression(syntax.Arguments[index]));
                }

                return node.Id;
            }
            finally
            {
                Exit();
            }
        }

        private int LowerPrint(SafeCorePrintExpressionSyntax syntax)
        {
            if (!TryCreateNode(SafeCoreHirNodeKind.PrintExpression, syntax.Span, out NodeBuilder? node,
                    value: syntax.ReturnsText ? "format" : null))
            {
                return -1;
            }

            try
            {
                for (var index = 0; index < syntax.Arguments.Count && !_truncated; index++)
                {
                    AddChild(node, LowerExpression(syntax.Arguments[index]));
                }

                return node.Id;
            }
            finally
            {
                Exit();
            }
        }

        private int LowerTupleExpression(SafeCoreTupleExpressionSyntax syntax)
        {
            SafeCoreHirNodeModifiers flags = syntax.HasTrailingComma
                ? SafeCoreHirNodeModifiers.HasTrailingComma
                : SafeCoreHirNodeModifiers.None;
            if (!TryCreateNode(
                    SafeCoreHirNodeKind.TupleExpression,
                    syntax.Span,
                    out NodeBuilder? node,
                    flags: flags))
            {
                return -1;
            }

            try
            {
                for (var index = 0; index < syntax.Elements.Count && !_truncated; index++)
                {
                    AddChild(node, LowerExpression(syntax.Elements[index]));
                }

                return node.Id;
            }
            finally
            {
                Exit();
            }
        }

        private int LowerArrayExpression(SafeCoreArrayExpressionSyntax syntax)
        {
            SafeCoreHirNodeModifiers flags = syntax.RepeatCount is null
                ? SafeCoreHirNodeModifiers.None
                : SafeCoreHirNodeModifiers.RepeatedArray;
            if (!TryCreateNode(
                    SafeCoreHirNodeKind.ArrayExpression,
                    syntax.Span,
                    out NodeBuilder? node,
                    flags: flags))
            {
                return -1;
            }

            try
            {
                for (var index = 0; index < syntax.Elements.Count && !_truncated; index++)
                {
                    AddChild(node, LowerExpression(syntax.Elements[index]));
                }

                if (syntax.RepeatCount is not null)
                {
                    AddChild(node, LowerExpression(syntax.RepeatCount));
                }

                return node.Id;
            }
            finally
            {
                Exit();
            }
        }

        private int LowerRangeExpression(SafeCoreRangeExpressionSyntax syntax)
        {
            SafeCoreHirNodeModifiers flags = syntax.IsInclusive ? SafeCoreHirNodeModifiers.InclusiveRange : SafeCoreHirNodeModifiers.None;
            if (syntax.Start is not null) flags |= SafeCoreHirNodeModifiers.HasRangeStart;
            if (syntax.End is not null) flags |= SafeCoreHirNodeModifiers.HasRangeEnd;
            if (!TryCreateNode(SafeCoreHirNodeKind.RangeExpression, syntax.Span, out NodeBuilder? node, flags: flags)) return -1;
            try
            {
                if (syntax.Start is not null) AddChild(node, LowerExpression(syntax.Start));
                if (syntax.End is not null) AddChild(node, LowerExpression(syntax.End));
                return node.Id;
            }
            finally { Exit(); }
        }

        private int LowerBlockExpression(SafeCoreBlockExpressionSyntax syntax)
        {
            if (!TryCreateNode(SafeCoreHirNodeKind.BlockExpression, syntax.Span, out NodeBuilder? node))
            {
                return -1;
            }

            try
            {
                AddChild(node, LowerBlock(syntax.Block));
                return node.Id;
            }
            finally
            {
                Exit();
            }
        }

        private int LowerIf(SafeCoreIfExpressionSyntax syntax)
        {
            if (!TryCreateNode(SafeCoreHirNodeKind.IfExpression, syntax.Span, out NodeBuilder? node))
            {
                return -1;
            }

            try
            {
                AddChild(node, LowerExpression(syntax.Condition));
                AddChild(node, LowerBlock(syntax.Then));
                if (syntax.Else is not null)
                {
                    AddChild(node, LowerExpression(syntax.Else));
                }

                return node.Id;
            }
            finally
            {
                Exit();
            }
        }

        private int LowerIndex(SafeCoreIndexExpressionSyntax syntax)
        {
            if (!TryCreateNode(SafeCoreHirNodeKind.IndexExpression, syntax.Span, out NodeBuilder? node))
            {
                return -1;
            }

            try
            {
                AddChild(node, LowerExpression(syntax.Target));
                AddChild(node, LowerExpression(syntax.Index));
                return node.Id;
            }
            finally
            {
                Exit();
            }
        }

        private int LowerType(SafeCoreTypeSyntax syntax, bool requireBinding) => syntax switch
        {
            SafeCorePathTypeSyntax { IsAbsolute: false, Segments:
                [{ Name: "Self", HasGenericArguments: false, HasFunctionArguments: false }] } self
                when _traitSlotOwner is not null => LowerLeaf(SafeCoreHirNodeKind.PathType, self.Span, "$trait_self"),
            SafeCorePathTypeSyntax { IsAbsolute: false, Segments:
                [{ Name: "Self", HasGenericArguments: false, HasFunctionArguments: false },
                    { HasGenericArguments: false, HasFunctionArguments: false }] } self
                when _traitSlotOwner is not null => LowerTraitSlotProjection(self, _traitSlotOwner),
            SafeCorePathTypeSyntax path => LowerPathType(path, requireBinding),
            SafeCoreReferenceTypeSyntax reference => LowerReferenceType(reference, requireBinding),
            SafeCoreTupleTypeSyntax tuple => LowerTupleType(tuple, requireBinding),
            SafeCoreArrayTypeSyntax array => LowerArrayType(array, requireBinding),
            SafeCoreSliceTypeSyntax slice => LowerSliceType(slice, requireBinding),
            SafeCoreUnitTypeSyntax unit => LowerLeaf(SafeCoreHirNodeKind.UnitType, unit.Span),
            SafeCoreNeverTypeSyntax never => LowerLeaf(SafeCoreHirNodeKind.NeverType, never.Span),
            SafeCoreFunctionTypeSyntax function => LowerFunctionType(function, requireBinding),
            SafeCoreQualifiedPathTypeSyntax projection => LowerQualifiedAssociatedType(projection, requireBinding),
            SafeCoreInferredTypeSyntax inferred => LowerLeaf(SafeCoreHirNodeKind.InferredType, inferred.Span),
            _ => Unsupported(syntax.Span, "type"),
        };

        private int LowerTraitSlotProjection(SafeCorePathTypeSyntax syntax, SafeCoreSymbol trait)
        {
            if (!TryCreateNode(SafeCoreHirNodeKind.QualifiedAssociatedType, syntax.Span, out NodeBuilder? node,
                CanonicalGenericField(syntax.Segments[1].Name))) return -1;
            try
            {
                AddChild(node, LowerLeaf(SafeCoreHirNodeKind.PathType, syntax.Segments[0].Span, "$trait_self"));
                AddChild(node, LowerLeaf(SafeCoreHirNodeKind.PathType, syntax.Segments[0].Span,
                    trait.Name, referencedSymbol: trait));
                return node.Id;
            }
            finally { Exit(); }
        }

        private int LowerAssociatedType(SafeCoreAssociatedTypeSyntax syntax)
        {
            if (!TryCreateNode(SafeCoreHirNodeKind.AssociatedType, syntax.Span, out NodeBuilder? node,
                CanonicalGenericField(syntax.Name))) return -1;
            try
            {
                if (syntax.Type is { } type) AddChild(node, LowerType(type, requireBinding: true));
                return node.Id;
            }
            finally { Exit(); }
        }

        private int LowerQualifiedAssociatedType(SafeCoreQualifiedPathTypeSyntax syntax, bool requireBinding)
        {
            if (syntax.Trait is null || syntax.Segments.Count != 1) return Unsupported(syntax.Span, "associated type projection");
            if (!TryCreateNode(SafeCoreHirNodeKind.QualifiedAssociatedType, syntax.Span, out NodeBuilder? node,
                CanonicalGenericField(syntax.Segments[0].Name))) return -1;
            try
            {
                AddChild(node, LowerType(syntax.SelfType, requireBinding));
                AddChild(node, LowerType(syntax.Trait, requireBinding));
                return node.Id;
            }
            finally { Exit(); }
        }

        private int LowerFunctionType(SafeCoreFunctionTypeSyntax syntax, bool requireBinding)
        {
            if (!TryCreateNode(SafeCoreHirNodeKind.FunctionType, syntax.Span, out NodeBuilder? node)) return -1;
            try
            {
                for (var index = 0; index < syntax.Parameters.Count && !_truncated; index++)
                    AddChild(node, LowerType(syntax.Parameters[index].Type, requireBinding));
                AddChild(node, syntax.ReturnType is null
                    ? LowerLeaf(SafeCoreHirNodeKind.UnitType, new TextSpan(syntax.Span.End, 0))
                    : LowerType(syntax.ReturnType, requireBinding));
                return node.Id;
            }
            finally { Exit(); }
        }

        private int LowerPathType(SafeCorePathTypeSyntax syntax, bool requireBinding)
        {
            string path = string.Join("::", syntax.Segments.Select(static segment => segment.Name));
            bool isPrimitive = syntax.Segments.Count == 1 && PrimitiveTypeNames.Contains(path);
            bool allowFormattingString = _options.NameResolution.EnableCoreFormatting && !syntax.IsAbsolute &&
                syntax.Segments.Count == 1 && path == "String";
            SafeCoreSymbol? reference = requireBinding && !isPrimitive
                ? FindReference(path, syntax.Span, allowFormattingString)
                : null;
            if (!TryCreateNode(
                    SafeCoreHirNodeKind.PathType,
                    syntax.Span,
                    out NodeBuilder? node,
                    path,
                    referencedSymbol: reference))
            {
                return -1;
            }

            try
            {
                for (var index = 0; index < syntax.Segments.Count && !_truncated; index++)
                {
                    AddChild(node, LowerPathSegment(syntax.Segments[index], requireBinding));
                }

                return node.Id;
            }
            finally
            {
                Exit();
            }
        }

        private int LowerPathSegment(SafeCorePathSegmentSyntax syntax, bool requireBinding)
        {
            if (!TryCreateNode(
                    SafeCoreHirNodeKind.PathSegment,
                    syntax.Span,
                    out NodeBuilder? node,
                    syntax.Name,
                    flags: _options.NameResolution.EnableGenericExtensions &&
                        (syntax.HasGenericArguments || syntax.GenericArguments.Count != 0 || syntax.Arguments.Count != 0)
                        ? SafeCoreHirNodeModifiers.HasGenericArguments : SafeCoreHirNodeModifiers.None))
            {
                return -1;
            }

            try
            {
                if (_options.NameResolution.EnableGenericExtensions && syntax.Arguments.Count != 0)
                {
                    foreach (SafeCoreGenericArgumentSyntax argument in syntax.Arguments)
                    {
                        if (!Step(argument.Span)) return node.Id;
                        AddChild(node, LowerType(((SafeCoreTypeArgumentSyntax)argument).Type, requireBinding));
                    }
                    return node.Id;
                }
                for (var index = 0; index < syntax.GenericArguments.Count && !_truncated; index++)
                {
                    AddChild(node, LowerType(syntax.GenericArguments[index], requireBinding));
                }

                return node.Id;
            }
            finally
            {
                Exit();
            }
        }

        private int LowerReferenceType(SafeCoreReferenceTypeSyntax syntax, bool requireBinding)
        {
            SafeCoreHirNodeModifiers flags = syntax.IsMutable
                ? SafeCoreHirNodeModifiers.MutableReference
                : SafeCoreHirNodeModifiers.None;
            if (!TryCreateNode(
                    SafeCoreHirNodeKind.ReferenceType,
                    syntax.Span,
                    out NodeBuilder? node,
                    value: syntax.Lifetime,
                    flags: flags))
            {
                return -1;
            }

            try
            {
                AddChild(node, LowerType(syntax.Inner, requireBinding));
                return node.Id;
            }
            finally
            {
                Exit();
            }
        }

        private int LowerTupleType(SafeCoreTupleTypeSyntax syntax, bool requireBinding)
        {
            SafeCoreHirNodeModifiers flags = syntax.HasTrailingComma
                ? SafeCoreHirNodeModifiers.HasTrailingComma
                : SafeCoreHirNodeModifiers.None;
            if (!TryCreateNode(
                    SafeCoreHirNodeKind.TupleType,
                    syntax.Span,
                    out NodeBuilder? node,
                    flags: flags))
            {
                return -1;
            }

            try
            {
                for (var index = 0; index < syntax.Elements.Count && !_truncated; index++)
                {
                    AddChild(node, LowerType(syntax.Elements[index], requireBinding));
                }

                return node.Id;
            }
            finally
            {
                Exit();
            }
        }

        private int LowerArrayType(SafeCoreArrayTypeSyntax syntax, bool requireBinding)
        {
            if (!TryCreateNode(SafeCoreHirNodeKind.ArrayType, syntax.Span, out NodeBuilder? node))
            {
                return -1;
            }

            try
            {
                AddChild(node, LowerType(syntax.Element, requireBinding));
                AddChild(node, LowerExpression(syntax.Length));
                return node.Id;
            }
            finally
            {
                Exit();
            }
        }

        private int LowerSliceType(SafeCoreSliceTypeSyntax syntax, bool requireBinding)
        {
            if (!TryCreateNode(SafeCoreHirNodeKind.SliceType, syntax.Span, out NodeBuilder? node))
            {
                return -1;
            }

            try
            {
                AddChild(node, LowerType(syntax.Element, requireBinding));
                return node.Id;
            }
            finally
            {
                Exit();
            }
        }

        private void LowerAttributes(
            IReadOnlyList<SafeCoreAttributeSyntax> attributes,
            NodeBuilder parent)
        {
            for (var index = 0; index < attributes.Count && !_truncated; index++)
            {
                SafeCoreAttributeSyntax attribute = attributes[index];
                SafeCoreHirNodeModifiers flags = attribute.IsInner
                    ? SafeCoreHirNodeModifiers.InnerAttribute
                    : SafeCoreHirNodeModifiers.None;
                if (attribute.IsDocumentation) flags |= SafeCoreHirNodeModifiers.DocumentationAttribute;
                AddChild(parent, LowerLeaf(
                    SafeCoreHirNodeKind.Attribute,
                    attribute.Span,
                    attribute.Path,
                    attribute.ArgumentsText,
                    flags));
            }
        }

        private void LowerGenericParameters(
            IReadOnlyList<SafeCoreGenericParameterSyntax> parameters,
            NodeBuilder parent,
            string? scopePath = null)
        {
            for (var index = 0; index < parameters.Count && !_truncated; index++)
            {
                AddChild(parent, LowerGenericParameter(parameters[index], scopePath));
            }
        }

        private int LowerLeaf(
            SafeCoreHirNodeKind kind,
            TextSpan span,
            string? name = null,
            string? value = null,
            SafeCoreHirNodeModifiers flags = SafeCoreHirNodeModifiers.None,
            SafeCoreSymbol? declaredSymbol = null,
            SafeCoreSymbol? referencedSymbol = null)
        {
            if (!TryCreateNode(
                    kind,
                    span,
                    out NodeBuilder? node,
                    name,
                    value,
                    flags,
                    declaredSymbol,
                    referencedSymbol))
            {
                return -1;
            }

            try
            {
                return node.Id;
            }
            finally
            {
                Exit();
            }
        }

        private bool TryCreateNode(
            SafeCoreHirNodeKind kind,
            TextSpan span,
            [NotNullWhen(true)]
            out NodeBuilder? node,
            string? name = null,
            string? value = null,
            SafeCoreHirNodeModifiers flags = SafeCoreHirNodeModifiers.None,
            SafeCoreSymbol? declaredSymbol = null,
            SafeCoreSymbol? referencedSymbol = null)
        {
            node = null;
            if (!Enter(span))
            {
                return false;
            }

            if (_nodes.Count >= _options.MaximumNodes)
            {
                StopLimit(span);
                Exit();
                return false;
            }

            node = new NodeBuilder(
                _nodes.Count,
                kind,
                span,
                name,
                value,
                flags,
                declaredSymbol,
                referencedSymbol);
            _nodes.Add(node);
            return true;
        }

        private SafeCoreSymbol? FindDeclaration(
            TextSpan span,
            SafeCoreSymbolKind kind,
            string expectedName,
            string? scopePath = null)
        {
            if (!Step(span))
            {
                return null;
            }

            var key = new DeclarationKey(span, kind);
            string semanticName = NormalizeIdentifier(expectedName);
            if (_declarations.TryGetValue(key, out List<SafeCoreSymbol>? candidates))
            {
                SafeCoreSymbol? match = null;
                for (var index = 0; index < candidates.Count; index++)
                {
                    SafeCoreSymbol candidate = candidates[index];
                    if (!Step(span))
                    {
                        return null;
                    }

                    if (!string.Equals(candidate.Name, semanticName, StringComparison.Ordinal) ||
                        scopePath is not null && !string.Equals(candidate.ScopePath, scopePath, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (match is not null)
                    {
                        match = null;
                        break;
                    }

                    match = candidate;
                }

                if (match is not null)
                {
                    return match;
                }
            }

            AddDiagnostic(
                SafeCoreHirDiagnosticCodes.MissingDeclaration,
                $"Could not bind the {kind} declaration '{expectedName}' while lowering HIR.",
                span);
            return null;
        }

        private SafeCoreSymbol? FindReference(string path, TextSpan span, bool allowBuiltIn = false)
        {
            if (!Step(span))
            {
                return null;
            }

            var key = new ReferenceKey(span, path);
            if (_references.TryGetValue(key, out List<SafeCorePathResolution>? candidates) &&
                candidates.Count > 0 &&
                candidates[0].Status == SafeCoreNameResolutionStatus.Resolved &&
                (candidates[0].Symbol is not null || allowBuiltIn))
            {
                // A normalized receiver reuses the impl target's source span.
                // Multiple resolutions are valid only if every occurrence binds
                // to exactly the same symbol; never guess by an unqualified name.
                SafeCoreSymbol? symbol = candidates[0].Symbol;
                bool consistent = true;
                for (int index = 1; index < candidates.Count; index++)
                {
                    if (!Step(span)) return null;
                    consistent &= candidates[index].Status == SafeCoreNameResolutionStatus.Resolved &&
                        candidates[index].Symbol == symbol;
                }
                if (consistent) return symbol;
            }

            AddDiagnostic(
                SafeCoreHirDiagnosticCodes.MissingReference,
                $"Could not bind the path '{path}' while lowering HIR.",
                span);
            return null;
        }

        private int Unsupported(TextSpan span, string category)
        {
            AddDiagnostic(
                SafeCoreHirDiagnosticCodes.UnsupportedNode,
                $"The safe-core HIR prototype cannot lower this {category} node.",
                span);
            return -1;
        }

        private bool Enter(TextSpan span)
        {
            if (_truncated || _depth >= _options.MaximumNestingDepth || !Step(span))
            {
                if (!_truncated)
                {
                    StopLimit(span);
                }

                return false;
            }

            _depth++;
            return true;
        }

        private void Exit()
        {
            if (_depth > 0)
            {
                _depth--;
            }
        }

        private bool Step(TextSpan span)
        {
            _options.CancellationToken.ThrowIfCancellationRequested();
            if (Stopwatch.GetElapsedTime(_startedAt) >= _options.Timeout)
            {
                StopLimit(span);
                return false;
            }
            if (_truncated)
            {
                return false;
            }

            _operations++;
            if (_operations <= _options.MaximumOperations)
            {
                return true;
            }

            StopLimit(span);
            return false;
        }

        private void StopLimit(TextSpan span)
        {
            _truncated = true;
            if (_limitReported)
            {
                return;
            }

            _limitReported = true;
            AddDiagnosticCore(
                SafeCoreHirDiagnosticCodes.LimitReached,
                "Safe-core HIR lowering stopped after reaching a configured safety limit.",
                span);
        }

        private void AddDiagnostic(string code, string message, TextSpan span)
        {
            if (_diagnostics.Count >= _options.MaximumDiagnostics - 1)
            {
                StopLimit(span);
                return;
            }

            AddDiagnosticCore(code, message, span);
        }

        private void AddDiagnosticCore(string code, string message, TextSpan span)
        {
            if (_diagnostics.Count >= _options.MaximumDiagnostics)
            {
                return;
            }

            _diagnostics.Add(new Diagnostic(
                code,
                LimitText(message ?? string.Empty, _options.MaximumDiagnosticMessageLength),
                span));
        }

        private static void AddChild(NodeBuilder parent, int childId)
        {
            if (childId >= 0)
            {
                parent.ChildIds.Add(childId);
            }
        }

        private static SafeCoreHirNodeModifiers VisibilityFlag(bool isPublic) => isPublic
            ? SafeCoreHirNodeModifiers.Public
            : SafeCoreHirNodeModifiers.None;

        private static string GetLastPathSegment(string path)
        {
            int separator = path.LastIndexOf("::", StringComparison.Ordinal);
            return separator < 0 ? path : path[(separator + 2)..];
        }

        private static string NormalizeIdentifier(string name)
        {
            string value = name.StartsWith("r#", StringComparison.Ordinal) ? name[2..] : name;
            return value.IsNormalized(NormalizationForm.FormC)
                ? value
                : value.Normalize(NormalizationForm.FormC);
        }

        private sealed class NodeBuilder
        {
            public NodeBuilder(
                int id,
                SafeCoreHirNodeKind kind,
                TextSpan span,
                string? name,
                string? value,
                SafeCoreHirNodeModifiers flags,
                SafeCoreSymbol? declaredSymbol,
                SafeCoreSymbol? referencedSymbol)
            {
                Id = id;
                Kind = kind;
                Span = span;
                Name = name;
                Value = value;
                Flags = flags;
                DeclaredSymbol = declaredSymbol;
                ReferencedSymbol = referencedSymbol;
            }

            public int Id { get; }
            public SafeCoreHirNodeKind Kind { get; }
            public TextSpan Span { get; }
            public string? Name { get; }
            public string? Value { get; }
            public SafeCoreHirNodeModifiers Flags { get; }
            public SafeCoreSymbol? DeclaredSymbol { get; }
            public SafeCoreSymbol? ReferencedSymbol { get; }
            public List<int> ChildIds { get; } = [];
        }

        private readonly record struct DeclarationKey(TextSpan Span, SafeCoreSymbolKind Kind);

        private readonly record struct ReferenceKey(TextSpan Span, string Path);
    }
}
