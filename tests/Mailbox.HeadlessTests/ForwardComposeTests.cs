using Mailbox.App.Views;
using Mailbox.Editor;
using Mailbox.Rendering;
using MimeKit;
using AvaloniaRichEditor.Documents;

namespace Mailbox.HeadlessTests;

/// <summary>
/// The compose surface's half of forwarding or answering an HTML message: the original is
/// carried beside the editor's document, not loaded into it.
/// </summary>
/// <remarks>
/// The editor is where the fault was. Everything about the original that its document cannot
/// hold was lost the moment the forward opened, so what is held here is that the original's
/// words are not in the document at all until the writer asks for them, and that a stored
/// forward opens again the same way rather than as one flattened document.
/// </remarks>
public class ForwardComposeTests
{
    private static MimeMessage Original()
    {
        var builder = new BodyBuilder
        {
            TextBody = "Holiday schedule",
            HtmlBody = "<html><head><style>.t{color:#CC0000}</style></head><body>"
                       + "<table width=\"600\" border=\"0\"><tr><td class=\"t\">Holiday schedule</td></tr></table>"
                       + "</body></html>",
        };

        var message = new MimeMessage { Subject = "Collection", Body = builder.ToMessageBody() };
        message.From.Add(MailboxAddress.Parse("works@example.org"));
        message.To.Add(MailboxAddress.Parse("you@example.com"));
        return message;
    }

    private static ComposeSurface Forwarding()
    {
        var surface = new ComposeSurface(Mailbox.App.App.Commands, null);
        surface.Prefill(Reply.Build(Original(), ReplyKind.Forward, new ReplyOptions()), ReplyKind.Forward);
        return surface;
    }

    [Fact]
    public void AForwardedHtmlOriginalIsCarriedBesideTheDocument()
    {
        var (carried, text) = HeadlessApp.OnUiThread(() =>
        {
            var surface = Forwarding();
            return (surface.CarriesOriginal, surface.BodyText);
        });

        Assert.True(carried);
        Assert.DoesNotContain("Holiday schedule", text, StringComparison.Ordinal);
        Assert.DoesNotContain("From:", text, StringComparison.Ordinal);
    }

    /// <summary>A reply to the same message carries it the same way.</summary>
    [Fact]
    public void ARepliedToHtmlOriginalIsCarriedBesideTheDocument()
    {
        var (carried, text) = HeadlessApp.OnUiThread(() =>
        {
            var surface = new ComposeSurface(Mailbox.App.App.Commands, null);
            surface.Prefill(Reply.Build(Original(), ReplyKind.Reply, new ReplyOptions()), ReplyKind.Reply);
            return (surface.CarriesOriginal, surface.BodyText);
        });

        Assert.True(carried);
        Assert.DoesNotContain("Holiday schedule", text, StringComparison.Ordinal);
    }

    /// <summary>The control: a text-only original loses nothing in the editor, so that is where it is quoted.</summary>
    [Fact]
    public void ATextOnlyOriginalIsStillQuotedInTheDocument()
    {
        var (carried, text) = HeadlessApp.OnUiThread(() =>
        {
            var original = new MimeMessage { Subject = "Note", Body = new TextPart("plain") { Text = "Holiday schedule" } };
            original.From.Add(MailboxAddress.Parse("works@example.org"));

            var surface = new ComposeSurface(Mailbox.App.App.Commands, null);
            surface.Prefill(Reply.Build(original, ReplyKind.Reply, new ReplyOptions()), ReplyKind.Reply);
            return (surface.CarriesOriginal, surface.BodyText);
        });

        Assert.False(carried);
        Assert.Contains("Holiday schedule", text, StringComparison.Ordinal);
    }

    [Fact]
    public void EditOriginalMovesItIntoTheDocument()
    {
        var (carried, text) = HeadlessApp.OnUiThread(() =>
        {
            var surface = Forwarding();
            surface.PoseOriginalAsync("edit").GetAwaiter().GetResult();
            return (surface.CarriesOriginal, surface.BodyText);
        });

        Assert.False(carried);
        Assert.Contains("From:", text, StringComparison.Ordinal);
        Assert.Contains("Holiday schedule", text, StringComparison.Ordinal);
    }

    /// <summary>A stored forward — a draft, a message pulled back out of the Outbox — opens as it was written.</summary>
    [Fact]
    public void AStoredForwardOpensWithItsOriginalBesideTheDocumentAgain()
    {
        var (carried, text) = HeadlessApp.OnUiThread(() =>
        {
            var original = Reply.Build(Original(), ReplyKind.Forward, new ReplyOptions()).Original!;

            var document = new FlowDocument();
            var paragraph = new Paragraph();
            paragraph.Inlines.Add(new Run { Text = "See below." });
            document.Blocks.Add(paragraph);

            var stored = new MimeMessage
            {
                Subject = "FW: Collection",
                Body = new BodyBuilder
                {
                    TextBody = "See below." + Environment.NewLine + original.Text,
                    HtmlBody = EmailHtml.Serialize(document, new EmailHtmlOptions
                    {
                        Trailing = original.Markup(),
                        TrailingStylesheets = original.Stylesheets,
                    }),
                }.ToMessageBody(),
            };

            var surface = new ComposeSurface(Mailbox.App.App.Commands, null);
            surface.Restore(stored);
            return (surface.CarriesOriginal, surface.BodyText);
        });

        Assert.True(carried);
        Assert.Contains("See below.", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Holiday schedule", text, StringComparison.Ordinal);
    }
}
