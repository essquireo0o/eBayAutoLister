using ING_eBay_AutoLister.Models;

namespace ING_eBay_AutoLister.Services;

// Turns a matched-and-scored set of local comparables, plus (optionally) a Terapeak lookup, into
// the full PriceEstimate the spec calls for — median/weighted-median/trimmed-mean/P25/P75/
// quick-sale/expected-sale/recommended-listing/high-price-target — instead of a raw average.
// Reuses MarketplacePricingCalculator for outlier removal and percentile/median math (not
// reimplemented here); adds per-unit quantity normalization, buying-format-aware weighting, and
// the adaptive local-vs-Terapeak blend + disagreement detection the calculator alone doesn't do.
public sealed class MarketPriceEstimator(
    TerapeakMarketService terapeakMarket,
    CalibrationStore? calibration = null,
    bool calibrationEnabled = true,
    ActionLog? log = null)
{
    public const int StrongMatchThreshold = 50; // MatchConfidence floor for a comp to count as "strong"
    private const int RecentDays = 90;
    private const int EnoughRecentSales = 3; // recent sales that price an ordinary item on their own
    private const int EnoughSales = 8;   // fewer than this in a window and the window is widened
    private const double AgeHalfLifeDays = 90;
    private static readonly int[] WindowsInDays = [RecentDays, 180, 365];

    /// <summary>
    /// The sales from the shortest window (90, 180, 365 days) that holds enough of them, or all of
    /// them when none does. <paramref name="windowDays"/> is the window used, null for all.
    /// </summary>
    /// <remarks>
    /// Why (owner, 2027-01-01): a used Antminer KS5 was appraised at $1,225 when they sell for $200
    /// to $400. Two had sold in 90 days, one short of enough, and the old rule then went straight to
    /// the whole history, where the 2025 sales at $950 to $2,000 outnumbered this year's.
    /// An undated sale counts as recent, as it always has.
    /// </remarks>
    public static List<MarketplaceComparableResult> NearestSales(
        IReadOnlyList<MarketplaceComparableResult> comps, DateTime nowUtc, out int? windowDays)
    {
        foreach (var days in WindowsInDays)
        {
            var within = comps.Where(c => c.SoldDate is null || (nowUtc - c.SoldDate.Value).TotalDays <= days).ToList();
            if (within.Count < EnoughSales) continue;
            windowDays = days;
            return within;
        }
        windowDays = null;
        return [.. comps];
    }

    private static decimal WeightedPercentile(IReadOnlyList<(decimal Price, double Weight)> sales, double percentile)
    {
        var sorted = sales.OrderBy(s => s.Price).ToList();
        var target = sorted.Sum(s => s.Weight) * percentile;
        var seen = 0.0;
        foreach (var (price, weight) in sorted)
        {
            seen += weight;
            if (seen >= target) return price;
        }
        return sorted[^1].Price;
    }

    // Once the window has been widened the sales in it are months apart, so a sale counts for half
    // as much every 90 days: the newest ones lead, and the older ones only fill in behind them.
    private static double AgeWeight(MarketplaceComparableResult item, DateTime nowUtc) =>
        item.SoldDate is DateTime sold ? Math.Pow(0.5, Math.Max(0, (nowUtc - sold).TotalDays) / AgeHalfLifeDays) : 1.0;

    public async Task<PriceEstimate> EstimateAsync(
        NormalizedProduct target, IReadOnlyList<MarketplaceComparableResult> localComparables,
        string rawQueryForTerapeak, string? listingType, bool allowRealTerapeakScrape,
        int? activeCompetitionCount = null, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;

        // Per-unit normalization: a "lot of 10" sold at $500 is a $50 comparable, not a $500 one.
        var perUnit = localComparables.Select(NormalizeToUnitPrice).ToList();
        // Identity guard (general, all items): when the target has a real model/part identifier,
        // restrict the pricing set to comps whose title actually contains it — so a cheap item
        // can't be priced off comps of a different, often pricier product that merely shares a
        // brand/keyword (e.g. a $74 "FANUC GP50 fuse" priced off $1050 FANUC drives).
        var guard = GuardIdentity(target, perUnit);
        var trimmed = MarketplacePricingCalculator.RemovePriceOutliers(guard.Comps);
        var strongForStats = trimmed
            .Where(c => c.MatchScore >= StrongMatchThreshold && (c.SoldDate is null || (now - c.SoldDate.Value).TotalDays <= RecentDays))
            .ToList();
        var widened = false;

        // A miner's price follows the coin it mines, so a year-old sale is another market. Its
        // window is widened a step at a time, and a sale counts for less the older it is. Other
        // items keep the rule below: tried on the 82-item appraisal set, this one made them no
        // better (63 right against 65), because steady goods gain from the longer history.
        var isMiner = MinerIdentity.Parse(!string.IsNullOrWhiteSpace(target.OriginalText) ? target.OriginalText : target.RawText) is not null;
        if (isMiner)
        {
            // The window first, then outliers inside it. Trimming the whole history first let a
            // year of old, dear sales define "normal" and throw today's prices out as odd.
            var strong = guard.Comps.Where(c => c.MatchScore >= StrongMatchThreshold).ToList();
            var inWindow = NearestSales(strong.Count > 0 ? strong : guard.Comps, now, out var windowDays);
            strongForStats = MarketplacePricingCalculator.RemovePriceOutliers(inWindow);
            widened = windowDays != RecentDays;
        }
        else if (strongForStats.Count < EnoughRecentSales)
        {
            strongForStats = trimmed.Where(c => c.MatchScore >= StrongMatchThreshold).ToList();
            if (strongForStats.Count == 0) strongForStats = trimmed;
        }

        var prices = strongForStats.Select(c => c.SoldPrice).OrderBy(p => p).ToList();
        var weighted = strongForStats.Select(c => (c.SoldPrice, Weight: WeightFor(c, listingType, now) * (widened ? AgeWeight(c, now) : 1.0))).ToList();

        var estimate = new PriceEstimate
        {
            // Stated before anything is computed, and stated even when nothing could be: how many
            // comps are behind these figures, and whether they are this product's. Every caller
            // that gates a verdict on evidence reads these rather than counting the rows the
            // lookup returned — see PriceEstimate.PricedOnCompCount.
            PricedOnCompCount = prices.Count,
            IdentityVerified = guard.Verified,
            IdentityMatchedCompCount = guard.MatchedCount,
        };
        if (prices.Count > 0)
        {
            // Over a widened window the plain median and quartiles would still be the old prices,
            // so they are read off the same age-weighted sales as the expected price.
            decimal Spread(double percentile) => widened
                ? WeightedPercentile(weighted, percentile)
                : MarketplacePricingCalculator.Percentile(prices, percentile);
            estimate.MedianPrice = Math.Round(Spread(0.5), 2);
            estimate.WeightedMedianPrice = Math.Round(MarketplacePricingCalculator.WeightedMedian(weighted), 2);
            estimate.TrimmedMeanPrice = Math.Round(prices.Average(), 2);
            estimate.Percentile25 = Math.Round(Spread(0.25), 2);
            estimate.Percentile75 = Math.Round(Spread(0.75), 2);
            estimate.MinimumRealisticPrice = prices.Min();
            estimate.MaximumRealisticPrice = prices.Max();

            estimate.QuickSalePrice = estimate.Percentile25;
            estimate.ExpectedSalePrice = estimate.WeightedMedianPrice;
            // Negotiation buffer: modest by default, scaled down as active competition rises (a
            // crowded market punishes overpricing), scaled up when competition is known to be low.
            var bufferPercent = activeCompetitionCount switch
            {
                null => 0.05m,
                <= 2 => 0.08m,
                <= 15 => 0.05m,
                _ => 0.02m,
            };
            estimate.RecommendedListingPrice = Math.Round(estimate.ExpectedSalePrice!.Value * (1 + bufferPercent), 2);
            // Raw P75 — display-gating ("only show when low competition/strong demand/superior
            // condition") is the caller's responsibility (Program.cs / OpportunityScoringService),
            // since competition/demand data lives outside this estimator.
            estimate.HighPriceTarget = estimate.Percentile75;

            // The window these sales actually span. Taken from the pricing set — the comps that
            // produced the figures — not from everything the lookup returned, so the dates on
            // screen belong to the same sales as the number beside them.
            var dated = strongForStats.Where(c => c.SoldDate.HasValue).Select(c => c.SoldDate!.Value).ToList();
            if (dated.Count > 0)
            {
                estimate.LocalOldestSoldAtUtc = dated.Min();
                estimate.LocalNewestSoldAtUtc = dated.Max();
            }
        }

        // ── Terapeak — validates current pricing, on-demand only (never bulk/background) ──────
        var terapeakResult = await terapeakMarket.GetAsync(target, rawQueryForTerapeak, allowRealTerapeakScrape, ct: ct);

        ApplyAdaptiveWeighting(estimate, strongForStats.Count, terapeakResult);

        // Last: nudge the finished expected-sale figure toward what the arb-bot has actually measured
        // this predictor to be off by. Bounded, sample-gated and reversible — see ApplyCalibration.
        ApplyCalibration(estimate);

        return estimate;
    }

    /// <summary>
    /// Applies the learned, self-calibrating correction to <see cref="PriceEstimate.ExpectedSalePrice"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The arb-bot backtests the pricing predictor against held-out real sales and measures the
    /// systematic bias — bucketed by how many comps a forecast rested on — and POSTs it here through
    /// <see cref="CalibrationStore"/>. This multiplies the expected sale by <c>1 / (1 + bias/100)</c>
    /// for the matching bucket, dividing out a measured over- or under-estimate.
    /// </para>
    /// <para>
    /// Deliberately conservative, because it touches live pricing: it does nothing unless the feature
    /// flag is on AND a calibration exists AND the bucket has at least
    /// <see cref="CalibrationStore.MinBucketSample"/> holdouts behind it, and the factor is clamped to
    /// [<see cref="CalibrationStore.MinFactor"/>, <see cref="CalibrationStore.MaxFactor"/>] so nothing
    /// can move a price by more than 20%. An empty store leaves the price byte-for-byte unchanged.
    /// </para>
    /// </remarks>
    private void ApplyCalibration(PriceEstimate estimate)
    {
        if (!calibrationEnabled || calibration is null) return;
        if (estimate.ExpectedSalePrice is not { } expected || expected <= 0m) return;

        var correction = calibration.ResolveCorrection(estimate.PricedOnCompCount);
        if (!correction.Applied || correction.Factor == 1.0m) return;

        var corrected = Math.Round(expected * correction.Factor, 2);
        if (corrected == expected) return;

        estimate.ExpectedSalePrice = corrected;
        log?.Add("Info", "Pricing calibration applied",
            $"Expected sale ${expected:0.00} -> ${corrected:0.00} "
            + $"(x{correction.Factor:0.000}), correcting a measured {correction.BiasPct:0.0}% bias "
            + $"in the {correction.Bucket} bucket ({estimate.PricedOnCompCount} comps, n={correction.N}).");
    }

    /// <summary>
    /// What the identity guard did: the comps to price off, and whether they are demonstrably this
    /// product's. <see cref="Verified"/> is the part a caller must not throw away — a price and a
    /// price that is known to be for something else are not the same number.
    /// </summary>
    /// <param name="Verified">
    /// True when the pricing set is identity-matched, and also true when the target had no
    /// identifier to check (the guard has nothing to say, which is not the same as a warning).
    /// False only when there WAS an identifier and no comp carried it.
    /// </param>
    public readonly record struct IdentityGuardResult(
        List<MarketplaceComparableResult> Comps, int TokenCount, int MatchedCount, bool Verified);

    /// <summary>
    /// Keeps only comps whose title contains one of the target's distinctive model/part tokens
    /// (a token with a digit, or length &gt;= 4). General across categories; a no-op when the target
    /// has no usable identifier. Pure/testable: takes only the target identity and the comps.
    /// </summary>
    /// <remarks>
    /// A handful of matching comps beats a pile of comps for a different product, however thin the
    /// handful looks — two real sales of THIS item price it, and twenty sales of the pricier thing
    /// beside it on the shelf do not. So any survivor wins: the guard narrows rather than stepping
    /// aside, and the thinness of what's left is reported through
    /// <see cref="PriceEstimate.PricedOnCompCount"/> for the caller to gate on.
    ///
    /// When NOTHING carries the identifier the set is handed back whole — a row with no price at
    /// all helps nobody — but <see cref="IdentityGuardResult.Verified"/> comes back false, and a
    /// caller presenting an ROI off that set must present it as an estimate.
    /// </remarks>
    public static IdentityGuardResult GuardIdentity(
        NormalizedProduct target, List<MarketplaceComparableResult> comps)
    {
        var tokens = new[] { target.Model, target.PartNumber }
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .SelectMany(s => Norm(s).Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Where(t => t.Length >= 3 && (t.Any(char.IsDigit) || t.Length >= 4))
            .Distinct()
            .ToList();
        if (tokens.Count == 0) return new IdentityGuardResult(comps, 0, comps.Count, true);

        var kept = comps.Where(c => { var t = Norm(c.Title); return tokens.Any(t.Contains); }).ToList();
        return kept.Count > 0
            ? new IdentityGuardResult(kept, tokens.Count, kept.Count, true)
            : new IdentityGuardResult(comps, tokens.Count, 0, false);
    }

    // The pricing set alone, for callers that only want the comps back.
    public static List<MarketplaceComparableResult> ApplyIdentityGuard(
        NormalizedProduct target, List<MarketplaceComparableResult> comps) =>
        GuardIdentity(target, comps).Comps;

    private static string Norm(string? s) =>
        new string((s ?? "").ToLowerInvariant().Select(ch => char.IsLetterOrDigit(ch) ? ch : ' ').ToArray());

    /// <summary>
    /// What ONE of a sold comp went for. A comp row is whatever the seller listed — a single card,
    /// or a box of twenty — and the price on it is the box's.
    /// </summary>
    /// <remarks>
    /// Public because the pricing path is no longer the only reader of these rows: anything that
    /// compares a raw comp against a per-unit figure (Services/LiveOdds.cs counts them against a
    /// break-even) has to divide it the same way this does, and two "what did one of them sell for"
    /// rules is how a strip ends up disagreeing with the price above it.
    /// </remarks>
    public static decimal UnitSoldPrice(MarketplaceComparableResult c) =>
        c.Quantity <= 1 ? c.SoldPrice : Math.Round(c.SoldPrice / c.Quantity, 2);

    private static MarketplaceComparableResult NormalizeToUnitPrice(MarketplaceComparableResult c)
    {
        if (c.Quantity <= 1) return c;
        return new MarketplaceComparableResult
        {
            ItemId = c.ItemId, Title = c.Title, SoldPrice = UnitSoldPrice(c),
            Shipping = c.Shipping, TotalPrice = Math.Round((c.SoldPrice + c.Shipping) / c.Quantity, 2),
            Condition = c.Condition, SoldDate = c.SoldDate, Seller = c.Seller, ItemUrl = c.ItemUrl,
            ImageUrl = c.ImageUrl, MatchScore = c.MatchScore, Epid = c.Epid, IsFixedPrice = c.IsFixedPrice,
            SellerFeedbackCount = c.SellerFeedbackCount, SellerPositiveFeedbackPercent = c.SellerPositiveFeedbackPercent,
            Quantity = c.Quantity,
        };
    }

    // Same match-strength/recency nudges MarketplacePricingCalculator.WeightFor already applies,
    // plus buying-format: when the target will be listed Buy-It-Now, a fixed-price comp is a
    // better predictor than an auction result (which can swing on bidding dynamics).
    private static double WeightFor(MarketplaceComparableResult item, string? listingType, DateTime nowUtc)
    {
        var weight = 1.0;
        weight *= item.MatchScore switch { >= 90 => 2.0, >= 70 => 1.3, _ => 1.0 };
        if (item.SoldDate is DateTime sold)
        {
            var ageDays = (nowUtc - sold).TotalDays;
            weight *= ageDays switch { <= 30 => 1.3, <= 90 => 1.1, _ => 1.0 };
        }
        if (string.Equals(listingType, "FIXED_PRICE", StringComparison.OrdinalIgnoreCase) && item.IsFixedPrice)
            weight *= 1.25;
        return weight;
    }

    // Adaptive local-vs-Terapeak blend per the spec's table, plus a >20%-median-disagreement flag
    // so the caller shows both estimates and lowers confidence instead of silently picking one.
    private static void ApplyAdaptiveWeighting(PriceEstimate estimate, int localStrongCount, TerapeakMarketResult? terapeak)
    {
        var terapeakStrongCount = terapeak?.Data.Count ?? 0;
        estimate.TerapeakComparableCount = terapeakStrongCount;

        // Kept before anything is blended, because the blend overwrites both figures below and the
        // two numbers that produced them are otherwise unrecoverable — see PriceEstimate's comment
        // and Services/PriceBasis.cs. Set on every path, including the single-source ones, so the
        // trail reads the same whether or not Terapeak answered.
        estimate.LocalMedianPrice = estimate.MedianPrice;
        estimate.LocalExpectedSalePrice = estimate.ExpectedSalePrice;
        // Null unless Terapeak actually priced something: a figure shown beside a 0% weight is a
        // number the seller can't act on and can only be misread as a second opinion.
        estimate.TerapeakMedianPrice = terapeak?.Data.Median > 0 ? terapeak.Data.Median : null;
        if (terapeak is not null)
        {
            estimate.TerapeakScrapedAtUtc = terapeak.ScrapedAtUtc;
            estimate.TerapeakFreshnessWeight = terapeak.FreshnessWeight;
        }

        // Measured off the NEWEST local comp, not the average age: the question this answers is
        // "how long ago did this database last see a real sale of this thing", and one recent sale
        // keeps a set current in a way a hundred old ones do not. Undated comps are treated as
        // fresh rather than stale — the date is missing, which is not evidence of age, and
        // ConfidenceScoringService already reports the missing dates separately.
        //
        // Recorded on every path, including the single-source ones: with only local comps it does
        // not change the weight (there is nothing to share with) but it is still the honest answer
        // to "how old is what this price rests on", and the trail should not go quiet on the path
        // where the number is least corroborated.
        estimate.LocalFreshnessWeight = estimate.LocalNewestSoldAtUtc is { } newestLocal
            ? FreshnessWeight((DateTime.UtcNow - newestLocal).TotalDays)
            : 1.0;

        if (terapeak is null || terapeak.Data.Median <= 0)
        {
            estimate.LocalWeight = estimate.MedianPrice is > 0 ? 1.0m : 0m;
            estimate.TerapeakWeight = 0m;
            return;
        }

        var localMedian = estimate.MedianPrice ?? 0m;
        var terapeakMedian = terapeak.Data.Median > 0 ? terapeak.Data.Median : terapeak.Data.Average;

        // Robust dispersion for each source, kept on a comparable scale:
        //   local    -> inter-quartile range (P75 - P25)
        //   Terapeak -> half its min..max range (we only get min/max, not quartiles; half-range
        //               keeps it roughly IQR-comparable and less inflated by a single outlier).
        var localSpread = Math.Max(0m, (estimate.Percentile75 ?? 0m) - (estimate.Percentile25 ?? 0m));
        var terapeakSpread = terapeak.Data.Max > terapeak.Data.Min
            ? (terapeak.Data.Max - terapeak.Data.Min) * 0.5m
            : 0m;

        var (localWeight, terapeakWeight) = ResolveWeights(
            estimate.MedianPrice is > 0, localStrongCount, terapeakStrongCount, terapeak.FreshnessWeight,
            localMedian, localSpread, terapeakMedian, terapeakSpread, estimate.LocalFreshnessWeight);

        estimate.LocalWeight = localWeight;
        estimate.TerapeakWeight = terapeakWeight;

        // A source carrying no weight must not move the number. Terapeak reaches here with a median
        // and no weight when nothing says how many sales are behind it — a cache row written before
        // the count was stored — and running the blend anyway multiplies its figure by zero and
        // then overwrites the local figures with the result. That is a no-op for the median, and
        // was NOT one for the recommended listing price: the competition-scaled negotiation buffer
        // (8% in a thin market, 2% in a crowded one) was being replaced with a flat 5% by a source
        // that had contributed nothing to the price it was buffering.
        if (terapeakWeight <= 0m) return;

        var blendedMedian = localMedian * localWeight + terapeakMedian * terapeakWeight;
        var blendedExpected = (estimate.ExpectedSalePrice ?? localMedian) * localWeight + terapeakMedian * terapeakWeight;

        var (disagree, message) = DetectDisagreement(localMedian, terapeakMedian);
        estimate.MarketDataDisagreement = disagree;
        estimate.DisagreementMessage = message;

        estimate.MedianPrice = Math.Round(blendedMedian, 2);
        estimate.ExpectedSalePrice = Math.Round(blendedExpected, 2);
        estimate.RecommendedListingPrice = Math.Round(blendedExpected * 1.05m, 2);
        if (terapeak.Data.AvgShipping > 0 && estimate.QuickSalePrice is null)
            estimate.QuickSalePrice = Math.Round(blendedMedian * 0.85m, 2);
    }

    // Adaptive local-vs-Terapeak blend weights per the spec's table. Pure/testable: takes only
    // the counts/flags the decision depends on, not the estimate/result objects themselves.
    public static (decimal LocalWeight, decimal TerapeakWeight) ResolveWeights(
        bool hasLocalMedian, int localStrongCount, int terapeakStrongCount, double terapeakFreshnessWeight,
        decimal localMedian = 0m, decimal localSpread = 0m,
        decimal terapeakMedian = 0m, decimal terapeakSpread = 0m,
        double localFreshnessWeight = 1.0)
    {
        // No usable estimate on one side -> the other carries everything.
        if (!hasLocalMedian || localStrongCount <= 0) return (0m, 1m);
        if (terapeakStrongCount <= 0)                 return (1m, 0m);

        // Precision-weighted blend — a smooth stand-in for inverse-variance weighting. Each
        // source's pull ~ its sample size x its reliability, where reliability falls as that
        // source's own spread widens relative to its median (a noisy source counts for less).
        // Spread is optional: when unknown it is neutral, so the blend degrades to a smooth
        // sample-size ratio — no arbitrary bucket cliffs like the old 3/10-comp step table.
        var localPrecision    = localStrongCount    * Reliability(localMedian,    localSpread);
        var terapeakPrecision = terapeakStrongCount * Reliability(terapeakMedian, terapeakSpread);

        // Freshness decays each source's effective weight, on the same curve, and the share lost by
        // one flows to the other rather than vanishing. Applying this to Terapeak only — as it did
        // until 2026-08-11 — meant a live scrape was docked for age while a local comps database
        // that had stopped being updated kept its full vote. Whichever source last saw a real sale
        // most recently should carry the estimate; that is the whole point of weighting them.
        terapeakPrecision *= Math.Clamp((decimal)terapeakFreshnessWeight, 0m, 1m);
        localPrecision    *= Math.Clamp((decimal)localFreshnessWeight,    0m, 1m);

        var total = localPrecision + terapeakPrecision;
        if (total <= 0m) return (1m, 0m);

        var terapeakWeight = terapeakPrecision / total;
        // Never let one real source completely erase the other — keep both visible in the estimate.
        terapeakWeight = Math.Clamp(terapeakWeight, 0.15m, 0.85m);
        return (1m - terapeakWeight, terapeakWeight);
    }

    /// <summary>
    /// How much of a source's weight survives its age. One curve for BOTH sides of the blend.
    /// </summary>
    /// <remarks>
    /// This used to apply to Terapeak alone, which quietly meant a live scrape was penalised for
    /// being three months old while a local comp of the same age was counted at full strength — so
    /// the staler source could outvote the fresher one purely by having more rows. That asymmetry
    /// matters most exactly when it is least visible: a comps database that has stopped being
    /// topped up keeps its full say in the price long after it stopped knowing the market.
    /// </remarks>
    public static double FreshnessWeight(double ageDays) => ageDays switch
    {
        <= 30 => 1.0,
        <= 90 => 0.7,
        <= 180 => 0.4,
        _ => 0.2,
    };

    // Reliability multiplier in (0,1]: 1 when spread is unknown/zero, shrinking smoothly as the
    // relative spread (spread / median) grows. Bounded and monotonic, so a single wide-ranging
    // source is down-weighted without ever dominating or disappearing.
    private static decimal Reliability(decimal median, decimal spread)
    {
        if (median <= 0m || spread <= 0m) return 1m;
        return 1m / (1m + spread / median);
    }

    // >20% median disagreement between the two sources — flagged so the caller shows both
    // estimates and lowers confidence instead of silently picking one. Pure/testable.
    public static (bool Disagree, string? Message) DetectDisagreement(decimal localMedian, decimal terapeakMedian)
    {
        if (localMedian <= 0 || terapeakMedian <= 0) return (false, null);

        var diff = Math.Abs(localMedian - terapeakMedian) / Math.Max(localMedian, terapeakMedian);
        if (diff <= 0.20m) return (false, null);

        return (true,
            $"Local sold-history median (${localMedian:0.00}) and Terapeak median (${terapeakMedian:0.00}) " +
            $"differ by {diff:P0} — showing both, confidence lowered rather than picking one.");
    }
}
