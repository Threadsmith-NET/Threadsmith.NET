namespace Threadsmith.Interaction.Presentation;

using System.Globalization;
using System.Text;
using Threadsmith.Core;
using Threadsmith.Interaction.Markdown;

/// <summary>Shared size-only labels, percentages and category accounting for both frontends.</summary>
public static class ContextUsageFormatter
{
    /// <summary>Formats captured memories as grouped Markdown, optionally suppressing standing preferences in automatic output.</summary>
    public static string FormatMemoryContext(IEnumerable<RepositoryMemoryContextItemProjection> items, bool includeStandingPreferences = true)
    {
        ArgumentNullException.ThrowIfNull(items);
        var output = new StringBuilder();
        foreach (var group in items
            .Where(item => includeStandingPreferences || item.Ownership == RepositoryMemoryOwnership.Intelligence || item.MemoryType != RepositoryMemoryType.StandingPreference)
            .GroupBy(item => (item.Included, item.Ownership, item.MemoryType)))
        {
            var heading = group.Key.Ownership == RepositoryMemoryOwnership.Intelligence
                ? "Repository Intelligence that may be useful to guide exploration and/or implementation:"
                : group.Key.MemoryType == RepositoryMemoryType.StandingPreference
                    ? "Repository standing preferences to guide exploration and/or implementation:"
                    : "Situational memories that may be useful to guide exploration and/or implementation:";
            if (!group.Key.Included)
            {
                heading = group.Key.Ownership == RepositoryMemoryOwnership.Intelligence
                    ? "Repository Intelligence omitted from this request:"
                    : "Repository memories omitted from this request:";
            }

            output.Append(heading).Append("\n\n");
            foreach (var item in group)
            {
                output.Append("- ").Append(item.Text.ReplaceLineEndings("\n").Replace("\n", "\n  ", StringComparison.Ordinal)).Append('\n');
                if (item.Supports.Count > 0)
                {
                    output.Append("\n  Supporting files:\n\n");
                }

                foreach (var support in item.Supports)
                {
                    output.Append("  - ").Append(support.Path);
                    if (support.IsDirty)
                    {
                        output.Append(" (changed since collection)");
                    }

                    if (support.IsUnknown)
                    {
                        output.Append(" (observation gap; current state uncertain)");
                    }

                    output.Append('\n');
                }

                output.Append('\n');
            }
        }

        return TerminalControlEncoder.Encode(output.ToString());
    }

    /// <summary>Formats all memory content from a frozen request for the shared context viewer.</summary>
    public static string FormatMemories(ContextUsageSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return snapshot.Memories.Count == 0
            ? "No memory content was included in this request."
            : FormatMemoryContext(snapshot.Memories);
    }

    /// <summary>Explains why no actual request can yet be inspected.</summary>
    public const string Unavailable = "No captured request usage is available. Send a request first; resumed sessions need a new request.";

    /// <summary>Enumerates included contributions in prepared order without parent totals or empty rows.</summary>
    public static IEnumerable<ContextUsageComponent> OrderedContributions(ContextUsageSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return Leaves(snapshot.Components).Where(item => item.Tokens > 0);
    }

    /// <summary>Counts visible rows in the initial host-stable prefix.</summary>
    public static int StablePrefixContributionCount(ContextUsageSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return Leaves(snapshot.Components.Take(snapshot.StablePrefixComponentCount))
            .Count(item => item.Tokens > 0);
    }

    /// <summary>Aggregates non-overlapping contributions independently of the viewport.</summary>
    public static IReadOnlyList<ContextUsageComponent> Categories(ContextUsageSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return OrderedContributions(snapshot).GroupBy(item => item.Category, StringComparer.Ordinal)
            .Select(group => new ContextUsageComponent(group.Key, group.Key, group.Key, "% of input", group.Sum(item => item.Tokens)))
            .Where(item => item.Tokens > 0).OrderByDescending(item => item.Tokens).ThenBy(item => item.Label, StringComparer.Ordinal).ToArray();
    }

    /// <summary>Formats an overflow-safe share with honest tiny and unknown values.</summary>
    public static string Percent(long amount, long? total)
    {
        return total is not > 0 ? "?%"
        : amount > 0 && (double)amount / total.Value < 0.001 ? "<0.1%"
        : (100d * amount / total.Value).ToString("0.0", CultureInfo.InvariantCulture) + "%";
    }

    /// <summary>Bounds and neutralizes external display labels.</summary>
    public static string Label(string value)
    {
        return TerminalControlEncoder.Encode(value.Length > 512 ? value[..512] + "…" : value).ReplaceLineEndings(" ").Replace('\t', ' ');
    }

    /// <summary>Formats the identical frozen snapshot for interactive presentation.</summary>
    public static string Format(ContextUsageSnapshot? snapshot)
    {
        if (snapshot is null)
        {
            return Unavailable + "\n";
        }

        var text = new StringBuilder();
        text.AppendLine($"Context usage — Estimated — {Label(snapshot.ModelName ?? snapshot.ModelProfileId?.Value.ToString() ?? "Model unknown")}");
        text.AppendLine($"{snapshot.Stage}, round {snapshot.Round + 1}; {snapshot.CapturedAt:O}; {(snapshot.DispatchStarted ? "submitted" : "prepared; submission not observed")}");
        text.AppendLine($"Input: {snapshot.InputTokens:N0}; Window: {snapshot.ContextWindow?.ToString("N0", CultureInfo.InvariantCulture) ?? "?"}; Used: {Percent(snapshot.InputTokens, snapshot.ContextWindow)}; Output reserve: {snapshot.OutputReserve:N0}");
        text.AppendLine($"Host-stable prefix: {snapshot.StablePrefixTokens:N0} tokens; cache eligible. Actual cache use requires provider telemetry.");
        text.AppendLine(snapshot.EstimationBasis);

        // Show ordered leaf contributions separately from the request-level totals above.
        var contributions = OrderedContributions(snapshot).ToArray();
        var stablePrefixCount = StablePrefixContributionCount(snapshot);
        for (var index = 0; index < contributions.Length; index++)
        {
            var item = contributions[index];
            var marker = index < stablePrefixCount
                ? index == stablePrefixCount - 1 ? '└' : '│'
                : ' ';
            text.AppendLine($"{marker}[{Label(item.Container)}] {Label(item.Label)}: {item.Tokens:N0} ({Percent(item.Tokens, snapshot.InputTokens)})");
        }

        text.AppendLine("Categories — % of input (rounded)");
        foreach (var item in Categories(snapshot))
        {
            text.AppendLine($"  {item.Label}: {item.Tokens:N0} ({Percent(item.Tokens, snapshot.InputTokens)})");
        }

        return text.ToString();
    }

    private static IEnumerable<ContextUsageComponent> Leaves(IEnumerable<ContextUsageComponent> components)
    {
        return components.SelectMany(item => item.Children.Count == 0 ? [item] : Leaves(item.Children));
    }
}
