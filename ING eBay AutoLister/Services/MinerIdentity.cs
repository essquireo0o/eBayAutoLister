using System.Globalization;
using System.Text.RegularExpressions;

namespace ING_eBay_AutoLister.Services;

/// <summary>
/// Which ASIC miner a title names: the series ("S19"), the version of it ("j", "k", "Pro", "XP",
/// "Hydro", "+") and the rated hashrate ("95TH").
/// </summary>
/// <remarks>
/// <para>
/// Why (live appraisal check, 2026-12-21): "Bitmain Antminer S19 95TH" came back at $735 when real
/// ones sell around $110. The matcher lets a bare "S19" find "S19j", "S19k Pro" and "S19 XP" - it
/// compares the series by prefix - and counts a hashrate as a conflict only when both titles state
/// one. So a search that happened to return mostly newer, dearer members of the family, some
/// without a hashrate in the title, priced the old 95T machine as one of them.
/// </para>
/// <para>
/// For a miner the version and the hashrate are the product. An S19 XP is a different machine
/// from an S19, and a 95T from a 141T. This reads both the way sellers write them ("S19XP",
/// "S19 XP", "S19j Pro+", "95TH/s", "95 Th", "95T") so that a typed name with a hashrate can be
/// asked of the sold listings exactly.
/// </para>
/// </remarks>
public sealed partial record MinerIdentity(string Series, string Version, double? Hashrate, char HashrateUnit)
{
    // The series anchored on a known ASIC prefix, with whatever is glued to it ("S19XP", "S19j",
    // "M30S+", "KS3M"). Same prefixes ComparableMatcher has always used.
    [GeneratedRegex(@"\b((?:KS|KA|KD|DZ|M|S|T|L|Z|E|X|A)\d{1,4})([A-Za-z]{0,5})(\+{0,2})(?![A-Za-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex SeriesToken();

    // Either case: sellers write "21th" as often as "21TH", and a listing whose hashrate went unread
    // was refused as not stating one (KS5 Pro, 2027-01-01).
    [GeneratedRegex(@"(\d+(?:\.\d+)?)\s*([TGMPK])H(?:/?s)?\b", RegexOptions.IgnoreCase)]
    private static partial Regex HashrateExplicit();

    [GeneratedRegex(@"\b(\d+(?:\.\d+)?)\s*[Tt]\b")]
    private static partial Regex HashrateBareT();

    // Words after the series that name a different machine in the same family, longest first so
    // "hydro" is not read as "hyd" + "ro".
    private static readonly string[] VersionWords = ["hydro", "hyd", "pro", "plus", "xp", "se", "max", "j", "k", "i", "a", "s"];

    /// <summary>The miner a title names, or null when it states no recognisable series.</summary>
    public static MinerIdentity? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || !ComparableMatcher.LooksLikeMiner(text)) return null;
        // The first token that reads as series + version. "A113D" (a control board's chip) has
        // the shape of a series and is passed over: "d" is not a version of anything.
        var parts = new SortedSet<string>(StringComparer.Ordinal);
        Match? m = null;
        foreach (Match candidate in SeriesToken().Matches(text))
        {
            if (!ReadVersion(candidate.Groups[2].Value.ToLowerInvariant(), parts)) continue;
            m = candidate;
            break;
        }
        if (m is null) return null;
        if (m.Groups[3].Value.Length > 0) parts.Add("plus");

        // The words right after the series, for as long as they are version words: "S19 XP",
        // "S19j Pro+", "S19 Pro Hyd".
        var rest = text[(m.Index + m.Length)..];
        foreach (var raw in rest.Split([' ', '\t', '_', '-', '/', ',', '(', ')'], StringSplitOptions.RemoveEmptyEntries).Take(3))
        {
            var word = raw.ToLowerInvariant();
            var plus = word.EndsWith('+');
            word = word.TrimEnd('+');
            if (word.Length == 0 && plus) { parts.Add("plus"); continue; }
            // One-letter versions only count glued to the series ("S19j"); a loose "a" or "s" is a word.
            if (word.Length < 2 || !ReadVersion(word, parts)) break;
            if (plus) parts.Add("plus");
        }

        double? rate = null;
        var unit = ' ';
        var h = HashrateExplicit().Match(text);
        if (h.Success && double.TryParse(h.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
        {
            rate = v;
            unit = char.ToUpperInvariant(h.Groups[2].Value[0]);
        }
        else
        {
            var b = HashrateBareT().Match(text);
            if (b.Success && double.TryParse(b.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var bv))
            {
                rate = bv;
                unit = 'T';
            }
        }

        return new MinerIdentity(m.Groups[1].Value.ToUpperInvariant(), string.Join(' ', parts.Select(p => p == "hyd" ? "hydro" : p).Distinct()), rate, unit);
    }

    // "jpro" -> j, pro. False when the letters are not made of version words at all.
    private static bool ReadVersion(string letters, SortedSet<string> into)
    {
        var found = new List<string>();
        var at = 0;
        while (at < letters.Length)
        {
            var word = VersionWords.FirstOrDefault(w => string.CompareOrdinal(letters, at, w, 0, w.Length) == 0);
            if (word is null) return false;
            found.Add(word);
            at += word.Length;
        }
        foreach (var f in found) into.Add(f);
        return true;
    }

    public bool SameMachine(MinerIdentity other) => Series == other.Series && Version == other.Version;

    public bool SameHashrate(MinerIdentity other) =>
        Hashrate is { } a && other.Hashrate is { } b && HashrateUnit == other.HashrateUnit && Math.Abs(a - b) <= 0.5;

    /// <summary>
    /// Why a sold listing is not the miner named, or null. Strict: the same series, the same
    /// version, and - when the name states a hashrate - the same hashrate stated in the listing.
    /// This is the bar for the search that asks for the machine by name; ComparableMatcher on its
    /// own stays with "conflict, not absence".
    /// </summary>
    public string? ExclusionFor(string? candidateTitle)
    {
        var other = Parse(candidateTitle);
        if (other is null) return "Listing does not name a miner series";
        if (!SameMachine(other))
            return $"Miner version conflict ({Describe()} vs {other.Describe()})";
        if (Hashrate is not null && !SameHashrate(other))
            return other.Hashrate is null
                ? $"Listing does not state a hashrate, the miner named is {Hashrate:0.##}{HashrateUnit}H"
                : $"Hashrate conflict ({Hashrate:0.##}{HashrateUnit}H vs {other.Hashrate:0.##}{other.HashrateUnit}H)";
        return null;
    }

    /// <summary>
    /// Words in the version that are a different machine, not a revision letter: "S19 Pro" and
    /// "S19 XP" are not an "S19", while "S19j" against "S19" is left to the hashrate.
    /// </summary>
    public string? VersionWordConflict(MinerIdentity other)
    {
        if (Series != other.Series) return null;
        var mine = Version.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length > 1).ToHashSet();
        var theirs = other.Version.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length > 1).ToHashSet();
        return mine.SetEquals(theirs) ? null : $"Miner version conflict ({Describe()} vs {other.Describe()})";
    }

    public string Describe() => Version.Length > 0 ? $"{Series} {Version}" : Series;

    /// <summary>The machine as an FTS5 query: the series (any version, the filter decides) and the hashrate as written.</summary>
    public string ToFtsQuery()
    {
        var series = $"\"{Series.ToLowerInvariant()}\"*";
        var rate = HashrateForms();
        return rate.Count == 0 ? series : series + " AND (" + string.Join(" OR ", rate.Select(r => r.EndsWith('h') ? $"\"{r}\"*" : $"\"{r}\"")) + ")";
    }

    /// <summary>The same question for a table with no FTS index.</summary>
    public IReadOnlyList<IReadOnlyList<string>> ToLikeGroups()
    {
        var groups = new List<IReadOnlyList<string>> { new[] { Series.ToLowerInvariant() } };
        var rate = HashrateForms();
        if (rate.Count > 0) groups.Add(rate);
        return groups;
    }

    // "95th", "95 th", "95t", "95 t" - what FTS and LIKE both see for "95TH/s", "95 Th", "95T".
    private List<string> HashrateForms()
    {
        if (Hashrate is not { } rate) return [];
        var number = rate.ToString("0.##", CultureInfo.InvariantCulture);
        var u = char.ToLowerInvariant(HashrateUnit);
        var forms = new List<string> { $"{number}{u}h", $"{number} {u}h" };
        if (u == 't') { forms.Add($"{number}t"); forms.Add($"{number} t"); }
        return forms;
    }
}
