namespace Threadsmith.ModelTooling.Tests.Tooling;

using System.Text.Json;
using Threadsmith.Core;
using Threadsmith.Models;
using Threadsmith.Models.OpenAiCompatible;
using Xunit;

/// <summary>Verifies frozen role authority and actual-request compatibility without model I/O.</summary>
public static class AgentModelSelectorTests
{
    private static readonly ModelProfileId SmallId = new(Guid.Parse("11111111-1111-1111-1111-111111111111"));
    private static readonly ModelProfileId LargeId = new(Guid.Parse("22222222-2222-2222-2222-222222222222"));

    /// <summary>A chosen model cannot be replaced by another available model when missing or incompatible.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public static void Selection_ExplicitModelNeverFailsOver(bool missing)
    {
        var model = CreateModel(SmallId, "selected", 8_192, 1_024);
        var alternative = CreateModel(LargeId, "alternative", 32_768, 1_024);
        var catalog = CreateCatalog(CreateProvider("selected", model), CreateProvider("alternative", alternative));
        var selection = new DefaultModelSelectionPolicy(catalog.ModelCatalog);
        var request = new ModelSelectionRequest
        {
            WorkloadClass = WorkloadClass.General,
            PreferredProfileId = missing ? ModelProfileId.New() : SmallId,
            Constraints = new ModelSelectionConstraints { MinimumContextWindow = 16_384 },
        };

        Assert.Throws<InvalidOperationException>(() => selection.Resolve(request));
    }

    /// <summary>An explicit application pin takes precedence over trusted role configuration.</summary>
    [Fact]
    public static void FreezePolicy_ApplicationPinOverridesRoleConfiguration()
    {
        var selector = CreateSelector(AgentRole.Explorer);

        var policy = selector.FreezePolicy(CreateAssignment(), LargeId, ReasoningLevel.Low);

        Assert.Equal(LargeId, policy.ModelProfileId);
        Assert.Equal(nameof(ReasoningLevel.Low), policy.ReasoningLevel);
        Assert.Equal(AgentModelSelectionSource.ApplicationPin, policy.ModelSelection?.Source);
        Assert.False(policy.ModelSelection?.UsesTrustedCatalog);
    }

    /// <summary>Omitted roles retain inheritance unless the host explicitly requests its default.</summary>
    [Fact]
    public static void FreezePolicy_OmittedRolePreservesInheritanceAndCanDisableIt()
    {
        var selector = CreateSelector(AgentRole.SecurityReviewer);
        var assignment = CreateAssignment();

        var inherited = selector.FreezePolicy(assignment);
        var defaulted = selector.FreezePolicy(assignment, inheritModelPreference: false);

        Assert.Equal(LargeId, inherited.ModelProfileId);
        Assert.Equal(nameof(ReasoningLevel.Low), inherited.ReasoningLevel);
        Assert.Equal(AgentModelSelectionSource.Inherited, inherited.ModelSelection?.Source);
        Assert.Equal(SmallId, defaulted.ModelProfileId);
        Assert.Equal(nameof(ReasoningLevel.Medium), defaulted.ReasoningLevel);
        Assert.Equal(AgentModelSelectionSource.Default, defaulted.ModelSelection?.Source);
        Assert.Null(defaulted.ModelSelection?.ConfiguredProfileId);
    }

    /// <summary>Inherited preferences retain the caller's actual provider catalog, including same-profile repository overrides.</summary>
    [Theory]
    [InlineData(false, "repository-large")]
    [InlineData(true, "trusted-large")]
    public static void FreezePolicy_InheritsProviderRouteAlongWithProfile(bool trusted, string providerId)
    {
        var selector = CreateSelector(AgentRole.SecurityReviewer);
        var assignment = CreateAssignment();

        var policy = selector.FreezePolicy(assignment, inheritTrustedModelCatalog: trusted);
        var selected = selector.Select(assignment with { Policy = policy });

        Assert.Equal(LargeId, selected.ProfileId);
        Assert.Equal(AgentModelSelectionSource.Inherited, selected.Provenance?.Source);
        Assert.Equal(providerId, selected.Provenance?.EffectiveProviderId);
        Assert.Equal(trusted, selected.UsesTrustedCatalog);
    }

    /// <summary>A repository profile with the same identity cannot replace a trusted route.</summary>
    [Fact]
    public static void SelectForRequest_RepositoryOverrideCannotReplaceTrustedBinding()
    {
        var selector = CreateSelector(AgentRole.Explorer);
        var assignment = CreateAssignment();
        assignment = assignment with { Policy = selector.FreezePolicy(assignment) };

        var result = selector.SelectForRequest(assignment, CreateRequest(assignment));

        Assert.Equal("trusted-small", result.Provenance?.EffectiveProviderId);
        Assert.Equal(8_192, result.ContextWindowTokens);
        Assert.True(result.UsesTrustedCatalog);
    }

    /// <summary>Trusted requests resolve provider instructions only from the trusted catalog.</summary>
    [Fact]
    public static void Select_TrustedInstructionResolverIsIndependentOfRepositoryResolver()
    {
        var selector = CreateSelector(
            AgentRole.Explorer,
            trustedInstructions: new DummyInstructionResolver("trusted instructions"));

        var trusted = selector.Select(CreateAssignment());
        var inherited = selector.Select(CreateAssignment(AgentRole.TestReviewer));

        Assert.Equal("trusted instructions", trusted.ProviderInstructions?.Content);
        Assert.Equal("repository instructions", inherited.ProviderInstructions?.Content);
    }

    /// <summary>Missing trusted instruction resolution cannot promote repository instructions.</summary>
    [Fact]
    public static void Select_MissingTrustedInstructionResolverCannotUseRepositoryInstructions()
    {
        var selector = CreateSelector(AgentRole.Explorer);

        Assert.Null(selector.Select(CreateAssignment()).ProviderInstructions);
    }

    /// <summary>The approved private proposal tool requires capability even without public child tools.</summary>
    [Fact]
    public static void Select_PrivateMutationToolCanRequireToolsWithoutAllowedToolIds()
    {
        var selector = CreateSelector(AgentRole.Implementer);
        var assignment = CreateAssignment(AgentRole.Implementer);

        Assert.Empty(assignment.Policy.AllowedToolIds);
        Assert.Throws<InvalidOperationException>(() => selector.Select(assignment, requireToolCalls: true));
        Assert.Throws<InvalidOperationException>(() => selector.FreezePolicy(assignment, requireToolCalls: true));
    }

    /// <summary>Unsatisfied trusted requirements fail without using repository-only alternatives.</summary>
    [Fact]
    public static void SelectForRequest_IncompatibleTrustedCatalogDoesNotFallBackToRepositoryOnlyProfile()
    {
        var selector = CreateSelector(AgentRole.Explorer);
        var assignment = CreateAssignment();
        assignment = assignment with { Policy = selector.FreezePolicy(assignment) };
        var request = CreateRequest(assignment) with
        {
            WireEstimate = new ModelWireEstimate { WireInputTokens = 20_000, OutputReserveTokens = 1_024 },
        };

        Assert.Throws<InvalidOperationException>(() => selector.SelectForRequest(assignment, request));
    }

    /// <summary>An incompatible assigned model fails even when another profile has a smaller reserve.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public static void SelectForRequest_ProfileReserveDoesNotAllowModelFailover(bool sensitive)
    {
        var selector = CreateSelector(AgentRole.Explorer, smallOutputTokens: 4_096, largeOutputTokens: 1_024);
        var assignment = CreateAssignment();
        assignment = assignment with { Policy = selector.FreezePolicy(assignment) };
        var estimate = new ModelWireEstimate { WireInputTokens = sensitive ? 100 : 14_000, OutputReserveTokens = 4_096 };
        var request = CreateRequest(assignment) with
        {
            ContainsSensitiveData = sensitive,
            MaximumOutputTokens = 4_096,
            WireEstimate = estimate,
        };

        Assert.Throws<InvalidOperationException>(() => selector.SelectForRequest(assignment, request));
        Assert.Throws<InvalidOperationException>(() => selector.SelectForRequest(assignment, request, useProfileOutputReserve: true));
    }

    /// <summary>Adaptive output reserves do not weaken independent policy or complete-input requirements.</summary>
    [Theory]
    [InlineData("context")]
    [InlineData("cost")]
    [InlineData("input")]
    public static void SelectForRequest_ProfileReserveRetainsHardPolicyAndCompleteInput(string constraint)
    {
        var selector = CreateSelector(AgentRole.Explorer, smallOutputTokens: 4_096, largeOutputTokens: 1_024);
        var assignment = CreateAssignment();
        assignment = assignment with { Policy = selector.FreezePolicy(assignment) };
        var request = CreateRequest(assignment) with
        {
            ContainsSensitiveData = true,
            MaximumOutputTokens = 4_096,
            WireEstimate = new ModelWireEstimate { WireInputTokens = constraint == "input" ? 16_000 : 100, OutputReserveTokens = 4_096 },
            SelectionConstraints = constraint switch
            {
                "context" => new ModelSelectionConstraints { MinimumContextWindow = 32_000 },
                "cost" => new ModelSelectionConstraints { MaximumCombinedCostPerMillionTokens = 0 },
                _ => new ModelSelectionConstraints(),
            },
        };

        Assert.Throws<InvalidOperationException>(() => selector.SelectForRequest(assignment, request, useProfileOutputReserve: true));
    }

    /// <summary>Adaptive admission substitutes trusted candidate instructions while retaining full messages and tools.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public static void SelectForRequest_AdaptiveCapacityUsesCandidateTrustedInstructions(bool shorterFallback)
    {
        var longInstructions = new string('p', 70_000);
        var trusted = new TrackingInstructionResolver(
            shorterFallback ? longInstructions : "role instructions",
            shorterFallback ? "fallback instructions" : longInstructions);
        var ordinary = new TrackingInstructionResolver(
            "repository role instructions",
            shorterFallback ? longInstructions : "repository fallback instructions");
        var selector = CreateSelector(AgentRole.Explorer, trustedInstructions: trusted, ordinaryInstructions: ordinary);
        var assignment = CreateAssignment();
        assignment = assignment with { Policy = selector.FreezePolicy(assignment) };
        var initial = selector.Select(assignment);
        ModelMessage[] messages =
        [
            new()
            {
                Role = ModelMessageRole.User,
                SectionId = "complete-evidence",
                Content = [new ModelContentPart { Content = new string('e', 8_000) }],
            },
        ];
        ModelToolDefinition[] tools =
        [
            new() { Name = "inspect", Description = "Inspect source.", ArgumentsJsonSchema = "{\"type\":\"object\"}" },
        ];
        var toolEstimate = ModelWireEstimator.EstimateTools(tools, ToolTransportMode.Native);
        var request = CreateRequest(assignment) with
        {
            ContainsSensitiveData = true,
            Messages = messages,
            Tools = tools,
            ProviderInstructions = initial.ProviderInstructions,
            MaximumOutputTokens = initial.OutputReserveTokens,
            WireEstimate = ModelWireEstimator.Estimate(messages, toolEstimate, 0, initial.OutputReserveTokens, initial.ProviderInstructions),
        };

        Assert.Throws<InvalidOperationException>(() => selector.SelectForRequest(assignment, request, useProfileOutputReserve: true));

        Assert.DoesNotContain(LargeId, trusted.ResolvedProfiles);
        Assert.Empty(ordinary.ResolvedProfiles);
    }

    /// <summary>Adaptive instruction replacement rejects estimates that cannot account for their current provider contribution.</summary>
    [Fact]
    public static void SelectForRequest_AdaptiveCapacityRejectsInconsistentProviderEstimate()
    {
        var selector = CreateSelector(AgentRole.Explorer);
        var assignment = CreateAssignment();
        var request = CreateRequest(assignment) with
        {
            ProviderInstructions = new ModelProviderInstructions { SectionId = "provider", Content = "unaccounted provider instructions" },
        };

        Assert.Throws<InvalidOperationException>(() => selector.SelectForRequest(assignment, request, useProfileOutputReserve: true));
    }

    /// <summary>Expired assignments and mismatched child identities are rejected before provider dispatch.</summary>
    [Fact]
    public static void SelectForRequest_ExpiredDeadlineOrWrongRunFailsBeforeDispatch()
    {
        var selector = CreateSelector(AgentRole.Explorer);
        var assignment = CreateAssignment();

        Assert.Throws<InvalidOperationException>(() => selector.SelectForRequest(
            assignment with { Deadline = DateTimeOffset.MinValue }, CreateRequest(assignment)));
        Assert.Throws<InvalidOperationException>(() => selector.SelectForRequest(
            assignment, CreateRequest(assignment) with { RunId = RunId.New() }));
    }

    /// <summary>Missing and invalid wire estimates cannot bypass request capacity validation.</summary>
    [Fact]
    public static void SelectForRequest_MissingOrInvalidCapacityFailsClosed()
    {
        var selector = CreateSelector(AgentRole.Explorer);
        var assignment = CreateAssignment();
        var request = CreateRequest(assignment);

        Assert.Throws<InvalidOperationException>(() => selector.SelectForRequest(assignment, request with { WireEstimate = null }));
        Assert.Throws<InvalidOperationException>(() => selector.SelectForRequest(assignment, request with
        {
            WireEstimate = new ModelWireEstimate { WireInputTokens = -1, OutputReserveTokens = 100 },
        }));
        Assert.Throws<InvalidOperationException>(() => selector.SelectForRequest(assignment, request with
        {
            WireEstimate = new ModelWireEstimate { WireInputTokens = int.MaxValue, OutputReserveTokens = 100 },
        }));
    }

    /// <summary>Package compatibility is checked before freezing the selected host route.</summary>
    [Theory]
    [InlineData("compatible")]
    [InlineData("host-min")]
    [InlineData("host-max")]
    [InlineData("context")]
    [InlineData("allow")]
    [InlineData("deny")]
    [InlineData("workload")]
    [InlineData("tools")]
    public static void PackageCompatibility_ChecksSelectedRoute(string constraint)
    {
        var selector = CreateSelector(AgentRole.SecurityReviewer);
        var assignment = CreateAssignment();
        if (constraint == "tools")
        {
            assignment = assignment with { Policy = assignment.Policy with { ModelProfileId = SmallId } };
        }

        var model = new SkillModelRequirements
        {
            MinimumContextWindow = constraint == "context" ? int.MaxValue : 0,
            AllowedProfiles = constraint == "allow" ? [SmallId] : [],
            DeniedProfiles = constraint == "deny" ? [LargeId] : [],
            Workloads = constraint == "workload" ? ["unsupported"] : [],
            RequiresToolCalls = constraint == "tools",
        };
        assignment = assignment with
        {
            Package = new AgentVerifiedSnapshot
            {
                Identity = new(new("test"), "test", "1.0.0", new("sha256", new string('a', 64)), "test"),
                Provenance = new() { Scope = SkillScope.User, Source = "fixture", PackageRoot = "fixture", DiscoveredAt = DateTimeOffset.UnixEpoch },
                Description = "fixture",
                Persona = "fixture",
                Requirements = new()
                {
                    MinimumHostVersion = constraint == "host-min" ? "2.0.0" : "1.0.0",
                    MaximumHostVersion = constraint == "host-max" ? "0.9.0" : "1.0.0",
                    Model = model,
                },
            },
        };
        if (constraint == "compatible")
        {
            var policy = selector.FreezePolicy(assignment);
            selector.ValidatePackageCompatibility(assignment with { Policy = policy });
        }
        else
        {
            Assert.Throws<InvalidOperationException>(() => selector.FreezePolicy(assignment));
        }
    }

    /// <summary>Built-in two-component tool versions compare safely with package constraints.</summary>
    [Fact]
    public static void ToolVersions_NormalizeMissingPatch()
    {
        Assert.Equal(0, SemanticVersionComparer.Instance.Compare("1.0", "1.0.0"));
        Assert.True(SemanticVersionComparer.Instance.Compare("1.0", "1.0.1") < 0);
        Assert.True(SemanticVersionComparer.Instance.Compare("1.1", "1.0.9") > 0);
        Assert.Throws<ArgumentException>(() => SemanticVersionComparer.Instance.Compare("bad", "1.0.0"));
    }

    private static AgentModelSelector CreateSelector(
        AgentRole configuredRole,
        ModelProfileId? configuredProfileId = null,
        bool streaming = true,
        bool structuredOutput = true,
        IModelProviderInstructionResolver? trustedInstructions = null,
        int smallOutputTokens = 1_024,
        int largeOutputTokens = 4_096,
        IModelProviderInstructionResolver? ordinaryInstructions = null,
        bool toolCalls = false)
    {
        var small = CreateModel(SmallId, "small", 8_192, smallOutputTokens) with
        {
            Capabilities = new ModelCapabilitySet { Streaming = streaming, StructuredOutput = structuredOutput, ToolCalls = toolCalls },
            DefaultReasoningLevel = ReasoningLevel.Medium,
            Cost = new ModelCostMetadata { InputPerMillionTokens = 2 },
        };
        var large = CreateModel(LargeId, "large", 16_384, largeOutputTokens) with
        {
            SensitiveDataPolicy = ModelSensitiveDataPolicy.Allowed,
            DefaultReasoningLevel = ReasoningLevel.Low,
            Cost = new ModelCostMetadata { InputPerMillionTokens = 1 },
        };

        // Give matching profile identities distinct trusted and repository routes.
        var trusted = CreateCatalog(CreateProvider("trusted-small", small), CreateProvider("trusted-large", large));
        var ordinary = CreateCatalog(
            CreateProvider("repository-small", small with { ContextWindow = 32_768, Cost = new ModelCostMetadata() }),
            CreateProvider("repository-large", large));
        var configured = configuredProfileId ?? SmallId;
        var policy = new AgentRoleModelPolicy(
            trusted,
            [new AgentRoleModelPreference(configuredRole, configured == SmallId ? "trusted-small" : "trusted-large", configured, ReasoningLevel.High)],
            ordinary);
        return new AgentModelSelector(
            ordinary.ModelCatalog,
            new DefaultModelSelectionPolicy(ordinary.ModelCatalog),
            ordinaryInstructions ?? new DummyInstructionResolver("repository instructions"),
            policy,
            trustedInstructions);
    }

    private static OpenAiCompatibleModelConfiguration CreateModel(ModelProfileId id, string name, int context, int output)
    {
        return new OpenAiCompatibleModelConfiguration
        {
            Id = id,
            Name = name,
            ModelId = name,
            ContextWindow = context,
            MaximumOutputTokens = output,
            Capabilities = new ModelCapabilitySet { Streaming = true, StructuredOutput = true, ToolCalls = true },
            SupportedReasoningLevels = [ReasoningLevel.None, ReasoningLevel.Low, ReasoningLevel.Medium, ReasoningLevel.High],
        };
    }

    private static OpenAiCompatibleProviderConfiguration CreateProvider(string id, OpenAiCompatibleModelConfiguration model)
    {
        return new OpenAiCompatibleProviderConfiguration
        {
            Id = id,
            Name = id,
            BaseUri = new Uri("https://" + id + ".example/v1"),
            Models = [model],
        };
    }

    private static EffectiveModelProviderCatalog CreateCatalog(params OpenAiCompatibleProviderConfiguration[] providers)
    {
        return new EffectiveModelProviderCatalog(
            new ModelProviderCatalogConfiguration { Providers = providers },
            new ModelProviderRegistry([new OpenAiCompatibleProviderRegistration()]));
    }

    private static AgentAssignment CreateAssignment(AgentRole role = AgentRole.Explorer)
    {
        return new AgentAssignment
        {
            AssignmentId = AgentAssignmentId.New(),
            ChildRunId = RunId.New(),
            Role = role,
            Mode = AgentRunMode.ReadOnlyBaseline,
            Objective = "Inspect the selected scope.",
            OutputSchema = AgentAssignment.ResponseSchema,
            StoppingCondition = "Return your response.",
            Deadline = DateTimeOffset.MaxValue,
            Scope = new AgentAssignmentScope(),
            Policy = new AgentPolicySnapshot
            {
                ModelProfileId = LargeId,
                ReasoningLevel = nameof(ReasoningLevel.Low),
                ModelSelectionRationale = "Inherited test preference.",
                ContextPolicyVersion = "agent-context/2",
                ToolPolicyVersion = "agent-tools/1",
            },
            Budget = AgentResourceBudget.CreateTelemetryOnly(TimeSpan.FromMinutes(5)),
        };
    }

    private static ModelStreamRequest CreateRequest(AgentAssignment assignment)
    {
        return new ModelStreamRequest
        {
            RunId = assignment.ChildRunId,
            Input = "Inspect the selected scope.",
            WireEstimate = new ModelWireEstimate { WireInputTokens = 100, OutputReserveTokens = 1_024 },
        };
    }

    private sealed class TrackingInstructionResolver : IModelProviderInstructionResolver
    {
        private readonly string _small;
        private readonly string _large;

        public TrackingInstructionResolver(string small, string large)
        {
            _small = small;
            _large = large;
        }

        public List<ModelProfileId> ResolvedProfiles { get; } = [];

        public ModelProviderInstructions Resolve(ModelProfileId profileId)
        {
            ResolvedProfiles.Add(profileId);
            return new ModelProviderInstructions
            {
                SectionId = "provider-instructions",
                Content = profileId == SmallId ? _small : _large,
            };
        }
    }

    private sealed class DummyInstructionResolver : IModelProviderInstructionResolver
    {
        private readonly string _content;

        public DummyInstructionResolver(string content)
        {
            _content = content;
        }

        public ModelProviderInstructions Resolve(ModelProfileId profileId)
        {
            return new ModelProviderInstructions { SectionId = "provider-instructions", Content = _content };
        }
    }
}
