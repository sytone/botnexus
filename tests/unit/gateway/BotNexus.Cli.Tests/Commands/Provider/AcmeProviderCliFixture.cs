using System.CommandLine;
using System.CommandLine.Parsing;
using BotNexus.Agent.Providers.Core.Cli;

namespace BotNexus.Cli.Tests.Commands.Provider;

/// <summary>
/// A fixed, fictitious provider's CLI contributions. Host-surface tests compose
/// <c>botnexus provider</c> from these instead of the shipped packages, so adding a real provider
/// never changes what the host tests expect.
/// </summary>
internal static class AcmeProviderCliFixture
{
    public const string ProviderKey = "acme";

    public sealed class Setup(IProviderCliDisplay display) : ApiKeyProviderSetup(display)
    {
        public override string ProviderKey => AcmeProviderCliFixture.ProviderKey;

        public override string DisplayName => "Acme";

        public override int Order => 0;
    }

    public sealed class AddForm : IProviderAddContributor
    {
        public string ProviderType => ProviderKey;

        public string TypeHelp => "Use 'acme' for Acme instances.";

        public IProviderAddForm CreateForm() => new Form();

        private sealed class Form : IProviderAddForm
        {
            private readonly Option<string?> _region = new("--acme-region", () => null, "Acme region.");

            public IReadOnlyList<Option> Options => [_region];

            public ProviderAddBinding Bind(ProviderAddRequest request, ParseResult parseResult)
                => ProviderAddBinding.Valid(ProviderKey, new ProviderSettings());
        }
    }

    public sealed class Commands : IProviderCliContributor
    {
        public int Order => 0;

        public Command BuildCommand(ProviderCliContext context)
        {
            var command = new Command(ProviderKey, "Acme diagnostics.");
            command.AddCommand(new Command("ping", "Ping Acme."));
            return command;
        }
    }
}
