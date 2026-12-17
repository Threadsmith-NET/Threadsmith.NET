namespace Threadsmith.Interaction.Commands;

using System.Collections.Frozen;
using System.Text;

/// <summary>Describes one fixed interactive command for parsing and help projection.</summary>
/// <param name="Name">Canonical slash-command name.</param>
/// <param name="Usage">Exact usage text shown in help.</param>
/// <param name="Description">Exact help description.</param>
/// <param name="IsFrontendLocal">Whether the command is handled by the composed frontend.</param>
public sealed record InteractiveCommandDescriptor(
    string Name,
    string Usage,
    string Description,
    bool IsFrontendLocal = false);

/// <summary>Owns the fixed ordered host command catalog.</summary>
public static class InteractiveCommandCatalog
{
    private const int DescriptionColumn = 42;

    private static readonly InteractiveCommandDescriptor[] Entries =
    [
        new("/agents", "/agents [<delegationId> [cancel|cancel-child <assignmentId>]] | manage | {verify|enable|disable} <agentId>", "Manage agent packages or inspect/cancel delegation trees"),
        new("/auth", "/auth openai-codex [login|status|logout]", "Manage Codex authentication"),
        new("/clone", "/clone", "Clone governed context into an independent session"),
        new("/code_explore_inspect", "/code_explore_inspect {on|off}", "Show future code_explore outputs in the tool block for this session"),
        new("/code_explore_output", "/code_explore_output {structured|markdown}", "Set code_explore output format for this session"),
        new("/command-policy", "/command-policy <shell> [inspect|revoke <id>|reload|reset-session]", "Manage command rules and exact remembered approvals locally"),
        new("/context", "/context [mode|inspect|map|compact]", "Inspect context; map shows actual request usage; compact is retired"),
        new("/extensions", "/extensions", "Browse and toggle loaded extensions"),
        new("/fetch-authorize", "/fetch-authorize <url> [redirect ...]", "Authorize one exact GET URL chain for web_request"),
        new("/goal", GoalCommandParser.Usage, "Show, set, or cancel the session goal"),
        new("/help", "/help", "Show commands"),
        new("/hooks", "/hooks [list|inspect|enable|disable|test|approve|revoke|audit]", "Browse and toggle lifecycle hooks"),
        new("/intelligence", "/intelligence [onboard [depth]|refresh|archeology <question>|enable|disable|reset|status]", "Collect or investigate repository architecture"),
        new("/mcp", "/mcp [list|inspect|connect|disconnect|reconnect|capabilities|capability|enable|disable|resource read|prompt get|auth|logout|revoke|switch-account|diagnose]", "Manage MCP connections and capabilities"),
        new("/memory", "/memory [remember|list|inspect|update|forget]", "Manage local repository memory"),
        new("/models", "/models [status|refresh <provider-id>]", "Select a model or maintain discovery metadata"),
        new("/new", "/new", "Start a fresh independent session"),
        new("/open", "/open [path]", "Open a repository and choose trust"),
        new("/policy", "/policy [name|current]", "Choose local repository mutation permission or report requested/effective policy"),
        new("/quit", "/quit", "End the interactive session"),
        new("/reasoning", "/reasoning [level]", "Set reasoning effort using the active model's configured levels"),
        new("/resume", "/resume [id]", "Resume a durable repository session"),
        new("/semantic_refresh", "/semantic_refresh", "Force and await a complete semantic refresh"),
        new("/skills", "/skills [list|refresh|inspect|provenance|install|uninstall|verify|enable|disable|pin|use|continue|resume|status|cancel]", "Browse, verify, and toggle skills"),
        new("/theme", "/theme [id|current]", "Select, change, or report the active theme", IsFrontendLocal: true),
        new("/thinking", "/thinking [on|off]", "Stream future reasoning (Ctrl+T toggles on an empty composer)"),
        new("/tips", "/tips", "Show all tips locally without adding them to model context"),
        new("/tools", "/tools", "Browse and toggle repository tool availability"),
        new("/toolstats", "/toolstats [reset]", "Inspect or reset repository tool completion counts and durations"),
        new("/trust", "/trust [inspect|read|build|mutation|automation]", "Remember repository trust upgrades in user-owned permissions"),
        new("/validation_recover", "/validation_recover", "Accept current diagnostics as a new baseline after confirmation"),
        new("/workload_resolver", "/workload_resolver [status|enable|disable]", "Configure workload resolution for repository semantic loads"),
    ];

    private static readonly FrozenDictionary<string, InteractiveCommandDescriptor> ByName = Entries
        .ToFrozenDictionary(entry => entry.Name, StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets the ordered immutable command descriptors.</summary>
    public static IReadOnlyList<InteractiveCommandDescriptor> All { get; } = Array.AsReadOnly(Entries);

    /// <summary>Finds a command by canonical name.</summary>
    /// <param name="name">Slash-command name.</param>
    /// <param name="descriptor">Matching descriptor.</param>
    /// <returns><see langword="true" /> when the fixed catalog contains the command.</returns>
    public static bool TryGet(string name, out InteractiveCommandDescriptor? descriptor)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (ByName.TryGetValue(name, out var match))
        {
            descriptor = match;
            return true;
        }

        descriptor = null;
        return false;
    }

    /// <summary>Formats the exact ordered help projection.</summary>
    /// <returns>Help text including the ordinary-input instruction.</returns>
    public static string FormatHelp()
    {
        var output = new StringBuilder();
        foreach (var entry in Entries)
        {
            if (entry.Usage.Length >= DescriptionColumn)
            {
                output.AppendLine(entry.Usage);
                output.Append(' ', DescriptionColumn);
            }
            else
            {
                output.Append(entry.Usage.PadRight(DescriptionColumn, ' '));
            }

            output.AppendLine(entry.Description);
        }

        output.AppendLine("Submit any other text to Threadsmith.");
        return output.ToString();
    }
}
