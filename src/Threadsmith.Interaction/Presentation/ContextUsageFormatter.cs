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

        // Group memory text by inclusion and memory type.
        var output = new StringBuilder();

        // Process each included or omitted memory group.
        foreach (var group in items
            .Where(item => includeStandingPreferences || item.MemoryType != RepositoryMemoryType.StandingPreference)
            .GroupBy(item => (item.Included, item.MemoryType)))
        {
            var heading = group.Key.MemoryType == RepositoryMemoryType.StandingPreference
                ? "Repository standing preferences to guide exploration and/or implementation:"
                : "Situational memories that may be useful to guide exploration and/or implementation:";

            // Identify memories that were not sent with the request.
            if (!group.Key.Included)
            {
                heading = "Repository memories omitted from this request:";
            }

            // Write each group under its request-specific heading.
            output.Append(heading).Append("\n\n");

            // Keep each memory in a separate list entry.
            foreach (var item in group)
            {
                output.Append("- ").Append(item.Text.ReplaceLineEndings("\n").Replace("\n", "\n  ", StringComparison.Ordinal)).Append('\n');
                output.Append('\n');
            }
        }

        // Remove terminal controls from the complete memory display.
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

    /// <summary>Compares the admission estimate with usage from the same invocation only.</summary>
    public static string InputComparison(ContextUsageSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        // Explain missing usage before comparing token counts.
        if (snapshot.ObservedInputTokens is not { } observed)
        {
            return snapshot.HasUsageObservation
                ? "Provider-reported input: unavailable (usage was not supplied)."
                : "Provider-reported input: unavailable (usage not yet observed).";
        }

        // Estimated normalized usage must not be labeled as a provider report.
        if (snapshot.UsageIsEstimate)
        {
            return $"Observed input: {observed.ToString("N0", CultureInfo.InvariantCulture)} tokens (estimated, not provider-reported).";
        }

        // A zero report is valid, but it cannot be the denominator of a relative difference.
        var difference = snapshot.InputTokens - observed;
        var delta = difference.ToString("+#,0;-#,0;0", CultureInfo.InvariantCulture);
        var relative = observed > 0
            ? $" ({(100d * difference / observed).ToString("+0.0;-0.0;0.0", CultureInfo.InvariantCulture)}%)"
            : string.Empty;
        return $"Provider-reported input: {observed.ToString("N0", CultureInfo.InvariantCulture)} tokens; Estimate - reported: {delta} tokens{relative}.";
    }

    /// <summary>Formats the identical frozen snapshot for interactive presentation.</summary>
    public static string Format(ContextUsageSnapshot? snapshot)
    {
        // Show the unavailable state when no request was captured.
        if (snapshot is null)
        {
            return Unavailable + "\n";
        }

        // Show request identity and totals before the detailed contributions.
        var text = new StringBuilder();
        text.AppendLine($"Context usage — Estimated — {Label(snapshot.ModelName ?? snapshot.ModelProfileId?.Value.ToString() ?? "Model unknown")}");
        text.AppendLine($"{snapshot.Stage}, round {snapshot.Round + 1}; {snapshot.CapturedAt:O}; {(snapshot.DispatchStarted ? "submitted" : "prepared; submission not observed")}");
        text.AppendLine($"Estimated input: {snapshot.InputTokens:N0}; Window: {snapshot.ContextWindow?.ToString("N0", CultureInfo.InvariantCulture) ?? "?"}; Used: {Percent(snapshot.InputTokens, snapshot.ContextWindow)}; Output reserve: {snapshot.OutputReserve:N0}");
        text.AppendLine(InputComparison(snapshot));
        text.AppendLine($"Host-stable prefix: {snapshot.StablePrefixTokens:N0} tokens; cache eligible. Actual cache use requires provider telemetry.");
        text.AppendLine(snapshot.EstimationBasis);

        // Show ordered leaf contributions separately from the request-level totals above.
        var contributions = OrderedContributions(snapshot).ToArray();
        var stablePrefixCount = StablePrefixContributionCount(snapshot);

        // Mark each contribution within the stable prefix.
        for (var index = 0; index < contributions.Length; index++)
        {
            var item = contributions[index];
            var marker = index < stablePrefixCount
                ? index == stablePrefixCount - 1 ? '└' : '│'
                : ' ';
            text.AppendLine($"{marker}[{Label(item.Container)}] {Label(item.Label)}: {item.Tokens:N0} ({Percent(item.Tokens, snapshot.InputTokens)})");
        }

        // Show category totals independently of contribution order.
        text.AppendLine("Categories — % of input (rounded)");

        // Write each category share of the total input.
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
