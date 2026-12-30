using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace BotNexus.Architecture.Tests.QualityRatchets;

/// <summary>
/// Syntax-only resolution of type references to the source declarations they name, keyed by
/// fully qualified name with generic arity per segment (<c>Namespace.Outer`1.Inner</c>, the
/// shape of <see cref="Type.FullName"/> with <c>+</c> read as <c>.</c>), so <c>Base</c> and
/// <c>Base&lt;T&gt;</c> stay distinct. Without a compilation it applies C#'s lookup order
/// approximately: <c>using</c> aliases are expanded first, then enclosing types, then each
/// enclosing namespace from the innermost outwards followed by that declaration's
/// <c>using</c> imports, then the global namespace, file usings and <c>global using</c>s. The
/// first level with a match wins, so a local type shadows an imported one of the same name. When
/// nothing visible matches (a namespace the scan cannot see), every same-named declaration is
/// returned, so the ratchet over-reports rather than misses. Interfaces are indexed because they
/// can own polymorphism metadata and be serialised as a declared type.
/// </summary>
internal sealed class SourceTypeIndex
{
    private readonly Dictionary<string, List<TypeDeclarationSyntax>> _bySimpleName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<TypeDeclarationSyntax>> _byFullName = new(StringComparer.Ordinal);
    private readonly HashSet<string> _globalUsings = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TypeSyntax> _globalAliases = new(StringComparer.Ordinal);

    /// <summary>Indexes every type declared in <paramref name="roots"/>.</summary>
    public SourceTypeIndex(IReadOnlyList<SyntaxNode> roots)
    {
        Roots = roots;
        foreach (var root in roots)
        {
            if (root is CompilationUnitSyntax unit)
            {
                foreach (var directive in unit.Usings.Where(directive => directive.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword)))
                {
                    if (directive.Alias is null && directive.StaticKeyword.IsKind(SyntaxKind.None) && directive.NamespaceOrType is NameSyntax name)
                        _globalUsings.Add(QualifiedText(name));
                    else if (directive.Alias is { } alias)
                        _globalAliases[alias.Name.Identifier.ValueText] = directive.NamespaceOrType;
                }
            }

            foreach (var type in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
            {
                Add(_bySimpleName, Segment(type), type);
                Add(_byFullName, FullName(type), type);
            }
        }
    }

    /// <summary>The syntax roots the index was built from.</summary>
    public IReadOnlyList<SyntaxNode> Roots { get; }

    /// <summary>Every indexed declaration, partial declarations listed separately.</summary>
    public IEnumerable<TypeDeclarationSyntax> Declarations => _byFullName.Values.SelectMany(list => list);

    /// <summary>All partial declarations of the type with qualified name <paramref name="fullName"/>.</summary>
    public IEnumerable<TypeDeclarationSyntax> DeclarationsOf(string fullName) =>
        _byFullName.TryGetValue(fullName, out var list) ? list : [];

    /// <summary>
    /// Qualified names of the source types <paramref name="type"/> mentions, including generic
    /// arguments and array or nullable element types (<c>List&lt;Section&gt;?</c> yields
    /// <c>Section</c>).
    /// </summary>
    public IEnumerable<string> Resolve(TypeSyntax type)
    {
        foreach (var name in type.DescendantNodesAndSelf().OfType<NameSyntax>())
        {
            // Visit each written name once, at its outermost qualified form.
            if (name.Parent is QualifiedNameSyntax || name.Parent is AliasQualifiedNameSyntax)
                continue;
            if (name is not (SimpleNameSyntax or QualifiedNameSyntax or AliasQualifiedNameSyntax))
                continue;

            foreach (var resolved in ResolveName(name))
                yield return resolved;
        }
    }

    /// <summary>
    /// Qualified names of the source type <paramref name="type"/> itself names, ignoring its
    /// generic arguments (<c>Base&lt;Section&gt;</c> yields <c>Base`1</c> only); used to walk a
    /// base-type chain. More than one name means the lookup is ambiguous to syntax alone.
    /// </summary>
    public IEnumerable<string> ResolveOuter(TypeSyntax type) => type switch
    {
        NullableTypeSyntax nullable => ResolveOuter(nullable.ElementType),
        NameSyntax name => ResolveName(name),
        _ => [],
    };

    /// <summary>
    /// The qualified name of a declaration: namespace, then each containing type and the type
    /// itself, each with a <c>`arity</c> suffix when generic.
    /// </summary>
    public static string FullName(BaseTypeDeclarationSyntax type)
    {
        var ns = NamespaceOf(type);
        var types = string.Join('.', type.AncestorsAndSelf().OfType<BaseTypeDeclarationSyntax>().Reverse().Select(Segment));
        return ns.Length == 0 ? types : $"{ns}.{types}";
    }

    private static string Segment(BaseTypeDeclarationSyntax type) =>
        Segment(type.Identifier.ValueText, (type as TypeDeclarationSyntax)?.TypeParameterList?.Parameters.Count ?? 0);

    private static string Segment(string name, int arity) => arity == 0 ? name : $"{name}`{arity}";

    private IEnumerable<string> ResolveName(NameSyntax name)
    {
        var expanded = UsingAliases.Expand(name, _globalAliases) as NameSyntax ?? name;
        return ResolveWritten(WrittenParts(expanded), name);
    }

    private IEnumerable<string> ResolveWritten(IReadOnlyList<string> written, SyntaxNode site)
    {
        if (!_bySimpleName.TryGetValue(written[^1], out var sameName))
            return [];

        var suffix = string.Join('.', written);
        var candidates = sameName.Select(FullName)
            .Distinct(StringComparer.Ordinal)
            .Where(full => full == suffix || full.EndsWith("." + suffix, StringComparison.Ordinal))
            .ToList();
        if (candidates.Count <= 1)
            return candidates;

        foreach (var level in LookupLevels(site))
        {
            var found = candidates
                .Where(full => level.Contains(full.Length == suffix.Length ? string.Empty : full[..(full.Length - suffix.Length - 1)]))
                .ToList();
            if (found.Count > 0)
                return found;
        }

        return candidates;
    }

    // The prefixes a written name may be relative to, one set per lookup level in C#'s order.
    private IEnumerable<HashSet<string>> LookupLevels(SyntaxNode site)
    {
        foreach (var type in site.AncestorsAndSelf().OfType<BaseTypeDeclarationSyntax>())
            yield return new HashSet<string>(StringComparer.Ordinal) { FullName(type) };

        foreach (var declaration in site.Ancestors().OfType<BaseNamespaceDeclarationSyntax>())
        {
            var outer = NamespaceOf(declaration);
            var full = outer.Length == 0 ? QualifiedText(declaration.Name) : $"{outer}.{QualifiedText(declaration.Name)}";
            yield return new HashSet<string>(StringComparer.Ordinal) { full };
            yield return Imports(declaration.Usings);

            // "namespace A.B" also opens the implicit level A before the enclosing declaration.
            for (var prefix = Parent(full); prefix.Length > outer.Length; prefix = Parent(prefix))
                yield return new HashSet<string>(StringComparer.Ordinal) { prefix };
        }

        yield return new HashSet<string>(StringComparer.Ordinal) { string.Empty };
        var imports = site.SyntaxTree.GetRoot() is CompilationUnitSyntax unit ? Imports(unit.Usings) : [];
        imports.UnionWith(_globalUsings);
        yield return imports;
    }

    private static HashSet<string> Imports(SyntaxList<UsingDirectiveSyntax> usings) =>
        usings.Where(directive => directive.Alias is null && directive.StaticKeyword.IsKind(SyntaxKind.None))
            .Select(directive => directive.NamespaceOrType)
            .OfType<NameSyntax>()
            .Select(QualifiedText)
            .ToHashSet(StringComparer.Ordinal);

    private static string Parent(string name) =>
        name.Contains('.', StringComparison.Ordinal) ? name[..name.LastIndexOf('.')] : string.Empty;

    private static string NamespaceOf(SyntaxNode node) =>
        string.Join('.', node.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse().Select(declaration => QualifiedText(declaration.Name)));

    private static string QualifiedText(NameSyntax name) => string.Join('.', WrittenParts(name));

    // A written name split into segments, each generic segment carrying its arity; a
    // "global::" qualifier or an alias qualifier UsingAliases could not expand is dropped.
    private static List<string> WrittenParts(NameSyntax name) => name switch
    {
        QualifiedNameSyntax qualified => [.. WrittenParts(qualified.Left), .. WrittenParts(qualified.Right)],
        AliasQualifiedNameSyntax alias => WrittenParts(alias.Name),
        GenericNameSyntax generic => [Segment(generic.Identifier.ValueText, generic.TypeArgumentList.Arguments.Count)],
        SimpleNameSyntax simple => [simple.Identifier.ValueText],
        _ => [name.ToString()],
    };

    private static void Add(Dictionary<string, List<TypeDeclarationSyntax>> map, string key, TypeDeclarationSyntax type)
    {
        if (!map.TryGetValue(key, out var list))
            map[key] = list = [];
        list.Add(type);
    }
}

/// <summary>
/// Expands <c>using</c> aliases (<c>using Check = IPathValidator;</c>, <c>using Wire = N;</c>)
/// so detectors classify the type an alias names rather than the alias spelling.
/// </summary>
internal static class UsingAliases
{
    /// <summary>
    /// <paramref name="type"/> with a leading alias in scope replaced by its target: a bare alias
    /// (<c>Check</c>), an alias-qualified name (<c>Wire::Payload</c>) or a qualified name rooted
    /// at an alias (<c>Wire.Payload</c>). Nullable wrappers are unwrapped. Aliases declared in the
    /// same file are found by scope; <paramref name="globalAliases"/> supplies <c>global using</c>
    /// aliases from other files. Returns <paramref name="type"/> itself when nothing expands.
    /// </summary>
    public static TypeSyntax Expand(TypeSyntax type, IReadOnlyDictionary<string, TypeSyntax>? globalAliases = null)
    {
        if (type is NullableTypeSyntax nullable)
            return Expand(nullable.ElementType, globalAliases);

        var leftmost = type;
        while (leftmost is QualifiedNameSyntax qualified)
            leftmost = qualified.Left;

        string? prefix = leftmost switch
        {
            IdentifierNameSyntax identifier => Target(identifier.Identifier.ValueText, identifier, globalAliases)?.ToString(),
            AliasQualifiedNameSyntax { Alias.Identifier.ValueText: not "global" } aliased =>
                Target(aliased.Alias.Identifier.ValueText, aliased, globalAliases) is { } target ? $"{target}.{aliased.Name}" : null,
            _ => null,
        };
        if (prefix is null)
            return type;

        var rest = type.ToString()[leftmost.ToString().Length..];
        return SyntaxFactory.ParseTypeName(prefix + rest);
    }

    // The nearest alias in scope: namespace-level aliases shadow file-level ones, which shadow
    // global aliases declared elsewhere.
    private static TypeSyntax? Target(string alias, SyntaxNode site, IReadOnlyDictionary<string, TypeSyntax>? globalAliases)
    {
        foreach (var ancestor in site.Ancestors())
        {
            var usings = ancestor switch
            {
                CompilationUnitSyntax unit => unit.Usings,
                BaseNamespaceDeclarationSyntax declaration => declaration.Usings,
                _ => default,
            };

            foreach (var directive in usings)
            {
                if (directive.Alias?.Name.Identifier.ValueText == alias)
                    return directive.NamespaceOrType;
            }
        }

        return globalAliases?.GetValueOrDefault(alias);
    }
}
/// <summary>
/// Recovers the declared type of a value expression from syntax alone, for the shapes JSON call
/// sites use: <c>new T(...)</c>, casts, and identifiers bound to a parameter, a typed local, a
/// <c>var</c> local initialised with <c>new T(...)</c>, or a field or property of the enclosing
/// type. Anything else (a method result, an awaited call) is unresolved.
/// </summary>
internal static class ExpressionTypeResolver
{
    /// <summary>The written type of <paramref name="expression"/>, or <c>null</c> when syntax does not state it.</summary>
    public static TypeSyntax? DeclaredType(ExpressionSyntax expression) => expression switch
    {
        ObjectCreationExpressionSyntax creation => creation.Type,
        CastExpressionSyntax cast => cast.Type,
        ParenthesizedExpressionSyntax parenthesized => DeclaredType(parenthesized.Expression),
        IdentifierNameSyntax identifier => DeclaredTypeOf(identifier.Identifier.ValueText, identifier),
        MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax, Name: IdentifierNameSyntax member } =>
            MemberType(member.Identifier.ValueText, expression),
        _ => null,
    };

    private static TypeSyntax? DeclaredTypeOf(string name, SyntaxNode site)
    {
        foreach (var ancestor in site.Ancestors())
        {
            var parameter = ancestor switch
            {
                BaseMethodDeclarationSyntax method => method.ParameterList.Parameters.FirstOrDefault(p => p.Identifier.ValueText == name),
                LocalFunctionStatementSyntax local => local.ParameterList.Parameters.FirstOrDefault(p => p.Identifier.ValueText == name),
                ParenthesizedLambdaExpressionSyntax lambda => lambda.ParameterList.Parameters.FirstOrDefault(p => p.Identifier.ValueText == name),
                TypeDeclarationSyntax { ParameterList: { } primary } => primary.Parameters.FirstOrDefault(p => p.Identifier.ValueText == name),
                _ => null,
            };
            if (parameter?.Type is { } parameterType)
                return parameterType;

            if (IsLocalScope(ancestor))
            {
                // Only a local whose scope encloses the reference is visible: one declared in a
                // nested block that has already closed does not shadow the field or parameter.
                var local = ancestor.DescendantNodes()
                    .OfType<VariableDeclaratorSyntax>()
                    .LastOrDefault(declarator => declarator.Identifier.ValueText == name
                        && declarator.SpanStart < site.SpanStart
                        && declarator.Parent?.Parent is LocalDeclarationStatementSyntax or ForStatementSyntax or UsingStatementSyntax or FixedStatementSyntax
                        && ScopeOf(declarator) == ancestor);
                if (local?.Parent is VariableDeclarationSyntax declaration)
                {
                    if (!declaration.Type.IsVar)
                        return declaration.Type;

                    return local.Initializer?.Value is { } initializer ? DeclaredType(initializer) : null;
                }
            }

            if (ancestor is TypeDeclarationSyntax)
                return MemberType(name, site);
        }

        return null;
    }

    private static bool IsLocalScope(SyntaxNode node) =>
        node is BlockSyntax or SwitchSectionSyntax or ForStatementSyntax or UsingStatementSyntax or FixedStatementSyntax or CompilationUnitSyntax;

    private static SyntaxNode? ScopeOf(VariableDeclaratorSyntax declarator) => declarator.Ancestors().FirstOrDefault(IsLocalScope);

    private static TypeSyntax? MemberType(string name, SyntaxNode site)
    {
        var type = site.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault();
        if (type is null)
            return null;

        var property = type.Members.OfType<PropertyDeclarationSyntax>().FirstOrDefault(p => p.Identifier.ValueText == name);
        if (property is not null)
            return property.Type;

        return type.Members.OfType<FieldDeclarationSyntax>()
            .FirstOrDefault(field => field.Declaration.Variables.Any(variable => variable.Identifier.ValueText == name))
            ?.Declaration.Type;
    }
}
