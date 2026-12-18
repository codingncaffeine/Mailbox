using System.Text;
using MimeKit;

namespace Mailbox.Rendering;

/// <summary>
/// The original of a reply or a forward, kept as the markup it arrived in.
/// </summary>
/// <remarks>
/// The compose editor holds paragraphs, runs, simple tables and pictures, which is what a person
/// writes. It is not what arrives: a newsletter is sixty nested layout tables, three stylesheets
/// and a dozen pictures by address, and loading that into the editor to quote it turned every
/// layout table into a bordered grid, dropped every picture and lost every rule — on the screen
/// and, worse, in what was then sent. So an HTML original does not go through the editor at
/// all. It is sanitized once, for sending, and carried beside the document: shown under the
/// editor by the engine that showed it in the reading pane, and written out after the composed
/// message as it stands.
/// </remarks>
public sealed record QuotedOriginal
{
    /// <summary>The rule and the From / Sent / To / Subject block, or empty when the markup already holds them.</summary>
    public string Header { get; init; } = string.Empty;

    /// <summary>The original's markup, sanitized for sending.</summary>
    public string Html { get; init; } = string.Empty;

    /// <summary>The original's stylesheets, scrubbed, for the head of the message that quotes it.</summary>
    public IReadOnlyList<string> Stylesheets { get; init; } = [];

    /// <summary>The parts the markup draws by <c>cid:</c>, which travel with it as they are.</summary>
    public IReadOnlyList<MimePart> Parts { get; init; } = [];

    /// <summary>The same quotation as text, for the message's plain half.</summary>
    public string Text { get; init; } = string.Empty;

    /// <summary>Whether the quotation is drawn moved in behind a rule — the indenting and prefixing styles.</summary>
    public bool Indented { get; init; }

    /// <summary>Who wrote the original, for the reader's own decision about that sender's pictures.</summary>
    public InternetAddressList From { get; init; } = [];

    /// <summary>
    /// Who a stored quotation says it is from: the address in the header block this class wrote.
    /// </summary>
    /// <remarks>
    /// A draft opened again has the quotation's markup and nothing else of the original, and the
    /// reader's rule about a sender's pictures needs the sender. The header block is ours, so its
    /// From line is read back by the shape it was written in; markup with no such line names
    /// nobody, and the pictures then wait to be asked for.
    /// </remarks>
    public static InternetAddressList SenderIn(string markup)
    {
        const string label = "<b>From:</b> ";

        var at = (markup ?? string.Empty).IndexOf(label, StringComparison.Ordinal);
        if (at < 0) return [];

        var from = at + label.Length;
        var to = markup!.IndexOf("<br", from, StringComparison.Ordinal);
        if (to < 0) return [];

        return InternetAddressList.TryParse(System.Net.WebUtility.HtmlDecode(markup[from..to]), out var parsed)
            ? parsed
            : [];
    }

    /// <summary>
    /// The markup that follows the composed message: the header block in the writer's own font,
    /// then the original.
    /// </summary>
    /// <param name="headerStyle">
    /// The CSS the header block is written in — the face and size the message is composed in — or
    /// empty. The original itself is given no style from outside: how it looks is its own.
    /// </param>
    public string Markup(string headerStyle = "")
    {
        var markup = new StringBuilder();

        if (Indented)
        {
            // The quotation's rule, stated: some clients draw one from the element and some draw
            // nothing, which is the same reason the composed quote paragraphs state theirs.
            markup.Append("<blockquote style=\"border-left:2px solid #CCCCCC;margin:0 0 0 8px;padding-left:10px\">");
        }

        if (Header.Length > 0)
        {
            markup.Append("<div");
            if (headerStyle.Length > 0)
            {
                markup.Append(" style=\"")
                    .Append(headerStyle.Replace("\"", "&quot;", StringComparison.Ordinal))
                    .Append('"');
            }

            markup.Append('>').Append(Header).Append("</div>");
        }

        markup.Append(Html);
        if (Indented) markup.Append("</blockquote>");

        return markup.ToString();
    }

    /// <summary>
    /// The quotation as a message of its own, for the pane that shows it under the editor.
    /// </summary>
    /// <remarks>
    /// A message rather than a document so that it is drawn through the same render as everything
    /// else the reader is shown: its remote pictures held back or fetched by the reader's own
    /// rules for that sender, its <c>cid:</c> pictures resolved from the parts it carries, and
    /// nothing in it reaching the network by itself. What the pane shows is therefore what the
    /// recipient's client will be handed.
    /// </remarks>
    public MimeMessage AsMessage(string headerStyle = "")
    {
        var builder = new BodyBuilder
        {
            TextBody = Text.TrimStart('\r', '\n'),
            HtmlBody = string.Concat(Stylesheets.Select(sheet => $"<style>{sheet}</style>")) + Markup(headerStyle),
        };

        foreach (var part in Parts) builder.LinkedResources.Add(part);

        var message = new MimeMessage { Body = builder.ToMessageBody() };
        message.From.AddRange(From);
        return message;
    }
}
