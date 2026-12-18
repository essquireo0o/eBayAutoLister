namespace ING_eBay_AutoLister.Services;

/// <summary>
/// Makes every photo on a listing something eBay itself can fetch, or says which one cannot be.
/// </summary>
/// <remarks>
/// A phone sends photos to eBay's picture service first; when that upload fails the client falls back
/// to saving the photo on THIS server and sending its /generated-photos/... URL. On the hosted build
/// that path is behind sign-in, so eBay gets a redirect to a login page, drops the picture, and the
/// listing goes live with none (it happened 2026-12-17). Before publishing, any photo that lives on
/// this server is read from disk and uploaded to eBay's picture service. If that fails the publish is
/// refused — a listing is never sent with fewer photos than the seller supplied.
/// </remarks>
public static class PublishImages
{
    private static readonly string[] OwnMounts = ["/generated-photos/", "/photos/"];

    /// <summary>The path under one of our static mounts, or null when the URL is somebody else's (eBay's, a CDN).</summary>
    public static string? OwnPath(string url, string? ownHost)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        var path = url.Trim();
        if (Uri.TryCreate(path, UriKind.Absolute, out var abs))
        {
            if (ownHost is null || !string.Equals(abs.Host, ownHost, StringComparison.OrdinalIgnoreCase)) return null;
            path = abs.AbsolutePath;
        }
        path = Uri.UnescapeDataString(path.Split('?', '#')[0]);
        return OwnMounts.Any(m => path.StartsWith(m, StringComparison.OrdinalIgnoreCase)) ? path : null;
    }

    /// <summary>Resolves <paramref name="path"/> to a file under <paramref name="root"/>, refusing anything that escapes it.</summary>
    public static string? FileFor(string root, string path)
    {
        var full = Path.GetFullPath(Path.Combine(root, path.TrimStart('/').Replace('/', Path.DirectorySeparatorChar)));
        var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase) && File.Exists(full) ? full : null;
    }

    /// <summary>Rewrites <paramref name="urls"/> in place. Returns an error sentence, or null when every photo is fetchable.</summary>
    public static async Task<string?> EnsureFetchableAsync(
        List<string> urls, string contentRoot, string? ownHost, Func<string, string, Task<string>> uploadToEps)
    {
        for (var i = 0; i < urls.Count; i++)
        {
            if (OwnPath(urls[i], ownHost) is not { } path) continue;
            var file = FileFor(contentRoot, path);
            if (file is null) return $"Photo {i + 1} is no longer on the server, so eBay would get no picture for it.";
            try
            {
                var mime = file.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? "image/png" : "image/jpeg";
                urls[i] = await uploadToEps(Convert.ToBase64String(await File.ReadAllBytesAsync(file)), mime);
            }
            catch (Exception ex)
            {
                return $"Photo {i + 1} could not be sent to eBay ({ex.Message}).";
            }
        }
        return null;
    }
}
