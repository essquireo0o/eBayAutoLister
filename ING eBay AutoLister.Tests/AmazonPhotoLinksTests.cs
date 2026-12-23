using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using ING_eBay_AutoLister.Models;
using ING_eBay_AutoLister.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ING_eBay_AutoLister.Tests;

/// <summary>
/// Photos Amazon can fetch: a public copy under an unguessable name. What is proven here is that the
/// name is the only way in, that nothing but a stored JPEG or PNG ever comes out, that a copy stops
/// being served after 14 days, that only the owner can make one, and that the links reach the
/// product submission in the seller's order with the main image first.
/// </summary>
public class AmazonPhotoLinksTests
{
    private const string Password = "correct horse battery staple 42";
    private const string OwnerEmail = "owner@example.com";
    private const string OtherEmail = "stranger@example.com";
    private const string PublicBase = "https://engine.example.test";
    private const string Marketplace = "ATVPDKIKX0DER";

    // ── Sample images: a real header, which is all that is read ───────────────────────────────

    private static byte[] Png(int width, int height)
    {
        var bytes = new List<byte> { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 0, 0, 0, 13 };
        bytes.AddRange("IHDR"u8.ToArray());
        bytes.AddRange([(byte)(width >> 24), (byte)(width >> 16), (byte)(width >> 8), (byte)width]);
        bytes.AddRange([(byte)(height >> 24), (byte)(height >> 16), (byte)(height >> 8), (byte)height]);
        bytes.AddRange([8, 2, 0, 0, 0, 1, 2, 3, 4]);
        bytes.AddRange(Guid.NewGuid().ToByteArray());   // so two samples are never the same bytes
        return [.. bytes];
    }

    private static byte[] Jpeg(int width, int height)
    {
        var bytes = new List<byte> { 0xff, 0xd8 };
        // APP0 (JFIF), 16 bytes long, then a quantisation table segment to walk past.
        bytes.AddRange([0xff, 0xe0, 0x00, 0x10, 0x4a, 0x46, 0x49, 0x46, 0x00, 1, 1, 0, 0, 1, 0, 1, 0, 0]);
        bytes.AddRange([0xff, 0xdb, 0x00, 0x04, 0x00, 0x10]);
        // SOF0: length 17, precision 8, height, width, 3 components.
        bytes.AddRange([0xff, 0xc0, 0x00, 0x11, 0x08, (byte)(height >> 8), (byte)height, (byte)(width >> 8), (byte)width,
                        3, 1, 0x22, 0, 2, 0x11, 1, 3, 0x11, 1]);
        bytes.AddRange([0xff, 0xda, 0x00, 0x02]);
        bytes.AddRange(Guid.NewGuid().ToByteArray());
        bytes.AddRange([0xff, 0xd9]);
        return [.. bytes];
    }

    private static readonly byte[] Html = Encoding.UTF8.GetBytes("<html><script>alert(1)</script></html>");

    // ── Reading a header ──────────────────────────────────────────────────────────────────────

    [Fact]
    public void A_jpeg_and_a_png_are_read_for_their_format_and_pixel_size()
    {
        Assert.Equal(new AmazonPhotoInfo("jpeg", 1600, 1200), AmazonPhotoImage.Inspect(Jpeg(1600, 1200)));
        Assert.Equal(new AmazonPhotoInfo("png", 640, 2000), AmazonPhotoImage.Inspect(Png(640, 2000)));
        Assert.Equal(2000, AmazonPhotoImage.Inspect(Png(640, 2000))!.LongSide);
    }

    [Fact]
    public void Anything_that_is_not_a_jpeg_or_png_is_not_an_image()
    {
        Assert.Null(AmazonPhotoImage.Inspect(Html));
        Assert.Null(AmazonPhotoImage.Inspect([]));
        Assert.Null(AmazonPhotoImage.Inspect("GIF89a\u0001\u0000\u0001\u0000"u8));
        Assert.Null(AmazonPhotoImage.Inspect("%PDF-1.7 not a picture"u8));
        Assert.Null(AmazonPhotoImage.Inspect("<svg xmlns='http://www.w3.org/2000/svg'/>"u8));
        // The first three bytes of a JPEG and nothing after them that parses.
        Assert.Null(AmazonPhotoImage.Inspect([0xff, 0xd8, 0xff, 0xe0, 0x00, 0x02, 0x3c, 0x68, 0x74, 0x6d, 0x6c]));
        // A PNG signature with no header chunk, and one claiming no pixels.
        Assert.Null(AmazonPhotoImage.Inspect([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 1, 2, 3]));
        Assert.Null(AmazonPhotoImage.Inspect(Png(0, 10)));
    }

    // ── The folder ────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_stored_photo_comes_back_under_its_name_and_under_no_other()
    {
        using var folder = new TempFolder();
        var links = new AmazonPhotoLinks(folder.Path);
        var photo = Jpeg(1600, 1200);

        var stored = await links.SaveAsync(photo);

        Assert.NotNull(stored);
        Assert.Matches("^[0-9a-f]{64}\\.jpg$", stored.Name);
        Assert.Equal(photo, links.Read(stored.Name)!.Value.Bytes);

        // The same shape, one character different.
        var wrong = (stored.Name[0] == '0' ? '1' : '0') + stored.Name[1..];
        Assert.Null(links.Read(wrong));
        // Same token, other extension.
        Assert.Null(links.Read(stored.Name.Replace(".jpg", ".png")));
    }

    [Fact]
    public async Task Two_copies_of_one_photo_get_two_different_names()
    {
        using var folder = new TempFolder();
        var links = new AmazonPhotoLinks(folder.Path);
        var photo = Png(1200, 1200);

        var first = await links.SaveAsync(photo);
        var second = await links.SaveAsync(photo);

        Assert.NotEqual(first!.Name, second!.Name);
    }

    [Theory]
    [InlineData("")]
    [InlineData("photo.jpg")]
    [InlineData("../credentials.json")]
    [InlineData("..\\credentials.json")]
    [InlineData("0000000000000000000000000000000000000000000000000000000000000000")]
    [InlineData("0000000000000000000000000000000000000000000000000000000000000000.gif")]
    [InlineData("0000000000000000000000000000000000000000000000000000000000000000.jpg.tmp")]
    [InlineData("ABCDEF0000000000000000000000000000000000000000000000000000000000.jpg")]
    [InlineData("../amazon-photos/0000000000000000000000000000000000000000000000000000000000000000.jpg")]
    public void A_name_of_any_other_shape_reads_nothing(string name)
    {
        using var folder = new TempFolder();
        var links = new AmazonPhotoLinks(folder.Path);
        Directory.CreateDirectory(links.Folder);
        File.WriteAllBytes(Path.Combine(folder.Path, "credentials.json"), Jpeg(10, 10));
        File.WriteAllBytes(Path.Combine(links.Folder, new string('0', 64) + ".jpg"), Jpeg(10, 10));

        Assert.False(AmazonPhotoLinks.IsName(name));
        Assert.Null(links.Read(name));
    }

    [Fact]
    public async Task Nothing_but_an_image_is_stored()
    {
        using var folder = new TempFolder();
        var links = new AmazonPhotoLinks(folder.Path);

        Assert.Null(await links.SaveAsync(Html));
        Assert.Null(await links.SaveAsync([]));
        Assert.Null(await links.SaveAsync(new byte[AmazonPhotoLinks.MaxBytes + 1]));

        Assert.False(Directory.Exists(links.Folder) && Directory.EnumerateFiles(links.Folder).Any());
    }

    [Fact]
    public void A_file_that_is_not_an_image_is_not_read_even_under_a_valid_name()
    {
        using var folder = new TempFolder();
        var links = new AmazonPhotoLinks(folder.Path);
        Directory.CreateDirectory(links.Folder);

        var planted = new string('a', 64) + ".jpg";
        File.WriteAllBytes(Path.Combine(links.Folder, planted), Html);
        // A real PNG, but under the name of a JPEG: not what would have been stored.
        var mislabelled = new string('b', 64) + ".jpg";
        File.WriteAllBytes(Path.Combine(links.Folder, mislabelled), Png(100, 100));

        Assert.Null(links.Read(planted));
        Assert.Null(links.Read(mislabelled));
    }

    [Fact]
    public async Task A_copy_is_served_for_fourteen_days_and_then_it_is_gone()
    {
        using var folder = new TempFolder();
        var now = new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
        var links = new AmazonPhotoLinks(folder.Path, () => now);

        var stored = await links.SaveAsync(Jpeg(1600, 1600));
        Assert.Equal(now + TimeSpan.FromDays(14), stored!.ExpiresAt);

        now += TimeSpan.FromDays(14) - TimeSpan.FromMinutes(1);
        Assert.NotNull(links.Read(stored.Name));

        now += TimeSpan.FromMinutes(1);
        Assert.Null(links.Read(stored.Name));
        Assert.False(File.Exists(Path.Combine(links.Folder, stored.Name)));
    }

    [Fact]
    public async Task Making_a_new_copy_sweeps_the_expired_ones()
    {
        using var folder = new TempFolder();
        var now = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var links = new AmazonPhotoLinks(folder.Path, () => now);

        var old = await links.SaveAsync(Jpeg(1000, 1000));
        now += TimeSpan.FromDays(10);
        var recent = await links.SaveAsync(Jpeg(1000, 1000));
        now += TimeSpan.FromDays(5);
        var fresh = await links.SaveAsync(Jpeg(1000, 1000));

        var left = Directory.EnumerateFiles(links.Folder).Select(Path.GetFileName).ToList();
        Assert.DoesNotContain(old!.Name, left);
        Assert.Contains(recent!.Name, left);
        Assert.Contains(fresh!.Name, left);
    }

    [Theory]
    [InlineData("https://app.example.com/amazon-photo/0000000000000000000000000000000000000000000000000000000000000000.jpg", true)]
    [InlineData("https://app.example.com/amazon-photo/0000000000000000000000000000000000000000000000000000000000000000.png", true)]
    [InlineData("http://app.example.com/amazon-photo/0000000000000000000000000000000000000000000000000000000000000000.jpg", false)]
    [InlineData("https://app.example.com/amazon-photo/0000000000000000000000000000000000000000000000000000000000000000.jpg?x=1", false)]
    [InlineData("https://app.example.com/amazon-photo/short.jpg", false)]
    [InlineData("https://app.example.com/generated-photos/upload_1.jpg", false)]
    [InlineData("/amazon-photo/0000000000000000000000000000000000000000000000000000000000000000.jpg", false)]
    [InlineData("https://i.ebayimg.com/00/s/MTYwMFgxMjAw/z/abc/$_57.JPG", false)]
    [InlineData("", false)]
    public void Only_an_https_link_to_a_stored_copy_counts_as_one(string url, bool expected) =>
        Assert.Equal(expected, AmazonPhotoLinks.IsPublicLink(url));

    // ── Over HTTP, signed in and not ──────────────────────────────────────────────────────────

    [Fact]
    public async Task The_owner_gets_a_link_and_anybody_can_fetch_the_photo_with_it()
    {
        await using var server = await HostedServer.StartAsync();
        using var owner = await server.SignInAsync(OwnerEmail);
        var photo = Jpeg(1600, 1200);

        var answer = await Link(owner, new { imageBase64 = Convert.ToBase64String(photo) });

        Assert.Equal("ok", answer.GetProperty("status").GetString());
        Assert.Equal(1600, answer.GetProperty("width").GetInt32());
        Assert.Equal(1200, answer.GetProperty("height").GetInt32());
        Assert.Equal(1600, answer.GetProperty("longSide").GetInt32());
        Assert.True(answer.GetProperty("zoomable").GetBoolean());
        Assert.Equal("jpeg", answer.GetProperty("format").GetString());
        Assert.NotEqual("", answer.GetProperty("expiresAt").GetString());

        var url = answer.GetProperty("url").GetString()!;
        Assert.Matches("^" + PublicBase + "/amazon-photo/[0-9a-f]{64}\\.jpg$", url);
        Assert.True(AmazonPhotoLinks.IsPublicLink(url));

        // Nobody signed in, no cookie: this is how Amazon asks.
        using var anybody = server.NewClient();
        var served = await anybody.GetAsync(new Uri(url).AbsolutePath);

        Assert.Equal(HttpStatusCode.OK, served.StatusCode);
        Assert.Equal("image/jpeg", served.Content.Headers.ContentType?.MediaType);
        Assert.Equal("nosniff", served.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal(photo, await served.Content.ReadAsByteArrayAsync());

        using var head = new HttpRequestMessage(HttpMethod.Head, new Uri(url).AbsolutePath);
        Assert.Equal(HttpStatusCode.OK, (await anybody.SendAsync(head)).StatusCode);
    }

    [Fact]
    public async Task A_wrong_token_is_a_404_and_so_is_everything_that_is_not_one_stored_photo()
    {
        await using var server = await HostedServer.StartAsync();
        using var owner = await server.SignInAsync(OwnerEmail);
        var answer = await Link(owner, new { imageBase64 = Convert.ToBase64String(Png(1000, 1000)) });
        var name = AmazonPhotoLinks.NameOf(answer.GetProperty("url").GetString())!;

        // Things that are in the folder but are not stored photos.
        File.WriteAllBytes(Path.Combine(server.Links.Folder, new string('c', 64) + ".jpg"), Html);
        File.WriteAllText(Path.Combine(server.Links.Folder, "notes.txt"), "not for anybody");

        using var anybody = server.NewClient();
        var wrong = (name[0] == '0' ? '1' : '0') + name[1..];

        foreach (var path in new[]
        {
            $"/amazon-photo/{wrong}",                       // right shape, wrong token
            $"/amazon-photo/{new string('c', 64)}.jpg",     // valid name, HTML inside
            "/amazon-photo/notes.txt",                      // a file that is really there
            $"/amazon-photo/{name[..^4]}",                  // the token without its extension
            $"/amazon-photo/{name}.tmp",
            "/amazon-photo/",                               // no listing
            "/amazon-photo",
            "/amazon-photo/..%2Fcredentials.json",
        })
        {
            var response = await anybody.GetAsync(path);
            Assert.True(response.StatusCode == HttpStatusCode.NotFound, $"{path} answered {(int)response.StatusCode}");
            var body = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain(name[..16], body, StringComparison.Ordinal);
            Assert.DoesNotContain("<script>", body, StringComparison.Ordinal);
        }

        // And the real one is still there.
        Assert.Equal(HttpStatusCode.OK, (await anybody.GetAsync($"/amazon-photo/{name}")).StatusCode);
    }

    [Fact]
    public async Task What_is_served_is_always_an_image_whatever_was_sent()
    {
        await using var server = await HostedServer.StartAsync();
        using var owner = await server.SignInAsync(OwnerEmail);

        foreach (var notAPhoto in new[] { Html, "GIF89a not accepted"u8.ToArray(), "%PDF-1.7"u8.ToArray() })
        {
            var refused = await Link(owner, new { imageBase64 = Convert.ToBase64String(notAPhoto) });
            Assert.Equal("not_image", refused.GetProperty("status").GetString());
            Assert.Equal("", refused.GetProperty("url").GetString());
        }
        Assert.Equal("bad_request", (await Link(owner, new { imageBase64 = "***not base64***" })).GetProperty("status").GetString());
        Assert.Equal("bad_request", (await Link(owner, new { })).GetProperty("status").GetString());

        Assert.False(Directory.Exists(server.Links.Folder) && Directory.EnumerateFiles(server.Links.Folder).Any());

        // A PNG is served as a PNG.
        var png = await Link(owner, new { imageBase64 = Convert.ToBase64String(Png(800, 600)) });
        Assert.False(png.GetProperty("zoomable").GetBoolean());
        using var anybody = server.NewClient();
        var served = await anybody.GetAsync(new Uri(png.GetProperty("url").GetString()!).AbsolutePath);
        Assert.Equal("image/png", served.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Somebody_who_is_not_the_owner_cannot_make_a_link()
    {
        await using var server = await HostedServer.StartAsync();
        using var stranger = await server.SignInAsync(OtherEmail);

        var answer = await Link(stranger, new { imageBase64 = Convert.ToBase64String(Jpeg(1600, 1200)) });

        Assert.Equal("not_your_amazon_account", answer.GetProperty("state").GetString());
        Assert.Equal("not_owner", answer.GetProperty("code").GetString());
        Assert.False(answer.TryGetProperty("url", out _));
        Assert.False(Directory.Exists(server.Links.Folder) && Directory.EnumerateFiles(server.Links.Folder).Any());
        Assert.Empty(server.Web.Requests);

        // Nor somebody who is not signed in at all.
        using var nobody = server.NewClient();
        var response = await nobody.PostAsJsonAsync(AmazonPhotoLinkEndpoints.LinkPath, new { imageBase64 = Convert.ToBase64String(Jpeg(10, 10)) });
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.False(Directory.Exists(server.Links.Folder) && Directory.EnumerateFiles(server.Links.Folder).Any());
    }

    [Fact]
    public async Task A_photo_the_engine_already_holds_is_copied_from_its_own_folder()
    {
        await using var server = await HostedServer.StartAsync();
        using var owner = await server.SignInAsync(OwnerEmail);
        var photo = Png(1000, 1000);
        Directory.CreateDirectory(Path.Combine(server.Root, "generated-photos"));
        File.WriteAllBytes(Path.Combine(server.Root, "generated-photos", "rembg_abc.png"), photo);
        File.WriteAllBytes(Path.Combine(server.Root, "secret.png"), Png(5, 5));

        var relative = await Link(owner, new { sourceUrl = "/generated-photos/rembg_abc.png" });
        Assert.Equal("ok", relative.GetProperty("status").GetString());
        Assert.Equal(photo, server.Links.Read(AmazonPhotoLinks.NameOf(relative.GetProperty("url").GetString()))!.Value.Bytes);

        // The same photo spelled with this engine's own address.
        var absolute = await Link(owner, new { sourceUrl = $"http://127.0.0.1:{new Uri(server.Address).Port}/generated-photos/rembg_abc.png" });
        Assert.Equal("ok", absolute.GetProperty("status").GetString());

        // A link this engine already made is answered as it is, not copied again.
        var before = Directory.EnumerateFiles(server.Links.Folder).Count();
        var again = await Link(owner, new { sourceUrl = relative.GetProperty("url").GetString() });
        Assert.Equal(relative.GetProperty("url").GetString(), again.GetProperty("url").GetString());
        Assert.Equal(before, Directory.EnumerateFiles(server.Links.Folder).Count());

        Assert.Equal("source_unavailable", (await Link(owner, new { sourceUrl = "/generated-photos/missing.png" })).GetProperty("status").GetString());
        foreach (var outside in new[] { "/generated-photos/../secret.png", "/generated-photos/..%2Fsecret.png", "/secret.png", "/api/auth/me" })
            Assert.Equal("unsupported_source", (await Link(owner, new { sourceUrl = outside })).GetProperty("status").GetString());

        Assert.Empty(server.Web.Requests);
    }

    [Fact]
    public async Task Only_an_ebay_picture_is_fetched_from_anywhere_else_and_at_its_largest_size()
    {
        await using var server = await HostedServer.StartAsync();
        using var owner = await server.SignInAsync(OwnerEmail);
        var large = Jpeg(1600, 1200);
        server.Web.Answers["https://i.ebayimg.com/00/s/MTYwMFgxMjAw/z/abc/$_57.JPG?set_id=8800005007"] = large;
        server.Web.Answers["https://i.ebayimg.com/00/s/MTYwMFgxMjAw/z/abc/$_1.JPG?set_id=8800005007"] = Jpeg(400, 300);

        var answer = await Link(owner, new { sourceUrl = "https://i.ebayimg.com/00/s/MTYwMFgxMjAw/z/abc/$_1.JPG?set_id=8800005007" });

        Assert.Equal("ok", answer.GetProperty("status").GetString());
        Assert.Equal(1600, answer.GetProperty("longSide").GetInt32());
        Assert.Equal(large, server.Links.Read(AmazonPhotoLinks.NameOf(answer.GetProperty("url").GetString()))!.Value.Bytes);

        // When the larger one is not there, the link as given is used.
        server.Web.Requests.Clear();
        server.Web.Answers["https://i.ebayimg.com/images/g/xyz/s-l500.jpg"] = Jpeg(500, 500);
        var small = await Link(owner, new { sourceUrl = "https://i.ebayimg.com/images/g/xyz/s-l500.jpg" });
        Assert.Equal(500, small.GetProperty("longSide").GetInt32());
        Assert.False(small.GetProperty("zoomable").GetBoolean());

        // Not a picture, or not there.
        server.Web.Answers["https://i.ebayimg.com/images/g/bad/s-l500.jpg"] = Html;
        Assert.Equal("not_image", (await Link(owner, new { sourceUrl = "https://i.ebayimg.com/images/g/bad/s-l500.jpg" })).GetProperty("status").GetString());
        Assert.Equal("source_unavailable", (await Link(owner, new { sourceUrl = "https://i.ebayimg.com/images/g/gone/s-l500.jpg" })).GetProperty("status").GetString());

        // Nothing else on the internet is fetched at all.
        server.Web.Requests.Clear();
        foreach (var elsewhere in new[]
        {
            "https://example.com/photo.jpg", "http://i.ebayimg.com/images/g/xyz/s-l500.jpg",
            "https://ebayimg.com.evil.example/x.jpg", "https://169.254.169.254/latest/meta-data", "file:///etc/passwd",
            "//i.ebayimg.com/images/g/xyz/s-l500.jpg",
        })
            Assert.Equal("unsupported_source", (await Link(owner, new { sourceUrl = elsewhere })).GetProperty("status").GetString());
        Assert.Empty(server.Web.Requests);
    }

    [Fact]
    public async Task With_no_public_https_address_no_link_is_made()
    {
        await using var server = await HostedServer.StartAsync(publicBase: null);
        using var owner = await server.SignInAsync(OwnerEmail);

        var answer = await Link(owner, new { imageBase64 = Convert.ToBase64String(Jpeg(1600, 1200)) });

        Assert.Equal("not_public", answer.GetProperty("status").GetString());
        Assert.Equal("", answer.GetProperty("url").GetString());
        Assert.False(Directory.Exists(server.Links.Folder) && Directory.EnumerateFiles(server.Links.Folder).Any());
    }

    // ── Into the product submission ───────────────────────────────────────────────────────────

    private static string LinkTo(char fill, string extension = "jpg") =>
        $"{PublicBase}/amazon-photo/{new string(fill, 64)}.{extension}";

    private static AmazonProductTypeDefinition WithPhotoSlots(int others, bool required = true)
    {
        static AmazonAttribute Locator(string name, string title, bool required) => new()
        {
            Name = name, Title = title, Required = required,
            RawType = "array", Type = "object", Selectors = ["marketplace_id"],
            Children = [new AmazonAttribute { Name = "media_location", Title = "Location", Type = "string", Required = true }],
        };

        var definition = AmazonListingFillFixtures.SpeakerDefinition();
        definition.Attributes.Add(Locator("main_product_image_locator", "Main Image", required));
        for (var i = 1; i <= others; i++)
            definition.Attributes.Add(Locator($"other_product_image_locator_{i}", $"Other Image {i}", false));
        return definition;
    }

    private static AmazonListingFill Fill(AmazonProductSubmitRequest request, AmazonProductTypeDefinition definition)
    {
        var prepared = AmazonProductForm.Prepare(request);
        return AmazonListingMapper.Map(prepared, definition, Marketplace, sellerAnswers: prepared.SellerAttributes);
    }

    private static AmazonProductSubmitRequest Request(params string[] photos)
    {
        var draft = JsonSerializer.Deserialize<AmazonFillRequest>(
            JsonSerializer.Serialize(AmazonListingFillFixtures.RealDraft()))!;
        draft.ImageUrls = [.. photos];
        return new AmazonProductSubmitRequest { Draft = draft, Sku = "ING-PHOTO-001", Quantity = 1 };
    }

    [Fact]
    public void The_photos_go_into_the_submission_in_the_sellers_order_main_image_first()
    {
        var request = Request(LinkTo('b'), LinkTo('a', "png"), LinkTo('c'));
        var fill = Fill(request, WithPhotoSlots(others: 8));

        string? At(string name) => fill.Payload[name]?[0]?["media_location"]?.GetValue<string>();
        Assert.Equal(LinkTo('b'), At("main_product_image_locator"));
        Assert.Equal(LinkTo('a', "png"), At("other_product_image_locator_1"));
        Assert.Equal(LinkTo('c'), At("other_product_image_locator_2"));
        Assert.False(fill.Payload.ContainsKey("other_product_image_locator_3"));
        Assert.Equal(Marketplace, fill.Payload["main_product_image_locator"]![0]!["marketplace_id"]!.GetValue<string>());

        // And they are in the body that is PUT to Amazon.
        var body = AmazonOfferPayload.BuildProduct(fill, request, Marketplace);
        var attributes = body["attributes"]!;
        Assert.Equal(LinkTo('b'), attributes["main_product_image_locator"]![0]!["media_location"]!.GetValue<string>());
        Assert.Equal(LinkTo('a', "png"), attributes["other_product_image_locator_1"]![0]!["media_location"]!.GetValue<string>());
        Assert.Equal(LinkTo('c'), attributes["other_product_image_locator_2"]![0]!["media_location"]!.GetValue<string>());
    }

    [Fact]
    public void A_photo_Amazon_could_not_fetch_is_left_out_rather_than_sent()
    {
        var request = Request(
            "/generated-photos/upload_1.jpg",                           // behind the sign-in
            "https://i.ebayimg.com/00/s/MTYwMFgxMjAw/z/abc/$_57.JPG",   // eBay's, not this engine's
            LinkTo('d'),
            "http://engine.example.test/amazon-photo/" + new string('e', 64) + ".jpg",   // not https
            LinkTo('d'),                                                // the same photo twice
            LinkTo('f'));

        var fill = Fill(request, WithPhotoSlots(others: 8));

        Assert.Equal([LinkTo('d'), LinkTo('f')], request.Draft.ImageUrls);
        Assert.Equal(LinkTo('d'), fill.Payload["main_product_image_locator"]![0]!["media_location"]!.GetValue<string>());
        Assert.Equal(LinkTo('f'), fill.Payload["other_product_image_locator_1"]![0]!["media_location"]!.GetValue<string>());
        Assert.False(fill.Payload.ContainsKey("other_product_image_locator_2"));
        Assert.DoesNotContain("ebayimg", fill.Payload.ToJsonString(), StringComparison.Ordinal);
        Assert.DoesNotContain("generated-photos", fill.Payload.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public void No_more_than_the_main_image_and_eight_others_are_sent()
    {
        var request = Request([.. "0123456789ab".Select(c => LinkTo(c))]);

        var fill = Fill(request, WithPhotoSlots(others: 8));

        Assert.Equal(9, request.Draft.ImageUrls.Count);
        Assert.Equal(LinkTo('0'), fill.Payload["main_product_image_locator"]![0]!["media_location"]!.GetValue<string>());
        Assert.Equal(LinkTo('8'), fill.Payload["other_product_image_locator_8"]![0]!["media_location"]!.GetValue<string>());
    }

    [Fact]
    public void A_main_photo_Amazon_requires_and_the_seller_has_not_given_stops_the_submission()
    {
        var none = Fill(Request(), WithPhotoSlots(others: 2));
        var main = none.Attributes.Single(a => a.Name == "main_product_image_locator");
        Assert.Equal(AmazonFillState.MissingRequired, main.State);
        Assert.True(main.IsBlocking);
        Assert.False(none.CanSubmit);
        Assert.False(none.Payload.ContainsKey("main_product_image_locator"));

        // Only an unusable one was named: the same answer, and nothing stands in for it.
        var unusable = Fill(Request("/generated-photos/upload_1.jpg"), WithPhotoSlots(others: 2));
        Assert.True(unusable.Attributes.Single(a => a.Name == "main_product_image_locator").IsBlocking);

        // Where Amazon does not require one, its absence does not block.
        var optional = Fill(Request(), WithPhotoSlots(others: 2, required: false));
        Assert.False(optional.Attributes.Single(a => a.Name == "main_product_image_locator").IsBlocking);
    }

    [Fact]
    public void The_form_says_how_many_photos_go_and_how_many_were_left_out()
    {
        JsonElement Photos(AmazonProductSubmitRequest request, int slots, bool required = true)
        {
            var offered = request.Draft.ImageUrls.Count;
            var json = JsonSerializer.Serialize(AmazonProductForm.Describe(Fill(request, WithPhotoSlots(slots, required)), offered));
            return JsonDocument.Parse(json).RootElement.GetProperty("photos").Clone();
        }

        var three = Photos(Request(LinkTo('b'), LinkTo('a'), "https://i.ebayimg.com/x/$_57.JPG"), slots: 8);
        Assert.True(three.GetProperty("required").GetBoolean());
        Assert.True(three.GetProperty("sent").GetBoolean());
        Assert.Equal(2, three.GetProperty("count").GetInt32());
        Assert.Equal(1, three.GetProperty("leftOut").GetInt32());
        Assert.Equal([LinkTo('b'), LinkTo('a')], three.GetProperty("urls").EnumerateArray().Select(u => u.GetString()));
        Assert.StartsWith("2 photos go with this product. The first is the main image.", three.GetProperty("note").GetString());
        Assert.Contains("1 more was left out", three.GetProperty("note").GetString());

        // A product type with fewer slots than photos: the extras are counted as left out.
        var crowded = Photos(Request(LinkTo('1'), LinkTo('2'), LinkTo('3')), slots: 1);
        Assert.Equal(2, crowded.GetProperty("count").GetInt32());
        Assert.Equal(1, crowded.GetProperty("leftOut").GetInt32());

        var none = Photos(Request(), slots: 8);
        Assert.False(none.GetProperty("sent").GetBoolean());
        Assert.Equal(0, none.GetProperty("count").GetInt32());
        Assert.Equal("Amazon asks for a main photo on this product type, and none is going with it yet.", none.GetProperty("note").GetString());

        Assert.Equal("No photo is going with this product.", Photos(Request(), slots: 8, required: false).GetProperty("note").GetString());
        Assert.Equal("1 photo goes with this product. It is the main image.", Photos(Request(LinkTo('9')), slots: 8).GetProperty("note").GetString());
    }

    // ── Plumbing ──────────────────────────────────────────────────────────────────────────────

    private static async Task<JsonElement> Link(HttpClient client, object body)
    {
        var response = await client.PostAsJsonAsync(AmazonPhotoLinkEndpoints.LinkPath, body);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private sealed class TempFolder : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ing-amazon-photos", Guid.NewGuid().ToString("N"));
        public TempFolder() => Directory.CreateDirectory(Path);
        public void Dispose() { try { Directory.Delete(Path, recursive: true); } catch { /* a temp folder */ } }
    }

    /// <summary>The rest of the internet: answers only the URLs it was given, and remembers what was asked.</summary>
    private sealed class StubWeb : HttpMessageHandler
    {
        public Dictionary<string, byte[]> Answers { get; } = [];
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            Requests.Add(url);
            var response = Answers.TryGetValue(url, out var bytes)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) }
                : new HttpResponseMessage(HttpStatusCode.NotFound);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private sealed class StubFactory(StubWeb handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class HostedServer(WebApplication app, string root, StubWeb web) : IAsyncDisposable
    {
        private readonly List<HttpClient> _clients = [];

        public StubWeb Web => web;
        public string Root => root;
        public string Address => app.Urls.First();
        public AmazonPhotoLinks Links => app.Services.GetRequiredService<AmazonPhotoLinks>();

        public static async Task<HostedServer> StartAsync(string? publicBase = PublicBase)
        {
            var root = Path.Combine(Path.GetTempPath(), "ing-amazon-photo-links", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);

            var settings = new Dictionary<string, string?>
            {
                [CredentialCipher.KeySetting]      = "a-test-only-encryption-key-of-sufficient-length",
                [AmazonAccessOptions.OwnerSetting] = "1",
            };
            if (publicBase is not null) settings[AmazonPhotoLinkEndpoints.PublicBaseSetting] = publicBase;

            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                ContentRootPath = root,
                EnvironmentName = "Production",
            });
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Configuration.AddInMemoryCollection(settings);

            PerUserData.AddUserScope(builder, hosted: true);
            HostedAuth.AddAccounts(builder, hosted: true, secureCookie: false);
            builder.Services.AddSingleton<ListingDatabase>();
            builder.Services.AddSingleton<ActionLog>();
            PerUserCredentials.AddCredentials(builder, "unused.json", hosted: true);

            var web = new StubWeb();
            builder.Services.AddSingleton<IHttpClientFactory>(new StubFactory(web));
            AmazonAccess.AddAmazon(builder, hosted: true);
            builder.Services.AddSingleton(new AmazonPhotoLinks(root));

            var app = builder.Build();
            HostedAuth.UseSignedInUser(app, hosted: true);
            HostedAuth.RequireSignIn(app, hosted: true);
            HostedAuth.MapAccountEndpoints(app, hosted: true);
            AmazonPhotoLinkEndpoints.Map(app);
            await app.StartAsync();

            var users = app.Services.GetRequiredService<UserStore>();
            Assert.True(users.Create(OwnerEmail, Password, "Owner").Succeeded);
            Assert.True(users.Create(OtherEmail, Password, "Stranger").Succeeded);
            Assert.Equal(1, users.FindByEmail(OwnerEmail)!.Id);

            return new HostedServer(app, root, web);
        }

        public async Task<HttpClient> SignInAsync(string email)
        {
            var client = NewClient();
            var response = await client.PostAsJsonAsync(HostedAuth.SignInApi, new { email, password = Password });
            response.EnsureSuccessStatusCode();
            return client;
        }

        public HttpClient NewClient()
        {
            var jar = new CookieContainer();
            var client = new HttpClient(new CsrfClientHandler(jar, new HttpClientHandler
            {
                UseCookies = true, CookieContainer = jar, AllowAutoRedirect = false,
            }))
            {
                BaseAddress = new Uri(app.Urls.First()),
            };
            _clients.Add(client);
            return client;
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var client in _clients) client.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, recursive: true); } catch { /* a temp folder, not the point */ }
        }
    }
}
