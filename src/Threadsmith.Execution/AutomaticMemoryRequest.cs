namespace Threadsmith.Execution;

using System.Text.Json;
using Threadsmith.Core;
using Threadsmith.Models;

/// <summary>Prepares tool-free extraction requests and validates complete embedding input.</summary>
internal static class AutomaticMemoryRequest
{
    /// <summary>Admits one tool-free request using a frozen trusted model selection.</summary>
    public static ModelStreamRequest Prepare(IModelProvider provider, IOutputSanitizer sanitizer, string prompt, AutomaticMemoryTurnSnapshot snapshot)
    {
        // Preserve sensitivity and cost constraints with the trusted compaction selection.
        var profile = snapshot.Profile;
        var sensitive = snapshot.ContainsSensitiveData || snapshot.SelectionConstraints.ContainsSensitiveData;
        if (sensitive && profile.SensitiveDataPolicy == ModelSensitiveDataPolicy.Prohibited)
        {
            throw new InvalidOperationException("The automatic memory profile prohibits sensitive input.");
        }

        if (snapshot.SelectionConstraints.MaximumCombinedCostPerMillionTokens is { } maximum
            && (profile.Cost.AdmissionCombinedPerMillionTokens is not { } cost || cost > maximum))
        {
            throw new InvalidOperationException("The automatic memory profile exceeds the request cost ceiling.");
        }

        // Encode turn data separately from the loaded extraction prompt and provider instructions.
        var input = JsonSerializer.Serialize(new
        {
            userRequest = sanitizer.Sanitize(snapshot.UserRequest),
            clarifications = snapshot.Clarifications.Select(sanitizer.Sanitize).ToArray(),
            finalResponse = sanitizer.Sanitize(snapshot.FinalResponse),
            evidence = snapshot.Evidence.Select(sanitizer.Sanitize).ToArray(),
            concepts = snapshot.Concepts,
        });
        ModelMessage[] messages =
        [
            new() { Role = ModelMessageRole.System, SectionId = "automatic-memory-extraction", Content = [new ModelContentPart { Content = prompt }] },
            new() { Role = ModelMessageRole.User, SectionId = "automatic-memory-turn-data", Content = [new ModelContentPart { Content = input }] },
        ];
        var reserve = Math.Min(2048, profile.OutputReserveTokens);
        if (reserve <= 0 || profile.ContextWindowTokens <= reserve)
        {
            throw new InvalidOperationException("The automatic memory profile has no request capacity.");
        }

        // Use the same exact provider preparation and wire estimator as foreground compaction.
        var estimate = ModelWireEstimator.Estimate(messages, [], ToolTransportMode.Native, 0, reserve, profile.ProviderInstructions);
        var prepared = ModelRequestPreparation.Prepare(provider, new ModelStreamRequest
        {
            RunId = snapshot.RunId,
            Input = input,
            Messages = messages,
            WorkloadClass = WorkloadClass.Summary,
            ResolvedProfileId = profile.ProfileId,
            ReasoningLevel = profile.ReasoningLevel,
            IncludeReasoningText = false,
            AllowMultipleToolCalls = false,
            MaximumOutputTokens = reserve,
            ContainsSensitiveData = sensitive,
            SelectionConstraints = snapshot.SelectionConstraints with { ContainsSensitiveData = sensitive },
            ProviderInstructions = profile.ProviderInstructions,
            AdmissionCost = profile.Cost,
            AdmissionContextWindowTokens = profile.ContextWindowTokens,
            AdmissionOutputTokenCeiling = profile.EnforcesRequestOutputTokenLimit ? reserve : profile.MaximumOutputTokens,
            WireEstimate = estimate,
        });
        if (prepared.WireEstimate is not { } wire || wire.TotalCapacityTokens > profile.ContextWindowTokens)
        {
            throw new InvalidOperationException("The automatic memory request exceeds the selected context window.");
        }

        return prepared;
    }

    /// <summary>Rejects truncated, oversized, or invalid embedding results.</summary>
    public static void ValidateEmbedding(AutomaticMemoryOptions options, TextEmbeddingModelDescriptor model, TextEmbeddingResult embedding)
    {
        // Require complete input accounting before storage.
        var maximum = Math.Min(256, Math.Min(options.MaximumSummaryTokens, model.MaxInputTokens));
        if (embedding.WasTruncated || embedding.InputTokenCount <= 0 || embedding.InputTokenCount > maximum
            || model.Dimensions <= 0 || embedding.Vector.Length != model.Dimensions)
        {
            throw new InvalidDataException("Automatic memory exceeds the complete embedding input contract.");
        }

        // Require a finite, nonzero unit vector in the captured model's space.
        double norm = 0;
        foreach (var value in embedding.Vector.Span)
        {
            if (!float.IsFinite(value))
            {
                throw new InvalidDataException("Automatic memory embedding is not finite.");
            }

            norm += (double)value * value;
        }

        if (Math.Abs(norm - 1) > 0.01)
        {
            throw new InvalidDataException("Automatic memory embedding is not normalized.");
        }
    }
}
