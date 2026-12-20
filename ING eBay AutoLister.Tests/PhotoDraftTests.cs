using System.Reflection;
using ING_eBay_AutoLister.Models;
using ING_eBay_AutoLister.Services;

namespace ING_eBay_AutoLister.Tests;

public class PhotoDraftTests
{
    [Fact]
    public void VisualDraftKeepsTheObservableDetailsAndDiscardsCommercialGuesses()
    {
        var text = """
            {
              "Title":"Blue vase with floral rim",
              "Category":"Pottery & Glass",
              "CategoryId":"123",
              "Description":"Blue vase with a floral pattern.",
              "ConditionDescription":"Chip on rim.",
              "Condition":"USED_EXCELLENT",
              "Price":350,
              "Quantity":5,
              "WeightLbs":4,
              "ItemSpecifics":{"Color":"Blue","Type":"Vase"},
              "ImageUrls":["https://example.invalid/added.jpg"]
            }
            """;
        var parse = typeof(ClaudeService).GetMethod("ReadPhotoDraft", BindingFlags.NonPublic | BindingFlags.Static)!;
        var draft = Assert.IsType<ListingData>(parse.Invoke(null, [text]));

        Assert.Equal("Blue vase with floral rim", draft.Title);
        Assert.Equal("Pottery & Glass", draft.Category);
        Assert.Contains("floral pattern", draft.Description);
        Assert.Contains("Item Details</h2>", draft.Description);
        Assert.Contains(">Chip on rim.</td>", draft.Description);
        Assert.Equal("Chip on rim.", draft.ConditionDescription);
        Assert.Equal("Blue", draft.ItemSpecifics["Color"]);
        Assert.Equal("", draft.Brand);
        Assert.Equal("", draft.Condition);
        Assert.Equal("", draft.CategoryId);
        Assert.Equal(0m, draft.Price);
        Assert.Equal(0m, draft.WeightLbs);
        Assert.Equal(1, draft.Quantity);
        Assert.Empty(draft.ImageUrls);
    }

    [Fact]
    public void APhoneDraftGoesToEbayAsTheStyledLayoutNotOneBareParagraph()
    {
        var found = new ListingData
        {
            Title = "Canaan AvalonMiner 1246 85T <sealed>", Brand = "Canaan", Mpn = "A1246",
            ConditionDescription = "Factory sealed box.",
            ItemSpecifics = new() { ["Model"] = "AvalonMiner 1246", ["Brand"] = "Canaan", ["Hash Rate"] = "85 TH/s" },
        };
        var html = ClaudeService.PhotoDraftHtml(found, "Canaan AvalonMiner 1246 in its box.\n\nLabel reads A1246 & 85T.\n\n- Shrink wrapped\n- Corner protectors");

        Assert.StartsWith("<div style=", html);
        Assert.Contains(ClaudeService.TitleStart + "Canaan AvalonMiner 1246 85T &lt;sealed&gt;" + ClaudeService.TitleEnd, html);
        Assert.Contains("A1246 &amp; 85T.</p>", html);
        Assert.Contains("<li style=\"margin-bottom:9px\">Shrink wrapped</li>", html);
        Assert.Contains("Item Details</h2>", html);
        Assert.Contains(">Hash Rate</td>", html);
        Assert.Equal(1, System.Text.RegularExpressions.Regex.Matches(html, ">Brand</td>").Count);
        Assert.Contains("Factory sealed box.", html);
        Assert.DoesNotContain("<script", html);
        Assert.True(html.Length < 9000);
        Assert.Equal("", ClaudeService.PhotoDraftHtml(new ListingData(), ""));
    }

    [Fact]
    public void EveryPhotoOfTheItemIsReadSoALabelCloseUpCanNameTheModel()
    {
        var images = ClaudeService.AnalysisImages("box", "image/jpeg",
            [("label", "image/png"), ("", "image/jpeg"), ("box", "image/jpeg"), ("side", ""), ("back", "image/jpeg"), ("fifth", "image/jpeg")]);

        Assert.Equal(["box", "label", "side", "back"], images.Select(image => image.Data));
        Assert.Equal("image/png", images[1].MimeType);
        Assert.Equal("image/jpeg", images[2].MimeType);
        Assert.Single(ClaudeService.AnalysisImages("box", "image/jpeg", null));
        Assert.Contains("label", ClaudeService.SeveralPhotosNote);
    }
}
