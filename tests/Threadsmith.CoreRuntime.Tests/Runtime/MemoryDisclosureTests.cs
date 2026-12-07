namespace Threadsmith.CoreRuntime.Tests.Runtime;

using System.Text;
using System.Text.Json;
using Threadsmith.Core;
using Threadsmith.Interaction.Contracts;
using Threadsmith.Interaction.Coordination;
using Threadsmith.Interaction.Presentation;
using Threadsmith.Tui.TuiKit;
using TUIKit;
using TUIKit.Input;
using Xunit;

/// <summary>Verifies memory counts and full details through the shared retained disclosure control.</summary>
[Collection("TUIKit terminal")]
public sealed class MemoryDisclosureTests
{
    /// <summary>Tool disclosures hide note bodies until expanded without changing full output.</summary>
    [Theory]
    [InlineData("repository_intelligence", "matches", "situational", "1 memory recalled")]
    [InlineData("memories", "listed", "situational", "1 memory listed")]
    [InlineData("memories", "reconciliationRequired", "situational", "1 memory to reconcile (not added)")]
    [InlineData("memories", "reconciliationRequired", "standingPreference", "1 memory to reconcile (not added)")]
    public void ToolResultsStartCollapsedAndRevealExistingDetails(string toolName, string outcome, string memoryType, string summary)
    {
        var reconciliation = outcome == "reconciliationRequired";
        var result = JsonSerializer.Serialize(new
        {
            Action = reconciliation ? "add" : "list",
            Outcome = outcome,
            Entries = new[] { new { Id = "candidate-id", Text = "recalled note\nsecond line\u001b[31m", MemoryType = memoryType, Supports = new[] { new { Path = "src/Example.cs" } } } },
            OmittedEntries = 2,
        });
        var started = new ToolInvocationStarted(SessionId.New(), DateTimeOffset.UnixEpoch, ToolInvocationId.New(), toolName, TransientActivityDetail: "proposed note\nsecond line\u001b[31m");
        var completed = new ToolInvocationCompleted(started.SessionId, started.OccurredAt, started.ToolInvocationId, true, ResultJson: result, ElapsedMilliseconds: 306);
        var transcript = new ConversationTranscript(string.Empty);
        transcript.Apply(started);
        Assert.True(transcript.Apply(completed));
        var item = Project(completed, transcript);
        var view = new TranscriptView();
        view.Present(new PresentationBatch([item]));

        var screen = Render(view);
        var lines = screen.Split('\n');
        var toolRow = Array.FindIndex(lines, line => line.Contains("TOOLS:", StringComparison.Ordinal));
        Assert.True(toolRow >= 0);
        var toolHeader = $"TOOLS: {toolName} - completed · 306ms";
        Assert.Equal(toolHeader, lines[toolRow].Trim());
        Assert.Equal("└ [+] " + summary, lines[toolRow + 1].Trim());
        Assert.True(view.HandleMouse(new MouseEvent(MouseEventKind.Press, MouseButton.Left, 1, toolRow, KeyModifiers.None, 1)));
        Assert.DoesNotContain("[-]", Render(view), StringComparison.Ordinal);
        Assert.DoesNotContain("recalled note", screen, StringComparison.Ordinal);
        Assert.DoesNotContain("proposed note", screen, StringComparison.Ordinal);
        Assert.DoesNotContain("src/Example.cs", screen, StringComparison.Ordinal);
        var fullOutput = string.Concat(TranscriptView.Project(item, 160).Select(segment => segment.Text));
        Assert.Equal(transcript.Text, fullOutput);
        Assert.Contains(reconciliation ? "proposed note" : "recalled note", fullOutput, StringComparison.Ordinal);

        // Expand through keyboard focus without changing the preserved tool header.
        Assert.True(view.HandleKey(KeyEvent.Special(KeyCode.Down, KeyModifiers.Ctrl)));
        Assert.True(view.HandleKey(KeyEvent.Special(KeyCode.Enter)));
        screen = Render(view);
        lines = screen.Split('\n');
        Assert.Equal(toolHeader, lines[toolRow].Trim());
        Assert.Equal("│ [-] " + summary, lines[toolRow + 1].Trim());
        Assert.Contains(reconciliation ? "proposed note" : "recalled note", screen, StringComparison.Ordinal);
        Assert.Contains("second line\\u001B[31m", screen, StringComparison.Ordinal);
        Assert.DoesNotContain('\u001b', screen);
        Assert.Contains("└", screen, StringComparison.Ordinal);
        if (reconciliation)
        {
            Assert.Contains("Not added:", screen, StringComparison.Ordinal);
            Assert.DoesNotContain("candidate-id", screen, StringComparison.Ordinal);
            Assert.DoesNotContain("recalled note", screen, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains("Omitted memories: 2", screen, StringComparison.Ordinal);
            if (toolName == "repository_intelligence")
            {
                Assert.Contains("Source: src/Example.cs", screen, StringComparison.Ordinal);
            }
        }

        // Collapse, reflow, and reopen using the expander's new mouse coordinates.
        Assert.True(view.HandleKey(KeyEvent.Char(' ')));
        screen = Render(view, 80);
        Assert.DoesNotContain(reconciliation ? "proposed note" : "recalled note", screen, StringComparison.Ordinal);
        lines = screen.Split('\n');
        var expanderRow = Array.FindIndex(lines, line => line.Contains("[+]", StringComparison.Ordinal));
        Assert.True(expanderRow >= 0);
        var expanderColumn = lines[expanderRow].IndexOf("[+]", StringComparison.Ordinal);
        Assert.True(view.HandleMouse(new MouseEvent(MouseEventKind.Press, MouseButton.Left, expanderColumn, expanderRow, KeyModifiers.None, 1)));
        Assert.Contains(reconciliation ? "proposed note" : "recalled note", Render(view, 80), StringComparison.Ordinal);
        transcript.Apply(new ModelOutputObserved(started.SessionId, started.OccurredAt, "next answer"));
        Assert.Null(transcript.ToolMemorySummary);
    }

    /// <summary>Automatic recall preserves preference filtering and distinguishes omitted memories.</summary>
    [Fact]
    public void AutomaticRecallCountsOnlyVisibleMemoriesAndRetainsOmissions()
    {
        var session = SessionId.New();
        var run = RunId.New();
        var ordinaryPreference = new RepositoryMemoryContextItemProjection
        {
            Id = RepositoryMemoryId.New(),
            MemoryType = RepositoryMemoryType.StandingPreference,
            Text = "hidden preference",
            Included = true,
            Rationale = "selected",
            EstimatedTokens = 4,
        };
        var memories = new MemoriesIncluded(
            session,
            DateTimeOffset.UnixEpoch,
            run,
            [
                ordinaryPreference,
                ordinaryPreference with { Id = RepositoryMemoryId.New(), MemoryType = RepositoryMemoryType.Situational, Text = "situational note" },
                ordinaryPreference with { Id = RepositoryMemoryId.New(), Ownership = RepositoryMemoryOwnership.Intelligence, Text = "intelligence note" },
                ordinaryPreference with { Id = RepositoryMemoryId.New(), MemoryType = RepositoryMemoryType.Situational, Text = "omitted note", Included = false, Rationale = "budget" },
            ]);
        var transcript = new ConversationTranscript(string.Empty);
        Assert.True(transcript.Apply(memories));
        var item = Project(memories, transcript);
        var view = new TranscriptView();
        view.Present(new PresentationBatch([item]));
        var screen = Render(view);
        Assert.Contains("[+] 2 memories recalled; 1 omitted", screen, StringComparison.Ordinal);
        Assert.DoesNotContain("situational note", screen, StringComparison.Ordinal);
        var lines = screen.Split('\n');
        var row = Array.FindIndex(lines, line => line.Contains("[+]", StringComparison.Ordinal));
        Assert.True(row > 0);
        Assert.Equal("MEMORIES: automatic recall - completed", lines[row - 1].Trim());
        Assert.Equal("   └ [+] 2 memories recalled; 1 omitted", lines[row].TrimEnd());
        Assert.Equal(transcript.Text, string.Concat(TranscriptView.Project(item, 160).Select(segment => segment.Text)));
        Assert.DoesNotContain("MEMORIES:", transcript.Text, StringComparison.Ordinal);
        var column = lines[row].IndexOf("[+]", StringComparison.Ordinal);
        Assert.True(view.HandleMouse(new MouseEvent(MouseEventKind.Press, MouseButton.Left, column, row, KeyModifiers.None, 1)));
        screen = Render(view);
        Assert.Contains("situational note", screen, StringComparison.Ordinal);
        Assert.Contains("intelligence note", screen, StringComparison.Ordinal);
        Assert.Contains("omitted note", screen, StringComparison.Ordinal);
        Assert.DoesNotContain("hidden preference", screen, StringComparison.Ordinal);
        Assert.Contains("Situational memories", screen, StringComparison.Ordinal);
        var preferenceOnly = memories with { Items = [ordinaryPreference] };
        Assert.False(transcript.Apply(preferenceOnly));
        Assert.Null(InteractionEventSegments.CreateDisclosure(preferenceOnly, []));
    }

    /// <summary>Each automatically recalled category uses a header followed by an indented disclosure.</summary>
    [Theory]
    [InlineData(RepositoryMemoryOwnership.Ordinary)]
    [InlineData(RepositoryMemoryOwnership.Intelligence)]
    public void AutomaticRecallUsesBracketedLayoutForEachCategory(RepositoryMemoryOwnership ownership)
    {
        var memories = new MemoriesIncluded(
            SessionId.New(),
            DateTimeOffset.UnixEpoch,
            RunId.New(),
            [
                new RepositoryMemoryContextItemProjection
                {
                    Id = RepositoryMemoryId.New(),
                    MemoryType = RepositoryMemoryType.Situational,
                    Ownership = ownership,
                    Text = "category note",
                    Included = true,
                    Rationale = "selected",
                    EstimatedTokens = 4,
                },
            ]);
        var transcript = new ConversationTranscript(string.Empty);
        Assert.True(transcript.Apply(memories));
        var view = new TranscriptView();
        view.Present(new PresentationBatch([Project(memories, transcript)]));

        var lines = Render(view).Split('\n');
        var headerRow = Array.FindIndex(lines, line => line.Contains("MEMORIES:", StringComparison.Ordinal));
        Assert.True(headerRow >= 0);
        Assert.Equal("MEMORIES: automatic recall - completed", lines[headerRow].Trim());
        Assert.Equal("   └ [+] 1 memory recalled", lines[headerRow + 1].TrimEnd());
        Assert.True(view.HandleMouse(new MouseEvent(MouseEventKind.Press, MouseButton.Left, 1, headerRow, KeyModifiers.None, 1)));
        Assert.DoesNotContain("category note", Render(view), StringComparison.Ordinal);
        Assert.True(view.HandleKey(KeyEvent.Special(KeyCode.Down, KeyModifiers.Ctrl)));
        Assert.True(view.HandleKey(KeyEvent.Special(KeyCode.Enter)));
        var screen = Render(view);
        Assert.Contains("   │ [-] 1 memory recalled", screen, StringComparison.Ordinal);
        Assert.Contains("category note", screen, StringComparison.Ordinal);
        Assert.Contains(ownership == RepositoryMemoryOwnership.Intelligence ? "Repository Intelligence" : "Situational memories", screen, StringComparison.Ordinal);
        Assert.True(view.HandleKey(KeyEvent.Char(' ')));
        Assert.DoesNotContain("category note", Render(view, 80), StringComparison.Ordinal);
    }

    /// <summary>Empty results disclose a count while failures and untrusted shapes remain unchanged.</summary>
    [Fact]
    public void ZeroRecallIsCountedButFailuresAndMalformedResultsStayUncollapsed()
    {
        var started = new ToolInvocationStarted(SessionId.New(), DateTimeOffset.UnixEpoch, ToolInvocationId.New(), "repository_intelligence");
        var completed = new ToolInvocationCompleted(started.SessionId, started.OccurredAt, started.ToolInvocationId, true, ResultJson: "{\"Outcome\":\"noMatches\",\"Entries\":[]}");
        var transcript = new ConversationTranscript(string.Empty);
        transcript.Apply(started);
        transcript.Apply(completed);
        Assert.Contains("0 memories returned", Project(completed, transcript).Disclosure!.Summary, StringComparison.Ordinal);
        foreach (var invalid in new[]
        {
            completed with { Succeeded = false, Error = "memory service failed" },
            completed with { ResultJson = "{\"Outcome\":\"matches\",\"Entries\":[{\"Text\":\"malformed note\"}]}" },
            completed with { Source = new ToolActivitySource(ToolActivitySourceKind.Mcp, "external") },
        })
        {
            transcript.Apply(started);
            transcript.Apply(invalid);
            Assert.Null(Project(invalid, transcript).Disclosure);
        }
    }

    /// <summary>Domain-level failures and partial results retain their visible notices.</summary>
    [Theory]
    [InlineData("error", false)]
    [InlineData("disabled", false)]
    [InlineData("not_collected", false)]
    [InlineData("incomplete", true)]
    [InlineData("matches", true)]
    public void UnsuccessfulOrIncompleteQueriesStayVisible(string outcome, bool hasEntry)
    {
        var result = JsonSerializer.Serialize(new
        {
            Outcome = outcome,
            IsComplete = false,
            Resolution = "Query unavailable or incomplete; inspect the repository state.",
            Entries = hasEntry ? new[] { new { Id = "partial", Text = "partial note" } } : [],
        });
        var started = new ToolInvocationStarted(SessionId.New(), DateTimeOffset.UnixEpoch, ToolInvocationId.New(), "repository_intelligence");
        var completed = new ToolInvocationCompleted(started.SessionId, started.OccurredAt, started.ToolInvocationId, true, ResultJson: result);
        var transcript = new ConversationTranscript(string.Empty);
        transcript.Apply(started);
        Assert.True(transcript.Apply(completed));
        var item = Project(completed, transcript);
        Assert.Null(item.Disclosure);
        var view = new TranscriptView();
        view.Present(new PresentationBatch([item]));

        var screen = Render(view);
        Assert.Contains("TOOLS: repository_intelligence - completed", screen, StringComparison.Ordinal);
        Assert.Contains("Outcome: " + outcome, screen, StringComparison.Ordinal);
        Assert.Contains("IsComplete: False", screen, StringComparison.Ordinal);
        Assert.Contains("Query unavailable or incomplete; inspect the repository state.", screen, StringComparison.Ordinal);
        Assert.DoesNotContain("[+]", screen, StringComparison.Ordinal);
        if (hasEntry)
        {
            Assert.Contains("partial note", screen, StringComparison.Ordinal);
        }
    }

    /// <summary>Admission counts the preserved tool header once under byte and line budgets.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FittingMemoryDetailsRemainExpandableAtRetentionBoundary(bool byteLimited)
    {
        const string header = " TOOLS: repository_intelligence - completed · 306ms\n";
        const string details = "   └ recalled note\n";
        const string summary = "1 memory recalled";
        const string expanded = header + "   │ [-] " + summary + "\n" + details;
        var byteBudget = Encoding.UTF8.GetByteCount(expanded);
        var lineBudget = expanded.Split('\n').Length;
        var limits = new TuiResourceLimits
        {
            MaximumTranscriptBytes = byteLimited ? byteBudget : 8192,
            MaximumTranscriptLines = byteLimited ? 40 : lineBudget,
        };
        var item = new PresentationTextItem([
            new(header[..8], PresentationTextRole.ToolSuccess),
            new(header[8..] + details, PresentationTextRole.Muted),
        ])
        {
            Disclosure = new("boundary", summary, PresentationTextRole.Status, header.Length) { PreserveHeader = true },
        };
        var view = new TranscriptView(limits);
        view.Present(new PresentationBatch([item]));
        Assert.Contains("[+] " + summary, Render(view), StringComparison.Ordinal);

        Assert.True(view.HandleKey(KeyEvent.Special(KeyCode.Down, KeyModifiers.Ctrl)));
        Assert.True(view.HandleKey(KeyEvent.Special(KeyCode.Enter)));
        var screen = Render(view);
        Assert.Contains("[-] " + summary, screen, StringComparison.Ordinal);
        Assert.Contains("recalled note", screen, StringComparison.Ordinal);
        Assert.DoesNotContain("Details omitted", screen, StringComparison.Ordinal);
        Assert.Equal(1, screen.Split("TOOLS:", StringSplitOptions.None).Length - 1);
        Assert.InRange(view.RetainedBytes, 0, limits.MaximumTranscriptBytes);
    }

    private static PresentationTextItem Project(IDomainEvent domainEvent, ConversationTranscript transcript)
    {
        var segments = new List<PresentationTextSegment>();
        InteractionEventSegments.Append(segments, domainEvent, transcript.Text);
        return new(segments) { Disclosure = InteractionEventSegments.CreateDisclosure(domainEvent, segments, transcript.ToolMemorySummary) };
    }

    private static string Render(TranscriptView view, int width = 160)
    {
        var buffer = new CellBuffer(width, 40);
        view.Render(new BufferSurface(buffer));
        return TUIKit.Testing.Snapshot.ToText(buffer);
    }
}
