namespace Threadsmith.SemanticFixtures.Roslyn512;

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

/// <summary>Exercises evaluated programmatic suppression without changing normal fixture behavior.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class SemanticFixtureSuppressor : DiagnosticSuppressor
{
    private static readonly SuppressionDescriptor ProbeSuppression = new("SPR1170", "TS1170", "Requested by the fixture additional file.");

    /// <inheritdoc />
    public override ImmutableArray<SuppressionDescriptor> SupportedSuppressions => [ProbeSuppression];

    /// <inheritdoc />
    public override void ReportSuppressions(SuppressionAnalysisContext context)
    {
        // Opt into suppression only through the fixture's additional-file protocol.
        if (!context.Options.AdditionalFiles.Any(file => file.GetText(context.CancellationToken)?.ToString() == "suppress-probe"))
        {
            return;
        }

        // Suppress only the marker diagnostic, leaving other analyzer output untouched.
        foreach (var diagnostic in context.ReportedDiagnostics.Where(diagnostic => diagnostic.Id == "TS1170"))
        {
            context.ReportSuppression(Suppression.Create(ProbeSuppression, diagnostic));
        }
    }
}
