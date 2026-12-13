namespace Threadsmith.CoreRuntime.Tests.Runtime;

using Threadsmith.Interaction.Presentation;
using Threadsmith.Interaction.Themes;
using Threadsmith.Tui.TuiKit;
using TUIKit;
using TUIKit.Hosting;
using TUIKit.Modals;
using TUIKit.Terminal;
using TUIKit.Testing;
using Xunit;

/// <summary>Verifies dedicated toast theme roles give transient toasts visible chip backgrounds.</summary>
[Collection("TUIKit terminal")]
public static class ToastStyleTests
{
    /// <summary>Built-in themes except system define explicit toast chip backgrounds.</summary>
    [Fact]
    public static void BuiltInThemes_DefineToastChipBackgrounds()
    {
        // Arrange: the four toast roles own transient severity styling.
        PresentationTextRole[] toastRoles =
        [
            PresentationTextRole.ToastStatus,
            PresentationTextRole.ToastSuccess,
            PresentationTextRole.ToastWarning,
            PresentationTextRole.ToastError,
        ];
        var themes = BuiltInThemes.Create();

        // Act and assert: every non-system theme tints each toast role; system stays terminal-native.
        foreach (var theme in themes.Where(theme => theme.Theme.Id != "system"))
        {
            var resolver = new TuiThemeResolver(theme.Theme);
            Assert.All(toastRoles, role => Assert.NotNull(resolver.Resolve(role).Background));
        }

        var systemResolver = new TuiThemeResolver(themes.Single(theme => theme.Theme.Id == "system").Theme);
        Assert.All(toastRoles, role => Assert.Null(systemResolver.Resolve(role).Background));
    }

    /// <summary>Toast severity styling reaches rendered toast cells with its explicit background intact.</summary>
    [Theory]
    [InlineData(NotificationSeverity.Info, PresentationTextRole.ToastStatus)]
    [InlineData(NotificationSeverity.Success, PresentationTextRole.ToastSuccess)]
    [InlineData(NotificationSeverity.Warning, PresentationTextRole.ToastWarning)]
    [InlineData(NotificationSeverity.Error, PresentationTextRole.ToastError)]
    public static void NotificationOverlay_PaintsToastChipWithRoleBackground(NotificationSeverity severity, PresentationTextRole role)
    {
        // Arrange: one toast at logical time zero with the default theme's pane-composed styles.
        using var backend = new HeadlessBackend(80, 24);
        using var app = new TuiApplication(backend);
        app.Notifications.Add("Notice", severity, 0, 4000);
        var styles = new TuiKitStyles(BuiltInThemes.CreateDefault(), false);
        var cells = new CellBuffer(80, 5);

        // Act: render through the same pane-composed resolver the workspace uses for toasts.
        NotificationOverlay.Render(
            new BufferSurface(cells),
            app.Notifications,
            0,
            textRole => styles.ResolveInPane(textRole, PresentationTextRole.OutputStreamPaneRole));

        // Assert: the entire right-aligned chip, including its padding, carries the severity style.
        Assert.Contains("Notice", Snapshot.ToText(cells), StringComparison.Ordinal);
        var expected = styles.ResolveInPane(role, PresentationTextRole.OutputStreamPaneRole);
        var pane = styles.ResolveInPane(PresentationTextRole.OutputStreamPaneRole, PresentationTextRole.OutputStreamPaneRole).Background;
        Assert.NotEqual(pane, expected.Background);
        var chipColumns = Enumerable.Range(0, 80)
            .Where(column => cells.Get(column, 0).Style.Background == expected.Background)
            .ToArray();
        Assert.Equal(40, chipColumns.Length);
        Assert.Equal(Enumerable.Range(chipColumns[0], 40), chipColumns);
        Assert.All(chipColumns, column => Assert.Equal(expected, cells.Get(column, 0).Style));
        Assert.Equal(" ", cells.Get(chipColumns[0], 0).Grapheme);
        Assert.Equal(" ", cells.Get(chipColumns[^1], 0).Grapheme);

        // Suppression removes the chip colors without removing the notification text.
        var suppressed = new TuiKitStyles(BuiltInThemes.CreateDefault(), true);
        var plainCells = new CellBuffer(80, 5);
        NotificationOverlay.Render(
            new BufferSurface(plainCells),
            app.Notifications,
            0,
            textRole => suppressed.ResolveInPane(textRole, PresentationTextRole.OutputStreamPaneRole));
        Assert.Contains("Notice", Snapshot.ToText(plainCells), StringComparison.Ordinal);
        Assert.All(chipColumns, column => Assert.Equal(CellStyle.Default, plainCells.Get(column, 0).Style));
    }
}
