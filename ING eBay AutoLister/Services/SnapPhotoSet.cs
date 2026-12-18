using System.Buffers.Text;
using ING_eBay_AutoLister.Models;

namespace ING_eBay_AutoLister.Services;

public static class SnapPhotoSet
{
    public const int MaxAngles = 4;
    public const int MaxEncodedChars = 6_000_000;

    public static bool TryCreate(string primary, string? mimeType, IReadOnlyList<SnapPhoto?>? extras,
        out IReadOnlyList<SnapPhoto> photos, out string error)
    {
        photos = [];
        error = "";
        if ((extras?.Count ?? 0) >= MaxAngles)
        {
            error = $"Send up to {MaxAngles} photos of the same item.";
            return false;
        }

        var approved = new List<SnapPhoto>(1 + (extras?.Count ?? 0));
        var remaining = MaxEncodedChars;
        foreach (var photo in new SnapPhoto?[] { new(primary, mimeType) }.Concat(extras ?? []))
        {
            var data = photo?.ImageBase64;
            var mime = photo?.MimeType?.Trim().ToLowerInvariant() switch
            {
                null or "" or "image/jpg" => "image/jpeg",
                var supplied => supplied,
            };
            if (string.IsNullOrWhiteSpace(data))
            {
                error = "An angle is missing its photo data.";
                return false;
            }
            if (data.Length > remaining)
            {
                error = "The photos are too large together. Try fewer angles or smaller photos.";
                return false;
            }
            if (mime is not ("image/jpeg" or "image/png" or "image/gif" or "image/webp") || !Base64.IsValid(data))
            {
                error = "One angle is not a supported photo.";
                return false;
            }

            remaining -= data.Length;
            approved.Add(new SnapPhoto(data, mime));
        }

        photos = approved;
        return true;
    }
}

