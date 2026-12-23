using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Mailbox.App.Views;
using Mailbox.Contacts;
using Mailbox.Store.Pim;

namespace Mailbox.HeadlessTests;

/// <summary>
/// A recipient line as it is typed on: the list that drops under it, and what the line does with
/// an entry once it is finished.
/// </summary>
/// <remarks>
/// Typed through the window's own keyboard, because every fault this guards was in the part a
/// posed string never reaches: a list that held its entries and drew none of them, a popup the
/// theme could not find, a name that is only looked up when a key closes it.
/// </remarks>
public class RecipientLineTests
{
    private const int To = 0;

    private sealed record Line(Window Window, ComposeSurface Surface) : IDisposable
    {
        public void Type(string text)
        {
            foreach (var c in text)
            {
                Window.KeyTextInput(c.ToString());
                Dispatcher.UIThread.RunJobs();
            }
        }

        public void Press(Key key, PhysicalKey physical)
        {
            Window.KeyPress(key, RawInputModifiers.None, physical, null);
            Window.KeyRelease(key, RawInputModifiers.None, physical, null);
            Dispatcher.UIThread.RunJobs();
        }

        public string Text => Surface.HarnessFields.To;

        public void Dispose() => Window.Close();
    }

    private static Line Open()
    {
        var store = PimStore.Transient();
        var book = new ContactBook(new PimRepository(store));
        var folder = book.Default();

        book.Save(
            new Contact
            {
                Uid = "a.person@example.com",
                DisplayName = "A. Person",
                FirstName = "A.",
                LastName = "Person",
                Emails = [new ContactEmail("a.person@example.com"), new ContactEmail("a.person@example.net")],
            },
            folder.Id);

        book.Save(
            new Contact
            {
                Uid = "b.other@example.com",
                DisplayName = "B. Other",
                FirstName = "B.",
                LastName = "Other",
                Emails = [new ContactEmail("b.other@example.com")],
            },
            folder.Id);

        var surface = new ComposeSurface(Mailbox.App.App.Commands, null, book);
        var window = new Window { Width = 900, Height = 600, Content = surface };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return new Line(window, surface);
    }

    [Fact]
    public void TheListDrawsARowForEveryEntryAndLightsTheFirst()
    {
        var (open, rows) = HeadlessApp.OnUiThread(() =>
        {
            using var line = Open();
            line.Type("b");
            return (line.Surface.HarnessCompletion(To).IsOpen, line.Surface.HarnessCompletionRows(To));
        });

        Assert.True(open);
        var row = Assert.Single(rows, r => r.StartsWith("person", StringComparison.Ordinal));
        Assert.Contains("B. Other <b.other@example.com>", row, StringComparison.Ordinal);
        Assert.EndsWith("selected", row, StringComparison.Ordinal);

        // Somebody from the address book who was never written to: headed, and tall enough to read.
        Assert.Contains(rows, r => r.StartsWith("heading “Other Suggestions”", StringComparison.Ordinal));
        Assert.DoesNotContain(rows, r => r.Contains(" 0px", StringComparison.Ordinal));
    }

    [Fact]
    public void TheListFindsTheThemeItIsDrawnIn()
    {
        var lit = HeadlessApp.OnUiThread(() =>
        {
            using var line = Open();
            line.Type("b");
            return line.Surface.HarnessCompletionLit(To);
        });

        Assert.True(lit, "the highlighted row has no color: the list cannot reach the theme's brushes");
    }

    [Fact]
    public void TabTakesTheHighlightedEntryAndTheArrowsMoveIt()
    {
        var text = HeadlessApp.OnUiThread(() =>
        {
            using var line = Open();
            line.Type("a");
            line.Press(Key.Down, PhysicalKey.ArrowDown);
            line.Press(Key.Tab, PhysicalKey.Tab);
            return line.Text;
        });

        Assert.Equal("A. Person <a.person@example.net>; ", text);
    }

    [Fact]
    public void TheRowUnderThePointerIsTheOneLitAndAClickTakesIt()
    {
        var (rows, text) = HeadlessApp.OnUiThread(() =>
        {
            using var line = Open();
            line.Type("a");

            var place = line.Surface.HarnessCompletionPlace(To, 1);
            Assert.NotNull(place);
            var (surface, middle) = place.Value;

            surface.MouseMove(middle);
            Dispatcher.UIThread.RunJobs();
            var lit = line.Surface.HarnessCompletionRows(To);

            surface.MouseDown(middle, MouseButton.Left);
            surface.MouseUp(middle, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            return (lit, line.Text);
        });

        Assert.EndsWith("selected", rows.Single(r => r.Contains("a.person@example.net", StringComparison.Ordinal)), StringComparison.Ordinal);
        Assert.Single(rows, r => r.EndsWith("selected", StringComparison.Ordinal));
        Assert.Equal("A. Person <a.person@example.net>; ", text);
    }

    [Fact]
    public void AnAddressIsUnderlinedOnceASemicolonClosesIt()
    {
        var (before, after) = HeadlessApp.OnUiThread(() =>
        {
            using var line = Open();
            line.Type("someone@example.org");
            var typing = line.Surface.HarnessMarks(To);
            line.Type(";");
            return (typing, line.Surface.HarnessMarks(To));
        });

        Assert.Equal("None “someone@example.org”", before[0]);
        Assert.Equal("0 stroke(s), 0px", before[^1]);

        Assert.Equal("Recognized “someone@example.org”", after[0]);
        Assert.StartsWith("1 stroke(s), ", after[^1], StringComparison.Ordinal);
        Assert.DoesNotContain(", 0px", after[^1], StringComparison.Ordinal);
    }

    [Fact]
    public void ANameThatMeansOnePersonBecomesThatPersonWhenItIsClosed()
    {
        var text = HeadlessApp.OnUiThread(() =>
        {
            using var line = Open();
            line.Type("B. Oth");
            line.Press(Key.Escape, PhysicalKey.Escape);
            line.Type(";");
            return line.Text;
        });

        Assert.Equal("B. Other <b.other@example.com>;", text);
    }

    /// <summary>The control: two addresses answer to the name, and choosing between them is not the line's to do.</summary>
    [Fact]
    public void ANameThatCouldBeTwoAddressesIsLeftAsTyped()
    {
        var text = HeadlessApp.OnUiThread(() =>
        {
            using var line = Open();
            line.Type("A. Per");
            line.Press(Key.Escape, PhysicalKey.Escape);
            line.Type(";");
            return line.Text;
        });

        Assert.Equal("A. Per;", text);
    }

    [Fact]
    public void BackspaceBehindARecognizedEntrySelectsItAndTheNextOneDeletesIt()
    {
        var (selected, kept, gone) = HeadlessApp.OnUiThread(() =>
        {
            using var line = Open();
            line.Type("first@example.org; second@example.org; ");
            line.Press(Key.Back, PhysicalKey.Backspace);
            var selection = line.Surface.HarnessSelection(To);
            var still = line.Text;
            line.Press(Key.Back, PhysicalKey.Backspace);
            return (selection, still, line.Text);
        });

        Assert.Equal("first@example.org; second@example.org; ", kept);
        Assert.Equal((19, 39), selected);
        Assert.Equal("first@example.org; ", gone);
    }

    /// <summary>The control: a name the line could not read is edited a character at a time, as text.</summary>
    [Fact]
    public void BackspaceBehindAnythingElseDeletesOneCharacter()
    {
        var text = HeadlessApp.OnUiThread(() =>
        {
            using var line = Open();
            line.Type("nobody here; ");
            line.Press(Key.Back, PhysicalKey.Backspace);
            return line.Text;
        });

        Assert.Equal("nobody here;", text);
    }
}
