using ING_eBay_AutoLister.Models;

namespace ING_eBay_AutoLister.Services;

/// <summary>
/// The wider sold searches a snap tries when the exact one finds no sales.
/// </summary>
/// <remarks>
/// <para>
/// A sold search is a boolean AND over title words. The photo identification is told to be
/// specific, and for an unbranded item "specific" means a description: "Tiffany style stained glass
/// gooseneck table lamp leaf vine arched arm" is eleven words that no single eBay title carries, so
/// the exact search found nothing and the card said CAN'T PRICE IT — while "tiffany style gooseneck
/// table lamp" had 22 sales in six months at a $68 median (live CompsAPI, 2026-12-26).
/// </para>
/// <para>
/// So the exact name is still searched first (when it matches, it is the best evidence there is),
/// and only an empty result walks down this list: the model's own short search for the KIND of
/// item, then brand + model, then the title cut to its first words. Each step is a real sold search
/// and is labelled as what it priced against (PricedAs), so a broader match is never passed off as
/// the exact one. When every step is empty, /api/snap falls back to an estimate, labelled as one.
/// </para>
/// </remarks>
public static class SnapQueryLadder
{
    /// <summary>Most extra searches a snap will try. Each one is a live lookup and seconds of wait.</summary>
    public const int MaxRungs = 3;

    // Words that only join or describe the sentence, never the item. Dropped before cutting the
    // title short so the words kept are the ones a listing title would actually carry.
    private static readonly HashSet<string> Filler = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "an", "and", "the", "with", "for", "of", "in", "on", "w", "w/", "&", "-", "+", "/",
    };

    /// <summary>
    /// The broader searches to try after <paramref name="exactTitle"/> found nothing, best first,
    /// each different from the exact title and from each other. At most <see cref="MaxRungs"/>.
    /// </summary>
    public static IReadOnlyList<string> Broader(string exactTitle, SnapIdentity? identity)
    {
        var tried = new HashSet<string>(StringComparer.Ordinal) { Key(exactTitle) };
        var rungs = new List<string>();

        void Add(string? candidate, int minWords = 2)
        {
            var text = Collapse(candidate);
            if (text.Length == 0 || Words(text).Count < minWords) return;
            if (!tried.Add(Key(text))) return;
            rungs.Add(text);
        }

        Add(identity?.BroadSearch);
        // Brand + model is a strong search when both were legible; a model number alone can be.
        if (identity is { Model.Length: > 0 })
            Add($"{identity.Brand} {identity.Model}", minWords: 1);
        Add(Shorten(exactTitle, 5));
        Add(Shorten(exactTitle, 3));

        return rungs.Take(MaxRungs).ToList();
    }

    /// <summary>The first <paramref name="words"/> item words of a title, filler dropped.</summary>
    public static string Shorten(string? title, int words) =>
        string.Join(' ', Words(Collapse(title)).Where(w => !Filler.Contains(w)).Take(words));

    private static List<string> Words(string text) =>
        text.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();

    private static string Collapse(string? text) =>
        string.Join(' ', (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string Key(string? text) => AiEstimateStore.KeyOf(text);
}
