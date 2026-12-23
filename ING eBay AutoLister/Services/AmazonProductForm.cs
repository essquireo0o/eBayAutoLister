using System.Globalization;
using System.Text.Json.Nodes;
using ING_eBay_AutoLister.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace ING_eBay_AutoLister.Services;

// ── A new Amazon product, as a form a phone can show ──────────────────────────────────────────
//
// /api/amazon/listing-fill already says what a draft fills and what it does not. Its answer is the
// whole product type — some 150 attributes with their payload fragments — which is right for a desk
// and far too much for a phone. This file is the same fill, said compactly: only the attributes the
// seller has to look at, each with the control that answers it, the value it holds now, and the
// reason when it holds none.
//
// It is the SAME fill, not a second one. BuildAsync here is what /api/amazon/product submits from,
// so what the form showed and what is sent cannot disagree.
//
// Two things a phone needed that the fill could not do:
//
//   1. ANSWERING A COMPOSITE. A seller answer was one string per attribute, so anything Amazon
//      shapes as an object — a product identifier (number and kind), a weight (number and unit), a
//      list price — could never be answered by a person, and several of those are required. Parts
//      are answered as "attribute.part" and built against the schema's own sub-fields.
//
//   2. THE OFFER FACTS. Quantity is the seller's stock, stated on the offer screen. It is folded
//      in as their answer to fulfillment_availability so a product type that requires that
//      attribute is not blocked on something the seller has already said.
//
// Nothing here weakens AmazonListingMapper.NeverInvent. Every value still comes from the draft or
// from the seller, and a product identifier is only ever what the seller typed or scanned.

/// <summary>Builds a composite attribute from parts the seller answered one at a time.</summary>
public static class AmazonSellerParts
{
    /// <summary>The attribute that carries a UPC, EAN or GTIN.</summary>
    public const string ProductIdentifier = "externally_assigned_product_identifier";

    /// <summary>What <see cref="Build"/> made of the seller's parts.</summary>
    /// <param name="Node">The object to submit, or null when it cannot be.</param>
    /// <param name="Display">How the answer reads to a person.</param>
    /// <param name="Problem">Why there is no node. Empty when there is one.</param>
    /// <param name="Incomplete">True when the only problem is a required part not answered yet.</param>
    public sealed record Built(JsonObject? Node, string Display, string Problem, bool Incomplete);

    /// <summary>One answerable part of a composite: where it sits and what answers it.</summary>
    public sealed record Part(string Key, string Label, AmazonAttribute Schema, bool Required);

    /// <summary>True for the attributes that carry product photos.</summary>
    public static bool IsPhoto(string name) =>
        name.EndsWith("_image_locator", StringComparison.Ordinal) ||
        name.Contains("_image_locator_", StringComparison.Ordinal);

    /// <summary>True when the seller answered at least one part of this attribute.</summary>
    public static bool Any(AmazonAttribute attribute, IReadOnlyDictionary<string, string> answers)
    {
        var prefix = attribute.Name + ".";
        return answers.Any(a => a.Key.StartsWith(prefix, StringComparison.Ordinal) &&
                                !string.IsNullOrWhiteSpace(a.Value));
    }

    /// <summary>
    /// Every part a person can answer, flattened: <c>value</c>, <c>unit</c>, <c>length.value</c>.
    /// </summary>
    /// <remarks>
    /// A part is required only when it and every level above it are, so an optional side of a
    /// measurement does not demand its unit until the seller starts filling that side in.
    /// </remarks>
    public static List<Part> Parts(AmazonAttribute attribute)
    {
        var parts = new List<Part>();
        Walk(attribute, "", "", true, parts, 0);
        return parts;
    }

    private static void Walk(
        AmazonAttribute node, string path, string label, bool required, List<Part> into, int depth)
    {
        if (depth > AmazonSchemaParser.MaxDepth) return;

        foreach (var child in node.Children)
        {
            if (child.Hidden || !child.Editable) continue;

            var key = path.Length == 0 ? child.Name : path + "." + child.Name;

            if (child.Children.Count > 0)
            {
                Walk(child, key, Join(label, child.Title), required && child.Required, into, depth + 1);
                continue;
            }

            if (child.Type == "object") continue;   // a shape with nothing in it to answer

            // "Length" rather than "Length Length": a measurement's own number is named for the side.
            var own = path.Length > 0 && child.Name == "value" ? label : Join(label, child.Title);
            into.Add(new Part(key, own, child, required && child.Required));
        }
    }

    private static string Join(string before, string title) =>
        before.Length == 0 ? title
        : string.Equals(before, title, StringComparison.OrdinalIgnoreCase) ? before
        : before + " " + title.ToLowerInvariant();

    /// <summary>The seller's parts as the object Amazon's schema describes.</summary>
    public static Built Build(AmazonAttribute attribute, IReadOnlyDictionary<string, string> answers)
    {
        var missing = new List<string>();
        var wrong   = new List<string>();
        var shown   = new List<string>();

        var node = BuildObject(attribute, attribute.Name, answers, missing, wrong, shown, 0);
        var display = string.Join(" ", shown);

        if (wrong.Count > 0)
            return new Built(null, display, string.Join(" ", wrong), Incomplete: false);

        if (missing.Count > 0)
            return new Built(null, display, "Still needed: " + string.Join(", ", missing) + ".", Incomplete: true);

        if (node is null || node.Count == 0)
            return new Built(null, display, "Nothing was answered here.", Incomplete: true);

        if (attribute.Name == ProductIdentifier && ProductIdProblem(node) is { } problem)
            return new Built(null, display, problem, Incomplete: false);

        return new Built(node, display, "", Incomplete: false);
    }

    private static JsonObject? BuildObject(
        AmazonAttribute node, string path, IReadOnlyDictionary<string, string> answers,
        List<string> missing, List<string> wrong, List<string> shown, int depth)
    {
        var result = new JsonObject();
        if (depth > AmazonSchemaParser.MaxDepth) return result;

        foreach (var child in node.Children)
        {
            var key = path + "." + child.Name;

            if (child.Children.Count > 0)
            {
                var prefix = key + ".";
                var touched = answers.Any(a => a.Key.StartsWith(prefix, StringComparison.Ordinal) &&
                                               !string.IsNullOrWhiteSpace(a.Value));
                if (!touched)
                {
                    if (child.Required) missing.Add(child.Title);
                    continue;
                }

                var inner = BuildObject(child, key, answers, missing, wrong, shown, depth + 1);
                if (inner is null || inner.Count == 0) continue;
                result[child.Name] = child.RawType == "array" ? new JsonArray(inner) : inner;
                continue;
            }

            answers.TryGetValue(key, out var stated);
            var text = (stated ?? "").Trim();

            if (text.Length == 0)
            {
                if (child.Required) missing.Add(child.Title);
                continue;
            }

            // The schema's rules for one part, the same ones a whole attribute is held to.
            if (child.SelectionOnly && child.Values.Count > 0)
            {
                var matched = AmazonListingMapper.MatchValue(text, child);
                if (matched is null)
                {
                    wrong.Add($"\"{text}\" is not one of the values Amazon accepts for {child.Title} " +
                              $"({string.Join(", ", child.Values.Take(6))}{(child.Values.Count > 6 ? ", …" : "")}).");
                    continue;
                }
                text = matched;
            }
            else if (child.MaxLength > 0 && text.Length > child.MaxLength)
            {
                wrong.Add($"{child.Title} is {text.Length} characters, and Amazon's limit is {child.MaxLength}.");
                continue;
            }

            var value = AmazonListingMapper.ToNode(text, child.Type);
            if (value is null)
            {
                wrong.Add($"{child.Title} has to be a {child.Type}, and \"{text}\" is not one.");
                continue;
            }

            shown.Add(text);
            result[child.Name] = child.RawType == "array" ? new JsonArray(value) : value;
        }

        return result;
    }

    // ── The product identifier ────────────────────────────────────────────────

    /// <summary>
    /// Why a seller-entered identifier cannot be a real one, or null when nothing rules it out.
    /// </summary>
    /// <remarks>
    /// A check, never a correction. A UPC, EAN or GTIN ends in a check digit worked out from the
    /// others, so a mistyped or made-up number is nearly always caught here — and it is refused, not
    /// repaired, because a repaired barcode is an invented one. Passing this says only that the
    /// digits are consistent with each other; whether the number belongs to this product is the
    /// seller's statement and Amazon's to judge.
    /// </remarks>
    public static string? ProductIdProblem(JsonObject identifier)
    {
        var number = identifier["value"] is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : "";
        var kind   = identifier["type"]  is JsonValue t && t.TryGetValue<string>(out var k) ? k.Trim().ToLowerInvariant() : "";

        int[] lengths = kind switch
        {
            "upc"  => [12],
            "ean"  => [13, 8],
            "gtin" => [14, 13, 12, 8],
            _      => [],
        };
        if (lengths.Length == 0) return null;   // a kind this app has no rule for: Amazon decides

        if (!number.All(char.IsAsciiDigit))
            return $"A {kind.ToUpperInvariant()} is digits only. Enter it exactly as printed under the barcode.";

        if (!lengths.Contains(number.Length))
            return $"A {kind.ToUpperInvariant()} has {string.Join(" or ", lengths)} digits, and this has {number.Length}. " +
                   "Check it against the barcode on the item.";

        if (!HasValidCheckDigit(number))
            return "The last digit does not match the rest, so this is not a valid barcode number. " +
                   "Check it against the barcode on the item.";

        return null;
    }

    /// <summary>The GS1 check: from the right, weights 3 and 1 alternate, and the sum ends in 0.</summary>
    public static bool HasValidCheckDigit(string digits)
    {
        if (digits.Length < 8 || !digits.All(char.IsAsciiDigit)) return false;

        var sum = 0;
        for (var i = 0; i < digits.Length; i++)
        {
            var fromRight = digits.Length - 1 - i;
            sum += (digits[i] - '0') * (fromRight % 2 == 1 ? 3 : 1);
        }
        return sum % 10 == 0;
    }
}

/// <summary>
/// <c>/api/amazon/product-form</c> and <c>/api/amazon/product-form/types</c> — a new catalogue
/// product as a short form. Both read only; nothing is written to Amazon from here.
/// </summary>
public static class AmazonProductForm
{
    public const string FormPath  = "/api/amazon/product-form";
    public const string TypesPath = "/api/amazon/product-form/types";

    /// <summary>Most product types offered for one search.</summary>
    public const int MaxTypes = 10;

    /// <summary>Longest hint sent with a field. Amazon's guidance can run to paragraphs.</summary>
    public const int MaxHint = 240;

    /// <summary>The attributes answered on the offer screen rather than in the product form.</summary>
    private static readonly string[] OfferAttributes =
        ["condition_type", "condition_note", "purchasable_offer", "fulfillment_availability"];

    public static void Map(WebApplication app)
    {
        // The form for one product type: what Amazon requires, what the draft already answers,
        // and what is left for the seller. Takes the body /api/amazon/product takes.
        app.MapPost(FormPath, async (
            AmazonProductSubmitRequest request, AmazonProductTypeService productTypes,
            AmazonService amazon, CancellationToken cancellationToken) =>
        {
            // Counted before the fill, which keeps only the photos Amazon can fetch.
            var offered = request.Draft?.ImageUrls?.Count(url => !string.IsNullOrWhiteSpace(url)) ?? 0;
            return Results.Ok(Describe(await BuildAsync(request, productTypes, amazon, cancellationToken), offered));
        }).AmazonOwnerOnly().AmazonReadLimited(AmazonReadLimits.ProductForm);

        // Which product type. `title` asks Amazon to recommend for a whole product title;
        // `query` searches by the seller's own words.
        app.MapGet(TypesPath, async (
            string? title, string? query,
            AmazonProductTypeService productTypes, AmazonService amazon, CancellationToken cancellationToken) =>
        {
            var byTitle = string.IsNullOrWhiteSpace(query) && !string.IsNullOrWhiteSpace(title);
            var words   = (byTitle ? title ?? "" : query ?? "").Trim();
            if (words.Length > 200) words = words[..200];

            var search = await productTypes.SearchAsync(words, byTitle, cancellationToken);
            // Only when Amazon was actually asked; see AmazonProductTypeService.DescribeAsync.
            var notice = search.Status is AmazonDefinitionStatus.Ok or AmazonDefinitionStatus.NoMatch
                                       or AmazonDefinitionStatus.Ambiguous
                ? AmazonSandboxNotice.For(words, search.Candidates, amazon.Options.Sandbox) : "";
            return Results.Ok(Describe(search, byTitle, notice));
        }).AmazonOwnerOnly().AmazonReadLimited(AmazonReadLimits.ProductFormTypes);
    }

    // ── The fill behind the form ──────────────────────────────────────────────

    /// <summary>
    /// The draft with the seller's offer facts folded in as their answers.
    /// </summary>
    /// <remarks>
    /// Only what the seller stated. A quantity that was not given adds nothing, so a product type
    /// that requires availability stays blocked on it rather than being given a stock level.
    /// </remarks>
    public static AmazonFillRequest Prepare(AmazonProductSubmitRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var draft = request.Draft ?? new AmazonFillRequest();
        draft.SellerAttributes ??= [];

        if (request.Quantity is { } quantity && quantity >= 0)
        {
            const string Availability = "fulfillment_availability";
            draft.SellerAttributes.TryAdd($"{Availability}.quantity",
                quantity.ToString(CultureInfo.InvariantCulture));
            draft.SellerAttributes.TryAdd($"{Availability}.fulfillment_channel_code",
                string.IsNullOrWhiteSpace(request.FulfillmentChannelCode)
                    ? AmazonOfferPayload.SellerFulfilled : request.FulfillmentChannelCode.Trim());
        }

        // Photos. Amazon downloads each one itself, so only this engine's public photo links go:
        // a signed-in path or somebody else's URL is left out rather than sent to fail. The order
        // is the seller's, first one the main image, and nothing is added or reordered here.
        draft.ImageUrls = (draft.ImageUrls ?? [])
            .Where(AmazonPhotoLinks.IsPublicLink)
            .Select(url => url.Trim())
            .Distinct(StringComparer.Ordinal)
            .Take(AmazonPhotoLinks.MaxPhotos)
            .ToList();

        return draft;
    }

    /// <summary>The fill a new product is shown from and submitted from.</summary>
    /// <remarks>
    /// Photos travel with the product, so a main image Amazon requires and the draft does not have
    /// is missing like any other required attribute.
    /// </remarks>
    public static Task<AmazonListingFill> BuildAsync(
        AmazonProductSubmitRequest request, AmazonProductTypeService productTypes,
        AmazonService amazon, CancellationToken cancellationToken) =>
        AmazonListingFillEndpoints.BuildAsync(
            Prepare(request), productTypes, amazon, cancellationToken);

    // ── As JSON ───────────────────────────────────────────────────────────────

    /// <summary>One fill as the compact form a phone renders.</summary>
    /// <param name="photosOffered">How many photos the request named, before any were left out. -1 = not counted.</param>
    public static object Describe(AmazonListingFill fill, int photosOffered = -1)
    {
        var fields = fill.Attributes.Where(Shown).ToList();
        var photos = fill.Attributes.Where(a => AmazonSellerParts.IsPhoto(a.Name)).ToList();
        var identifier = fill.Attributes.FirstOrDefault(a => a.Name == AmazonSellerParts.ProductIdentifier);

        return new
        {
            status      = fill.Status,
            message     = fill.Message,
            headline    = fill.Headline,
            canSubmit   = fill.CanSubmit,
            notice      = fill.SandboxNotice,
            productType = fill.ProductType,
            displayName = fill.DisplayName,
            counts = new
            {
                fields = fields.Count,
                filled = fields.Count(a => a.IsFilled),
                open   = fields.Count(Open),
            },
            fields = fields.Select(Describe),
            // The product identifier, said once and apart: whether Amazon asks for one here, and
            // whether the seller has given it. Null when this product type has no such attribute.
            productId = identifier is null ? null : new
            {
                name     = identifier.Name,
                required = identifier.Required || identifier.ConditionallyRequired,
                filled   = identifier.IsFilled,
            },
            photos = DescribePhotos(photos, photosOffered),
        };
    }

    /// <summary>
    /// The photos as one answer: whether Amazon requires a main image, how many go with the
    /// product and in what order, and how many were named but are not going.
    /// </summary>
    private static object DescribePhotos(List<AmazonFilledAttribute> photos, int offered)
    {
        static int Slot(string name) =>
            name == "main_product_image_locator" ? 0
            : int.TryParse(name[(name.LastIndexOf('_') + 1)..], out var nth) ? nth : int.MaxValue;

        var required = photos.Any(a => a.Required);
        var main     = photos.FirstOrDefault(a => a.Name == "main_product_image_locator");
        var urls     = photos.Where(a => a.IsFilled && a.Name.Contains("product_image_locator", StringComparison.Ordinal))
                             .OrderBy(a => Slot(a.Name))
                             .Select(a => a.Values.FirstOrDefault() ?? "")
                             .Where(url => url.Length > 0)
                             .ToList();
        var leftOut  = offered < 0 ? 0 : Math.Max(0, offered - urls.Count);

        var note = urls.Count switch
        {
            0 when required => "Amazon asks for a main photo on this product type, and none is going with it yet.",
            0 => "No photo is going with this product.",
            1 => "1 photo goes with this product. It is the main image.",
            _ => $"{urls.Count} photos go with this product. The first is the main image.",
        };
        if (leftOut > 0)
            note += $" {leftOut} more {(leftOut == 1 ? "was" : "were")} left out: Amazon only gets photos it can " +
                    "fetch from this engine, and only as many as this product type takes.";

        return new
        {
            required,
            sent  = main is { IsFilled: true },
            count = urls.Count,
            leftOut,
            urls,
            note,
        };
    }

    /// <summary>
    /// Whether an attribute belongs on the form: Amazon needs it, something is wrong with it, or
    /// the seller answered it.
    /// </summary>
    private static bool Shown(AmazonFilledAttribute a)
    {
        if (a.Schema is { Hidden: true } or { Editable: false }) return false;

        // An existing ASIN is the other path's answer (an offer on a product Amazon has). A new
        // product is identified by its barcode.
        if (a.Name == "merchant_suggested_asin") return false;

        return a.Required || a.ConditionallyRequired || a.IsBlocking ||
               a.Source == AmazonListingMapper.SellerAnswerSource;
    }

    /// <summary>True when the seller still has something to do about this one.</summary>
    private static bool Open(AmazonFilledAttribute a) =>
        a.IsBlocking || a.State == AmazonFillState.MissingConditional;

    private static object Describe(AmazonFilledAttribute a)
    {
        var schema = a.Schema ?? new AmazonAttribute { Name = a.Name, Title = a.Title, Type = a.Type };
        var kind   = KindOf(schema);
        var first  = FirstEntry(a.Payload);

        return new
        {
            name     = a.Name,
            label    = a.Title,
            hint     = Hint(schema),
            example  = schema.Children.Count == 0 ? schema.Examples.FirstOrDefault() ?? "" : "",
            // Where the seller answers it: in the product form, on the offer screen, or with photos.
            step     = OfferAttributes.Contains(a.Name, StringComparer.Ordinal) ? "offer"
                     : AmazonSellerParts.IsPhoto(a.Name) ? "photos" : "product",
            kind,
            required = a.Required ? "yes" : a.ConditionallyRequired ? "one_of" : "no",
            maxLength = schema.MaxLength,
            // How many values Amazon takes: 1 for a single value, 0 when it set no limit.
            maxCount  = schema.RawType == "array" ? schema.MaxCount : 1,
            options   = Options(schema),
            state     = a.State,
            filled    = a.IsFilled,
            blocking  = a.IsBlocking,
            // What the control shows now. One line per value where Amazon takes several.
            value     = schema.Children.Count > 0 ? "" : string.Join("\n", a.Values),
            display   = string.Join(", ", a.Values),
            source    = a.Source,
            // Why it is empty or refused; for a filled one, what was done to the value on the way in.
            reason    = a.Note,
            parts     = kind is "group" or "product_id"
                ? AmazonSellerParts.Parts(schema).Select(p => new
                {
                    key       = p.Key,
                    label     = p.Label,
                    kind      = KindOf(p.Schema),
                    required  = p.Required,
                    maxLength = p.Schema.MaxLength,
                    options   = Options(p.Schema),
                    value     = PartValue(first, p.Key),
                })
                : [],
        };
    }

    /// <summary>The control that answers an attribute.</summary>
    /// <remarks>
    /// <c>text</c>, <c>lines</c> (one value per line), <c>integer</c>, <c>number</c>, <c>yes_no</c>,
    /// <c>pick</c> (one of Amazon's values), <c>multi</c> (any of them), <c>group</c> (parts),
    /// <c>product_id</c> (a barcode number and its kind), or <c>unsupported</c> when Amazon wants a
    /// shape this form cannot collect.
    /// </remarks>
    public static string KindOf(AmazonAttribute schema)
    {
        if (schema.Children.Count > 0)
            return AmazonSellerParts.Parts(schema).Count == 0 ? "unsupported"
                : schema.Name == AmazonSellerParts.ProductIdentifier ? "product_id" : "group";

        if (schema.SelectionOnly && schema.Values.Count > 0)
            return schema.MultiSelect ? "multi" : "pick";

        return schema.Type switch
        {
            "boolean" => "yes_no",
            "integer" => "integer",
            "number"  => "number",
            "string"  => schema.MultiSelect ? "lines" : "text",
            _         => "unsupported",
        };
    }

    private static IEnumerable<object> Options(AmazonAttribute schema)
    {
        if (schema.Type == "boolean" && schema.Values.Count == 0)
            return [new { value = "true", label = "Yes" }, new { value = "false", label = "No" }];

        return schema.Values.Select((value, i) => new
        {
            value,
            label = i < schema.ValueLabels.Count && !string.IsNullOrWhiteSpace(schema.ValueLabels[i])
                ? schema.ValueLabels[i] : value,
        });
    }

    private static string Hint(AmazonAttribute schema)
    {
        var text = (schema.Description ?? "").Trim();
        return text.Length <= MaxHint ? text : text[..(MaxHint - 1)].TrimEnd() + "…";
    }

    private static JsonObject? FirstEntry(JsonNode? payload) => payload switch
    {
        JsonArray { Count: > 0 } array => array[0] as JsonObject,
        JsonObject one                 => one,
        _                              => null,
    };

    /// <summary>What a part holds now, read back out of the payload by its path.</summary>
    private static string PartValue(JsonObject? entry, string key)
    {
        JsonNode? node = entry;
        foreach (var segment in key.Split('.'))
        {
            if (node is JsonArray { Count: > 0 } array) node = array[0];
            if (node is not JsonObject inner || !inner.TryGetPropertyValue(segment, out node)) return "";
        }

        if (node is JsonArray { Count: > 0 } last) node = last[0];
        return node is JsonValue value ? value.ToString() : "";
    }

    /// <summary>A product type search as the short list a phone picks from.</summary>
    public static object Describe(AmazonProductTypeSearchResult search, bool byTitle, string notice)
    {
        // "Several, none clearly the one" is not a failure on a screen whose whole job is to let
        // the seller pick from several.
        var status = search.Status == AmazonDefinitionStatus.Ambiguous ? AmazonDefinitionStatus.Ok : search.Status;

        return new
        {
            status,
            message    = status == AmazonDefinitionStatus.Ok ? "" : search.Message,
            searchedBy = byTitle ? "title" : "words",
            query      = search.Query,
            notice,
            // The one the words clearly name, when they do. Offered, never chosen for the seller.
            suggested  = search.Chosen?.ProductType.Name,
            types      = search.Candidates.Take(MaxTypes).Select(c => new
            {
                name        = c.Name,
                displayName = c.Label,
            }),
        };
    }
}
