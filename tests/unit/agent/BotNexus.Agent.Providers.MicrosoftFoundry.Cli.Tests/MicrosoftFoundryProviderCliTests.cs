using System.CommandLine;
using BotNexus.Agent.Providers.Core.Cli;
using BotNexus.Agent.Providers.Core.Cli.Testing;
using Shouldly;

namespace BotNexus.Agent.Providers.MicrosoftFoundry.Cli.Tests;

/// <summary>
/// #5288: what the Microsoft Foundry CLI package adds to <c>botnexus provider add</c> and
/// <c>provider list</c>. Where the options sit in the composed command is the host's concern.
/// </summary>
public sealed class MicrosoftFoundryProviderCliTests
{
    private const string Endpoint = "https://example.services.ai.azure.com/openai/v1";

    [Fact]
    public void Add_contributor_describes_the_foundry_type_and_its_authentication_options()
    {
        var contributor = new MicrosoftFoundryProviderAddContributor();
        var form = contributor.CreateForm();

        contributor.ProviderType.ShouldBe("microsoft-foundry");
        contributor.TypeHelp.ShouldBe("Use 'microsoft-foundry' for Microsoft Foundry Responses instances.");
        CommandSurfaceRenderer.Render(Host(form)).ShouldBe("""
            add: Add a provider.
              --authentication [default: null]: Authentication mode for Microsoft Foundry: entra-default, managed-identity, user-assigned-managed-identity, or api-key.
              --client-id [default: null]: Client ID for user-assigned managed identity authentication.

            """.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void Each_form_owns_fresh_options()
    {
        var contributor = new MicrosoftFoundryProviderAddContributor();

        contributor.CreateForm().Options[0].ShouldNotBeSameAs(contributor.CreateForm().Options[0]);
    }

    [Fact]
    public void Bind_writes_a_complete_user_assigned_managed_identity_entry()
    {
        var binding = Bind(
            Request(apiKey: null, models: ["deployment"]),
            "--authentication", "User-Assigned-Managed-Identity", "--client-id", "00000000-0000-0000-0000-000000000001");

        binding.Error.ShouldBeNull();
        binding.Label.ShouldBe("Microsoft Foundry provider");
        var settings = binding.Settings.ShouldNotBeNull().ToDictionary(s => s.Key, s => s.Value);
        settings.Keys.ShouldBe(["type", "enabled", "api", "baseUrl", "authentication", "apiKey", "defaultModel", "models"]);
        // A null apiKey removes any key left from an earlier api-key configuration.
        settings["apiKey"].ShouldBeNull();
        settings["type"].ShouldBe("microsoft-foundry");
        settings["api"].ShouldBe("microsoft-foundry-responses");
        settings["baseUrl"].ShouldBe(Endpoint);
        settings["defaultModel"].ShouldBe("deployment");
        var authentication = settings["authentication"].ShouldBeOfType<ProviderSettings>().ToDictionary(s => s.Key, s => s.Value);
        authentication["type"].ShouldBe("user-assigned-managed-identity");
        authentication["clientId"].ShouldBe("00000000-0000-0000-0000-000000000001");
    }

    [Fact]
    public void Bind_keeps_the_api_key_only_for_api_key_authentication()
    {
        var binding = Bind(Request(apiKey: "secret", models: ["deployment"]), "--authentication", "api-key");

        binding.Settings.ShouldNotBeNull().ShouldContain(s => s.Key == "apiKey" && Equals(s.Value, "secret"));
    }

    [Theory]
    [InlineData("http://example.services.ai.azure.com/openai/v1", "entra-default", null, "--base-url must be")]
    [InlineData("https://example.services.ai.azure.com/other", "entra-default", null, "--base-url must be")]
    [InlineData(Endpoint, "entra-default", "secret", "--client-id and --api-key are not allowed")]
    [InlineData(Endpoint, "api-key", null, "--api-key is required")]
    [InlineData(Endpoint, "user-assigned-managed-identity", null, "--client-id is required")]
    [InlineData(Endpoint, "basic", null, "--authentication must be")]
    public void Bind_rejects_an_invalid_endpoint_or_authentication_combination(
        string baseUrl, string authentication, string? apiKey, string expected)
    {
        var binding = Bind(Request(apiKey, models: ["deployment"], baseUrl), "--authentication", authentication);

        binding.Settings.ShouldBeNull();
        binding.Error.ShouldNotBeNull().ShouldStartWith(expected);
    }

    [Fact]
    public void Bind_requires_a_model()
    {
        var binding = Bind(Request(apiKey: null, models: []), "--authentication", "managed-identity");

        binding.Error.ShouldBe("--default-model or at least one --model is required.");
    }

    [Theory]
    [InlineData("entra-default", null, "[cyan]entra-default (configured; not validated)[/]")]
    [InlineData("Managed-Identity", null, "[cyan]managed-identity (configured; not validated)[/]")]
    [InlineData("api-key", "secret", "[green]api-key (configured; not validated)[/]")]
    [InlineData("api-key", null, "[yellow]authentication incomplete[/]")]
    [InlineData(null, null, "[yellow]authentication incomplete[/]")]
    public void Auth_display_reports_the_configured_mode_without_validating_it(string? mode, string? apiKey, string expected)
    {
        var display = new MicrosoftFoundryAuthDisplay();

        display.ProviderType.ShouldBe("microsoft-foundry");
        display.Describe(new ProviderAuthSnapshot(apiKey, mode)).ShouldBe(expected);
    }

    private static ProviderAddRequest Request(string? apiKey, IReadOnlyList<string> models, string baseUrl = Endpoint)
        => new("foundry", apiKey, baseUrl, DefaultModel: null, models, Enabled: true);

    private static ProviderAddBinding Bind(ProviderAddRequest request, params string[] args)
    {
        var form = new MicrosoftFoundryProviderAddContributor().CreateForm();
        return form.Bind(request, Host(form).Parse(args));
    }

    private static Command Host(IProviderAddForm form)
    {
        var add = new Command("add", "Add a provider.");
        foreach (var option in form.Options)
            add.AddOption(option);
        return add;
    }
}
