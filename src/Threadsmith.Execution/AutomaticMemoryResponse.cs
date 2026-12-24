namespace Threadsmith.Execution;

using System.Text.Json;
using Threadsmith.Core;

/// <summary>Validates extraction output without permitting partial or unknown response shapes.</summary>
internal static class AutomaticMemoryResponse
{
    /// <summary>Returns validated historical content or an explicit discard decision.</summary>
    public static AutomaticTurnSummary? Parse(AutomaticMemoryTurnSnapshot snapshot, string text, string promptVersion, IOutputSanitizer sanitizer)
    {
        // Enumerate fields so duplicate JSON properties cannot overwrite an earlier decision.
        using var document = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 8 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("Automatic memory response must be an object.");
        }

        var fields = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in root.EnumerateObject())
        {
            if (!fields.Add(property.Name) || property.Name is not ("retain" or "kind" or "summary" or "concepts"))
            {
                throw new InvalidDataException("Automatic memory response has duplicate or unknown fields.");
            }
        }

        if (!root.TryGetProperty("retain", out var retain) || retain.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw new InvalidDataException("Automatic memory response requires a boolean retain field.");
        }

        if (!retain.GetBoolean())
        {
            return fields.Count == 1 ? null : throw new InvalidDataException("A discarded response must contain only retain.");
        }

        // Retained output must supply exactly the five supported kinds and complete content fields.
        if (fields.Count != 4)
        {
            throw new InvalidDataException("A retained response requires all extraction fields.");
        }

        var kind = root.GetProperty("kind").GetString() switch
        {
            "decision" => ManagedRepositoryMemoryKind.Decision,
            "constraint" => ManagedRepositoryMemoryKind.Constraint,
            "finding" => ManagedRepositoryMemoryKind.Finding,
            "requirement" => ManagedRepositoryMemoryKind.Requirement,
            "convention" => ManagedRepositoryMemoryKind.Convention,
            _ => throw new InvalidDataException("Automatic memory kind is not supported."),
        };
        var summary = root.GetProperty("summary").GetString();
        ArgumentException.ThrowIfNullOrWhiteSpace(summary);
        if (summary.Length > AutomaticTurnSummary.MaximumTextCharacters || summary != summary.Trim() || summary != sanitizer.Sanitize(summary))
        {
            throw new InvalidDataException("Automatic memory summary is unsafe or oversized.");
        }

        // Normalize through the shared concept contract, rejecting unsafe text before normalization.
        var conceptArray = root.GetProperty("concepts");
        if (conceptArray.ValueKind != JsonValueKind.Array || conceptArray.GetArrayLength() > MemoryConcepts.MaximumPerInput)
        {
            throw new InvalidDataException("Automatic memory concepts must be a bounded array.");
        }

        var concepts = conceptArray.EnumerateArray().Select(item => item.GetString()
            ?? throw new InvalidDataException("Automatic memory concepts must be strings.")).ToArray();
        if (concepts.Any(concept => concept != sanitizer.Sanitize(concept)))
        {
            throw new InvalidDataException("Automatic memory concepts contain unsafe text.");
        }

        return new AutomaticTurnSummary(
            snapshot.RepositoryIdentity,
            snapshot.SessionId.Value.ToString("D"),
            snapshot.RunId.Value.ToString("D"),
            snapshot.CompletedUtc,
            snapshot.Profile.ProfileId.Value.ToString("D"),
            promptVersion,
            kind,
            summary,
            MemoryConcepts.Normalize(concepts));
    }
}
