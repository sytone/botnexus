using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace BotNexus.Architecture.Tests.QualityRatchets;

/// <summary>
/// Detects public or internal methods and constructors that take a safety dependency (a
/// <c>*Validator</c>, <c>*Policy</c>, <c>*Guard</c> or <c>IValidateOptions&lt;T&gt;</c>) as an
/// optional parameter defaulting to <c>null</c>. A caller that forgets the argument silently gets
/// no validation, which is a fail-open default.
/// </summary>
internal static class FailOpenOptionalValidatorDetector
{
    private static readonly string[] SafetySuffixes = ["Validator", "Policy", "Guard"];

    // "Policy" also names tuning and result data that has a safe built-in default: how often to
    // retry, when a run counts as complete, how fast memories decay. Those qualifiers mark a
    // policy that governs behaviour, not access, so omitting it cannot open a gate. Any other
    // *Policy stays a safety dependency, so an unknown policy fails closed.
    private static readonly string[] TuningPolicyQualifiers =
        ["Retry", "Backoff", "Timeout", "Completion", "Progress", "Decay", "Eviction", "Throttle"];

    /// <summary>Finds every optional, null-defaulted safety-dependency parameter in <paramref name="root"/>.</summary>
    public static IReadOnlyList<RatchetSite> Find(SyntaxNode root)
    {
        var sites = new List<RatchetSite>();
        foreach (var parameter in root.DescendantNodes().OfType<ParameterSyntax>())
        {
            if (parameter.Type is null || parameter.Default is not { } defaultClause || !DefaultsToNull(defaultClause))
                continue;

            if (parameter.Parent?.Parent is not { } owner || !IsReachableFromOtherTypes(owner))
                continue;

            // Classify the type an alias names: "using PathCheck = IPathValidator;" must not hide it.
            var typeName = SimpleTypeName(UsingAliases.Expand(parameter.Type));
            if (!IsSafetyDependency(typeName))
                continue;

            sites.Add(new RatchetSite(
                QualityRatchet.LineOf(parameter),
                $"{OwnerName(owner)}({parameter.Type} {parameter.Identifier.ValueText} = {defaultClause.Value})"));
        }

        return sites;
    }

    /// <summary>True for the type names the rule treats as safety dependencies.</summary>
    public static bool IsSafetyDependency(string simpleTypeName) =>
        simpleTypeName == "IValidateOptions"
        || (SafetySuffixes.Any(suffix =>
                simpleTypeName.Length > suffix.Length && simpleTypeName.EndsWith(suffix, StringComparison.Ordinal))
            && !IsTuningPolicy(simpleTypeName));

    private static bool IsTuningPolicy(string simpleTypeName) =>
        simpleTypeName.EndsWith("Policy", StringComparison.Ordinal)
        && TuningPolicyQualifiers.Any(qualifier => simpleTypeName.EndsWith(qualifier + "Policy", StringComparison.Ordinal));

    private static bool DefaultsToNull(EqualsValueClauseSyntax clause) =>
        clause.Value is DefaultExpressionSyntax
        || clause.Value is LiteralExpressionSyntax literal
            && (literal.IsKind(SyntaxKind.NullLiteralExpression) || literal.IsKind(SyntaxKind.DefaultLiteralExpression));

    // Methods, constructors and primary constructors only. Lambdas, local functions and
    // delegates are not dependency-injection seams.
    private static bool IsReachableFromOtherTypes(SyntaxNode owner) => owner switch
    {
        MethodDeclarationSyntax method => IsAccessible(method.Modifiers, method.Parent) && ContainersAccessible(method.Parent),
        ConstructorDeclarationSyntax ctor => IsAccessible(ctor.Modifiers, ctor.Parent) && ContainersAccessible(ctor.Parent),
        TypeDeclarationSyntax type => ContainersAccessible(type),
        _ => false,
    };

    private static bool IsAccessible(SyntaxTokenList modifiers, SyntaxNode? container)
    {
        if (modifiers.Any(SyntaxKind.PublicKeyword) || modifiers.Any(SyntaxKind.InternalKeyword))
            return true;

        // Interface members are public unless declared otherwise.
        return container is InterfaceDeclarationSyntax && !modifiers.Any(SyntaxKind.PrivateKeyword);
    }

    // A member is only as reachable as its least accessible containing type. A top-level type
    // without modifiers is internal; a nested one is private.
    private static bool ContainersAccessible(SyntaxNode? node)
    {
        for (var current = node; current is not null; current = current.Parent)
        {
            if (current is not BaseTypeDeclarationSyntax type)
                continue;

            var modifiers = type.Modifiers;
            if (modifiers.Any(SyntaxKind.PrivateKeyword))
                return false;

            var nested = type.Parent is BaseTypeDeclarationSyntax;
            if (nested && !modifiers.Any(SyntaxKind.PublicKeyword) && !modifiers.Any(SyntaxKind.InternalKeyword)
                && !modifiers.Any(SyntaxKind.ProtectedKeyword))
            {
                return false;
            }
        }

        return true;
    }

    private static string SimpleTypeName(TypeSyntax type) => type switch
    {
        NullableTypeSyntax nullable => SimpleTypeName(nullable.ElementType),
        QualifiedNameSyntax qualified => SimpleTypeName(qualified.Right),
        AliasQualifiedNameSyntax alias => SimpleTypeName(alias.Name),
        GenericNameSyntax generic => generic.Identifier.ValueText,
        IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
        _ => type.ToString(),
    };

    private static string OwnerName(SyntaxNode owner) => owner switch
    {
        MethodDeclarationSyntax method => $"{ContainingTypeName(method)}.{method.Identifier.ValueText}",
        ConstructorDeclarationSyntax ctor => $"{ctor.Identifier.ValueText}..ctor",
        TypeDeclarationSyntax type => $"{type.Identifier.ValueText} primary ctor",
        _ => owner.Kind().ToString(),
    };

    private static string ContainingTypeName(SyntaxNode node) =>
        node.Ancestors().OfType<BaseTypeDeclarationSyntax>().FirstOrDefault()?.Identifier.ValueText ?? "?";
}
