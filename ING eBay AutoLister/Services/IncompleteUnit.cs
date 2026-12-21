using System.Text.RegularExpressions;

namespace ING_eBay_AutoLister.Services;

/// <summary>
/// Reads a sold listing's title for the seller saying the item is not a whole, working one:
/// "BAD HDMI", "No SSD / No OS", "won't power on", "cracked", "read description".
/// </summary>
/// <remarks>
/// A name typed for appraisal means a complete, working example. The older negative-keyword list
/// catches "for parts", "untested" and "as-is"; it does not catch a console sold with a dead HDMI
/// port or a laptop sold without its drive, which carry the full product name, look like whole
/// units to every other rule, and sell for a fraction. Nothing here names a product: these are
/// the ways sellers of anything write "something is wrong with it".
/// </remarks>
public static partial class IncompleteUnit
{
    [GeneratedRegex(
        @"\bbad\s+[a-z]{2,}" +
        @"|\b(?:no|missing|without|w/o)\s+(?:ssd|hdd|hard\s*drives?|drives?|storage|os|operating\s+system|ram|memory|power|display|video|picture|image|sound|audio|signal|motherboard|hash\s*boards?|psu)\b" +
        @"|\b(?:doesn'?t|does\s+not|won'?t|will\s+not|wont|not|no\s+longer)\s+(?:turn|power|boot|charg\w*|work\w*|read\w*|spin\w*|start\w*|hash\w*|function\w*)\b" +
        @"|\b(?:cracked|faulty|defective|bricked|blacklisted|malfunction\w*|inoperable|non[- ]?working|nonfunctional|non[- ]functional)\b" +
        @"|\b(?:icloud|activation|bios|mdm|password|account)[- ]lock(?:ed)?\b" +
        @"|\bneeds\s+(?:repair|work|service|fix\w*|a\s+new|new)\b" +
        @"|\bread\s+desc" +
        @"|\b(?:water|liquid)\s+damage" +
        @"|\b\d\s+(?:of\s+\d\s+)?hash\s*boards?\s+(?:only|working|bad|dead)\b" +
        @"|\bonly\s+(?:has\s+)?\d\s+hash\s*boards?\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex Signals();

    /// <summary>The words that say this one is incomplete or faulty, or null.</summary>
    public static string? Signal(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        var m = Signals().Match(title);
        return m.Success ? m.Value.Trim() : null;
    }

    /// <summary>
    /// Why this listing must not price the item named, or null. Never when the name itself says
    /// such a thing - somebody asking about a cracked one wants cracked ones.
    /// </summary>
    public static string? ExclusionFor(string? namedItem, string? candidateTitle)
    {
        if (Signal(candidateTitle) is not { } said) return null;
        if (Signal(namedItem) is not null) return null;
        // "Bad" as part of the name ("Bad Boy", "Breaking Bad") is not a fault report.
        if (said.StartsWith("bad", StringComparison.OrdinalIgnoreCase) && namedItem is not null
            && Regex.IsMatch(namedItem, @"\bbad\b", RegexOptions.IgnoreCase)) return null;
        return $"Listing says \"{said}\": not a whole working unit";
    }
}
