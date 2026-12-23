namespace Mailbox.Core.Compose;

/// <summary>
/// The text of a recipient line as it is being typed: which entry the caret is in, and how to
/// swap that entry for a chosen name.
/// </summary>
/// <remarks>
/// Pure string arithmetic, kept out of the window so it can be tested without one. The line
/// is a list of entries separated by semicolons — and by commas when the Options page says
/// commas separate, which is why the separator set is a parameter rather than a constant.
/// </remarks>
public static class RecipientCompletion
{
    /// <summary>
    /// The entry the caret sits in: the text between the separator before the caret and the
    /// caret itself, with leading blanks skipped, and where in the line it starts.
    /// </summary>
    /// <remarks>
    /// Only what is <em>before</em> the caret counts. Somebody who clicks back into the middle
    /// of an address and types is completing what they have typed so far, and the tail of the
    /// old entry is what the replacement is about to remove.
    /// </remarks>
    public static (int Start, string Text) CurrentEntry(string? line, int caret, bool commasSeparate)
    {
        var text = line ?? string.Empty;
        caret = Math.Clamp(caret, 0, text.Length);

        var start = 0;
        foreach (var boundary in SeparatorsIn(text, commasSeparate))
        {
            if (boundary >= caret) break;
            start = boundary + 1;
        }

        while (start < caret && char.IsWhiteSpace(text[start])) start++;

        return (start, text[start..caret]);
    }

    /// <summary>
    /// True when the entry is worth offering completions for: something has been typed, and it
    /// is not already a finished <c>Name &lt;address&gt;</c>, which is what a chosen entry
    /// looks like the moment after it is chosen.
    /// </summary>
    public static bool WantsSuggestions(string entry)
        => entry.Length > 0 && !(entry.Contains('<') && entry.EndsWith('>'));

    /// <summary>
    /// Replaces the entry the caret is in with a chosen recipient, closing it with the
    /// separator and a space so the next one can be typed straight away.
    /// </summary>
    /// <returns>The new line, and where the caret goes — after the separator.</returns>
    /// <remarks>
    /// What follows the caret is kept: an entry the caret was inside is completed rather than
    /// the rest of the line being thrown away. If the remainder already begins with a
    /// separator, the closing one is not doubled.
    /// </remarks>
    public static (string Text, int Caret) Replace(
        string? line, int caret, string chosen, bool commasSeparate)
    {
        var text = line ?? string.Empty;
        caret = Math.Clamp(caret, 0, text.Length);
        var (start, _) = CurrentEntry(text, caret, commasSeparate);

        // The tail of the entry the caret was inside goes with the head, so a caret in the
        // middle of "ali|ce@" replaces the whole of it. The tail ends at the next separator.
        var end = text.Length;
        foreach (var boundary in SeparatorsIn(text, commasSeparate))
        {
            if (boundary < caret) continue;
            end = boundary;
            break;
        }

        // Either nothing, or the rest of the line from its separator on.
        var remainder = text[end..].TrimStart();
        var head = text[..start] + chosen;

        if (remainder.Length == 0)
        {
            var closed = head + "; ";
            return (closed, closed.Length);
        }

        // Keep the line's own separator, and put the caret after it and its space, which is
        // where typing the next entry starts.
        var rest = remainder[..1] + " " + remainder[1..].TrimStart();
        return (head + rest, head.Length + 2);
    }

    private static bool IsSeparator(char c, bool commasSeparate) => c == ';' || (commasSeparate && c == ',');

    /// <summary>
    /// Splits a recipient line into entries: semicolons always separate, commas when asked —
    /// and neither inside quotes or angle brackets, where <c>"Person, A." &lt;a@example.com&gt;</c>
    /// is one recipient however it is punctuated. The compose window and this completion both
    /// read the line through here, so the popup and the wire agree about where an entry ends.
    /// </summary>
    public static IEnumerable<string> SplitEntries(string? line, bool commasSeparate)
    {
        var text = line ?? string.Empty;
        var start = 0;

        foreach (var boundary in SeparatorsIn(text, commasSeparate))
        {
            var entry = text[start..boundary].Trim();
            if (entry.Length > 0) yield return entry;
            start = boundary + 1;
        }

        var last = text[start..].Trim();
        if (last.Length > 0) yield return last;
    }

    /// <summary>
    /// Where each entry sits on the line, blanks trimmed off both ends, and whether a separator
    /// closes it. What the line draws its marks from: an entry is underlined where it stands, so
    /// the text alone is not enough.
    /// </summary>
    public static IReadOnlyList<RecipientSpan> Spans(string? line, bool commasSeparate)
    {
        var text = line ?? string.Empty;
        var spans = new List<RecipientSpan>();
        var start = 0;

        void Add(int from, int to, bool closed)
        {
            while (from < to && char.IsWhiteSpace(text[from])) from++;
            while (to > from && char.IsWhiteSpace(text[to - 1])) to--;
            if (to > from) spans.Add(new RecipientSpan(from, to - from, closed));
        }

        foreach (var boundary in SeparatorsIn(text, commasSeparate))
        {
            Add(start, boundary, closed: true);
            start = boundary + 1;
        }

        Add(start, text.Length, closed: false);
        return spans;
    }

    /// <summary>
    /// How each entry on the line is to be marked: recognized as an address, not recognized, or
    /// left alone because it is still being typed.
    /// </summary>
    /// <remarks>
    /// The entry the caret is in gets no verdict until it is finished. Half an address is not a
    /// mistake, and a line that scolds every keystroke until the last one is worse than one that
    /// says nothing. Finished means a separator closes it or the field has been left; an address
    /// that is closed stays marked even with the caret back inside it, because it still reads.
    /// </remarks>
    /// <param name="caret">Where the caret is, or a negative number when the field is not being typed in.</param>
    public static IReadOnlyList<(RecipientSpan Span, RecipientMark Mark)> Marks(
        string? line, int caret, bool commasSeparate, Func<string, bool> isAddress)
    {
        ArgumentNullException.ThrowIfNull(isAddress);

        var text = line ?? string.Empty;
        var marks = new List<(RecipientSpan, RecipientMark)>();

        foreach (var span in Spans(text, commasSeparate))
        {
            var typing = caret >= span.Start && caret <= span.Start + span.Length;
            var mark = isAddress(text.Substring(span.Start, span.Length))
                ? typing && !span.Closed ? RecipientMark.None : RecipientMark.Recognized
                : typing ? RecipientMark.None : RecipientMark.Unrecognized;

            marks.Add((span, mark));
        }

        return marks;
    }

    /// <summary>
    /// The entry that ends just behind the caret: the caret stands after its separator with
    /// nothing but blanks between. What Backspace takes as one piece.
    /// </summary>
    /// <returns>The entry, or null when the caret is anywhere else.</returns>
    public static RecipientSpan? EntryBehind(string? line, int caret, bool commasSeparate)
    {
        var text = line ?? string.Empty;
        if (caret <= 0 || caret > text.Length) return null;

        var at = caret;
        while (at > 0 && char.IsWhiteSpace(text[at - 1])) at--;
        if (at == 0) return null;

        foreach (var span in Spans(text, commasSeparate))
        {
            if (!span.Closed) continue;

            // The separator is the first thing after the entry that is not a blank.
            var separator = span.Start + span.Length;
            while (separator < text.Length && char.IsWhiteSpace(text[separator])) separator++;
            if (separator == at - 1) return span;
        }

        return null;
    }

    /// <summary>
    /// The letters a recipient's disc carries: the first of the first and last words of the name,
    /// or the first of the address when there is no name.
    /// </summary>
    public static string Initials(string? name, string? address)
    {
        var words = (name ?? string.Empty)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Where(word => char.IsLetterOrDigit(word[0]))
            .ToList();

        if (words.Count == 0)
        {
            var first = (address ?? string.Empty).FirstOrDefault(char.IsLetterOrDigit);
            return first == default ? string.Empty : char.ToUpperInvariant(first).ToString();
        }

        var head = char.ToUpperInvariant(words[0][0]).ToString();
        return words.Count == 1 ? head : head + char.ToUpperInvariant(words[^1][0]);
    }

    /// <summary>The separator positions that really separate — outside quotes and angles.</summary>
    private static IEnumerable<int> SeparatorsIn(string text, bool commasSeparate)
    {
        var quoted = false;
        var angled = false;

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '"')
            {
                quoted = !quoted;
            }
            else if (!quoted && c == '<')
            {
                angled = true;
            }
            else if (!quoted && c == '>')
            {
                angled = false;
            }
            else if (!quoted && !angled && IsSeparator(c, commasSeparate))
            {
                yield return i;
            }
        }
    }
}

/// <summary>An entry on a recipient line: where it starts, how long it is, and whether a separator closes it.</summary>
public readonly record struct RecipientSpan(int Start, int Length, bool Closed);

/// <summary>What a recipient line says about one of its entries.</summary>
public enum RecipientMark
{
    /// <summary>Still being typed: nothing is drawn.</summary>
    None,

    /// <summary>Reads as an address: underlined.</summary>
    Recognized,

    /// <summary>Finished and not an address: marked as something the send will stop on.</summary>
    Unrecognized,
}

/// <summary>
/// One entry the Auto-Complete List offers, whichever list it came from: the addresses that have
/// been written to before, and the address book.
/// </summary>
/// <remarks>
/// A type of its own rather than the store's nickname record, because the two sources answer
/// differently. A remembered address can be forgotten and a contact cannot — the ✕ takes an entry
/// out of a cache, and taking somebody out of the address book is not what pressing it means. And
/// a distribution list has no one address at all: what goes on the line is everybody in it, which
/// is why what is inserted is carried separately from what is shown.
/// </remarks>
/// <param name="Key">What the entry dedupes by — an address, or a group's own id.</param>
/// <param name="Insert">What goes on the recipient line when it is chosen.</param>
/// <param name="Detail">What kind of entry it is: "Contact", "3 members", or nothing.</param>
/// <param name="CanForget">True for an address remembered from a message that was sent.</param>
/// <param name="Known">True for somebody in the address book or a directory, who is drawn as a person.</param>
public sealed record RecipientSuggestion(
    string Key,
    string DisplayName,
    string Address,
    string Insert,
    string Detail = "",
    int Weight = 0,
    DateTimeOffset LastUsed = default,
    bool CanForget = true,
    bool Known = false);
