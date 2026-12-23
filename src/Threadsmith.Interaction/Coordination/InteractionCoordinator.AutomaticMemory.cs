namespace Threadsmith.Interaction.Coordination;

using System.Text;
using Threadsmith.Interaction.Contracts;
using Threadsmith.Interaction.Presentation;

public sealed partial class InteractionCoordinator
{
    private async Task HandleAutomaticHistoryCommandAsync(string repositoryIdentity, string argument, CancellationToken cancellationToken)
    {
        // Resolve the host boundary before reading or clearing repository data.
        var operations = _automaticMemoryHistory ?? throw new InvalidOperationException("Automatic memory history is not available.");
        if (argument.Equals("clear", StringComparison.OrdinalIgnoreCase))
        {
            var confirmation = await _surface.SelectAsync("Clear all automatic history? Ordinary memories stay unchanged.", ["No", "Yes, clear"], cancellationToken);
            if (confirmation != 1)
            {
                await _surface.WriteAsync("Automatic history clear cancelled.\n", PresentationTextRole.Status, cancellationToken);
                return;
            }

            await operations.ClearAsync(repositoryIdentity, confirmed: true, cancellationToken: cancellationToken);
            await _surface.WriteAsync("Automatic history cleared.\n", PresentationTextRole.Status, cancellationToken);
            return;
        }

        // Reject extra text instead of turning it into a storage action.
        if (argument.Length > 0)
        {
            throw new ArgumentException("Use /memory automatic [clear].", nameof(argument));
        }

        // Present historical evidence without adding a conversation message.
        var history = await operations.LoadAsync(repositoryIdentity, null, cancellationToken);
        while (true)
        {
            await _surface.WriteAsync(FormatHistoryPage(history), PresentationTextRole.Memory, cancellationToken);
            if (history.Older is not { } older || await _surface.SelectAsync("Automatic memory history", ["Done", "Show older summaries"], cancellationToken) != 1)
            {
                return;
            }

            history = await operations.LoadAsync(repositoryIdentity, older, cancellationToken);
        }
    }

    private static string FormatHistoryPage(AutomaticMemoryHistorySnapshot history)
    {
        // Label partial results without counting the entire retained history.
        var text = new StringBuilder($"Automatic memory: {(history.Enabled ? "Enabled" : "Disabled")} | {history.CountLabel}\n");
        foreach (var warning in history.Warnings)
        {
            text.AppendLine("Warning: " + warning);
        }

        // Preserve the storage tie-breaker across page boundaries.
        foreach (var entry in history.Entries)
        {
            text.AppendLine($"{entry.CompletedUtc:O} | {entry.Kind}\n{entry.Summary}");
            if (entry.Concepts.Count > 0)
            {
                text.AppendLine(string.Join(" · ", entry.Concepts));
            }
        }

        return text.ToString();
    }
}
