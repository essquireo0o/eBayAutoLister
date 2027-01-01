using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using ING_eBay_AutoLister.Models;
using Microsoft.Data.Sqlite;

namespace ING_eBay_AutoLister.Services;

// Read-only access to the externally-maintained SoldListings table (see ExternalMarketplaceDb).
// Every method here only ever runs SELECT statements — nothing creates, renames, deletes, or
// overwrites the database, the table, or any row in it.
public interface IMarketplaceRepository
{
    Task<bool> IsAvailableAsync(CancellationToken ct = default);

    Task<IReadOnlyList<MarketplaceComparableResult>> SearchByPartNumberAsync(
        string partNumber, MarketplaceSearchFilters? filters = null, int limit = 12, CancellationToken ct = default);

    Task<IReadOnlyList<MarketplaceComparableResult>> SearchByModelAsync(
        string model, MarketplaceSearchFilters? filters = null, int limit = 12, CancellationToken ct = default);

    Task<IReadOnlyList<MarketplaceComparableResult>> SearchByBrandAsync(
        string brand, string? additionalKeywords = null, MarketplaceSearchFilters? filters = null, int limit = 12, CancellationToken ct = default);

    Task<IReadOnlyList<MarketplaceComparableResult>> SearchByKeywordAsync(
        string keywords, MarketplaceSearchFilters? filters = null, int limit = 12, CancellationToken ct = default);

    // Tiered lookup, strongest identifier first: exact Part Number, then exact Model, then
    // Brand + Model, then Brand + Category, then bare Keywords — stopping at the first tier
    // with a reliable match, then returns stats + suggested price computed from that tier's
    // comparables. Never throws for "no data" conditions — a request that finds nothing just
    // comes back with MatchCount = 0. Normally fed from a ProductIdentity (see
    // ProductIdentityExtractor) rather than built by hand.
    Task<MarketplacePricingSummary> FindComparablesAsync(MarketplaceLookupRequest request, CancellationToken ct = default);
}

// NOTE on SoldListings' Brand/Model/Category columns: they are always NULL in the real,
// externally-maintained production database (confirmed against C:\INGListing\Data\Marketplace.db
// directly — 0 of ~396k rows have any of the three set). This repository has never queried those
// columns — every tier below already narrows candidates via a Title LIKE search built from the
// caller's identity fields, then scores each candidate's own Title (+ RawJson) in C#. What WAS
// missing is real identity-aware scoring: candidates were ranked with MarketplaceMatcher's coarse
// word-overlap bands, with no negative-keyword rejection, no quantity/generation/capacity conflict
// detection, and no use of RawJson (a SerpApi eBay-scrape blob with real condition/buying-format/
// seller/epid data, unlike the empty flat columns). ComparableMatcher/ProductNormalizer now do that
// scoring instead of MarketplaceMatcher.Score's simple bands.
public sealed class MarketplaceRepository(
    ExternalMarketplaceDb db, ActionLog log, LiquidityScoringService liquidity,
    ProductNormalizer normalizer, ComparableMatcher matcher) : IMarketplaceRepository
{
    // Rows pulled from SQL before C# scoring narrows them down — bounds the cost of a LIKE scan
    // against a table that "may contain millions of rows" regardless of how common the words are.
    private const int SqlCandidateLimit = 500;

    // A typed name's search is exact about every word, so the rows it returns are nearly all the
    // right product line and it can afford to read far more of them. It needs to: the parts and
    // accessories of a popular product outnumber the product, and WholeUnitComps can only tell
    // them apart with a real sample of both in hand.
    private const int TypedCandidateLimit = 2000;

    // Enough accepted comps to price from and to tell whole units from parts. Matching stops
    // here; rows are read newest-first, so what is left unread is the oldest.
    private const int AcceptedEnough = 200;

    // The typed-name search answers on its own with at least this many; with fewer, the older
    // tiers are tried as well and the fuller answer wins.
    private const int TypedTierIsEnough = 5;

    /// <summary>
    /// About how many candidate rows are read for the price sample once the newest
    /// <see cref="AcceptedEnough"/> are in hand: the rest are taken at an even stride, so the
    /// sample reaches as far back as the candidates do instead of stopping at last Tuesday.
    /// </summary>
    private const int PriceSampleScan = 700;

    /// <summary>How far back the price sample reaches, when there are enough sales inside it.</summary>
    public const int PriceSampleDays = 60;

    public async Task<bool> IsAvailableAsync(CancellationToken ct = default)
    {
        if (!db.DatabaseFileExists) return false;
        try
        {
            using var connection = await db.OpenReadOnlyAsync(ct);
            return await TableExistsAsync(connection, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            log.Add("Warning", "Marketplace database unavailable", ex.Message);
            return false;
        }
    }

    public Task<IReadOnlyList<MarketplaceComparableResult>> SearchByPartNumberAsync(
        string partNumber, MarketplaceSearchFilters? filters = null, int limit = 12, CancellationToken ct = default) =>
        ShownAsync(partNumber, BuildTarget(partNumber: partNumber, condition: filters?.Condition), strict: true, filters, limit, ct);

    public Task<IReadOnlyList<MarketplaceComparableResult>> SearchByModelAsync(
        string model, MarketplaceSearchFilters? filters = null, int limit = 12, CancellationToken ct = default) =>
        ShownAsync(model, BuildTarget(model: model, condition: filters?.Condition), strict: true, filters, limit, ct);

    public Task<IReadOnlyList<MarketplaceComparableResult>> SearchByBrandAsync(
        string brand, string? additionalKeywords = null, MarketplaceSearchFilters? filters = null, int limit = 12, CancellationToken ct = default) =>
        ShownAsync(
            string.IsNullOrWhiteSpace(additionalKeywords) ? brand : $"{brand} {additionalKeywords}",
            BuildTarget(brand: brand, model: additionalKeywords, condition: filters?.Condition),
            strict: true, filters, limit, ct);

    public Task<IReadOnlyList<MarketplaceComparableResult>> SearchByKeywordAsync(
        string keywords, MarketplaceSearchFilters? filters = null, int limit = 12, CancellationToken ct = default) =>
        ShownAsync(keywords, normalizer.Normalize(keywords), strict: false, filters, limit, ct);

    public async Task<MarketplacePricingSummary> FindComparablesAsync(MarketplaceLookupRequest request, CancellationToken ct = default)
    {
        var filters = string.IsNullOrWhiteSpace(request.Condition) ? null : new MarketplaceSearchFilters { Condition = request.Condition };
        var limit = request.MaxComparables > 0 ? request.MaxComparables : 12;
        var target = BuildTarget(request.Brand, request.Model, request.PartNumber, request.Category, request.Condition, request.Keywords);

        (string Tier, string Query, SearchOutcome Results)? hit = null;

        if (!db.DatabaseFileExists)
        {
            log.Add("Warning", "Marketplace lookup skipped", $"Database file not found at {db.DatabasePath}.");
        }
        else
        {
            // One connection shared across every tier this lookup tries, instead of each tier
            // opening (and PRAGMA/table-checking) its own — pricing one item that doesn't match
            // on an early tier used to open up to 5 separate SQLite connections.
            using var connection = await db.OpenReadOnlyAsync(ct);
            if (!await TableExistsAsync(connection, ct))
            {
                log.Add("Warning", "Marketplace lookup skipped", "SoldListings table not found.");
            }
            else
            {
                // 0) The typed name, word for word. A short name ("Garmin Fenix 6 Pro") is asked
                // for exactly as typed - every word including the one-character ones and "pro",
                // in whichever spelling a seller used - before the tiers below, which search on
                // pieces of it and were answering with other variants. See TypedQuery.
                var typed = TypedQuery.From(target);
                // A miner is asked for by series, version and hashrate instead - see MinerIdentity.
                var miner = typed is null ? MinerIdentity.Parse(request.Keywords) : null;
                var named = typed is not null ? NamedSearch.For(typed) : miner is not null ? NamedSearch.For(miner) : null;
                (string Tier, string Query, SearchOutcome Results)? typedHit = null;
                if (named is not null && !string.IsNullOrWhiteSpace(request.Keywords))
                {
                    var results = await SearchAsync(request.Keywords, target, strict: true, filters, limit, connection, ct, named);
                    if (results.Count > 0) typedHit = ("typed name", request.Keywords, results);
                    if (results.Count >= TypedTierIsEnough) hit = typedHit;
                }

                // 1) Exact Part Number — the single most specific identifier a product can have.
                if (hit is null && !string.IsNullOrWhiteSpace(request.PartNumber))
                {
                    var results = await SearchAsync(request.PartNumber, target, strict: true, filters, limit, connection, ct);
                    if (results.Count > 0) hit = ("part number", request.PartNumber, results);
                }
                // 2) Exact Model.
                if (hit is null && !string.IsNullOrWhiteSpace(request.Model))
                {
                    var results = await SearchAsync(request.Model, target, strict: true, filters, limit, connection, ct);
                    if (results.Count > 0) hit = ("model", request.Model, results);
                }
                // 3) Brand + Model — narrower than model alone (rules out a same-numbered model
                // from a different manufacturer) when both are known.
                if (hit is null && !string.IsNullOrWhiteSpace(request.Brand) && !string.IsNullOrWhiteSpace(request.Model))
                {
                    var query = $"{request.Brand} {request.Model}".Trim();
                    var results = await SearchAsync(query, target, strict: true, filters, limit, connection, ct);
                    if (results.Count > 0) hit = ("brand + model", query, results);
                }
                // 4) Brand + Category — no model known, but knowing the brand and what kind of
                // thing it is still beats a completely open-ended keyword search.
                if (hit is null && !string.IsNullOrWhiteSpace(request.Brand) && !string.IsNullOrWhiteSpace(request.Category))
                {
                    var query = $"{request.Brand} {request.Category}".Trim();
                    var results = await SearchAsync(query, target, strict: true, filters, limit, connection, ct);
                    if (results.Count > 0) hit = ("brand + category", query, results);
                }
                // 5) Generic keywords — last resort.
                if (hit is null && !string.IsNullOrWhiteSpace(request.Keywords))
                {
                    var results = await SearchAsync(request.Keywords, target, strict: false, filters, limit, connection, ct);
                    if (results.Count > 0) hit = ("keyword", request.Keywords, results);
                }

                // A thin typed-name answer still beats a thinner one from the tiers below.
                if (typedHit is not null && (hit is null || typedHit.Value.Results.Count >= hit.Value.Results.Count))
                    hit = typedHit;
            }
        }

        var effectiveQuery = hit?.Query ?? request.PartNumber ?? request.Model ?? request.Brand ?? request.Keywords ?? "";
        var summary = MarketplacePricingCalculator.Summarize(
            effectiveQuery, hit?.Results.Shown ?? [], request.Condition,
            liquidityService: liquidity, activeCompetitionCount: request.ActiveCompetitionCount);
        if (hit is not null && hit.Value.Results.PriceSample.Count > summary.ComparableListings.Count)
            summary.PriceSample = hit.Value.Results.PriceSample.ToList();

        log.Add(summary.MatchCount > 0 ? "Info" : "Warning", "Marketplace pricing lookup",
            summary.MatchCount > 0
                ? $"Tier: {hit!.Value.Tier}; Query: \"{effectiveQuery}\"; Matches: {summary.MatchCount}; " +
                  $"Suggested: {summary.SuggestedResalePrice:C}; Confidence: {summary.ConfidenceScore}"
                : $"Query: \"{effectiveQuery}\"; No reliable local sold-history matches found.");

        return summary;
    }

    // Builds the NormalizedProduct ComparableMatcher scores candidates against. Prefers already-
    // extracted identity fields (typically from ProductIdentityExtractor upstream) over re-deriving
    // them from Keywords text, since the caller's explicit fields are the more authoritative source
    // when both are available.
    private NormalizedProduct BuildTarget(
        string? brand = null, string? model = null, string? partNumber = null,
        string? category = null, string? condition = null, string? keywords = null)
    {
        var target = !string.IsNullOrWhiteSpace(keywords) ? normalizer.Normalize(keywords) : new NormalizedProduct();
        if (!string.IsNullOrWhiteSpace(brand)) target.Brand = brand;
        if (!string.IsNullOrWhiteSpace(model)) target.Model = model;
        if (!string.IsNullOrWhiteSpace(partNumber)) target.PartNumber = partNumber;
        if (!string.IsNullOrWhiteSpace(category)) target.Category = category;
        if (!string.IsNullOrWhiteSpace(condition)) target.Condition = condition;
        return target;
    }

    // ── Core search ──────────────────────────────────────────────────────────

    // Standalone entry point (used by the public SearchByXAsync methods, and tests) — opens and
    // tears down its own connection for a single, one-off search.
    /// <summary>What one search found: the few to show, and the many to price from.</summary>
    private sealed record SearchOutcome(
        IReadOnlyList<MarketplaceComparableResult> Shown, IReadOnlyList<MarketplaceComparableResult> PriceSample)
    {
        public static readonly SearchOutcome Nothing = new([], []);
        public int Count => Shown.Count;
    }

    /// <summary>
    /// A search that asks for the item by name: what to ask the index, what to ask a table without
    /// one, and the word-for-word test each row must then pass.
    /// </summary>
    private sealed record NamedSearch(
        string Fts, IReadOnlyList<IReadOnlyList<string>> LikeGroups, Func<string, string?> ExclusionFor, bool ExactMachine = false)
    {
        public static NamedSearch For(TypedQuery typed) =>
            new(typed.ToFtsQuery(), typed.ToLikeGroups(), title => typed.ExclusionFor(title, everyWord: true));

        public static NamedSearch For(MinerIdentity miner) =>
            new(miner.ToFtsQuery(), miner.ToLikeGroups(), miner.ExclusionFor, ExactMachine: true);
    }

    private async Task<IReadOnlyList<MarketplaceComparableResult>> ShownAsync(
        string sqlQueryText, NormalizedProduct target, bool strict, MarketplaceSearchFilters? filters, int limit, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sqlQueryText)) return [];

        if (!db.DatabaseFileExists)
        {
            log.Add("Warning", "Marketplace lookup skipped", $"Database file not found at {db.DatabasePath}.");
            return [];
        }

        using var connection = await db.OpenReadOnlyAsync(ct);

        if (!await TableExistsAsync(connection, ct))
        {
            log.Add("Warning", "Marketplace lookup skipped", "SoldListings table not found.");
            return [];
        }

        return (await SearchAsync(sqlQueryText, target, strict, filters, limit, connection, ct)).Shown;
    }

    // Shared-connection core — lets FindComparablesAsync run all of its lookup tiers against one
    // already-open connection instead of each tier opening its own.
    private async Task<SearchOutcome> SearchAsync(
        string sqlQueryText, NormalizedProduct target, bool strict, MarketplaceSearchFilters? filters, int limit, SqliteConnection connection, CancellationToken ct,
        NamedSearch? typed = null)
    {
        if (string.IsNullOrWhiteSpace(sqlQueryText)) return SearchOutcome.Nothing;

        var importantWords = MarketplaceMatcher.ImportantWords(MarketplaceMatcher.Normalize(sqlQueryText));
        if (importantWords.Count == 0 && typed is null) return SearchOutcome.Nothing; // nothing but generic words — refuse to "match" on that

        var sw = Stopwatch.StartNew();
        try
        {
            var rows = await FetchCandidatesAsync(connection, sqlQueryText, importantWords, strict, filters, ct, typed);

            // A whole product typed by name: a bare "case"/"cover" in a title is weighed against
            // what the listing sold for (WholeUnitComps, below) rather than excluded on the word.
            var wholeUnit = WholeUnitComps.Applies(target);
            var namedItem = !string.IsNullOrWhiteSpace(target.OriginalText) ? target.OriginalText : target.RawText;
            var rejected = 0;
            var noPrice = 0;

            // Two readings of the same rows, in one pass. `accepted` is what this always was: the
            // newest AcceptedEnough sales, from which the few shown are picked. `sampled` is for
            // the price: one row in every `stride`, all the way down the candidates, so it covers
            // as many weeks as they do. While the newest are still being collected every row is
            // read (the ones on the stride go to both); after that only the stride is.
            var stride = Math.Max(1, rows.Count / PriceSampleScan);
            var accepted = new List<MarketplaceComparableResult>();
            var sampled = new List<MarketplaceComparableResult>();
            for (var at = 0; at < rows.Count; at++)
            {
                var onStride = at % stride == 0;
                var collectingNewest = accepted.Count < AcceptedEnough;   // rows arrive newest-first
                if (!collectingNewest && !onStride) continue;

                var row = rows[at];
                // A sale with no price is not a comparable. 0.0 rows are in the table (a price the
                // collector could not read) and each one counted as a real $0 sale in the median.
                if (row.Price <= 0m) { noPrice++; continue; }

                // Asked for word for word, so answered word for word: the database's own matching
                // is by prefix and substring and returns more than that.
                if (typed is not null && typed.ExclusionFor(row.Title) is not null) { rejected++; continue; }
                // ...and asked for by name means a whole, working one - see IncompleteUnit.
                if (typed is not null && IncompleteUnit.ExclusionFor(namedItem, row.Title) is not null) { rejected++; continue; }

                var candidate = BuildResult(row);
                var match = matcher.Match(target, candidate, deferAccessoryWords: wholeUnit);
                if (match.Excluded) { rejected++; continue; }
                // A miner that passed the test above IS the machine named: same series, version and
                // hashrate. The word-overlap score on top of that (49 for one title, 50 for the
                // next) must not decide which of its sales are strong enough to price from.
                candidate.MatchScore = typed is { ExactMachine: true }
                    ? Math.Max(match.MatchConfidence, MarketPriceEstimator.StrongMatchThreshold)
                    : match.MatchConfidence;
                if (collectingNewest) accepted.Add(candidate);
                if (onStride) sampled.Add(candidate);
            }

            var final = Settle(accepted, target, wholeUnit, filters, out var partsRemoved)
                .OrderByDescending(r => r.MatchScore)
                .ThenByDescending(r => r.SoldDate ?? DateTime.MinValue)
                .Take(limit)
                .ToList();

            var priceSample = PriceSampleFrom(Settle(sampled, target, wholeUnit, filters, out _), final, target, wholeUnit, limit);

            sw.Stop();
            log.Add("Info", "Marketplace search executed",
                $"Query: \"{sqlQueryText}\" ({(strict ? "strict" : "broad")}); Candidates: {rows.Count}; " +
                $"Rejected by matcher: {rejected}; No price: {noPrice}; Accepted: {accepted.Count}; " +
                $"Parts/accessories removed: {partsRemoved}; Returned: {final.Count}; Price sample: {priceSample.Count}; " +
                $"Duration: {sw.ElapsedMilliseconds}ms");

            return new SearchOutcome(final, priceSample);
        }
        catch (OperationCanceledException)
        {
            throw; // cooperative cancellation — let the caller see it, not a "failed" log entry
        }
        catch (SqliteException ex)
        {
            // Covers "database is locked", "no such table", permission errors, etc. — all of
            // this must degrade to "no local data" rather than take down the caller.
            sw.Stop();
            log.Add("Warning", "Marketplace lookup failed", ex.Message);
            return SearchOutcome.Nothing;
        }
        catch (Exception ex)
        {
            sw.Stop();
            log.Add("Warning", "Marketplace lookup failed", ex.Message);
            return SearchOutcome.Nothing;
        }
    }

    // One listing once, parts and accessories weighed against the sale price, and the caller's
    // date filters - the same steps for the rows shown and the rows priced from.
    private static List<MarketplaceComparableResult> Settle(
        List<MarketplaceComparableResult> comps, NormalizedProduct target, bool wholeUnit,
        MarketplaceSearchFilters? filters, out int partsRemoved)
    {
        partsRemoved = 0;
        var scored = MarketplaceMatcher.DeduplicateByItemId(comps);
        if (wholeUnit) scored = WholeUnitComps.Filter(target, scored, out partsRemoved);

        if (filters?.SoldAfter is DateTime after)
            scored = scored.Where(r => r.SoldDate is null || r.SoldDate >= after).ToList();
        if (filters?.SoldBefore is DateTime before)
            scored = scored.Where(r => r.SoldDate is null || r.SoldDate <= before).ToList();
        return scored;
    }

    /// <summary>
    /// The sales to price from: as good a match as the ones shown, from the last
    /// <see cref="PriceSampleDays"/> days when that leaves enough of them, with the item-plus-extras
    /// sales that went for more than the plain ones taken out.
    /// </summary>
    private static List<MarketplaceComparableResult> PriceSampleFrom(
        List<MarketplaceComparableResult> sampled, List<MarketplaceComparableResult> shown,
        NormalizedProduct target, bool wholeUnit, int limit)
    {
        if (shown.Count == 0) return [];

        // Never weaker evidence than what is shown: a sample padded with looser matches would
        // trade the right item for a bigger count.
        var floor = shown.Min(r => r.MatchScore);
        var sample = sampled.Where(r => r.MatchScore >= floor).ToList();

        var dated = sample.Where(r => r.SoldDate.HasValue).Select(r => r.SoldDate!.Value).ToList();
        if (dated.Count > 0)
        {
            var since = dated.Max().AddDays(-PriceSampleDays);
            var recent = sample.Where(r => r.SoldDate is null || r.SoldDate >= since).ToList();
            if (recent.Count >= Math.Max(limit, 1)) sample = recent;
        }

        if (wholeUnit) sample = WholeUnitComps.DropDearerBundles(target, sample, out _);
        return sample;
    }

    private readonly record struct CandidateRow(
        string ItemId, string Title, decimal Price, decimal Shipping,
        string? Condition, string? Seller, string? SoldDate, string? ItemUrl, string? ImageUrl, string? RawJson);

    private static async Task<List<CandidateRow>> FetchCandidatesAsync(
        SqliteConnection connection, string queryText, List<string> importantWords,
        bool strict, MarketplaceSearchFilters? filters, CancellationToken ct, NamedSearch? typed = null)
    {
        using var command = connection.CreateCommand();

        var wordClauses = new List<string>();
        for (var i = 0; i < importantWords.Count; i++)
        {
            var p = $"@w{i}";
            command.Parameters.AddWithValue(p, $"%{importantWords[i]}%");
            wordClauses.Add($"Title LIKE {p}");
        }

        string matchClause;
        if (typed is not null)
        {
            // One group per required word of the typed name; any spelling of it satisfies the group.
            var groups = new List<string>();
            var g = 0;
            foreach (var alternatives in typed.LikeGroups)
            {
                var likes = new List<string>();
                foreach (var alternative in alternatives)
                {
                    var p = $"@t{g++}";
                    command.Parameters.AddWithValue(p, $"%{alternative}%");
                    likes.Add($"Title LIKE {p}");
                }
                groups.Add("(" + string.Join(" OR ", likes) + ")");
            }
            matchClause = "(" + string.Join(" AND ", groups) + ")";
        }
        else if (strict)
        {
            command.Parameters.AddWithValue("@phrase", $"%{MarketplaceMatcher.Normalize(queryText)}%");
            matchClause = $"(Title LIKE @phrase OR ({string.Join(" AND ", wordClauses)}))";
        }
        else
        {
            matchClause = $"({string.Join(" OR ", wordClauses)})";
        }

        var where = new List<string> { matchClause };
        if (filters?.MinPrice is decimal minPrice) { where.Add("Price >= @minPrice"); command.Parameters.AddWithValue("@minPrice", minPrice); }
        if (filters?.MaxPrice is decimal maxPrice) { where.Add("Price <= @maxPrice"); command.Parameters.AddWithValue("@maxPrice", maxPrice); }
        if (!string.IsNullOrWhiteSpace(filters?.Condition))
        {
            // Condition is free text in the real data ("Pre-Owned", "Refurbished in excellent
            // condition", "Brand New Merrell", ...) — a substring match tolerates that mess far
            // better than requiring an exact value.
            //
            // Callers also pass eBay's condition GROUP ("USED", "NEW", "REFURBISHED",
            // "FOR_PARTS", or an enum such as USED_GOOD). Those words are not what the rows
            // say: 1.48M of 3M are "Pre-Owned" and `LIKE '%USED%'` matched 8, so every
            // condition-filtered lookup came back empty. A group is matched by the wordings
            // eBay actually prints for it.
            var patterns = ConditionPatterns(filters.Condition);
            var clauses = new List<string>();
            for (var i = 0; i < patterns.Length; i++)
            {
                clauses.Add($"Condition LIKE @condition{i}");
                command.Parameters.AddWithValue($"@condition{i}", $"%{patterns[i]}%");
            }
            where.Add($"({string.Join(" OR ", clauses)})");
        }

        command.Parameters.AddWithValue("@sqlLimit", typed is not null ? TypedCandidateLimit : SqlCandidateLimit);

        // `Title LIKE '%word%'` cannot use an index — a leading wildcard defeats the B-tree —
        // so every lookup scanned the whole table. Common words hid it (LIMIT fills early and
        // returns in 0.04s), but a rare term scanned all 900k rows / 2 GB: measured 3.50s for
        // "s21e xp hydro" and 4.05s for "whatsminer m66s". Rare is exactly what a specific
        // model number is, so the slow path was the one that mattered most.
        //
        // SoldTitles is an FTS5 index over Title (built by BitData/build_title_fts.py and kept
        // current by triggers). The same searches return in under a millisecond through it.
        // When it is absent — an older comps DB, or the hosted copy — this falls back to the
        // LIKE query unchanged, so nothing depends on the index existing.
        //
        // NEWEST FIRST, in both branches. Without an ORDER BY the LIMIT kept the first rows the
        // index walked, which are the OLDEST (lowest rowid) - so for any name with more matches
        // than the limit, the pricing set was the oldest slice of the table, and the rows a live
        // lookup had filed a second earlier (the highest rowids) were never read at all.
        if (await FtsAvailableAsync(connection, ct) && (importantWords.Count > 0 || typed is not null))
        {
            // FTS matches whole words where LIKE matched substrings, so each word gets a
            // prefix wildcard: "s19*" still finds "S19j", which "%s19%" did.
            var terms = typed is not null ? typed.Fts : string.Join(" ", importantWords
                .Select(w => "\"" + w.Replace("\"", "") + "\"*"));
            command.Parameters.AddWithValue("@fts", terms);
            var extra = where.Skip(1).ToList();   // keep price/condition filters, drop the LIKE
            var tail = extra.Count > 0 ? " AND " + string.Join(" AND ", extra) : "";
            command.CommandText = $"""
                SELECT l.ItemId, l.Title, l.Price, l.Shipping, l.Condition, l.Seller,
                       l.SoldDate, l.ItemUrl, l.ImageUrl, l.RawJson
                FROM {FtsTable} f
                JOIN {ExternalMarketplaceDb.SoldListingsTable} l ON l.rowid = f.rowid
                WHERE {FtsTable} MATCH @fts{tail}
                ORDER BY f.rowid DESC
                LIMIT @sqlLimit;
                """;
        }
        else
        {
            command.CommandText = $"""
                SELECT ItemId, Title, Price, Shipping, Condition, Seller, SoldDate, ItemUrl, ImageUrl, RawJson
                FROM {ExternalMarketplaceDb.SoldListingsTable}
                WHERE {string.Join(" AND ", where)}
                ORDER BY rowid DESC
                LIMIT @sqlLimit;
                """;
        }

        var rows = new List<CandidateRow>();
        using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            rows.Add(new CandidateRow(
                ItemId:    reader.IsDBNull(0) ? "" : reader.GetString(0),
                Title:     reader.IsDBNull(1) ? "" : reader.GetString(1),
                Price:     reader.IsDBNull(2) ? 0 : SafeDecimal(reader, 2),
                Shipping:  reader.IsDBNull(3) ? 0 : SafeDecimal(reader, 3),
                Condition: reader.IsDBNull(4) ? null : reader.GetString(4),
                Seller:    reader.IsDBNull(5) ? null : reader.GetString(5),
                SoldDate:  reader.IsDBNull(6) ? null : reader.GetString(6),
                ItemUrl:   reader.IsDBNull(7) ? null : reader.GetString(7),
                ImageUrl:  reader.IsDBNull(8) ? null : reader.GetString(8),
                RawJson:   reader.IsDBNull(9) ? null : reader.GetString(9)));
        }
        return rows;
    }

    /// <summary>
    /// The stored wordings that mean a condition. An eBay condition group or enum maps to
    /// the phrases eBay prints on sold listings; anything else is used as a plain substring.
    /// </summary>
    public static string[] ConditionPatterns(string condition)
    {
        var value = condition.Trim().ToUpperInvariant().Replace('_', ' ').Replace('-', ' ');
        if (value.Contains("PARTS")) return ["parts only", "for parts", "not working"];
        if (value.Contains("REFURB") || value.Contains("REMANUFACTURED") || value.Contains("RENEWED"))
            return ["refurbished", "remanufactured", "renewed"];
        if (value.StartsWith("USED") || value.StartsWith("PRE OWNED")) return ["pre-owned", "used"];
        if (value.StartsWith("NEW") || value == "BRAND NEW" || value.StartsWith("OPEN BOX"))
            return ["brand new", "new (other)", "open box", "new with", "new without"];
        return [condition.Trim()];
    }

    // Price/Shipping are declared REAL but SQLite is dynamically typed — a stray integer or
    // text value in the real data shouldn't blow up the whole search.
    private static decimal SafeDecimal(SqliteDataReader reader, int ordinal)
    {
        try { return Convert.ToDecimal(reader.GetValue(ordinal)); }
        catch { return 0m; }
    }

    private static MarketplaceComparableResult BuildResult(CandidateRow r)
    {
        var result = new MarketplaceComparableResult
        {
            ItemId     = r.ItemId,
            Title      = r.Title,
            SoldPrice  = r.Price,
            Shipping   = r.Shipping,
            TotalPrice = r.Price + r.Shipping,
            Condition  = r.Condition,
            SoldDate   = TryParseSoldDate(r.SoldDate),
            Seller     = r.Seller,
            ItemUrl    = r.ItemUrl,
            ImageUrl   = r.ImageUrl,
        };
        // Belt as well as braces. ApplyRawJson is written not to throw, and this is here so that
        // a future field read that forgets the rule costs one row's decoration rather than every
        // price in the search — which is exactly what the null feedback count cost.
        try { ApplyRawJson(result, r.RawJson); }
        catch { /* the row is already complete; the blob is only ever colour on top of it */ }
        return result;
    }

    // RawJson is the SerpApi eBay-scrape blob the external collector stores per row — real per-row
    // condition/format/seller signal, unlike the always-empty Brand/Model/Category columns.
    // Best-effort: a malformed or missing blob just leaves these fields unset, never throws.
    //
    // ── Why every read below is guarded on ValueKind (2026-08-23) ────────────────────────────
    // It did throw, in production, eleven times in eighty log lines:
    //
    //     Marketplace lookup failed: The requested operation requires an element of type
    //     'Number', but the target element has type 'Null'.
    //
    // JsonElement.TryGetInt32 is not the safe reader its name suggests. It returns false when a
    // NUMBER will not fit an int; handed a null it THROWS. The catch below was JsonException only,
    // so the throw escaped this method, and the search's own catch-all turned the whole result
    // set into an empty list. One eBay seller with hidden feedback, and every comp for that
    // product was gone — while the board above said "no sold data" about a product it had prices
    // for. It cost most of what the Opportunity Finder was showing that week, because the live
    // sold-comps API had been answering 503 since 2026-08-20 and this database was the only price
    // source left.
    //
    // Two rules, both load-bearing. Read a number only after ValueKind says it is one. And catch
    // everything, because this is decoration: the price, the title and the date are real columns
    // and must never depend on a blob parsing.
    private static void ApplyRawJson(MarketplaceComparableResult result, string? rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson)) return;
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;

            if (root.TryGetProperty("epid", out var epid) && epid.ValueKind == JsonValueKind.String)
                result.Epid = epid.GetString();

            if (root.TryGetProperty("buying_format", out var format) && format.ValueKind == JsonValueKind.String)
                result.IsFixedPrice = string.Equals(format.GetString(), "buy_it_now", StringComparison.OrdinalIgnoreCase);

            if (root.TryGetProperty("seller", out var seller) && seller.ValueKind == JsonValueKind.Object)
            {
                if (Int(seller, "reviews") is { } reviews) result.SellerFeedbackCount = reviews;
                if (Num(seller, "positive_feedback_in_percentage") is { } pct) result.SellerPositiveFeedbackPercent = pct;
            }

            // Rows fetched live since 2026-08-14 come from the OpenWebNinja API, which carries the
            // same two facts as flat fields rather than inside a seller object. Read here rather
            // than reshaped on the way in, so what is stored stays the untouched API item.
            // Rows from CompsAPI (2026-12-20) say how the item sold as "format".
            if (root.TryGetProperty("format", out var soldFormat) && soldFormat.ValueKind == JsonValueKind.String)
                result.IsFixedPrice = string.Equals(soldFormat.GetString(), "FIXED_PRICE", StringComparison.OrdinalIgnoreCase);

            if (Int(root, "seller_feedback_count") is { } count) result.SellerFeedbackCount = count;
            if (Num(root, "seller_feedback_percentage") is { } percent) result.SellerPositiveFeedbackPercent = percent;
        }
        catch (Exception)
        {
            // Malformed blob, an unexpected shape, a field that is not what it claims — nothing to
            // extract, leave the fields at their defaults. Never the caller's problem: this method
            // adds colour to a row that is already complete without it.
        }
    }

    /// <summary>A whole number, or null when the property is absent, null, or not a number.</summary>
    /// <remarks>
    /// Null rather than zero, deliberately. "This seller has no feedback" and "we could not read
    /// this seller's feedback" are different claims about a seller somebody is deciding whether to
    /// buy from, and a zero would be the app inventing the first one.
    /// </remarks>
    private static int? Int(JsonElement parent, string property) =>
        parent.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt32(out var whole) ? whole : null;

    /// <summary>A number, or null when the property is absent, null, or not a number.</summary>
    private static double? Num(JsonElement parent, string property) =>
        parent.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetDouble(out var number) ? number : null;

    // SoldDate is stored as free-text like "Jul 16, 2026", not ISO — malformed or unexpected
    // formats just come back as null (no comparable date) rather than throwing.
    private static DateTime? TryParseSoldDate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ? parsed : null;
    }

    /// <summary>The FTS5 index over Title, when the comps database has one.</summary>
    private const string FtsTable = "SoldTitles";

    // Cached per database file, not per process: asking sqlite_master on every pricing lookup
    // would put a query in front of the query we are trying to speed up, but a single shared
    // flag would be wrong the moment a second comps database is opened — the local file has the
    // index and a hosted or older copy may not, and whichever was seen first would decide for
    // both. Keyed on DataSource so each file answers for itself.
    private static readonly ConcurrentDictionary<string, bool> FtsByDatabase = new(StringComparer.OrdinalIgnoreCase);

    private static async Task<bool> FtsAvailableAsync(SqliteConnection connection, CancellationToken ct)
    {
        var key = connection.DataSource ?? "";
        if (FtsByDatabase.TryGetValue(key, out var cached)) return cached;

        bool available;
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText =
                "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = @name;";
            command.Parameters.AddWithValue("@name", FtsTable);
            available = await command.ExecuteScalarAsync(ct) is not null;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception)
        {
            available = false;   // any doubt at all -> the LIKE path, which always works
        }
        FtsByDatabase[key] = available;
        return available;
    }

    private static async Task<bool> TableExistsAsync(SqliteConnection connection, CancellationToken ct)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = @name;";
        command.Parameters.AddWithValue("@name", ExternalMarketplaceDb.SoldListingsTable);
        var result = await command.ExecuteScalarAsync(ct);
        return result is not null;
    }
}
