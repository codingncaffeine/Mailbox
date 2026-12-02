using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Platform.Storage;
using Mailbox.Core.Diagnostics;
using Mailbox.Rendering;
using Mailbox.Theming;
using Mailbox.Theming.Tokens;

namespace Mailbox.App.Views;

/// <summary>
/// A folder as a printable list, with the print and PDF buttons over it.
/// </summary>
/// <remarks>
/// Its own window rather than the reading pane, which is showing a message the reader has not
/// asked to lose. Same engine and same stylesheet as everything else that reaches paper, so
/// what is on screen here is what comes out of the printer.
/// </remarks>
public sealed class PrintPreviewWindow : Window
{
    private readonly Mailbox.App.Chromium.ChromiumView? _web;
    private readonly string _title;
    private readonly string _fileName;
    private bool _saveOffered;
    private bool _printPosed;

    public PrintPreviewWindow(ThemeService themes, string folder, IReadOnlyList<TableRow> rows)
        : this(themes, folder, RenderTable(themes, folder, rows))
    {
    }

    /// <summary>The list style's document, built before the window so the one ctor renders both.</summary>
    private static string RenderTable(ThemeService themes, string folder, IReadOnlyList<TableRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        return TablePrint.Render(folder, rows, Style(themes), DateTimeOffset.Now);
    }

    private static RenderStyle Style(ThemeService themes)
    {
        ArgumentNullException.ThrowIfNull(themes);
        return new RenderStyle(
            themes.Tokens.GetString(TokenKeys.Reading.Background),
            themes.Tokens.GetString(TokenKeys.Text.Primary),
            themes.Tokens.GetString(TokenKeys.Text.Link),
            themes.Tokens.GetString(TokenKeys.Text.Secondary),
            themes.Tokens.GetString(TokenKeys.Typography.ContentFamily),
            13);
    }

    /// <summary>
    /// The calendar on paper: the days on show in the style the arrangement asks for.
    /// </summary>
    /// <remarks>
    /// Through <see cref="CalendarPrint"/> and then the same engine everything else printed here
    /// goes through, so a printed week comes off the stylesheet a printed message does.
    /// </remarks>
    public static PrintPreviewWindow ForCalendar(
        ThemeService themes,
        CalendarPrintStyle kind,
        DateOnly from,
        DateOnly to,
        IReadOnlyList<PrintedAppointment> items)
    {
        var title = CalendarPrint.Title(kind, from, to);
        return new PrintPreviewWindow(
            themes, title, CalendarPrint.Render(kind, from, to, items, Style(themes), DateTimeOffset.Now));
    }

    /// <summary>
    /// A message that has not been sent — the compose window's draft — in the Memo style a
    /// received message prints in. The Sent line is left empty, because it has not been.
    /// </summary>
    public static PrintPreviewWindow ForMessage(ThemeService themes, MimeKit.MimeMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        var subject = string.IsNullOrWhiteSpace(message.Subject) ? "Untitled" : message.Subject;
        var header = new PrintHeader(message.From.ToString(), string.Empty, message.To.ToString(), subject)
        {
            Cc = message.Cc.Count > 0 ? message.Cc.ToString() : null,
        };

        var rendered = MessageRenderer.Render(message, new RenderOptions { Style = Style(themes), PrintHeader = header });
        return new PrintPreviewWindow(themes, subject, rendered.Html);
    }

    /// <summary>
    /// Opens the Save as PDF step as soon as the page has loaded: the compose window's Print to
    /// PDF, which has no page of its own to lay the draft out in.
    /// </summary>
    public bool SaveOnLoad { get; set; }

    /// <summary>A note or any other small document: the same window over ready-made markup.</summary>
    public static PrintPreviewWindow ForText(ThemeService themes, string title, string text)
    {
        var style = Style(themes);
        var body = System.Net.WebUtility.HtmlEncode(text ?? string.Empty).Replace("\n", "<br>", StringComparison.Ordinal);
        var html = $"<!doctype html><html><head><meta charset=\"utf-8\"></head>"
                   + $"<body style=\"background:{style.Background};color:{style.Foreground};"
                   + $"font-family:{style.FontFamily};font-size:13px;margin:24px\">"
                   + $"<h3>{System.Net.WebUtility.HtmlEncode(title)}</h3><p>{body}</p></body></html>";
        return new PrintPreviewWindow(themes, title, html);
    }

    private PrintPreviewWindow(ThemeService themes, string folder, string html)
    {
        ArgumentNullException.ThrowIfNull(themes);
        ArgumentNullException.ThrowIfNull(html);

        Title = $"Print — {folder}";
        _title = folder;
        _fileName = FileNameOf(folder);
        Width = 820;
        Height = 720;
        CanResize = true;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var root = new DockPanel();

        var bar = Toolbar();
        DockPanel.SetDock(bar, Dock.Top);
        root.Children.Add(bar);

        if (Mailbox.App.Chromium.ChromiumRuntime.IsRunning)
        {
            var background = Avalonia.Media.Color.TryParse(
                themes.Tokens.GetString(TokenKeys.Reading.Background), out var colour) ? colour : Avalonia.Media.Colors.Magenta;
            _web = new Mailbox.App.Chromium.ChromiumView(background);

            // Said in the log, because a capture of an off-screen engine is not the place to
            // check that a preview rendered.
            _web.LoadFinished += (_, ok) =>
            {
                Log.Info(ok ? $"Print preview: {html.Length} characters." : "The print preview would not load.");
                if (ok && SaveOnLoad && !_saveOffered)
                {
                    _saveOffered = true;
                    Avalonia.Threading.Dispatcher.UIThread.Post(() => _ = SaveAsync());
                }

                // Harness only: MAILBOX_PREVIEW_PRINT=1 presses this window's Print... once the
                // page is in, so the preview's own hand-over to the print dialog can be read back.
                if (ok && Mailbox.App.Theming.WindowCapture.IsRequested
                       && Environment.GetEnvironmentVariable("MAILBOX_PREVIEW_PRINT") == "1" && !_printPosed)
                {
                    _printPosed = true;
                    Avalonia.Threading.Dispatcher.UIThread.Post(() => _ = PrintAsync());
                }
            };
            root.Children.Add(_web);

            // The same reason the message window releases its own: a preview holds a whole
            // browser, and printing twice should not cost two.
            var engine = _web;
            Closed += (_, _) => engine.Close();
        }
        else
        {
            root.Children.Add(new TextBlock
            {
                Text = "This list cannot be printed: no web engine is available.",
                Margin = new Thickness(20),
            });
        }

        DialogChrome.Apply(this, root);

        _web?.Navigate(html);
    }

    private Control Toolbar()
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(12, 10),
        };

        var print = new Button { Content = "Print...", Padding = new Thickness(12, 4) };
        print.Click += async (_, _) => await PrintAsync();
        row.Children.Add(print);

        var pdf = new Button { Content = "Save as PDF...", Padding = new Thickness(12, 4) };
        pdf.Click += async (_, _) => await SaveAsync();
        row.Children.Add(pdf);

        return row;
    }

    private async Task SaveAsync()
    {
        if (_web is null) return;
        if (TopLevel.GetTopLevel(this) is not { } top) return;

        var path = MainWindow.HarnessSavePath("pdf");
        if (path is null)
        {
            var file = await top.StorageProvider.SaveFilePickerAsync(new()
            {
                Title = "Save as PDF",
                SuggestedFileName = _fileName,
                DefaultExtension = "pdf",
            });

            path = file?.TryGetLocalPath();
        }

        if (path is null) return;

        if (await _web.PrintToPdfAsync(path)) Log.Info($"Print preview: wrote “{_title}” to PDF ({new FileInfo(path).Length} bytes).");
        else Log.Warn("Could not write the page to PDF.");
    }

    /// <summary>
    /// Prints through the desktop: the page becomes a PDF and the desktop's own print dialog
    /// opens over it, with the system's printers in it. An off-screen engine has no print
    /// dialog of its own to show.
    /// </summary>
    private async Task PrintAsync()
    {
        if (_web is null) return;

        var folder = Path.Combine(Path.GetTempPath(), "mailbox-print");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, _fileName);

        if (await _web.PrintToPdfAsync(path)) await PortalPrint.PrintOrOpenAsync(this, _title, path);
        else Log.Warn("The list could not be laid out for printing.");
    }

    /// <summary>The page's title as a file name, with what a file system will not take removed.</summary>
    private static string FileNameOf(string title)
    {
        var clean = new string([.. (title ?? string.Empty).Where(c => !Path.GetInvalidFileNameChars().Contains(c))]).Trim();
        if (clean.Length > 60) clean = clean[..60].Trim();
        return (clean.Length == 0 ? "print" : clean) + ".pdf";
    }

    private static void Bind(AvaloniaObject target, AvaloniaProperty property, string key)
        => target[!property] = new DynamicResourceExtension(key);
}
