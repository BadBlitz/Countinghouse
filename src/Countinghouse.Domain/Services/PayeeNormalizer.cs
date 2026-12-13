using System.Text.RegularExpressions;

namespace Countinghouse.Domain.Services;

// Reduces a payee to the key its history is grouped by. Quicken history and the feed spell the
// same merchant differently ("Grocerly" against "GROCERLY #0123 SOMETOWN OH"), and evidence split
// across spellings is evidence lost.
//
// Deliberately conservative. A key that strips too little only costs a missed guess; one that
// strips too much merges two merchants and files one under the other's category. Each step below
// removes something that is noise in a card feed and almost never part of a name. The same key is
// computed on both sides, so a step that happens to touch a real name still groups consistently;
// the risk is only collision, which is why nothing here removes a word on its own say-so.
public static partial class PayeeNormalizer
{
    // Card-processor and bank-format prefixes. Starred forms match with or without spaces around
    // the star; the others need a word break after them so "POSH" or "SPIRAL" stay whole. Longer
    // forms are listed before the shorter forms they begin with.
    private static readonly string[] StarredPrefixes = ["SQ", "TST", "SP", "PAYPAL", "PP"];

    private static readonly string[] WordPrefixes =
    [
        "DEBIT CARD PURCHASE",
        "POS DEBIT",
        "POS PURCHASE",
        "DEBIT PURCHASE",
        "CHECKCARD",
        "GGLPAY",
        "POS",
        "SP",
    ];

    private static readonly HashSet<string> StateCodes =
    [
        "AL", "AK", "AZ", "AR", "CA", "CO", "CT", "DE", "DC", "FL", "GA", "HI", "ID", "IL", "IN",
        "IA", "KS", "KY", "LA", "ME", "MD", "MA", "MI", "MN", "MS", "MO", "MT", "NE", "NV", "NH",
        "NJ", "NM", "NY", "NC", "ND", "OH", "OK", "OR", "PA", "RI", "SC", "SD", "TN", "TX", "UT",
        "VT", "VA", "WA", "WV", "WI", "WY",
    ];

    private static readonly Regex StarredPrefix = new(
        $@"^(?:{string.Join("|", StarredPrefixes)})\s*\*\s*", RegexOptions.CultureInvariant);

    private static readonly Regex WordPrefix = new(
        $@"^(?:{string.Join("|", WordPrefixes.Select(p => p.Replace(" ", @"\s")))})\b[\s\-*]*",
        RegexOptions.CultureInvariant);

    // "#0123", "# 0123", and digit runs of three or more standing alone. Two digits are kept:
    // too many real names carry a short number ("7 Seas", "Studio 54").
    [GeneratedRegex(@"#\s*\d+|\b\d{3,}\b", RegexOptions.CultureInvariant)]
    private static partial Regex StoreNumber();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"[\s\p{P}]+$")]
    private static partial Regex TrailingPunctuation();

    public static string Normalize(string? payee)
    {
        var original = Whitespace().Replace((payee ?? "").Trim(), " ");
        if (original.Length == 0)
            return "";

        var text = original.ToUpperInvariant();

        // Prefixes can stack ("POS SQ *GROCERLY"), so strip until none is left.
        string before;
        do
        {
            before = text;
            text = StarredPrefix.Replace(text, "");
            text = WordPrefix.Replace(text, "");
        } while (text != before && text.Length > 0);

        // Remembered as a word position so the city step below can tell whether the word before
        // the state sat right after a store number, which is the shape "NAME #0123 CITY ST".
        var words = new List<string>();
        var afterNumber = new HashSet<int>();
        var pieces = StoreNumber().Split(text);
        for (var i = 0; i < pieces.Length; i++)
        {
            // Every piece after the first starts where a number was taken out.
            if (i > 0)
                afterNumber.Add(words.Count);
            words.AddRange(pieces[i].Split(' ', StringSplitOptions.RemoveEmptyEntries));
        }

        // A trailing state code needs two words in front of it, so a short name that happens to
        // end in one ("Big Oh") isn't cut down to a single word.
        if (words.Count >= 3 && StateCodes.Contains(TrimPunctuation(words[^1])))
        {
            words.RemoveAt(words.Count - 1);

            // The city goes only when it directly follows a stripped store number. Without that
            // anchor a city can't be told from the last word of the merchant's own name.
            if (words.Count >= 2 && afterNumber.Contains(words.Count - 1))
                words.RemoveAt(words.Count - 1);
        }

        var result = TrailingPunctuation().Replace(string.Join(' ', words), "").Trim();
        return result.Length > 0 ? result : original.ToUpperInvariant();
    }

    private static string TrimPunctuation(string word) => word.Trim('.', ',', ';', ':');
}
