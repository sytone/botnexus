using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace BotNexus.Architecture.Tests;

public sealed class GatewayExtensionRouteFenceArchitectureTests : ArchitectureTest
{
    [Fact]
    public void ApiHost_DoesNotHardCodeExtensionRoutes()
    {
        var extensionRoot = Path.Combine(Repository.SourceRoot, "extensions");
        const string prefix = "BotNexus.Extensions.";
        var names = Directory.GetDirectories(extensionRoot, prefix + "*")
            .Select(Path.GetFileName)
            .OfType<string>()
            .Select(name => name[prefix.Length..])
            .Select(name => name.StartsWith("Channels.", StringComparison.Ordinal)
                ? name["Channels.".Length..].Split('.')[0]
                : name.Split('.')[0])
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        names.ShouldContain("BlueBubbles");
        names.Count.ShouldBeGreaterThan(4);

        var apiRoot = Path.Combine(Repository.SourceRoot, "gateway", "BotNexus.Gateway.Api");
        var files = Directory.GetFiles(apiRoot, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj"))
            .ToList();
        files.ShouldContain(path => Path.GetFileName(path) == "GatewayAuthMiddleware.cs");
        var violations = files.SelectMany(path => ExtensionRoutes(File.ReadAllText(path), names,
                Path.GetFileName(path).Contains("Auth", StringComparison.OrdinalIgnoreCase))
            .Select(route => $"{Path.GetRelativePath(apiRoot, path)}: {route}")).ToList();
        violations.ShouldBeEmpty("Extension routes and their authentication belong in the extension, not the gateway host.");
    }

    [Fact]
    public void Detector_RecognizesExtensionRoutesWithoutMatchingCommentsOrOtherPaths()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Example" };
        ExtensionRoutes("""var route = "/example/webhook";""", names).ShouldHaveSingleItem();
        ExtensionRoutes("""var route = "/api/EXAMPLE/webhook";""", names).ShouldHaveSingleItem();
        ExtensionRoutes("""var route = $"/example/{id}";""", names).ShouldHaveSingleItem();
        ExtensionRoutes("""var channel = "example";""", names, authFile: true).ShouldHaveSingleItem();
        ExtensionRoutes("""// "/example/webhook" """, names).ShouldBeEmpty();
        ExtensionRoutes("""var route = "/api/examples";""", names).ShouldBeEmpty();
    }

    [Fact]
    public void GatewayAuth_HardCodedExemptionsRemainLimitedToPlatformRoutes()
    {
        var path = Path.Combine(Repository.SourceRoot, "gateway", "BotNexus.Gateway.Api", "GatewayAuthMiddleware.cs");
        var method = CSharpSyntaxTree.ParseText(File.ReadAllText(path)).GetRoot().DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(declaration => declaration.Identifier.ValueText == "ShouldSkipAuth");
        var paths = method.DescendantTokens()
            .Where(token => token.IsKind(SyntaxKind.StringLiteralToken))
            .Select(token => token.ValueText)
            .Where(value => value.StartsWith('/'))
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToArray();

        paths.ShouldBe([
            "/api/federation/cross-world",
            "/api/webhooks",
            "/api/webhooks/registrations",
            "/api/webhooks/runs",
            "/health",
            "/swagger"
        ], "Extensions must declare endpoint-owned authentication instead of adding gateway path exemptions.");
    }

    private static IReadOnlyList<string> ExtensionRoutes(string source, HashSet<string> extensionNames, bool authFile = false) =>
        CSharpSyntaxTree.ParseText(source).GetRoot().DescendantTokens()
            .Where(token => token.IsKind(SyntaxKind.StringLiteralToken) ||
                token.IsKind(SyntaxKind.InterpolatedStringTextToken))
            .Select(token => token.ValueText)
            .Where(value => (value.StartsWith('/') && value.Split('/', '?', '#').Any(extensionNames.Contains)) ||
                (authFile && extensionNames.Contains(value)))
            .ToList();
}
