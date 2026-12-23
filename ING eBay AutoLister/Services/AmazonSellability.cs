using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace ING_eBay_AutoLister.Services;

// ── May I sell this, and what will I keep ─────────────────────────────────────────────────────
//
// Two questions a seller should have answered BEFORE an offer is submitted, both of them reads:
//
//   GET  /listings/2021-08-01/restrictions?asin=…&sellerId=…&marketplaceIds=…&conditionType=…
//        Listings Restrictions 2021-08-01, getListingsRestrictions. Each restriction carries
//        Amazon's own reasons and, where there is a way forward, a link to request approval.
//
//   POST /products/fees/v0/items/{Asin}/feesEstimate
//        Product Fees v0, getMyFeesEstimateForASIN. A POST because the price travels in a body;
//        it estimates and creates nothing. Asked for a merchant-fulfilled offer.
//
// Both are about ONE seller account (the restrictions are that seller's, the fees are "my" fees),
// so on the hosted build both routes answer the owner and nobody else. A 429 is answered plainly
// as "unavailable" and never retried. Nothing Amazon said is reworded: reasons, reason codes and
// links go out as they came in.

public static class AmazonSellabilityStatus
{
    public const string Ok            = "ok";
    public const string Unavailable   = "unavailable";
    public const string NotConfigured = "not_configured";
    public const string BadRequest    = "bad_request";
    /// <summary>Amazon answered the fee request and gave no estimate (its own <c>ClientError</c>/<c>ServiceError</c>).</summary>
    public const string NoEstimate    = "no_estimate";
}

// ── Restrictions ──────────────────────────────────────────────────────────────────────────────

public sealed record AmazonRestrictionLink(string Resource, string Verb, string Title, string Type);

/// <param name="ReasonCode"><c>APPROVAL_REQUIRED</c>, <c>ASIN_NOT_FOUND</c>, <c>NOT_ELIGIBLE</c>, or empty when Amazon gave none.</param>
public sealed record AmazonRestrictionReason(string Message, string ReasonCode, IReadOnlyList<AmazonRestrictionLink> Links);

public sealed record AmazonRestriction(string MarketplaceId, string ConditionType, IReadOnlyList<AmazonRestrictionReason> Reasons);

/// <param name="Allowed">
/// True when Amazon returned no restriction, false when it returned one or more, and null when
/// Amazon was not asked or its answer could not be read. Null is never read as true.
/// </param>
public sealed record AmazonRestrictionsAnswer(
    string Status, bool? Allowed, string Detail, string Asin, string Condition,
    IReadOnlyList<AmazonRestriction> Restrictions);

/// <summary>Reading the restrictions answer. Pure, so every shape is testable without Amazon.</summary>
public static class AmazonRestrictionsParser
{
    private const string Root = "/listings/2021-08-01/restrictions";

    /// <remarks><c>conditionType</c> is left off when no condition was given; Amazon then answers for every condition.</remarks>
    public static string Path(string asin, string sellerId, string marketplaceId, string condition) =>
        $"{Root}?asin={Uri.EscapeDataString(asin)}&sellerId={Uri.EscapeDataString(sellerId)}" +
        $"&marketplaceIds={Uri.EscapeDataString(marketplaceId)}" +
        (condition.Length > 0 ? $"&conditionType={Uri.EscapeDataString(condition)}" : "") +
        "&reasonLocale=en_US";

    /// <summary>
    /// The restrictions Amazon returned, or null when the body is not a restrictions answer at all.
    /// </summary>
    /// <remarks>
    /// Null and an empty list are different facts. An empty <c>restrictions</c> array is Amazon
    /// saying it has no restriction to report; a body with no such array says nothing, and is not
    /// allowed to pass for "no restrictions". A restriction for another marketplace, or — when a
    /// condition was asked about — for another condition, is left out; one that names neither is kept.
    /// </remarks>
    public static List<AmazonRestriction>? Restrictions(string json, string marketplaceId = "", string condition = "")
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object ||
            !doc.RootElement.TryGetProperty("restrictions", out var entries) || entries.ValueKind != JsonValueKind.Array)
            return null;

        var found = new List<AmazonRestriction>();
        foreach (var entry in entries.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) continue;

            var marketplace = Text(entry, "marketplaceId");
            if (marketplaceId.Length > 0 && marketplace.Length > 0 && !marketplace.Equals(marketplaceId, StringComparison.Ordinal))
                continue;

            var conditionType = Text(entry, "conditionType");
            if (condition.Length > 0 && conditionType.Length > 0 && !conditionType.Equals(condition, StringComparison.Ordinal))
                continue;

            found.Add(new AmazonRestriction(marketplace, conditionType, Reasons(entry)));
        }
        return found;
    }

    private static List<AmazonRestrictionReason> Reasons(JsonElement restriction)
    {
        var reasons = new List<AmazonRestrictionReason>();
        if (!restriction.TryGetProperty("reasons", out var entries) || entries.ValueKind != JsonValueKind.Array) return reasons;

        foreach (var entry in entries.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) continue;

            var links = new List<AmazonRestrictionLink>();
            if (entry.TryGetProperty("links", out var linkEntries) && linkEntries.ValueKind == JsonValueKind.Array)
                foreach (var link in linkEntries.EnumerateArray())
                {
                    var resource = Text(link, "resource");
                    if (resource.Length == 0) continue;
                    links.Add(new AmazonRestrictionLink(resource, Text(link, "verb"), Text(link, "title"), Text(link, "type")));
                }

            reasons.Add(new AmazonRestrictionReason(Text(entry, "message"), Text(entry, "reasonCode"), links));
        }
        return reasons;
    }

    internal static string Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
}

// ── Fees ──────────────────────────────────────────────────────────────────────────────────────

/// <summary>One line of Amazon's fee breakdown: its own fee type and the final amount after any promotion.</summary>
public sealed record AmazonFeeLine(string Type, decimal Amount);

/// <param name="Succeeded">Amazon's <c>Status</c> was <c>Success</c> and it gave a total.</param>
/// <param name="ReferralFee">The <c>ReferralFee</c> line, or null when the breakdown has none.</param>
/// <param name="ErrorMessage">Amazon's own <c>Error.Message</c> when it gave no estimate.</param>
public sealed record AmazonFeeEstimate(
    bool Succeeded, string AmazonStatus, decimal? TotalFees, string Currency, decimal? ReferralFee,
    IReadOnlyList<AmazonFeeLine> Fees, string EstimatedAt, string ErrorCode, string ErrorMessage);

/// <param name="OtherFees">Amazon's total less the referral fee. Null when the breakdown named no referral fee.</param>
/// <param name="TakeHome">The price less Amazon's total. What is left before the seller's own postage and costs.</param>
public sealed record AmazonFeesAnswer(
    string Status, string Detail, string Asin, decimal? Price, string Currency,
    decimal? ReferralFee, decimal? OtherFees, decimal? TotalFees, decimal? TakeHome,
    IReadOnlyList<AmazonFeeLine> Fees, string EstimatedAt);

/// <summary>Writing the fee request and reading its answer. Pure.</summary>
public static class AmazonFeesParser
{
    public const string ReferralFeeType = "ReferralFee";

    public static string Path(string asin) => $"/products/fees/v0/items/{Uri.EscapeDataString(asin)}/feesEstimate";

    /// <summary>
    /// The request body for a merchant-fulfilled offer at <paramref name="price"/> with no shipping charge.
    /// </summary>
    /// <remarks>
    /// <c>IsAmazonFulfilled</c> is false: the only offer this app submits is shipped by the seller.
    /// <c>Shipping</c> is stated as zero rather than left out, because the offer carries no shipping
    /// charge of its own and the estimate should be for exactly that.
    /// </remarks>
    public static string Body(string marketplaceId, decimal price, string currency, string identifier) =>
        JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["FeesEstimateRequest"] = new Dictionary<string, object>
            {
                ["MarketplaceId"]     = marketplaceId,
                ["IsAmazonFulfilled"] = false,
                ["PriceToEstimateFees"] = new Dictionary<string, object>
                {
                    ["ListingPrice"] = new Dictionary<string, object> { ["CurrencyCode"] = currency, ["Amount"] = price },
                    ["Shipping"]     = new Dictionary<string, object> { ["CurrencyCode"] = currency, ["Amount"] = 0m },
                },
                ["Identifier"] = identifier,
            },
        });

    /// <summary>
    /// The estimate in <c>payload.FeesEstimateResult</c>, or null when the body holds no such result.
    /// </summary>
    /// <remarks>
    /// Each fee line is read at its <c>FinalFee</c> (the amount after any promotion), falling back to
    /// <c>FeeAmount</c>. Amazon answers 200 with <c>Status</c> <c>ClientError</c> or <c>ServiceError</c>
    /// and an <c>Error</c> when it cannot estimate; that comes back as not succeeded with its message.
    /// A <c>Success</c> that carries no total is not a success here: there is no number to show.
    /// </remarks>
    public static AmazonFeeEstimate? Estimate(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object ||
            !doc.RootElement.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object ||
            !payload.TryGetProperty("FeesEstimateResult", out var result) || result.ValueKind != JsonValueKind.Object)
            return null;

        var status = AmazonRestrictionsParser.Text(result, "Status");

        var errorCode = "";
        var errorMessage = "";
        if (result.TryGetProperty("Error", out var error) && error.ValueKind == JsonValueKind.Object)
        {
            errorCode    = AmazonRestrictionsParser.Text(error, "Code");
            errorMessage = AmazonRestrictionsParser.Text(error, "Message");
        }

        decimal? total = null;
        decimal? referral = null;
        var currency = "";
        var at = "";
        var lines = new List<AmazonFeeLine>();

        if (result.TryGetProperty("FeesEstimate", out var estimate) && estimate.ValueKind == JsonValueKind.Object)
        {
            at = AmazonRestrictionsParser.Text(estimate, "TimeOfFeesEstimation");
            (total, currency) = Money(estimate, "TotalFeesEstimate");

            if (estimate.TryGetProperty("FeeDetailList", out var details) && details.ValueKind == JsonValueKind.Array)
                foreach (var detail in details.EnumerateArray())
                {
                    var type = AmazonRestrictionsParser.Text(detail, "FeeType");
                    var (amount, _) = Money(detail, "FinalFee");
                    if (amount is null) (amount, _) = Money(detail, "FeeAmount");
                    if (type.Length == 0 || amount is not { } value) continue;

                    lines.Add(new AmazonFeeLine(type, value));
                    if (type.Equals(ReferralFeeType, StringComparison.OrdinalIgnoreCase)) referral = (referral ?? 0m) + value;
                }
        }

        var succeeded = status.Equals("Success", StringComparison.OrdinalIgnoreCase) && total is not null;
        return new AmazonFeeEstimate(succeeded, status, total, currency, referral, lines, at, errorCode, errorMessage);
    }

    private static (decimal? Amount, string Currency) Money(JsonElement parent, string name)
    {
        if (parent.ValueKind != JsonValueKind.Object ||
            !parent.TryGetProperty(name, out var money) || money.ValueKind != JsonValueKind.Object)
            return (null, "");

        decimal? amount = money.TryGetProperty("Amount", out var value) && value.ValueKind == JsonValueKind.Number &&
                          value.TryGetDecimal(out var number) ? number : null;
        return (amount, AmazonRestrictionsParser.Text(money, "CurrencyCode"));
    }

    /// <summary>A price as typed in a query string: a positive amount with at most two decimal places, or null.</summary>
    public static decimal? Price(string? raw)
    {
        var text = (raw ?? "").Trim();
        if (text.Length == 0 || text.Length > 12 || !text.All(c => char.IsAsciiDigit(c) || c == '.')) return null;
        if (!decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var price)) return null;
        return price > 0m && decimal.Round(price, 2) == price ? price : null;
    }
}

// ── The service ───────────────────────────────────────────────────────────────────────────────

public sealed class AmazonSellabilityService(AmazonService amazon, ActionLog log)
{
    /// <summary>
    /// True when a real (production) Amazon connection with a marketplace and a seller id is
    /// configured. The sandbox counts as none: it replays fixed answers whatever is asked, and a
    /// real-looking "allowed" or fee for the wrong product is worse than no answer.
    /// </summary>
    public bool Ready =>
        !amazon.Options.Sandbox && amazon.Options.CanObtainToken &&
        !string.IsNullOrWhiteSpace(amazon.Options.MarketplaceId) && !string.IsNullOrWhiteSpace(amazon.Options.SellerId);

    public static string? Asin(string? raw)
    {
        var asin = (raw ?? "").Trim().ToUpperInvariant();
        return asin.Length == 10 && asin.All(c => char.IsAsciiDigit(c) || c is >= 'A' and <= 'Z') ? asin : null;
    }

    /// <summary>Whether Amazon lets this seller list the product, in this condition when one is given. One request, never retried.</summary>
    public async Task<AmazonRestrictionsAnswer> RestrictionsAsync(string? asinText, string? conditionText, CancellationToken ct = default)
    {
        var condition = (conditionText ?? "").Trim();

        if (Asin(asinText) is not { } asin)
            return new(AmazonSellabilityStatus.BadRequest, null, "Give the ASIN of the Amazon product: ten letters and digits.", "", condition, []);

        if (condition.Length > 0 && !AmazonOfferCheck.KnownConditions.Contains(condition))
            return new(AmazonSellabilityStatus.BadRequest, null,
                $"\"{condition}\" is not one of Amazon's condition types, so Amazon was not asked.", asin, condition, []);

        if (!Ready)
            return new(AmazonSellabilityStatus.NotConfigured, null,
                "Amazon cannot be asked from here: there is no production Amazon connection.", asin, condition, []);

        var marketplace = amazon.Options.MarketplaceId.Trim();
        try
        {
            using var response = await amazon.SendAsync(HttpMethod.Get,
                AmazonRestrictionsParser.Path(asin, amazon.Options.SellerId.Trim(), marketplace, condition), cancellationToken: ct);
            var body = await response.Content.ReadAsStringAsync(ct);

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                log.Add("Warning", "Amazon restrictions check throttled", "HTTP 429");
                return new(AmazonSellabilityStatus.Unavailable, null,
                    "Amazon is limiting how often this can be checked right now. Wait a few seconds and check again.", asin, condition, []);
            }

            if (response.StatusCode != HttpStatusCode.OK)
            {
                log.Add("Warning", "Amazon restrictions check refused", $"HTTP {(int)response.StatusCode}");
                return new(AmazonSellabilityStatus.Unavailable, null,
                    $"Amazon did not answer the restrictions check (HTTP {(int)response.StatusCode}).", asin, condition, []);
            }

            if (AmazonRestrictionsParser.Restrictions(body, marketplace, condition) is not { } restrictions)
                return new(AmazonSellabilityStatus.Unavailable, null,
                    "Amazon's answer to the restrictions check could not be read.", asin, condition, []);

            return restrictions.Count == 0
                ? new(AmazonSellabilityStatus.Ok, true, "Amazon returned no restrictions for this product on your account.", asin, condition, [])
                : new(AmazonSellabilityStatus.Ok, false, "Amazon restricts this product on your account.", asin, condition, restrictions);
        }
        catch (Exception ex) when (Expected(ex, ct))
        {
            // The type only. An exception message here can quote a URL, and the URL names the seller.
            log.Add("Warning", "Amazon restrictions check failed", ex.GetType().Name);
            return new(AmazonSellabilityStatus.Unavailable, null,
                "Amazon could not be reached to check restrictions. Try again in a moment.", asin, condition, []);
        }
    }

    /// <summary>What Amazon would charge on a merchant-fulfilled offer at this price. One request, never retried.</summary>
    public async Task<AmazonFeesAnswer> FeesAsync(string? asinText, string? priceText, CancellationToken ct = default)
    {
        const string currency = AmazonOfferPayload.DefaultCurrency;

        if (Asin(asinText) is not { } asin)
            return Fees(AmazonSellabilityStatus.BadRequest, "Give the ASIN of the Amazon product: ten letters and digits.", "", null);

        if (AmazonFeesParser.Price(priceText) is not { } price)
            return Fees(AmazonSellabilityStatus.BadRequest, "Give a price above zero with at most two decimal places, such as 24.99.", asin, null);

        if (!Ready)
            return Fees(AmazonSellabilityStatus.NotConfigured, "Amazon cannot be asked from here: there is no production Amazon connection.", asin, price);

        try
        {
            using var content = new StringContent(
                AmazonFeesParser.Body(amazon.Options.MarketplaceId.Trim(), price, currency, "ING-" + asin),
                Encoding.UTF8, "application/json");
            using var response = await amazon.SendAsync(HttpMethod.Post, AmazonFeesParser.Path(asin), content, ct);
            var body = await response.Content.ReadAsStringAsync(ct);

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                log.Add("Warning", "Amazon fee estimate throttled", "HTTP 429");
                return Fees(AmazonSellabilityStatus.Unavailable,
                    "Amazon is limiting how often fees can be estimated right now. Wait a few seconds and try again.", asin, price);
            }

            if (response.StatusCode != HttpStatusCode.OK)
            {
                log.Add("Warning", "Amazon fee estimate refused", $"HTTP {(int)response.StatusCode}");
                return Fees(AmazonSellabilityStatus.Unavailable,
                    $"Amazon did not answer the fee estimate (HTTP {(int)response.StatusCode}).", asin, price);
            }

            if (AmazonFeesParser.Estimate(body) is not { } estimate)
                return Fees(AmazonSellabilityStatus.Unavailable, "Amazon's answer to the fee estimate could not be read.", asin, price);

            if (!estimate.Succeeded || estimate.TotalFees is not { } total)
                return Fees(AmazonSellabilityStatus.NoEstimate,
                    estimate.ErrorMessage.Length > 0
                        ? "Amazon gave no fee estimate: " + estimate.ErrorMessage
                        : "Amazon gave no fee estimate for this product at this price.", asin, price);

            return new(AmazonSellabilityStatus.Ok,
                "Amazon's estimate for an offer you ship yourself. Your own postage and costs are not included.",
                asin, price, estimate.Currency.Length > 0 ? estimate.Currency : currency,
                estimate.ReferralFee, estimate.ReferralFee is { } referral ? total - referral : null,
                total, price - total, estimate.Fees, estimate.EstimatedAt);
        }
        catch (Exception ex) when (Expected(ex, ct))
        {
            log.Add("Warning", "Amazon fee estimate failed", ex.GetType().Name);
            return Fees(AmazonSellabilityStatus.Unavailable, "Amazon could not be reached to estimate fees. Try again in a moment.", asin, price);
        }
    }

    private static AmazonFeesAnswer Fees(string status, string detail, string asin, decimal? price) =>
        new(status, detail, asin, price, AmazonOfferPayload.DefaultCurrency, null, null, null, null, [], "");

    private static bool Expected(Exception ex, CancellationToken ct) =>
        ex is HttpRequestException or JsonException or InvalidOperationException or AmazonTokenException ||
        ex is TaskCanceledException && !ct.IsCancellationRequested;
}

/// <summary>
/// <c>GET /api/amazon/restrictions?asin=…&amp;condition=…</c> and <c>GET /api/amazon/fees?asin=…&amp;price=…</c>.
/// </summary>
/// <remarks>
/// Owner-only on the hosted build: both read things that are the seller account's own. They answer
/// 200 with a status, like the rest of the Amazon routes, and neither changes anything on Amazon.
/// </remarks>
public static class AmazonSellabilityEndpoints
{
    public const string RestrictionsPath = "/api/amazon/restrictions";
    public const string FeesPath         = "/api/amazon/fees";

    public static void Map(WebApplication app)
    {
        app.MapGet(RestrictionsPath, async (string? asin, string? condition, AmazonSellabilityService service, CancellationToken ct) =>
            Results.Ok(Describe(await service.RestrictionsAsync(asin, condition, ct))))
            .AmazonOwnerOnly().AmazonReadLimited(AmazonReadLimits.Restrictions);

        app.MapGet(FeesPath, async (string? asin, string? price, AmazonSellabilityService service, CancellationToken ct) =>
            Results.Ok(Describe(await service.FeesAsync(asin, price, ct))))
            .AmazonOwnerOnly().AmazonReadLimited(AmazonReadLimits.Fees);
    }

    public static object Describe(AmazonRestrictionsAnswer answer) => new
    {
        status       = answer.Status,
        allowed      = answer.Allowed,
        detail       = answer.Detail,
        asin         = answer.Asin,
        condition    = answer.Condition,
        restrictions = answer.Restrictions.Select(r => new
        {
            marketplaceId = r.MarketplaceId,
            conditionType = r.ConditionType,
            reasons       = r.Reasons.Select(reason => new
            {
                message    = reason.Message,
                reasonCode = reason.ReasonCode,
                links      = reason.Links.Select(l => new { resource = l.Resource, verb = l.Verb, title = l.Title, type = l.Type }),
            }),
        }),
    };

    public static object Describe(AmazonFeesAnswer answer) => new
    {
        status      = answer.Status,
        detail      = answer.Detail,
        asin        = answer.Asin,
        price       = answer.Price,
        currency    = answer.Currency,
        fulfillment = "merchant",
        referralFee = answer.ReferralFee,
        otherFees   = answer.OtherFees,
        totalFees   = answer.TotalFees,
        takeHome    = answer.TakeHome,
        fees        = answer.Fees.Select(f => new { type = f.Type, amount = f.Amount }),
        estimatedAt = answer.EstimatedAt,
    };
}
