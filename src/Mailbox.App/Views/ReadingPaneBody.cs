using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Mailbox.Core;
using Mailbox.Core.Diagnostics;
using Mailbox.Rendering;
using RenderOptions = Mailbox.Rendering.RenderOptions;
using Mailbox.Security;
using Mailbox.Security.OpenPgp;
using Mailbox.Security.Smime;
using Mailbox.Store;
using Mailbox.Theming;
using Mailbox.Theming.Icons;
using Mailbox.Theming.Tokens;
using MimeKit;

namespace Mailbox.App.Views;

/// <summary>
/// How a save-as-PDF ended, for a caller that has something to say about each.
/// </summary>
/// <remarks>
/// Three answers rather than a bool because two of them used to be one. Dismissing the file
/// picker and failing to write the file both returned false, and the caller told the reader the
/// message could not be written to PDF either way — an error for something the reader had just
/// chosen to do.
/// </remarks>
public enum PdfSaveResult
{
    /// <summary>The file was written.</summary>
    Saved,

    /// <summary>The reader dismissed the picker. Nothing to report.</summary>
    Cancelled,

    /// <summary>The write was attempted and did not work. Worth saying.</summary>
    Failed,
}

/// <summary>
/// The reading pane's body: the bars that say what was held back, and the message itself.
/// </summary>
/// <remarks>
/// The engine is handed a document that has already had every remote reference taken out of it,
/// so there is nothing here that decides what to allow at request time — by the time this runs,
/// the decision has been made and baked into the markup. The sanitizer's remarks say why that is the design
/// rather than a request veto.
/// <para>
/// The message is drawn by the Chromium that ships inside Mailbox (see
/// <see cref="Mailbox.App.Chromium.ChromiumRuntime"/>). Where it is not running — no sandbox to
/// be had, or asked off — the pane renders the message as text, which is what it did before the
/// renderer arrived and is better than a crash or a blank body.
/// </para>
/// </remarks>
public sealed partial class ReadingPaneBody : UserControl, IDisposable
{
    private readonly ThemeService _themes;
    private readonly Func<MailRepository?> _mail;

    private readonly StackPanel _bars = new();

    /// <summary>
    /// The message itself. Named, because what is inside it is a web engine or a block of text
    /// and neither says what it is: a reader landing here was told "custom" or nothing.
    /// </summary>
    private readonly ContentControl _surface = new()
    {
        [Avalonia.Automation.AutomationProperties.NameProperty] = "Message",
    };
    // Selectable, so a code in a message is something to copy rather than to retype.
    private readonly SelectableTextBlock _fallback = new()
    {
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(20, 16),
    };

    /// <summary>
    /// The one scroller the fallback text lives in. It used to be made anew on every showing,
    /// and a control put into a second ScrollViewer while the first still lists it as its child
    /// throws "already has a visual parent" — the second empty folder selected in a row did it.
    /// </summary>
    private readonly ScrollViewer _fallbackHost;

    /// <summary>Chromium, drawing the message; null where it is not running and text is shown.</summary>
    private Mailbox.App.Chromium.ChromiumView? _web;

    private MimeMessage? _message;
    private DkimResult? _verified;
    private string _fallbackText = string.Empty;
    private RenderedMessage? _rendered;

    /// <summary>The sender as a header field writes it, once the pane has settled which one to draw.</summary>
    private string? _fromLine;

    private RemoteImagePolicy _policy = RemoteImagePolicy.Block;

    /// <summary>The pictures fetched for the message on show, by the address the message named.</summary>
    private IReadOnlyDictionary<string, FetchedPicture> _inlined =
        new Dictionary<string, FetchedPicture>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Moves with every message shown, so a fetch that finishes after the reader has moved on
    /// is dropped rather than applied to whatever is on show by then.
    /// </summary>
    private int _picturesGeneration;

    /// <summary>
    /// Whether what this pane shows comes from somewhere the reader subscribed to — a feed —
    /// rather than from whoever chose to send it.
    /// </summary>
    /// <remarks>
    /// A feed article's pictures load without asking while "Show pictures" is on in the feeds'
    /// reading options. Holding them back protects nothing: the request that tells a sender a
    /// mail was opened tells a publisher only that its own feed, which the reader asked for, was
    /// read. Every feed reader shows them.
    /// </remarks>
    public bool SubscribedSource { get; set; }

    public ReadingPaneBody(ThemeService themes, Func<MailRepository?> mail)
    {
        _themes = themes;
        _mail = mail;
        _fallbackHost = new ScrollViewer { Content = _fallback };

        var root = new DockPanel();
        DockPanel.SetDock(_bars, Dock.Top);
        root.Children.Add(_bars);
        root.Children.Add(_surface);

        Content = root;

        _surface.Content = BuildSurface();
        WireCopy();
        _themes.Changed += (_, _) => Refresh();
    }

    /// <summary>
    /// The type size the message renders at, following the status bar's zoom.
    /// </summary>
    /// <remarks>
    /// Not the control's own <c>FontSize</c>: that is the size of the bars around the message,
    /// and zooming the message must not resize the warning above it.
    /// </remarks>
    public double MessageFontSize
    {
        get;
        set
        {
            if (Math.Abs(field - value) < 0.01) return;
            field = value;
            Refresh();
        }
    } = 14.5;

    /// <summary>
    /// Shows a message.
    /// </summary>
    /// <param name="message">
    /// The message as it arrived, or null while no account exists — there is no MIME to load
    /// then, and inventing some would be a worse lie than rendering the row's own text.
    /// </param>
    /// <param name="fallbackText">What to show when there is no message to parse.</param>
    /// <param name="verified">
    /// What checking this message's signature came to when it arrived, read from the store, or
    /// null for a message that was never checked. Passed in rather than looked up: verifying
    /// resolves a name the sender chose, and no lookup is allowed on the path that draws a
    /// message. Nothing here ever asks the network anything.
    /// </param>
    public void Show(MimeMessage? message, string fallbackText, DkimResult? verified = null,
        bool suspectedJunk = false)
    {
        _message = message;
        _fallbackText = fallbackText;
        _verified = verified;
        _suspectedJunk = suspectedJunk;

        // A new message's cryptography has not been settled, and the generation moves so that a
        // resolution still in flight for the last one is dropped when it lands.
        _crypto = null;
        _cryptoGeneration++;

        // A decision belongs to the message it was made about. Carrying "show images" from one
        // message to the next would allow a sender the reader never agreed to.
        _policy = RemoteImagePolicy.Block;
        _inlined = new Dictionary<string, FetchedPicture>(StringComparer.OrdinalIgnoreCase);
        _picturesGeneration++;

        Refresh();

        // Here rather than at each caller, so no surface that shows a message can forget to ask
        // for the pictures the reader has already agreed to.
        _ = ApplySenderPolicyAsync();
    }

    /// <summary>
    /// Whether the message on show is in the Junk folder, so the Junk Options dialog's "disable
    /// links" applies to it: the reference draws a suspected message's links inert, on the
    /// grounds that the one thing junk wants is a click.
    /// </summary>
    private bool _suspectedJunk;

    /// <summary>The sender's address, for the safe-sender decision.</summary>
    private string SenderAddress => _message?.From.Mailboxes.FirstOrDefault()?.Address ?? string.Empty;

    /// <summary>
    /// Which of our addresses this message came to, which is the one an invitation answers as.
    /// </summary>
    /// <remarks>
    /// Read off the message rather than taken from the default account: a reply from the wrong
    /// address is a reply the organizer's client cannot match to anybody it invited.
    /// </remarks>
    public string RecipientAddress
    {
        get
        {
            var ours = App.Accounts.All.Select(a => a.Account.Address).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var mine = (_message?.To.Mailboxes ?? []).Concat(_message?.Cc.Mailboxes ?? [])
                .FirstOrDefault(m => ours.Contains(m.Address));
            return mine?.Address ?? App.Accounts.All.FirstOrDefault()?.Account.Address ?? string.Empty;
        }
    }

    /// <summary>The invitation bar on show, for the harness — a capture cannot press a button.</summary>
    private InvitationBar? _invitation;

    internal InvitationBar? Invitation => _invitation;

    /// <summary>The unsubscribe bar's button, for the harness, on the same grounds.</summary>
    private Button? _unsubscribeButton;

    internal Button? UnsubscribeButton => _unsubscribeButton;

    /// <summary>Raised when Accept, Tentative or Decline was pressed; the shell sends the reply.</summary>
    public event EventHandler<InvitationBar.Answer>? InvitationAnswered;

    /// <summary>A cancelled meeting was removed from the calendar by the bar's own button.</summary>
    public event EventHandler? InvitationRemoved;

    /// <summary>
    /// The message whose parts are on screen — the decrypted one when there was one to open.
    /// </summary>
    /// <remarks>
    /// What the attachment strip reads, so the two cannot disagree: the strip used to list the
    /// envelope's parts, which for an encrypted message meant offering the ciphertext as a file to
    /// save and never offering what was actually attached inside it.
    /// </remarks>
    public MimeMessage? Carried { get; private set; }

    /// <summary>
    /// The header fields the message carried inside its own cryptography, or null when it carried none.
    /// </summary>
    /// <remarks>
    /// RFC 9788. What the shell draws its header from, and what a reply is addressed off — see
    /// <see cref="HeaderSubject"/> and <see cref="HeaderFrom"/>.
    /// </remarks>
    public ProtectedHeaders? Protected { get; private set; }

    /// <summary>The subject the pane's header should draw, or null to use the list row's.</summary>
    public string? HeaderSubject { get; private set; }

    /// <summary>The sender the pane's header should draw, or null to use the list row's.</summary>
    public string? HeaderFrom { get; private set; }

    /// <summary>Raised when the pane has settled what its header should say. The shell draws it.</summary>
    public event EventHandler? HeaderChanged;

    private void Refresh()
    {
        _bars.Children.Clear();
        _unsubscribeButton = null;

        if (_message is null)
        {
            _rendered = null;
            Carried = null;
            Protected = null;
            HeaderSubject = null;
            HeaderFrom = null;
            HeaderChanged?.Invoke(this, EventArgs.Empty);

            // A header with nothing under it is not an empty message: the server has one and it
            // has not been fetched. Say which, and offer to fetch it.
            if (HeaderOnly) _bars.Children.Add(HeaderOnlyBar());

            ShowText(_fallbackText);
            return;
        }

        if (Quotation)
        {
            RefreshQuotation(_message);
            return;
        }

        var trust = SenderTrust.Evaluate(
            _message, FamiliarDomains(), _verified,
            reportAuthentication: App.Security.ShowAuthenticationResults,
            warnDisplayNameMismatch: App.Security.WarnDisplayNameMismatch);

        if (trust.Warnings.Count > 0) _bars.Children.Add(TrustBar(trust));

        // Every warning, not just the headline the bar draws. The bar shows the loudest one, so
        // two switches that each silence a different warning look identical from a capture — and
        // "the display-name warning went and the authentication warning stayed" is exactly the
        // claim the Trust Center's rows make.
        if (Mailbox.App.Theming.WindowCapture.IsRequested)
        {
            Log.Info($"Harness: reading trust — {trust.Level}, {trust.Warnings.Count} warning(s)"
                     + (trust.Warnings.Count == 0
                         ? string.Empty
                         : ": " + string.Join(" | ", trust.Warnings.Select(w => $"{w.Level} “{w.Headline}”")))
                     + $"; authentication results {(App.Security.ShowAuthenticationResults ? "shown" : "not shown")}"
                     + $", display-name mismatch {(App.Security.WarnDisplayNameMismatch ? "warned" : "not warned")}.");
        }

        // GnuPG is a subprocess that may stop and ask the reader for a passphrase, so it is
        // settled off the dispatcher — and nothing is drawn until it has, because the header's
        // own warnings are among the things the answer decides. Every other kind of crypto stays
        // synchronous: see SignatureOf for why that is the better trade where the wait is bounded.
        if (_crypto is null && NeedsGnuPg(_message))
        {
            ShowOpening();
            _ = ResolveThroughGnuPgAsync(_message, _cryptoGeneration);
            return;
        }

        // An encrypted message is opened before anything else is decided, because what gets checked
        // and what gets rendered both depend on what was inside. The channel CVE-2026-0818
        // used was the cascade, so a decrypted part spliced into the outer document is readable by
        // the outer document's own stylesheet — what comes out is rendered *instead of* the message
        // it arrived in, never inside it.
        var opened = _crypto?.Opened ?? Decrypted(_message);

        // The header fields a protected message carries a copy of inside itself (RFC 9788). Read
        // before anything is drawn, because what the pane's header says is one of the things they
        // decide — and what is rendered too, the payload being where the body is as well.
        Protected = _crypto is { } byAgent ? byAgent.Protected : Covered(_message, opened);

        // RFC 9788 §4.5.3, a MUST: the copy of the hidden fields that an encrypted message writes into its
        // own body, for a client that could not read them anywhere else, is not drawn by a client
        // that can. The HTML half's is dropped by the sanitizer; this is the text half's.
        // Already done for a message GnuPG settled, and doing it twice hides nothing more.
        if (_crypto is null && opened.Opened && Protected is not null)
        {
            HeaderProtection.HideLegacyDisplay(Protected.Rendered);
        }

        var carrier = _crypto?.Carrier
            ?? (opened.Opened
                ? AsMessage(_message, Protected?.Rendered ?? opened.Content!, Protected)
                : _message);

        Carried = carrier;

        // The signature, when the reader has asked for either kind of crypto at all. Crypto ships
        // off, and a bar that says "signed" over a check nobody made would be worse than no
        // bar. A signature carried *inside* an encrypted packet is the packet's own — OpenPGP's
        // ordinary shape — and one carried as a MIME layer is read off whichever message the reader
        // is actually being shown.
        var signature = _crypto?.Signature
            ?? (opened.Signature is { State: not SignatureState.None } enclosed
                ? enclosed
                : SignatureOf(carrier));

        if (signature.State != SignatureState.None) _bars.Children.Add(SignatureBar(signature));

        // Which From the header draws, and whether the two of them disagree — a question that cannot
        // be answered until the signature has been, because a signature bound to the address inside
        // is what makes it worth believing over the one the transport checked.
        var spoofed = Protected is { } covered && covered.FromMismatch(_message) && !Bound(signature, covered);
        Settle(spoofed);

        // What the crypto came to, for a harness run to read back. A bar can be photographed, but
        // what it says is a claim about the store and the keyring rather than about the picture —
        // and a refusal draws no content at all, which a capture cannot tell from an empty message.
        if (Mailbox.App.Theming.WindowCapture.IsRequested
            && (opened.State != DecryptionState.None || signature.State != SignatureState.None))
        {
            Log.Info($"Harness: crypto — encryption {opened.State}, signature {signature.State}"
                + (signature.Signer.Length > 0 ? $" by {signature.Signer}" : string.Empty)
                + $"; renders {(opened.Opened ? "the decrypted content, isolated" : "the message as it arrived")}."
                + string.Concat(new[] { opened.Detail, signature.Detail }.Where(d => d.Length > 0).Select(d => " " + d)));

            LogHeaders(signature, spoofed);
        }

        // An invitation is the one bar that goes above the trust strip in the reference: it is
        // what the message is, not a caveat about it.
        if (InvitationBar.Read(_message) is { } invitation)
        {
            var bar = new InvitationBar(
                invitation,
                RecipientAddress,
                App.Pim,
                _message.From.Mailboxes.FirstOrDefault()?.Name);
            bar.Answered += (_, answer) => InvitationAnswered?.Invoke(this, answer);
            bar.Removed += (_, _) => InvitationRemoved?.Invoke(this, EventArgs.Empty);
            _bars.Children.Insert(0, bar);
            _invitation = bar;
        }
        else
        {
            _invitation = null;
        }

        // Above everything, invitation included: this is the one warning that says the message may
        // not be from who it says it is, and RFC 9788 §4.4.2 asks for it to read like a phishing warning.
        if (spoofed) _bars.Children.Insert(0, MismatchBar());

        var disableLinks = _suspectedJunk && App.MailOptions.DisableLinksInJunk;

        if (opened.State != DecryptionState.None) _bars.Children.Add(EncryptionBar(opened));

        var options = new RenderOptions
        {
            Style = Style(),
            Inlined = PictureAddresses(),
            PictureSource = Mailbox.App.Chromium.ChromiumView.Origin + "pic/",
            PrintHeader = Memo(carrier),
            DisableLinks = disableLinks,
            Isolated = opened.Opened,
            HideLegacyDisplay = opened.Opened && Protected is not null,
        };

        // `carrier` is the decrypted message when there was one, and the message itself otherwise —
        // so a refusal renders the envelope and nothing that was inside it.
        _rendered = MessageRenderer.Render(carrier, options);

        if (disableLinks) _bars.Children.Add(JunkBar());
        if (_rendered.HasRemoteContent)
        {
            // Once pictures were allowed, what is left blocked is what could not be had — a
            // tracker that did not answer, a web font, a stylesheet — and a bar saying "images
            // were blocked" over a message whose pictures are showing reads as the switch not
            // working. Only pictures that failed to arrive are worth a word.
            if (_policy == RemoteImagePolicy.Block) _bars.Children.Add(RemoteImageBar(_rendered));
            else if (_rendered.BlockedImages > 0) _bars.Children.Add(MissingImagesBar(_rendered));
        }

        // The way out of a mailing list, surfaced — but never on suspected junk, where
        // "unsubscribe" is exactly the button that confirms the address is read.
        if (!_suspectedJunk
            && UnsubscribeOffer.Parse(
                _message.Headers["List-Unsubscribe"],
                _message.Headers["List-Unsubscribe-Post"]) is { } offer)
        {
            _bars.Children.Add(UnsubscribeBar(offer));
        }

        // The plugins' bars come after the application's own, so what the application says about
        // a message always outranks an add-in. Providers answer from what they already know —
        // this is the render path, where nothing may block or ask the network — and the
        // host charges a provider that throws to its plugin rather than to the pane.
        foreach (var (plugin, contributed) in App.Plugins.InfoBarsFor(PluginSummaryNow()))
        {
            _bars.Children.Add(PluginBar(contributed));
            Log.Info($"Harness: plugin bar — {plugin}: {contributed.Text}");
        }

        Load(_rendered.Html);

        // Last, so what it reports is the pane as it finally stands rather than part-way through
        // being built. MAILBOX_READING=dump gates it.
        LogForHarness();
    }

    /// <summary>
    /// Whether what this pane shows is a quotation inside a message being written — the original
    /// under the editor of a reply or a forward — rather than a message being read.
    /// </summary>
    /// <remarks>
    /// Drawn through the same render, with the same rules about its pictures. What it leaves out
    /// is everything the pane says or offers about a message as something received: whether to
    /// trust the sender, whether it was signed, an invitation to answer, a list to leave, a
    /// plugin's remarks. None of those is a question about a quotation, and an Accept button
    /// under a forward would answer an invitation the writer is only passing on.
    /// </remarks>
    public bool Quotation { get; init; }

    private void RefreshQuotation(MimeMessage quoted)
    {
        Carried = quoted;
        Protected = null;
        HeaderSubject = null;
        HeaderFrom = null;
        _invitation = null;

        _rendered = MessageRenderer.Render(quoted, new RenderOptions
        {
            Style = Style(),
            Inlined = PictureAddresses(),
            PictureSource = Mailbox.App.Chromium.ChromiumView.Origin + "pic/",
        });

        if (_rendered.HasRemoteContent)
        {
            if (_policy == RemoteImagePolicy.Block) _bars.Children.Add(RemoteImageBar(_rendered));
            else if (_rendered.BlockedImages > 0) _bars.Children.Add(MissingImagesBar(_rendered));
        }

        if (Mailbox.App.Theming.WindowCapture.IsRequested)
        {
            Log.Info($"Harness: quotation — {_rendered.BlockedImages} picture(s) held back, "
                     + $"{_inlined.Count} fetched, shown by {(_web is null ? "the text fallback" : "the engine")}.");
        }

        Load(_rendered.Html);
    }

    /// <summary>
    /// The domains the lookalike check compares against — or none, when the Junk Options
    /// dialog's "warn me about suspicious domain names" is off, which is what turns that one
    /// warning off without touching the rest of the trust bar.
    /// </summary>
    private IEnumerable<string> FamiliarDomains()
        => App.MailOptions.WarnAboutSuspiciousDomains ? _mail()?.FamiliarDomains() ?? [] : [];

    /// <summary>
    /// The row a plugin's info-bar provider is asked about. The shell fills this beside the
    /// message when a list row is behind it; a pop-out window has only the envelope, and an
    /// empty account with zeroed ids is what "no row" honestly looks like to a plugin.
    /// </summary>
    public Mailbox.Plugins.Api.PluginMessageSummary? PluginSummary { get; set; }

    private Mailbox.Plugins.Api.PluginMessageSummary PluginSummaryNow()
        => PluginSummary ?? new(
            string.Empty, 0, 0,
            _message?.Subject ?? string.Empty,
            SenderAddress,
            _message?.Date ?? DateTimeOffset.MinValue,
            IsRead: true);

    /// <summary>One plugin's bar: its text, and the one button it may carry.</summary>
    private Control PluginBar(Mailbox.Plugins.Api.PluginInfoBar contributed)
    {
        var bar = Bar("reading.infobar.background.brush");
        var row = Row();

        var glyph = Glyph("apps");
        Grid.SetColumn(glyph, 0);
        row.Children.Add(glyph);

        var text = new TextBlock
        {
            Text = contributed.Text,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
        };
        Bind(text, TextBlock.ForegroundProperty, "reading.infobar.text.brush");
        Grid.SetColumn(text, 1);
        row.Children.Add(text);

        if (contributed is { ButtonLabel.Length: > 0, ButtonPressed: { } pressed })
        {
            var button = BarButton(contributed.ButtonLabel);
            button.Click += (_, _) => pressed();
            Grid.SetColumn(button, 2);
            row.Children.Add(button);
        }

        bar.Child = row;
        return bar;
    }

    /// <summary>The bar above a message in Junk whose links have been drawn inert.</summary>
    /// <summary>
    /// True when the row behind the pane is a header whose message has not been downloaded —
    /// Send/Receive's Download Headers wrote it, and only the reader can say it is wanted.
    /// </summary>
    public bool HeaderOnly { get; set; }

    /// <summary>Raised by the header bar's own button: fetch this one now.</summary>
    public event EventHandler? DownloadRequested;

    private Control HeaderOnlyBar()
    {
        var bar = Bar("reading.infobar.background.brush");
        var row = Row();

        var glyph = Glyph("download-headers");
        Grid.SetColumn(glyph, 0);
        row.Children.Add(glyph);

        var text = new TextBlock
        {
            Text = "Only this message's header has been downloaded. "
                   + "The message itself is still on the server.",
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
        };
        Bind(text, TextBlock.ForegroundProperty, "reading.infobar.text.brush");
        Grid.SetColumn(text, 1);
        row.Children.Add(text);

        var download = BarButton("Download");
        download.Click += (_, _) => DownloadRequested?.Invoke(this, EventArgs.Empty);
        Grid.SetColumn(download, 2);
        row.Children.Add(download);

        bar.Child = row;
        return bar;
    }

    private Control JunkBar()
    {
        var bar = Bar("reading.infobar.background.brush");
        var row = Row();

        var glyph = Glyph("junk");
        Grid.SetColumn(glyph, 0);
        row.Children.Add(glyph);

        var text = new TextBlock
        {
            Text = "This message is in the Junk Email folder, so its links have been turned off. "
                   + "Not Junk moves it back to the Inbox.",
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
        };
        Bind(text, TextBlock.ForegroundProperty, "reading.infobar.text.brush");
        Grid.SetColumn(text, 1);
        row.Children.Add(text);

        bar.Child = row;
        return bar;
    }

    /// <summary>
    /// Whether this sender's images load without asking, which is the per-sender allow list.
    /// </summary>
    private bool IsSafeSender()
        => SenderAddress.Length > 0 && (_mail()?.IsSafeSender(SenderAddress) ?? false);

    // ---- The surface -------------------------------------------------------------------------

    private Control BuildSurface()
    {
        if (!Mailbox.App.Chromium.ChromiumRuntime.IsRunning)
        {
            // Not an error: the reason was logged once, when Chromium was asked to start, and the
            // pane renders the message as text — which is what the packages say happens.
            _web = null;
            return _fallbackHost;
        }

        try
        {
            _web = new Mailbox.App.Chromium.ChromiumView(ReadingBackground());
            _web.LinkActivated += (_, uri) => OpenExternally(uri);
            _web.LoadFinished += (_, ok) =>
            {
                _loadsRan++;
                if (!ok) Log.Warn("The reading pane could not load the message.");

                // Under the dump gate only: the load has finished, so the engine can be asked
                // what it holds — which the sanitizer's own account cannot say.
                _ = ReportEngineWordsAsync(ok);
            };

            return _web;
        }
        catch (Exception ex)
        {
            Log.Warn("Chromium would not make a view; the reading pane will render text only.", ex);
            _web = null;
            return _fallbackHost;
        }
    }

    /// <summary>The pane's background, for what Chromium shows before its first frame.</summary>
    private Color ReadingBackground()
        => Color.TryParse(_themes.Tokens.GetString(TokenKeys.Reading.Background), out var colour) ? colour : Colors.Magenta;

    /// <summary>Hands a link to the desktop, which is the only thing that should follow it.</summary>
    private static void OpenExternally(Uri uri)
    {
        if (uri.Scheme is not ("http" or "https" or "mailto" or "tel" or "ftp" or "ftps"))
        {
            Log.Warn($"Refused to open a link with the '{uri.Scheme}' scheme.");
            return;
        }

        // The address here comes out of the message, which is what makes this the one that had to
        // be guarded: a link in a seeded corpus, pressed under a pose, would hand an arbitrary URL
        // to the browser of whoever was running the sweep.
        Mailbox.Core.Platform.DesktopOpen.Open(uri.ToString());
    }

    /// <summary>
    /// Lets the engine go.
    /// </summary>
    /// <remarks>
    /// The pane in the shell lives as long as the window does and never needs this. A message
    /// opened in its own window is the case that matters: double-clicking is the ordinary way to
    /// read mail, and each window builds a pane of its own with a browser behind it, which is
    /// closed here at the moment the window closes rather than whenever a collection notices.
    /// </remarks>
    public void Dispose()
    {
        if (_web is not { } web) return;

        _web = null;
        web.Close();
        if (ReferenceEquals(_surface.Content, web)) _surface.Content = null;
    }

    private int _loadsAsked;
    private int _loadsRan;

    /// <summary>Loads asked for and loads finished, for a harness run to read back.</summary>
    internal (int Asked, int Ran) LoadCount => (_loadsAsked, _loadsRan);

    /// <summary>
    /// Hands Chromium a document. A load still in flight is simply replaced: each document is
    /// served at a path of its own, so the one that finishes is always the newest.
    /// </summary>
    private void Load(string html)
    {
        if (_web is null)
        {
            ShowText(_message?.TextBody ?? _fallbackText);
            return;
        }

        // ShowText hands the surface to the text fallback — an empty selection does it, and a
        // selection cleared by a folder switch does it again — and this is the only path that
        // hands it back.
        if (!ReferenceEquals(_surface.Content, _web))
        {
            _surface.Content = _web;
            if (Mailbox.App.Theming.WindowCapture.IsRequested)
                Log.Info("Harness: reading surface — the web view takes the pane back.");
        }

        _loadsAsked++;

        // The dump run's hold, taken before the navigation so the capture cannot fire between
        // the two; released when the engine answers for what it drew.
        HoldForEngine();
        _web.Background = ReadingBackground();
        _web.Navigate(html, PicturesForEngine());
    }

    /// <summary>
    /// The address each fetched picture is written into the document under: one below the
    /// engine's own origin, so the document asks the pane and nobody else.
    /// </summary>
    /// <remarks>
    /// Named by a digest of the message's own address for it rather than written in as text: a
    /// picture written into the page as base64 costs several times its size in the page and the
    /// same again in the engine, which is what forced a cap that refused real pictures. Only the
    /// address goes in; the bytes are answered from <see cref="PicturesForEngine"/>.
    /// </remarks>
    private IReadOnlyDictionary<string, string> PictureAddresses()
        => _inlined.Keys.ToDictionary(url => url, PictureAddress, StringComparer.OrdinalIgnoreCase);

    private IReadOnlyDictionary<string, Mailbox.App.Chromium.ServedResource> PicturesForEngine()
        => _inlined.ToDictionary(
            pair => PictureAddress(pair.Key),
            pair => new Mailbox.App.Chromium.ServedResource(pair.Value.Bytes, pair.Value.Type),
            StringComparer.Ordinal);

    private static string PictureAddress(string url)
    {
        var digest = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(url.ToLowerInvariant()));
        return Mailbox.App.Chromium.ChromiumView.Origin + "pic/" + Convert.ToHexStringLower(digest.AsSpan(0, 16));
    }

    /// <summary>
    /// Scrolls the message down a screen, and says whether there was anywhere to go.
    /// </summary>
    /// <remarks>
    /// What makes Space one key rather than two in the feed reader: it means "carry on", and
    /// carrying on is more of this article until there is no more of it, then the next one. So
    /// the answer matters — a key that silently does nothing at the foot of an article is worse
    /// than no key at all.
    /// <para>
    /// Two surfaces to handle, because the pane is either a web engine or a block of text
    /// depending on what this machine has. The engine is asked in its own language and its
    /// answer awaited; the text is a ScrollViewer and is asked directly.
    /// </para>
    /// </remarks>
    public Task<bool> ScrollDownAsync() => ScrollAsync(down: true);

    /// <summary>Scrolls the message back up a screen.</summary>
    public Task<bool> ScrollUpAsync() => ScrollAsync(down: false);

    private async Task<bool> ScrollAsync(bool down)
    {
        if (ReferenceEquals(_surface.Content, _fallbackHost))
        {
            var before = _fallbackHost.Offset.Y;

            if (down) _fallbackHost.PageDown();
            else _fallbackHost.PageUp();

            return Math.Abs(_fallbackHost.Offset.Y - before) > 0.5;
        }

        return _web is { } web && await web.ScrollPageAsync(down);
    }

    private void ShowText(string text)
    {
        _fallback.Text = text;
        _fallback.FontSize = MessageFontSize;
        Bind(_fallback, TextBlock.ForegroundProperty, "reading.infobar.text.brush");

        if (_web is not null && !ReferenceEquals(_surface.Content, _fallbackHost))
        {
            _surface.Content = _fallbackHost;
            if (Mailbox.App.Theming.WindowCapture.IsRequested)
                Log.Info("Harness: reading surface — the text fallback takes the pane.");
        }
    }

    /// <summary>
    /// What a printed copy says above the message, in the reference's Memo style.
    /// </summary>
    /// <remarks>
    /// Built here because the engine cannot see the pane's own header — that is Avalonia chrome,
    /// and printing without this produces a page of body text with nothing saying who sent it.
    /// <para>
    /// The sender and the subject are whatever the pane itself settled on, protected header fields
    /// included: a printed copy that disagreed with the window it was printed from would be the
    /// worse of the two to have on paper.
    /// </para>
    /// </remarks>
    private PrintHeader Memo(MimeMessage message) => new(
        _fromLine ?? message.From.ToString(),
        message.Date.ToLocalTime().ToString("dddd, d MMMM yyyy HH:mm"),
        message.To.ToString(),
        HeaderSubject ?? message.Subject ?? string.Empty)
    {
        Cc = message.Cc.Count > 0 ? message.Cc.ToString() : null,
    };

    /// <summary>The document's colours and type, resolved from the active theme.</summary>
    private RenderStyle Style() => new(
        _themes.Tokens.GetString(TokenKeys.Reading.Background),
        _themes.Tokens.GetString(TokenKeys.Text.Primary),
        _themes.Tokens.GetString(TokenKeys.Text.Link),
        _themes.Tokens.GetString(TokenKeys.Text.Secondary),
        _themes.Tokens.GetString(TokenKeys.Typography.ContentFamily),
        MessageFontSize);

    // ---- The bars ----------------------------------------------------------------------------

    /// <summary>
    /// What checking this message's signature came to, or nothing when both switches are off.
    /// </summary>
    /// <remarks>
    /// The store is the machine's own, whichever kind: a key is trusted because this machine trusts
    /// it, never because the message carried it. Nothing is imported here at all.
    /// <para>
    /// The two are asked in turn rather than chosen between, because which one a message wants is
    /// the message's own business — and each answers only for the shape it recognises, so a
    /// <c>multipart/signed</c> naming the other's protocol falls straight through.
    /// </para>
    /// <para>
    /// <b>On the dispatcher on purpose.</b> This is disk plus crypto per signed message, and it
    /// stays synchronous because the verdict gates what the header says before anything is
    /// drawn: a signature bound to the inner From is what decides whether the display-name
    /// warning fires at all. Rendered first and settled later, a spoofed From would stand
    /// unwarned for the length of the check — a worse trade than the stall, which is bounded,
    /// local and paid only when a crypto switch is on and the message is actually signed.
    /// </para>
    /// </remarks>
    private static SignatureReport SignatureOf(MimeMessage message)
    {
        if (App.Security.Smime && SmimeVerification.IsSigned(message))
        {
            try
            {
                using var context = CryptoStores.Certificates();
                return SmimeVerification.Verify(message, context);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Data.Common.DbException)
            {
                // No certificate store to check against is not a verdict about the message.
                Log.Warn("The certificate store could not be opened.", ex);
                return new SignatureReport(
                    SignatureState.Unknown, string.Empty, "The certificate store could not be opened.");
            }
        }

        if (App.Security.OpenPgp && PgpVerification.IsSigned(message))
        {
            try
            {
                using var context = CryptoStores.KeyRing();
                return PgpVerification.Verify(message, context);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn("The OpenPGP keyring could not be opened.", ex);
                return new SignatureReport(
                    SignatureState.Unknown, string.Empty, "The OpenPGP keyring could not be opened.");
            }
        }

        return SignatureReport.Unsigned;
    }

    /// <summary>
    /// Opens an encrypted message, when the reader has asked for that kind of crypto at all.
    /// </summary>
    private static DecryptionReport Decrypted(MimeMessage message)
    {
        if (App.Security.Smime && SmimeDecryption.IsEncrypted(message))
        {
            try
            {
                using var context = CryptoStores.Certificates();
                return SmimeDecryption.Open(message, context);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Data.Common.DbException)
            {
                Log.Warn("The certificate store could not be opened.", ex);
                return new DecryptionReport(
                    DecryptionState.Failed, null, "The certificate store could not be opened.");
            }
        }

        if (App.Security.OpenPgp && PgpDecryption.IsEncrypted(message))
        {
            try
            {
                // So whatever comes back wanting a passphrase is this message's own, and the bar
                // does not offer to unlock a key the message before it needed.
                CryptoStores.Passphrases.Clear();

                using var context = CryptoStores.KeyRing();
                return PgpDecryption.Open(message, context);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn("The OpenPGP keyring could not be opened.", ex);
                return new DecryptionReport(
                    DecryptionState.Failed, null, "The OpenPGP keyring could not be opened.");
            }
        }

        return DecryptionReport.Unencrypted;
    }

    /// <summary>
    /// The decrypted entity as a message of its own, which is what gets rendered.
    /// </summary>
    /// <remarks>
    /// A message rather than a bare entity because the renderer picks a body part out of a
    /// message — and a message of its own rather than the original with its body swapped, so
    /// nothing of the outer document can reach what was inside.
    /// <para>
    /// The header fields are the protected ones where the message carried its own and the envelope's
    /// where it did not, which is what RFC 9788 §4 asks for and what makes a reply to one of these
    /// go to the right people. A reply is built from this message, so this is the one place that
    /// decision has to be made.
    /// </para>
    /// </remarks>
    private static MimeMessage AsMessage(
        MimeMessage envelope, MimeEntity content, ProtectedHeaders? covered)
        => HeaderProtection.Addressed(envelope, covered, content);

    /// <summary>
    /// The header fields inside the cryptography, when the reader has asked for cryptography at all.
    /// </summary>
    /// <remarks>
    /// Switched off means switched off: nothing has checked a signature, so a copy of a subject
    /// taken out of a body nobody verified is worth less than the one the list already shows.
    /// </remarks>
    private static ProtectedHeaders? Covered(MimeMessage message, DecryptionReport opened)
    {
        if (!App.Security.Smime && !App.Security.OpenPgp) return null;

        var content = opened.Opened ? opened.Content : message.Body;
        return content is null ? null : HeaderProtection.Read(message, content, opened.Opened);
    }

    /// <summary>Settles what the pane's own header should say, and tells the shell to draw it.</summary>
    private void Settle(bool spoofed)
    {
        if (Protected is not { } covered || _message is null)
        {
            HeaderSubject = null;
            HeaderFrom = null;
            _fromLine = null;
            HeaderChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        HeaderSubject = covered.Value("Subject");

        // RFC 9788 §4.4.3: where the two disagree and nothing binds a signature to the address inside, what
        // gets drawn is the address the transport authenticated. The protected one is the attacker's
        // half in that case, and drawing it would make header protection a way to dress up a spoof.
        _fromLine = (spoofed ? null : covered.Value("From")) ?? _message.From.ToString();
        HeaderFrom = Display(_fromLine);

        HeaderChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>A sender as the pane's header writes it: the name they chose, or their address.</summary>
    private static string Display(string value)
        => InternetAddressList.TryParse(value, out var list)
            && list.Mailboxes.FirstOrDefault() is { } who
            ? (who.Name is { Length: > 0 } name ? name : who.Address)
            : value;

    /// <summary>
    /// Whether a signature vouches for the address inside the message.
    /// </summary>
    /// <remarks>
    /// RFC 9788 §4.4.1.2 defines the opposite — "no valid and correctly bound signature" — as no signature, a
    /// broken one, or a valid one the reader sees no binding between and the protected From. This
    /// application's verifiers only ever report <see cref="SignatureState.Valid"/> for a signature
    /// whose certificate or key names the address it claims, so the binding is a comparison of two
    /// addresses rather than a second trust decision.
    /// </remarks>
    private static bool Bound(SignatureReport signature, ProtectedHeaders covered)
    {
        if (signature.State != SignatureState.Valid) return false;
        if (covered.Value("From") is not { } inner) return false;

        return InternetAddressList.TryParse(inner, out var list)
            && list.Mailboxes.Any(
                m => string.Equals(m.Address, signature.Signer, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>What a harness run reads back about the header fields, there being no bar for most of it.</summary>
    private void LogHeaders(SignatureReport signature, bool spoofed)
    {
        if (Protected is not { } covered) return;

        var held = signature.State == SignatureState.Valid;
        var confidential = covered.ConfidentialFields;

        Log.Info(
            $"Harness: header protection — {covered.Intent}"
            + (covered.Stated ? " (stated)" : " (inferred from the message's shape)")
            + $", subject \"{covered.Value("Subject")}\" is {covered.ProtectionOf("Subject", held)}"
            + $", {covered.Fields.Count} fields carried, "
            + (confidential.Count > 0 ? "kept back: " + string.Join(", ", confidential) : "none kept back")
            + (spoofed ? "; the From inside does not match the envelope's and nothing binds it." : "."));
    }

    /// <summary>The bar over an encrypted message, in the four states opening one comes to.</summary>
    /// <remarks>
    /// <b>Unprotected has no way past it</b>, which is the point of the state. The content exists —
    /// it decrypted — and it is not behind this bar, not behind a Details button and not behind a
    /// warning a reader can dismiss: a "show it anyway" is the bug the warning is about, and
    /// Thunderbird's wording is the model for saying so plainly.
    /// </remarks>
    private Control EncryptionBar(DecryptionReport report)
    {
        var alarm = report.State is DecryptionState.Failed or DecryptionState.Unprotected;
        var bar = Bar(alarm ? "reading.infobar.warning.background.brush" : "reading.infobar.background.brush");

        // Locked is two situations wearing one state: the key is not here, or it is here and shut.
        // Only the second is something the reader can do anything about, and the vault knows which —
        // it records every key it was asked for and had no answer to.
        var shut = report.State == DecryptionState.Locked && CryptoStores.Passphrases.Wanted.Count > 0;

        var text = new TextBlock
        {
            Text = report.State switch
            {
                DecryptionState.Opened => "This message was encrypted.",
                DecryptionState.Locked when shut =>
                    "This message is encrypted to a key on this computer that is locked.",
                DecryptionState.Locked => "This message is encrypted to a key this computer has not got.",
                DecryptionState.Unprotected => "Mailbox will not show this message: nothing proves it "
                                               + "arrived the way it was sent.",
                _ => "This message is encrypted and could not be opened.",
            },
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };

        Bind(text, TextBlock.ForegroundProperty, "reading.infobar.text.brush");
        Grid.SetColumn(text, 1);

        var glyph = Glyph(report.State == DecryptionState.Opened ? "shield" : "warning");
        Grid.SetColumn(glyph, 0);

        var grid = Row();
        grid.Children.Add(glyph);
        grid.Children.Add(text);

        // The one action a bar over an encrypted message offers, and only for the one state where
        // there is anything to do. Nothing here ever offers to show content that did not open —
        // Unprotected in particular has no way past it, that being the point of the state.
        if (shut)
        {
            var unlock = BarButton("Unlock");
            unlock.Click += async (_, _) => await UnlockAsync();
            Grid.SetColumn(unlock, 2);
            grid.Children.Add(unlock);
        }
        else if (report.Detail.Length > 0)
        {
            var details = BarButton("Details");
            details.Click += async (_, _) => await ExplainAsync("About this message", report.Detail);
            Grid.SetColumn(details, 2);
            grid.Children.Add(details);
        }

        bar.Child = grid;
        return bar;
    }

    /// <summary>
    /// Asks for the passphrase the last attempt wanted, and draws the message again if it is given.
    /// </summary>
    /// <remarks>
    /// Drawn again rather than patched: the decision about what to render depends on what came out
    /// of the packet, so the whole pass runs over the now-openable message rather than a decrypted
    /// part being pushed into a view built for a refusal.
    /// </remarks>
    private async Task UnlockAsync()
    {
        var wanted = CryptoStores.Passphrases.Wanted;
        if (wanted.Count == 0 || TopLevel.GetTopLevel(this) is not Window owner) return;

        using var keys = CryptoStores.KeyRing();
        if (await PassphraseDialog.UnlockAsync(owner, keys, CryptoStores.Passphrases, wanted)) Refresh();
    }


    /// <summary>
    /// The bar over a message whose two From fields disagree.
    /// </summary>
    /// <remarks>
    /// RFC 9788 §4.4.2 asks for a warning comparable to the one a client gives about phishing, and
    /// for both addresses to be shown, which is why this names them rather than saying that
    /// something is wrong. RFC 9788 §10.1 is the attack it is about: a message whose protected From says one
    /// person and whose envelope — the part the transport authenticated with DKIM or SPF — says
    /// another. Without this, header protection would be a way to make a spoof look better than an
    /// ordinary one, and the address drawn above is deliberately the transport's for the same reason.
    /// </remarks>
    private Control MismatchBar()
    {
        var bar = Bar("reading.infobar.warning.background.brush");

        var inside = Protected?.Value("From") ?? string.Empty;
        var outside = _message?.From.ToString() ?? string.Empty;

        var text = new TextBlock
        {
            Text = "This message says inside itself that it is from " + inside
                   + ", and arrived saying it is from " + outside
                   + ". Nothing proves which is true, so Mailbox shows the second.",
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };

        Bind(text, TextBlock.ForegroundProperty, "reading.infobar.text.brush");
        Grid.SetColumn(text, 1);

        var glyph = Glyph("warning");
        Grid.SetColumn(glyph, 0);

        var grid = Row();
        grid.Children.Add(glyph);
        grid.Children.Add(text);

        bar.Child = grid;
        return bar;
    }

    /// <summary>
    /// The line the reference draws over a signed message, in the four states the security design asks for.
    /// </summary>
    /// <remarks>
    /// A mismatch is not folded into either of the other two: it is the attack, and it reads as
    /// its own sentence. Nothing here offers a way to see the content "anyway" — Thunderbird's
    /// wording is the model, and a button that dismisses the warning is the bug it warns about.
    /// </remarks>
    private Control SignatureBar(SignatureReport signature)
    {
        var alarm = signature.State is SignatureState.Invalid or SignatureState.Mismatched;
        var bar = Bar(alarm ? "reading.infobar.warning.background.brush" : "reading.infobar.background.brush");

        var headline = signature.State switch
        {
            SignatureState.Valid => $"Signed by {signature.Signer}.",
            SignatureState.Mismatched => "This message is signed by somebody other than its sender.",
            SignatureState.Invalid => "This message's signature does not hold.",
            _ => "This message is signed in a way Mailbox cannot check.",
        };

        var text = new TextBlock
        {
            Text = headline,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };

        Bind(text, TextBlock.ForegroundProperty, "reading.infobar.text.brush");
        Grid.SetColumn(text, 1);

        var glyph = Glyph(alarm ? "warning" : signature.State == SignatureState.Valid ? "shield" : "info");
        Grid.SetColumn(glyph, 0);

        var grid = Row();
        grid.Children.Add(glyph);
        grid.Children.Add(text);

        if (signature.Detail.Length > 0)
        {
            var details = BarButton("Details");
            details.Click += async (_, _) => await ExplainAsync("About this signature", signature.Detail);
            Grid.SetColumn(details, 2);
            grid.Children.Add(details);
        }

        bar.Child = grid;
        return bar;
    }

    private Control TrustBar(SenderTrust trust)
    {
        var bar = Bar(trust.Level == TrustLevel.Alarm
            ? "reading.infobar.warning.background.brush"
            : "reading.infobar.background.brush");

        var text = new TextBlock
        {
            Text = trust.Headline,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Bind(text, TextBlock.ForegroundProperty, "reading.infobar.text.brush");
        Grid.SetColumn(text, 1);

        var glyph = Glyph(trust.Level == TrustLevel.Alarm ? "warning" : "info");
        Grid.SetColumn(glyph, 0);

        var details = BarButton("Details");
        details.Click += async (_, _) => await ExplainAsync(
            "About this sender",
            string.Join("\n\n", trust.Warnings.Select(w => $"{w.Headline}\n{w.Detail}")));
        Grid.SetColumn(details, 2);

        var grid = Row();
        grid.Children.Add(glyph);
        grid.Children.Add(text);
        grid.Children.Add(details);

        bar.Child = grid;
        return bar;
    }

    /// <summary>
    /// The three-way bar: block, allow once, always allow this sender.
    /// </summary>
    /// <remarks>
    /// Blocking is not one of the buttons because it is what has already happened. The bar
    /// exists to offer the two ways out of it, and to say what was held back.
    /// </remarks>
    private Control RemoteImageBar(RenderedMessage rendered)
    {
        var bar = Bar("reading.infobar.background.brush");

        var count = rendered.BlockedImages;
        var hosts = rendered.Hosts.Count;

        // "Report the hosts a message tried to contact." Off leaves the blocking exactly where it
        // was and stops naming what was blocked — so the bar still says content was held back,
        // without the host count, and offers no list to open.
        var naming = App.Security.ReportTrackerHosts;

        var text = new TextBlock
        {
            Text = count > 0
                ? $"{Images(count)} in this message {(count == 1 ? "was" : "were")} blocked"
                  + (naming ? $", from {Hosts(hosts)}." : ".")
                : naming
                    ? $"This message asked for content from {Hosts(hosts)}, which was blocked."
                    : "This message asked for content from the network, which was blocked.",
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Bind(text, TextBlock.ForegroundProperty, "reading.infobar.text.brush");
        Grid.SetColumn(text, 1);

        var glyph = Glyph("tracker");
        Grid.SetColumn(glyph, 0);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };

        var once = BarButton("Show images");
        once.Click += async (_, _) => await AllowOnceAsync();
        actions.Children.Add(once);

        if (SenderAddress.Length > 0)
        {
            var always = BarButton("Always from this sender");
            always.Click += async (_, _) => await AlwaysAllowAsync();
            actions.Children.Add(always);
        }

        if (naming)
        {
            var report = BarButton("Details");
            report.Click += async (_, _) => await ExplainAsync(
                "Blocked content",
                "This message tried to load content from:\n\n"
                + string.Join("\n", rendered.Hosts.Select(h => "  • " + h))
                + "\n\nA remote image is how a sender finds out that a message was opened, when, "
                + "and roughly from where.");
            actions.Children.Add(report);
        }

        Grid.SetColumn(actions, 2);

        var grid = Row();
        grid.Children.Add(glyph);
        grid.Children.Add(text);
        grid.Children.Add(actions);

        bar.Child = grid;
        return bar;
    }

    /// <summary>The mailing-list bar: one sentence, one button, and the answer said in place.</summary>
    private Control UnsubscribeBar(UnsubscribeOffer offer)
    {
        var bar = Bar("reading.infobar.background.brush");

        var text = new TextBlock
        {
            Text = "This message came from a mailing list.",
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Bind(text, TextBlock.ForegroundProperty, "reading.infobar.text.brush");
        Grid.SetColumn(text, 1);

        var glyph = Glyph("mail");
        Grid.SetColumn(glyph, 0);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var unsubscribe = BarButton("Unsubscribe");
        unsubscribe.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this) is not Window owner) return;

            unsubscribe.IsEnabled = false;
            var said = await Unsubscriber.ActAsync(owner, offer, SenderAddress);
            unsubscribe.IsEnabled = said is null;

            // The bar's own sentence carries the outcome — the pane may be in a window whose
            // status bar is the shell's, three metres of screen away.
            if (said is { } outcome)
            {
                text.Text = outcome;
                Log.Info($"Harness: unsubscribe bar — “{outcome}”");
            }
        };
        actions.Children.Add(unsubscribe);
        _unsubscribeButton = unsubscribe;
        Grid.SetColumn(actions, 2);

        var grid = Row();
        grid.Children.Add(glyph);
        grid.Children.Add(text);
        grid.Children.Add(actions);

        bar.Child = grid;
        Log.Info($"Harness: unsubscribe bar shown — mailto {offer.Mailto.Count}, web {offer.Web.Count}, "
                 + $"one-click {(offer.OneClick is null ? "no" : "yes")}.");
        return bar;
    }

    /// <summary>After pictures were allowed: the ones that did not come, and a way to try again.</summary>
    private Control MissingImagesBar(RenderedMessage rendered)
    {
        var bar = Bar("reading.infobar.background.brush");

        var count = rendered.BlockedImages;
        var text = new TextBlock
        {
            Text = $"{Images(count)} could not be downloaded.",
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Bind(text, TextBlock.ForegroundProperty, "reading.infobar.text.brush");
        Grid.SetColumn(text, 1);

        var glyph = Glyph("tracker");
        Grid.SetColumn(glyph, 0);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var again = BarButton("Try again");
        again.Click += async (_, _) => await AllowOnceAsync();
        actions.Children.Add(again);

        if (App.Security.ReportTrackerHosts)
        {
            var hosts = rendered.Blocked.Where(b => b.Kind == BlockedResourceKind.Image)
                .Select(b => b.Host).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var report = BarButton("Details");
            report.Click += async (_, _) => await ExplainAsync(
                "Images not downloaded",
                "These hosts did not send a picture:\n\n"
                + string.Join("\n", hosts.Select(h => "  • " + h))
                + "\n\nThe reason for each is in the log.");
            actions.Children.Add(report);
        }

        Grid.SetColumn(actions, 2);

        var grid = Row();
        grid.Children.Add(glyph);
        grid.Children.Add(text);
        grid.Children.Add(actions);

        bar.Child = grid;
        return bar;
    }

    private static string Images(int count) => count == 1 ? "One image" : $"{count} images";

    private static string Hosts(int count) => count == 1 ? "one host" : $"{count} hosts";

    private async Task AllowOnceAsync()
    {
        if (_rendered is null) return;

        var generation = _picturesGeneration;
        _policy = RemoteImagePolicy.AllowOnce;
        var fetched = await RemoteImages.FetchAsync(_rendered.Blocked);

        // The reader moved to another message while this one's pictures were on their way. Its
        // own fetch is under way or done; landing this one on top would replace that message's
        // pictures with these, which match none of its addresses — so it showed none.
        if (generation != _picturesGeneration) return;

        // Added to what is already here: Try Again asks only for what failed the first time.
        var merged = new Dictionary<string, FetchedPicture>(_inlined, StringComparer.OrdinalIgnoreCase);
        foreach (var (url, picture) in fetched) merged[url] = picture;

        _inlined = merged;
        Refresh();
    }

    private async Task AlwaysAllowAsync()
    {
        if (SenderAddress.Length == 0) return;

        _mail()?.AddSafeSender(SenderAddress, DateTimeOffset.UtcNow);
        await AllowOnceAsync();
    }

    /// <summary>
    /// Loads images without asking: for a sender already on the safe list, and for everyone when
    /// the Trust Center's "Don't download pictures automatically in messages" is off.
    /// </summary>
    /// <remarks>
    /// Here rather than on the render path, because the network is forbidden anywhere a message is
    /// drawn — the render blocks everything, and this is the pass afterwards that asks for what
    /// the reader has agreed to. The fetch is Mailbox's own client either way; what the switch
    /// decides is whether it runs unprompted.
    /// </remarks>
    public async Task ApplySenderPolicyAsync()
    {
        if (_rendered is not { HasRemoteContent: true } || _policy != RemoteImagePolicy.Block) return;

        var subscribed = SubscribedSource && App.MailOptions.FeedPictures;
        var automatic = subscribed || !App.Security.BlockRemotePictures;
        if (!automatic && !IsSafeSender()) return;

        if (Mailbox.App.Theming.WindowCapture.IsRequested)
        {
            Log.Info("Harness: reading images — loading without asking "
                     + $"({(subscribed ? "a feed the reader subscribed to" : automatic ? "pictures are not held back" : "the sender is on the safe list")}).");
        }

        await AllowOnceAsync();
    }

    /// <summary>
    /// The tracker report, from the ribbon rather than from the bar.
    /// </summary>
    /// <remarks>
    /// The same detail either way. A reader who has put the command on their ribbon should not
    /// have to find the bar to reach what it says, and a message with nothing blocked should
    /// say so rather than opening an empty list.
    /// </remarks>
    public async Task ShowTrackerReportAsync()
    {
        // The switch this command is the whole point of. Said rather than shown empty: a report
        // that has been turned off and a message that reached for nothing are different answers.
        if (!App.Security.ReportTrackerHosts)
        {
            await ExplainAsync(
                "Blocked content",
                "Reporting the hosts a message tried to contact is switched off.\n\n"
                + "Turn “Report the hosts a message tried to contact” back on under "
                + "File › Options › Trust Center to see them. Blocking is unaffected "
                + "either way.");
            return;
        }

        if (_rendered is not { HasRemoteContent: true } rendered)
        {
            await ExplainAsync("Blocked content", "This message asked for nothing from the network.");
            return;
        }

        await ExplainAsync(
            "Blocked content",
            "This message tried to load content from:\n\n"
            + string.Join("\n", rendered.Hosts.Select(h => "  • " + h)));
    }

    /// <summary>What the sending domain's own checks said, from the ribbon.</summary>
    public async Task ShowAuthenticationAsync()
    {
        if (_message is null) return;

        // Everything reported, whatever the Trust Center's reading-pane switch says: that one
        // governs what the pane volunteers, and this was asked for by the press.
        var trust = SenderTrust.Evaluate(_message, _mail()?.FamiliarDomains() ?? [], _verified);
        var results = trust.Authentication;

        // Two kinds of evidence, and which is which is the useful part. The signature was
        // checked here, against the bytes in the store. Everything else is a server's word.
        var detail = trust.Verified is { WasChecked: true } local
            ? "Checked here, against the message as it was received:\n"
              + $"  Signature (DKIM): {Says(local.Verdict)}"
              + (local.SigningDomain is { Length: > 0 } signer ? $"\n  Signed by: {signer}" : string.Empty)
            : "This message's signature has not been checked here. That is the case for mail "
              + "received before the check existed, mail that carries no signature, and mail "
              + "collected with no resolver to hand.";

        detail += "\n\n" + (results.WasChecked
            ? "Reported by the server that delivered it:\n"
              + $"  DKIM: {Says(results.Dkim)}\n  SPF: {Says(results.Spf)}\n"
              + $"  DMARC: {Says(results.Dmarc)}"
              + (results.SigningDomain is { Length: > 0 } d ? $"\n  Signed by: {d}" : string.Empty)
            : "The server that delivered this message recorded no authentication results, "
              + "which is ordinary for mail sent directly rather than through a provider.");

        if (trust.Warnings.Count > 0)
        {
            detail += "\n\n" + string.Join("\n\n",
                trust.Warnings.Select(w => $"{w.Headline}\n{w.Detail}"));
        }

        await ExplainAsync("Message authentication", detail);
    }

    /// <summary>A verdict in words rather than in the vocabulary of a specification.</summary>
    private static string Says(AuthVerdict verdict) => verdict switch
    {
        AuthVerdict.Pass => "passed",
        AuthVerdict.Fail => "failed",
        AuthVerdict.SoftFail => "failed, but the domain does not insist",
        AuthVerdict.Neutral => "neither passed nor failed",
        AuthVerdict.Error => "could not be checked",
        _ => "not checked",
    };

    /// <summary>
    /// Prints: the message is laid out by Chromium into a PDF, and the desktop's own print
    /// dialog opens over it, with the printers installed on the system to choose from. Nothing
    /// to do when the message is rendering as text.
    /// </summary>
    /// <remarks>
    /// Off screen, Chromium has no print dialog of its own to show, and Avalonia has none to
    /// offer, so the dialog is the desktop portal's (<see cref="PortalPrint"/>). This used to
    /// hand the PDF to the desktop's PDF viewer and leave the printing to it, which put a
    /// document viewer where the reader expected a print dialog.
    /// </remarks>
    public bool Print()
    {
        if (_web is not { } web) return false;

        _ = PrintThroughDesktopAsync(web);
        return true;
    }

    private async Task PrintThroughDesktopAsync(Mailbox.App.Chromium.ChromiumView web)
    {
        var folder = Path.Combine(Path.GetTempPath(), "mailbox-print");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, Suggested());

        if (await web.PrintToPdfAsync(path))
        {
            Log.Info($"Print: the message is laid out ({new FileInfo(path).Length} bytes).");
            await PortalPrint.PrintOrOpenAsync(TopLevel.GetTopLevel(this), _message?.Subject ?? "Message", path);
        }
        else
        {
            Log.Warn("The message could not be laid out for printing.");
        }
    }

    /// <summary>
    /// Writes the message to a PDF the reader chooses, through Chromium's own printer.
    /// </summary>
    /// <remarks>
    /// The same Memo layout a printed copy gets: the print stylesheet is part of the document,
    /// so paper and PDF cannot drift apart.
    /// </remarks>
    public async Task<PdfSaveResult> PrintToPdfAsync()
    {
        if (_web is not { } web) return PdfSaveResult.Failed;
        if (TopLevel.GetTopLevel(this) is not { } top) return PdfSaveResult.Failed;

        var path = MainWindow.HarnessSavePath("pdf");
        if (path is null)
        {
            var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Save as PDF",
                SuggestedFileName = Suggested(),
                DefaultExtension = "pdf",
            });

            path = file?.TryGetLocalPath();
        }

        // Told apart from a failure: changing your mind is not an error, and reporting it as one
        // is how "This message could not be written to PDF." used to greet a plain Cancel. The
        // four Save As exports beside this one already say nothing when their picker is dismissed.
        if (path is null) return PdfSaveResult.Cancelled;

        if (await web.PrintToPdfAsync(path))
        {
            Log.Info($"Wrote a message to PDF ({new FileInfo(path).Length} bytes).");
            return PdfSaveResult.Saved;
        }

        Log.Warn("Could not write the message to PDF.");
        return PdfSaveResult.Failed;
    }

    /// <summary>A file name from the subject, with what a file system will not take removed.</summary>
    private string Suggested()
    {
        var subject = _message?.Subject;
        if (string.IsNullOrWhiteSpace(subject)) return "message.pdf";

        var clean = new string([.. subject.Where(c => !Path.GetInvalidFileNameChars().Contains(c))]);
        return (clean.Length > 60 ? clean[..60] : clean).Trim() + ".pdf";
    }

    private async Task ExplainAsync(string title, string detail)
    {
        // What the explanation says, before it is shown. Every Details button on every bar ends
        // here, and a modal a capture cannot answer meant the only read-back was a photograph of
        // a dialog — so "the tracker report named three hosts" and "it said the report is switched
        // off" were the same evidence.
        if (Mailbox.App.Theming.WindowCapture.IsRequested)
        {
            Log.Info($"Harness: reading explains — “{title}”: "
                     + detail.ReplaceLineEndings(" ").Replace("  ", " ", StringComparison.Ordinal).Trim());
        }

        if (TopLevel.GetTopLevel(this) is Window window)
        {
            await Confirm.AskAsync(window, title, detail, "Close", destructive: false);
        }
    }

    // ---- Building blocks ---------------------------------------------------------------------

    private Border Bar(string background)
    {
        var bar = new Border
        {
            Padding = new Thickness(14, 8),
            BorderThickness = new Thickness(0, 0, 0, 1),
        };
        Bind(bar, Border.BackgroundProperty, background);
        Bind(bar, Border.BorderBrushProperty, "border.subtle.brush");
        return bar;
    }

    private static Grid Row()
        => new() { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };

    private Control Glyph(string icon)
    {
        var glyph = new TextBlock
        {
            Text = IconGlyphs.GetOrEmpty(icon, 16),
            FontFamily = IconFont.Family,
            FontSize = 14,
            Margin = new Thickness(0, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Bind(glyph, TextBlock.ForegroundProperty, "accent.rest.brush");
        return glyph;
    }

    private Button BarButton(string label)
    {
        var text = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center };
        Bind(text, TextBlock.ForegroundProperty, "reading.infobar.text.brush");

        var button = new Button
        {
            Content = text,
            Height = 22,
            Padding = new Thickness(9, 0),
            Margin = new Thickness(8, 0, 0, 0),
            BorderThickness = new Thickness(1),
        };
        Bind(button, BorderBrushProperty, "border.strong.brush");
        Bind(button, BackgroundProperty, "surface.raised.brush");
        return button;
    }

    private static void Bind(AvaloniaObject target, AvaloniaProperty property, string key)
        => target[!property] = new DynamicResourceExtension(key);
}
