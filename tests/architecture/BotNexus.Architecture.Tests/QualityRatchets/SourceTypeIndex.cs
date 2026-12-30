using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace BotNexus.Architecture.Tests.QualityRatchets;

/// <summary>
/// Syntax-only resolution of type references to the source declarations they name, keyed by
/// fully qualified name (<c>Namespace.Outer.Inner</c>). Without a compilation it applies C#'s
/// lookup rules approximately: a reference resolves to the declarations whose qualified name ends
/// with the written name and whose remaining prefix is visible from the reference site (an
/// enclosing namespace, an enclosing type, a <c>using</c> in scope, or a <c>global using</c>).
/// Same-named types in unrelated namespaces therefore stay distinct. A <c>using</c> alias in
/// scope (file, namespace or global) is expanded to its target before lookup. When nothing
/// visible matches (a namespace the scan cannot see), every same-named declaration is returned,
/// so the ratchet over-reports rather than misses.
/// </summary>
internal sealed class SourceTypeIndex
{
    private readonly Dictionary<string, List<TypeDeclarationSyntax>> _bySimpleName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<TypeDeclarationSyntax>> _byFullName = new(StringComparer.Ordinal);
    private readonly HashSet<string> _globalUsings = new(StringComparer.Ordinal);
    private readonly Dictionary<string, NameSyntax> _globalAliases = new(StringComparer.Ordinal);

    /// <summary>Indexes every non-interface type declared in <paramref name="roots"/>.</summary>
    public SourceTypeIndex(IReadOnlyList<SyntaxNode> roots)
    {
        Roots = roots;
        foreach (var root in roots)
        {
            if (root is CompilationUnitSyntax unit)
            {
                foreach (var directive in unit.Usings.Where(directive => directive.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword)))
                {
                    if (directive.Alias is null && directive.StaticKeyword.IsKind(SyntaxKind.None) && directive.Name is { } name)
                        _globalUsings.Add(name.ToString());
                    else if (directive.Alias is { } alias && directive.NamespaceOrType is NameSyntax target)
                        _globalAliases[alias.Name.Identifier.ValueText] = target;
                }
            }

            foreach (var type in root.DescendantNodes().OfType<TypeDeclarationSyntax>().Where(type => type is not InterfaceDeclarationSyntax))
            {
                Add(_bySimpleName, type.Identifier.ValueText, type);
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

            foreach (var resolved in ResolveWritten(WrittenParts(name), type))
                yield return resolved;
        }
    }

    /// <summary>
    /// Qualified names of the source type <paramref name="type"/> itself names, ignoring its
    /// generic arguments (<c>Base&lt;Section&gt;</c> yields <c>Base</c> only); used to walk a
    /// base-type chain.
    /// </summary>
    public IEnumerable<string> ResolveOuter(TypeSyntax type) => type switch
    {
        NullableTypeSyntax nullable => ResolveOuter(nullable.ElementType),
        NameSyntax name => ResolveWritten(WrittenParts(name), type),
        _ => [],
    };

    /// <summary>The qualified name of a declaration: namespace, containing types and its own name.</summary>
    public static string FullName(BaseTypeDeclarationSyntax type)
    {
        var ns = NamespaceOf(type);
        var display = SecretPrintingDetector.DisplayName(type);
        return ns.Length == 0 ? display : $"{ns}.{display}";
    }

    private IEnumerable<string> ResolveWritten(IReadOnlyList<string> written, SyntaxNode site)
    {
        if (AliasTarget(written[0], site) is { } target)
            written = [.. WrittenParts(target), .. written.Skip(1)];

        if (!_bySimpleName.TryGetValue(written[^1], out var sameName))
            return [];

        var suffix = string.Join('.', written);
        var candidates = sameName.Select(FullName)
            .Distinct(StringComparer.Ordinal)
            .Where(full => full == suffix || full.EndsWith("." + suffix, StringComparison.Ordinal))
            .ToList();
        if (written.Count > 1 && candidates.Contains(suffix))
            return [suffix];
        if (candidates.Count <= 1)
            return candidates;

        var visible = VisiblePrefixes(site);
        var resolved = candidates
            .Where(full => visible.Contains(full.Length == suffix.Length ? string.Empty : full[..(full.Length - suffix.Length - 1)]))
            .ToList();
        return resolved.Count > 0 ? resolved : candidates;
    }

    // Prefixes a written name may be relative to at the site: the global namespace, each
    // enclosing namespace and type, and the namespaces imported by usings in scope.
    private HashSet<string> VisiblePrefixes(SyntaxNode site)
    {
        var visible = new HashSet<string>(_globalUsings, StringComparer.Ordinal) { string.Empty };
        var ns = NamespaceOf(site);
        for (var prefix = ns; prefix.Length > 0; prefix = prefix.Contains('.', StringComparison.Ordinal) ? prefix[..prefix.LastIndexOf('.')] : string.Empty)
            visible.Add(prefix);

        foreach (var type in site.AncestorsAndSelf().OfType<BaseTypeDeclarationSyntax>())
            visible.Add(FullName(type));

        foreach (var ancestor in site.AncestorsAndSelf())
        {
            var usings = ancestor switch
            {
                CompilationUnitSyntax unit => unit.Usings,
                BaseNamespaceDeclarationSyntax declaration => declaration.Usings,
                _ => default,
            };

            foreach (var directive in usings)
            {
                if (directive.Alias is null && directive.StaticKeyword.IsKind(SyntaxKind.None) && directive.Name is { } name)
                    visible.Add(name.ToString());
            }
        }

        return visible;
    }

    // The nearest using alias named alias in scope at the site: namespace-level aliases shadow
    // file-level ones, which shadow global ones.
    private NameSyntax? AliasTarget(string alias, SyntaxNode site)
    {
        foreach (var ancestor in site.AncestorsAndSelf())
        {
            var usings = ancestor switch
            {
                CompilationUnitSyntax unit => unit.Usings,
                BaseNamespaceDeclarationSyntax declaration => declaration.Usings,
                _ => default,
            };

            foreach (var directive in usings)
            {
                if (directive.Alias?.Name.Identifier.ValueText == alias && directive.NamespaceOrType is NameSyntax target)
                    return target;
            }
        }

        return _globalAliases.GetValueOrDefault(alias);
    }

    private static string NamespaceOf(SyntaxNode node) =>
        string.Join('.', node.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse().Select(declaration => declaration.Name.ToString()));

    private static List<string> WrittenParts(NameSyntax name) => name switch
    {
        QualifiedNameSyntax qualified => [.. WrittenParts(qualified.Left), qualified.Right.Identifier.ValueText],
        AliasQualifiedNameSyntax alias => [alias.Name.Identifier.ValueText],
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
