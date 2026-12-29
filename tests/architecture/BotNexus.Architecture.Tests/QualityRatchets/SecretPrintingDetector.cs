using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace BotNexus.Architecture.Tests.QualityRatchets;

/// <summary>
/// Decides whether a member name denotes a secret value (a token, password, API key, client
/// secret or credential) rather than metadata about one (<c>TokenCount</c>, <c>MaxTokens</c>,
/// <c>ApiKeyEnvVar</c>, <c>SecretName</c>, <c>CredentialId</c>).
/// </summary>
internal static class SecretMemberName
{
    private static readonly Regex Words = new(@"[A-Z]+(?![a-z])|[A-Z]?[a-z]+|\d+", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly HashSet<string> SecretWords = new(StringComparer.Ordinal)
    {
        "token", "secret", "password", "passwd", "passphrase", "apikey", "credential", "credentials",
    };

    // A trailing word that makes the member describe a secret instead of holding one. Plural
    // "tokens" is absent from SecretWords, which already excludes MaxTokens and InputTokens.
    private static readonly HashSet<string> MetadataWords = new(StringComparer.Ordinal)
    {
        "at", "budget", "configured", "count", "description", "display", "endpoint", "env", "environment",
        "expiration", "expires", "expiry", "field", "file", "fingerprint", "format", "hash", "header", "hint",
        "id", "ids", "kind", "label", "length", "lifetime", "limit", "location", "mode", "name", "names",
        "options", "path", "policy", "prefix", "present", "provider", "ref", "reference", "required", "scope",
        "scopes", "source", "state", "status", "store", "suffix", "ttl", "type", "uri", "url", "usage", "var",
        "variable", "estimate", "estimator", "key", "keys",
    };

    // "token" also names opaque coordination values that grant nothing: a fencing or claim
    // token, a concurrency token, a paging or sync cursor, a model's wire token.
    private static readonly HashSet<string> NonSecretTokenQualifiers = new(StringComparer.Ordinal)
    {
        "batch", "cancellation", "change", "claim", "concurrency", "content", "continuation", "correlation", "cursor",
        "delta", "end", "etag", "fencing", "idempotency", "lease", "next", "page", "paging", "resume", "since", "start",
        "stop", "sync", "wire",
    };

    /// <summary>True when <paramref name="name"/> names a member that holds a secret value.</summary>
    public static bool IsSecret(string name)
    {
        var words = Split(name);
        var secretWord = false;
        for (var i = 0; i < words.Count; i++)
        {
            if (SecretWords.Contains(words[i])
                && !(words[i] == "token" && i > 0 && NonSecretTokenQualifiers.Contains(words[i - 1])))
            {
                secretWord = true;
            }
        }

        if (!secretWord)
            return false;

        // "ApiKey" and "SecretKey" end in "key" but hold the secret; any other trailing "key"
        // ("TokenKey", "CredentialKey") is a lookup key, which is metadata.
        var last = words[^1];
        if (last == "apikey" || (last == "key" && words.Count > 1 && words[^2] == "secret"))
            return true;

        return !MetadataWords.Contains(last);
    }

    private static List<string> Split(string name)
    {
        var words = Words.Matches(name.Replace("_", " ", StringComparison.Ordinal))
            .Select(match => match.Value.ToLowerInvariant())
            .ToList();

        // Collapse "api" "key" into one word so ApiKey and API_KEY read the same.
        for (var i = 0; i < words.Count - 1; i++)
        {
            if (words[i] == "api" && words[i + 1] == "key")
            {
                words[i] = "apikey";
                words.RemoveAt(i + 1);
            }
        }

        return words;
    }
}

/// <summary>
/// One public string member with a secret-bearing name, declared either as a positional record
/// parameter or as a property or field.
/// </summary>
internal sealed record SecretMember(string TypeName, string MemberName, int Line, SyntaxList<AttributeListSyntax> Attributes);

/// <summary>
/// Source detectors for the secret-printing rule: a record's compiler-generated
/// <c>ToString</c>/<c>PrintMembers</c> prints every public property, so a record holding a secret
/// as a <c>string</c> prints it in logs, exceptions and interpolation; and a JSON-serialised type
/// writes it to every response or file it is serialised into.
/// </summary>
internal static class SecretPrintingDetector
{
    private static readonly HashSet<string> JsonMemberAttributes = new(StringComparer.Ordinal)
    {
        "JsonPropertyName", "JsonInclude", "JsonPropertyOrder", "JsonRequired", "JsonExtensionData", "JsonIgnore",
        "JsonConverter",
    };

    private static readonly HashSet<string> JsonTypeAttributes = new(StringComparer.Ordinal)
    {
        "JsonConverter", "JsonDerivedType", "JsonPolymorphic", "JsonUnmappedMemberHandling", "JsonObjectCreationHandling",
    };

    private static readonly HashSet<string> JsonGenericCalls = new(StringComparer.Ordinal)
    {
        "Serialize", "SerializeAsync", "SerializeToUtf8Bytes", "SerializeToElement", "SerializeToNode", "SerializeToDocument",
        "Deserialize", "DeserializeAsync", "ReadFromJsonAsync", "GetFromJsonAsync", "PostAsJsonAsync", "PutAsJsonAsync",
        "PatchAsJsonAsync", "WriteAsJsonAsync",
    };

    /// <summary>
    /// Keys (containing-type chain plus name) of records that print through a hand-written
    /// <c>PrintMembers</c> or <c>ToString</c>, across all partial declarations in <paramref name="roots"/>.
    /// </summary>
    public static IReadOnlySet<string> RecordsWithCustomPrinting(IEnumerable<SyntaxNode> roots) =>
        roots.SelectMany(root => root.DescendantNodes().OfType<RecordDeclarationSyntax>())
            .Where(record => record.Members.OfType<MethodDeclarationSyntax>().Any(IsPrintingOverride))
            .Select(TypeKey)
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// Simple names of types the source treats as JSON payloads: named in a
    /// <c>[JsonSerializable(typeof(...))]</c> context, used as the type argument of a
    /// System.Text.Json / HttpClient JSON call, or carrying JSON attributes of their own; closed
    /// over the types of their public properties, because serialising a configuration root
    /// serialises every nested section it holds.
    /// </summary>
    public static IReadOnlySet<string> JsonSerialisedTypeNames(IEnumerable<SyntaxNode> roots)
    {
        var rootList = roots.ToList();
        var names = new HashSet<string>(StringComparer.Ordinal);
        var declarations = new Dictionary<string, List<TypeDeclarationSyntax>>(StringComparer.Ordinal);
        foreach (var type in rootList.SelectMany(root => root.DescendantNodes().OfType<TypeDeclarationSyntax>()))
        {
            if (type is InterfaceDeclarationSyntax)
                continue;

            if (!declarations.TryGetValue(type.Identifier.ValueText, out var list))
                declarations[type.Identifier.ValueText] = list = [];
            list.Add(type);
            if (HasJsonAttributes(type))
                names.Add(type.Identifier.ValueText);
        }

        foreach (var root in rootList)
        {
            foreach (var attribute in root.DescendantNodes().OfType<AttributeSyntax>())
            {
                if (AttributeName(attribute) != "JsonSerializable")
                    continue;

                foreach (var typeOf in attribute.DescendantNodes().OfType<TypeOfExpressionSyntax>())
                    AddTypeNames(typeOf.Type, names);
            }

            foreach (var generic in root.DescendantNodes().OfType<GenericNameSyntax>())
            {
                var call = generic.Parent is MemberAccessExpressionSyntax member && member.Name == generic
                    ? generic.Identifier.ValueText
                    : generic.Parent is InvocationExpressionSyntax ? generic.Identifier.ValueText : null;
                if (call is not null && JsonGenericCalls.Contains(call))
                {
                    foreach (var argument in generic.TypeArgumentList.Arguments)
                        AddTypeNames(argument, names);
                }
            }
        }

        var pending = new Queue<string>(names);
        while (pending.Count > 0)
        {
            if (!declarations.TryGetValue(pending.Dequeue(), out var types))
                continue;

            foreach (var type in types)
            {
                var memberTypes = type.Members.OfType<PropertyDeclarationSyntax>()
                    .Where(property => IsPublicInstance(property.Modifiers, type))
                    .Select(property => property.Type)
                    .Concat(type is RecordDeclarationSyntax { ParameterList: { } positional }
                        ? positional.Parameters.Select(parameter => parameter.Type).OfType<TypeSyntax>()
                        : []);
                var discovered = new HashSet<string>(StringComparer.Ordinal);
                foreach (var memberType in memberTypes)
                    AddTypeNames(memberType, discovered);

                foreach (var name in discovered.Where(names.Add))
                    pending.Enqueue(name);
            }
        }

        return names;
    }

    /// <summary>
    /// Rule 1a: public string secret members of records that print through the compiler-generated
    /// <c>ToString</c>.
    /// </summary>
    public static IReadOnlyList<RatchetSite> FindPrintedSecrets(SyntaxNode root, IReadOnlySet<string> customPrinting)
    {
        var sites = new List<RatchetSite>();
        foreach (var record in root.DescendantNodes().OfType<RecordDeclarationSyntax>())
        {
            if (customPrinting.Contains(TypeKey(record)))
                continue;

            foreach (var member in PublicSecretMembers(record))
                sites.Add(new RatchetSite(member.Line, $"{member.TypeName}.{member.MemberName} is printed by the generated ToString"));
        }

        return sites;
    }

    /// <summary>
    /// Rule 1b: public string secret members without <c>[JsonIgnore]</c> on types that are
    /// JSON-serialised, either by their own JSON attributes or because
    /// <paramref name="serialisedTypeNames"/> names them.
    /// </summary>
    public static IReadOnlyList<RatchetSite> FindSerialisedSecrets(SyntaxNode root, IReadOnlySet<string> serialisedTypeNames)
    {
        var sites = new List<RatchetSite>();
        foreach (var type in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
        {
            if (type is InterfaceDeclarationSyntax || !IsJsonSerialised(type, serialisedTypeNames))
                continue;

            foreach (var member in PublicSecretMembers(type))
            {
                if (!member.Attributes.SelectMany(list => list.Attributes).Any(attribute => AttributeName(attribute) == "JsonIgnore"))
                    sites.Add(new RatchetSite(member.Line, $"{member.TypeName}.{member.MemberName} is serialised without [JsonIgnore]"));
            }
        }

        return sites;
    }

    /// <summary>
    /// Public instance string members whose name denotes a secret, declared directly on
    /// <paramref name="type"/>: positional record parameters (unless the body redeclares the
    /// property) plus public properties and fields.
    /// </summary>
    public static IEnumerable<SecretMember> PublicSecretMembers(TypeDeclarationSyntax type)
    {
        var typeName = DisplayName(type);
        var bodyMembers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in type.Members.OfType<PropertyDeclarationSyntax>())
        {
            bodyMembers.Add(property.Identifier.ValueText);
            if (IsPublicInstance(property.Modifiers, type) && IsString(property.Type) && SecretMemberName.IsSecret(property.Identifier.ValueText))
                yield return new SecretMember(typeName, property.Identifier.ValueText, QualityRatchet.LineOf(property), property.AttributeLists);
        }

        foreach (var field in type.Members.OfType<FieldDeclarationSyntax>())
        {
            if (!IsPublicInstance(field.Modifiers, type) || field.Modifiers.Any(SyntaxKind.ConstKeyword) || !IsString(field.Declaration.Type))
                continue;

            foreach (var variable in field.Declaration.Variables)
            {
                bodyMembers.Add(variable.Identifier.ValueText);
                if (SecretMemberName.IsSecret(variable.Identifier.ValueText))
                    yield return new SecretMember(typeName, variable.Identifier.ValueText, QualityRatchet.LineOf(variable), field.AttributeLists);
            }
        }

        if (type is not RecordDeclarationSyntax { ParameterList: { } positional })
            yield break;

        foreach (var parameter in positional.Parameters)
        {
            var name = parameter.Identifier.ValueText;
            if (!bodyMembers.Contains(name) && parameter.Type is not null && IsString(parameter.Type) && SecretMemberName.IsSecret(name))
                yield return new SecretMember(typeName, name, QualityRatchet.LineOf(parameter), parameter.AttributeLists);
        }
    }

    /// <summary>True for <c>string</c>, <c>string?</c> and <c>System.String</c>.</summary>
    public static bool IsString(TypeSyntax type) => type switch
    {
        NullableTypeSyntax nullable => IsString(nullable.ElementType),
        PredefinedTypeSyntax predefined => predefined.Keyword.IsKind(SyntaxKind.StringKeyword),
        _ => type.ToString() is "String" or "System.String",
    };

    private static bool IsPrintingOverride(MethodDeclarationSyntax method) =>
        method.Identifier.ValueText == "PrintMembers"
        || (method.Identifier.ValueText == "ToString" && method.ParameterList.Parameters.Count == 0
            && method.Modifiers.Any(SyntaxKind.OverrideKeyword));

    // Interface members are excluded upstream; record and class members are public only when
    // declared so. Static members are never printed or serialised by default.
    private static bool IsPublicInstance(SyntaxTokenList modifiers, TypeDeclarationSyntax type) =>
        modifiers.Any(SyntaxKind.PublicKeyword) && !modifiers.Any(SyntaxKind.StaticKeyword) && type is not InterfaceDeclarationSyntax;

    private static bool IsJsonSerialised(TypeDeclarationSyntax type, IReadOnlySet<string> serialisedTypeNames) =>
        serialisedTypeNames.Contains(type.Identifier.ValueText) || HasJsonAttributes(type);

    private static bool HasJsonAttributes(TypeDeclarationSyntax type)
    {
        if (type.AttributeLists.SelectMany(list => list.Attributes).Any(attribute => JsonTypeAttributes.Contains(AttributeName(attribute))))
            return true;

        var memberAttributes = type.Members.SelectMany(member => member.AttributeLists)
            .Concat(type is RecordDeclarationSyntax { ParameterList: { } positional }
                ? positional.Parameters.SelectMany(parameter => parameter.AttributeLists)
                : []);
        return memberAttributes.SelectMany(list => list.Attributes).Any(attribute => JsonMemberAttributes.Contains(AttributeName(attribute)));
    }

    private static void AddTypeNames(TypeSyntax type, HashSet<string> names)
    {
        foreach (var name in type.DescendantNodesAndSelf().OfType<SimpleNameSyntax>())
            names.Add(name.Identifier.ValueText);
    }

    private static string AttributeName(AttributeSyntax attribute)
    {
        var name = attribute.Name switch
        {
            QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
            SimpleNameSyntax simple => simple.Identifier.ValueText,
            _ => attribute.Name.ToString(),
        };

        return name.EndsWith("Attribute", StringComparison.Ordinal) ? name[..^"Attribute".Length] : name;
    }

    /// <summary>The containing-type chain plus the type name, e.g. <c>Outer.Inner</c>.</summary>
    public static string DisplayName(BaseTypeDeclarationSyntax type) =>
        string.Join('.', type.AncestorsAndSelf().OfType<BaseTypeDeclarationSyntax>().Reverse().Select(t => t.Identifier.ValueText));

    // Namespace + containing types + name + arity, so partial declarations in different files
    // agree and same-named records in different namespaces do not.
    private static string TypeKey(TypeDeclarationSyntax type)
    {
        var ns = string.Join('.', type.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse().Select(n => n.Name.ToString()));
        return $"{ns}:{DisplayName(type)}`{type.TypeParameterList?.Parameters.Count ?? 0}";
    }
}
