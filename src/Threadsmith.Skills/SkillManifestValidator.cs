namespace Threadsmith.Skills;

using System.Text.RegularExpressions;
using Threadsmith.Core;
using Threadsmith.Models;

/// <summary>Validates bounded declarative requirements, budgets, and workflows.</summary>
internal static partial class SkillManifestValidator
{
    private static readonly HashSet<string> ProhibitedDirectTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "invoke_skill",
        "run_process",
        "web_search",
        "csharp_script",
        "propose_mutations",
        "propose_plan",
    };

    /// <summary>Validates declared host, tool, trust, approval, and model requirements.</summary>
    internal static void ValidateRequirements(SkillRequirementSet requirements, SkillCatalogOptions? options = null)
    {
        ValidateRequirementBounds(requirements, options);
        if (requirements.RequiredTools.Concat(requirements.OptionalTools).Any(tool =>
            ProhibitedDirectTools.Contains(tool)
            || tool.Contains("mutation", StringComparison.OrdinalIgnoreCase)
            || tool.Contains("write", StringComparison.OrdinalIgnoreCase)
            || tool.Contains("apply", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidDataException(
                "Skills cannot declare nested-skill, direct process/network/script, planning, or mutation tools.");
        }
    }

    /// <summary>Validates native requirement bounds independently of the consuming runner's authority.</summary>
    internal static void ValidateRequirementBounds(SkillRequirementSet requirements, SkillCatalogOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(requirements);
        options ??= new();

        // Validate an ordered semantic host-version range before capability disclosures.
        ValidateVersion(requirements.MinimumHostVersion, "minimum host version");
        ValidateVersion(requirements.MaximumHostVersion, "maximum host version");
        if (SemanticVersionComparer.Instance.Compare(
            requirements.MinimumHostVersion,
            requirements.MaximumHostVersion) > 0)
        {
            throw new InvalidDataException("Skill host version range is inverted.");
        }

        // Bound tool identifiers and reject prohibited direct execution or mutation surfaces.
        ValidateIds(requirements.RequiredTools, "required tools", options.MaximumRequiredTools, options.MaximumIdentifierCharacters);
        ValidateIds(requirements.OptionalTools, "optional tools", options.MaximumRequiredTools, options.MaximumIdentifierCharacters);

        // Validate bounded tool-contract disclosures separately from tool identifiers.
        if (requirements.ToolContractVersions.Count > options.MaximumContractVersions
            || requirements.ToolContractVersions.Any(pair =>
                string.IsNullOrWhiteSpace(pair.Key)
                || string.IsNullOrWhiteSpace(pair.Value)
                || pair.Key.Length > options.MaximumIdentifierCharacters
                || pair.Value.Length > options.MaximumVersionCharacters))
        {
            throw new InvalidDataException("Skill tool contract requirements exceed their bounds.");
        }

        foreach (var version in requirements.ToolContractVersions.Values)
        {
            ValidateVersion(version, "tool contract version");
        }

        // Bound human-facing approval-category disclosures.
        if (requirements.ApprovalCategories.Count > options.MaximumApprovalCategories
            || requirements.ApprovalCategories.Any(item =>
                string.IsNullOrWhiteSpace(item) || item.Length > options.MaximumIdentifierCharacters))
        {
            throw new InvalidDataException("Skill approval disclosures exceed their bounds.");
        }

        // Check model capacities and reject conflicting profile allow/deny declarations.
        var model = requirements.Model;
        if (model.MinimumContextWindow < 0
            || model.Workloads.Count > options.MaximumWorkloads
            || model.Workloads.Any(item => string.IsNullOrWhiteSpace(item) || item.Length > options.MaximumVersionCharacters
                || !Enum.TryParse<WorkloadClass>(item, true, out var workload) || !Enum.IsDefined(workload))
            || model.AllowedProfiles.Count > options.MaximumModelProfiles
            || model.DeniedProfiles.Count > options.MaximumModelProfiles
            || model.AllowedProfiles.Intersect(model.DeniedProfiles).Any())
        {
            throw new InvalidDataException("Skill model requirements exceed their bounds or conflict.");
        }
    }

    /// <summary>Validates a finite configured skill budget and its internal relationships.</summary>
    internal static void ValidateBudget(SkillBudget budget)
    {
        ArgumentNullException.ThrowIfNull(budget);
        if (budget.ContentTokens < 1
            || budget.WorkflowSteps < 1
            || budget.ModelTurns < 0
            || budget.ToolCalls < 0
            || budget.Mutations < 0
            || budget.ValidationAttempts < 0
            || budget.WallTime <= TimeSpan.Zero
            || budget.WallTime.TotalMilliseconds > uint.MaxValue - 1d)
        {
            throw new InvalidDataException("Skill budget values or relationships are invalid.");
        }
    }

    /// <summary>Validates the closed bounded acyclic workflow graph.</summary>
    internal static void ValidateWorkflow(
        SkillWorkflowDefinition workflow,
        IReadOnlyList<SkillAssetMetadata> assets)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        if (workflow.SchemaVersion != 1
            || string.IsNullOrWhiteSpace(workflow.WorkflowId)
            || workflow.Steps.Count < 1)
        {
            throw new InvalidDataException("Skill workflow identity, schema, or size is invalid.");
        }

        // Index unique steps and validate their declarations before resolving graph dependencies.
        var steps = new Dictionary<string, SkillWorkflowStep>(StringComparer.Ordinal);
        var assetPaths = assets.Select(item => item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var step in workflow.Steps)
        {
            // Reject retired plan authority before considering the remaining step metadata.
            if (step.Kind is SkillWorkflowStepKind.ProposePlan or SkillWorkflowStepKind.AwaitPlanApproval or SkillWorkflowStepKind.ExecuteApprovedPlan
                || step.HostAction is SkillHostActionKind.ProposePlan or SkillHostActionKind.ExecuteApprovedPlan)
            {
                throw new InvalidDataException("Plan approval and approved-plan execution are retired. Return advisory findings to the ordinary conversation.");
            }

            // Require stable identity, positive iteration bounds, and distinct dependency names.
            if (string.IsNullOrWhiteSpace(step.StepId)
                || !steps.TryAdd(step.StepId, step)
                || step.MaximumIterations < 1
                || step.DependsOn.Count != step.DependsOn.Distinct(StringComparer.Ordinal).Count())
            {
                throw new InvalidDataException("Skill workflow step identity, loop, or dependencies are invalid.");
            }

            // Resolve only deployed prompts and declared instruction/schema assets.
            if (step.PromptFile is { } promptFile && !PromptFileNames.All.Contains(promptFile, StringComparer.Ordinal))
            {
                throw new InvalidDataException("Skill workflow references an unknown deployed prompt.");
            }

            ValidateOptionalAsset(step.InstructionAsset, assetPaths);
            ValidateOptionalAsset(step.InputSchemaAsset, assetPaths);
            ValidateOptionalAsset(step.OutputSchemaAsset, assetPaths);

            // Model-backed steps need an instruction source and a declared output schema.
            if ((step.Kind is SkillWorkflowStepKind.InvokeProcedure
                    or SkillWorkflowStepKind.CollectEvidence
                    or SkillWorkflowStepKind.Summarize)
                && ((step.InstructionAsset is null && step.PromptFile is null) || step.OutputSchemaAsset is null))
            {
                throw new InvalidDataException(
                    "Model-backed workflow steps require instruction and output-schema assets.");
            }

            // Keep host actions compatible with their step kind and forbid repeated host-action steps.
            if (step.HostAction is not null && !ActionMatchesStep(step.Kind, step.HostAction.Value))
            {
                throw new InvalidDataException("Workflow step declares an incompatible host action.");
            }

            if ((step.HostAction is not null || ActionMatchesStepKind(step.Kind))
                && step.MaximumIterations != 1)
            {
                throw new InvalidDataException("Host-action workflow steps cannot repeat.");
            }
        }

        // Resolve every dependency against the complete step index before detecting cycles.
        foreach (var step in workflow.Steps)
        {
            if (step.DependsOn.Any(id => id == step.StepId || !steps.ContainsKey(id)))
            {
                throw new InvalidDataException("Workflow dependencies must refer to distinct existing steps.");
            }
        }

        DetectCycles(steps);
    }

    /// <summary>Validates aggregate workflow iterations against package budgets.</summary>
    internal static void ValidateWorkflowBudget(
        SkillWorkflowDefinition workflow,
        SkillBudget budget)
    {
        var iterations = workflow.Steps.Sum(item => (long)item.MaximumIterations);
        var modelTurns = workflow.Steps
            .Where(item => item.Kind is SkillWorkflowStepKind.InvokeProcedure
                or SkillWorkflowStepKind.CollectEvidence
                or SkillWorkflowStepKind.Summarize)
            .Sum(item => (long)item.MaximumIterations);
        if (iterations > budget.WorkflowSteps || modelTurns > budget.ModelTurns)
        {
            throw new InvalidDataException("Skill workflow iterations exceed the declared aggregate budget.");
        }
    }

    /// <summary>Validates a native package semantic version without executing package content.</summary>
    internal static void ValidateVersion(string value, string name)
    {
        if (!SemanticVersionRegex().IsMatch(value) || !Version.TryParse(value.Split('-', 2)[0], out _))
        {
            throw new InvalidDataException($"Skill {name} is not a semantic version.");
        }
    }

    private static void DetectCycles(IReadOnlyDictionary<string, SkillWorkflowStep> steps)
    {
        // Track prerequisite counts and reverse edges without recursive graph traversal.
        var remainingDependencies = steps.ToDictionary(
            pair => pair.Key,
            pair => pair.Value.DependsOn.Count,
            StringComparer.Ordinal);
        var dependents = steps.Keys.ToDictionary(
            id => id,
            _ => new List<string>(),
            StringComparer.Ordinal);
        foreach (var step in steps.Values)
        {
            foreach (var dependency in step.DependsOn)
            {
                dependents[dependency].Add(step.StepId);
            }
        }

        // Release zero-dependency steps to count the acyclic portion of the graph.
        var ready = new Queue<string>(remainingDependencies.Where(pair => pair.Value == 0).Select(pair => pair.Key));
        var visited = 0;
        while (ready.TryDequeue(out var id))
        {
            visited++;
            foreach (var dependent in dependents[id])
            {
                if (--remainingDependencies[dependent] == 0)
                {
                    ready.Enqueue(dependent);
                }
            }
        }

        // A count shortfall means some steps could not be released because of a dependency cycle.
        if (visited != steps.Count)
        {
            throw new InvalidDataException("Skill workflow graph contains a cycle.");
        }
    }

    private static bool ActionMatchesStepKind(SkillWorkflowStepKind step)
    {
        return step is SkillWorkflowStepKind.ProposeDelegation
            or SkillWorkflowStepKind.RequestReviews
            or SkillWorkflowStepKind.Validate
            or SkillWorkflowStepKind.AskUserInput;
    }

    private static bool ActionMatchesStep(SkillWorkflowStepKind step, SkillHostActionKind action)
    {
        return (step, action) switch
        {
            (SkillWorkflowStepKind.ProposeDelegation, SkillHostActionKind.ProposeDelegation) => true,
            (SkillWorkflowStepKind.Validate, SkillHostActionKind.Validate) => true,
            (SkillWorkflowStepKind.AskUserInput, SkillHostActionKind.AskUserInput) => true,
            _ => false,
        };
    }

    private static void ValidateOptionalAsset(string? path, IReadOnlySet<string> assets)
    {
        if (path is null)
        {
            return;
        }

        SkillPathPolicy.ValidateRelativePath(path);
        if (!assets.Contains(path))
        {
            throw new InvalidDataException($"Skill workflow references undeclared asset '{path}'.");
        }
    }

    private static void ValidateIds(IReadOnlyList<string> values, string name, int maximum, int maximumCharacters)
    {
        if (values.Count > maximum
            || values.Count != values.Distinct(StringComparer.OrdinalIgnoreCase).Count()
            || values.Any(item => string.IsNullOrWhiteSpace(item) || item.Length > maximumCharacters))
        {
            throw new InvalidDataException($"Skill {name} exceed bounds or contain duplicates.");
        }
    }

    [GeneratedRegex("^[0-9]+\\.[0-9]+\\.[0-9]+(?:-[0-9A-Za-z.-]+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex SemanticVersionRegex();
}

/// <summary>Cross-platform package path confinement policy.</summary>
internal static class SkillPathPolicy
{
    /// <summary>Rejects rooted, traversing, alternate-stream, and ambiguous asset paths.</summary>
    internal static void ValidateRelativePath(string path, int maximumCharacters = int.MaxValue)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (path.Length > maximumCharacters || Path.IsPathRooted(path) || path.Contains(':', StringComparison.Ordinal))
        {
            throw new InvalidDataException("Skill asset path must be bounded and package-relative.");
        }

        // Reject traversal and ambiguous trailing characters after normalizing separators.
        var normalized = path.Replace('\\', '/');
        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0
            || segments.Any(segment => segment is "." or ".." || segment.EndsWith(' ') || segment.EndsWith('.')))
        {
            throw new InvalidDataException("Skill asset path contains an unsafe segment.");
        }
    }

    /// <summary>Resolves a package-relative path without crossing links or the package root.</summary>
    internal static string ResolveConfined(string root, string relativePath)
    {
        // Resolve lexical confinement using the platform-appropriate package-root comparison.
        ValidateRelativePath(relativePath);
        var fullRoot = Path.GetFullPath(root);
        var candidate = Path.GetFullPath(Path.Combine(fullRoot, relativePath));
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var prefix = Path.TrimEndingDirectorySeparator(fullRoot) + Path.DirectorySeparatorChar;
        if (!candidate.StartsWith(prefix, comparison))
        {
            throw new UnauthorizedAccessException("Skill path escapes its package root.");
        }

        // Inspect each existing path component for links and reparse points.
        var current = fullRoot;
        foreach (var segment in relativePath.Replace('\\', '/').Split('/'))
        {
            current = Path.Combine(current, segment);
            if ((File.Exists(current) || Directory.Exists(current))
                && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
            {
                throw new UnauthorizedAccessException("Skill package paths cannot traverse links or reparse points.");
            }
        }

        return candidate;
    }
}
