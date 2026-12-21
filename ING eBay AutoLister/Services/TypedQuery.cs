using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ING_eBay_AutoLister.Models;

namespace ING_eBay_AutoLister.Services;

/// <summary>
/// A short item name, as a person types it ("Garmin Fenix 6 Pro", "Apple AirPods Pro 2nd
/// Generation"), read as the list of words a sold listing must carry to be that item.
/// </summary>
/// <remarks>
/// <para>
/// Why this exists (live appraisal check, 2026-12-21: 25 of 42 well-known items priced right). The
/// sold-comps search dropped every one-character word and every word on a filler list that
/// includes "pro" before it asked the database anything, and the matcher never looked at them
/// again. So the 6 in "Fenix 6 Pro", the 2 in "Quest 2", the 7 in "Series 7" and the 9 in "Hero 9"
/// were never part of the question: a Fenix 6 Pro was priced off Fenix 7 and 8 sales ($296 against
/// $162 real), a Quest 2 off Quest 3 and 3S sales. Those words are the variant, and the variant is
/// most of the price.
/// </para>
/// <para>
/// The same search also split joined words before searching ("AirPods" to "Air Pods",
/// "KitchenAid" to "Kitchen Aid", "PlayStation" to "Play Station"), so it only found the few
/// listings that happen to write the name as two words - which is why a KitchenAid Artisan mixer
/// with hundreds of sales was priced from 3 of them. Here a joined word and its split spelling are
/// one word, in both directions, on both sides.
/// </para>
/// <para>
/// Nothing here knows a brand or a product. The rules are about how titles are written: every
/// word that is not filler must be there, numbers must be the same number, and a listing that
/// adds a variant word the name does not have ("Pro", "Max", "Plus", "Lite"...) is a different,
/// usually dearer, thing.
/// </para>
/// </remarks>
public sealed partial class TypedQuery
{
    /// <summary>
    /// Longer than this and the text is a whole listing title, not a name: nobody expects every
    /// word of a 12-word listing title in every comparable, and those keep the older matching.
    /// </summary>
    public const int MaxCoreTokens = 8;

    /// <summary>One required word of the name.</summary>
    /// <param name="Text">Lower-cased, punctuation stripped, an ordinal reduced to its number.</param>
    /// <param name="SplitForms">
    /// Other ways sellers write the same word as two or more words: "airpods" as "air pods" (from
    /// the capital in the middle), "128gb" as "128 gb", "hero9" as "hero 9".
    /// </param>
    /// <param name="Before">The word typed just before it (filler included), or null.</param>
    /// <param name="After">The word typed just after it (filler included), or null.</param>
    public sealed record Token(string Text, IReadOnlyList<string[]> SplitForms, string? Before = null, string? After = null)
    {
        public bool HasDigit => Text.Any(char.IsDigit);
        public bool IsNumber => Text.All(c => char.IsDigit(c) || c == '.');
    }

    public IReadOnlyList<Token> Core { get; }

    private readonly HashSet<string> _allWords;

    // Where in Core the name's part number sits ("1756", "l61"), when it has a real one.
    private int _partStart = -1;
    private int _partLength;

    /// <summary>
    /// True when the name carries a real part number ("1756-L61", "A06B-6079-H106", "WH-1000XM4").
    /// The part number is then the whole identity: a listing that has it IS the item whether or
    /// not it repeats the maker or the family name around it.
    /// </summary>
    /// <remarks>
    /// Why (2026-12-21): "Allen Bradley 1756-L61 ControlLogix" demanded the word "ControlLogix" of
    /// every comparable, so the sales titled "Allen-Bradley 1756-L61/B PLC Processor" were thrown
    /// away and the price came from the minority that spell the family out.
    /// </remarks>
    public bool IdentifiedByPartNumber => _partStart >= 0;

    private TypedQuery(List<Token> core, HashSet<string> allWords)
    {
        Core = core;
        _allWords = allWords;
    }

    // Words that say nothing about WHICH item it is: grammar, condition and sales talk, and the
    // words that only label a number ("2nd Generation" and "2" are the same statement).
    private static readonly HashSet<string> Grammar = new(StringComparer.Ordinal)
    {
        "a", "an", "the", "of", "for", "with", "and", "to", "in", "on", "by", "w",
    };

    private static readonly HashSet<string> Filler = new(StringComparer.Ordinal)
    {
        "a", "an", "the", "of", "for", "with", "and", "to", "in", "on", "by", "w",
        "new", "used", "genuine", "oem", "original", "authentic", "brand", "free", "shipping", "fast",
        "tested", "working", "works", "sale", "pre", "owned", "preowned", "nice", "great", "good",
        "condition", "gen", "generation", "series", "model", "version", "edition",
    };

    /// <summary>
    /// Words that name a different version of the same product line. A listing carrying one the
    /// typed name does not have is not the typed item.
    /// </summary>
    private static readonly HashSet<string> VariantWords = new(StringComparer.Ordinal)
    {
        "pro", "max", "plus", "ultra", "mini", "lite", "slim", "xl", "se", "fe", "air", "oled",
        "solar", "sapphire", "elite", "rugged", "bundle",
    };

    [GeneratedRegex(@"(?<=[a-z])(?=[A-Z])")]
    private static partial Regex CamelBoundary();

    [GeneratedRegex(@"^(\d+)(?:st|nd|rd|th)$")]
    private static partial Regex Ordinal();

    /// <summary>
    /// The typed name behind a target, or null when these rules should not run: nothing was typed
    /// (a lookup by model or part number alone), the text is a full listing title, or it is an
    /// ASIC miner - those are told apart by series and hashrate in ComparableMatcher, where "S19"
    /// is deliberately allowed to find "S19j".
    /// </summary>
    public static TypedQuery? From(NormalizedProduct target)
    {
        var text = !string.IsNullOrWhiteSpace(target.OriginalText) ? target.OriginalText : target.RawText;
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (ComparableMatcher.LooksLikeMiner(text)) return null;
        return Parse(text);
    }

    // Hyphen-joined letters and digits, at least one of each: "1756-L61", "A06B-6079-H106".
    [GeneratedRegex(@"(?<![A-Za-z0-9-])(?=[A-Za-z0-9-]*[A-Za-z])(?=[A-Za-z0-9-]*\d)[A-Za-z0-9]+(?:-[A-Za-z0-9]+)+(?![A-Za-z0-9-])")]
    private static partial Regex HyphenatedCode();

    // Read off the text as typed. The normalizer's own PartNumber is taken after it has split
    // words at capitals, which turns "A06B-6079-H106" into "B-6079-H106".
    private void FindPartNumber(string text)
    {
        var pieces = Words(HyphenatedCode().Match(text).Value);
        if (!IsRealPartNumber(pieces)) return;
        // A name that also asks for a piece of the thing ("1756-L61 battery", "key for 1756-L61")
        // keeps every word: the part number alone would price the whole unit.
        if (_allWords.Any(w => WholeUnitComps.IsPartWord(w) || CompatibilityMarkers.Contains(w))) return;

        for (var start = 0; start + pieces.Count <= Core.Count; start++)
        {
            var same = true;
            for (var i = 0; i < pieces.Count && same; i++) same = Core[start + i].Text == pieces[i];
            if (!same) continue;
            _partStart = start;
            _partLength = pieces.Count;
            return;
        }
    }

    /// <summary>
    /// Two or more hyphenated pieces, long enough and with enough digits to be a catalogue number,
    /// and not just measurements ("18-55mm", "5.5-quart").
    /// </summary>
    public static bool IsRealPartNumber(IReadOnlyList<string> pieces)
    {
        if (pieces.Count < 2) return false;
        var joined = string.Concat(pieces);
        if (joined.Length < 6 || joined.Count(char.IsDigit) < 3) return false;
        // "18", "55mm": a number, or a number with a short unit after it.
        static bool Measurement(string piece)
        {
            var i = 0;
            while (i < piece.Length && (char.IsDigit(piece[i]) || piece[i] == '.')) i++;
            return i > 0 && piece.Length - i <= 2 && piece[i..].All(char.IsLetter);
        }
        return !pieces.All(Measurement);
    }

    private bool IsPartToken(int position) => position >= _partStart && position < _partStart + _partLength;

    public static TypedQuery? Parse(string text)
    {
        var core = new List<Token>();
        var all = new HashSet<string>(StringComparer.Ordinal);
        var sequence = RawWords(text).SelectMany(SplitWord).Select(p => (Piece: p, Word: NormalizeWord(p.Lower)))
            .Where(x => x.Word.Length > 0).ToList();

        for (var at = 0; at < sequence.Count; at++)
        {
            var piece = sequence[at].Piece;
            var word = sequence[at].Word;
            all.Add(word);
            if (Filler.Contains(word)) continue;
            if (core.Any(t => t.Text == word)) continue;

            var splits = new List<string[]>();
            // "AirPods" is also written "Air Pods". Only a capital in the middle of what the
            // person typed says where the join is.
            var camel = CamelBoundary().Split(piece.Original).Select(p => p.ToLowerInvariant()).Where(p => p.Length > 0).ToArray();
            if (camel.Length > 1) splits.Add(camel);
            // "128gb" is also written "128 GB", "hero9" as "Hero 9", "1200mk2" as "1200 MK2".
            var boundary = FirstLetterDigitBoundary(word);
            if (boundary > 0) splits.Add([word[..boundary], word[boundary..]]);

            core.Add(new Token(word, splits,
                Before: at > 0 ? sequence[at - 1].Word : null,
                After: at + 1 < sequence.Count ? sequence[at + 1].Word : null));
        }

        if (core.Count == 0 || core.Count > MaxCoreTokens) return null;
        var query = new TypedQuery(core, all);
        query.FindPartNumber(text);
        return query;
    }

    // ── Reading a title into words ───────────────────────────────────────────────────────────

    private readonly record struct Piece(string Original, string Lower);

    private static IEnumerable<string> RawWords(string text) =>
        text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    /// <summary>
    /// One whitespace-separated word into its letter-and-digit runs. A decimal point between two
    /// digits stays ("5.5"), every other mark separates ("SL-1200MK2" is "sl", "1200mk2"), and a
    /// plus sign stuck to the end of a model ("i7+", "S21+") is the word "plus".
    /// </summary>
    private static IEnumerable<Piece> SplitWord(string rawWord)
    {
        var word = RemoveDiacritics(rawWord);
        var sb = new StringBuilder();
        for (var i = 0; i < word.Length; i++)
        {
            var c = word[i];
            var decimalPoint = c == '.' && i > 0 && i < word.Length - 1 && char.IsDigit(word[i - 1]) && char.IsDigit(word[i + 1]);
            if (char.IsLetterOrDigit(c) || decimalPoint)
            {
                sb.Append(c);
                continue;
            }
            if (sb.Length > 0)
            {
                var done = sb.ToString();
                yield return new Piece(done, done.ToLowerInvariant());
                sb.Clear();
                if (c == '+' && done.Any(char.IsDigit)) yield return new Piece("plus", "plus");
            }
        }
        if (sb.Length > 0)
        {
            var last = sb.ToString();
            yield return new Piece(last, last.ToLowerInvariant());
        }
    }

    private static string NormalizeWord(string lower)
    {
        var m = Ordinal().Match(lower);
        return m.Success ? m.Groups[1].Value : lower;
    }

    private static string RemoveDiacritics(string s)
    {
        if (s.All(c => c < 128)) return s;
        var sb = new StringBuilder(s.Length);
        foreach (var c in s.Normalize(NormalizationForm.FormD))
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) sb.Append(c);
        return sb.ToString().Normalize(NormalizationForm.FormC);
    }

    // Where a run of letters first meets a run of digits (either order), or 0 when it never does
    // or one side would be nothing.
    private static int FirstLetterDigitBoundary(string word)
    {
        for (var i = 1; i < word.Length; i++)
        {
            var a = word[i - 1];
            var b = word[i];
            if ((char.IsLetter(a) && char.IsDigit(b)) || (char.IsDigit(a) && char.IsLetter(b))) return i;
        }
        return 0;
    }

    /// <summary>The words of any title, the way <see cref="Core"/> words are written.</summary>
    public static List<string> Words(string? title)
    {
        var words = new List<string>();
        if (string.IsNullOrWhiteSpace(title)) return words;
        // "5 1/2 qt" and "5-1/2 qt" are "5.5 qt".
        if (title.Contains('/')) title = MixedFraction().Replace(title, FractionAsDecimal);
        foreach (var raw in RawWords(title))
            foreach (var piece in SplitWord(raw))
            {
                var w = NormalizeWord(piece.Lower);
                if (w.Length > 0) words.Add(w);
            }
        return words;
    }

    [GeneratedRegex(@"(?<![\d./])(\d{1,3})[ -]([1357])/(2|4|8)(?![\d/])")]
    private static partial Regex MixedFraction();

    private static string FractionAsDecimal(Match m)
    {
        var value = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)
                  + decimal.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) / decimal.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
        return value.ToString("0.###", CultureInfo.InvariantCulture);
    }

    // Units sellers write either way. One statement, two spellings: "5.5 qt" is "5.5 quart".
    private static readonly string[][] UnitSpellings =
    [
        ["qt", "qts", "quart", "quarts"], ["oz", "ounce", "ounces"], ["lb", "lbs", "pound", "pounds"],
        ["in", "inch", "inches"], ["ft", "foot", "feet"], ["gal", "gallon", "gallons"],
        ["l", "liter", "liters", "litre", "litres"], ["ml", "milliliter", "milliliters"],
        ["yd", "yds", "yard", "yards"], ["pc", "pcs", "piece", "pieces"],
    ];

    private static string[] SpellingsOf(string word) =>
        UnitSpellings.FirstOrDefault(group => group.Contains(word)) ?? [];

    // ── Is this listing the typed item? ──────────────────────────────────────────────────────

    /// <summary>
    /// Why a sold listing is not the typed item, or null when it could be.
    /// </summary>
    /// <param name="candidateTitle">The sold listing's title.</param>
    /// <param name="everyWord">
    /// True demands every word of the name. That is the right bar for the search that asks the
    /// database for the name word for word, and too high for the matcher on its own, where a
    /// listing that says "solid state drive" for "SSD" or leaves out a number it has no reason to
    /// repeat is weaker evidence, not a different item. With false, a listing is refused only for
    /// what it SAYS: a different number where the name has one, a variant word the name lacks, or
    /// no mention of a variant word the name has.
    /// </param>
    public string? ExclusionFor(string? candidateTitle, bool everyWord = false)
    {
        var words = Words(candidateTitle);
        if (words.Count == 0) return "Listing has no title to compare";

        var used = new bool[words.Count];

        for (var q = 0; q < Core.Count; q++)
        {
            var token = Core[q];
            if (Covers(token, q, words, used))
            {
                // Found - but a bare number can be found anywhere ("lot #6", "6 ft cable"). When
                // the listing puts another number in the place the name has this one, that is
                // the listing's model: "Fenix 8 Pro ... #6" is a Fenix 8.
                if (token.IsNumber && NumberInItsPlace(token, words) is { } inPlace)
                    return $"Number/model conflict: the item named says \"{token.Text}\", this listing says \"{inPlace}\"";
                continue;
            }

            if (token.HasDigit)
            {
                if (ConflictingNumber(token, words) is { } other)
                    return $"Number/model conflict: the item named says \"{token.Text}\", this listing says \"{other}\"";
                if (everyWord) return $"Listing does not say \"{token.Text}\"";
                continue;
            }

            if (VariantWords.Contains(token.Text))
                return $"The item named is a \"{token.Text}\" version, this listing is not";
            // With a real part number in the name, the words around it are description.
            if (everyWord && !IdentifiedByPartNumber) return $"Listing does not say \"{token.Text}\"";
        }

        if (SaysItHasNone(candidateTitle!) is { } none)
            return $"Listing says it has no \"{none}\", which the item named has";

        // A variant word the name does not have. Words already taken as part of the name are not
        // counted: the "pro" of "Go Pro" is the name, not a variant.
        for (var i = 0; i < words.Count; i++)
        {
            if (used[i] || !VariantWords.Contains(words[i]) || _allWords.Contains(words[i])) continue;
            return $"Listing is a \"{words[i]}\" version, the item named is not";
        }

        return null;
    }

    [GeneratedRegex(@"\b(?:no|non|without)[ -]+([a-z]{3,})\b|\b([a-z]{3,})-(?:free|less)\b", RegexOptions.IgnoreCase)]
    private static partial Regex SaidToBeMissing();

    /// <summary>
    /// A word of the name that the listing mentions only to say it is absent: "Disc-Free" for a
    /// name that says "disc", "no controller" for one that says "controller". Having the word in
    /// the title is not the same as having the thing.
    /// </summary>
    private string? SaysItHasNone(string title)
    {
        foreach (Match m in SaidToBeMissing().Matches(title))
        {
            var word = (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).ToLowerInvariant();
            if (!Core.Any(t => t.Text == word)) continue;
            // Said plainly elsewhere in the title as well ("Disc Edition ... no disc included")
            // is too mixed to call.
            var mentions = Regex.Matches(title, $@"\b{Regex.Escape(word)}\b", RegexOptions.IgnoreCase).Count;
            var denials = SaidToBeMissing().Matches(title).Count(d =>
                string.Equals(d.Groups[1].Success ? d.Groups[1].Value : d.Groups[2].Value, word, StringComparison.OrdinalIgnoreCase));
            if (mentions <= denials) return word;
        }
        return null;
    }

    /// <summary>
    /// The listing's own number where the name has a different one, or null. Conflict, not
    /// absence - the same rule ComparableMatcher applies to generation and capacity.
    /// </summary>
    /// <remarks>
    /// Three ways a listing states a number in the place the name states one:
    /// the same kind of token with another value ("41mm" for "45mm", "i7" for "i5", "t480s" for
    /// "t480"); a number right after the word the name's number follows ("Fenix 7" for "Fenix 6",
    /// "hero11" for "Hero 9"); a number right before the word the name's number precedes ("7.25
    /// qt" for "5.5 qt").
    /// </remarks>
    private static string? ConflictingNumber(Token token, List<string> words)
    {
        var text = token.Text;
        var (lead, rest) = Shape(text);

        foreach (var word in words)
        {
            if (word == text || !word.Any(char.IsDigit)) continue;
            var (otherLead, otherRest) = Shape(word);

            // "45mm" / "41mm", "128gb" / "256gb": a number with the same unit.
            if (lead.Length == 0 && otherLead.Length == 0)
            {
                var unit = Unit(rest);
                if (unit.Length > 0 && unit == Unit(otherRest) && !SameDigits(text, word)) return word;
                continue;
            }

            // "i5" / "i7", "t480" / "t480s", "d3500" / "d5600": the same letters, another number.
            if (lead.Length > 0 && lead == otherLead && otherRest.Length > 0 && char.IsDigit(otherRest[0]) && rest != otherRest)
                return word;
        }

        return NumberInItsPlace(token, words);
    }

    /// <summary>
    /// A different number sitting where the name's number sits - right after the word it follows
    /// in the name, or right before the word it precedes - unless the name's own number is found
    /// in either of those places too. Grammar words ("with", "for") are not a place.
    /// </summary>
    private static string? NumberInItsPlace(Token token, List<string> words)
    {
        var text = token.Text;
        var before = token.Before is { Length: > 0 } b && !Grammar.Contains(b) ? b : null;
        var after = token.After is { Length: > 0 } a && !Grammar.Contains(a) ? a : null;
        string? other = null;

        for (var i = 0; i < words.Count; i++)
        {
            if (before is not null)
            {
                // "... fenix 7 ..."
                if (words[i] == before && i + 1 < words.Count && char.IsDigit(words[i + 1][0]))
                {
                    if (SameNumber(text, words[i + 1])) return null;
                    other ??= words[i + 1];
                }
                // "... hero11 ..."
                if (before.Length >= 3 && words[i].Length > before.Length && words[i].StartsWith(before, StringComparison.Ordinal)
                    && char.IsDigit(words[i][before.Length]))
                {
                    if (words[i] == before + text) return null;
                    other ??= words[i];
                }
            }
            if (after is not null && words[i] == after && i > 0 && char.IsDigit(words[i - 1][0]))
            {
                if (SameNumber(text, words[i - 1])) return null;
                other ??= words[i - 1];
            }
        }

        return other;
    }

    // ".9999" and "999.9" are one fineness and "5.5" is "5,5": compared on their digits and
    // letters, the punctuation inside a number is formatting.
    private static bool SameDigits(string a, string b) => a.Replace(".", "") == b.Replace(".", "");

    // The listing's word is the named number: the same digits, or the named one without its unit
    // ("55" for "55mm"). Never the other way round - "6x" is not "6".
    private static bool SameNumber(string named, string listed)
    {
        if (SameDigits(named, listed)) return true;
        var unit = Unit(named);
        return unit.Length > 0 && unit.Length < named.Length && named[..^unit.Length] == listed;
    }

    // "t480s" -> ("t", "480s"); "45mm" -> ("", "45mm"); "5.5" -> ("", "5.5").
    private static (string Lead, string Tail) Shape(string word)
    {
        var i = 0;
        while (i < word.Length && char.IsLetter(word[i])) i++;
        return (word[..i], word[i..]);
    }

    // The letters that follow a number: "45mm" -> "mm", "5.5" -> "".
    private static string Unit(string numberFirst)
    {
        var i = 0;
        while (i < numberFirst.Length && (char.IsDigit(numberFirst[i]) || numberFirst[i] == '.')) i++;
        return numberFirst[i..];
    }

    /// <summary>
    /// True when the listing names the typed item only to say what it fits: "Blender Pitcher 64oz
    /// Replacement for Vitamix 5200", "Wireless Charger For Apple Watch AirPods". Position, not
    /// vocabulary: the name comes AFTER "for" / "fits" / "compatible". "Vitamix 5200 Blender for
    /// smoothies" has the name in front of it and is the blender.
    /// </summary>
    public bool IsSoldForIt(string? candidateTitle)
    {
        // A name that itself says "for" ("case for iPhone 13") is asking about the accessory.
        if (CompatibilityMarkers.Any(_allWords.Contains)) return false;

        var words = Words(candidateTitle);
        var marker = words.FindIndex(CompatibilityMarkers.Contains);
        if (marker < 0) return false;

        int found = 0, after = 0;
        for (var q = 0; q < Core.Count; q++)
        {
            var at = Locate(Core[q], q, words);
            if (at is null) continue;
            found++;
            if (at.Value.Start > marker) after++;
        }
        return after > 0 && after * 2 >= found;
    }

    private static readonly HashSet<string> CompatibilityMarkers = new(StringComparer.Ordinal)
    {
        "for", "fits", "fit", "compatible",
    };

    private bool Covers(Token token, int position, List<string> words, bool[] used)
    {
        var at = Locate(token, position, words);
        if (at is null) return false;
        for (var i = at.Value.Start; i < at.Value.Start + at.Value.Length; i++) used[i] = true;
        // Every repeat of the word is the name too ("Pro" twice in one title).
        for (var i = 0; i < words.Count; i++)
            if (words[i] == token.Text) used[i] = true;
        return true;
    }

    /// <summary>Where in the listing's words a required word first appears, in any of its spellings.</summary>
    private (int Start, int Length)? Locate(Token token, int position, List<string> words)
    {
        // The word itself.
        var exact = words.IndexOf(token.Text);
        if (exact >= 0) return (exact, 1);

        // A plural or other short ending on a plain word: "jacket" in "jackets". Never on a word
        // with a digit in it - "t480" must not be found in "t480s".
        if (!token.HasDigit && token.Text.Length >= 4)
        {
            for (var i = 0; i < words.Count; i++)
                if (words[i].Length <= token.Text.Length + 2 && words[i].StartsWith(token.Text, StringComparison.Ordinal))
                    return (i, 1);
        }

        // A unit in its other spelling: "qt" in "5.5 Quart".
        foreach (var spelling in SpellingsOf(token.Text))
        {
            var at = words.IndexOf(spelling);
            if (at >= 0) return (at, 1);
        }

        // The listing writes it as two words: "air pods", "128 gb", "hero 9".
        for (var i = 0; i + 1 < words.Count; i++)
        {
            if (words[i].Length + words[i + 1].Length != token.Text.Length) continue;
            if (words[i] + words[i + 1] == token.Text) return (i, 2);
        }

        // The listing joins it to its neighbour: typed "hero 9", listed "hero9".
        if (position > 0)
        {
            var joined = words.IndexOf(Core[position - 1].Text + token.Text);
            if (joined >= 0) return (joined, 1);
        }
        if (position + 1 < Core.Count)
        {
            var joined = words.IndexOf(token.Text + Core[position + 1].Text);
            if (joined >= 0) return (joined, 1);
        }

        return null;
    }

    // ── Asking the database ──────────────────────────────────────────────────────────────────

    /// <summary>
    /// The name as an FTS5 query: every required word, each with the other ways it is written.
    /// </summary>
    /// <remarks>
    /// Deliberately a little wider than <see cref="ExclusionFor"/> (plain words are matched by
    /// prefix), never narrower: the database proposes, the matcher decides.
    /// </remarks>
    public string ToFtsQuery()
    {
        if (!IdentifiedByPartNumber) return string.Join(" AND ", Core.Select((t, i) => FtsUnit(t, i)));

        // The part number as sellers write it - "1756-L61" and "1756 L61" are the same phrase to
        // the index, "1756L61" is one word - and any other number in the name. Not the words.
        var part = Core.Skip(_partStart).Take(_partLength).Select(t => t.Text.Replace('.', ' ')).ToList();
        var units = new List<string> { $"(\"{string.Join(' ', part)}\" OR \"{string.Concat(part)}\")" };
        for (var i = 0; i < Core.Count; i++)
            if (!IsPartToken(i) && Core[i].HasDigit) units.Add(FtsUnit(Core[i], i));
        return string.Join(" AND ", units);
    }

    private string FtsUnit(Token token, int position)
    {
        var alternatives = new List<string>();

        // FTS splits "5.5" into two tokens, so it is asked for as the phrase "5 5".
        var asPhrase = token.Text.Replace('.', ' ');
        // Plain words by prefix ("jacket" finds "jackets"); numbers, model codes and one- or
        // two-letter words exactly - "s"* would be every word starting with s.
        alternatives.Add(token.HasDigit || token.Text.Length < 3 ? $"\"{asPhrase}\"" : $"\"{asPhrase}\"*");

        if (token.IsNumber && !token.Text.Contains('.') && int.TryParse(token.Text, out var n))
            alternatives.Add($"\"{token.Text}{OrdinalSuffix(n)}\"");

        foreach (var split in token.SplitForms)
            alternatives.Add($"\"{string.Join(' ', split)}\"");

        foreach (var spelling in SpellingsOf(token.Text))
            if (spelling != token.Text) alternatives.Add($"\"{spelling}\"");

        // "5.5" is also written "5 1/2", and stuck to its unit ("5.5Qt" is "5" + "5qt" to the index).
        if (token.IsNumber && token.Text.Contains('.'))
        {
            if (AsMixedFraction(token.Text) is { } fraction) alternatives.Add($"\"{fraction}\"");
            if (position + 1 < Core.Count && !Core[position + 1].HasDigit)
                alternatives.Add($"\"{asPhrase}{Core[position + 1].Text}\"*");
        }
        // ...and the unit after such a number is then inside the number's own word.
        if (!token.HasDigit && position > 0 && Core[position - 1].IsNumber && Core[position - 1].Text.Contains('.'))
            alternatives.Add($"\"{Core[position - 1].Text.Replace('.', ' ')}{token.Text}\"*");

        // Joined to a neighbour: typed "hero 9", listed "hero9".
        if (!token.Text.Contains('.'))
        {
            if (position > 0 && !Core[position - 1].Text.Contains('.'))
                alternatives.Add($"\"{Core[position - 1].Text}{token.Text}\"*");
            if (position + 1 < Core.Count && !Core[position + 1].Text.Contains('.'))
                alternatives.Add($"\"{token.Text}{Core[position + 1].Text}\"*");
        }

        var distinct = alternatives.Distinct().ToList();
        return distinct.Count == 1 ? distinct[0] : "(" + string.Join(" OR ", distinct) + ")";
    }

    /// <summary>
    /// The same question for a comps table with no FTS index: one group per required word, each a
    /// list of substrings any of which satisfies it.
    /// </summary>
    public IReadOnlyList<IReadOnlyList<string>> ToLikeGroups()
    {
        var groups = new List<IReadOnlyList<string>>();
        for (var i = 0; i < Core.Count; i++)
        {
            var token = Core[i];
            if (IdentifiedByPartNumber && !token.HasDigit) continue;
            var alternatives = new List<string> { token.Text };
            foreach (var split in token.SplitForms) alternatives.Add(string.Join(' ', split));
            foreach (var spelling in SpellingsOf(token.Text)) alternatives.Add(spelling);
            if (token.IsNumber && AsMixedFraction(token.Text) is { } fraction)
            {
                var slash = fraction[..fraction.LastIndexOf(' ')] + "/" + fraction[(fraction.LastIndexOf(' ') + 1)..];   // "5 1/2"
                alternatives.Add(slash);
                alternatives.Add(slash.Replace(' ', '-'));                                                               // "5-1/2"
            }
            groups.Add(alternatives.Distinct().ToList());
        }
        return groups;
    }

    // "5.5" -> "5 1 2", the three words the index holds for "5 1/2". Halves, quarters and eighths.
    private static string? AsMixedFraction(string number)
    {
        if (!decimal.TryParse(number, NumberStyles.Number, CultureInfo.InvariantCulture, out var value)) return null;
        var whole = decimal.Truncate(value);
        var eighths = (value - whole) * 8m;
        if (whole < 1m || eighths != decimal.Truncate(eighths) || eighths == 0m) return null;
        var (top, bottom) = ((int)eighths) switch { 4 => (1, 2), 2 => (1, 4), 6 => (3, 4), var e => (e, 8) };
        return $"{whole:0} {top} {bottom}";
    }

    private static string OrdinalSuffix(int n) => (n % 100) is 11 or 12 or 13 ? "th" : (n % 10) switch
    {
        1 => "st", 2 => "nd", 3 => "rd", _ => "th",
    };

    public bool Says(string word) => _allWords.Contains(word);
}
