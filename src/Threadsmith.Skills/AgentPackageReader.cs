namespace Threadsmith.Skills;

using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Threadsmith.Core;

/// <summary>Reads agent metadata and captures verified persona bytes without executing a workflow.</summary>
public sealed class AgentPackageReader
{
    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        MaxDepth = 32,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) },
    };

    private static readonly UTF8Encoding _utf8 = new(false, true);
    private readonly SkillCatalogOptions _options;

    /// <summary>Initializes a new instance of the <see cref="AgentPackageReader"/> class.</summary>
    public AgentPackageReader(SkillCatalogOptions? options = null)
    {
        _options = options ?? new();
        ArgumentOutOfRangeException.ThrowIfLessThan(_options.MaximumManifestBytes, 2);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(_options.MaximumAssetBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(_options.MaximumAssetsPerPackage);
    }

    /// <summary>Reads bounded metadata only; discovery never loads persona bodies.</summary>
    public async Task<AgentManifestMetadata> ReadAsync(string packageRoot, CancellationToken cancellationToken = default)
    {
        // Admit the manifest through package confinement before allocating its bounded payload.
        var path = SkillPathPolicy.ResolveConfined(packageRoot, "agent.json");
        ScopedFilePaths.RejectLinks(path, packageRoot, allowMissing: false);
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous);
        ScopedFilePaths.RejectLinks(path, packageRoot, allowMissing: false);
        if (stream.Length < 2 || stream.Length > _options.MaximumManifestBytes)
        {
            throw new InvalidDataException("Agent manifest exceeds the bounded metadata size.");
        }

        var bytes = new byte[checked((int)stream.Length)];
        await stream.ReadExactlyAsync(bytes, cancellationToken);
        if (await stream.ReadAsync(new byte[1], cancellationToken) != 0)
        {
            throw new InvalidDataException("Agent manifest grew while being read.");
        }

        // Reject ambiguous duplicate properties as well as unknown or null contract members.
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 });
        RejectDuplicateProperties(document.RootElement);
        var metadata = JsonSerializer.Deserialize<AgentManifestMetadata>(bytes, _jsonOptions)
            ?? throw new InvalidDataException("Agent manifest is empty.");
        Validate(metadata);
        return metadata;
    }

    /// <summary>Computes the native canonical digest including agent identity, assets, and tool declarations.</summary>
    public static string ComputeDigest(AgentManifestMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        return SkillCanonicalJson.ComputePackageDigest(metadata with { Signature = null });
    }

    /// <summary>Rechecks the exact manifest and captures its verified persona; does not enable the package.</summary>
    public async Task<AgentVerifiedSnapshot> VerifyAsync(
        AgentManifestMetadata metadata,
        SkillPackageProvenance provenance,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(provenance);
        Validate(metadata);

        // Require the discovered manifest, including its detached signature, to remain unchanged.
        var digest = ComputeDigest(metadata);
        var current = await ReadAsync(provenance.PackageRoot, cancellationToken);
        if (digest != ComputeDigest(current) || metadata.Signature != current.Signature)
        {
            throw new InvalidDataException("Agent manifest changed after discovery; verify the current package.");
        }

        // Verify every declared byte and freeze only the single procedure's instruction body.
        string? persona = null;
        foreach (var asset in current.Assets)
        {
            var bytes = await SkillAssetContent.ReadAsync(provenance.PackageRoot, asset, cancellationToken);
            var text = _utf8.GetString(bytes);
            if (asset.Path == current.Workflow.Steps[0].InstructionAsset)
            {
                persona = text;
            }
        }

        PackageAssetInventory.Validate(provenance.PackageRoot, current.Assets, "agent.json", cancellationToken);
        var requirements = current.Requirements;
        return new AgentVerifiedSnapshot
        {
            Identity = new(current.AgentId, current.PackageId, current.Version, new("sha256", digest), current.Publisher),
            Provenance = provenance,
            Description = current.Description,
            Persona = persona ?? throw new InvalidDataException("Agent persona is missing."),
            Requirements = requirements with
            {
                RequiredTools = requirements.RequiredTools.ToImmutableArray(),
                OptionalTools = requirements.OptionalTools.ToImmutableArray(),
                ToolContractVersions = requirements.ToolContractVersions.ToImmutableDictionary(StringComparer.Ordinal),
                ApprovalCategories = requirements.ApprovalCategories.ToImmutableArray(),
                Model = requirements.Model with
                {
                    Workloads = requirements.Model.Workloads.ToImmutableArray(),
                    AllowedProfiles = requirements.Model.AllowedProfiles.ToImmutableArray(),
                    DeniedProfiles = requirements.Model.DeniedProfiles.ToImmutableArray(),
                },
            },
        };
    }

    private void Validate(AgentManifestMetadata metadata)
    {
        // Keep agent identity case-sensitive while retaining native metadata and requirement bounds.
        var id = metadata.AgentId.Value;
        if (metadata.SchemaVersion != 1 || string.IsNullOrEmpty(id) || id.Length > _options.MaximumIdentifierCharacters
            || !char.IsAsciiLetterOrDigit(id[0])
            || id.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('.' or '_' or '-')))
        {
            throw new InvalidDataException("Agent schema or case-sensitive agentId is invalid.");
        }

        string[] text = [metadata.PackageId, metadata.Version, metadata.DisplayName, metadata.Description, metadata.Publisher, metadata.License, .. metadata.Tags];
        if (text.Any(value => string.IsNullOrWhiteSpace(value) || value.Length > _options.MaximumTextCharacters)
            || metadata.PackageId.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('.' or '_' or '-')))
        {
            throw new InvalidDataException("Agent metadata is missing or exceeds its bounds.");
        }

        SkillManifestValidator.ValidateRequirementBounds(metadata.Requirements, _options);
        SkillManifestValidator.ValidateVersion(metadata.Version, "agent version");
        if (metadata.Assets.Any(asset => asset is null))
        {
            throw new InvalidDataException("Agent assets cannot contain null entries.");
        }

        SkillCatalog.ValidateAssets(metadata.Assets, _options);
        SkillCatalog.ValidateSignature(metadata.Signature, _options);

        // Agents run one assignment and return the ordinary child response, never a skill result envelope.
        var workflow = metadata.Workflow;
        if (workflow.SchemaVersion != 1 || string.IsNullOrWhiteSpace(workflow.WorkflowId)
            || workflow.WorkflowId.Length > _options.MaximumIdentifierCharacters || workflow.Steps.Count != 1)
        {
            throw new InvalidDataException("An agent requires exactly one instruction-bearing procedure.");
        }

        var step = workflow.Steps[0];
        if (step is null || string.IsNullOrWhiteSpace(step.StepId) || step.StepId.Length > _options.MaximumIdentifierCharacters
            || step.Kind != SkillWorkflowStepKind.InvokeProcedure || step.MaximumIterations != 1
            || step.DependsOn.Count != 0 || step.HostAction is not null || step.PromptFile is not null
            || step.InputSchemaAsset is not null || step.OutputSchemaAsset is not null
            || step.SuccessProperty is not null || step.ResponseProperty is not null
            || string.IsNullOrWhiteSpace(step.InstructionAsset)
            || !metadata.Assets.Any(asset => asset.Path == step.InstructionAsset && asset.Required && asset.Kind == "instructions" && asset.Bytes > 0)
            || metadata.Assets.Any(asset => asset.Kind is not ("instructions" or "reference")))
        {
            throw new InvalidDataException("Agent procedures require a persona asset and cannot declare workflow, schema, or response-envelope behavior.");
        }
    }

    private static void RejectDuplicateProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name))
                {
                    throw new InvalidDataException("Agent manifest contains a duplicate property.");
                }

                RejectDuplicateProperties(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                RejectDuplicateProperties(item);
            }
        }
    }
}
