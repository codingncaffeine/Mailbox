using Avalonia.Controls;
using Mailbox.App.Views;
using Mailbox.Core.Settings;

namespace Mailbox.HeadlessTests;

/// <summary>
/// The kept size and place of the main window, read back when it opens.
/// </summary>
public class ShellWindowMemoryTests
{
    /// <summary>
    /// A place left on a monitor that has since been moved or unplugged is on no screen. The
    /// window must still open, at the kept size and centered, rather than fail to start.
    /// </summary>
    [Fact]
    public void AKeptPlaceOnNoScreenOpensTheWindowCentered()
    {
        var outcome = HeadlessApp.OnUiThread(() =>
        {
            var settings = SettingsStore.Transient();
            settings.Set(ShellWindowState.Key, "900,700,-50000,-50000,0");
            var window = new Window { MinWidth = 400, MinHeight = 300 };

            var screens = window.Screens?.All.Count ?? 0;
            var maximized = ShellWindowMemory.Attach(window, settings);
            return (screens, maximized, window.Width, window.Height, window.WindowStartupLocation);
        });

        Assert.True(outcome.screens > 0, "The headless platform reports no screen, so the place is never checked.");
        Assert.False(outcome.maximized);
        Assert.Equal(900, outcome.Width);
        Assert.Equal(700, outcome.Height);
        Assert.Equal(WindowStartupLocation.CenterScreen, outcome.WindowStartupLocation);
    }
}
