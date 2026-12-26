namespace Threadsmith.CoreRuntime.Tests.Runtime;

using Threadsmith.Core;
using Threadsmith.Interaction.Presentation;
using Threadsmith.Tui.TuiKit;
using TUIKit;
using TUIKit.Input;
using Xunit;

/// <summary>Stored-memory tabs preserve ownership, full text, navigation and safe rendering.</summary>
public static class RepositoryMemoryModalTests
{
    /// <summary>Automatic history replaces Intelligence, while ordinary partitions keep their controls.</summary>
    [Fact]
    public static void Tabs_show_ordinary_memories_and_newest_first_automatic_history()
    {
        // Arrange disabled automatic memory with retained history and ordinary memories.
        var preference = Entry("Address the user directly.", RepositoryMemoryType.StandingPreference);
        var situational = Entry("Use the cancellation pipeline.");
        var older = Summary("Older conclusion", DateTimeOffset.UnixEpoch);
        var newer = Summary("Newer conclusion", DateTimeOffset.UnixEpoch.AddDays(1));
        var snapshot = new RepositoryMemoryListSnapshot([preference, situational], [])
        {
            AutomaticHistory = new(false, [older, newer]),
        };
        var modal = new RepositoryMemoryModal(snapshot, _ => CellStyle.Default, () => { }, () => { }, () => true)
        {
            CanManage = true,
            CanManageAutomaticHistory = true,
            CanClearAutomaticHistory = true,
        };

        // Open the automatic tab and verify Insert cannot manually add a summary.
        var initial = Render(modal);
        Assert.Contains(preference.Text, initial, StringComparison.Ordinal);
        Assert.DoesNotContain("Intelligence", initial, StringComparison.Ordinal);
        modal.HandleKey(KeyEvent.Special(KeyCode.Tab));
        Assert.Contains(situational.Text, Render(modal), StringComparison.Ordinal);
        modal.HandleKey(KeyEvent.Special(KeyCode.Right));
        var history = Render(modal);
        modal.HandleKey(KeyEvent.Special(KeyCode.Insert));
        Assert.False(modal.Changes.TryRead(out _));

        // Existing entries remain editable with extraction disabled; the selected ID survives a refresh.
        Assert.Contains("Automatic memories", history, StringComparison.Ordinal);
        Assert.Contains("Disabled", history, StringComparison.Ordinal);
        Assert.Contains("Stored summaries: 2", history, StringComparison.Ordinal);
        Assert.Contains("1970-01-02 00:00:00 UTC", history, StringComparison.Ordinal);
        Assert.Contains("Decision", history, StringComparison.Ordinal);
        Assert.Contains("automatic-memory", history, StringComparison.Ordinal);
        Assert.True(history.IndexOf(newer.Summary, StringComparison.Ordinal) < history.IndexOf(older.Summary, StringComparison.Ordinal));
        Assert.DoesNotContain(situational.Text, history, StringComparison.Ordinal);
        modal.HandleKey(KeyEvent.Special(KeyCode.Down));
        Assert.Contains("> " + older.Summary, Render(modal), StringComparison.Ordinal);
        modal.HandleKey(KeyEvent.Special(KeyCode.F4));
        Assert.True(modal.Changes.TryRead(out var edit));
        Assert.Equal(older, edit.Automatic);
        Assert.False(edit.Delete);

        // Delete forgets only the edited entry and is never interpreted as clear-all.
        var edited = older with { Summary = "Corrected conclusion", Revision = 2 };
        modal.CompleteChange(null, page: new(false, [newer, edited]), preserveHistorySelection: true);
        Assert.Contains("> " + edited.Summary, Render(modal), StringComparison.Ordinal);
        modal.HandleKey(KeyEvent.Special(KeyCode.Delete));
        Assert.True(modal.Changes.TryRead(out var forget));
        Assert.Equal(edited, forget.Automatic);
        Assert.True(forget.Delete);
        Assert.False(forget.ClearHistory);
        modal.CompleteChange(null, page: new(false, [newer]), preserveHistorySelection: true);
        var refreshed = Render(modal);
        Assert.Contains("> " + newer.Summary, refreshed, StringComparison.Ordinal);
        Assert.DoesNotContain(edited.Summary, refreshed, StringComparison.Ordinal);
    }

    /// <summary>Checks that history navigation requests one page at a time and replaces the visible rows.</summary>
    [Fact]
    public static void History_scroll_requests_one_page_at_a_time_and_replaces_visible_rows()
    {
        // Arrange a short page that fits entirely inside the viewport.
        var older = new AutomaticHistoryCursor(false, DateTimeOffset.UnixEpoch, "a");
        var newer = new AutomaticHistoryCursor(true, DateTimeOffset.UnixEpoch, "b");
        var snapshot = new RepositoryMemoryListSnapshot([], [])
        {
            AutomaticHistory = new(true, [Summary("Recent conclusion", DateTimeOffset.UnixEpoch)]) { Older = older },
        };
        var modal = new RepositoryMemoryModal(snapshot, _ => CellStyle.Default, () => { }, () => { }, () => true) { CanClearAutomaticHistory = true };
        Render(modal);
        modal.HandleKey(KeyEvent.Special(KeyCode.Tab));
        modal.HandleKey(KeyEvent.Special(KeyCode.Tab));
        Assert.Contains("Recent conclusion", Render(modal), StringComparison.Ordinal);

        // A repeated key while waiting must not queue another read or clear.
        modal.HandleKey(KeyEvent.Special(KeyCode.PageDown));
        modal.HandleKey(KeyEvent.Special(KeyCode.PageDown));
        Assert.True(modal.Changes.TryRead(out var next));
        Assert.Equal(older, next.Cursor);
        Assert.False(next.Delete);
        Assert.False(modal.Changes.TryRead(out _));

        // Replace rather than append wrapped history and navigate back.
        modal.CompleteChange(null, page: new(true, [Summary("Past conclusion", DateTimeOffset.UnixEpoch)]) { Newer = newer });
        var page = Render(modal);
        Assert.Contains("Past conclusion", page, StringComparison.Ordinal);
        Assert.DoesNotContain("Recent conclusion", page, StringComparison.Ordinal);
        modal.HandleKey(KeyEvent.Special(KeyCode.PageUp));
        Assert.True(modal.Changes.TryRead(out var previous));
        Assert.Equal(newer, previous.Cursor);
    }

    /// <summary>Checks that only visible, explicit confirmation clears history and that refresh preserves the selected tab.</summary>
    [Fact]
    public static void Automatic_history_clear_requires_explicit_yes_and_refresh_keeps_the_tab()
    {
        // Arrange a browser with clear permission, separate from ordinary edit permission.
        var snapshot = new RepositoryMemoryListSnapshot([Entry("Ordinary memory")], [])
        {
            AutomaticHistory = new(true, [Summary("Stored conclusion", DateTimeOffset.UnixEpoch)]),
        };
        var modal = new RepositoryMemoryModal(snapshot, _ => CellStyle.Default, () => { }, () => { }, () => true) { CanClearAutomaticHistory = true };
        Render(modal);
        modal.HandleKey(KeyEvent.Special(KeyCode.Tab));
        modal.HandleKey(KeyEvent.Special(KeyCode.Tab));

        // Delete has no clear-all fallback. F8 asks first, and Enter accepts the default No choice.
        modal.HandleKey(KeyEvent.Special(KeyCode.Delete));
        Assert.DoesNotContain("Clear all automatic history?", Render(modal), StringComparison.Ordinal);
        modal.HandleKey(KeyEvent.Special(KeyCode.F8));
        Assert.Contains("[No]", Render(modal), StringComparison.Ordinal);
        modal.HandleKey(KeyEvent.Special(KeyCode.Enter));
        Assert.False(modal.Changes.TryRead(out _));
        modal.HandleKey(KeyEvent.Special(KeyCode.F8));
        modal.HandleKey(KeyEvent.Special(KeyCode.Right));
        modal.HandleKey(KeyEvent.Special(KeyCode.Escape));
        Assert.False(modal.Changes.TryRead(out _));

        // A hidden confirmation cannot authorize deletion after terminal resize.
        modal.HandleKey(KeyEvent.Special(KeyCode.F8));
        modal.HandleKey(KeyEvent.Special(KeyCode.Right));
        Render(modal, 8, 4);
        modal.HandleKey(KeyEvent.Special(KeyCode.Enter));
        Assert.False(modal.Changes.TryRead(out _));
        Render(modal);

        // Restore the terminal without hidden input; the old Yes choice must not return.
        modal.HandleKey(KeyEvent.Special(KeyCode.F8));
        modal.HandleKey(KeyEvent.Special(KeyCode.Right));
        Assert.Contains("[Yes, clear]", Render(modal), StringComparison.Ordinal);
        Render(modal, 8, 4);
        var restored = Render(modal);
        Assert.DoesNotContain("Clear all automatic history?", restored, StringComparison.Ordinal);
        modal.HandleKey(KeyEvent.Special(KeyCode.Enter));
        Assert.False(modal.Changes.TryRead(out _));

        // Only an explicit Yes produces one history-wide clear request.
        modal.HandleKey(KeyEvent.Special(KeyCode.F8));
        modal.HandleKey(KeyEvent.Special(KeyCode.Right));
        modal.HandleKey(KeyEvent.Special(KeyCode.Enter));
        Assert.True(modal.Changes.TryRead(out var clear));
        Assert.Null(clear.Automatic);
        Assert.True(clear.ClearHistory);
        Assert.Equal(2, clear.Tab);
        modal.HandleKey(KeyEvent.Special(KeyCode.F8));
        Assert.False(modal.Changes.TryRead(out _));
        modal.CompleteChange(snapshot with { AutomaticHistory = new(true, []) });
        var refreshed = Render(modal);
        Assert.Contains("Stored summaries: 0", refreshed, StringComparison.Ordinal);
        Assert.DoesNotContain("Stored conclusion", refreshed, StringComparison.Ordinal);
        modal.HandleKey(KeyEvent.Special(KeyCode.Left));
        Assert.Contains("Ordinary memory", Render(modal), StringComparison.Ordinal);
    }

    /// <summary>Long memories remain readable, scroll independently and reflow on terminal resize.</summary>
    /// <param name="width">The initial terminal width in cells.</param>
    /// <param name="height">The initial terminal height in cells.</param>
    [Theory]
    [InlineData(40, 12)]
    [InlineData(80, 24)]
    [InlineData(160, 50)]
    public static void Long_rows_scroll_and_resize_without_losing_the_tail(int width, int height)
    {
        var text = string.Join(" ", Enumerable.Repeat("Unicode 界 and e\u0301 content", 300)) + " FINAL-MARKER";
        var modal = Create([Entry(text, RepositoryMemoryType.StandingPreference)]);
        var initial = Render(modal, width, height);
        Assert.DoesNotContain("FINAL-MARKER", initial, StringComparison.Ordinal);
        modal.HandleKey(KeyEvent.Special(KeyCode.End));
        Assert.Contains("FINAL-MARKER", Render(modal, width, height), StringComparison.Ordinal);
        modal.HandleKey(KeyEvent.Special(KeyCode.Tab));
        Assert.Contains("0 entries", Render(modal, width, height), StringComparison.Ordinal);
        modal.HandleKey(KeyEvent.Special(KeyCode.Left));
        Assert.Contains("FINAL-MARKER", Render(modal, width, height), StringComparison.Ordinal);
        Render(modal, 100, 30);
        modal.HandleKey(KeyEvent.Special(KeyCode.Home));
        Assert.Contains("Unicode", Render(modal, 100, 30), StringComparison.Ordinal);
    }

    /// <summary>Mouse coordinates follow the centered frame and capture-disable gate.</summary>
    [Fact]
    public static void Mouse_tabs_respect_capture_and_warnings_are_visible()
    {
        var capture = false;
        var modal = new RepositoryMemoryModal(new([Entry("Ordinary note")], ["Store warning"]), _ => CellStyle.Default, () => { }, () => { }, () => capture);
        var text = Render(modal);
        Assert.Contains("Store warning", text, StringComparison.Ordinal);
        var lines = text.Split('\n');
        var y = Array.FindIndex(lines, line => line.Contains("Preferences", StringComparison.Ordinal) && line.Contains("Situational", StringComparison.Ordinal));
        var x = lines[y].IndexOf("Situational", StringComparison.Ordinal);
        modal.HandleMouse(new MouseEvent(MouseEventKind.Press, MouseButton.Left, x, y, KeyModifiers.None, 1));
        Assert.DoesNotContain("Ordinary note", Render(modal), StringComparison.Ordinal);
        capture = true;
        modal.HandleMouse(new MouseEvent(MouseEventKind.Press, MouseButton.Left, x, y, KeyModifiers.None, 1));
        Assert.Contains("Ordinary note", Render(modal), StringComparison.Ordinal);
        Assert.DoesNotContain("\u001b", Render(Create([Entry("Unsafe \u001b[31m text", RepositoryMemoryType.StandingPreference)])), StringComparison.Ordinal);
    }

    /// <summary>Each tab sends the selected stable identity and reconciles changes in place.</summary>
    /// <param name="tab">The index of the ordinary memory tab to select.</param>
    /// <param name="type">The memory type shown on the selected tab.</param>
    /// <param name="ownership">The ownership assigned to the test memories.</param>
    [Theory]
    [InlineData(0, RepositoryMemoryType.StandingPreference, RepositoryMemoryOwnership.Ordinary)]
    [InlineData(1, RepositoryMemoryType.Situational, RepositoryMemoryOwnership.Ordinary)]
    public static void Selection_edit_delete_and_refresh_preserve_the_tab(int tab, RepositoryMemoryType type, RepositoryMemoryOwnership ownership)
    {
        var first = Entry("First memory", type) with { Ownership = ownership };
        var second = Entry("Second memory", type) with { Ownership = ownership };
        var modal = new RepositoryMemoryModal(new([first, second], []), _ => CellStyle.Default, () => { }, () => { }, () => true) { CanManage = true };
        Render(modal);
        for (var index = 0; index < tab; index++)
        {
            modal.HandleKey(KeyEvent.Special(KeyCode.Tab));
        }

        modal.HandleKey(KeyEvent.Special(KeyCode.Down));
        modal.HandleKey(KeyEvent.Special(KeyCode.Enter));
        Assert.True(modal.Changes.TryRead(out var edit));
        Assert.Equal(second.Id, Assert.IsType<RepositoryMemoryListItem>(edit.Item).Id);
        Assert.False(edit.Delete);
        modal.HandleKey(KeyEvent.Special(KeyCode.Delete));
        Assert.False(modal.Changes.TryRead(out _));

        // Complete the pending edit before allowing another change to the same selected identity.
        modal.CompleteChange(new([first, second with { Text = "Changed text" }], []));
        Assert.Contains("Changed text", Render(modal), StringComparison.Ordinal);
        modal.HandleKey(KeyEvent.Special(KeyCode.Delete));
        Assert.True(modal.Changes.TryRead(out var delete));
        Assert.Equal(second.Id, Assert.IsType<RepositoryMemoryListItem>(delete.Item).Id);
        Assert.True(delete.Delete);
        modal.CompleteChange(new([first], []));
        Render(modal);
        modal.HandleKey(KeyEvent.Special(KeyCode.Enter));
        Assert.True(modal.Changes.TryRead(out edit));
        Assert.Equal(first.Id, Assert.IsType<RepositoryMemoryListItem>(edit.Item).Id);
    }

    /// <summary>Cached rows retain stable identity across removal and content changes.</summary>
    [Fact]
    public static void Refresh_preserves_selection_when_cached_entries_shift_and_updates_changed_rows()
    {
        var first = Entry("First", RepositoryMemoryType.StandingPreference);
        var second = Entry("Second", RepositoryMemoryType.StandingPreference);
        var third = Entry("Third", RepositoryMemoryType.StandingPreference);
        var modal = new RepositoryMemoryModal(new([first, second, third], []), _ => CellStyle.Default, () => { }, () => { }, () => true) { CanManage = true };
        Render(modal);
        modal.HandleKey(KeyEvent.Special(KeyCode.Down));
        modal.HandleKey(KeyEvent.Special(KeyCode.Down));
        Render(modal);

        // Remove an earlier row and revise another while keeping the third memory selected.
        modal.CompleteChange(new([second with { Text = "Revised second", Revision = 2 }, third], ["New warning"]));
        var rendered = Render(modal);
        Assert.Contains("Revised second", rendered, StringComparison.Ordinal);
        Assert.Contains("New warning", rendered, StringComparison.Ordinal);
        Assert.Contains(">" + third.Id.Value.ToString("D")[..8], rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("First", rendered, StringComparison.Ordinal);
        modal.HandleKey(KeyEvent.Special(KeyCode.Enter));
        Assert.True(modal.Changes.TryRead(out var selected));
        Assert.Equal(third.Id, Assert.IsType<RepositoryMemoryListItem>(selected.Item).Id);
        modal.CompleteChange(new([second with { Text = "Revised second", Revision = 2 }, third], []));
        Assert.DoesNotContain("New warning", Render(modal), StringComparison.Ordinal);
    }

    private static AutomaticTurnSummary Summary(string text, DateTimeOffset completed)
        => new("repository", "session", Guid.NewGuid().ToString("D"), completed, "model", "v1", ManagedRepositoryMemoryKind.Decision, text, ["automatic-memory"])
        {
            Id = RepositoryMemoryId.New(),
            Revision = 1,
        };

    private static RepositoryMemoryListItem Entry(string text, RepositoryMemoryType type = RepositoryMemoryType.Situational)
        => new(RepositoryMemoryId.New(), text, RepositoryMemoryOrigin.Model, type, RepositoryMemoryOwnership.Ordinary);

    private static RepositoryMemoryModal Create(IReadOnlyList<RepositoryMemoryListItem> entries)
        => new(new(entries, []), _ => CellStyle.Default, () => { }, () => { }, () => true);

    private static string Render(RepositoryMemoryModal modal, int width = 120, int height = 35)
    {
        var cells = new CellBuffer(width, height);
        modal.Render(new BufferSurface(cells));
        return TUIKit.Testing.Snapshot.ToText(cells);
    }
}
