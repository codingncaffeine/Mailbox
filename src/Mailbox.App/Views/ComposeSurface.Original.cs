using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Mailbox.App.Theming;
using Mailbox.Core.Diagnostics;
using Mailbox.Editor;
using Mailbox.Rendering;
using AvaloniaRichEditor.Documents;

namespace Mailbox.App.Views;

/// <summary>
/// The original of a reply or a forward, carried beside the document instead of inside it.
/// </summary>
/// <remarks>
/// See <see cref="QuotedOriginal"/> for why. What is here is the half the writer sees: the
/// original under the editor, drawn by the reading pane's own control so it looks the way it did
/// when it was read, and the one button that gives it to the editor after all, for the writer who
/// wants to change it and accepts what the editor can keep of it.
/// </remarks>
public sealed partial class ComposeSurface
{
    /// <summary>The original that travels with this message as it arrived, or null.</summary>
    private QuotedOriginal? _original;

    /// <summary>What shows it. Made when there is one to show and the surface is on screen.</summary>
    private ReadingPaneBody? _originalView;

    private Grid _bodyRows = null!;
    private Border _originalBand = null!;
    private ContentControl _originalHost = null!;

    /// <summary>Whether an original is being carried as it arrived, for the harness.</summary>
    internal bool CarriesOriginal => _original is not null;

    /// <summary>
    /// The page with room under it for an original: the editor, a divider to drag, and the band
    /// the original is shown in. The lower two take no room until there is one.
    /// </summary>
    private Control WithOriginal(Control page)
    {
        var label = new TextBlock
        {
            Text = "Original message",
            VerticalAlignment = VerticalAlignment.Center,
        };
        Bind(label, TextBlock.ForegroundProperty, "reading.infobar.text.brush");

        var editText = new TextBlock { Text = "Edit Original", VerticalAlignment = VerticalAlignment.Center };
        Bind(editText, TextBlock.ForegroundProperty, "reading.infobar.text.brush");

        var edit = new Button
        {
            Content = editText,
            Height = 22,
            Padding = new Thickness(9, 0),
            BorderThickness = new Thickness(1),
            [Avalonia.Automation.AutomationProperties.NameProperty] = "Edit Original",
        };
        Bind(edit, Button.BorderBrushProperty, "border.strong.brush");
        Bind(edit, Button.BackgroundProperty, "surface.raised.brush");
        ToolTip.SetTip(edit,
            "Put the original into the message so it can be changed.\n"
            + "It is sent exactly as shown here until then; the editor keeps its words and simplifies its layout.");
        edit.Click += (_, _) => EditOriginal();

        var strip = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        strip.Children.Add(label);
        Grid.SetColumn(edit, 1);
        strip.Children.Add(edit);

        var stripBar = new Border
        {
            Child = strip,
            Padding = new Thickness(12, 5),
            BorderThickness = new Thickness(0, 0, 0, 1),
        };
        Bind(stripBar, Border.BackgroundProperty, "reading.infobar.background.brush");
        Bind(stripBar, Border.BorderBrushProperty, "border.subtle.brush");

        _originalHost = new ContentControl();

        var band = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(stripBar, Dock.Top);
        band.Children.Add(stripBar);
        band.Children.Add(_originalHost);

        _originalBand = new Border { Child = band, IsVisible = false };
        Bind(_originalBand, Border.BackgroundProperty, "reading.background.brush");

        var divider = new GridSplitter
        {
            Height = 5,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ResizeDirection = GridResizeDirection.Rows,
            Background = Brushes.Transparent,
        };

        _bodyRows = new Grid { RowDefinitions = new RowDefinitions("*,0,0") };
        _bodyRows.Children.Add(page);
        Grid.SetRow(divider, 1);
        _bodyRows.Children.Add(divider);
        Grid.SetRow(_originalBand, 2);
        _bodyRows.Children.Add(_originalBand);

        // The engine behind the pane goes when the surface leaves the screen for good and comes
        // back if it returns. Popping an inline forward out into a window is a leave and a
        // return inside one turn of the dispatcher, so the leaving is judged a turn later.
        AttachedToVisualTree += (_, _) => PresentOriginal();
        DetachedFromVisualTree += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            if (!this.IsAttachedToVisualTree()) ReleaseOriginalView();
        }, DispatcherPriority.Background);

        return _bodyRows;
    }

    /// <summary>Takes an original to carry, and shows it.</summary>
    /// <param name="answering">
    /// Whether the message answers the original rather than passing it on, which decides how
    /// the room is shared to begin with.
    /// </param>
    private void ShowOriginal(QuotedOriginal original, bool answering = false)
    {
        _original = original;

        // A forward is mostly the thing forwarded, so the words get a third and the original
        // two; an answer is mostly the answer, so they share. Either way the divider between
        // them is the writer's to move.
        _bodyRows.RowDefinitions = new RowDefinitions(answering ? "*,5,*" : "*,5,2*");
        _bodyRows.RowDefinitions[0].MinHeight = 72;
        _bodyRows.RowDefinitions[2].MinHeight = 60;
        _originalBand.IsVisible = true;

        PresentOriginal();

        if (WindowCapture.IsRequested)
        {
            Log.Info($"Harness: compose original — carried as it arrived: {original.Html.Length} characters of markup, "
                     + $"{original.Stylesheets.Count} stylesheet(s), {original.Parts.Count} part(s)"
                     + $"{(original.Indented ? ", indented" : string.Empty)}.");
        }
    }

    /// <summary>Draws the original, once there is one and somewhere to draw it.</summary>
    private void PresentOriginal()
    {
        if (_original is not { } original || !this.IsAttachedToVisualTree()) return;

        if (_originalView is null)
        {
            _originalView = new ReadingPaneBody(App.Themes, () => SendingAccount()?.Mail) { Quotation = true };
            _originalHost.Content = _originalView;
        }

        _originalView.Show(original.AsMessage(OriginalHeaderStyle(withColor: false)), original.Text);
    }

    private void ReleaseOriginalView()
    {
        if (_originalView is not { } view) return;

        _originalView = null;
        _originalHost.Content = null;
        view.Dispose();
    }

    /// <summary>Stops carrying an original, and gives its room back to the editor.</summary>
    private void DropOriginal()
    {
        if (_original is null) return;

        _original = null;
        ReleaseOriginalView();
        _originalBand.IsVisible = false;
        _bodyRows.RowDefinitions = new RowDefinitions("*,0,0");
    }

    /// <summary>
    /// The style the original's header block is written in: the face and size the message is
    /// composed in. The color goes on the wire and not on the screen, where the pane has a
    /// background of its own that a writer's ink was never chosen against.
    /// </summary>
    private string OriginalHeaderStyle(bool withColor) => EmailHtml.BaseStyle(new EmailHtmlOptions
    {
        BaseFontFamily = _font.Family,
        BaseFontPoints = _font.Points,
        BaseColour = withColor ? _font.Colour : null,
        RequestedFamily = _editorCommands.RequestedFamily,
    });

    /// <summary>
    /// Gives the original to the editor: it goes in under what has been written, as a quotation
    /// always did, and is the writer's to change from then on.
    /// </summary>
    /// <remarks>
    /// The editor keeps what its document can hold — the words, the links, the plain formatting
    /// — which is the trade the button's tip states. The header block goes in as the paragraphs
    /// it always was, and the indenting styles mark the loaded paragraphs as a quotation the
    /// same way a reply's are marked.
    /// </remarks>
    private void EditOriginal()
    {
        if (_original is not { } original) return;

        var body = MessageRenderer.Render(
            (original with { Header = string.Empty, Indented = false }).AsMessage(),
            new Mailbox.Rendering.RenderOptions { Fragment = true }).Html;

        var before = _body.Document?.Blocks.Count ?? 0;

        DropOriginal();

        _body.MoveToEnd();
        _body.InsertHtml("<p>&nbsp;</p>" + original.Header + body);
        _body.MoveToStart();

        if (_body.Document is { } document)
        {
            // Where a signature swapped in later belongs: above the quotation.
            _signatureAnchor = document.Blocks.Skip(before).FirstOrDefault();

            if (original.Indented)
            {
                var pastRule = false;
                foreach (var block in document.Blocks.Skip(Math.Max(0, before - 1)))
                {
                    if (block is DividerBlock) { pastRule = true; continue; }
                    if (pastRule && block is Paragraph paragraph) paragraph.IsQuote = true;
                }
            }
        }

        _dirty = true;
        Log.Info("Compose: the original was moved into the editor.");
        Report("The original is part of the message now and can be changed.");
        RaiseEnablementChanged();
    }

    /// <summary>
    /// Presses this file's buttons for the harness, and says what each did.
    /// </summary>
    /// <param name="what">
    /// <c>edit</c> presses Edit Original; <c>save</c> saves the message to Drafts, original and
    /// all, so a second run can open it again and ask whether it came back the way it went in.
    /// </param>
    internal async Task PoseOriginalAsync(string what)
    {
        foreach (var step in what.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var carried = CarriesOriginal;
            var blocks = _body.Document?.Blocks.Count ?? 0;

            switch (step)
            {
                case "edit":
                    EditOriginal();
                    Log.Info($"Harness: compose original — Edit Original: carried {carried}→{CarriesOriginal}, "
                             + $"document {blocks}→{_body.Document?.Blocks.Count ?? 0} block(s), "
                             + $"band {(_originalBand.IsVisible ? "shown" : "hidden")}.");
                    break;

                case "save":
                    await SaveDraftAsync();
                    Log.Info($"Harness: compose original — saved to Drafts as row {_draftId?.ToString() ?? "none"}, "
                             + $"carried {CarriesOriginal}.");
                    break;

                default:
                    Log.Info($"Harness: compose original — “{step}” is not a step.");
                    break;
            }
        }
    }
}
