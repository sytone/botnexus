using System.Text.Json;
using BotNexus.Agent.Core;
using BotNexus.Agent.Core.Configuration;
using BotNexus.Agent.Core.ExtensionPoints.Messages;
using BotNexus.Agent.Core.ExtensionPoints.ToolExecution;
using BotNexus.Agent.Core.ExtensionPoints.ToolResults;
using BotNexus.Agent.Core.Tools;
using BotNexus.Agent.Core.Types;
using BotNexus.CodingAgent.Auth;
using BotNexus.CodingAgent.Extensions;
using BotNexus.CodingAgent.Hooks;
using BotNexus.CodingAgent.Session;
using BotNexus.CodingAgent.Utils;
using BotNexus.Tools;
using BotNexus.Tools.Utils;
using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Registry;
using System.IO.Abstractions;

namespace BotNexus.CodingAgent;

public static class CodingAgent
{
    public static async Task<BotNexus.Agent.Core.Agent> CreateAsync(
        CodingAgentConfig config,
        string workingDirectory,
        AuthManager authManager,
        LlmClient llmClient,
        ModelRegistry modelRegistry,
        IFileSystem? fileSystem = null,
        ExtensionRunner? extensionRunner = null,
        IReadOnlyList<IAgentTool>? extensionTools = null,
        IReadOnlyList<string>? skills = null,
        SessionManager? sessionManager = null,
        SessionInfo? session = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (string.IsNullOrWhiteSpace(workingDirectory))
        {
            throw new ArgumentException("Working directory cannot be empty.", nameof(workingDirectory));
        }

        var root = Path.GetFullPath(workingDirectory);
        var fs = fileSystem ?? new FileSystem();
        CodingAgentConfig.EnsureDirectories(fs, root);

        var tools = CreateTools(root, config, extensionTools);
        var gitBranch = await GitUtils.GetBranchAsync(root).ConfigureAwait(false);
        var gitStatus = await GitUtils.GetStatusAsync(root).ConfigureAwait(false);
        var packageManager = PackageManagerDetector.Detect(fs, root);
        var configDirectoryName = Path.GetFileName(config.ConfigDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var contextFiles = await ContextFileDiscovery.DiscoverAsync(fs, root, CancellationToken.None, configDirectoryName).ConfigureAwait(false);

        var promptBuilder = new SystemContextBuilder();
        var systemContext = promptBuilder.Build(new SystemContextContext(
            WorkingDirectory: root,
            GitBranch: gitBranch,
            GitStatus: gitStatus,
            PackageManager: packageManager,
            ToolNames: tools.Select(tool => tool.Name).ToList(),
            Skills: skills ?? [],
            CustomInstructions: ResolveCustomText(config, "customInstructions"),
            CustomPrompt: ResolveCustomText(config, "customPrompt"),
            AppendSystemContext: ResolveCustomText(config, "appendSystemPrompt"),
            ContextFiles: contextFiles));

        // Resolve initial API key via AuthManager (auto-refreshes saved creds)
        var model = ResolveModel(config, modelRegistry);

        // Enterprise Copilot accounts use a different API endpoint
        var apiEndpoint = authManager.GetApiEndpoint(model.Provider);
        if (!string.IsNullOrWhiteSpace(apiEndpoint))
        {
            model = model with { BaseUrl = apiEndpoint };
        }

        var capturedAuthManager = authManager;
        var capturedConfig = config;

        var auditHooks = new AuditHooks(verbose: ResolveVerbose(config));
        var safetyHooks = new SafetyHooks();
        var thinkingLevel = ResolveThinkingLevel(config);

        var options = new AgentOptions(
            InitialState: new AgentInitialState(
                SystemContext: systemContext,
                Model: model,
                ThinkingLevel: thinkingLevel,
                Tools: tools),
            Model: model,
            LlmClient: llmClient,
            ProviderMessageTransformer: DefaultProviderMessageTransformer.Create(),
            AgentContextTransformer: (messages, _) => Task.FromResult(messages),
            ProviderExecutionOptionsProvider: async (provider, ct) => new ProviderExecutionOptions
            {
                ApiKey = await capturedAuthManager.GetApiKeyAsync(capturedConfig, provider, ct),
                OnPayload = async (payload, payloadModel) =>
                    extensionRunner is null
                        ? payload
                        : await extensionRunner.OnModelRequestAsync(payload, payloadModel).ConfigureAwait(false)
            },
            SteeringMessageProvider: null,
            FollowUpMessageProvider: null,
            ToolExecutionMode: ToolExecutionMode.Sequential,
            ToolExecutionPolicy: (context, ct) => ExecuteBeforeHookAsync(context, safetyHooks, auditHooks, extensionRunner, config, ct),
            ToolResultTransformer: (context, ct) => ExecuteAfterHookAsync(context, auditHooks, extensionRunner, ct),
            GenerationSettings: new GenerationOptions
            {
                MaxTokens = model.MaxTokens,
                Reasoning = thinkingLevel
            },
            SteeringMode: QueueMode.OneAtATime,
            FollowUpMode: QueueMode.OneAtATime,
            SessionId: null);

        var agent = new BotNexus.Agent.Core.Agent(options);
        WireSessionAutoPersistence(agent, sessionManager, session);
        return agent;
    }

    private static void WireSessionAutoPersistence(BotNexus.Agent.Core.Agent agent, SessionManager? sessionManager, SessionInfo? session)
    {
        if (sessionManager is null || session is null)
        {
            return;
        }

        var currentSession = session;
        var saveLock = new SemaphoreSlim(1, 1);

        _ = agent.Subscribe((@event, eventCt) =>
        {
            if (@event is not MessageEndEvent { Message: AssistantAgentMessage })
            {
                return Task.CompletedTask;
            }

            currentSession = currentSession with
            {
                UpdatedAt = DateTimeOffset.UtcNow,
                MessageCount = agent.State.Messages.Count,
                Model = agent.State.Model.Id
            };
            var snapshot = currentSession;

            _ = Task.Run(async () =>
            {
                await saveLock.WaitAsync().ConfigureAwait(false);
                try
                {
                    await sessionManager.SaveSessionAsync(snapshot, agent.State.Messages).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[warning] Failed to persist session '{snapshot.Id}': {ex.Message}");
                }
                finally
                {
                    saveLock.Release();
                }
            });

            _ = eventCt;
            return Task.CompletedTask;
        });
    }

    private static Task<ToolExecutionDecision?> ExecuteBeforeHookAsync(
        ToolExecutionContext context,
        SafetyHooks safetyHooks,
        AuditHooks auditHooks,
        ExtensionRunner? extensionRunner,
        CodingAgentConfig config,
        CancellationToken cancellationToken)
    {
        auditHooks.RegisterToolCallStart(context.ToolCallRequest.Id);
        return ExecuteBeforeHookCoreAsync(context, safetyHooks, extensionRunner, config, cancellationToken);
    }

    private static async Task<ToolExecutionDecision?> ExecuteBeforeHookCoreAsync(
        ToolExecutionContext context,
        SafetyHooks safetyHooks,
        ExtensionRunner? extensionRunner,
        CodingAgentConfig config,
        CancellationToken cancellationToken)
    {
        var safetyResult = await safetyHooks.ValidateAsync(context, config).ConfigureAwait(false);
        if (safetyResult?.Block == true)
        {
            return safetyResult;
        }

        if (extensionRunner is null)
        {
            return null;
        }

        return await extensionRunner.OnToolCallAsync(
                new ToolCallLifecycleContext(
                    ToolCallLifecycleStage.BeforeExecution,
                    context.ToolCallRequest.Id,
                    context.ToolCallRequest.Name,
                    context.ValidatedArgs),
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<ToolResultTransformResult?> ExecuteAfterHookAsync(
        ToolResultTransformContext context,
        AuditHooks auditHooks,
        ExtensionRunner? extensionRunner,
        CancellationToken cancellationToken)
    {
        var auditResult = await auditHooks.AuditAsync(context).ConfigureAwait(false);
        if (extensionRunner is null)
        {
            return auditResult;
        }

        await extensionRunner.OnToolCallAsync(
                new ToolCallLifecycleContext(
                    ToolCallLifecycleStage.AfterExecution,
                    context.ToolCallRequest.Id,
                    context.ToolCallRequest.Name,
                    context.ValidatedArgs,
                    context.IsError),
                cancellationToken)
            .ConfigureAwait(false);

        var extensionResult = await extensionRunner.OnToolResultAsync(
                new ToolResultLifecycleContext(
                    context.ToolCallRequest.Id,
                    context.ToolCallRequest.Name,
                    context.ValidatedArgs,
                    context.Result,
                    context.IsError),
                cancellationToken)
            .ConfigureAwait(false);

        return MergeAfterResults(auditResult, extensionResult);
    }

    private static ToolResultTransformResult? MergeAfterResults(ToolResultTransformResult? first, ToolResultTransformResult? second)
    {
        if (first is null)
        {
            return second;
        }

        if (second is null)
        {
            return first;
        }

        return new ToolResultTransformResult(
            Content: second.Content ?? first.Content,
            Details: second.Details ?? first.Details,
            IsError: second.IsError ?? first.IsError);
    }

    private static IReadOnlyList<IAgentTool> CreateTools(string workingDirectory, CodingAgentConfig config, IReadOnlyList<IAgentTool>? extensionTools)
    {
        var fileSystem = new FileSystem();
        var tools = new List<IAgentTool>
        {
            new ReadTool(workingDirectory, fileSystem),
            new ListDirectoryTool(workingDirectory, fileSystem),
            new WriteTool(workingDirectory, fileSystem),
            new EditTool(workingDirectory, fileSystem),
            new ShellTool(workingDirectory, config.DefaultShellTimeoutSeconds, ParseShellPreference(config.ShellPreference)),
            new GlobTool(workingDirectory, fileSystem),
            new GrepTool(workingDirectory, fileSystem)
        };

        if (extensionTools is { Count: > 0 })
        {
            tools.AddRange(extensionTools);
        }

        return tools;
    }

    private static LlmModel ResolveModel(CodingAgentConfig config, ModelRegistry modelRegistry)
    {
        var provider = config.Provider ?? "github-copilot";
        var modelId = config.Model ?? "gpt-4.1";

        if (provider.Equals("copilot", StringComparison.OrdinalIgnoreCase))
        {
            provider = "github-copilot";
        }

        var existing = modelRegistry.GetModel(provider, modelId);
        if (existing is not null)
        {
            return existing;
        }

        return new LlmModel(
            Id: modelId,
            Name: modelId,
            Api: "openai-completions",
            Provider: provider,
            BaseUrl: "https://api.individual.githubcopilot.com",
            Reasoning: false,
            Input: ["text"],
            Cost: new ModelCost(0, 0, 0, 0),
            ContextWindow: config.MaxContextTokens,
            MaxTokens: Math.Min(8192, config.MaxContextTokens),
            Headers: new Dictionary<string, string>
            {
                ["User-Agent"] = "GitHubCopilotChat/0.35.0",
                ["Editor-Version"] = "vscode/1.107.0",
                ["Editor-Plugin-Version"] = "copilot-chat/0.35.0",
                ["Copilot-Integration-Id"] = "vscode-chat"
            });
    }

    private static bool ResolveVerbose(CodingAgentConfig config)
    {
        if (!config.Custom.TryGetValue("verbose", out var value) || value is null)
        {
            return false;
        }

        return value switch
        {
            bool flag => flag,
            JsonElement { ValueKind: JsonValueKind.True } => true,
            JsonElement { ValueKind: JsonValueKind.False } => false,
            string text when bool.TryParse(text, out var parsed) => parsed,
            _ => false
        };
    }

    private static ThinkingLevel? ResolveThinkingLevel(CodingAgentConfig config)
    {
        if (!config.Custom.TryGetValue("thinking", out var value))
        {
            return null;
        }

        return value switch
        {
            null => null,
            ThinkingLevel level => level,
            JsonElement { ValueKind: JsonValueKind.String } element => ParseThinkingLevel(element.GetString()),
            string text => ParseThinkingLevel(text),
            _ => null
        };
    }

    private static ThinkingLevel? ParseThinkingLevel(string? value)
    {
        return value?.Trim().ToLowerInvariant() switch
        {
            null => null,
            "off" => null,
            "minimal" => ThinkingLevel.Minimal,
            "low" => ThinkingLevel.Low,
            "medium" => ThinkingLevel.Medium,
            "high" => ThinkingLevel.High,
            "xhigh" => ThinkingLevel.ExtraHigh,
            _ => null
        };
    }

    private static string? ResolveCustomText(CodingAgentConfig config, string key)
    {
        if (!config.Custom.TryGetValue(key, out var value) || value is null)
        {
            return null;
        }

        return value switch
        {
            string text when !string.IsNullOrWhiteSpace(text) => text,
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
            JsonElement { ValueKind: JsonValueKind.Array } element => string.Join(
                Environment.NewLine,
                element.EnumerateArray()
                    .Where(static item => item.ValueKind == JsonValueKind.String)
                    .Select(static item => item.GetString())
                    .Where(static item => !string.IsNullOrWhiteSpace(item))),
            _ => null
        };
    }

    private static ShellPreference ParseShellPreference(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return ShellPreference.Auto;

        return value.Trim().ToLowerInvariant() switch
        {
            "pwsh" or "powershell" => ShellPreference.Pwsh,
            "bash" => ShellPreference.Bash,
            _ => ShellPreference.Auto,
        };
    }
}
