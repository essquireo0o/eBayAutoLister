using ING_eBay_AutoLister.Models;
using ING_eBay_AutoLister.Services;
using Microsoft.Data.Sqlite;

namespace ING_eBay_AutoLister.Tests;

// The live appraisal check (tools/appraisal-check) scored 25 of 42 well-known items right on
// 2026-12-21. These pin the causes found behind the misses, each on made-up rows small enough to
// read. None of them names an item from the check's list to the code: the product names here are
// only data, the rules under test are about how titles are written and what things sold for.
//
//   1. the sold-comps read kept the OLDEST rows of a search, never the newest;
//   2. one-character words and "pro" were dropped from the question, so the 6 in "Fenix 6 Pro"
//      was never asked for and other generations answered;
//   3. joined names ("KitchenAid") were searched as two words and found almost nothing;
//   4. the parts and accessories of a product outnumber it and set its price;
//   5. the word "case" alone excluded complete products sold with their case;
//   6. rows with no price were counted as $0 sales.

public class TypedQueryTests
{
    private static TypedQuery Name(string text) => TypedQuery.Parse(text)!;

    [Theory]
    // The number is the variant.
    [InlineData("Garmin Fenix 6 Pro", "Garmin fenix 7 Pro Sapphire Solar - Carbon Gray DLC Titanium")]
    [InlineData("Garmin Fenix 6 Pro", "Garmin Fenix 6X Pro GPS Smartwatch 51mm")]
    [InlineData("Garmin Fenix 6 Pro", "Garmin Fenix 6S Pro 42mm GPS Multisport Smartwatch")]
    [InlineData("Meta Quest 2 128GB VR headset", "Meta Quest 3S 128GB VR Headset Only")]
    [InlineData("Meta Quest 2 128GB VR headset", "Meta Quest 2 256GB VR Headset")]
    [InlineData("GoPro Hero 9 Black", "GoPro HERO11 Black Action Camera")]
    [InlineData("Apple Watch Series 7 45mm GPS", "Apple Watch Series 8 45mm GPS Midnight")]
    [InlineData("Apple Watch Series 7 45mm GPS", "Apple Watch Series 7 GPS Aluminum 41mm")]
    [InlineData("Lenovo ThinkPad T480 i5 laptop", "Lenovo ThinkPad T480s i5 Laptop 8GB")]
    [InlineData("Dell Latitude 5420 i5 laptop", "Dell Latitude 5420 Laptop Core i7-1185G7 16GB")]
    [InlineData("Le Creuset 5.5 qt dutch oven", "Le Creuset Dutch Oven 7.25 Qt Round Blue")]
    // A variant word the name does not have, or has and the listing does not.
    [InlineData("Garmin Fenix 6 Pro", "Garmin Fenix 6 Pro Solar 47mm")]
    [InlineData("Garmin Fenix 6 Pro", "Garmin Fenix 6 47mm GPS Watch")]
    [InlineData("Apple iPhone 13 128GB unlocked", "Apple iPhone 13 Pro Max 128GB Unlocked")]
    [InlineData("Nintendo Switch console", "Nintendo Switch Lite Console Turquoise")]
    public void A_different_variant_is_not_the_item(string typed, string listing)
    {
        Assert.NotNull(Name(typed).ExclusionFor(listing));
    }

    [Theory]
    [InlineData("Garmin Fenix 6 Pro", "Garmin Fenix 6 Pro 47mm GPS Multisport Smartwatch Black")]
    [InlineData("Garmin Fenix 6 Pro", "GARMIN fēnix 6 Pro - Black with Black Band")]
    [InlineData("GoPro Hero 9 Black", "GoPro HERO9 Black 5K Action Camera")]            // typed apart, listed joined
    [InlineData("GoPro Hero9 Black", "GoPro Hero 9 Black 5K Action Camera")]            // typed joined, listed apart
    [InlineData("GoPro Hero 9 Black", "Go Pro Hero 9 Black")]                           // the "pro" is the name here
    [InlineData("Apple AirPods Pro 2nd Generation", "Apple Air Pods Pro 2 USB-C")]
    [InlineData("Apple AirPods Pro 2nd Generation", "Apple Airpods Pro (2nd Gen) White")]
    [InlineData("Meta Quest 2 128GB VR headset", "Meta Oculus Quest 2 128 GB VR Headset White")]
    [InlineData("Technics SL-1200MK2 turntable", "TECHNICS SL-1200 MK2 Direct Drive Turntable")]
    [InlineData("Technics SL-1200MK2 turntable", "Technics SL1200MK2 DJ Turntable")]
    [InlineData("Le Creuset 5.5 qt dutch oven", "Le Creuset Signature 5.5 Qt Round Dutch Oven Cerise")]
    [InlineData("Dell Latitude 5420 i5 laptop", "DELL LATITUDE 5420 14\" Laptop i5-1145G7 16GB RAM")]
    [InlineData("iRobot Roomba i7 robot vacuum", "iRobot Roomba i7 Robot Vacuum Cleaner - Black (7150)")]
    public void The_same_item_written_another_way_is_the_item(string typed, string listing)
    {
        Assert.Null(Name(typed).ExclusionFor(listing, everyWord: true));
    }

    [Fact]
    public void A_listing_that_leaves_a_word_out_is_refused_only_when_every_word_is_demanded()
    {
        var name = Name("Samsung 990 Pro 4TB NVMe SSD");
        const string listing = "Samsung 990 Pro 4TB NVMe M.2 Solid State Drive";

        Assert.Null(name.ExclusionFor(listing));                     // says nothing that conflicts
        Assert.NotNull(name.ExclusionFor(listing, everyWord: true)); // but does not say "ssd"
    }

    [Fact]
    public void A_number_written_with_different_punctuation_is_the_same_number()
    {
        Assert.Null(Name("1 oz Gold Bar .9999 Fine").ExclusionFor("1 oz Gold Bar 999.9 Fine Sealed Assay"));
    }

    [Theory]
    [InlineData("Vitamix 5200 blender", "Blender Pitcher 64oz Replacement for Vitamix 5200,6000,6300", true)]
    [InlineData("Vitamix 5200 blender", "New Blender Spare Blade For Vitamix 5200 Series 64/32 oz", true)]
    [InlineData("iRobot Roomba i7 robot vacuum", "Hepa Filter Brush Roll Fit iRobot Roomba i7 E5 E6 Series Robot Vacuum", true)]
    [InlineData("Vitamix 5200 blender", "Vitamix 5200 Blender for smoothies and soups - Black", false)]
    [InlineData("Vitamix 5200 blender", "Vitamix 5200 Variable Speed Blender - Black", false)]
    public void A_listing_that_names_the_item_after_FOR_is_sold_for_it(string typed, string listing, bool soldForIt)
    {
        Assert.Equal(soldForIt, Name(typed).IsSoldForIt(listing));
    }

    [Fact]
    public void A_name_that_itself_says_FOR_is_about_the_accessory()
    {
        Assert.False(Name("case for iPhone 13").IsSoldForIt("Silicone Case for iPhone 13 Black"));
    }

    [Fact]
    public void A_full_listing_title_and_a_miner_keep_the_older_matching()
    {
        var normalizer = new ProductNormalizer(new ProductIdentityExtractor());

        Assert.Null(TypedQuery.From(normalizer.Normalize(
            "Vitamix 5200 Blender Professional-Grade Self-Cleaning 64 oz Container Black VM0103 Tested Works")));
        Assert.Null(TypedQuery.From(normalizer.Normalize("Bitmain Antminer S19 95TH")));
        Assert.Null(TypedQuery.From(new NormalizedProduct { Model = "S19" }));   // nothing typed
        Assert.NotNull(TypedQuery.From(normalizer.Normalize("Vitamix 5200 blender")));
    }

    [Fact]
    public void The_database_is_asked_for_the_one_character_words_and_for_PRO()
    {
        var fts = Name("Garmin Fenix 6 Pro").ToFtsQuery();

        Assert.Contains("\"6\"", fts);
        Assert.Contains("\"pro\"", fts);
        // ...and for a joined name in both spellings.
        Assert.Contains("\"kitchen aid\"", Name("KitchenAid Artisan stand mixer").ToFtsQuery());
    }
}

public class WholeUnitCompsTests
{
    private static readonly ProductNormalizer Normalizer = new(new ProductIdentityExtractor());

    private static MarketplaceComparableResult Sold(string title, decimal price) =>
        new() { ItemId = Guid.NewGuid().ToString("N"), Title = title, SoldPrice = price, Quantity = 1 };

    private static List<MarketplaceComparableResult> BlenderSales() =>
    [
        Sold("Vitamix 5200 Variable Speed Blender - Black", 210m),
        Sold("Vitamix 5200 Blender VM0103 Tested Works", 180m),
        Sold("Vitamix 5200 Professional Blender White", 240m),
        Sold("Vitamix 5200 Blender with 64 oz container and tamper", 200m),   // a whole unit, parts included
        Sold("Vitamix 5200 Blender 64 oz Container Lid Tamper Red", 190m),    // a whole unit with part words in the title
        Sold("Vitamix 5200 Blender Blade Assembly", 22m),
        Sold("Vitamix 5200 Blender Wet Blade", 21m),
        Sold("Vitamix 5200 Blender Tamper", 12m),
        Sold("Vitamix 5200 Blender Lid", 9m),
        Sold("Vitamix 5200 Blender Container 64 oz", 45m),
        Sold("Vitamix 5200 Blender Motor Base Only", 190m),                    // says outright it is a piece
        Sold("Vitamix 5200 Blender O-Ring", 4m),                               // a part word the list does not know
    ];

    [Fact]
    public void A_whole_product_is_priced_from_whole_units_not_from_its_parts()
    {
        var target = Normalizer.Normalize("Vitamix 5200 blender");

        var kept = WholeUnitComps.Filter(target, BlenderSales(), out var removed);

        Assert.Equal(7, removed);
        Assert.Equal([180m, 190m, 200m, 210m, 240m], kept.Select(c => c.SoldPrice).Order());
        // Before: the median of all twelve was $112.50 with the parts in it.
        Assert.Equal(200m, MarketplacePricingCalculator.Median(kept.Select(c => c.SoldPrice).ToList()));
    }

    [Fact]
    public void A_part_word_alone_never_removes_a_listing_that_sold_for_a_whole_units_price()
    {
        var target = Normalizer.Normalize("Vitamix 5200 blender");

        var kept = WholeUnitComps.Filter(target, BlenderSales(), out _);

        Assert.Contains(kept, c => c.Title.Contains("Container Lid Tamper Red"));
    }

    [Fact]
    public void A_name_that_is_itself_a_part_keeps_its_cheap_listings()
    {
        var target = Normalizer.Normalize("Vitamix 5200 container");
        var sales = new List<MarketplaceComparableResult>
        {
            Sold("Vitamix 5200 Container 64 oz", 45m), Sold("Vitamix 5200 64oz Container", 40m),
            Sold("Vitamix 5200 Container", 50m), Sold("Vitamix 5200 Blender Container", 42m),
            Sold("Vitamix 5200 Blender 64 oz Container Black", 210m), Sold("Vitamix 5200 Blender Container Red", 230m),
        };

        var kept = WholeUnitComps.Filter(target, sales, out var removed);

        Assert.Equal(0, removed);
        Assert.Equal(6, kept.Count);
    }

    [Fact]
    public void Too_few_whole_units_to_know_their_price_changes_nothing()
    {
        var target = Normalizer.Normalize("Vitamix 5200 blender");
        var sales = new List<MarketplaceComparableResult>
        {
            Sold("Vitamix 5200 Blender - Black", 210m), Sold("Vitamix 5200 Blender Blade", 22m),
            Sold("Vitamix 5200 Blender Lid", 9m), Sold("Vitamix 5200 Blender Tamper", 12m),
            Sold("Vitamix 5200 Blender Wet Blade", 21m),
        };

        var kept = WholeUnitComps.Filter(target, sales, out var removed);

        Assert.Equal(0, removed);
        Assert.Same(sales, kept);
    }

    [Fact]
    public void A_wide_but_honest_price_range_is_left_alone()
    {
        // No part evidence at all: cheap ones are worn ones.
        var target = Normalizer.Normalize("Patagonia Better Sweater jacket");
        var sales = new[] { 12m, 25m, 30m, 34m, 40m, 60m, 85m, 115m }
            .Select(p => Sold("Patagonia Better Sweater Full Zip Fleece Jacket Mens Medium", p)).ToList();

        WholeUnitComps.Filter(target, sales, out var removed);

        Assert.Equal(0, removed);
    }

    [Theory]
    [InlineData("Technics SL-1200MK2 Turntable Tonearm", "tonearm")]
    [InlineData("Singer Featherweight 221 Sewing Machine Motor Tested", "motor")]
    [InlineData("Vitamix 5200 Blender Motor Base Only", "base only")]
    [InlineData("Apple AirPods Pro 2nd Generation Left Replacement", "replacement")]
    public void A_part_word_the_name_does_not_have_makes_a_listing_suspect(string title, string word)
    {
        var name = TypedQuery.Parse(title.Split(' ')[0] + " " + title.Split(' ')[1])!;
        Assert.Equal(word, WholeUnitComps.SuspectWord(name, title));
    }

    [Theory]
    [InlineData("iRobot Roomba i7 Robot Vacuum with Charging Dock")]
    [InlineData("iRobot Roomba i7 Robot Vacuum + Extra Filters & Brushes")]
    [InlineData("Singer Featherweight 221 Sewing Machine w/ Case and Pedal")]
    [InlineData("iRobot Roomba i7 Robot Vacuum Cleaner - Black (7150)")]
    public void An_included_extra_does_not(string title)
    {
        Assert.Null(WholeUnitComps.SuspectWord(TypedQuery.Parse("iRobot Roomba")!, title));
    }
}

public class WholeProductMatcherTests
{
    private static (ProductNormalizer Normalizer, ComparableMatcher Matcher) Create()
    {
        var normalizer = new ProductNormalizer(new ProductIdentityExtractor());
        return (normalizer, new ComparableMatcher(normalizer));
    }

    private static MarketplaceComparableResult Sold(string title) => new() { ItemId = "1", Title = title, SoldPrice = 100m };

    [Fact]
    public void A_product_sold_WITH_its_case_is_not_an_accessory()
    {
        var (normalizer, matcher) = Create();
        var target = normalizer.Normalize("Apple AirPods Pro 2nd Generation");

        var match = matcher.Match(target, Sold("Apple AirPods Pro (2nd Generation) with MagSafe Charging Case (USB-C)"));

        Assert.False(match.Excluded, match.ExclusionReason);
    }

    [Fact]
    public void A_bare_case_is_still_an_accessory_unless_the_caller_weighs_it_against_price()
    {
        var (normalizer, matcher) = Create();
        var target = normalizer.Normalize("Apple AirPods Pro 2nd Generation");
        const string title = "Apple AirPods Pro 2nd Generation Charging Case A2968";

        Assert.True(matcher.Match(target, Sold(title)).Excluded);
        Assert.False(matcher.Match(target, Sold(title), deferAccessoryWords: true).Excluded);
        // "... only" is never an included extra.
        Assert.True(matcher.Match(target, Sold("Apple AirPods Pro 2nd Generation with Charging Case Only")).Excluded);
    }

    [Fact]
    public void Another_generation_is_excluded_as_a_conflict()
    {
        var (normalizer, matcher) = Create();
        var target = normalizer.Normalize("Garmin Fenix 6 Pro");

        var match = matcher.Match(target, Sold("Garmin fenix 7 Pro Sapphire Solar 47mm"));

        Assert.True(match.Excluded);
        Assert.Contains("conflict", match.ExclusionReason ?? "", StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_listing_sold_FOR_the_item_is_excluded()
    {
        var (normalizer, matcher) = Create();
        var target = normalizer.Normalize("Vitamix 5200 blender");

        var match = matcher.Match(target, Sold("Blender Pitcher 64oz Replacement for Vitamix 5200,6000,6300"));

        Assert.True(match.Excluded);
    }
}

public sealed class AppraisalCompsFixture : IDisposable
{
    public string WithFtsPath { get; }
    public string WithoutFtsPath { get; }

    public AppraisalCompsFixture()
    {
        WithFtsPath = Path.Combine(Path.GetTempPath(), $"appraisal_fts_{Guid.NewGuid():N}.db");
        WithoutFtsPath = Path.Combine(Path.GetTempPath(), $"appraisal_nofts_{Guid.NewGuid():N}.db");
        Build(WithFtsPath, withFts: true);
        Build(WithoutFtsPath, withFts: false);
    }

    private static void Build(string path, bool withFts)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString());
        connection.Open();
        Exec(connection, """
            CREATE TABLE SoldListings (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                ItemId TEXT UNIQUE, Title TEXT NOT NULL, Price REAL, Shipping REAL,
                Condition TEXT, Seller TEXT, SoldDate TEXT, Category TEXT, Brand TEXT,
                Model TEXT, ItemUrl TEXT, ImageUrl TEXT, SearchKeyword TEXT,
                DateCollected TEXT, RawJson TEXT
            );
            """);

        using var tx = connection.BeginTransaction();
        var next = 0;
        void Insert(string title, decimal price)
        {
            using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO SoldListings (ItemId, Title, Price, Shipping, Condition, SoldDate) VALUES (@id, @title, @price, 0, 'Pre-Owned', '2026-11-20');";
            cmd.Parameters.AddWithValue("@id", $"A{++next}");
            cmd.Parameters.AddWithValue("@title", title);
            cmd.Parameters.AddWithValue("@price", price);
            cmd.ExecuteNonQuery();
        }

        // ── A stand mixer whose oldest 600 rows are all a $12 part, and whose whole units were
        // collected last. More matches than the old 500-row read, oldest first.
        for (var i = 0; i < 600; i++) Insert($"Hobart N50 Mixer Dough Hook #{i}", 12m);
        foreach (var price in new[] { 900m, 950m, 1000m, 1050m, 1100m, 1150m, 1200m })
            Insert("Hobart N50 Mixer 5 Quart Tested", price);

        // ── Three generations of one watch line, the dearer ones far more numerous.
        for (var i = 0; i < 40; i++) Insert($"Garmin Fenix 7 Pro Sapphire Solar 47mm #{i}", 450m + i);
        for (var i = 0; i < 40; i++) Insert($"Garmin Fenix 8 Pro 51mm AMOLED #{i}", 900m + i);
        for (var i = 0; i < 12; i++) Insert($"Garmin Fenix 6X Pro 51mm #{i}", 230m + i);
        foreach (var price in new[] { 150m, 155m, 160m, 165m, 170m, 175m })
            Insert("Garmin Fenix 6 Pro 47mm GPS Smartwatch Black", price);

        // ── A joined brand name, written both ways by sellers.
        foreach (var price in new[] { 240m, 250m, 260m, 270m }) Insert("KitchenAid Artisan Stand Mixer KSM150 Red", price);
        foreach (var price in new[] { 245m, 255m }) Insert("Kitchen Aid Artisan Series Stand Mixer Tested", price);

        // ── A product with rows the collector could not read a price for.
        foreach (var price in new[] { 0m, 0m, 0m, 0m, 80m, 90m, 100m }) Insert("Shure SM58 Microphone", price);

        // ── A blender outnumbered by its parts, every part carrying every word of the name.
        foreach (var price in new[] { 180m, 190m, 200m, 210m, 220m }) Insert("Vitamix 5200 Blender Variable Speed Black", price);
        Insert("Vitamix 5200 Blender with 64 oz Container and Tamper", 205m);
        for (var i = 0; i < 30; i++) Insert($"Vitamix 5200 Blender Blade Assembly #{i}", 20m + i % 3);
        for (var i = 0; i < 10; i++) Insert($"Blender Pitcher 64oz Replacement for Vitamix 5200 #{i}", 40m);

        tx.Commit();

        if (!withFts) return;
        Exec(connection, """
            CREATE VIRTUAL TABLE SoldTitles USING fts5(
                Title, content='SoldListings', content_rowid='Id',
                tokenize='unicode61 remove_diacritics 2');
            """);
        Exec(connection, "INSERT INTO SoldTitles(SoldTitles) VALUES('rebuild');");
    }

    private static void Exec(SqliteConnection connection, string sql)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var p in new[] { WithFtsPath, WithoutFtsPath })
        {
            try { File.Delete(p); } catch { /* best-effort cleanup */ }
        }
    }
}

[Collection(PooledSqliteTests.Name)]
public class AppraisalCompsRepositoryTests(AppraisalCompsFixture fixture) : IClassFixture<AppraisalCompsFixture>
{
    private static readonly ProductNormalizer Normalizer = new(new ProductIdentityExtractor());

    // The lookup exactly as AnalyzeProductAsync (and so /api/snap) makes it.
    private static async Task<List<MarketplaceComparableResult>> CompsFor(string path, string typed)
    {
        var repo = new MarketplaceRepository(new ExternalMarketplaceDb(path), new ActionLog(),
            new LiquidityScoringService(), Normalizer, new ComparableMatcher(Normalizer));
        var target = Normalizer.Normalize(typed);
        var summary = await repo.FindComparablesAsync(new MarketplaceLookupRequest
        {
            PartNumber = target.PartNumber, Model = target.Model, Brand = target.Brand,
            Category = target.Category, Keywords = typed, Condition = target.Condition, MaxComparables = 20,
        });
        return summary.ComparableListings;
    }

    private static decimal Median(List<MarketplaceComparableResult> comps) =>
        MarketplacePricingCalculator.Median(comps.Select(c => c.SoldPrice).ToList());

    public static TheoryData<bool> BothIndexes => new() { true, false };

    private string Path(bool fts) => fts ? fixture.WithFtsPath : fixture.WithoutFtsPath;

    [Theory, MemberData(nameof(BothIndexes))]
    public async Task The_newest_rows_are_read_not_the_oldest(bool fts)
    {
        var comps = await CompsFor(Path(fts), "Hobart N50 mixer");

        // Before: the first 500 matches the table walk met were all dough hooks, and the mixer
        // was "worth" $12.
        Assert.Contains(comps, c => c.Title == "Hobart N50 Mixer 5 Quart Tested");
        Assert.Equal(1050m, Median(comps));
    }

    [Theory, MemberData(nameof(BothIndexes))]
    public async Task The_generation_typed_is_the_generation_priced(bool fts)
    {
        var comps = await CompsFor(Path(fts), "Garmin Fenix 6 Pro");

        Assert.Equal(6, comps.Count);
        Assert.All(comps, c => Assert.StartsWith("Garmin Fenix 6 Pro", c.Title));
        Assert.Equal(162.5m, Median(comps));
    }

    [Theory, MemberData(nameof(BothIndexes))]
    public async Task A_joined_name_finds_both_spellings(bool fts)
    {
        var comps = await CompsFor(Path(fts), "KitchenAid Artisan stand mixer");

        // Before: searched as "kitchen aid", so only the two listings spelt that way.
        Assert.Equal(6, comps.Count);
    }

    [Theory, MemberData(nameof(BothIndexes))]
    public async Task A_row_with_no_price_is_not_a_sale(bool fts)
    {
        var comps = await CompsFor(Path(fts), "Shure SM58 microphone");

        Assert.Equal([80m, 90m, 100m], comps.Select(c => c.SoldPrice).Order());
    }

    [Theory, MemberData(nameof(BothIndexes))]
    public async Task A_whole_product_outnumbered_by_its_parts_is_priced_as_the_product(bool fts)
    {
        var comps = await CompsFor(Path(fts), "Vitamix 5200 blender");

        Assert.Equal(6, comps.Count);
        Assert.All(comps, c => Assert.InRange(c.SoldPrice, 180m, 220m));
    }
}
