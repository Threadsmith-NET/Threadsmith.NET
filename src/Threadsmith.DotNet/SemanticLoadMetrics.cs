namespace Threadsmith.DotNet;

using System.Diagnostics;
using System.Diagnostics.Metrics;
using Threadsmith.Core;

/// <summary>Low-cardinality host telemetry for semantic workspace loading.</summary>
internal static class SemanticLoadMetrics
{
    private static readonly Meter _meter = new("Threadsmith.SemanticLoad", "1.0");

    /// <summary>Gets terminal load counts by mode, temperature, confidence, and outcome.</summary>
    public static Counter<long> Loads { get; } = _meter.CreateCounter<long>(
        "threadsmith.semantic.load.count");

    /// <summary>Gets end-to-end semantic load duration.</summary>
    public static Histogram<double> TotalDuration { get; } = _meter.CreateHistogram<double>(
        "threadsmith.semantic.load.duration",
        "ms");

    /// <summary>Gets MSBuild workspace evaluation duration.</summary>
    public static Histogram<double> EvaluationDuration { get; } = _meter.CreateHistogram<double>(
        "threadsmith.semantic.load.evaluation.duration",
        "ms");

    /// <summary>Gets repository confinement and inventory duration.</summary>
    public static Histogram<double> ConfinementDuration { get; } = _meter.CreateHistogram<double>(
        "threadsmith.semantic.load.confinement.duration",
        "ms");

    /// <summary>Gets aggregate initial compilation-preparation duration.</summary>
    public static Histogram<double> CompilationDuration { get; } = _meter.CreateHistogram<double>(
        "threadsmith.semantic.load.compilation.duration",
        "ms");

    /// <summary>Gets bounded project-count observations for terminal loads.</summary>
    public static Histogram<long> ProjectCount { get; } = _meter.CreateHistogram<long>(
        "threadsmith.semantic.load.projects");

    /// <summary>Gets workspace-failure observations for terminal loads.</summary>
    public static Histogram<long> WorkspaceFailures { get; } = _meter.CreateHistogram<long>(
        "threadsmith.semantic.load.workspace_failures");

    /// <summary>Gets process working-set observations at terminal load.</summary>
    public static Histogram<long> WorkingSet { get; } = _meter.CreateHistogram<long>(
        "threadsmith.semantic.load.working_set",
        "By");

    /// <summary>Gets generation warming and demand wait durations through the existing load meter.</summary>
    internal static Histogram<double> PreparationDuration { get; } = _meter.CreateHistogram<double>("threadsmith.semantic.preparation.duration", "ms");

    /// <summary>Gets bounded preparation count observations.</summary>
    internal static Histogram<long> PreparationCount { get; } = _meter.CreateHistogram<long>("threadsmith.semantic.preparation.count");

    /// <summary>Gets cancellation counts by lifetime owner.</summary>
    internal static Counter<long> PreparationCancellations { get; } = _meter.CreateCounter<long>("threadsmith.semantic.preparation.cancellations");

    /// <summary>Gets actual late compiler results discarded after cancellation.</summary>
    internal static Counter<long> PreparationDiscarded { get; } = _meter.CreateCounter<long>("threadsmith.semantic.preparation.discarded");

    /// <summary>Gets directory enumerations at watcher installation and recovery observation boundaries.</summary>
    internal static Counter<long> WatcherDirectoryVisits { get; } = _meter.CreateCounter<long>("threadsmith.semantic.watchers.directory_visits");

    /// <summary>Gets source file reads performed by diagnostic reconciliation.</summary>
    internal static Counter<long> DiagnosticFileReads { get; } = _meter.CreateCounter<long>("threadsmith.semantic.diagnostics.file_reads");

    /// <summary>Gets decoded source characters read by diagnostic reconciliation.</summary>
    internal static Counter<long> DiagnosticCharactersRead { get; } = _meter.CreateCounter<long>("threadsmith.semantic.diagnostics.characters_read");

    /// <summary>Gets replacement source texts materialized by diagnostic reconciliation.</summary>
    internal static Counter<long> DiagnosticTextsCreated { get; } = _meter.CreateCounter<long>("threadsmith.semantic.diagnostics.texts_created");

    /// <summary>Gets completed scoped compiler diagnostic passes for exact edit candidates.</summary>
    internal static Counter<long> EditDiagnosticPasses { get; } = _meter.CreateCounter<long>("threadsmith.semantic.edit.diagnostic_passes");

    /// <summary>Gets completed selected analyzer passes, separate from compiler feedback.</summary>
    internal static Counter<long> EditAnalyzerPasses { get; } = _meter.CreateCounter<long>("threadsmith.semantic.edit.analyzer_passes");

    /// <summary>Gets analyzer comparison availability including queue wait.</summary>
    internal static Histogram<double> EditAnalyzerDuration { get; } = _meter.CreateHistogram<double>("threadsmith.semantic.edit.analyzer.duration", "ms");

    /// <summary>Gets exact candidate solutions reused by authoritative source publication.</summary>
    internal static Counter<long> EditCandidatePromotions { get; } = _meter.CreateCounter<long>("threadsmith.semantic.edit.candidate_promotions");

    /// <summary>Gets semantic exploration duration by fixed phase, excluding host and model overhead.</summary>
    internal static Histogram<double> ExplorationDuration { get; } = _meter.CreateHistogram<double>("threadsmith.semantic.explore.duration", "ms");

    /// <summary>Records one terminal semantic load without repository-specific tags.</summary>
    public static void Record(
        string mode,
        string temperature,
        string outcome,
        SemanticConfidenceLevel confidence,
        TimeSpan totalDuration,
        TimeSpan evaluationDuration,
        TimeSpan confinementDuration,
        TimeSpan compilationDuration,
        int expectedProjects,
        int loadedProjects,
        int excludedProjects,
        int failedProjects,
        int compiledProjects,
        int workspaceFailures,
        long workingSetBytes)
    {
        // Use the same low-cardinality dimensions for all terminal load measurements.
        var tags = new TagList
        {
            { "mode", mode },
            { "temperature", temperature },
            { "outcome", outcome },
            { "confidence", confidence.ToString() },
        };

        // Record lifecycle, resource, and project coverage measurements.
        Loads.Add(1, tags);
        TotalDuration.Record(totalDuration.TotalMilliseconds, tags);
        EvaluationDuration.Record(evaluationDuration.TotalMilliseconds, tags);
        ConfinementDuration.Record(confinementDuration.TotalMilliseconds, tags);
        CompilationDuration.Record(compilationDuration.TotalMilliseconds, tags);
        WorkspaceFailures.Record(workspaceFailures, tags);
        WorkingSet.Record(workingSetBytes, tags);
        ProjectCount.Record(expectedProjects, AddProjectKind(tags, "expected"));
        ProjectCount.Record(loadedProjects, AddProjectKind(tags, "loaded"));
        ProjectCount.Record(excludedProjects, AddProjectKind(tags, "excluded"));
        ProjectCount.Record(failedProjects, AddProjectKind(tags, "failed"));
        ProjectCount.Record(compiledProjects, AddProjectKind(tags, "compiled"));
    }

    private static TagList AddProjectKind(TagList commonTags, string kind)
    {
        // Copy common dimensions so the project kind does not alter other measurements.
        TagList projectTags = default;

        // Retain each shared dimension in the project measurement.
        foreach (var tag in commonTags)
        {
            projectTags.Add(tag);
        }

        projectTags.Add("kind", kind);
        return projectTags;
    }
}
