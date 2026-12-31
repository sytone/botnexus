# Choose and connect a provider

A **provider type** is a service family such as GitHub Copilot, OpenAI, Anthropic or Ollama. A **provider instance** is the named entry under `providers.<name>` that holds one endpoint and credential selection. Its **API contract** is the wire format used to contact the service, such as OpenAI Completions or Anthropic Messages. A **model** is the program selected within that instance. Each agent chooses a provider instance with `agents.<id>.provider` and a model with `agents.<id>.model`.

BotNexus can use several provider types in one gateway. It also supports multiple named OpenAI-compatible instances, for example separate `local-vllm` and `team-proxy` endpoints. Existing named Copilot instances can be selected in Portal Usage; canonical CLI login and diagnostics still use `github-copilot`. This does not imply that every built-in provisioning or enterprise scenario supports named accounts. See [GitHub Copilot accounts and aliases](../providers/github-copilot.md#accounts-provider-instances-and-the-copilot-alias).

This guide explains the setup route in the current source. A saved setting or a listed model does not prove that your account can use it. Check the result with a small request before relying on the connection.

## Choose a service

| Service | What to prepare | Setup details |
| --- | --- | --- |
| GitHub Copilot | An account with the required Copilot access; a browser for sign-in | [Copilot guide](../providers/github-copilot.md) |
| OpenAI | An API key and access to the model you want | [OpenAI guide](../providers/openai.md) |
| Anthropic | An API key and access to the model you want | [Anthropic guide](../providers/anthropic.md) |
| Ollama | A running Ollama server with a model installed | [Ollama guide](../providers/ollama.md) |
| GitHub Models (retired) | GitHub retired the service on July 30, 2026, so this connection no longer works; use Microsoft Foundry instead | [GitHub Models guide](../providers/github-models.md) |
| Microsoft Foundry | A Foundry inference endpoint, deployment name, and either Azure identity access or an API key | [Microsoft Foundry configuration](#configure-microsoft-foundry) |
| An OpenAI-compatible server | The server address, credentials if required, and exact model ID | [Compatible-server guide](../providers/openai-compatible.md) |

Check the service's account terms, price and data-handling rules before sending information. Do not assume a model is free because a local catalog has no price recorded. A local model also does not make every agent action offline: tools can still contact other services.

## Before you start

1. Complete [Install BotNexus](../getting-started-release.md). The commands below assume that the `botnexus` command is installed.
2. Open a terminal. On Windows, search the Start menu for PowerShell and open it. On Linux, open your desktop's Terminal application. The simple commands below work in PowerShell or Bash. Type one line and press Enter before continuing.
3. Use the same operating-system account and BotNexus home as your gateway. These provider commands can run from any folder when using the default home. If your installation uses a custom home, use its existing `BOTNEXUS_HOME` setting or the CLI's global `--target` option with an absolute path. Do not guess a different home.
4. Have the required sign-in details ready. Enter API keys only into the intended secret prompt. Do not add `--verbose` while collecting output to share, and do not paste credentials into a chat or public issue.

A **home** is the folder where this installation keeps settings and data. Changing the account or home may make a correctly configured provider appear missing.

## Connect your account

For a first setup, run:

```powershell
botnexus provider setup
```

Choose one of the wizard's supported services: GitHub Copilot, OpenAI, Anthropic or Ollama. Follow its questions. For Copilot, use the browser sign-in instructions it displays. For API-key services, enter your key at the secret prompt.

To start directly with a particular API-key service, use **one** of these commands instead:

```powershell
botnexus provider setup --provider openai
```

```powershell
botnexus provider setup --provider anthropic
```

For Ollama, read its [provider guide](../providers/ollama.md) first. The model must be installed on the server separately. The wizard and advanced nested configuration are different setup paths; do not assume rerunning the wizard replaces every advanced setting.

GitHub Models, Microsoft Foundry and other compatible endpoints are not choices accepted by this setup wizard. Follow their linked guide rather than substituting their name into `provider setup`.

## Configure Microsoft Foundry

Microsoft Foundry model inference uses the resource inference endpoint, not the project endpoint. Configure the base URL as `https://<resource>.services.ai.azure.com/openai/v1`, and use the deployment name—not the underlying catalog model name—as the model ID. BotNexus supplies the fixed Entra audience `https://ai.azure.com/.default`; it is not configurable by an agent.

This example uses the standard Azure credential chain. It can use a developer login on a workstation, but managed identity is preferable for a hosted gateway:

```json
{
  "providers": {
    "azure-foundry-example": {
      "type": "microsoft-foundry",
      "baseUrl": "https://example.services.ai.azure.com/openai/v1",
      "authentication": { "type": "entra-default" },
      "chat": {
        "api": "microsoft-foundry-responses",
        "models": ["example-deployment"],
        "defaultModel": "example-deployment"
      }
    }
  }
}
```

Use `managed-identity` for the host's system-assigned identity. Use `user-assigned-managed-identity` with `authentication.clientId` for a user-assigned identity. To use the separate key path, choose `api-key` and store the key in the provider's secret `apiKey` field. BotNexus does not fall back between these modes.

Grant the identity the least-privilege inference role applicable to the resource type—for example, **Cognitive Services User** for Foundry Models or **Cognitive Services OpenAI User** for Azure OpenAI—and allow several minutes for role propagation. Azure subscription Owner or Contributor does not by itself imply model data-plane access.

The endpoint must use HTTPS on the default port and end in `/openai/v1`. BotNexus sends Responses requests to `/openai/v1/responses` and refuses redirects so a bearer token is not forwarded to another origin.

### Check a Foundry connection

Run these commands in the same home as the running gateway. Replace `azure-foundry-example` with your configured provider instance name:

```powershell
botnexus provider list
botnexus provider test --name azure-foundry-example
```

The list shows the selected authentication mode as **configured; not validated**. Listing settings does not acquire a token or prove that the gateway has activated those settings.

The test asks the running gateway to check the instance's models endpoint using its configured identity or API key. It does not generate a response, follow redirects, or try another authentication mode. A successful check proves access to that endpoint, not permission to run every model deployment. Send a small chat request with an agent assigned to the instance to check deployment inference separately.

| Diagnostic | What to check |
| --- | --- |
| Credential unavailable | Make the selected identity source available to the gateway's operating-system account. |
| Token acquisition failed | Check the selected Azure identity and its sign-in configuration. |
| HTTP 401 | Check the credential and expected audience `https://ai.azure.com/.default`. This status alone does not prove a wrong audience. |
| HTTP 403 | Check the identity's resource permissions and endpoint access policy. This status alone does not identify a missing role. |
| Redirect, connectivity failure, timeout, or another upstream HTTP status | Check the inference endpoint and service availability. BotNexus does not fall back to another origin, an API key, or an inference request. |

Health checks request cancellation after ten seconds. An implementation of an identity credential must observe cancellation for this deadline to take effect. Diagnostics omit credential values, upstream response bodies, and exception details; do not share secrets when collecting additional troubleshooting information.

## Configure two provider types for different agents

This example assigns one agent to Copilot and another to OpenAI. It uses supported setup commands, does not put credentials on the command line, and works from PowerShell or Bash.

1. Configure both credentials. The second command opens a secret prompt for the OpenAI key.

   ```powershell
   botnexus provider setup --provider github-copilot
   botnexus provider setup --provider openai
   ```

2. Create the agents and select an exact model registered for each provider instance.

   ```powershell
   botnexus agent add copilot-agent --provider github-copilot --model gpt-4.1
   botnexus agent add openai-agent --provider openai --model gpt-4o
   ```

   These commands persist `agents.copilot-agent.provider`, `agents.copilot-agent.model`, `agents.openai-agent.provider`, and `agents.openai-agent.model`. If either ID already exists, choose a new ID or update its values with `botnexus config set` instead of overwriting unrelated agent settings.

3. Check the saved provider instances and configuration.

   ```powershell
   botnexus provider list
   botnexus agent list
   botnexus validate
   ```

4. Open the web interface. Select `copilot-agent`, then send this example request:

   > Reply with only: Copilot connection works. Do not use tools.

5. Start a separate conversation, select `openai-agent`, and send:

   > Reply with only: OpenAI connection works. Do not use tools.

A successful response through each agent checks the selected credential, endpoint, API contract and model together. It can consume paid quota. It does not test every model feature or prove that another agent uses a different account unless that agent selects a genuinely different provider instance.

## Check the saved connection

Run:

```powershell
botnexus provider list
```

Check that the intended provider is listed. This checks saved configuration, not whether a request will succeed. A running gateway normally refreshes config-defined provider models when it receives the configuration reload signal, so adding or changing one does not require a process restart. GitHub Copilot is different: its model catalogue and discovery setup run at gateway startup, including named Copilot instances. After configuring Copilot, restart the gateway yourself, then run `botnexus provider test --name <NAME>` with your instance name before assigning an agent. The setup receipt confirms persistence, not runtime activation, and does not restart the gateway for you. If a store-backed installation has not delivered that signal yet, the saved provider can appear in the CLI before the running gateway catalogue changes. Retry only after checking the gateway's available providers; do not treat persistence alone as a successful connection test.

For the canonical Copilot instance, these additional commands contact the service and may refresh the saved `github-copilot` credential:

```powershell
botnexus provider copilot whoami
botnexus provider copilot models
```

Check the account and available model IDs. Do not share raw diagnostic output without checking it for private information.

## Choose a model and try it

Use the [agent setup steps](../getting-started-release.md#5-create-your-first-agent) to select the configured provider and an available model. Copy the model ID exactly. Do not infer an agent's selection from the provider's default alone.

Then open the web interface, choose that agent, and send a harmless request such as:

> Explain the difference between a file and a folder in two sentences. Do not use tools.

You should receive an understandable answer without a provider error. This is an example request, not a recorded test result. It checks a basic response; it does not test file access, web search or every model feature. The request may use paid quota or local computing resources.

For future tasks, choose models based on the features you need and the access your account actually has. A model that can chat may not support tools, images or every reasoning option.

## Useful things to try

- Ask for a simpler version of a paragraph you wrote.
- Compare two short pieces of text you paste into the conversation.
- Ask for questions to help plan a project, without creating tasks or contacting anyone.

Start with non-sensitive material. See [Usage ideas](usage-ideas.md) for examples that use additional capabilities.

## If something goes wrong

| Symptom | What to check |
| --- | --- |
| `botnexus` is not recognized | Finish CLI installation and reopen the terminal. Use the installation guide rather than downloading an unknown executable. |
| Provider is missing | Check the operating-system account and selected BotNexus home, then run `provider list` again. |
| Sign-in fails | Check the provider account, access and credential instructions. Copilot and GitHub Models are different connections. |
| Model is unavailable | Check its exact ID and your account/server's available models. A built-in list is not an access guarantee. |
| Chat works but a task fails | Check the required tool or extension. Changing the model does not install tools or grant access. |
| A previous advanced setting still applies | Consult the provider reference for nested settings; do not repeatedly overwrite unrelated configuration. |
| Two agents need different Copilot subscriptions | This is planned but not currently supported in one gateway. Do not duplicate the provider key, use `copilot` as a second instance, or hand-edit auth entries. Use separate BotNexus homes/gateways until first-class named built-in instances are delivered. |

To stop using a provider, select a different configured provider/model for affected agents before removing its configuration. Do not remove a shared connection without checking which agents use it. The [CLI reference](../cli-reference.md) covers provider removal.

## Next steps

- [Use extensions](using-extensions.md) to give an agent additional capabilities.
- [Configuration](configuration.md) for settings and storage details.
- [Troubleshooting](troubleshooting.md) for broader failures.

For maintainers, the setup and listing commands are implemented by `ProviderCommand.Build` and `ExecuteSetupAsync`; provider-specific subcommands and setup flows by the provider CLI packages under `src/agent/BotNexus.Agent.Providers.*.Cli/` (Copilot diagnostics in `CopilotProviderCliContributor`); home selection by `CliPaths.ResolveTarget` in `src/gateway/BotNexus.Cli/`. This guide was checked against those source paths, not through a live provider login.
