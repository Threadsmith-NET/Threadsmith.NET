namespace Threadsmith.CoreRuntime.Tests.Runtime;

using Threadsmith.Core;
using Threadsmith.Interaction.Commands;
using Threadsmith.Interaction.Contracts;
using Threadsmith.Tui.TuiKit;
using TUIKit.Input;
using Xunit;

/// <summary>Checks mention completion with an immutable catalog and no terminal or external services.</summary>
public static class ComposerMentionCompletionTests
{
    /// <summary>Only a token-leading mention opens repository suggestions, leaving slash discovery intact.</summary>
    [Fact]
    public static void TriggerUsesTheCurrentTokenAndLeavesSlashMatchingUnchanged()
    {
        // Arrange a trigger inserted in the middle of a draft.
        var catalog = CreateCatalog();
        var buffer = new ComposerBuffer();
        buffer.Reset("Check  before release.");
        buffer.MoveTo(6);
        buffer.Insert("@");

        // Act and assert the captured span, not the complete draft.
        var target = Capture(buffer, catalog);
        Assert.Equal(6, target.Start);
        Assert.Equal(7, target.End);
        Assert.Empty(target.Query);
        Assert.NotEmpty(ComposerMentionCompletion.Suggest(target));
        var discovery = new TuiKitCommandDiscovery(InteractiveCommandCatalog.All, _ => Assert.Fail("A command was executed."));
        using var popup = new ComposerAutocomplete(discovery, new ComposerCommandCompletion(discovery), _ => { }, () => catalog);
        popup.Refresh(buffer, ComposerPurpose.Conversation, 11, true);
        Assert.True(popup.IsVisible);
        buffer.Reset("user@example.com");
        Assert.Null(ComposerMentionCompletion.Capture(buffer, ComposerPurpose.Conversation, 11, catalog));
        popup.Refresh(buffer, ComposerPurpose.Conversation, 11, true);
        Assert.False(popup.IsVisible);

        // Partial slash commands still use the original command provider.
        buffer.Reset("/mem");
        popup.Refresh(buffer, ComposerPurpose.Conversation, 11, true);
        Assert.NotNull(popup.Target);
        Assert.Null(popup.MentionTarget);
        Assert.Contains("/memory", popup.Suggest("/mem"));
        buffer.Reset("/memory");
        popup.Refresh(buffer, ComposerPurpose.Conversation, 11, true);
        Assert.False(popup.IsVisible);
        Assert.True(discovery.TryGet("/memory", out _));
    }

    /// <summary>Ranking and the six-row limit are independent of inventory order.</summary>
    [Fact]
    public static void MixedCaseMatchesUseRankThenOrdinalOrderWithSixResults()
    {
        // Arrange more matches than the overlay can show, in a non-sorted order.
        var catalog = new RepositoryMentionCatalog(
            ["DWidget", "CWidget", "BWidget", "AWidget", "WidgetBeta", "WidgetAlpha", "Widget"],
            [new("Widget", "Demo.Widget", "src/Widget.cs", "Demo", [])]);
        var buffer = new ComposerBuffer();
        buffer.Reset("@wIdGeT");

        // Act and assert exact, prefix, then substring order with ordinal ties.
        var matches = ComposerMentionCompletion.Suggest(Capture(buffer, catalog));
        Assert.Equal(
            ["Demo.Widget", "Widget", "WidgetAlpha", "WidgetBeta", "AWidget", "BWidget"],
            matches.Select(match => match.Text));
        var reversed = catalog with { Files = [.. catalog.Files.Reverse()] };
        Assert.Equal(matches, ComposerMentionCompletion.Suggest(Capture(buffer, reversed)));
        Assert.Contains("Demo · src/Widget.cs", matches[0].Label, StringComparison.Ordinal);
    }

    /// <summary>Only visible peers require qualification, and Tab resolves the selected short label.</summary>
    [Fact]
    public static void TypeLabelsUseTheShortestDistinctSuffixAmongVisibleRows()
    {
        // Share the same source context so it cannot accidentally disambiguate the selected row.
        using var input = new ComposerInput(new([], [
            new("Widget", "A.B.C.Widget", "Types.cs", "App", []),
            new("WidgetRunner", "A.B.C.WidgetRunner", "Types.cs", "App", []),
            new("Widget", "A.D.C.Widget", "Types.cs", "App", []),
            new("Widget", "A.E.Widget", "Types.cs", "App", []),
            new("WidgetFactory", "A.Outer.WidgetFactory<T>", "Types.cs", "App", []),
            new("WidgetStore", "A.WidgetStore", "Types.cs", "App", []),
            new("WidgetRunner", "Z.WidgetRunner", "Types.cs", "App", []),
        ]));
        input.Buffer.Reset("@Wid");
        input.Refresh();

        // The seventh match must not force a prefix on WidgetRunner.
        Assert.Equal(
            ["B.C.Widget", "WidgetRunner", "D.C.Widget", "E.Widget", "WidgetFactory<T>", "WidgetStore"],
            input.Popup.Suggest("@Wid").Select(label => label.Split(" [type]")[0]));

        // Selecting a shortened row still inserts the original fully qualified name.
        Assert.True(input.Key(KeyCode.Down));
        Assert.True(input.Key(KeyCode.Down));
        Assert.True(input.Key(KeyCode.Tab));
        Assert.Equal("A.D.C.Widget", input.Buffer.Text);
    }

    /// <summary>Method labels disambiguate matching signatures without splitting dotted parameter types.</summary>
    [Fact]
    public static void MethodLabelsQualifyOnlyIdenticalSignatures()
    {
        // Arrange two matching owners and an overload that already has a distinct signature.
        using var input = new ComposerInput(new([], [
            new("Worker", "App.East.Worker", "Workers.cs", "App", [new("Run", "Run(Api.Job)"), new("Run", "Run(int)")]),
            new("Worker", "App.West.Worker", "Workers.cs", "App", [new("Run", "Run(Api.Job)")]),
        ]));
        input.Buffer.Reset("@Worker.Run");
        input.Refresh();

        // Preserve the owner and signature, adding only the necessary namespace components.
        Assert.Equal(
            ["East.Worker.Run(Api.Job)", "Worker.Run(int)", "West.Worker.Run(Api.Job)"],
            input.Popup.Suggest("@Worker.Run").Select(label => label.Split(" [method]")[0]));
        Assert.True(input.Key(KeyCode.Tab));
        Assert.Equal("App.East.Worker.Run(Api.Job)", input.Buffer.Text);
    }

    /// <summary>Qualified owners narrow overloads while dotted file names remain searchable.</summary>
    [Fact]
    public static void MethodsUseDeclaredOwnerNamesAndKeepOverloadsAndFileMatches()
    {
        // Arrange two equal type names and one unrelated type with a matching method name.
        var catalog = CreateCatalog();
        var buffer = new ComposerBuffer();
        buffer.Reset("@pAyMeNtSeRvIcE.rEf");

        // Act and assert that only the matching owners supply methods, with signatures and context.
        var matches = ComposerMentionCompletion.Suggest(Capture(buffer, catalog));
        Assert.Equal(
            [
                "Billing.PaymentService.RefundAsync(RefundRequest)",
                "Billing.PaymentService.RefundAsync(RefundRequest, CancellationToken)",
                "Store.PaymentService.RefundAsync(string)",
            ],
            matches.Where(match => match.Text.Contains('(')).Select(match => match.Text));
        Assert.Contains(matches, match => match.Text == "docs/PaymentService.Ref.md");
        Assert.Contains("Billing · src/Billing/PaymentService.cs", matches[0].Label, StringComparison.Ordinal);
        Assert.Contains("RefundAsync(RefundRequest)", matches[0].Label, StringComparison.Ordinal);
        Assert.Contains("RefundAsync(RefundRequest, CancellationToken)", matches[1].Label, StringComparison.Ordinal);

        // A qualified owner narrows methods to one type without mixing namespace peers.
        buffer.Reset("@Billing.PaymentService.Ref");
        var qualified = ComposerMentionCompletion.Suggest(Capture(buffer, catalog));
        Assert.Equal(2, qualified.Count);
        Assert.All(qualified, match => Assert.StartsWith("Billing.PaymentService.", match.Text, StringComparison.Ordinal));
        buffer.Reset("@PaymentService");
        var types = ComposerMentionCompletion.Suggest(Capture(buffer, catalog));
        Assert.Contains(types, match => match.Text == "Billing.PaymentService" && match.Label.Contains("src/Billing/", StringComparison.Ordinal));
        Assert.Contains(types, match => match.Text == "Store.PaymentService" && match.Label.Contains("src/Store/", StringComparison.Ordinal));
    }

    /// <summary>Right keeps a type mention editable until Tab inserts the selected method.</summary>
    [Fact]
    public static void RightCompletesTypeThenTabInsertsMethodWithoutSubmitting()
    {
        // Place the caret inside a draft and offer both the type and its source file.
        using var input = new ComposerInput(new(
            ["src/ApplicationComposition.cs"],
            [new("ApplicationComposition", "App.ApplicationComposition", "src/ApplicationComposition.cs", "App", [new("CreateAgentCatalog", "CreateAgentCatalog()")])]));
        input.Buffer.Reset("Check @ApplicationCo now");
        input.Buffer.MoveTo("Check @ApplicationCo".Length);
        input.Refresh();

        // Right keeps the trigger and does not append a period on the user's behalf.
        Assert.True(input.Key(KeyCode.Right));
        input.Refresh();
        Assert.Equal("Check @ApplicationComposition now", input.Buffer.Text);
        Assert.True(input.Popup.IsVisible);
        input.Buffer.Insert(".CreateAgent");
        input.Refresh();
        Assert.False(input.Key(KeyCode.Right));
        Assert.True(input.Key(KeyCode.Tab));

        // A final acceptance is still a single reversible edit.
        Assert.Equal("Check App.ApplicationComposition.CreateAgentCatalog() now", input.Buffer.Text);
        Assert.False(input.Submitted);
        input.Buffer.Undo();
        Assert.Equal("Check @ApplicationComposition.CreateAgent now", input.Buffer.Text);
    }

    /// <summary>Continuation follows the highlighted namespace and rejects stale rows.</summary>
    [Fact]
    public static void RightUsesTheSelectedTypeAndOriginalPublication()
    {
        // Navigate to the second of two matching types, not the first suggestion.
        using var input = new ComposerInput(CreateCatalog());
        input.Buffer.Reset("@PaymentSe");
        input.Refresh();
        Assert.True(input.Key(KeyCode.Down));
        Assert.True(input.Key(KeyCode.Right));
        Assert.Equal("@Store.PaymentService", input.Buffer.Text);
        input.Buffer.Insert(".Ref");
        input.Refresh();
        Assert.True(input.Key(KeyCode.Tab));
        Assert.Equal("Store.PaymentService.RefundAsync(string)", input.Buffer.Text);

        // Do not accept a stale row even if the new publication has identical content.
        input.Buffer.Reset("@PaymentSe");
        input.Refresh();
        input.Catalog = input.Catalog! with { };
        Assert.True(input.Key(KeyCode.Right));
        Assert.False(input.Applied);
        Assert.Equal("@PaymentSe", input.Buffer.Text);
    }

    /// <summary>Both acceptance keys consume the selection as a single reversible edit.</summary>
    /// <param name="key">The unmodified acceptance key.</param>
    [Theory]
    [InlineData(KeyCode.Tab)]
    [InlineData(KeyCode.Enter)]
    public static void AcceptanceReplacesOnlyTheTokenWithoutSubmissionAndUndoesOnce(KeyCode key)
    {
        // Arrange the caret inside a token, with text on both sides and a prior edit.
        using var input = new ComposerInput(CreateCatalog());
        const string draft = "Check @PaymentService.RefIgnored before release.";
        input.Buffer.Insert(draft);
        input.Buffer.MoveTo("Check @PaymentService.Ref".Length);
        var caret = input.Buffer.Caret;
        input.Refresh();

        // Select the second overload and redraw without resetting selection.
        Assert.True(input.Key(KeyCode.Down));
        Assert.True(input.Key(KeyCode.Up));
        Assert.True(input.Key(KeyCode.Down));
        input.Refresh();
        Assert.True(input.Key(key));

        // Assert the selected signature, no submission, and one reversible edit.
        Assert.True(input.Applied);
        Assert.False(input.Submitted);
        Assert.Equal("Check Billing.PaymentService.RefundAsync(RefundRequest, CancellationToken) before release.", input.Buffer.Text);
        input.Buffer.Undo();
        Assert.Equal(draft, input.Buffer.Text);
        Assert.Equal(caret, input.Buffer.Caret);
        Assert.Equal(caret, input.Buffer.Anchor);
        input.Buffer.Undo();
        Assert.Empty(input.Buffer.Text);
    }

    /// <summary>An unmatched draft can acquire suggestions when coverage becomes available.</summary>
    [Fact]
    public static void LatePublicationsRecoverAnUnmatchedMentionWithoutEditing()
    {
        // Arrange a mention before the initial file inventory is ready.
        using var input = new ComposerInput(CreateCatalog()) { Catalog = null };
        input.Buffer.Reset("@PaymentService.Refund");
        input.Refresh();
        Assert.False(input.Popup.IsVisible);

        // A files-only publication has no match; semantic coverage arrives later.
        input.Catalog = new(["appsettings.json"], []);
        input.Popup.CatalogPublished();
        input.Refresh();
        Assert.False(input.Popup.IsVisible);
        input.Catalog = CreateCatalog();
        input.Popup.CatalogPublished();
        input.Refresh();

        // The exact draft now has suggestions, without any edit or submission.
        Assert.True(input.Popup.IsVisible);
        Assert.Equal("@PaymentService.Refund", input.Buffer.Text);
        Assert.False(input.Submitted);
    }

    /// <summary>Dismissal persists across catalog publication until the destination changes.</summary>
    [Fact]
    public static void EscapePreservesDraftAndDismissalAcrossUnrelatedFrames()
    {
        // Arrange a visible mention and observe snapshot reads.
        using var input = new ComposerInput(CreateCatalog());
        input.Buffer.Reset("@PaymentService.Ref");
        input.Refresh();
        var reads = input.SourceReads;
        var before = (input.Buffer.Text, input.Buffer.Caret, input.Buffer.Revision);

        // Act: dismiss, publish an equal but distinct snapshot, and redraw.
        Assert.True(input.Key(KeyCode.Escape));
        input.Catalog = input.Catalog! with { };
        input.Popup.CatalogPublished();
        input.Refresh();
        input.Refresh();

        // Assert that redraws neither reopen the popup nor poll or edit the draft.
        Assert.False(input.Popup.IsVisible);
        Assert.False(input.Applied);
        Assert.Equal(before, (input.Buffer.Text, input.Buffer.Caret, input.Buffer.Revision));
        Assert.Equal(reads, input.SourceReads);
        input.Buffer.Insert("u");
        input.Refresh();
        Assert.True(input.Popup.IsVisible);
        Assert.Same(input.Catalog, input.Popup.MentionTarget!.Catalog);
    }

    /// <summary>Stale acceptance neither inserts a new result nor falls through to submission.</summary>
    /// <param name="change">The part of the original target invalidated before acceptance.</param>
    [Theory]
    [InlineData("draft")]
    [InlineData("caret")]
    [InlineData("selection")]
    [InlineData("epoch")]
    [InlineData("buffer")]
    [InlineData("purpose")]
    [InlineData("catalog")]
    [InlineData("unavailable")]
    public static void StaleAcceptanceCannotRetargetThePopupOrSubmit(string change)
    {
        // Arrange one row captured from a fixed input session and catalog.
        using var input = new ComposerInput(CreateCatalog());
        input.Buffer.Reset("@PaymentService.Ref");
        input.Refresh();
        var target = input.Popup.MentionTarget;

        // Change one part of the destination before the surface's acceptance-key refresh.
        switch (change)
        {
            case "draft":
                input.Buffer.Insert("u");
                break;
            case "caret":
                input.Buffer.MoveTo(4);
                break;
            case "selection":
                input.Buffer.SelectAll();
                break;
            case "epoch":
                input.Epoch++;
                break;
            case "buffer":
                input.Buffer = new ComposerBuffer();
                input.Buffer.Reset("@PaymentService.Ref");
                break;
            case "purpose":
                input.Purpose = ComposerPurpose.Secondary;
                break;
            case "catalog":
                var previous = input.Catalog;
                input.Catalog = previous! with { };
                Assert.Equal(previous, input.Catalog);
                Assert.NotSame(previous, input.Catalog);
                break;
            case "unavailable":
                input.Catalog = null;
                break;
        }

        // Act and assert: Enter consumes the old popup key but neither inserts nor submits.
        var before = (input.Buffer.Text, input.Buffer.Caret, input.Buffer.Anchor, input.Buffer.Revision);
        Assert.True(input.Key(KeyCode.Enter));
        Assert.Same(target, input.Popup.MentionTarget);
        Assert.False(input.Applied);
        Assert.False(input.Submitted);
        Assert.Equal(before, (input.Buffer.Text, input.Buffer.Caret, input.Buffer.Anchor, input.Buffer.Revision));
    }

    /// <summary>A pending selection remains bound to the catalog that supplied it.</summary>
    [Fact]
    public static void CatalogPublicationDoesNotRetargetASelectedRow()
    {
        // Arrange a selected overload and an unrelated replacement publication.
        using var input = new ComposerInput(CreateCatalog());
        input.Buffer.Reset("@PaymentService.Ref");
        input.Refresh();
        input.Key(KeyCode.Down);
        var target = input.Popup.MentionTarget;
        input.Catalog = new([], [new("PaymentService", "New.PaymentService", "new.cs", "New", [new("Refuel", "Refuel()")])]);

        // Act: an unrelated redraw must keep the old target, not select the new first row.
        input.Popup.CatalogPublished();
        input.Refresh();
        Assert.Same(target, input.Popup.MentionTarget);
        var draft = input.Buffer.Text;
        Assert.True(input.Key(KeyCode.Tab));

        // Assert rejection by exact publication identity and no submission fall-through.
        Assert.False(input.Applied);
        Assert.False(input.Submitted);
        Assert.Equal(draft, input.Buffer.Text);
        input.Refresh();
        Assert.Same(input.Catalog, input.Popup.MentionTarget!.Catalog);
        Assert.True(input.Popup.IsVisible);
    }

    /// <summary>File completion inserts a relative path without semantic coverage.</summary>
    [Fact]
    public static void FilesOnlyCatalogMatchesPeriodsAndPathsAndInsertsRelativePath()
    {
        // Arrange a publication with no semantic types.
        var catalog = new RepositoryMentionCatalog(["config/appsettings.json"], []);
        var buffer = new ComposerBuffer();
        buffer.Reset("Check @ApPsEtTiNgS. next");
        buffer.MoveTo("Check @ApPsEtTiNgS.".Length);
        var target = Capture(buffer, catalog);
        var suggestion = Assert.Single(ComposerMentionCompletion.Suggest(target));

        // Act and assert plain relative-path insertion with surrounding text intact.
        Assert.True(ComposerMentionCompletion.TryApply(target, buffer, ComposerPurpose.Conversation, 11, catalog, suggestion));
        Assert.Equal("Check config/appsettings.json next", buffer.Text);
        buffer.Reset("@CoNfIg/");
        Assert.Equal("config/appsettings.json", Assert.Single(ComposerMentionCompletion.Suggest(Capture(buffer, catalog))).Text);
    }

    private static ComposerMentionTarget Capture(ComposerBuffer buffer, RepositoryMentionCatalog catalog)
    {
        return Assert.IsType<ComposerMentionTarget>(ComposerMentionCompletion.Capture(buffer, ComposerPurpose.Conversation, 11, catalog));
    }

    private static RepositoryMentionCatalog CreateCatalog()
    {
        return new(
            ["docs/PaymentService.Ref.md", "config/appsettings.json"],
            [
                new(
                    "PaymentService",
                    "Billing.PaymentService",
                    "src/Billing/PaymentService.cs",
                    "Billing",
                    [new("RefundAsync", "RefundAsync(RefundRequest)"), new("RefundAsync", "RefundAsync(RefundRequest, CancellationToken)"), new("ChargeAsync", "ChargeAsync(int)")]),
                new("PaymentService", "Store.PaymentService", "src/Store/PaymentService.cs", "Store", [new("RefundAsync", "RefundAsync(string)")]),
                new("OtherService", "Other.OtherService", "src/OtherService.cs", "Other", [new("RefundAsync", "RefundAsync(int)")]),
            ]);
    }

    /// <summary>Exercises the surface's overlay-before-submit protocol without starting a terminal.</summary>
    private sealed class ComposerInput : IDisposable
    {
        internal ComposerInput(RepositoryMentionCatalog catalog)
        {
            Catalog = catalog;
            var discovery = new TuiKitCommandDiscovery(InteractiveCommandCatalog.All, _ => Assert.Fail("A command was executed."));
            Popup = new ComposerAutocomplete(discovery, new ComposerCommandCompletion(discovery), Accept, ReadCatalog);
        }

        internal ComposerBuffer Buffer { get; set; } = new();

        internal RepositoryMentionCatalog? Catalog { get; set; }

        internal ComposerPurpose Purpose { get; set; } = ComposerPurpose.Conversation;

        internal long Epoch { get; set; } = 11;

        internal ComposerAutocomplete Popup { get; }

        internal bool Applied { get; private set; }

        internal bool Submitted { get; private set; }

        internal int SourceReads { get; private set; }

        public void Dispose()
        {
            Popup.Dispose();
        }

        internal void Refresh()
        {
            Popup.Refresh(Buffer, Purpose, Epoch, true);
        }

        internal bool Key(KeyCode code)
        {
            // Preserve the row already shown when an acceptance key reaches the surface.
            var key = KeyEvent.Special(code);
            Popup.Refresh(Buffer, Purpose, Epoch, true, preserveVisibleMention: code is KeyCode.Tab or KeyCode.Enter or KeyCode.Right);
            var handled = Popup.HandleKey(key);

            // Only an unconsumed submit key can reach the surface's submission branch.
            if (!handled && TuiKitInput.ResolveSubmit(key) == SubmitDecision.Submit)
            {
                Submitted = true;
            }

            return handled;
        }

        private void Accept(string label)
        {
            Applied = Popup.TryApplyMention(Buffer, Purpose, Epoch, label);
        }

        private RepositoryMentionCatalog? ReadCatalog()
        {
            SourceReads++;
            return Catalog;
        }
    }
}
