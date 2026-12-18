using ING_eBay_AutoLister.Services;
using Xunit;

namespace ING_eBay_AutoLister.Tests;

/// <summary>
/// 2026-12-17: a phone photo whose eBay upload failed was sent as a private /generated-photos URL;
/// eBay could not fetch it and the listing went live with no pictures.
/// </summary>
public class PublishImagesTests : IDisposable
{
    private readonly string root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "pubimg-" + Guid.NewGuid().ToString("N"))).FullName;
    public void Dispose() => Directory.Delete(root, true);

    private string Put(string rel)
    {
        var f = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(f)!);
        File.WriteAllBytes(f, [1, 2, 3]);
        return f;
    }

    [Fact]
    public async Task OwnPhotoIsReuploadedToEbayAndEbayUrlsAreLeftAlone()
    {
        Put("generated-photos/upload_a.jpg");
        var urls = new List<string> { "https://app.inglisting.com/generated-photos/upload_a.jpg", "https://i.ebayimg.com/images/g/x/s-l1600.jpg" };
        var error = await PublishImages.EnsureFetchableAsync(urls, root, "app.inglisting.com", (_, _) => Task.FromResult("https://i.ebayimg.com/images/g/new/s-l1600.jpg"));
        Assert.Null(error);
        Assert.Equal(["https://i.ebayimg.com/images/g/new/s-l1600.jpg", "https://i.ebayimg.com/images/g/x/s-l1600.jpg"], urls);
    }

    [Fact]
    public async Task FailedEpsUploadRefusesInsteadOfSendingAPrivateUrl()
    {
        Put("photos/Fanuc/p.png");
        var urls = new List<string> { "/photos/Fanuc/p.png" };
        var error = await PublishImages.EnsureFetchableAsync(urls, root, "app.inglisting.com", (_, _) => throw new Exception("token expired"));
        Assert.NotNull(error);
        Assert.Contains("token expired", error);
    }

    [Fact]
    public async Task MissingFileRefuses_AndPathsCannotEscapeTheRoot()
    {
        var urls = new List<string> { "/generated-photos/gone.jpg" };
        Assert.NotNull(await PublishImages.EnsureFetchableAsync(urls, root, null, (_, _) => Task.FromResult("x")));
        Assert.Null(PublishImages.FileFor(root, "/generated-photos/../../secret.txt"));
        Assert.Null(PublishImages.OwnPath("https://evil.example/generated-photos/a.jpg", "app.inglisting.com"));
    }
}
