using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace ING_eBay_AutoLister.Services;

// ── Photos Amazon can fetch ───────────────────────────────────────────────────────────────────
//
// Amazon takes a product photo as a URL (main_product_image_locator, other_product_image_locator_N)
// and downloads it itself, with no session. Every other photo this app holds is behind the sign-in
// (/generated-photos, /photos, the capture inbox), and eBay's picture URLs belong to eBay.
//
// So a photo that is going to Amazon gets a copy here under a name nobody can guess:
//
//     GET /amazon-photo/<64 hex characters>.<jpg|png>
//
// The name is the whole credential, which is why the rules below are narrow:
//   · the name is 32 random bytes; anything that is not exactly that shape is a 404;
//   · only a JPEG or PNG whose header parses is ever stored, and the file is parsed AGAIN before it
//     is served, so a file that got into the folder some other way is a 404 too;
//   · a copy is gone 14 days after it was made (Amazon has fetched it long before then);
//   · there is no route that lists the folder.
//
// Making a link is the owner's alone (AmazonOwnerOnly). Reading one is public by design.

/// <summary>What a photo's own header says it is.</summary>
public sealed record AmazonPhotoInfo(string Format, int Width, int Height)
{
    public string Extension   => Format == "png" ? "png" : "jpg";
    public string ContentType => Format == "png" ? "image/png" : "image/jpeg";
    public int LongSide       => Math.Max(Width, Height);
}

/// <summary>Reads a JPEG or PNG header. Nothing else is an image here.</summary>
public static class AmazonPhotoImage
{
    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a];

    /// <summary>The format and pixel size, or null when the bytes are not a JPEG or PNG this can read.</summary>
    public static AmazonPhotoInfo? Inspect(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 24 && bytes.StartsWith(PngSignature) && bytes.Slice(12, 4).SequenceEqual("IHDR"u8))
        {
            var width  = BinaryPrimitives.ReadUInt32BigEndian(bytes[16..]);
            var height = BinaryPrimitives.ReadUInt32BigEndian(bytes[20..]);
            return Sized("png", width, height);
        }

        if (bytes.Length >= 4 && bytes[0] == 0xff && bytes[1] == 0xd8 && bytes[2] == 0xff)
            return Jpeg(bytes);

        return null;
    }

    /// <summary>Walks the JPEG segments to the frame header, which is where the size is written.</summary>
    private static AmazonPhotoInfo? Jpeg(ReadOnlySpan<byte> bytes)
    {
        var i = 2;
        while (i + 4 <= bytes.Length)
        {
            if (bytes[i] != 0xff) return null;
            var marker = bytes[i + 1];

            if (marker == 0xff) { i++; continue; }                                    // padding
            if (marker is 0xd8 or 0x01 or (>= 0xd0 and <= 0xd7)) { i += 2; continue; } // no length
            if (marker is 0xd9 or 0xda) return null;                                  // picture data before a frame header

            var length = BinaryPrimitives.ReadUInt16BigEndian(bytes[(i + 2)..]);
            if (length < 2) return null;

            if (marker is >= 0xc0 and <= 0xcf and not (0xc4 or 0xc8 or 0xcc))
            {
                if (i + 9 > bytes.Length) return null;
                var height = BinaryPrimitives.ReadUInt16BigEndian(bytes[(i + 5)..]);
                var width  = BinaryPrimitives.ReadUInt16BigEndian(bytes[(i + 7)..]);
                return Sized("jpeg", width, height);
            }

            i += 2 + length;
        }
        return null;
    }

    private static AmazonPhotoInfo? Sized(string format, uint width, uint height) =>
        width is > 0 and <= 30000 && height is > 0 and <= 30000 ? new(format, (int)width, (int)height) : null;
}

/// <summary>One stored copy: its name, what it is, and when it stops being served.</summary>
public sealed record AmazonStoredPhoto(string Name, AmazonPhotoInfo Info, long Bytes, DateTimeOffset ExpiresAt);

/// <summary>The folder of public copies. See the note at the top of this file.</summary>
public sealed partial class AmazonPhotoLinks(string dataRoot, Func<DateTimeOffset>? clock = null)
{
    /// <summary>Where a copy is served from. Public, no sign-in.</summary>
    public const string PublicPrefix = "/amazon-photo";

    /// <summary>How long a copy is served.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(14);

    /// <summary>Largest photo stored.</summary>
    public const int MaxBytes = 10 * 1024 * 1024;

    /// <summary>The main photo plus Amazon's eight other slots.</summary>
    public const int MaxPhotos = 9;

    /// <summary>Longest side, in pixels, from which Amazon turns on zoom for a photo.</summary>
    public const int ZoomEdge = 1000;

    private readonly Func<DateTimeOffset> _now = clock ?? (() => DateTimeOffset.UtcNow);

    public string Folder { get; } = Path.Combine(dataRoot, "amazon-photos");

    [GeneratedRegex(@"^[0-9a-f]{64}\.(jpg|png)$", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();

    /// <summary>True for exactly the names this class hands out.</summary>
    public static bool IsName(string? name) => name is not null && NamePattern().IsMatch(name);

    /// <summary>The stored name inside a public link, or null when the URL is not one.</summary>
    /// <remarks>
    /// https only, no query, and the path is exactly the public route. This is the test a photo has
    /// to pass before it goes into a product submission: anything else is a URL Amazon could not
    /// fetch (a signed-in path, a relative path) or one this app did not make.
    /// </remarks>
    public static string? NameOf(string? url)
    {
        if (!Uri.TryCreate((url ?? "").Trim(), UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme != Uri.UriSchemeHttps || uri.Query.Length > 0 || uri.Fragment.Length > 0) return null;

        var path = uri.AbsolutePath;
        if (!path.StartsWith(PublicPrefix + "/", StringComparison.Ordinal)) return null;

        var name = path[(PublicPrefix.Length + 1)..];
        return IsName(name) ? name : null;
    }

    public static bool IsPublicLink(string? url) => NameOf(url) is not null;

    /// <summary>
    /// Stores a copy and returns it, or null when the bytes are not a JPEG or PNG (or are too large).
    /// </summary>
    public async Task<AmazonStoredPhoto?> SaveAsync(byte[] bytes, CancellationToken cancellationToken = default)
    {
        if (bytes.Length == 0 || bytes.Length > MaxBytes) return null;
        if (AmazonPhotoImage.Inspect(bytes) is not { } info) return null;

        Directory.CreateDirectory(Folder);
        Sweep();

        var name = $"{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32))}.{info.Extension}";
        var path = Path.Combine(Folder, name);
        var temp = path + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temp, bytes, cancellationToken);
            File.Move(temp, path);
        }
        finally { File.Delete(temp); }

        var made = _now();
        File.SetLastWriteTimeUtc(path, made.UtcDateTime);
        return new(name, info, bytes.Length, made + Lifetime);
    }

    /// <summary>
    /// The bytes behind a name, or null: a wrong name, no such copy, an expired one, or a file that
    /// is not an image.
    /// </summary>
    public (AmazonStoredPhoto Photo, byte[] Bytes)? Read(string? name)
    {
        if (!IsName(name)) return null;

        var path = Path.Combine(Folder, name!);
        try
        {
            if (!File.Exists(path)) return null;

            var expires = new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero) + Lifetime;
            if (expires <= _now())
            {
                File.Delete(path);
                return null;
            }

            var bytes = File.ReadAllBytes(path);
            if (bytes.Length > MaxBytes || AmazonPhotoImage.Inspect(bytes) is not { } info) return null;
            // The name says what it will be served as; a PNG under a .jpg name is not what was stored.
            if (!name!.EndsWith("." + info.Extension, StringComparison.Ordinal)) return null;

            return (new(name, info, bytes.Length, expires), bytes);
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    /// <summary>Deletes every copy past its lifetime. Returns how many went.</summary>
    public int Sweep()
    {
        if (!Directory.Exists(Folder)) return 0;

        var cutoff = _now() - Lifetime;
        var removed = 0;
        foreach (var file in new DirectoryInfo(Folder).EnumerateFiles())
        {
            try
            {
                if (new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero) > cutoff) continue;
                file.Delete();
                removed++;
            }
            catch (IOException) { /* in use: the next sweep takes it */ }
            catch (UnauthorizedAccessException) { }
        }
        return removed;
    }
}

/// <summary>What <c>POST /api/amazon/photos</c> takes: the photo itself, or where this app already has it.</summary>
public sealed class AmazonPhotoLinkRequest
{
    /// <summary>The photo as base64. Used when given.</summary>
    public string? ImageBase64 { get; set; }

    /// <summary>
    /// A photo the draft already points at: one of this engine's own photo paths, or an eBay picture
    /// URL. Nothing else is fetched.
    /// </summary>
    public string? SourceUrl { get; set; }
}

/// <summary>
/// <c>POST /api/amazon/photos</c> (owner only: makes a public copy) and
/// <c>GET /amazon-photo/{name}</c> (public: serves one).
/// </summary>
public static partial class AmazonPhotoLinkEndpoints
{
    public const string LinkPath = "/api/amazon/photos";

    /// <summary>
    /// Optional. The https origin to build links on when the request's own is not the public one.
    /// Unset, the origin of the request is used.
    /// </summary>
    public const string PublicBaseSetting = "Amazon:PhotoPublicBase";

    /// <summary>The named client eBay pictures are fetched with.</summary>
    public const string SourceClient = "amazon-photo-source";

    private const string Generated = "/generated-photos/";

    public static void Map(WebApplication app)
    {
        app.MapPost(LinkPath, async (
            AmazonPhotoLinkRequest request, HttpContext context, AmazonPhotoLinks links,
            IWebHostEnvironment environment, IConfiguration configuration, IHttpClientFactory http,
            CancellationToken cancellationToken) =>
        {
            if (PublicBase(context, configuration) is not { } origin)
                return Results.Ok(Problem("not_public",
                    "This engine is not on a public https address, so Amazon could not fetch a photo from it."));

            // A copy this app already made is answered as it is, not copied again.
            if (AmazonPhotoLinks.NameOf(request.SourceUrl) is { } known)
                return links.Read(known) is { } existing
                    ? Results.Ok(Describe(existing.Photo, origin))
                    : Results.Ok(Problem("source_unavailable", "That photo link has expired. Add the photo again."));

            byte[]? bytes;
            if (!string.IsNullOrWhiteSpace(request.ImageBase64))
            {
                if (request.ImageBase64.Length > (AmazonPhotoLinks.MaxBytes + 2) / 3 * 4)
                    return Results.Ok(TooLarge());
                try { bytes = Convert.FromBase64String(request.ImageBase64); }
                catch (FormatException) { return Results.Ok(Problem("bad_request", "The photo data could not be read.")); }
            }
            else if (!string.IsNullOrWhiteSpace(request.SourceUrl))
            {
                var source = await ReadSourceAsync(request.SourceUrl.Trim(), context, environment, http, cancellationToken);
                if (source.Problem is { } problem) return Results.Ok(problem);
                bytes = source.Bytes;
            }
            else
                return Results.Ok(Problem("bad_request", "No photo was given."));

            if (bytes is null || bytes.Length == 0)
                return Results.Ok(Problem("source_unavailable", "The photo could not be read. Add it again."));
            if (bytes.Length > AmazonPhotoLinks.MaxBytes) return Results.Ok(TooLarge());

            var stored = await links.SaveAsync(bytes, cancellationToken);
            return stored is null
                ? Results.Ok(Problem("not_image", "Amazon takes JPEG or PNG photos, and this is neither."))
                : Results.Ok(Describe(stored, origin));
        }).AmazonOwnerOnly();

        // Public on purpose: Amazon fetches this with no session. The name is the credential.
        // The name is optional in the route only so the bare folder path is a 404 from here too,
        // instead of falling through to the sign-in redirect. There is nothing that lists the folder.
        app.MapMethods(AmazonPhotoLinks.PublicPrefix + "/{name?}", ["GET", "HEAD"],
            (string? name, HttpContext context, AmazonPhotoLinks links) =>
        {
            if (links.Read(name) is not { } found) return Results.NotFound();

            context.Response.Headers.CacheControl = "public, max-age=86400";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            return Results.File(found.Bytes, found.Photo.Info.ContentType);
        }).AllowAnonymous();
    }

    // ── The answer ────────────────────────────────────────────────────────────

    public static object Describe(AmazonStoredPhoto photo, string origin) => new
    {
        status    = "ok",
        message   = "",
        url       = $"{origin}{AmazonPhotoLinks.PublicPrefix}/{photo.Name}",
        width     = photo.Info.Width,
        height    = photo.Info.Height,
        longSide  = photo.Info.LongSide,
        // Amazon's zoom needs 1000 px on the longest side. Reported, never corrected: a small photo
        // is not enlarged here to pass the number.
        zoomable  = photo.Info.LongSide >= AmazonPhotoLinks.ZoomEdge,
        format    = photo.Info.Format,
        bytes     = photo.Bytes,
        expiresAt = photo.ExpiresAt.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
    };

    private static object Problem(string status, string message) => new
    {
        status, message, url = "", width = 0, height = 0, longSide = 0, zoomable = false,
        format = "", bytes = 0, expiresAt = "",
    };

    private static object TooLarge() =>
        Problem("too_large", "This photo is larger than 10 MB, which is the most this engine keeps for Amazon.");

    /// <summary>The https origin a link is built on, or null when there is none Amazon could reach.</summary>
    public static string? PublicBase(HttpContext context, IConfiguration configuration)
    {
        var configured = (configuration[PublicBaseSetting] ?? "").Trim().TrimEnd('/');
        if (configured.Length > 0)
            return Uri.TryCreate(configured, UriKind.Absolute, out var set) && set.Scheme == Uri.UriSchemeHttps
                ? configured : null;

        var request = context.Request;
        if (!request.IsHttps || !request.Host.HasValue) return null;

        var host = request.Host.Host;
        if (host is "localhost" || System.Net.IPAddress.TryParse(host.Trim('[', ']'), out _)) return null;

        return $"https://{request.Host.Value}";
    }

    // ── Where the photo is ────────────────────────────────────────────────────

    private readonly record struct Source(byte[]? Bytes, object? Problem);

    [GeneratedRegex(@"\$_\d+\.(?:JPG|JPEG|PNG)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EbaySizeCode();

    /// <summary>True for eBay's picture hosts and nothing else.</summary>
    public static bool IsEbayPicture(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps &&
        (uri.Host.Equals("ebayimg.com", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.EndsWith(".ebayimg.com", StringComparison.OrdinalIgnoreCase));

    private static async Task<Source> ReadSourceAsync(
        string sourceUrl, HttpContext context, IWebHostEnvironment environment,
        IHttpClientFactory http, CancellationToken cancellationToken)
    {
        // This engine's own photo paths, relative or spelled out with this engine's host.
        string? local = null;
        Uri? remote = null;
        if (sourceUrl.StartsWith('/') && !sourceUrl.StartsWith("//", StringComparison.Ordinal))
            local = sourceUrl;
        else if (Uri.TryCreate(sourceUrl, UriKind.Absolute, out var parsed))
        {
            if (string.Equals(parsed.Host, context.Request.Host.Host, StringComparison.OrdinalIgnoreCase))
                local = parsed.AbsolutePath;
            else
                remote = parsed;
        }

        if (local is not null)
        {
            var path = Uri.UnescapeDataString(local.Split('?', '#')[0]);

            if (path.StartsWith(Generated, StringComparison.Ordinal))
            {
                var file = path[Generated.Length..];
                if (file.Length == 0 || file != Path.GetFileName(file) || file.Contains("..", StringComparison.Ordinal))
                    return new(null, Unsupported());
                return ReadFile(Path.Combine(environment.ContentRootPath, "generated-photos", file));
            }

            if (path.StartsWith(SnapWorthCaptures.Route + "/", StringComparison.Ordinal) &&
                context.RequestServices.GetService<SnapWorthCaptures>() is { } captures &&
                HostedAuth.CurrentUserId(context) is long userId)
            {
                await using var stream = captures.Open(userId, path[(SnapWorthCaptures.Route.Length + 1)..]);
                if (stream is null) return new(null, Gone());
                if (stream.Length > AmazonPhotoLinks.MaxBytes) return new(null, TooLarge());
                var buffer = new byte[stream.Length];
                await stream.ReadExactlyAsync(buffer, cancellationToken);
                return new(buffer, null);
            }

            return new(null, Unsupported());
        }

        if (remote is null || !IsEbayPicture(remote)) return new(null, Unsupported());

        // eBay serves one picture at several sizes by a code in the file name; $_57 is its largest
        // (1600 px). Asked for first, so a thumbnail-sized link does not become the Amazon photo.
        var largest = EbaySizeCode().Replace(remote.AbsoluteUri, "$$_57.JPG", 1);
        if (!string.Equals(largest, remote.AbsoluteUri, StringComparison.Ordinal) &&
            await FetchAsync(new Uri(largest), http, cancellationToken) is { Length: > 0 } big &&
            AmazonPhotoImage.Inspect(big) is not null)
            return new(big, null);

        var bytes = await FetchAsync(remote, http, cancellationToken);
        return bytes is null ? new(null, Gone()) : new(bytes, null);
    }

    private static Source ReadFile(string path)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists) return new(null, Gone());
            if (file.Length > AmazonPhotoLinks.MaxBytes) return new(null, TooLarge());
            return new(File.ReadAllBytes(path), null);
        }
        catch (IOException) { return new(null, Gone()); }
        catch (UnauthorizedAccessException) { return new(null, Gone()); }
    }

    /// <summary>One GET, no retry. Null on anything but a 200 from an eBay picture host within the size limit.</summary>
    private static async Task<byte[]?> FetchAsync(Uri uri, IHttpClientFactory http, CancellationToken cancellationToken)
    {
        try
        {
            using var client = http.CreateClient(SourceClient);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));

            using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode) return null;
            // A redirect that left eBay's picture hosts is not followed into.
            if (response.RequestMessage?.RequestUri is { } final && !IsEbayPicture(final)) return null;
            if (response.Content.Headers.ContentLength > AmazonPhotoLinks.MaxBytes) return null;

            await using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var copy = new MemoryStream();
            var buffer = new byte[81920];
            int read;
            while ((read = await body.ReadAsync(buffer, timeout.Token)) > 0)
            {
                if (copy.Length + read > AmazonPhotoLinks.MaxBytes) return null;
                copy.Write(buffer, 0, read);
            }
            return copy.ToArray();
        }
        catch (HttpRequestException) { return null; }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return null; }
        catch (IOException) { return null; }
    }

    private static object Unsupported() => Problem("unsupported_source",
        "This photo is stored somewhere the engine cannot read. Add it again from your phone.");

    private static object Gone() => Problem("source_unavailable",
        "The photo is no longer where the draft says it is. Add it again from your phone.");
}
