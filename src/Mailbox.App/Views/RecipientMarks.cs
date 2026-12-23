using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.VisualTree;
using Mailbox.Core.Compose;

namespace Mailbox.App.Views;

/// <summary>
/// What a recipient line says about its own entries: an entry that reads as an address is
/// underlined, the way the reference underlines a name it has resolved, and one that was
/// finished and does not read as an address gets the wavy line of something still to be put right.
/// </summary>
/// <remarks>
/// Drawn over the text box, not in it. The row's field stays the plain text box it was, which
/// is what every reader of the line — the send, the draft, Check Names, the address book —
/// already takes its text from; this lies on top, lets every click and key through, and draws
/// under the entries where the box's own layout says they are.
/// <para>
/// It is also what finishes an entry. With "Automatic name checking" on, a name is looked up the
/// moment a separator closes it and again when the field is left, and replaced by the one
/// person it can mean; and Backspace just after a recognized entry takes the whole entry, in
/// two presses — the first selects it, so nothing goes that was not seen to be going.
/// </para>
/// </remarks>
internal sealed class RecipientMarks : Control
{
    public static readonly StyledProperty<IBrush?> InkProperty =
        AvaloniaProperty.Register<RecipientMarks, IBrush?>(nameof(Ink));

    public static readonly StyledProperty<IBrush?> FaultProperty =
        AvaloniaProperty.Register<RecipientMarks, IBrush?>(nameof(Fault));

    private readonly TextBox _box;
    private readonly Func<string, bool> _isAddress;
    private readonly Func<string, string?> _resolve;
    private readonly Func<bool> _enabled;
    private readonly Func<bool> _commasSeparate;

    private TextPresenter? _presenter;
    private string _last = string.Empty;
    private bool _resolving;

    static RecipientMarks()
    {
        AffectsRender<RecipientMarks>(InkProperty, FaultProperty);
    }

    private RecipientMarks(
        TextBox box,
        Func<string, bool> isAddress,
        Func<string, string?> resolve,
        Func<bool> enabled,
        Func<bool> commasSeparate)
    {
        _box = box;
        _isAddress = isAddress;
        _resolve = resolve;
        _enabled = enabled;
        _commasSeparate = commasSeparate;
        _last = box.Text ?? string.Empty;

        IsHitTestVisible = false;
        ClipToBounds = true;

        this[!InkProperty] = new DynamicResourceExtension("compose.header.text.brush");
        this[!FaultProperty] = new DynamicResourceExtension("status.danger.brush");

        box.TextChanged += (_, _) => OnTextChanged();
        box.GotFocus += (_, _) => InvalidateVisual();
        box.LostFocus += (_, _) =>
        {
            ResolveAll();
            InvalidateVisual();
        };
        box.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.CaretIndexProperty || e.Property == BoundsProperty) InvalidateVisual();
        };
        box.TemplateApplied += (_, _) => _presenter = null;

        // Before the text box's own handler, which would take one character.
        box.AddHandler(InputElement.KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);

        // A long line scrolls inside the box, and the marks go with the text.
        box.AddHandler(ScrollViewer.ScrollChangedEvent, (_, _) => InvalidateVisual(), RoutingStrategies.Bubble);
    }

    /// <summary>
    /// Makes the marks for a recipient field. The caller lays the result over the field.
    /// </summary>
    /// <param name="isAddress">Whether an entry names a mailbox, as the send will read it.</param>
    /// <param name="resolve">The one recipient a typed name can mean, as it goes on the line, or null.</param>
    /// <param name="enabled">"Automatic name checking", read each time so a change applies at once.</param>
    /// <param name="commasSeparate">Whether a comma ends an entry.</param>
    public static RecipientMarks Attach(
        TextBox box,
        Func<string, bool> isAddress,
        Func<string, string?> resolve,
        Func<bool> enabled,
        Func<bool> commasSeparate)
    {
        ArgumentNullException.ThrowIfNull(box);
        return new RecipientMarks(box, isAddress, resolve, enabled, commasSeparate);
    }

    /// <summary>The underline's ink: the line's own.</summary>
    public IBrush? Ink
    {
        get => GetValue(InkProperty);
        set => SetValue(InkProperty, value);
    }

    /// <summary>The wavy line's ink.</summary>
    public IBrush? Fault
    {
        get => GetValue(FaultProperty);
        set => SetValue(FaultProperty, value);
    }

    /// <summary>The verdict on each entry as it stands, for the marks and for the harness.</summary>
    public IReadOnlyList<(RecipientSpan Span, RecipientMark Mark)> Current()
        => _enabled()
            ? RecipientCompletion.Marks(
                _box.Text, _box.IsFocused ? _box.CaretIndex : -1, _commasSeparate(), _isAddress)
            : [];

    /// <summary>
    /// Where each mark is drawn, in this control's own coordinates: one line for every run of an
    /// entry. Empty until the box has been laid out.
    /// </summary>
    public IReadOnlyList<(RecipientMark Mark, double Left, double Right, double Y)> Drawn()
    {
        var drawn = new List<(RecipientMark, double, double, double)>();
        var text = _box.Text ?? string.Empty;
        if (text.Length == 0) return drawn;

        _presenter ??= _box.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault();
        if (_presenter is null || _presenter.TranslatePoint(default, this) is not { } origin) return drawn;

        var layout = _presenter.TextLayout;
        if (layout.TextLines.Count == 0) return drawn;

        foreach (var (span, mark) in Current())
        {
            if (mark == RecipientMark.None) continue;

            foreach (var rect in layout.HitTestTextRange(span.Start, span.Length))
            {
                // The line the run is on gives the baseline; a recipient field has one line, but
                // nothing here depends on that.
                var top = 0.0;
                var baseline = layout.TextLines[0].Baseline;
                foreach (var line in layout.TextLines)
                {
                    if (rect.Top < top + line.Height - 0.5)
                    {
                        baseline = line.Baseline;
                        break;
                    }

                    top += line.Height;
                }

                // Two pixels under the baseline, on a whole pixel so the line is one pixel and
                // not two half-lit ones.
                var y = Math.Round(origin.Y + top + baseline + 2) + 0.5;
                drawn.Add((mark, origin.X + rect.Left, origin.X + rect.Right, y));
            }
        }

        return drawn;
    }

    public override void Render(DrawingContext context)
    {
        foreach (var (mark, left, right, y) in Drawn())
        {
            if (mark == RecipientMark.Recognized)
            {
                if (Ink is { } ink) context.DrawLine(new Pen(ink, 1), new Point(left, y), new Point(right, y));
                continue;
            }

            if (Fault is not { } fault) continue;

            // The wavy line: two pixels up, two along, two down, two along.
            var wave = new StreamGeometry();
            using (var draw = wave.Open())
            {
                draw.BeginFigure(new Point(left, y + 1), isFilled: false);
                var up = true;
                for (var x = left + 2; x < right + 2; x += 2)
                {
                    draw.LineTo(new Point(Math.Min(x, right), up ? y - 1 : y + 1));
                    up = !up;
                }

                draw.EndFigure(isClosed: false);
            }

            context.DrawGeometry(null, new Pen(fault, 1), wave);
        }
    }

    private void OnTextChanged()
    {
        var text = _box.Text ?? string.Empty;
        var before = _last;
        _last = text;
        InvalidateVisual();

        if (_resolving || !_enabled() || !_box.IsFocused) return;

        // One character more than a moment ago, and it is a separator just behind the caret: an
        // entry has been closed by hand, which is when the reference looks the name up. A paste
        // or a line set from elsewhere is looked up when the field is left, with the rest.
        var caret = _box.CaretIndex;
        if (text.Length != before.Length + 1 || caret <= 0 || caret > text.Length) return;
        if (text[caret - 1] != ';' && !(text[caret - 1] == ',' && _commasSeparate())) return;

        if (RecipientCompletion.EntryBehind(text, caret, _commasSeparate()) is { } closed) Resolve([closed]);
    }

    /// <summary>Looks up every finished entry that is not an address. For when the field is left.</summary>
    public void ResolveAll()
    {
        if (!_enabled()) return;
        Resolve(RecipientCompletion.Spans(_box.Text, _commasSeparate()));
    }

    /// <summary>
    /// Replaces each of these entries that is a name and can mean only one person, last first so
    /// the places of the earlier ones hold, and keeps the caret where it was in the text.
    /// </summary>
    private void Resolve(IReadOnlyList<RecipientSpan> spans)
    {
        var text = _box.Text ?? string.Empty;
        var caret = _box.CaretIndex;
        var changed = false;

        foreach (var span in spans.OrderByDescending(s => s.Start))
        {
            var entry = text.Substring(span.Start, span.Length);
            if (_isAddress(entry) || _resolve(entry) is not { Length: > 0 } found) continue;

            text = text[..span.Start] + found + text[(span.Start + span.Length)..];
            if (caret >= span.Start + span.Length) caret += found.Length - span.Length;
            else if (caret > span.Start) caret = span.Start + found.Length;
            changed = true;
        }

        if (!changed) return;

        _resolving = true;
        try
        {
            _box.Text = text;
            _box.CaretIndex = Math.Clamp(caret, 0, text.Length);
            _last = text;
        }
        finally
        {
            _resolving = false;
        }

        InvalidateVisual();
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Back || e.KeyModifiers != KeyModifiers.None || !_enabled()) return;
        if (_box.SelectionStart != _box.SelectionEnd) return;

        var text = _box.Text ?? string.Empty;
        var caret = _box.CaretIndex;
        if (RecipientCompletion.EntryBehind(text, caret, _commasSeparate()) is not { } behind) return;
        if (!_isAddress(text.Substring(behind.Start, behind.Length))) return;

        // Selected, not deleted: the next Backspace takes it, and anything else leaves it be.
        _box.SelectionStart = behind.Start;
        _box.SelectionEnd = caret;
        e.Handled = true;
    }
}
