using ING_eBay_AutoLister.Models;
using ING_eBay_AutoLister.Services;

namespace ING_eBay_AutoLister.Tests;

/// <summary>
/// A sold price is divided by the count in its title, so a model number read as a count destroys
/// the price. "AMD Ryzen 9 7950X" was appraised at $0.03 (offline exam, 2027-01-02).
/// </summary>
public class ModelNumberIsNotACountTests
{
    private static int CountIn(string title) =>
        new ProductNormalizer(new ProductIdentityExtractor()).Normalize(title).Quantity;

    [Theory]
    [InlineData("AMD Ryzen 9 7950x Processor (5.7 GHz, 16 Cores, LGA 1718/Socket AM5)")]
    [InlineData("AMD Ryzen 7 5800X 8-Core CPU")]
    [InlineData("Dell 24 inch monitor 1920 x 1080")]
    public void A_model_number_or_a_resolution_is_one_item(string title) => Assert.Equal(1, CountIn(title));

    [Theory]
    [InlineData("2x Milwaukee M18 5.0Ah", 2)]
    [InlineData("10 x Cisco SFP module", 10)]
    [InlineData("100x Pokemon cards", 100)]
    public void A_real_count_is_still_a_count(string title, int count) => Assert.Equal(count, CountIn(title));
}
