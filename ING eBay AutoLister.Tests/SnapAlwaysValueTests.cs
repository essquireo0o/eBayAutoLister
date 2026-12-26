using System.Text.Json;
using ING_eBay_AutoLister.Models;
using ING_eBay_AutoLister.Services;

namespace ING_eBay_AutoLister.Tests;

/// <summary>
/// Owner, 2026-12-26: a snap "needs to give an estimated value no matter what". A stained-glass lamp
/// photo was identified as an eleven-word description that no sold title carries, so the exact
/// search found nothing and the card said CAN'T PRICE IT — while the short search had 22 sales.
/// These pin the three fixes: the wider searches, the estimate fields read leniently off the photo,
/// and an estimate that is labelled as one.
/// </summary>
public class SnapAlwaysValueTests
{
    private const string LampTitle = "Tiffany style stained glass gooseneck table lamp leaf vine arched arm";

    // ── The wider searches ───────────────────────────────────────────────────

    [Fact]
    public void Broader_tries_the_models_short_search_first()
    {
        var identity = new SnapIdentity { Title = LampTitle, BroadSearch = "tiffany style gooseneck table lamp" };

        var rungs = SnapQueryLadder.Broader(LampTitle, identity);

        Assert.Equal("tiffany style gooseneck table lamp", rungs[0]);
        Assert.InRange(rungs.Count, 1, SnapQueryLadder.MaxRungs);
    }

    [Fact]
    public void Broader_never_repeats_the_exact_search_or_itself()
    {
        var identity = new SnapIdentity { BroadSearch = LampTitle.ToUpperInvariant() }; // same words, other case

        var rungs = SnapQueryLadder.Broader(LampTitle, identity);

        Assert.DoesNotContain(rungs, r => AiEstimateStore.KeyOf(r) == AiEstimateStore.KeyOf(LampTitle));
        Assert.Equal(rungs.Count, rungs.Select(AiEstimateStore.KeyOf).Distinct().Count());
    }

    [Fact]
    public void Broader_falls_back_to_the_title_cut_short_when_there_is_no_identity()
    {
        // A typed or linked item has no photo read: the cut-down title is the only wider net.
        var rungs = SnapQueryLadder.Broader(LampTitle, identity: null);

        Assert.Equal(["Tiffany style stained glass gooseneck", "Tiffany style stained"], rungs);
    }

    [Fact]
    public void Broader_uses_brand_and_model_when_both_were_read()
    {
        var title = "DeWalt DCD771 20V Max Cordless Compact Drill Driver Kit with two batteries";
        var identity = new SnapIdentity { Brand = "DeWalt", Model = "DCD771" };

        Assert.Contains("DeWalt DCD771", SnapQueryLadder.Broader(title, identity));
    }

    [Fact]
    public void Broader_is_empty_for_a_title_already_as_short_as_it_gets()
    {
        Assert.Empty(SnapQueryLadder.Broader("Vitamix", identity: null));
    }

    [Fact]
    public void Shorten_drops_filler_words_before_cutting()
    {
        Assert.Equal("lamp brass base shade", SnapQueryLadder.Shorten("lamp with a brass base and the shade", 4));
    }

    // ── The estimate fields on the photo read ────────────────────────────────

    [Theory]
    [InlineData("""{"Title":"x","EstimateLow":45,"EstimateHigh":90}""", 45, 90)]
    [InlineData("""{"Title":"x","EstimateLow":"45","EstimateHigh":"90.50"}""", 45, 90.5)]
    [InlineData("""{"Title":"x","EstimateLow":"$1,200","EstimateHigh":"$1,800"}""", 1200, 1800)]
    public void Estimate_is_read_however_the_model_writes_the_number(string json, decimal low, decimal high)
    {
        var identity = JsonSerializer.Deserialize<SnapIdentity>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

        Assert.Equal(low, identity.EstimateLow);
        Assert.Equal(high, identity.EstimateHigh);
    }

    [Fact]
    public void An_unreadable_estimate_is_null_and_the_identification_survives()
    {
        var json = """{"Title":"Tiffany style lamp","EstimateLow":"about fifty","EstimateHigh":{"x":1}}""";

        var identity = JsonSerializer.Deserialize<SnapIdentity>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

        Assert.Equal("Tiffany style lamp", identity.Title);
        Assert.Null(identity.EstimateLow);
        Assert.Null(identity.EstimateHigh);
    }

    [Theory]
    [InlineData(40d, 90d, 40d, 90d)]
    [InlineData(90d, 40d, 40d, 90d)]    // put in order
    [InlineData(null, 60d, 60d, 60d)]  // one figure stands for both
    [InlineData(0d, 60d, 60d, 60d)]     // zero is not a price
    public void NormalizeRange_makes_a_showable_range(double? low, double? high, double wantLow, double wantHigh)
    {
        var (lo, hi) = ClaudeService.NormalizeRange((decimal?)low, (decimal?)high);

        Assert.Equal((decimal)wantLow, lo);
        Assert.Equal((decimal)wantHigh, hi);
    }

    [Fact]
    public void NormalizeRange_with_nothing_usable_is_null()
    {
        Assert.Equal((null, null), ClaudeService.NormalizeRange(-5m, 0m));
    }

    // ── The estimate on the card ─────────────────────────────────────────────

    [Fact]
    public void An_estimate_gives_a_value_and_says_it_is_an_estimate()
    {
        var analyzer = new LocalArbitrageAnalyzer(new ProfitCalculator(), new LiquidationLotPricer(new ProfitCalculator()));
        var listing = new LocalSupplyListing { Source = "snap", ItemId = "snap", Title = LampTitle, Price = 0m, IsAppraisal = true };
        var estimate = new AiResaleEstimate("snap", 45m, 90m, "tiffany style gooseneck table lamp");
        var row = analyzer.Build(listing, ResalePricing.FromAi(LampTitle, estimate.Low, estimate.High, estimate.Basis), new FeeProfile());

        var result = SnapJudge.Build(row, askWasKnown: false);
        SnapJudge.MarkEstimate(result, estimate);

        Assert.Equal(67.5m, result.ResalePrice);
        Assert.Equal(0, result.CompCount);                       // the app reads this as basis "estimate"
        Assert.Equal(LocalArbitrageEvidence.Ai, result.EvidenceTier);
        Assert.Equal(SnapCalls.Unknown, result.Call);            // no BUY/PASS off a guess
        Assert.Null(result.PayUpTo);
        Assert.Null(result.BuyMax);
        Assert.Equal("ESTIMATE $68", result.CallLabel);
        Assert.Contains("$45–$90", result.EvidenceNote);
        Assert.Contains("estimate", result.Reason);
        Assert.DoesNotContain("¤", result.Reason + result.EvidenceNote + result.CallLabel);
    }
}
