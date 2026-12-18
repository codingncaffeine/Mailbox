using AvaloniaRichEditor.Documents;
using Mailbox.Editor;
using Mailbox.Rendering;
using MimeKit;

namespace Mailbox.Tests;

/// <summary>
/// An HTML message that is forwarded or replied to is quoted as the message it was.
/// </summary>
/// <remarks>
/// The fault these pin: a forward or a reply loaded its original into the compose editor, whose
/// document holds paragraphs and simple tables, and what was sent was what the editor had kept —
/// every layout table a bordered grid, no pictures, no stylesheet. The original now travels
/// beside the document, and each test here is one property of that which a recipient would see
/// broken.
/// </remarks>
public class ForwardOriginalTests
{
    private const string Markup = """
        <html><head><title>Collection schedule</title>
        <style>.title{color:#CC0000;font-size:22px} @import url(https://fonts.example/a.css);</style>
        </head>
        <body bgcolor="#F2F2F2" style="margin:0">
        <table width="600" cellpadding="0" cellspacing="0" border="0" align="center" bgcolor="#FFFFFF">
        <tr><td class="title" style="padding:12px 20px" onclick="steal()">Holiday schedule</td></tr>
        <tr><td><img src="https://cdn.example/banner.png" width="400" alt="Banner"></td></tr>
        <tr><td><img src="cid:logo@example.com" width="80" alt="Logo"></td></tr>
        <tr><td><a href="https://example.com/more">Read more</a></td></tr>
        </table>
        <script>steal()</script>
        </body></html>
        """;

    private static MimeMessage Original(string html = Markup, bool withText = true)
    {
        var builder = new BodyBuilder { HtmlBody = html };
        if (withText) builder.TextBody = "Holiday schedule\nRead more";

        var logo = builder.LinkedResources.Add("logo.png", [0x89, 0x50, 0x4E, 0x47, 1, 2, 3, 4], new ContentType("image", "png"));
        logo.ContentId = "logo@example.com";

        var message = new MimeMessage { Subject = "Holiday schedule", Body = builder.ToMessageBody() };
        message.From.Add(MailboxAddress.Parse("\"Public Works\" <works@example.org>"));
        message.To.Add(MailboxAddress.Parse("you@example.com"));
        message.Date = new DateTimeOffset(2026, 12, 18, 7, 23, 0, TimeSpan.Zero);
        return message;
    }

    private static ReplyDraft Forward(MimeMessage original, QuoteStyle style = QuoteStyle.Include, bool plain = false)
        => Reply.Build(original, ReplyKind.Forward, new ReplyOptions { Style = style, PlainText = plain });

    private static string Sent(ReplyDraft draft, string words = "FYI")
    {
        var document = new FlowDocument();
        var paragraph = new Paragraph();
        paragraph.Inlines.Add(new Run { Text = words });
        document.Blocks.Add(paragraph);

        return EmailHtml.Serialize(document, new EmailHtmlOptions
        {
            Trailing = draft.Original!.Markup("font-family:Calibri;font-size:11pt"),
            TrailingStylesheets = draft.Original.Stylesheets,
        });
    }

    // ---- What is carried -------------------------------------------------------------------

    /// <summary>The layout table keeps every attribute that makes it a layout table.</summary>
    [Fact]
    public void TheOriginalsTablesKeepTheirOwnAttributes()
    {
        var original = Forward(Original()).Original;

        Assert.NotNull(original);
        Assert.Contains(
            "<table width=\"600\" cellpadding=\"0\" cellspacing=\"0\" border=\"0\" align=\"center\" bgcolor=\"#FFFFFF\">",
            original.Html, StringComparison.Ordinal);
        Assert.Contains("style=\"padding:12px 20px\"", original.Html, StringComparison.Ordinal);
    }

    /// <summary>A remote picture is named where the original named it, for the recipient's client to decide about.</summary>
    [Fact]
    public void ARemotePictureKeepsItsAddress()
    {
        var original = Forward(Original()).Original!;

        Assert.Contains("src=\"https://cdn.example/banner.png\"", original.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("data:image", original.Html, StringComparison.Ordinal);
    }

    /// <summary>A picture the message carried keeps its reference, and its part is named to travel with it.</summary>
    [Fact]
    public void ACarriedPictureKeepsItsReferenceAndItsPart()
    {
        var message = Original();
        var original = Forward(message).Original!;

        Assert.Contains("src=\"cid:logo@example.com\"", original.Html, StringComparison.Ordinal);

        var part = Assert.Single(original.Parts);
        Assert.Equal("logo@example.com", part.ContentId);
    }

    /// <summary>The stylesheet is kept, apart from the markup, with what fetches taken out of it.</summary>
    [Fact]
    public void TheStylesheetIsKeptApartAndScrubbed()
    {
        var original = Forward(Original()).Original!;

        var sheet = Assert.Single(original.Stylesheets);
        Assert.Contains(".title{color:#CC0000;font-size:22px}", sheet, StringComparison.Ordinal);
        Assert.DoesNotContain("@import", sheet, StringComparison.Ordinal);
        Assert.DoesNotContain("<style", original.Html, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Passing a message on is not passing on what it could have done.</summary>
    [Fact]
    public void NothingThatActsIsCarried()
    {
        var original = Forward(Original()).Original!;

        Assert.DoesNotContain("<script", original.Html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("steal", original.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("onclick", original.Html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Collection schedule", original.Html, StringComparison.Ordinal);
    }

    /// <summary>What the body tag painted is kept on a block around the quotation.</summary>
    [Fact]
    public void WhatTheBodyTagSaidIsKeptOnABlock()
    {
        var original = Forward(Original()).Original!;

        Assert.StartsWith("<div style=\"background-color:#F2F2F2;margin:0\">", original.Html.TrimStart(), StringComparison.Ordinal);
        Assert.EndsWith("</div>", original.Html.TrimEnd(), StringComparison.Ordinal);
    }

    /// <summary>A stylesheet that selects the body by its class still finds something to select.</summary>
    [Fact]
    public void TheBodysClassIsKeptForItsOwnStylesheet()
    {
        var message = Original("<html><body class=\"body wide\"><p>Hello</p></body></html>");

        Assert.Equal("<div class=\"body wide\"><p>Hello</p></div>", Forward(message).Original!.Html.Trim());
    }

    /// <summary>A body tag that says nothing adds nothing.</summary>
    [Fact]
    public void ABareBodyTagAddsNoBlock()
    {
        var message = Original("<html><body><p>Hello</p></body></html>");

        Assert.Equal("<p>Hello</p>", Forward(message).Original!.Html.Trim());
    }

    /// <summary>A link says where it goes and nothing about how the reading pane opens one.</summary>
    [Fact]
    public void ALinkKeepsItsDestinationAndNothingElse()
    {
        var original = Forward(Original()).Original!;

        Assert.Contains("<a href=\"https://example.com/more\">", original.Html, StringComparison.Ordinal);
    }

    /// <summary>The header block and the text half are the forward's own.</summary>
    [Fact]
    public void TheHeaderBlockAndTheTextHalfComeWithIt()
    {
        var original = Forward(Original()).Original!;

        Assert.StartsWith("<hr />", original.Header, StringComparison.Ordinal);
        Assert.Contains("<b>From:</b>", original.Header, StringComparison.Ordinal);
        Assert.Contains("<b>Subject:</b> Holiday schedule", original.Header, StringComparison.Ordinal);
        Assert.Contains("-----Original Message-----", original.Text, StringComparison.Ordinal);
        Assert.Contains("Read more", original.Text, StringComparison.Ordinal);
    }

    // ---- When nothing is carried -----------------------------------------------------------

    /// <summary>A reply quotes the message as it looked, the same as a forward passes it on.</summary>
    [Theory]
    [InlineData(ReplyKind.Reply)]
    [InlineData(ReplyKind.ReplyAll)]
    public void AReplyCarriesItsOriginalTheSameWay(ReplyKind kind)
    {
        var original = Reply.Build(Original(), kind, new ReplyOptions()).Original;

        Assert.NotNull(original);
        Assert.Contains("<table width=\"600\"", original.Html, StringComparison.Ordinal);
        Assert.Contains("src=\"https://cdn.example/banner.png\"", original.Html, StringComparison.Ordinal);
        Assert.Single(original.Parts);
        Assert.Contains("<b>From:</b>", original.Header, StringComparison.Ordinal);
    }

    /// <summary>A reply carries what the quotation draws, and still none of what was attached.</summary>
    [Fact]
    public void AReplyStillCarriesNoAttachments()
        => Assert.Empty(Reply.Build(Original(), ReplyKind.Reply, new ReplyOptions()).Attachments);

    /// <summary>A text-only original loses nothing in the editor, so it stays editable there.</summary>
    [Fact]
    public void ATextOnlyOriginalStaysInTheEditor()
    {
        var message = new MimeMessage { Subject = "Note", Body = new TextPart("plain") { Text = "Line one.\nLine two." } };
        message.From.Add(MailboxAddress.Parse("a@example.com"));

        var draft = Forward(message);

        Assert.Null(draft.Original);
        Assert.Contains("<p>Line one.</p>", draft.QuotedHtml, StringComparison.Ordinal);
    }

    [Fact]
    public void APlainTextForwardCarriesNoMarkup()
        => Assert.Null(Forward(Original(), plain: true).Original);

    [Theory]
    [InlineData(QuoteStyle.None)]
    [InlineData(QuoteStyle.Attach)]
    public void AStyleThatQuotesNothingCarriesNothing(QuoteStyle style)
        => Assert.Null(Forward(Original(), style).Original);

    /// <summary>The editor's own form is still made, for the writer who asks to change the original.</summary>
    [Fact]
    public void TheEditorsFormIsStillThere()
        => Assert.Contains("<b>From:</b>", Forward(Original()).QuotedHtml, StringComparison.Ordinal);

    // ---- On the wire -----------------------------------------------------------------------

    /// <summary>The original follows the composed message exactly as it was carried.</summary>
    [Fact]
    public void TheOriginalFollowsTheComposedMessageUntouched()
    {
        var draft = Forward(Original());
        var html = Sent(draft);

        var mark = html.IndexOf(EmailHtml.TrailingMark, StringComparison.Ordinal);
        Assert.True(mark > 0);
        Assert.True(html.IndexOf("FYI", StringComparison.Ordinal) < mark);
        Assert.Contains(draft.Original!.Html, html[mark..], StringComparison.Ordinal);
        Assert.Contains("<div style=\"font-family:Calibri;font-size:11pt\"><hr />", html[mark..], StringComparison.Ordinal);
    }

    /// <summary>The writer's font describes the writer's words, not the message being passed on.</summary>
    [Fact]
    public void TheWritersFontIsOnTheComposedPartAlone()
    {
        var html = Sent(Forward(Original()));

        Assert.Contains("<body>", html, StringComparison.Ordinal);
        Assert.Contains("<div style=\"font-family:Calibri, Carlito, sans-serif;font-size:11pt\">\n<p>FYI</p>", html, StringComparison.Ordinal);
    }

    /// <summary>The stylesheet goes in the head, the one place every large client reads one.</summary>
    [Fact]
    public void TheStylesheetGoesInTheHead()
    {
        var html = Sent(Forward(Original()));

        var head = html[..html.IndexOf("</head>", StringComparison.Ordinal)];
        Assert.Contains("<style>.title{color:#CC0000;font-size:22px}", head, StringComparison.Ordinal);
    }

    /// <summary>A message with no original is written exactly as it always was.</summary>
    [Fact]
    public void AMessageWithNoOriginalIsUnchanged()
    {
        var document = new FlowDocument();
        var paragraph = new Paragraph();
        paragraph.Inlines.Add(new Run { Text = "Hello" });
        document.Blocks.Add(paragraph);

        var html = EmailHtml.Serialize(document);

        Assert.Contains("<body style=\"font-family:Calibri, Carlito, sans-serif;font-size:11pt\">", html, StringComparison.Ordinal);
        Assert.DoesNotContain(EmailHtml.TrailingMark, html, StringComparison.Ordinal);
        Assert.Null(EmailHtml.Split(html));
    }

    /// <summary>The indenting styles draw the whole quotation behind a rule.</summary>
    [Theory]
    [InlineData(QuoteStyle.IncludeIndented)]
    [InlineData(QuoteStyle.Prefix)]
    public void AnIndentingStyleWrapsTheQuotation(QuoteStyle style)
    {
        var markup = Forward(Original(), style).Original!.Markup();

        Assert.StartsWith("<blockquote style=\"border-left:2px solid #CCCCCC", markup, StringComparison.Ordinal);
        Assert.EndsWith("</blockquote>", markup, StringComparison.Ordinal);
    }

    // ---- A saved draft, opened again -------------------------------------------------------

    /// <summary>A stored forward comes back as the two things it was written from.</summary>
    [Fact]
    public void ASavedForwardSplitsBackIntoItsTwoHalves()
    {
        var draft = Forward(Original());
        var split = EmailHtml.Split(Sent(draft, "See below."));

        Assert.NotNull(split);
        Assert.Contains("<p>See below.</p>", split.Composed, StringComparison.Ordinal);
        Assert.DoesNotContain("<table", split.Composed, StringComparison.Ordinal);
        Assert.DoesNotContain("<div", split.Composed, StringComparison.Ordinal);
        Assert.Contains("<style>", split.Trailing, StringComparison.Ordinal);
        Assert.Contains("<table width=\"600\"", split.Trailing, StringComparison.Ordinal);
    }

    /// <summary>Saving, opening and saving again writes the same message: nothing erodes per save.</summary>
    [Fact]
    public void OpeningAndSavingAgainChangesNothing()
    {
        var message = Original();
        var first = Sent(Forward(message));

        var split = EmailHtml.Split(first)!;
        var reopened = MessageRenderer.Quote(split.Trailing, message);

        var document = new FlowDocument();
        var paragraph = new Paragraph();
        paragraph.Inlines.Add(new Run { Text = "FYI" });
        document.Blocks.Add(paragraph);

        var second = EmailHtml.Serialize(document, new EmailHtmlOptions
        {
            Trailing = reopened.Markup(),
            TrailingStylesheets = reopened.Stylesheets,
        });

        Assert.Equal(Squashed(first), Squashed(second));
        Assert.Single(reopened.Parts);
    }

    /// <summary>A stored quotation still says who it is from, for the reader's rule about that sender's pictures.</summary>
    [Fact]
    public void AStoredQuotationStillNamesItsSender()
    {
        var message = Original();
        var split = EmailHtml.Split(Sent(Forward(message)))!;

        var reopened = MessageRenderer.Quote(split.Trailing, message);

        Assert.Equal("works@example.org", reopened.From.Mailboxes.Single().Address);
        Assert.Equal("works@example.org", reopened.AsMessage().From.Mailboxes.Single().Address);
    }

    /// <summary>Markup with no header block of ours names nobody.</summary>
    [Fact]
    public void MarkupWithNoHeaderBlockNamesNoSender()
        => Assert.Empty(QuotedOriginal.SenderIn("<p>From: somebody@example.com</p>"));

    /// <summary>The text half's quotation is found again after the composed words.</summary>
    [Fact]
    public void TheTextHalfsQuotationIsFoundAfterTheComposedWords()
    {
        var stored = "See below.\r\n\r\nRegards\r\n\r\n-----Original Message-----\r\nFrom: a@example.com\r\n\r\nHoliday schedule";

        var rest = EmailHtml.TextAfter(stored, "See below.\n\nRegards\n");

        Assert.Equal("-----Original Message-----\r\nFrom: a@example.com\r\n\r\nHoliday schedule", rest.TrimStart());
    }

    /// <summary>Composed words that are not what the text half starts with give back nothing rather than a guess.</summary>
    [Fact]
    public void ATextHalfThatDoesNotMatchGivesNothing()
        => Assert.Empty(EmailHtml.TextAfter("Something else entirely", "See below."));

    /// <summary>Markup with no mark in it is somebody else's message and is left whole.</summary>
    [Fact]
    public void MarkupWithoutTheMarkIsNotSplit()
        => Assert.Null(EmailHtml.Split("<html><head></head><body><div>Hello</div></body></html>"));

    /// <summary>What the pane under the editor is given: one message holding the quotation and its parts.</summary>
    [Fact]
    public void TheQuotationShowsAsAMessageOfItsOwn()
    {
        var shown = Forward(Original()).Original!.AsMessage();

        Assert.Equal("works@example.org", shown.From.Mailboxes.Single().Address);
        Assert.Contains("<style>.title", shown.HtmlBody, StringComparison.Ordinal);
        Assert.Contains("<b>From:</b>", shown.HtmlBody, StringComparison.Ordinal);

        // Drawn through the ordinary render, the carried picture is inline and the remote one is
        // held back and counted — the same answer the reading pane gave for the message itself.
        var rendered = MessageRenderer.Render(shown);
        Assert.Equal(1, rendered.BlockedImages);
        Assert.Contains("data:image/png;base64,", rendered.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("https://cdn.example", rendered.Html, StringComparison.Ordinal);
    }

    private static string Squashed(string html)
        => string.Concat(html.Where(c => !char.IsWhiteSpace(c)));
}
