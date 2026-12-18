using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;

namespace ING_eBay_AutoLister.Services;

/// <summary>Private capture inbox shown inside the signed-in seller's Photo Library.</summary>
public sealed class SnapWorthCaptures(string dataRoot)
{
    public const string Folder = "SnapWorth captures";
    public const string Route = "/api/photos/snapworth";
    public const int MaxPhotoBytes = 5 * 1024 * 1024;

    private string DirectoryFor(long userId) =>
        Path.Combine(dataRoot, "snapworth-captures", userId.ToString(CultureInfo.InvariantCulture));

    public CaptureFolder? List(long userId)
    {
        var directory = DirectoryFor(userId);
        if (!Directory.Exists(directory)) return null;
        var images = new DirectoryInfo(directory).EnumerateFiles()
            .Where(file => IsCaptureName(file.Name))
            .OrderByDescending(file => file.LastWriteTimeUtc)
            .ThenBy(file => file.Name, StringComparer.Ordinal)
            .ToArray();

        return images.Length == 0 ? null : new(Folder, images.Length, images[0].LastWriteTimeUtc,
            images.Select(file => $"{Route}/{file.Name}").ToArray());
    }

    public async Task<string> Save(long userId, byte[] bytes, string extension)
    {
        var directory = DirectoryFor(userId);
        Directory.CreateDirectory(directory);
        var name = $"{Convert.ToHexStringLower(SHA256.HashData(bytes))}.{extension}";
        var path = Path.Combine(directory, name);
        if (!File.Exists(path))
        {
            var temp = Path.Combine(directory, $"{Guid.NewGuid():N}.tmp");
            try
            {
                await File.WriteAllBytesAsync(temp, bytes);
                try { File.Move(temp, path); }
                catch (IOException) when (File.Exists(path)) { /* An identical upload finished first. */ }
            }
            finally { File.Delete(temp); }
        }
        return $"{Route}/{name}";
    }

    public FileStream? Open(long userId, string name)
    {
        if (!IsCaptureName(name)) return null;
        try { return File.OpenRead(Path.Combine(DirectoryFor(userId), name)); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    public bool Delete(long userId, string name)
    {
        if (!IsCaptureName(name)) return false;
        var path = Path.Combine(DirectoryFor(userId), name);
        if (!File.Exists(path)) return false;
        File.Delete(path);
        return true;
    }

    private static bool IsCaptureName(string name) =>
        name.Length is 68 or 69 && name[64] == '.' && name[..64].All(char.IsAsciiHexDigitLower) &&
        Path.GetExtension(name) is ".jpg" or ".png" or ".webp" or ".gif";

    private static string? DetectExtension(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith(new byte[] { 0xff, 0xd8, 0xff })) return "jpg";
        if (bytes.StartsWith(new byte[] { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a })) return "png";
        if (bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8)) return "gif";
        if (bytes.Length >= 12 && bytes.StartsWith("RIFF"u8) && bytes[8..].StartsWith("WEBP"u8)) return "webp";
        return null;
    }

    public static void Map(WebApplication app)
    {
        app.MapPost(Route, async (CaptureRequest capture, HttpContext context, SnapWorthCaptures inbox) =>
        {
            if (HostedAuth.CurrentUserId(context) is not long userId) return Results.Unauthorized();
            // A queued photo belongs to the account that captured it, even if the browser cookie changed.
            if (string.IsNullOrWhiteSpace(capture.AccountEmail) || !string.Equals(capture.AccountEmail,
                context.User.FindFirstValue(ClaimTypes.Email), StringComparison.OrdinalIgnoreCase))
                return Results.Json(new { error = "Sign in with the ING account that captured this photo." }, statusCode: 403);

            if (string.IsNullOrWhiteSpace(capture.ImageBase64))
                return Results.BadRequest(new { error = "Photo data is required." });
            if (capture.ImageBase64.Length > ((MaxPhotoBytes + 2) / 3) * 4)
                return Results.Json(new { error = "This photo is too large to sync." }, statusCode: 413);

            byte[] bytes;
            try { bytes = Convert.FromBase64String(capture.ImageBase64); }
            catch (FormatException) { return Results.BadRequest(new { error = "The photo data is invalid." }); }
            if (bytes.Length > MaxPhotoBytes)
                return Results.Json(new { error = "This photo is too large to sync." }, statusCode: 413);
            if (DetectExtension(bytes) is not string extension)
                return Results.BadRequest(new { error = "Use a JPEG, PNG, WebP or GIF photo." });

            return Results.Ok(new { url = await inbox.Save(userId, bytes, extension) });
        });

        app.MapGet($"{Route}/{{name}}", (string name, HttpContext context, SnapWorthCaptures inbox) =>
        {
            if (HostedAuth.CurrentUserId(context) is not long userId) return Results.Unauthorized();
            var stream = inbox.Open(userId, name);
            if (stream is null) return Results.NotFound();

            context.Response.Headers.CacheControl = "private, no-store";
            return Results.File(stream, $"image/{(name.EndsWith(".jpg", StringComparison.Ordinal) ? "jpeg" : name.Split('.')[^1])}");
        });
    }

    public sealed record CaptureFolder(string ModelKey, int ImageCount, DateTime NewestAtUtc, IReadOnlyList<string> Photos);
    public sealed record CaptureRequest(string AccountEmail, string ImageBase64);
}

