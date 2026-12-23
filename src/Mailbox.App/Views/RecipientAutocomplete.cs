using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.VisualTree;
using Mailbox.Core.Compose;

namespace Mailbox.App.Views;

/// <summary>
/// The Auto-Complete List under a recipient line: as an entry is typed, the names it could be
/// drop down beneath the field, and one is taken with the arrow keys and Enter, Tab or a click.
/// </summary>
/// <remarks>
/// A popup rather than a control of its own, attached to the plain text box the address row
/// already has, so the row keeps its rule and its measurements. The arithmetic on the line —
/// which entry the caret is in, how it is swapped — is <see cref="RecipientCompletion"/> in
/// Core, tested without a window; what is here is the part that needs one.
/// <para>
/// The list is offered, never imposed: nothing is inserted until something is chosen, the
/// popup takes no focus, and Escape or typing on past it leaves the line exactly as typed. The
/// highlighted suggestion carries a ✕ where it is a remembered address, because the commonest
/// complaint about this feature anywhere is an old or misspelt address that will not go away.
/// </para>
/// <para>
/// It is drawn the way the reference draws it. An address that was only ever written to is one
/// plain line, the name and the address as they would go on the line. Somebody in the address
/// book is a disc with their initials, the name, and the address under it, and when there is
/// anybody like that the list is headed: the people written to before, then everybody else who
/// matches. The row the keys or the pointer are on takes the theme's selection color.
/// </para>
/// <para>
/// The rows are laid out here, in a plain panel. The list box this used to be came out with no
/// height under the popup: it opened six pixels tall, a white line under the field, while
/// reporting itself open with every entry in it.
/// </para>
/// </remarks>
internal sealed class RecipientAutocomplete
{
    /// <summary>How many plain rows the list shows before it scrolls.</summary>
    private const double MaxListHeight = 372;

    private const double DiscSize = 32;

    private readonly TextBox _box;
    private readonly Func<string, IReadOnlyList<RecipientSuggestion>> _suggest;
    private readonly Action<string> _forget;
    private readonly Func<bool> _enabled;
    private readonly Func<bool> _commasSeparate;
    private readonly Popup _popup;
    private readonly StackPanel _rows = new();
    private readonly ScrollViewer _scroll;

    private IReadOnlyList<RecipientSuggestion> _asked = [];
    private IReadOnlyList<RecipientSuggestion> _entries = [];
    private readonly List<(Border Row, Control? Remove)> _drawn = [];
    private int _selected = -1;

    private static void Bind(AvaloniaObject target, AvaloniaProperty property, string key)
        => target[!property] = new DynamicResourceExtension(key);

    private RecipientAutocomplete(
        TextBox box,
        Func<string, IReadOnlyList<RecipientSuggestion>> suggest,
        Action<string> forget,
        Func<bool> enabled,
        Func<bool> commasSeparate)
    {
        _box = box;
        _suggest = suggest;
        _forget = forget;
        _enabled = enabled;
        _commasSeparate = commasSeparate;

        _scroll = new ScrollViewer
        {
            Content = _rows,
            MaxHeight = MaxListHeight,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Focusable = false,
        };

        var frame = new Border
        {
            Child = _scroll,
            BorderThickness = new Thickness(1),
            MinWidth = 320,
            Padding = new Thickness(0, 2),
        };
        Bind(frame, Border.BackgroundProperty, "surface.overlay.brush");
        Bind(frame, Border.BorderBrushProperty, "border.subtle.brush");

        _popup = new Popup
        {
            PlacementTarget = box,
            Placement = PlacementMode.BottomEdgeAlignedLeft,
            IsLightDismissEnabled = true,
            // A click that dismisses the list is still a click: on Subject it goes to Subject.
            OverlayDismissEventPassThrough = true,
            Child = frame,
        };
        // As wide as the field, so the list lines up under the writing line it belongs to.
        _popup.Bind(Layoutable.WidthProperty, new Binding("Bounds.Width") { Source = box });

        // Tunnelled, so the arrow keys and Enter are taken here before the text box acts on
        // them — but only while the list is showing; with it closed they are the text box's.
        box.AddHandler(InputElement.KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        box.TextChanged += (_, _) => Refresh();
        box.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.CaretIndexProperty && _popup.IsOpen) Refresh();
        };
        box.LostFocus += (_, _) => Close();
        box.DetachedFromVisualTree += (_, _) => Close();
    }

    /// <summary>
    /// Attaches the list to a recipient field.
    /// </summary>
    /// <param name="suggest">Entries for what has been typed so far.</param>
    /// <param name="forget">Removes an entry — the ✕ on a suggestion.</param>
    /// <param name="enabled">The Options page's switch, read each time so a change applies at once.</param>
    /// <param name="commasSeparate">Whether a comma ends an entry, from the same page.</param>
    public static RecipientAutocomplete Attach(
        TextBox box,
        Func<string, IReadOnlyList<RecipientSuggestion>> suggest,
        Action<string> forget,
        Func<bool> enabled,
        Func<bool> commasSeparate)
    {
        ArgumentNullException.ThrowIfNull(box);
        return new RecipientAutocomplete(box, suggest, forget, enabled, commasSeparate);
    }

    /// <summary>
    /// The popup itself, which the caller puts in the same panel as the field.
    /// </summary>
    /// <remarks>
    /// It has to be somewhere in the window. Left an orphan, as it once was, nothing in it can
    /// find the theme: every brush it asks for comes back empty, and the list opens white in
    /// every theme with no highlight to follow.
    /// </remarks>
    public Control Host => _popup;

    /// <summary>True while suggestions are showing.</summary>
    public bool IsOpen => _popup.IsOpen;

    /// <summary>How many entries the last refresh offered.</summary>
    public int Offered { get; private set; }

    /// <summary>What it is offering, in order, as one line each, for the harness.</summary>
    public IReadOnlyList<string> Describe()
        => [.. _entries.Select(e => $"{e.DisplayName}|{e.Address}|{e.Detail}|{e.Insert}")];

    /// <summary>
    /// What is drawn, top to bottom, headings included, with the height each row came out at.
    /// A row of no height is a list nobody can read, whatever it says it holds.
    /// </summary>
    public IReadOnlyList<string> DescribeDrawn()
        =>
        [
            .. _rows.Children.Select(child => child switch
            {
                TextBlock heading => $"heading “{heading.Text}” {heading.Bounds.Height:0}px",
                Border row when row.Tag is int index && index < _entries.Count
                    => $"{(_entries[index].Known ? "person" : "plain")} “{_entries[index].Insert}” "
                       + $"{row.Bounds.Height:0}px{(index == _selected ? " selected" : string.Empty)}",
                _ => child.GetType().Name,
            }),
        ];

    /// <summary>
    /// True when the highlighted row has a brush that paints something. The highlight is the
    /// theme's, and a list the theme does not reach has a highlighted row that looks like the rest.
    /// </summary>
    public bool HighlightIsDrawn
        => _selected >= 0 && _selected < _drawn.Count
           && _drawn[_selected].Row.Background is ISolidColorBrush { Color.A: > 0 };

    /// <summary>
    /// The surface a suggestion is drawn on and the middle of its row there, so a test can
    /// point at it the way a hand does. Null when there is no such row on screen.
    /// </summary>
    public (TopLevel Surface, Point Middle)? PlaceOf(int index)
    {
        if (index < 0 || index >= _drawn.Count) return null;

        var row = _drawn[index].Row;
        if (TopLevel.GetTopLevel(row) is not { } surface) return null;

        return row.TranslatePoint(new Point(row.Bounds.Width / 3, row.Bounds.Height / 2), surface) is { } middle
            ? (surface, middle)
            : null;
    }

    /// <summary>Re-reads the line and shows, updates or hides the list accordingly.</summary>
    public void Refresh()
    {
        // Only under a field that is being typed in. A line filled in from elsewhere — a reply's
        // recipients, a name looked up as the field was left — is not somebody asking.
        if (!_enabled() || !_box.IsFocused)
        {
            Close();
            return;
        }

        var (_, entry) = RecipientCompletion.CurrentEntry(_box.Text, _box.CaretIndex, _commasSeparate());
        if (!RecipientCompletion.WantsSuggestions(entry))
        {
            Close();
            return;
        }

        var entries = _suggest(entry);
        Offered = entries.Count;
        if (entries.Count == 0)
        {
            Close();
            return;
        }

        // The caret moving along the same entry asks again and gets the same answer; the rows
        // and the highlight are kept, or an arrow key would be undone by the caret it moved.
        if (!_popup.IsOpen || !entries.SequenceEqual(_asked)) Draw(entries);
        if (!_popup.IsOpen) _popup.IsOpen = true;
    }

    public void Close()
    {
        if (_popup.IsOpen) _popup.IsOpen = false;
    }

    /// <summary>Lays the entries out: remembered addresses first, under headings when anybody is a person.</summary>
    private void Draw(IReadOnlyList<RecipientSuggestion> entries)
    {
        // Remembered addresses lead whatever order they arrived in, so each heading has one
        // run of rows under it. The order within each half is the caller's.
        _asked = entries;
        _entries = [.. entries.Where(e => e.CanForget), .. entries.Where(e => !e.CanForget)];
        _rows.Children.Clear();
        _drawn.Clear();

        var headed = _entries.Any(e => e.Known);
        var recent = _entries.Count(e => e.CanForget);

        for (var i = 0; i < _entries.Count; i++)
        {
            if (headed && i == 0 && recent > 0) _rows.Children.Add(Heading("Recent People"));
            if (headed && i == recent) _rows.Children.Add(Heading("Other Suggestions"));

            var (row, remove) = Row(_entries[i], i);
            _rows.Children.Add(row);
            _drawn.Add((row, remove));
        }

        _selected = -1;
        Select(0);
        _scroll.Offset = default;
    }

    private static TextBlock Heading(string text)
    {
        var heading = new TextBlock
        {
            Text = text,
            FontWeight = FontWeight.SemiBold,
            Margin = new Thickness(8, 5, 8, 3),
        };
        Bind(heading, TextBlock.ForegroundProperty, "text.link.brush");
        return heading;
    }

    /// <summary>Moves the highlight, and the ✕ with it.</summary>
    private void Select(int index)
    {
        if (index == _selected || index < 0 || index >= _drawn.Count) return;

        if (_selected >= 0 && _selected < _drawn.Count)
        {
            _drawn[_selected].Row.Background = Brushes.Transparent;
            if (_drawn[_selected].Remove is { } old) old.IsVisible = false;
        }

        _selected = index;
        Bind(_drawn[index].Row, Border.BackgroundProperty, "state.selected.brush");
        if (_drawn[index].Remove is { } remove) remove.IsVisible = true;
    }

    /// <summary>Puts the chosen entry on the line in place of what was being typed.</summary>
    private void Accept(RecipientSuggestion entry)
    {
        var (text, caret) = RecipientCompletion.Replace(
            _box.Text, _box.CaretIndex, entry.Insert, _commasSeparate());

        Close();
        _box.Text = text;
        _box.CaretIndex = caret;
    }

    private void Forget(RecipientSuggestion entry)
    {
        _forget(entry.Address);
        _asked = [];
        Refresh();
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (!_popup.IsOpen) return;

        var chosen = _selected >= 0 && _selected < _entries.Count ? _entries[_selected] : null;

        switch (e.Key)
        {
            case Key.Down:
                Move(+1);
                e.Handled = true;
                break;
            case Key.Up:
                Move(-1);
                e.Handled = true;
                break;
            case Key.Enter:
            case Key.Tab:
                if (chosen is not null)
                {
                    Accept(chosen);
                    e.Handled = true;
                }
                break;
            case Key.Escape:
                Close();
                e.Handled = true;
                break;
            // Delete takes the highlighted address out of the list, as the ✕ does — but only
            // with nothing after the caret, where the key has no text of its own to delete.
            case Key.Delete:
                if (chosen is { CanForget: true } && _box.CaretIndex >= (_box.Text?.Length ?? 0)
                    && _box.SelectionStart == _box.SelectionEnd)
                {
                    Forget(chosen);
                    e.Handled = true;
                }
                break;
        }
    }

    private void Move(int by)
    {
        var count = _drawn.Count;
        if (count == 0) return;

        Select(((_selected + by) % count + count) % count);
        _drawn[_selected].Row.BringIntoView();
    }

    /// <summary>
    /// One suggestion. A person is a disc, a name and an address under it; an address that was
    /// only ever written to is the one line it would put on the recipient line.
    /// </summary>
    private (Border Row, Control? Remove) Row(RecipientSuggestion entry, int index)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };

        var content = entry.Known ? Person(entry) : Plain(entry);
        Grid.SetColumn(content, 0);
        grid.Children.Add(content);

        // Only what came from the Auto-Complete List can be taken out of it: the ✕ empties a
        // cache, and it is not how somebody is removed from the address book.
        Button? remove = null;
        if (entry.CanForget)
        {
            var cross = new Avalonia.Controls.Shapes.Path
            {
                Data = Geometry.Parse("M 0,0 L 9,9 M 9,0 L 0,9"),
                StrokeThickness = 1.4,
                Width = 9,
                Height = 9,
            };
            Bind(cross, Shape.StrokeProperty, "text.primary.brush");

            remove = new Button
            {
                Content = cross,
                Width = 30,
                Padding = default,
                VerticalAlignment = VerticalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Focusable = false,
                IsVisible = false,
            };
            remove.Classes.Add("plain");
            Avalonia.Automation.AutomationProperties.SetName(remove, "Remove from the Auto-Complete List");
            ToolTip.SetTip(remove, "Remove from the Auto-Complete List");
            remove.Click += (_, e) =>
            {
                e.Handled = true;
                Forget(entry);
            };
            Grid.SetColumn(remove, 1);
            grid.Children.Add(remove);
        }

        var row = new Border
        {
            Child = grid,
            Background = Brushes.Transparent,
            Tag = index,
        };

        // The pointer moves the same highlight the arrow keys do, so there is one row lit and
        // never two — and only when it really moved, or a list opening under a resting pointer
        // would take the highlight off the best guess.
        row.PointerMoved += (_, _) => Select(index);

        // A click on the row itself is a choice. Handled on release rather than press, so
        // the ✕ — a button, which acts on release — is not pre-empted by the row under it.
        row.PointerReleased += (_, e) =>
        {
            if (e.Source is Visual source && remove is not null
                && (ReferenceEquals(source, remove) || remove.IsVisualAncestorOf(source)))
            {
                return;
            }

            Accept(entry);
            e.Handled = true;
        };

        return (row, remove);
    }

    private static Control Plain(RecipientSuggestion entry)
    {
        var line = new TextBlock
        {
            Text = entry.Insert,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 5, 8, 5),
        };
        Bind(line, TextBlock.ForegroundProperty, "text.primary.brush");
        return line;
    }

    private static Control Person(RecipientSuggestion entry)
    {
        var initials = new TextBlock
        {
            Text = RecipientCompletion.Initials(entry.DisplayName, entry.Address),
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Bind(initials, TextBlock.ForegroundProperty, "people.avatar.text.brush");

        var disc = new Border
        {
            Width = DiscSize,
            Height = DiscSize,
            CornerRadius = new CornerRadius(DiscSize / 2),
            Child = initials,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Bind(disc, Border.BackgroundProperty, "people.avatar.brush");

        var name = new TextBlock
        {
            Text = entry.DisplayName.Length > 0 ? entry.DisplayName : entry.Address,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        Bind(name, TextBlock.ForegroundProperty, "text.primary.brush");

        // Under the name: the address, or for a distribution list how many people it puts on
        // the line — a name that silently means nine people is one somebody sends to by mistake.
        var under = new TextBlock
        {
            Text = entry.Address.Length > 0 && entry.DisplayName.Length > 0 ? entry.Address : entry.Detail,
            FontSize = 11,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        Bind(under, TextBlock.ForegroundProperty, "text.secondary.brush");

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 1 };
        text.Children.Add(name);
        if (under.Text is { Length: > 0 }) text.Children.Add(under);

        var person = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            Margin = new Thickness(8, 5, 8, 5),
        };
        Grid.SetColumn(disc, 0);
        Grid.SetColumn(text, 1);
        text.Margin = new Thickness(9, 0, 0, 0);
        person.Children.Add(disc);
        person.Children.Add(text);
        return person;
    }
}
