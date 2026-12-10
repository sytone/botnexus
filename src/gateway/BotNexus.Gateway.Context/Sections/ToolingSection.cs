using BotNexus.Gateway.Abstractions.Agents;

namespace BotNexus.Gateway.Context;

/// <summary>Owns the Tooling section's content and source dependencies.</summary>
public sealed class ToolingSection() : ContextSection("tooling", "Tooling", 10, ContextPlacement.Capability, "tooling")
{
    /// <inheritdoc/>
    public override IReadOnlyList<string> Build(ContextResolutionContext context)
    {
        var data = GetGatewayData(context);
        var lines = new List<string>
        {
            "Structured tool definitions are the source of truth for tool names, descriptions, and parameters.",
            "Tool names are case-sensitive. Call tools exactly as listed in the structured tool definitions.",
            "If a tool is present in the structured tool definitions, it is available unless a later tool call reports a policy/runtime restriction.",
            "TOOLS.md does not control tool availability; it is user guidance for how to use external tools."
        };

        lines.AddRange(data.HasCronTool
            ? [
                $"For follow-up at a future time (for example \"check back in 10 minutes\", reminders, run-later work, or recurring tasks), use cron instead of {data.ExecToolName} sleep, yieldMs delays, or {data.ProcessToolName} polling.",
                $"Use {data.ExecToolName}/{data.ProcessToolName} only for commands that start now and continue running in the background.",
                $"For long-running work that starts now, start it once and rely on automatic completion wake when it is enabled and the command emits output or fails; otherwise use {data.ProcessToolName} to confirm completion, and use it for logs, status, input, or intervention.",
                "Do not emulate scheduling with sleep loops, timeout loops, or repeated polling."
            ]
            : [
                $"For long waits, avoid rapid poll loops: use {data.ExecToolName} with enough yieldMs or {data.ProcessToolName}(action=poll, timeout=<ms>).",
                $"For long-running work that starts now, start it once and rely on automatic completion wake when it is enabled and the command emits output or fails; otherwise use {data.ProcessToolName} to confirm completion, and use it for logs, status, input, or intervention."
            ]);

        if (data.HasUpdatePlanTool)
        {
            lines.AddRange(
            [
                "For non-trivial multi-step work, keep a short plan updated with `update_plan`.",
                "Skip `update_plan` for simple tasks, obvious one-step fixes, or work you can finish in a few direct actions.",
                "When you use `update_plan`, keep exactly one step `in_progress` until the work is done.",
                "After calling `update_plan`, continue the work and do not repeat the full plan unless the user asks."
            ]);
        }

        lines.Add("If a task is more complex or takes longer, use spawn_subagent. By default spawn awaits completion; background=true returns early. Use manage_subagent action=wait to join background work. Completion does not push an automatic inbound turn. Use action=result/history for repeatable read-only retained child results/tool evidence from the original parent session; live messaging and steering are unsupported.");
        lines.Add("Do not poll list_subagents or sessions in a loop; use manage_subagent wait to join, and inspect status/result/history on demand.");
        lines.Add(string.Empty);
        lines.Add(BuildExecApprovalPromptGuidance(data.RuntimeChannel, data.InlineButtonsEnabled));
        lines.Add("Never execute /approve through exec or any other shell/tool path; /approve is a user-facing approval command, not a shell command.");
        lines.Add("Treat allow-once as single-command only: if another elevated command needs approval, request a fresh /approve and do not claim prior approval covered it.");
        lines.Add("When approvals are required, preserve and show the full command/script exactly as provided (including chained operators like &&, ||, |, ;, or multiline shells) so the user can approve what will actually run.");
        return lines;
    }

    private static string BuildExecApprovalPromptGuidance(string? runtimeChannel, bool inlineButtonsEnabled)
    {
        var usesNativeApprovalUi = string.Equals(runtimeChannel, "webchat", StringComparison.OrdinalIgnoreCase)
            || inlineButtonsEnabled;
        return usesNativeApprovalUi
            ? "When exec returns approval-pending on this channel, rely on native approval card/buttons when they appear and do not also send plain chat /approve instructions. Only include the concrete /approve command if the tool result says chat approvals are unavailable or only manual approval is possible."
            : "When exec returns approval-pending, include the concrete /approve command from tool output as plain chat text for the user, and do not ask for a different or rotated code.";
    }
}
