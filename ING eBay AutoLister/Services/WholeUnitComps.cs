using ING_eBay_AutoLister.Models;

namespace ING_eBay_AutoLister.Services;

/// <summary>
/// When the name typed is a whole product, takes the parts and accessories of it out of the sold
/// listings it is about to be priced from.
/// </summary>
/// <remarks>
/// <para>
/// The failure (live appraisal check, 2026-12-21): a Vitamix 5200 blender priced at $22, a Roomba
/// i7 at $27, AirPods Pro at $19, a Singer Featherweight at $24, a Technics SL-1200MK2 at $207.
/// Search sold listings for a product's name and most of what comes back, by count, is not the
/// product: blades and pitchers "for Vitamix 5200", a "Roomba i7 Motherboard", a "Technics
/// SL-1200MK2 Turntable Platter", a "Singer Featherweight 221 Sewing Machine Motor". Every one of
/// them carries every word of the name, so the matcher accepts them, and they outnumber the
/// machine, so the median is theirs.
/// </para>
/// <para>
/// A word list alone cannot settle it. "Lid", "case" and "dock" are in the title of a part and
/// also of a complete unit sold with its lid, case and dock, and no list of part names is ever
/// complete. A price alone cannot settle it either: cheap may be a part, or a worn one. So this
/// uses both, and only acts when they agree:
/// </para>
/// <list type="number">
/// <item>A title is SUSPECT when it carries a part or accessory word the typed name does not, and
/// that word is not an included extra ("with charging dock", "+ extra filters").</item>
/// <item>The listings that are not suspect say what a whole unit sells for (their median).</item>
/// <item>A suspect listing that sold for well under that is a part and is dropped. A suspect
/// listing that sold in the whole-unit range is a whole unit with a part in its title, and
/// stays. A title that says outright it is a piece ("replacement", "base only") has to have
/// sold for a whole unit's price to stay.</item>
/// <item>Once parts have been found that way, an unmarked listing that sold for a small fraction
/// of a whole unit is one more of them with a word this list does not know.</item>
/// </list>
/// <para>Nothing here names a brand or a product, and nothing is dropped on a word alone.</para>
/// </remarks>
public static partial class WholeUnitComps
{
    /// <summary>A suspect listing below this share of the whole-unit price is a part.</summary>
    public const decimal SuspectBelow = 0.60m;

    /// <summary>
    /// The bar for a title that says outright it is a piece ("replacement", "spare", "repair",
    /// "... only"): it stays only if it sold for at least what a whole unit does.
    /// </summary>
    public const decimal OutrightBelow = 1.00m;

    /// <summary>An unmarked listing below this share is a part too - once other parts were found.</summary>
    public const decimal UnmarkedBelow = 0.30m;

    /// <summary>Fewer unsuspected listings than this cannot say what a whole unit sells for.</summary>
    public const int MinWholeUnits = 3;

    // Nouns for a piece of something, or something that goes with it. Generic on purpose - none
    // of these is tied to a product - and incomplete on purpose: rule 4 above covers the rest.
    private static readonly HashSet<string> PartWords = new(StringComparer.Ordinal)
    {
        "replacement", "repair", "spare", "part", "motor", "motherboard", "mainboard", "pcb", "board",
        "battery", "charger", "cable", "cord", "adapter", "adaptor", "lid", "cover", "case", "sleeve",
        "pouch", "bag", "strap", "band", "bezel", "screen", "lcd", "digitizer", "glass", "housing",
        "shell", "faceplate", "plate", "knob", "button", "blade", "filter", "brush", "roller", "wheel",
        "bin", "dustbin", "remote", "controller", "manual", "instruction", "feet", "foot",
        "pedal", "belt", "bobbin", "platter", "tonearm", "headshell", "stylus", "needle", "badge",
        "decal", "sticker", "skin", "slipmat", "tip", "eartip", "pad", "earpad", "cushion", "hinge",
        "keyboard", "palmrest", "trackpad", "touchpad", "heatsink", "cap", "hood", "grip", "mount",
        "bracket", "holder", "tray", "rack", "basket", "pitcher", "container", "jar", "jug", "tamper",
        "bowl", "whisk", "hook", "attachment", "nozzle", "hose", "wand", "wrench", "seal", "gasket",
        "screw", "capacitor", "antenna", "dock", "left", "right", "plug", "socket",
        "connector", "harness", "protector", "label", "emblem", "trim", "panel", "door", "handle",
        "psu", "fan", "shroud", "hashboard", "key", "chassis",
    };

    public static bool IsPartWord(string word) => PartWords.Contains(word);

    // After one of these, what follows is something included with the item, not the item.
    private static readonly HashSet<string> BundleMarkers = new(StringComparer.Ordinal)
    {
        "with", "w", "w/", "and", "&", "+", "plus", "includes", "include", "including", "included",
        "comes", "incl", "inc",
    };

    /// <summary>
    /// The part or accessory word that makes this listing suspect, or null. Pure.
    /// </summary>
    public static string? SuspectWord(TypedQuery query, string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;

        // Whitespace words, so "w/" and a free-standing "+" or "&" are still visible.
        var raw = title.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        string? previous = null;
        string? found = null;
        foreach (var rawWord in raw)
        {
            var bare = rawWord.Trim(',', '.', ';', ':', '!', '(', ')', '[', ']', '*', '-', '"', '\'');
            if (BundleMarkers.Contains(bare) || BundleMarkers.Contains(rawWord) || rawWord.StartsWith("w/", StringComparison.Ordinal)) break;

            foreach (var word in TypedQuery.Words(rawWord))
            {
                // "base only", "headset only", "left pod only": the word before says what is all
                // that is being sold.
                if (word == "only" && previous is not null && !query.Says("only") && !query.Says(previous))
                    return previous + " only";

                var singular = word.Length > 3 && word.EndsWith('s') ? word[..^1] : word;
                if ((PartWords.Contains(word) || PartWords.Contains(singular)) && !query.Says(word) && !query.Says(singular))
                {
                    // The outright ones win over an ordinary part word earlier in the title.
                    if (SaysOutright(singular)) return singular;
                    found ??= word;
                }

                previous = word;
            }
        }
        return found;
    }

    private static bool SaysOutright(string suspectWord) =>
        suspectWord is "replacement" or "spare" or "repair" || suspectWord.EndsWith(" only", StringComparison.Ordinal);

    /// <summary>
    /// Whether the target is a typed name for a whole product - the only case this filter acts on.
    /// A name that is itself an accessory, or for-parts / broken / box-only, prices off its own kind.
    /// </summary>
    public static bool Applies(NormalizedProduct target) =>
        !target.IsAccessoryListing && !target.IsCompatibilityListing && target.NegativeKeywords.Count == 0
        && QueryFor(target) is not null;

    // The typed name's words. A miner's name is read the same way here: a hashboard or a power
    // supply sold under the miner's full name is the same problem as a blade sold under a blender's.
    private static TypedQuery? QueryFor(NormalizedProduct target)
    {
        if (TypedQuery.From(target) is { } typed) return typed;
        var text = !string.IsNullOrWhiteSpace(target.OriginalText) ? target.OriginalText : target.RawText;
        return MinerIdentity.Parse(text) is not null ? TypedQuery.Parse(text!) : null;
    }

    /// <summary>
    /// The listings to price a whole product from. Returns the input unchanged whenever the
    /// evidence is not there: no typed name, a name that is itself a part or accessory, or too few
    /// unsuspected listings to know what a whole unit sells for.
    /// </summary>
    public static List<MarketplaceComparableResult> Filter(
        NormalizedProduct target, List<MarketplaceComparableResult> comps, out int removed)
    {
        removed = 0;
        if (comps.Count < MinWholeUnits + 1 || !Applies(target)) return comps;
        var query = QueryFor(target)!;

        var suspect = comps.Select(c => SuspectWord(query, c.Title)).ToList();
        var whole = new List<decimal>();
        for (var i = 0; i < comps.Count; i++)
            if (suspect[i] is null) whole.Add(MarketPriceEstimator.UnitSoldPrice(comps[i]));
        if (whole.Count < MinWholeUnits || whole.Count == comps.Count) return comps;

        var wholeUnitPrice = MarketplacePricingCalculator.Median(whole);
        if (wholeUnitPrice <= 0m) return comps;

        var keep = new bool[comps.Count];
        var partsFound = 0;
        for (var i = 0; i < comps.Count; i++)
        {
            keep[i] = suspect[i] is null
                || MarketPriceEstimator.UnitSoldPrice(comps[i]) >= wholeUnitPrice * (SaysOutright(suspect[i]!) ? OutrightBelow : SuspectBelow);
            if (!keep[i]) partsFound++;
        }

        // Rule 4. Not when the name itself contains a part word ("PS5 controller", "Vitamix 5200
        // container"): the cheap unmarked listings there may be exactly what was asked for.
        var nameHasPartWord = query.Core.Any(t => PartWords.Contains(t.Text));
        if (partsFound >= 2 && !nameHasPartWord)
        {
            for (var i = 0; i < comps.Count; i++)
                if (keep[i] && suspect[i] is null && MarketPriceEstimator.UnitSoldPrice(comps[i]) < wholeUnitPrice * UnmarkedBelow)
                    keep[i] = false;
        }

        var kept = new List<MarketplaceComparableResult>(comps.Count);
        for (var i = 0; i < comps.Count; i++)
            if (keep[i]) kept.Add(comps[i]);

        // Never price from nothing because of this: if it would empty the set, it has misread it.
        if (kept.Count == 0) return comps;
        removed = comps.Count - kept.Count;
        return kept;
    }

    // ── The other direction: the item plus a pile of extras ─────────────────────────────────

    /// <summary>
    /// A bundle is dropped only when it also sold for more than this multiple of what the plain
    /// units did. A "bundle" that went for the ordinary price is an ordinary sale.
    /// </summary>
    public const decimal BundleAbove = 1.00m;

    // After "with" / "w/" / "+" / "&": two or more of something, or the words that say extras.
    [System.Text.RegularExpressions.GeneratedRegex(
        @"(?:\bwith\b|\bw/|\bw\b|\+|&|\band\b|\bplus\b|\binclud\w+)\s*(?:\w+\s+){0,2}?" +
        @"(?:(?:[2-9]|1\d|two|three|four|five|six)\s+(?:\w+\s+){0,2}?\w+s\b|extras?\b|games\b|accessories\b|more\b)" +
        @"|\bbundle\b|\blot\b|\bcombo\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex ExtrasSignal();

    /// <summary>
    /// The words that say this sale was the item plus extras ("w/ 2 Controllers &amp; Headset",
    /// "with 5 games", "bundle"), or null. The name is not counted against itself.
    /// </summary>
    public static string? ExtrasWord(TypedQuery query, string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        var m = ExtrasSignal().Match(title);
        if (!m.Success) return null;
        var said = m.Value.Trim();
        // "bundle" / "lot" / "kit with 2 batteries" in the name: the person asked for exactly that.
        return TypedQuery.Words(said).Any(w => w.Length > 2 && query.Says(w)) ? null : said;
    }

    /// <summary>
    /// Drops sales of the item plus extras that went for more than the plain units did.
    /// </summary>
    /// <remarks>
    /// Why (2026-12-21): "Xbox Series S console" came back at $460 against $330 real. Eight of the
    /// twenty comps were "w/ 2 Controllers &amp; Headset", "w/ 2 Controllers, Charging station" and
    /// the like. They carry every word of the name and they are the console, so nothing excluded
    /// them, but the money on top is for the extras. Same shape as the parts rule above, the other
    /// way up: the words say "more than the item", and the price agrees.
    /// </remarks>
    public static List<MarketplaceComparableResult> DropDearerBundles(
        NormalizedProduct target, List<MarketplaceComparableResult> comps, out int removed)
    {
        removed = 0;
        if (comps.Count < MinWholeUnits + 1 || !Applies(target)) return comps;
        var query = QueryFor(target)!;

        var extras = comps.Select(c => ExtrasWord(query, c.Title)).ToList();
        var plain = new List<decimal>();
        for (var i = 0; i < comps.Count; i++)
            if (extras[i] is null) plain.Add(MarketPriceEstimator.UnitSoldPrice(comps[i]));
        if (plain.Count < MinWholeUnits || plain.Count == comps.Count) return comps;

        var plainPrice = MarketplacePricingCalculator.Median(plain);
        if (plainPrice <= 0m) return comps;

        var kept = new List<MarketplaceComparableResult>(comps.Count);
        for (var i = 0; i < comps.Count; i++)
            if (extras[i] is null || MarketPriceEstimator.UnitSoldPrice(comps[i]) <= plainPrice * BundleAbove) kept.Add(comps[i]);

        removed = comps.Count - kept.Count;
        return kept;
    }
}
