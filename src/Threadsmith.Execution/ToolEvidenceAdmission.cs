namespace Threadsmith.Execution;

using System.Text.Json;
using Threadsmith.Context;
using Threadsmith.Core;
using Threadsmith.Models;
using Threadsmith.Tools;

/// <summary>Admits tool results and source dependencies into the governed evidence store.</summary>
internal static class ToolEvidenceAdmission
{
    /// <summary>Reserves tool pixels within the remaining request capacity and records explicit omissions.</summary>
    public static ToolInvocationResult AdmitImages(ToolInvocationResult result, List<ImageArtifact> reservedImages)
    {
        if (result.Images.Count == 0)
        {
            return result;
        }

        var bytes = reservedImages.Sum(image => (long)image.ByteLength);
        var admitted = new List<ImageArtifact>();
        var omitted = new List<ImageArtifact>();
        foreach (var image in result.Images)
        {
            if (reservedImages.Count >= ImageArtifactLimits.MaximumCount
                || bytes + image.ByteLength > ImageArtifactLimits.MaximumRequestBytes)
            {
                omitted.Add(image);
                continue;
            }

            admitted.Add(image);
            reservedImages.Add(image);
            bytes += image.ByteLength;
        }

        if (omitted.Count == 0)
        {
            return result;
        }

        var receipt = JsonSerializer.Serialize(new
        {
            omittedImagePixels = omitted.Select(image => new
            {
                artifactId = image.Id,
                reason = "aggregate-image-limit",
                image.ByteLength,
                image.Width,
                image.Height,
            }),
            maximumImages = ImageArtifactLimits.MaximumCount,
            maximumImageBytes = ImageArtifactLimits.MaximumRequestBytes,
        });
        return result with
        {
            Images = admitted.ToArray(),
            IsTruncated = true,
            ModelResultContent = (result.ModelResultContent ?? result.ResultJson ?? result.Error ?? string.Empty) + "\n" + receipt,
        };
    }

    /// <summary>Admits tool output with every declared source dependency and available file digest.</summary>
    public static async Task<EvidenceId> AdmitEvidenceAsync(
        IEvidenceStore store, SessionId sessionId, RunId runId, string repositoryPath, ToolInvocationResult result, string content, CancellationToken cancellationToken)
    {
        var source = result.Sources.Count > 0 ? result.Sources[0] : default;
        var dependencies = GetFileDependencies(result, repositoryPath);
        var range = (dependencies.Count > 0 ? dependencies[0] : default)?.Range;
        var evidenceId = EvidenceId.New();
        await store.AddAsync(
            new Evidence
            {
                EvidenceId = evidenceId,
                SessionId = sessionId,
                RunId = runId,
                Kind = result.Succeeded ? EvidenceKind.ToolResult : EvidenceKind.Failure,
                Content = content,
                Images = result.Images.ToArray(),
                Provenance = new EvidenceProvenance
                {
                    RepositoryPath = repositoryPath,
                    SourcePath = source?.Identifier,
                    SourceRange = range,
                    ToolInvocationId = result.ToolInvocationId,
                    SemanticConfidence = ReadSemanticConfidence(result.ToolId, result.ResultJson ?? content),
                    Source = $"tool:{result.ToolId}",
                },
                FileDependencies = dependencies,
                CollectedAt = DateTimeOffset.UtcNow,
                Relevance = result.Succeeded ? 0.8 : 1,
                EstimatedTokens = checked(Math.Max(1, (content.Length + 3) / 4) + result.Images.Sum(ModelImages.EstimateTokens)),
                InvalidationKeys = GetInvalidationKeys(result),
                SemanticObservedAt = GetSemanticObservation(result),
            },
            cancellationToken);
        return evidenceId;
    }

    /// <summary>Extracts every declared file dependency for parent and child evidence admission.</summary>
    public static IReadOnlyList<EvidenceFileDependency> GetFileDependencies(ToolInvocationResult result, string repositoryPath)
    {
        ReadFileOutput? read = null;
        if (result.Succeeded && result.ToolId == "read_file" && result.ResultJson is { } json)
        {
            try
            {
                read = JsonSerializer.Deserialize<ReadFileOutput>(json);
            }
            catch (JsonException)
            {
                // Bounded/omitted tool output cannot establish a source identity.
            }
        }

        if (string.IsNullOrWhiteSpace(read?.Path))
        {
            read = null;
        }

        // Attach read identities only to matching file sources, preserving explicit nested-read metadata.
        var range = read?.EndLine is { } end ? new SourceRange(read.StartLine, 1, end, 1) : null;
        var comparer = RepositoryPathPolicy.GetPathComparer(repositoryPath);
        return result.Sources.Where(item => item.Kind.Equals("file", StringComparison.OrdinalIgnoreCase))
            .Select(item =>
            {
                var path = SourceEvidence.NormalizePath(repositoryPath, item.Identifier);
                var digest = read is not null && comparer.Equals(SourceEvidence.NormalizePath(repositoryPath, read.Path), path)
                    ? read.FileSha256 ?? read.ContentDigest : null;
                return new EvidenceFileDependency(path, item.ReadDigest ?? digest, item.ReadRange ?? range, item.NestedReadAt ?? result.ReadObservedAt);
            }).ToArray();
    }

    /// <summary>Retains host-observed page dependencies without keeping read bodies.</summary>
    internal static IEnumerable<ToolProvenanceSource> GetScriptReadSources(ToolInvocationResult result, string repositoryPath)
    {
        if (IsSemanticEvidenceTool(result.ToolId))
        {
            return [new ToolProvenanceSource("semantic", result.ToolId) { NestedReadAt = result.ObservationStartedAt }];
        }

        var observedAt = result.ReadObservedAt ?? DateTimeOffset.UtcNow;
        return result.ToolId == "read_file"
            ? GetFileDependencies(result, repositoryPath).Select(dependency => new ToolProvenanceSource("file", dependency.Path)
            {
                ReadDigest = dependency.Sha256,
                ReadRange = dependency.Range,
                NestedReadAt = observedAt,
            })
            : [];
    }

    /// <summary>Includes semantic invalidation for direct and script-mediated lookups, even empty ones.</summary>
    internal static string[] GetInvalidationKeys(ToolInvocationResult result)
    {
        return IsSemanticEvidenceTool(result.ToolId) || result.Sources.Any(source => source.Kind == "semantic")
            ? ["repository", "semantic"]
            : ["repository"];
    }

    /// <summary>Returns the earliest semantic observation used by the outer result.</summary>
    internal static DateTimeOffset? GetSemanticObservation(ToolInvocationResult result) => result.Sources
        .Where(source => source.Kind == "semantic").Min(source => source.NestedReadAt);

    private static SemanticConfidenceLevel ReadSemanticConfidence(string toolId, string content)
    {
        if (!IsSemanticEvidenceTool(toolId))
        {
            return SemanticConfidenceLevel.None;
        }

        try
        {
            using var document = JsonDocument.Parse(content);
            return ReadSemanticConfidence(document.RootElement);
        }
        catch (JsonException)
        {
            return SemanticConfidenceLevel.None;
        }
    }

    private static bool IsSemanticEvidenceTool(string toolId)
    {
        return toolId is "code_explore"
            or "find_symbol"
            or "find_references"
            or "find_implementations"
            or "call_hierarchy"
            or "symbol_impact"
            or "csharp_pattern_search"
            or "generated_code_query";
    }

    private static SemanticConfidenceLevel ReadSemanticConfidence(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (TryReadConfidenceProperty(element, "confidence", out var confidence)
                || TryReadConfidenceProperty(element, "semanticConfidence", out confidence))
            {
                return confidence;
            }
        }

        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                var confidence = ReadSemanticConfidence(item);
                if (confidence != SemanticConfidenceLevel.None)
                {
                    return confidence;
                }
            }
        }

        return SemanticConfidenceLevel.None;
    }

    private static bool TryReadConfidenceProperty(
        JsonElement element,
        string propertyName,
        out SemanticConfidenceLevel confidence)
    {
        confidence = SemanticConfidenceLevel.None;
        JsonElement? matched = null;
        foreach (var propertyItem in element.EnumerateObject())
        {
            if (string.Equals(propertyItem.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                matched = propertyItem.Value;
                break;
            }
        }

        if (matched is not { } property)
        {
            return false;
        }

        if (property.ValueKind == JsonValueKind.String
            && Enum.TryParse(property.GetString(), ignoreCase: true, out confidence)
            && Enum.IsDefined(confidence))
        {
            return true;
        }

        if (property.ValueKind == JsonValueKind.Number
            && property.TryGetInt32(out var numeric)
            && Enum.IsDefined(typeof(SemanticConfidenceLevel), numeric))
        {
            confidence = (SemanticConfidenceLevel)numeric;
            return true;
        }

        return false;
    }
}
