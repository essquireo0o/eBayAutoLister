using ING_eBay_AutoLister.Models;
using ING_eBay_AutoLister.Services;

namespace ING_eBay_AutoLister.Tests;

public class SnapPhotoSetTests
{
    [Fact]
    public void KeepsTheOverviewAndAllThreeAnglesInOrder()
    {
        Assert.True(SnapPhotoSet.TryCreate("aXRlbQ==", null,
            [new("YmFzZQ==", "image/png"), new("bWFyaw==", "IMAGE/JPG"), new("c2lkZQ==", " image/webp ")],
            out var photos, out var error));
        Assert.Empty(error);
        Assert.Equal(["aXRlbQ==", "YmFzZQ==", "bWFyaw==", "c2lkZQ=="], photos.Select(photo => photo.ImageBase64));
        Assert.Equal(["image/jpeg", "image/png", "image/jpeg", "image/webp"], photos.Select(photo => photo.MimeType));
    }

    [Fact]
    public void RejectsTooManyAnglesBeforeTheVisionCall()
    {
        var extra = new SnapPhoto("YmFzZQ==", "image/jpeg");
        Assert.False(SnapPhotoSet.TryCreate("aXRlbQ==", null, [extra, extra, extra, extra],
            out var photos, out var error));
        Assert.Empty(photos);
        Assert.Contains("up to 4", error);
    }

    [Fact]
    public void EnforcesTheAggregateLimitAcrossIndividuallyValidAngles()
    {
        var data = new string('A', SnapPhotoSet.MaxEncodedChars / 2);
        Assert.False(SnapPhotoSet.TryCreate(data, "image/png",
            [new(data, "image/png"), new("YmFzZQ==", "image/jpeg")], out var photos, out var error));
        Assert.Empty(photos);
        Assert.Contains("too large together", error);
    }

    [Theory]
    [InlineData("text/html", "YmFzZQ==")]
    [InlineData("image/jpeg", "not a photo!")]
    [InlineData("image/jpeg", "")]
    public void RejectsUnsupportedOrEmptyAngles(string mime, string data)
    {
        Assert.False(SnapPhotoSet.TryCreate("aXRlbQ==", null, [new(data, mime)], out var photos, out var error));
        Assert.Empty(photos);
        Assert.NotEmpty(error);
    }

    [Theory]
    [InlineData(3, true, true)]
    [InlineData(2, true, false)]
    [InlineData(3, false, false)]
    public void RangeRequiresEnoughIdentityMatchedSoldPrices(int count, bool matched, bool rangeExpected)
    {
        var result = new SnapResult { ResalePrice = 30m };
        var source = new PriceBasisSource("hosted_comps", "eBay sold comps", "weighted median", 30m, 100m, count, 0);
        var estimate = new PriceEstimate
        {
            IdentityVerified = matched,
            PricedOnCompCount = count,
            Percentile25 = 20m,
            Percentile75 = 45m,
            LocalWeight = 1m,
            LocalPricedComparables =
            [
                new MarketplaceComparableResult { Title = "Lot of 3 matched units", SoldPrice = 30m, Quantity = 3 },
            ],
        };

        SnapJudge.AddPriceEvidence(result, new PriceBasis { Sources = [source] }, estimate);

        Assert.Equal(source, Assert.Single(result.PriceSources));
        Assert.Equal(rangeExpected ? 20m : (decimal?)null, result.CompLow);
        Assert.Equal(rangeExpected ? 45m : (decimal?)null, result.CompHigh);
        Assert.Equal(rangeExpected ? 45m : (decimal?)null, result.TopEndPrice);
        if (estimate.IdentityVerified)
        {
            var example = Assert.Single(result.SoldCompExamples);
            Assert.Equal(30m, example.SoldPrice);
            Assert.Equal(3, example.LotQuantity);
        }
        else Assert.Empty(result.SoldCompExamples);
    }
}

