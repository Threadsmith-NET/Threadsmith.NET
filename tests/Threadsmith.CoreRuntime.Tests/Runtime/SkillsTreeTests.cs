namespace Threadsmith.CoreRuntime.Tests.Runtime;

using Threadsmith.Interaction.Contracts;
using Threadsmith.Interaction.Presentation;
using Threadsmith.Interaction.Themes;
using Threadsmith.Tui.TuiKit;
using TUIKit;
using TUIKit.Input;
using TUIKit.Terminal;
using Xunit;

/// <summary>Verifies nested skill groups on the same immediate-action tree used for Tools.</summary>
[Collection("TUIKit terminal")]
public static class SkillsTreeTests
{
    /// <summary>Nested group mutations and verification target only concrete filtered members.</summary>
    [Fact]
    public static void NestedGroupsKeepFormatScopeAndFilteredActionsSeparate()
    {
        var modal = new ToggleModal(Request(), _ => CellStyle.Default, () => { }, () => { }) { SupportsActions = true };
        var cells = new CellBuffer(100, 28);
        modal.Render(new BufferSurface(cells));
        var rendered = TUIKit.Testing.Snapshot.ToText(cells);
        Assert.Contains("Native", rendered, StringComparison.Ordinal);
        Assert.Contains("Maintained", rendered, StringComparison.Ordinal);
        Assert.Contains("Repository", rendered, StringComparison.Ordinal);
        Assert.Contains("Claude", rendered, StringComparison.Ordinal);
        Assert.Equal(["review", "other", "repository"], modal.Members("group:Native").Select(option => option.Id));
        Assert.Equal(["review", "other"], modal.Members("group:Native/Maintained").Select(option => option.Id));
        Assert.Single(modal.ActionChoices("group:Native"));

        modal.HandlePaste("Review");
        Assert.Equal(["review", "repository"], modal.Members("group:Native").Select(option => option.Id));
        Assert.Equal(["review", "repository"], modal.ActionMembers("group:Native").Select(option => option.Id));
        modal.HandleKey(KeyEvent.Special(KeyCode.F3));
        Assert.True(modal.Changes.TryRead(out var verify));
        Assert.Equal("group:Native", verify.Id);
        Assert.True(verify.Actions);
        modal.CompleteChange();
        modal.Reconcile("review", new InteractionToggleResult(true, "Verified")
        {
            UpdatedOption = Request().Options[0] with { Label = "Review [Maintained] enabled", Enabled = true },
        });
        Assert.True(modal.Members("group:Native/Maintained")[0].Enabled);
        cells = new CellBuffer(100, 28);
        modal.Render(new BufferSurface(cells));
        Assert.Contains("Review [Maintained] enabled", TUIKit.Testing.Snapshot.ToText(cells), StringComparison.Ordinal);
        modal.HandlePaste("missing");
        Assert.Empty(modal.ActionMembers("group:Native"));
        Assert.Empty(modal.Members("group:Native"));
        modal.HandleKey(KeyEvent.Special(KeyCode.F3));
        Assert.False(modal.Changes.TryRead(out _));
    }

    /// <summary>Status changes update cached tree rows and the next action's filtered scope together.</summary>
    [Fact]
    public static void MutableStateFilterRebuildsRowsAfterVerification()
    {
        var request = Request() with
        {
            Options = Request().Options.Select(option => option with { Label = option.Label + " [Unverified] disabled" }).ToArray(),
        };
        var modal = new ToggleModal(request, _ => CellStyle.Default, () => { }, () => { }) { SupportsActions = true };
        modal.HandlePaste("Unverified");
        var cells = new CellBuffer(100, 28);
        modal.Render(new BufferSurface(cells));
        Assert.Contains("Native", TUIKit.Testing.Snapshot.ToText(cells), StringComparison.Ordinal);

        foreach (var option in request.Options.Where(option => option.GroupPath[0] == "Native"))
        {
            modal.Reconcile(option.Id, new InteractionToggleResult(true)
            {
                UpdatedOption = option with { Label = option.Label.Replace("[Unverified] disabled", "[Maintained] enabled", StringComparison.Ordinal) },
            });
        }

        cells = new CellBuffer(100, 28);
        modal.Render(new BufferSurface(cells));
        var rendered = TUIKit.Testing.Snapshot.ToText(cells);
        Assert.DoesNotContain("Native", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("Maintained", rendered, StringComparison.Ordinal);
        Assert.Contains("Claude", rendered, StringComparison.Ordinal);
        Assert.Empty(modal.ActionMembers("group:Native"));
        modal.HandleKey(KeyEvent.Special(KeyCode.F3));
        Assert.True(modal.Changes.TryRead(out var next));
        Assert.Equal("group:Claude", next.Id);
        Assert.Equal("claude", Assert.Single(modal.ActionMembers(next.Id)).Id);
    }

    /// <summary>Existing action dialogs stay leaf-only and delimiter characters cannot merge group identities.</summary>
    [Fact]
    public static void GroupActionsRequireOptInAndPathsAreUnambiguous()
    {
        var request = Request() with { AllowGroupActions = false };
        var modal = new ToggleModal(request, _ => CellStyle.Default, () => { }, () => { });
        Assert.Empty(modal.ActionChoices("group:Native"));
        Assert.Single(modal.ActionChoices("item:review"));
        request = new InteractionToggleRequest(
            "Groups",
            [
                new("flat", "One", "Native/Maintained", false),
                new("nested", "Two", "Native / Maintained", false) { GroupPath = ["Native", "Maintained"] },
            ]);
        modal = new ToggleModal(request, _ => CellStyle.Default, () => { }, () => { });
        Assert.Equal("flat", Assert.Single(modal.Members("group:Native%2FMaintained")).Id);
        Assert.Equal("nested", Assert.Single(modal.Members("group:Native/Maintained")).Id);
    }

    /// <summary>Native keyboard group verification stays open, cancels remaining targets, and allows later toggles.</summary>
    [Fact]
    public static async Task GroupVerificationCancelsAndKeepsParentModalUsable()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var backend = new ObservedBackend(100, 28);
        await using var surface = new TuiKitSurface(BuiltInThemes.Create()[0], timeout.Cancel, backend);
        await surface.RunAsync(
            async token =>
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var actions = new List<string>();
            var toggles = new List<string>();
            var dialog = surface.SelectActionTogglesAsync(
                Request(),
                (id, enabled, _) =>
            {
                toggles.Add(id);
                if (id == "repository")
                {
                    changed.TrySetResult();
                }

                return Task.FromResult(new InteractionToggleResult(enabled));
            },
                async (id, action, operationToken) =>
            {
                actions.Add(id);
                Assert.Equal("verify", action);
                started.SetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, operationToken);
                }
                catch (OperationCanceledException) when (operationToken.IsCancellationRequested)
                {
                }

                return new InteractionToggleResult(false, "Verification cancelled.");
            },
                token);
            await surface.PresentAsync(new PresentationBatch([]), token);
            backend.TakeOutput();
            backend.FeedInput("\u001bOR");
            await WaitForTextAsync("Verify");
            backend.FeedInput("\r");
            await started.Task.WaitAsync(token);
            backend.FeedInput("\u001b[27u");
            await WaitForTextAsync("Verification cancelled.");
            Assert.False(dialog.IsCompleted);
            Assert.Equal(["review"], actions);

            // Use the still-open parent modal to toggle the group after verification cancellation.
            backend.FeedInput(" ");
            await changed.Task.WaitAsync(token);
            await WaitForTextAsync("Enabled 3/3");
            backend.FeedInput("\u001b[27u");
            await dialog;
            Assert.Equal(["review", "other", "repository"], toggles);

            async Task WaitForTextAsync(string text)
            {
                var output = string.Empty;
                while (!output.Contains(text, StringComparison.Ordinal))
                {
                    output += await backend.ReadOutputAsync(token);
                }
            }
        },
            timeout.Token);
    }

    /// <summary>Cancelling a batch keeps acknowledged states and admits a later disable request.</summary>
    [Fact]
    public static async Task GroupToggleCancellationPreservesCompletedChangesAndAllowsRetry()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var backend = new ObservedBackend(100, 28);
        await using var surface = new TuiKitSurface(BuiltInThemes.Create()[0], timeout.Cancel, backend);
        await surface.RunAsync(
            async token =>
        {
            var changes = new List<(string Id, bool Enabled)>();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            CancellationToken inFlight = default;
            var dialog = surface.SelectTogglesAsync(
                Request(),
                async (id, enabled, operationToken) =>
            {
                changes.Add((id, enabled));
                if (id == "other" && enabled)
                {
                    inFlight = operationToken;
                    started.SetResult();
                    await release.Task.WaitAsync(operationToken);
                }

                return new InteractionToggleResult(enabled);
            },
                token);
            await surface.PresentAsync(new PresentationBatch([]), token);
            backend.TakeOutput();
            backend.FeedInput(" ");
            await started.Task.WaitAsync(token);
            backend.FeedInput("\u001b[27u");
            await WaitForTextAsync("Stopping after current item...");
            Assert.False(inFlight.IsCancellationRequested);

            // Finish the acknowledged in-flight item before the batch stops at its next boundary.
            release.SetResult();
            await WaitForTextAsync("Cancelled: Enabled 2/3; 1 not processed");
            Assert.False(dialog.IsCompleted);
            Assert.Equal([("review", true), ("other", true)], changes);

            // Start a fresh disable batch against the states retained from the cancelled batch.
            backend.FeedInput(" ");
            await WaitForTextAsync("Disabled 3/3");
            Assert.Equal([("review", false), ("other", false), ("repository", false)], changes.Skip(2));
            backend.FeedInput("\u001b[27u");
            await dialog.WaitAsync(token);

            async Task WaitForTextAsync(string expected)
            {
                var output = string.Empty;
                while (!output.Contains(expected, StringComparison.Ordinal))
                {
                    output += await backend.ReadOutputAsync(token);
                }
            }
        },
            timeout.Token);
    }

    /// <summary>A filtered group reports rejected members without touching hidden rows or closing the manager.</summary>
    [Fact]
    public static async Task FilteredGroupRetainsPartialResultsAndAllowsNextAction()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var backend = new ObservedBackend(100, 28);
        await using var surface = new TuiKitSurface(BuiltInThemes.Create()[0], timeout.Cancel, backend);
        await surface.RunAsync(
            async token =>
        {
            var changes = new List<(string Id, bool Enabled)>();
            var states = new Dictionary<string, bool>(StringComparer.Ordinal);
            var dialog = surface.SelectTogglesAsync(
                Request(),
                (id, enabled, operationToken) =>
            {
                operationToken.ThrowIfCancellationRequested();
                changes.Add((id, enabled));
                var actual = enabled && id != "repository";
                states[id] = actual;
                return Task.FromResult(new InteractionToggleResult(actual, actual == enabled ? "Applied" : "Package rejected"));
            },
                token);
            await surface.PresentAsync(new PresentationBatch([]), token);
            backend.TakeOutput();

            // Filter out Other skill, then act on the selected Native group rather than the Claude source.
            backend.FeedInput("Review");
            await WaitForTextAsync("Review");
            backend.FeedInput(" ");
            await WaitForTextAsync("Enabled 1/2; 1 not enabled");
            Assert.Equal([("review", true), ("repository", true)], changes);
            Assert.True(states["review"]);
            Assert.False(states["repository"]);
            Assert.False(dialog.IsCompleted);

            // The successful member remains enabled, so the next group action disables the same filtered members.
            backend.FeedInput(" ");
            await WaitForTextAsync("Disabled 2/2");
            Assert.Equal([("review", false), ("repository", false)], changes.Skip(2));
            Assert.All(states.Values, Assert.False);
            backend.FeedInput("\u001b[27u");
            await dialog.WaitAsync(token);

            async Task WaitForTextAsync(string expected)
            {
                var output = string.Empty;
                while (!output.Contains(expected, StringComparison.Ordinal))
                {
                    output += await backend.ReadOutputAsync(token);
                }
            }
        },
            timeout.Token);
    }

    /// <summary>Skills and tools use the same activity snapshot and retain other running operations on completion.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public static async Task SkillInvocationProgress_UsesSharedToolBlocksAndPreservesOtherActivities(bool fail)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var backend = new ObservedBackend(120, 28);
        await using var surface = new TuiKitSurface(BuiltInThemes.Create()[0], timeout.Cancel, backend);
        await surface.RunAsync(
            async token =>
        {
            var activity = InteractionPresentationFormatter.CreateOperationActivity("SKILLS", "review", "Invocation: fixture", TimeProvider.System, true);
            var tool = InteractionPresentationFormatter.CreateOperationActivity("TOOLS", "read_file", "README.md", TimeProvider.System, true);
            await surface.PresentToolActivitiesAsync([activity, tool], token);
            var output = string.Empty;
            while (!output.Contains("Invocation: fixture", StringComparison.Ordinal) || !output.Contains("README.md", StringComparison.Ordinal))
            {
                output += await backend.ReadOutputAsync(token);
            }

            Assert.Contains("SKILLS: review - running", output, StringComparison.Ordinal);
            Assert.Contains("TOOLS: read_file - running", output, StringComparison.Ordinal);
            await surface.PresentToolActivitiesAsync([], token);
            await surface.PresentToolActivitiesAsync([tool], token);
            await surface.PresentAsync(new PresentationBatch([]), token);
            backend.TakeOutput();
            var completedText = InteractionPresentationFormatter.FormatOperationCompletion("SKILLS", "review", "Invocation: fixture", fail ? "failed" : "completed", null);
            var completedRole = fail ? PresentationTextRole.Warning : PresentationTextRole.Success;
            await surface.PresentAsync(new PresentationBatch([new PresentationTextItem([new(completedText, completedRole)])]), token);

            backend.TakeOutput();
            backend.Resize(121, 28);
            output = string.Empty;
            while (!output.Contains("TOOLS: read_file - running", StringComparison.Ordinal))
            {
                output += await backend.ReadOutputAsync(token);
            }

            Assert.DoesNotContain("SKILLS: review - running", output, StringComparison.Ordinal);

            await surface.PresentToolActivitiesAsync([], token);
        },
            timeout.Token);
    }

    /// <summary>Long skill rows use extra terminal width and still wrap after narrowing.</summary>
    [Fact]
    public static void LongSkillRowsUseAvailableWidthAndWrapOnNarrowTerminals()
    {
        // Arrange
        const string label = "Review repository changes and dependencies for correctness [Maintained] enabled SKILLTAIL";
        var request = Request() with { Options = [Request().Options[0] with { Label = label }] };
        var modal = new ToggleModal(request, _ => CellStyle.Default, () => { }, () => { });

        foreach (var width in new[] { 160, 70, 160 })
        {
            // Act
            var cells = new CellBuffer(width, 30);
            modal.Render(new BufferSurface(cells));
            var rendered = TUIKit.Testing.Snapshot.ToText(cells);

            // Assert
            Assert.Contains("SKILLTAIL", rendered, StringComparison.Ordinal);
            if (width == 160)
            {
                Assert.Contains(label, rendered, StringComparison.Ordinal);
            }
            else
            {
                Assert.DoesNotContain(label, rendered, StringComparison.Ordinal);
            }
        }
    }

    private static InteractionToggleRequest Request()
    {
        return new(
        "Skills - checked means enabled",
        [
            new("review", "Review", "Native / Maintained", false) { GroupPath = ["Native", "Maintained"], Actions = [new("verify", "Verify")] },
            new("other", "Other skill", "Native / Maintained", false) { GroupPath = ["Native", "Maintained"], Actions = [new("verify", "Verify")] },
            new("repository", "Review repository", "Native / Repository", false) { GroupPath = ["Native", "Repository"], Actions = [new("verify", "Verify")] },
            new("claude", "Review compatible", "Claude / Repository", false) { GroupPath = ["Claude", "Repository"], Actions = [new("verify", "Verify")] },
        ])
        { AllowGroupActions = true };
    }
}
