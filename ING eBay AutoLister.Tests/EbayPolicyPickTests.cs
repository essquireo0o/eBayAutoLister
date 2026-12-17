using ING_eBay_AutoLister.Services;

namespace ING_eBay_AutoLister.Tests;

/// <summary>
/// Which business policy gets used when the seller never picked one. The publish used to stop with
/// "eBay needs your business policies first" even though the account had them; this choice is what
/// lets it carry on, so it must prefer the seller's own default and never invent an id.
/// </summary>
public class EbayPolicyPickTests
{
    [Fact]
    public void NoPolicies_ChoosesNothing() =>
        Assert.Null(EbayService.PickDefaultPolicyId([]));

    [Fact]
    public void OnlyOne_IsUsed() =>
        Assert.Equal("A", EbayService.PickDefaultPolicyId([new PolicyInfo("A", "Ground")]));

    [Fact]
    public void EbaysDefaultBeatsListOrder() =>
        Assert.Equal("B", EbayService.PickDefaultPolicyId(
            [new PolicyInfo("A", "Copy of shipping (1)"), new PolicyInfo("B", "Ground Advantage", IsDefault: true)]));

    [Fact]
    public void NoDefaultMarked_FallsBackToFirst() =>
        Assert.Equal("A", EbayService.PickDefaultPolicyId(
            [new PolicyInfo("A", "One"), new PolicyInfo("B", "Two")]));
}
