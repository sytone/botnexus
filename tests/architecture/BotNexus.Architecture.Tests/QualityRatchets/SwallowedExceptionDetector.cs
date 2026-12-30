using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace BotNexus.Architecture.Tests.QualityRatchets;

/// <summary>
/// Detects catch clauses that swallow every exception without trace: a bare <c>catch</c> or
/// <c>catch (Exception)</c> with no filter whose body is empty, or whose only statement leaves
/// with a default value (<c>return;</c>, <c>return null;</c>, <c>return default;</c>,
/// <c>return new X();</c>, an empty collection or string, <c>continue;</c>, <c>break;</c>).
/// </summary>
/// <remarks>
/// A catch that names a specific exception type, has a <c>when</c> filter, rethrows, logs, or
/// returns anything else (including <c>false</c> or a result carrying the error) is out of scope:
/// those are deliberate decisions a reviewer can read. Detection is syntactic and pragmatic, not
/// a data-flow proof.
/// </remarks>
internal static class SwallowedExceptionDetector
{
    private static readonly HashSet<string> EmptyFactories = new(StringComparer.Ordinal)
    {
        "Array.Empty", "Enumerable.Empty", "ImmutableArray.Empty", "Task.CompletedTask", "ValueTask.CompletedTask",
        "string.Empty", "String.Empty",
    };

    /// <summary>Finds every catch clause in <paramref name="root"/> that swallows all exceptions silently.</summary>
    public static IReadOnlyList<RatchetSite> Find(SyntaxNode root)
    {
        var sites = new List<RatchetSite>();
        foreach (var clause in root.DescendantNodes().OfType<CatchClauseSyntax>())
        {
            if (clause.Filter is not null || !CatchesEverything(clause.Declaration))
                continue;

            var header = clause.Declaration is null ? "catch" : $"catch ({clause.Declaration.Type})";
            var statements = clause.Block.Statements;
            if (statements.Count == 0)
                sites.Add(new RatchetSite(QualityRatchet.LineOf(clause), $"{header} {{ }}"));
            else if (statements.Count == 1 && IsSilentExit(statements[0]))
                sites.Add(new RatchetSite(QualityRatchet.LineOf(clause), $"{header} {{ {statements[0]} }}"));
        }

        return sites;
    }

    // An alias ("using AnyError = System.Exception;") is classified by the type it names.
    private static bool CatchesEverything(CatchDeclarationSyntax? declaration) =>
        declaration is null
        || UsingAliases.Expand(declaration.Type).ToString() is "Exception" or "System.Exception" or "global::System.Exception";

    private static bool IsSilentExit(StatementSyntax statement) => statement switch
    {
        ContinueStatementSyntax or BreakStatementSyntax => true,
        ReturnStatementSyntax { Expression: null } => true,
        ReturnStatementSyntax { Expression: { } value } => IsDefaultValue(value),
        _ => false,
    };

    // (null), null! and default! are still defaults: parentheses and the null-forgiving operator
    // change nothing at runtime.
    private static bool IsDefaultValue(ExpressionSyntax value) => value switch
    {
        ParenthesizedExpressionSyntax parenthesized => IsDefaultValue(parenthesized.Expression),
        PostfixUnaryExpressionSyntax postfix when postfix.IsKind(SyntaxKind.SuppressNullableWarningExpression) => IsDefaultValue(postfix.Operand),
        LiteralExpressionSyntax literal => literal.Kind() is SyntaxKind.NullLiteralExpression
            or SyntaxKind.DefaultLiteralExpression
            || (literal.IsKind(SyntaxKind.StringLiteralExpression) && literal.Token.ValueText.Length == 0),
        DefaultExpressionSyntax => true,
        CollectionExpressionSyntax collection => collection.Elements.Count == 0,
        ObjectCreationExpressionSyntax creation => IsEmptyCreation(creation.ArgumentList, creation.Initializer),
        ImplicitObjectCreationExpressionSyntax creation => IsEmptyCreation(creation.ArgumentList, creation.Initializer),
        ArrayCreationExpressionSyntax array => array.Initializer is { Expressions.Count: 0 }
            || (array.Initializer is null && array.Type.RankSpecifiers is [{ Sizes: [LiteralExpressionSyntax { Token.ValueText: "0" }] }]),
        MemberAccessExpressionSyntax member => EmptyFactories.Contains(Unqualified(member)),
        InvocationExpressionSyntax { ArgumentList.Arguments.Count: 0, Expression: MemberAccessExpressionSyntax member } =>
            EmptyFactories.Contains(Unqualified(member)),
        _ => false,
    };

    private static bool IsEmptyCreation(ArgumentListSyntax? arguments, InitializerExpressionSyntax? initializer) =>
        (arguments is null || arguments.Arguments.Count == 0) && (initializer is null || initializer.Expressions.Count == 0);

    // "System.Array.Empty<T>" -> "Array.Empty"; generic arguments do not change the meaning.
    private static string Unqualified(MemberAccessExpressionSyntax member)
    {
        var receiver = member.Expression switch
        {
            MemberAccessExpressionSyntax inner => inner.Name.Identifier.ValueText,
            PredefinedTypeSyntax predefined => predefined.Keyword.ValueText,
            SimpleNameSyntax name => name.Identifier.ValueText,
            _ => member.Expression.ToString(),
        };

        return $"{receiver}.{member.Name.Identifier.ValueText}";
    }
}
