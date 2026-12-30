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
internal sealed record SecretMember(string TypeName, string MemberName, int Line, SyntaxList<AttributeListSyntax> Attributes, SecretMemberKind Kind);

/// <summary>
/// How a secret member is declared, which decides the attribute target that reaches the
/// serialised property: a property or positional parameter needs <c>property:</c> (or no
/// target on a property), a field needs <c>field:</c> (or no target).
/// </summary>
internal enum SecretMemberKind
{
    /// <summary>A property declared in the type body.</summary>
    Property,

    /// <summary>A field declared in the type body.</summary>
    Field,

    /// <summary>A positional record parameter, which generates a property.</summary>
    PositionalParameter,
}

/// <summary>
/// Source detectors for the secret-printing rule: a record's compiler-generated
/// <c>ToString</c>/<c>PrintMembers</c> prints every public property, so a record holding a secret
/// as a <c>string</c> prints it in logs, exceptions and interpolation; and a JSON-serialised type
/// writes it to every response or file it is serialised into. Types are identified by
/// <see cref="SourceTypeIndex.FullName"/> throughout, so same-named types in different
/// namespaces, or differing only in generic arity, never stand in for each other.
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
    /// Qualified names of records whose printer is hand-written across all partial declarations:
    /// a <c>PrintMembers(StringBuilder)</c> implementation, a <c>ToString</c> override that
    /// derived records cannot bypass, or a <c>sealed</c> <c>ToString</c> override inherited from
    /// every base record the base list could name (the compiler then synthesises no
    /// <c>ToString</c> for the derived record, so its generated printer is never reached).
    /// </summary>
    public static IReadOnlySet<string> RecordsWithCustomPrinting(SourceTypeIndex index) =>
        index.Declarations.OfType<RecordDeclarationSyntax>()
            .GroupBy(SourceTypeIndex.FullName, StringComparer.Ordinal)
            .Where(partials =>
            {
                var methods = partials.SelectMany(record => record.Members.OfType<MethodDeclarationSyntax>()).ToList();
                return methods.Any(IsPrintMembersImplementation)
                    || (methods.Any(IsPrintingOverride) && ToStringOverrideCoversDerived(partials.ToList()))
                    || InheritsSealedToString(partials, index, new HashSet<string>(StringComparer.Ordinal) { partials.Key });
            })
            .Select(partials => partials.Key)
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// For each type, the member names that stop a positional parameter from generating a new
    /// property: members declared in the body of any partial declaration, and members inherited
    /// from source base types (a positional parameter matching an inherited property reuses it).
    /// Without this a redeclared or inherited member is misreported, or reported twice.
    /// </summary>
    public static IReadOnlyDictionary<string, IReadOnlySet<string>> ExistingMembers(SourceTypeIndex index) =>
        index.Declarations
            .GroupBy(SourceTypeIndex.FullName, StringComparer.Ordinal)
            .ToDictionary(
                partials => partials.Key,
                partials => (IReadOnlySet<string>)partials.SelectMany(BodyMemberNames)
                    .Concat(InheritedMemberNames(partials, index, new HashSet<string>(StringComparer.Ordinal) { partials.Key }))
                    .ToHashSet(StringComparer.Ordinal),
                StringComparer.Ordinal);

    private static IEnumerable<string> BodyMemberNames(TypeDeclarationSyntax type) =>
        type.Members.OfType<PropertyDeclarationSyntax>().Select(property => property.Identifier.ValueText)
            .Concat(type.Members.OfType<FieldDeclarationSyntax>()
                .SelectMany(field => field.Declaration.Variables)
                .Select(variable => variable.Identifier.ValueText));

    private static IEnumerable<string> InheritedMemberNames(IEnumerable<TypeDeclarationSyntax> partials, SourceTypeIndex index, HashSet<string> visited)
    {
        foreach (var baseType in partials.SelectMany(type => type.BaseList?.Types.Take(1) ?? []))
        {
            foreach (var full in index.ResolveOuter(baseType.Type).Where(visited.Add))
            {
                var bases = index.DeclarationsOf(full).Where(type => type is not InterfaceDeclarationSyntax).ToList();
                var names = bases.SelectMany(BodyMemberNames)
                    .Concat(bases.OfType<RecordDeclarationSyntax>().SelectMany(record =>
                        record.ParameterList?.Parameters.Select(parameter => parameter.Identifier.ValueText) ?? []))
                    .Concat(InheritedMemberNames(bases, index, visited));
                foreach (var name in names)
                    yield return name;
            }
        }
    }

    // True only when every base the syntax could name guarantees a sealed ToString, so an
    // ambiguous lookup cannot borrow an unrelated type's printer.
    private static bool InheritsSealedToString(IEnumerable<RecordDeclarationSyntax> partials, SourceTypeIndex index, HashSet<string> visited)
    {
        foreach (var baseType in partials.SelectMany(record => record.BaseList?.Types.Take(1) ?? []))
        {
            var candidates = index.ResolveOuter(baseType.Type).ToList();
            if (candidates.Count > 0 && candidates.All(full => BaseSealsToString(full, index, visited)))
                return true;
        }

        return false;
    }

    private static bool BaseSealsToString(string full, SourceTypeIndex index, HashSet<string> visited)
    {
        if (!visited.Add(full))
            return false;

        var bases = index.DeclarationsOf(full).OfType<RecordDeclarationSyntax>().ToList();
        return bases.Count > 0
            && (bases.SelectMany(record => record.Members.OfType<MethodDeclarationSyntax>())
                    .Any(method => IsToStringOverride(method) && method.Modifiers.Any(SyntaxKind.SealedKeyword))
                || InheritsSealedToString(bases, index, visited));
    }

    /// <summary>
    /// Qualified names of types the source treats as JSON payloads: named in a
    /// <c>[JsonSerializable(typeof(...))]</c> context, passed to a System.Text.Json /
    /// HttpClient JSON call (as a type argument or as an inferable value argument), or carrying
    /// JSON attributes of their own. The set is closed over base types, <c>[JsonDerivedType]</c>
    /// targets and the types of serializer-visible members that are not <c>[JsonIgnore]</c>d,
    /// because serialising a configuration root serialises every nested section, inherited member
    /// and registered subtype it holds.
    /// </summary>
    public static IReadOnlySet<string> JsonSerialisedTypes(SourceTypeIndex index, IReadOnlyDictionary<string, IReadOnlySet<string>> existingMembers)
    {
        var serialised = new HashSet<string>(StringComparer.Ordinal);
        foreach (var type in index.Declarations.Where(HasJsonAttributes))
            serialised.Add(SourceTypeIndex.FullName(type));

        foreach (var root in index.Roots)
        {
            foreach (var attribute in root.DescendantNodes().OfType<AttributeSyntax>())
            {
                if (AttributeName(attribute) != "JsonSerializable")
                    continue;

                foreach (var typeOf in attribute.DescendantNodes().OfType<TypeOfExpressionSyntax>())
                    serialised.UnionWith(index.Resolve(typeOf.Type));
            }

            foreach (var invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                foreach (var payload in JsonPayloadTypes(invocation))
                    serialised.UnionWith(index.Resolve(payload));
            }
        }

        var pending = new Queue<string>(serialised);
        while (pending.Count > 0)
        {
            var full = pending.Dequeue();
            var redeclared = existingMembers.GetValueOrDefault(full) ?? new HashSet<string>(StringComparer.Ordinal);
            foreach (var type in index.DeclarationsOf(full))
            {
                var reachable = type.Members.OfType<PropertyDeclarationSyntax>()
                    .Where(property => IsSerialiserVisible(property.Modifiers, property.AttributeLists, type)
                        && !HasEffectiveJsonIgnore(property.AttributeLists, SecretMemberKind.Property))
                    .Select(property => property.Type)
                    .Concat(type.Members.OfType<FieldDeclarationSyntax>()
                        .Where(field => !field.Modifiers.Any(SyntaxKind.ConstKeyword)
                            && IsSerialiserVisible(field.Modifiers, field.AttributeLists, type)
                            && !HasEffectiveJsonIgnore(field.AttributeLists, SecretMemberKind.Field))
                        .Select(field => field.Declaration.Type))
                    .Concat(type is RecordDeclarationSyntax { ParameterList: { } positional }
                        ? positional.Parameters
                            .Where(parameter => !redeclared.Contains(parameter.Identifier.ValueText)
                                && !HasEffectiveJsonIgnore(parameter.AttributeLists, SecretMemberKind.PositionalParameter))
                            .Select(parameter => parameter.Type)
                            .OfType<TypeSyntax>()
                        : [])
                    .Concat(type.BaseList?.Types.Select(baseType => baseType.Type) ?? [])
                    .Concat(type.AttributeLists.SelectMany(list => list.Attributes)
                        .Where(attribute => AttributeName(attribute) == "JsonDerivedType")
                        .SelectMany(attribute => attribute.DescendantNodes().OfType<TypeOfExpressionSyntax>())
                        .Select(typeOf => typeOf.Type));

                foreach (var name in reachable.SelectMany(index.Resolve).Where(serialised.Add))
                    pending.Enqueue(name);
            }
        }

        return serialised;
    }

    // The payload types a JSON call serialises or deserialises: its generic type arguments
    // (Deserialize<T>, ReadFromJsonAsync<T>, PostAsJsonAsync<T>) or, for the inferred form
    // (JsonSerializer.Serialize(payload), client.PostAsJsonAsync(url, payload)), the declared
    // type of the value argument when the syntax states it.
    private static IEnumerable<TypeSyntax> JsonPayloadTypes(InvocationExpressionSyntax invocation)
    {
        var (receiver, name) = invocation.Expression switch
        {
            MemberAccessExpressionSyntax member => (ReceiverName(member.Expression), member.Name),
            SimpleNameSyntax simple => ((string?)null, simple),
            _ => ((string?)null, (SimpleNameSyntax?)null),
        };

        if (name is null)
            yield break;

        var call = name.Identifier.ValueText;
        if (name is GenericNameSyntax generic)
        {
            if (JsonGenericCalls.Contains(call) || IsJsonContentCreate(receiver, call))
            {
                foreach (var argument in generic.TypeArgumentList.Arguments)
                    yield return argument;
            }

            yield break;
        }

        var value = InferredValueArgument(receiver, call, invocation.ArgumentList.Arguments);
        if (value is not null && ExpressionTypeResolver.DeclaredType(value) is { } declared)
            yield return declared;
    }

    // The call is recognised first, so an unrelated method's named "value" argument is ignored.
    private static ExpressionSyntax? InferredValueArgument(string? receiver, string call, SeparatedSyntaxList<ArgumentSyntax> arguments)
    {
        int position;
        var parameterName = "value";
        if (receiver == "JsonSerializer" && call.StartsWith("Serialize", StringComparison.Ordinal))
        {
            position = call == "SerializeAsync" || arguments.Count > 0 && IsWriterArgument(arguments[0].Expression) ? 1 : 0;
        }
        else if (call is "PostAsJsonAsync" or "PutAsJsonAsync" or "PatchAsJsonAsync")
        {
            position = 1;
        }
        else if (call == "WriteAsJsonAsync")
        {
            position = 0;
        }
        else if (IsJsonContentCreate(receiver, call))
        {
            position = 0;
            parameterName = "inputValue";
        }
        else
        {
            return null;
        }

        var named = arguments.FirstOrDefault(argument => argument.NameColon?.Name.Identifier.ValueText == parameterName);
        if (named is not null)
            return named.Expression;

        return position < arguments.Count && arguments[position].NameColon is null ? arguments[position].Expression : null;
    }

    private static bool IsJsonContentCreate(string? receiver, string call) => receiver == "JsonContent" && call == "Create";

    // JsonSerializer.Serialize(Utf8JsonWriter writer, value) puts the payload second.
    private static bool IsWriterArgument(ExpressionSyntax argument) =>
        ExpressionTypeResolver.DeclaredType(argument) is { } type && type.ToString().EndsWith("Utf8JsonWriter", StringComparison.Ordinal);

    private static string? ReceiverName(ExpressionSyntax receiver) => receiver switch
    {
        MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
        SimpleNameSyntax simple => simple.Identifier.ValueText,
        _ => null,
    };

    /// <summary>
    /// Rule 1a: public string secret members of records that print through the compiler-generated
    /// <c>ToString</c>.
    /// </summary>
    public static IReadOnlyList<RatchetSite> FindPrintedSecrets(SyntaxNode root, IReadOnlySet<string> customPrinting, IReadOnlyDictionary<string, IReadOnlySet<string>> existingMembers)
    {
        var sites = new List<RatchetSite>();
        foreach (var record in root.DescendantNodes().OfType<RecordDeclarationSyntax>())
        {
            if (customPrinting.Contains(SourceTypeIndex.FullName(record)))
                continue;

            foreach (var member in SecretMembers(record, existingMembers, IsPublicInstance))
                sites.Add(new RatchetSite(member.Line, $"{member.TypeName}.{member.MemberName} is printed by the generated ToString"));
        }

        return sites;
    }

    /// <summary>
    /// Rule 1b: serializer-visible string secret members (public, or opted in with
    /// <c>[JsonInclude]</c>) without an effective <c>[JsonIgnore]</c> on types that are
    /// JSON-serialised, either by their own JSON attributes or because
    /// <paramref name="serialisedTypes"/> (from <see cref="JsonSerialisedTypes"/>) names them.
    /// </summary>
    public static IReadOnlyList<RatchetSite> FindSerialisedSecrets(SyntaxNode root, IReadOnlySet<string> serialisedTypes, IReadOnlyDictionary<string, IReadOnlySet<string>> existingMembers)
    {
        var sites = new List<RatchetSite>();
        foreach (var type in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
        {
            if (type is InterfaceDeclarationSyntax || !(serialisedTypes.Contains(SourceTypeIndex.FullName(type)) || HasJsonAttributes(type)))
                continue;

            foreach (var member in SecretMembers(type, existingMembers, IsSerialiserVisible))
            {
                if (!HasEffectiveJsonIgnore(member.Attributes, member.Kind))
                    sites.Add(new RatchetSite(member.Line, $"{member.TypeName}.{member.MemberName} is serialised without [JsonIgnore]"));
            }
        }

        return sites;
    }

    // Only an unconditional ignore keeps a populated value out of the payload: WhenWritingNull,
    // WhenWritingDefault and Never still write it. The attribute must reach the serialised member:
    // on a positional record parameter only [property: JsonIgnore] does; on a property an
    // untargeted or property-targeted one; on a field an untargeted or field-targeted one.
    private static bool HasEffectiveJsonIgnore(SyntaxList<AttributeListSyntax> lists, SecretMemberKind kind) =>
        lists.Any(list =>
        {
            var target = list.Target?.Identifier.ValueText;
            var reachesMember = kind switch
            {
                SecretMemberKind.PositionalParameter => target == "property",
                SecretMemberKind.Field => target is null or "field",
                _ => target is null or "property",
            };
            return reachesMember && list.Attributes.Any(attribute =>
                AttributeName(attribute) == "JsonIgnore"
                && (attribute.ArgumentList is null
                    || attribute.ArgumentList.Arguments.All(argument =>
                        argument.NameEquals?.Name.Identifier.ValueText != "Condition"
                        || argument.Expression.ToString().EndsWith("Always", StringComparison.Ordinal))));
        });

    // String members with a secret name declared directly on the type: properties and fields that
    // pass isVisible, plus positional record parameters that generate a new public property
    // (not one redeclared in a partial or inherited, per existingMembers).
    private static IEnumerable<SecretMember> SecretMembers(
        TypeDeclarationSyntax type,
        IReadOnlyDictionary<string, IReadOnlySet<string>> existingMembers,
        Func<SyntaxTokenList, SyntaxList<AttributeListSyntax>, TypeDeclarationSyntax, bool> isVisible)
    {
        var typeName = SourceTypeIndex.FullName(type);
        foreach (var property in type.Members.OfType<PropertyDeclarationSyntax>())
        {
            if (isVisible(property.Modifiers, property.AttributeLists, type) && IsString(property.Type) && SecretMemberName.IsSecret(property.Identifier.ValueText))
                yield return new SecretMember(typeName, property.Identifier.ValueText, QualityRatchet.LineOf(property), property.AttributeLists, SecretMemberKind.Property);
        }

        foreach (var field in type.Members.OfType<FieldDeclarationSyntax>())
        {
            if (!isVisible(field.Modifiers, field.AttributeLists, type) || field.Modifiers.Any(SyntaxKind.ConstKeyword) || !IsString(field.Declaration.Type))
                continue;

            foreach (var variable in field.Declaration.Variables)
            {
                if (SecretMemberName.IsSecret(variable.Identifier.ValueText))
                    yield return new SecretMember(typeName, variable.Identifier.ValueText, QualityRatchet.LineOf(variable), field.AttributeLists, SecretMemberKind.Field);
            }
        }

        if (type is not RecordDeclarationSyntax { ParameterList: { } positional })
            yield break;

        var existing = existingMembers.GetValueOrDefault(typeName) ?? BodyMemberNames(type).ToHashSet(StringComparer.Ordinal);
        foreach (var parameter in positional.Parameters)
        {
            var name = parameter.Identifier.ValueText;
            if (!existing.Contains(name) && parameter.Type is not null && IsString(parameter.Type) && SecretMemberName.IsSecret(name))
                yield return new SecretMember(typeName, name, QualityRatchet.LineOf(parameter), parameter.AttributeLists, SecretMemberKind.PositionalParameter);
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
        IsPrintMembersImplementation(method) || IsToStringOverride(method);

    private static bool IsToStringOverride(MethodDeclarationSyntax method) =>
        method.Identifier.ValueText == "ToString" && method.ParameterList.Parameters.Count == 0
        && method.Modifiers.Any(SyntaxKind.OverrideKeyword);

    // Only the exact compiler slot, an instance non-generic bool PrintMembers(StringBuilder),
    // replaces the generated printer; any other overload leaves it in place.
    private static bool IsPrintMembersImplementation(MethodDeclarationSyntax method) =>
        method.Identifier.ValueText == "PrintMembers"
        && method.TypeParameterList is null
        && !method.Modifiers.Any(SyntaxKind.StaticKeyword)
        && method.ReturnType is PredefinedTypeSyntax returnType && returnType.Keyword.IsKind(SyntaxKind.BoolKeyword)
        && method.ParameterList.Parameters is [{ Type: { } parameterType }]
        && parameterType.ToString() is "StringBuilder" or "System.Text.StringBuilder" or "global::System.Text.StringBuilder";

    // A ToString override protects only records that cannot be derived from, or whose override is
    // sealed: a derived record's generated PrintMembers calls the base's generated PrintMembers
    // and prints the inherited secret even though the base's own ToString is hand-written.
    private static bool ToStringOverrideCoversDerived(IReadOnlyCollection<RecordDeclarationSyntax> partials) =>
        partials.Any(record => record.ClassOrStructKeyword.IsKind(SyntaxKind.StructKeyword) || record.Modifiers.Any(SyntaxKind.SealedKeyword))
        || partials.SelectMany(record => record.Members.OfType<MethodDeclarationSyntax>())
            .Any(method => method.Identifier.ValueText == "ToString" && method.Modifiers.Any(SyntaxKind.SealedKeyword));

    // Record and class members are public only when declared so; interface members are public
    // unless declared private. Static members are never printed or serialised by default.
    private static bool IsPublicInstance(SyntaxTokenList modifiers, SyntaxList<AttributeListSyntax> attributes, TypeDeclarationSyntax type) =>
        !modifiers.Any(SyntaxKind.StaticKeyword)
        && (type is InterfaceDeclarationSyntax ? !modifiers.Any(SyntaxKind.PrivateKeyword) : modifiers.Any(SyntaxKind.PublicKeyword));

    // The serializer writes public instance properties and, under IncludeFields, public fields;
    // [JsonInclude] opts in any other instance member.
    private static bool IsSerialiserVisible(SyntaxTokenList modifiers, SyntaxList<AttributeListSyntax> attributes, TypeDeclarationSyntax type) =>
        IsPublicInstance(modifiers, attributes, type)
        || (!modifiers.Any(SyntaxKind.StaticKeyword)
            && attributes.SelectMany(list => list.Attributes).Any(attribute => AttributeName(attribute) == "JsonInclude"));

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
}