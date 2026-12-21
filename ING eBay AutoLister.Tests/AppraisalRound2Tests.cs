using ING_eBay_AutoLister.Models;
using ING_eBay_AutoLister.Services;
using Microsoft.Data.Sqlite;

namespace ING_eBay_AutoLister.Tests;

// Second pass on the live appraisal check (2026-12-21). After the first fix the live score went
// from 60% to 84%, and what was still wrong came in five shapes. Each has a test here that failed
// on the code as it stood:
//
//   "Bitmain Antminer S19 95TH"            $735 against $109  - priced as its dearer relatives
//   "Allen Bradley 1756-L61 ControlLogix"  $36 against $108   - the family name demanded of every comp
//   "Le Creuset 5.5 qt dutch oven"         no price at all    - "oven" filed it under appliances
//   "Xbox Series S console"                $460 against $330  - the 20 newest sales, all one day's
//   "Sony PlayStation 5 disc console"      $613 against $460  - the same, plus bundles and "Disc-Free"

public class MinerIdentityTests
{
    [Theory]
    [InlineData("Bitmain Antminer S19 95TH", "S19", "", 95, 'T')]
    [InlineData("Bitmain Antminer S19 95TH/s ASIC Bitcoin Miner", "S19", "", 95, 'T')]
    [InlineData("Antminer S19 95 Th/s Bitcoin Miner", "S19", "", 95, 'T')]
    [InlineData("Bitmain Antminer S19 - 95T - Vnish", "S19", "", 95, 'T')]
    [InlineData("Bitmain Antminer S19 XP 141TH", "S19", "xp", 141, 'T')]
    [InlineData("Bitmain Antminer S19XP 141T SHA-256", "S19", "xp", 141, 'T')]
    [InlineData("Antminer S19 XP_141T 141 TH/s", "S19", "xp", 141, 'T')]
    [InlineData("Bitmain Antminer S19k Pro 120T", "S19", "k pro", 120, 'T')]
    [InlineData("Bitmain Antminer S19j Pro+ 122Th/s", "S19", "j plus pro", 122, 'T')]
    [InlineData("Bitmain Antminer S19 Pro 110TH/s", "S19", "pro", 110, 'T')]
    [InlineData("Bitmain Antminer S19 Hydro 158T", "S19", "hydro", 158, 'T')]
    [InlineData("MicroBT Whatsminer M30S+ 100T", "M30", "plus s", 100, 'T')]
    [InlineData("Bitmain Antminer L7 9.05 Gh/s", "L7", "", 9.05, 'G')]
    public void Reads_the_series_the_version_and_the_hashrate(string title, string series, string version, double rate, char unit)
    {
        var miner = MinerIdentity.Parse(title);

        Assert.NotNull(miner);
        Assert.Equal(series, miner!.Series);
        Assert.Equal(version, miner.Version);
        Assert.Equal(rate, miner.Hashrate!.Value, 2);
        Assert.Equal(unit, miner.HashrateUnit);
    }

    [Fact]
    public void A_control_board_chip_is_not_the_series()
    {
        // "A113D" has the shape of a series token and comes first in the title.
        var miner = MinerIdentity.Parse("AltairTech Bitmain AMLOGIC A113D Control board for Antminer S19");
        Assert.Equal("S19", miner!.Series);
    }

    [Fact]
    public void Not_a_miner_is_not_read_as_one() => Assert.Null(MinerIdentity.Parse("Samsung Galaxy S21 128GB"));

    [Theory]
    [InlineData("Bitmain Antminer S19 95TH/s ASIC Bitcoin Miner")]
    [InlineData("Antminer S19 95 Th Bitcoin Miner Low Power")]
    [InlineData("Bitmain Antminer S19 95T BTC Miner Vnish")]
    public void The_same_machine_however_the_hashrate_is_written(string listing) =>
        Assert.Null(MinerIdentity.Parse("Bitmain Antminer S19 95TH")!.ExclusionFor(listing));

    [Theory]
    [InlineData("Bitmain Antminer S19 XP 141TH BTC ASIC Bitcoin Miner")]     // another machine
    [InlineData("Bitmain Antminer S19k Pro 120T Bitcoin Miner")]
    [InlineData("Bitmain Antminer S19j Pro 104TH")]
    [InlineData("Bitmain Antminer S19 Pro 110TH/s")]
    [InlineData("Bitmain Antminer S19 90TH Bitcoin Miner")]                 // another hashrate
    [InlineData("Bitmain Antminer S19 XP Bitcoin Miner")]                   // no hashrate, another machine
    [InlineData("Bitmain Antminer S19 Bitcoin Miner Tested")]               // no hashrate at all
    [InlineData("Bitmain Antminer T21 190TH")]
    [InlineData("APW12 Power Supply")]
    public void Anything_else_is_not_it_when_asked_for_by_name(string listing) =>
        Assert.NotNull(MinerIdentity.Parse("Bitmain Antminer S19 95TH")!.ExclusionFor(listing));

    [Fact]
    public void The_question_put_to_the_index_names_the_series_and_every_spelling_of_the_hashrate()
    {
        var fts = MinerIdentity.Parse("Bitmain Antminer S19 95TH")!.ToFtsQuery();
        Assert.Equal("\"s19\"* AND (\"95th\"* OR \"95 th\"* OR \"95t\" OR \"95 t\")", fts);
    }
}

public class MinerVersionMatcherTests
{
    private static readonly ProductNormalizer Normalizer = new(new ProductIdentityExtractor());
    private static readonly ComparableMatcher Matcher = new(Normalizer);

    private static ComparableMatch Match(string typed, string listing) =>
        Matcher.Match(Normalizer.Normalize(typed), new MarketplaceComparableResult { Title = listing, SoldPrice = 100m });

    [Theory]
    // None of these states a hashrate, so "conflict, not absence" let every one of them through
    // as an S19 - and they sell for five times what a 95T does.
    [InlineData("Bitmain Antminer S19 XP Bitcoin Miner Tested")]
    [InlineData("Bitmain Antminer S19k Pro Bitcoin Miner")]
    [InlineData("Bitmain Antminer S19 Pro Bitcoin Miner w/ PSU")]
    [InlineData("Bitmain Antminer S19 Hydro Bitcoin Miner")]
    public void A_version_word_makes_it_another_machine_even_with_no_hashrate_stated(string listing)
    {
        var match = Match("Bitmain Antminer S19 95TH", listing);
        Assert.True(match.Excluded);
        Assert.Contains("version conflict", match.ExclusionReason);
    }

    [Fact]
    public void And_the_other_way_round() =>
        Assert.True(Match("Bitmain Antminer S19 XP 141TH", "Bitmain Antminer S19 Bitcoin Miner").Excluded);

    [Theory]
    [InlineData("Bitmain Antminer S19 95TH/s ASIC Bitcoin Miner")]
    [InlineData("Bitmain Antminer S19 Bitcoin Miner Tested")]   // absence is still not a conflict in the matcher
    public void The_plain_machine_still_matches(string listing) =>
        Assert.False(Match("Bitmain Antminer S19 95TH", listing).Excluded);
}

public class PartNumberNameTests
{
    private static readonly ProductNormalizer Normalizer = new(new ProductIdentityExtractor());

    private static TypedQuery Query(string typed) => TypedQuery.From(Normalizer.Normalize(typed))!;

    [Theory]
    [InlineData("Allen Bradley 1756-L61 ControlLogix", true)]
    [InlineData("Fanuc A06B-6079-H106 servo amplifier", true)]
    [InlineData("Sony WH-1000XM4 headphones", true)]
    [InlineData("Nikon D3500 with 18-55mm lens", false)]            // a focal range, not a part number
    [InlineData("Garmin Fenix 6 Pro", false)]
    [InlineData("Allen Bradley 1756-L61 battery", false)]           // asks for a piece of it: every word stays
    [InlineData("key for Allen Bradley 1756-L61", false)]
    public void A_real_part_number_is_told_from_a_measurement(string typed, bool identified) =>
        Assert.Equal(identified, Query(typed).IdentifiedByPartNumber);

    [Theory]
    // Before: every one refused for not saying "ControlLogix" (or "Allen", or "Bradley").
    [InlineData("Allen-Bradley 1756-L61/B PLC Processor")]
    [InlineData("AB 1756-L61 SER B 2MB Memory Controller")]
    [InlineData("Rockwell 1756L61 Logix5561 Processor Module")]
    [InlineData("Allen Bradley 1756 L61 B Controller")]
    public void The_part_number_is_the_identity(string listing) =>
        Assert.Null(Query("Allen Bradley 1756-L61 ControlLogix").ExclusionFor(listing, everyWord: true));

    [Theory]
    [InlineData("Allen-Bradley 1756-L62 ControlLogix Processor")]
    [InlineData("Allen-Bradley 1756-L61S ControlLogix GuardLogix Processor")]
    [InlineData("Allen-Bradley ControlLogix Processor Module")]
    public void Another_part_number_or_none_is_not_it(string listing) =>
        Assert.NotNull(Query("Allen Bradley 1756-L61 ControlLogix").ExclusionFor(listing, everyWord: true));

    [Fact]
    public void The_index_is_asked_for_the_part_number_only() =>
        Assert.Equal("(\"1756 l61\" OR \"1756l61\")", Query("Allen Bradley 1756-L61 ControlLogix").ToFtsQuery());

    [Fact]
    public void A_name_without_one_still_demands_every_word() =>
        Assert.NotNull(Query("Garmin Fenix 6 Pro").ExclusionFor("Fenix 6 Pro 47mm watch", everyWord: true));
}

public class SizeAsWrittenTests
{
    private static TypedQuery Query(string typed) => TypedQuery.Parse(typed)!;

    [Theory]
    [InlineData("Le Creuset Signature 5.5 Qt Round Dutch Oven Cerise")]
    [InlineData("Le Creuset 5 1/2 qt Round Dutch Oven Flame")]
    [InlineData("Le Creuset 5-1/2 Quart Dutch Oven #26")]
    [InlineData("Le Creuset 5.5-Quart Round Dutch Oven")]
    [InlineData("Le Creuset Dutch Oven 5.5Qt Blue")]
    [InlineData("Le Creuset Dutch Oven 5.5 Quarts with Lid")]
    public void One_size_however_it_is_written(string listing) =>
        Assert.Null(Query("Le Creuset 5.5 qt dutch oven").ExclusionFor(listing, everyWord: true));

    [Theory]
    [InlineData("Le Creuset 7.25 Qt Round Dutch Oven")]
    [InlineData("Le Creuset 3 1/2 qt Dutch Oven")]
    [InlineData("Le Creuset 4.5 Quart Dutch Oven")]
    public void Another_size_is_another_pot(string listing) =>
        Assert.NotNull(Query("Le Creuset 5.5 qt dutch oven").ExclusionFor(listing, everyWord: true));

    [Fact]
    public void Words_reads_a_mixed_fraction_as_its_decimal() =>
        Assert.Equal(["le", "creuset", "5.5", "qt"], TypedQuery.Words("Le Creuset 5 1/2 qt"));

    [Fact]
    public void A_part_number_with_a_slash_is_left_alone() =>
        Assert.Equal(["1756", "l61", "b"], TypedQuery.Words("1756-L61/B"));
}

public class SaidToBeMissingTests
{
    private static TypedQuery Query(string typed) => TypedQuery.Parse(typed)!;

    [Theory]
    // The word "disc" is in the title, and it is there to say there is no disc drive.
    [InlineData("Sony PlayStation 5 PS5 Digital Edition Disc-Free 1TB Console CFI-2015")]
    [InlineData("Sony PlayStation 5 Console No Disc Drive White")]
    public void Naming_a_thing_to_say_it_is_absent_is_not_having_it(string listing) =>
        Assert.NotNull(Query("Sony PlayStation 5 disc console").ExclusionFor(listing));

    [Theory]
    [InlineData("Sony PlayStation 5 Disc Edition 825GB Home Console - White")]
    [InlineData("Sony PlayStation 5 Disc Console Smoke-Free Home No Box")]
    public void The_thing_itself_is_kept(string listing) =>
        Assert.Null(Query("Sony PlayStation 5 disc console").ExclusionFor(listing));
}

public class IncompleteUnitTests
{
    [Theory]
    [InlineData("Sony PlayStation 5 Disc Edition Home Console - White BAD HDMI")]
    [InlineData("Dell Latitude 5420 i5 16GB No SSD No OS")]
    [InlineData("Dell Latitude 5420 i5 laptop NO HDD")]
    [InlineData("Lenovo ThinkPad T480 i5 - won't power on")]
    [InlineData("Lenovo ThinkPad T480 i5 Laptop BIOS Locked")]
    [InlineData("Apple iPhone 13 128GB Cracked Screen")]
    [InlineData("Nintendo Switch OLED Console - Does Not Charge")]
    [InlineData("Xbox Series S Console READ DESCRIPTION")]
    [InlineData("Bitmain Antminer S19 Pro+ 120Th/s Miner (only has 2 hashboards)")]
    public void A_seller_saying_something_is_wrong_is_heard(string listing) =>
        Assert.NotNull(IncompleteUnit.ExclusionFor("the item typed", listing));

    [Theory]
    [InlineData("Sony PlayStation 5 Disc Edition 825GB Home Console - White")]
    [InlineData("Dell Latitude 5420 i5 16GB 256GB SSD Windows 11")]
    [InlineData("Apple iPhone 13 128GB Unlocked - No Cracks, No Scratches")]
    [InlineData("Nintendo Switch OLED Console No Box")]
    [InlineData("Shure SM7B Microphone - Not Used Much")]
    public void An_ordinary_listing_is_not_accused(string listing) =>
        Assert.Null(IncompleteUnit.ExclusionFor("the item typed", listing));

    [Fact]
    public void Asking_about_a_faulty_one_gets_faulty_ones() =>
        Assert.Null(IncompleteUnit.ExclusionFor("PlayStation 5 bad HDMI", "Sony PlayStation 5 Console BAD HDMI"));

    [Fact]
    public void Bad_in_the_name_is_a_name() =>
        Assert.Null(IncompleteUnit.ExclusionFor("Bad Boy Mowers MZ Magnum", "Bad Boy MZ Magnum 54 Zero Turn Mower"));

    [Fact]
    public void The_matcher_refuses_it_for_a_typed_name()
    {
        var normalizer = new ProductNormalizer(new ProductIdentityExtractor());
        var match = new ComparableMatcher(normalizer).Match(
            normalizer.Normalize("Sony PlayStation 5 disc console"),
            new MarketplaceComparableResult { Title = "Sony PlayStation 5 Disc Edition Home Console - White BAD HDMI", SoldPrice = 385m });

        Assert.True(match.Excluded);
        Assert.Contains("not a whole working unit", match.ExclusionReason);
    }
}

public class DearerBundleTests
{
    private static readonly ProductNormalizer Normalizer = new(new ProductIdentityExtractor());

    private static MarketplaceComparableResult Sold(string title, decimal price) => new() { Title = title, SoldPrice = price };

    [Theory]
    [InlineData("Microsoft Xbox Series S 512GB White Console w/ 2 Controllers & Headset")]
    [InlineData("Xbox Series S 1TB Black Console w/ 2 Controllers & Charging station")]
    [InlineData("Sony PlayStation 5 Disc Console with Controller and 5 Games")]
    [InlineData("Sony PlayStation 5 Disc Console + 3 Games")]
    [InlineData("Xbox Series S Console Bundle")]
    [InlineData("Meta Quest 2 128GB VR Headset with Elite Strap, Case and extras")]
    public void Extras_are_read_off_the_title(string listing) =>
        Assert.NotNull(WholeUnitComps.ExtrasWord(TypedQuery.Parse("Xbox Series S console")!, listing));

    [Theory]
    [InlineData("Microsoft Xbox Series S 512GB Video Game Console - White")]
    [InlineData("Xbox Series S 512GB Console White w/ Controller HDMI Power Cable Original Box")]
    [InlineData("Sony PlayStation 5 Disc Edition 825GB Console with Controller")]
    public void The_item_with_what_it_came_with_is_plain(string listing) =>
        Assert.Null(WholeUnitComps.ExtrasWord(TypedQuery.Parse("Xbox Series S console")!, listing));

    [Fact]
    public void A_name_that_asks_for_the_extras_is_not_counted_against_itself() =>
        Assert.Null(WholeUnitComps.ExtrasWord(
            TypedQuery.Parse("Xbox Series S console with 2 controllers")!, "Xbox Series S Console with 2 Controllers"));

    [Fact]
    public void Bundles_that_sold_for_more_than_the_plain_ones_are_dropped_and_the_rest_kept()
    {
        var target = Normalizer.Normalize("Xbox Series S console");
        var comps = new List<MarketplaceComparableResult>
        {
            Sold("Microsoft Xbox Series S 512GB Console White", 300m),
            Sold("Microsoft Xbox Series S 512GB Console White", 320m),
            Sold("Microsoft Xbox Series S 512GB Console White", 330m),
            Sold("Microsoft Xbox Series S 512GB Console White", 340m),
            Sold("Microsoft Xbox Series S 512GB Console w/ 2 Controllers & Headset", 450m),
            Sold("Microsoft Xbox Series S 512GB Console with 4 Games", 480m),
            Sold("Microsoft Xbox Series S 512GB Console w/ 2 Controllers", 310m),   // went for the ordinary price
        };

        var kept = WholeUnitComps.DropDearerBundles(target, comps, out var removed);

        Assert.Equal(2, removed);
        Assert.DoesNotContain(kept, c => c.SoldPrice >= 450m);
        Assert.Contains(kept, c => c.SoldPrice == 310m);
    }

    [Fact]
    public void When_every_sale_has_extras_nothing_is_dropped()
    {
        var target = Normalizer.Normalize("DeWalt DCD771 drill");
        var comps = Enumerable.Range(0, 6)
            .Select(i => Sold("DeWalt DCD771 Drill Kit with 2 Batteries and Charger", 80m + i)).ToList();

        Assert.Same(comps, WholeUnitComps.DropDearerBundles(target, comps, out var removed));
        Assert.Equal(0, removed);
    }
}

public class AppraisalValuationTests
{
    private static LocalSupplyListing Typed(string title, bool appraisal = true) =>
        new() { Source = "snap", ItemId = "snap", Title = title, Price = 0m, IsAppraisal = appraisal };

    private static ResalePricing Comps(string title) => new()
    {
        LookupTitle = title, Median = 250m, ExpectedSale = 250m, SoldCompCount = 20, PricedCompCount = 48, IdentityVerified = true,
    };

    [Theory]
    [InlineData("Le Creuset 5.5 qt dutch oven")]
    [InlineData("Breville Smart Oven toaster oven")]
    [InlineData("Dyson Supersonic hair dryer")]
    public void Things_named_after_an_appliance_are_not_filed_as_one(string title) =>
        Assert.NotEqual(ResaleCategoryCatalog.AppliancesId, ResaleCategoryCatalog.Classify(Typed(title)).Id);

    [Theory]
    [InlineData("Whirlpool gas dryer")]
    [InlineData("GE Profile wall oven")]
    [InlineData("Samsung french door refrigerator")]
    public void A_real_appliance_still_is(string title) =>
        Assert.Equal(ResaleCategoryCatalog.AppliancesId, ResaleCategoryCatalog.Classify(Typed(title)).Id);

    [Fact]
    public void An_appraisal_with_no_asking_price_is_still_priced()
    {
        // Before: "This ad doesn't state a price" - true of an ad, and of every appraisal ever typed.
        var listing = Typed("Whirlpool gas dryer");
        var category = ResaleCategoryCatalog.Classify(listing);

        var valued = ResaleValuationRegistry.Default.Value(category, listing, Comps(listing.Title));

        Assert.NotNull(valued.Pricing);
        Assert.Equal(250m, valued.Pricing!.ExpectedSale);
    }

    [Fact]
    public void An_ad_with_no_price_on_it_is_still_refused()
    {
        var listing = Typed("Whirlpool gas dryer", appraisal: false);
        var category = ResaleCategoryCatalog.Classify(listing);

        Assert.Null(ResaleValuationRegistry.Default.Value(category, listing, Comps(listing.Title)).Pricing);
    }

    [Fact]
    public void An_appraisal_still_needs_comps_that_are_this_item()
    {
        var listing = Typed("Whirlpool gas dryer");
        var category = ResaleCategoryCatalog.Classify(listing);
        var comps = Comps(listing.Title);
        comps.IdentityVerified = false;

        Assert.Null(ResaleValuationRegistry.Default.Value(category, listing, comps).Pricing);
    }

    [Fact]
    public void A_vehicle_with_no_asking_price_stays_refused()
    {
        var listing = Typed("2015 Ford F-150 XLT pickup truck");
        var category = ResaleCategoryCatalog.Classify(listing);

        Assert.True(category.IsVehicle);
        Assert.Null(ResaleValuationRegistry.Default.Value(category, listing, Comps(listing.Title)).Pricing);
    }
}

// ── The repository, against a database shaped like the live failures ─────────────────────────

public sealed class AppraisalRound2Fixture : IDisposable
{
    public string WithFtsPath { get; }
    public string WithoutFtsPath { get; }

    public AppraisalRound2Fixture()
    {
        WithFtsPath = Path.Combine(Path.GetTempPath(), $"appraisal2_fts_{Guid.NewGuid():N}.db");
        WithoutFtsPath = Path.Combine(Path.GetTempPath(), $"appraisal2_nofts_{Guid.NewGuid():N}.db");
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
        var newest = new DateTime(2026, 11, 27, 0, 0, 0, DateTimeKind.Utc);
        // Rows go in oldest first, as a collector files them: the last inserted is the newest.
        void Insert(string title, decimal price, int daysAgo)
        {
            using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO SoldListings (ItemId, Title, Price, Shipping, Condition, SoldDate) VALUES (@id, @title, @price, 0, 'Pre-Owned', @sold)";
            cmd.Parameters.AddWithValue("@id", $"B{++next}");
            cmd.Parameters.AddWithValue("@title", title);
            cmd.Parameters.AddWithValue("@price", price);
            cmd.Parameters.AddWithValue("@sold", newest.AddDays(-daysAgo).ToString("yyyy-MM-ddTHH:mm:ssZ"));
            cmd.ExecuteNonQuery();
        }

        // ── An old 95T miner, with its dearer relatives collected after it and in greater number,
        // most of them not bothering to state a hashrate.
        for (var i = 0; i < 12; i++) Insert("Bitmain Antminer S19 95TH/s ASIC Bitcoin Miner Tested", 100m + i * 2, 40 - i);
        Insert("Antminer S19 95 Th Bitcoin Miner Low Power", 112m, 20);
        Insert("Bitmain Antminer S19 - 95T - Vnish OS", 108m, 18);
        Insert("Bitmain Antminer S19 90TH Bitcoin Miner", 70m, 17);
        for (var i = 0; i < 300; i++) Insert($"Bitmain Antminer S19k Pro Bitcoin Miner New #{i}", 700m + i % 40, 10);
        for (var i = 0; i < 300; i++) Insert($"Bitmain Antminer S19 XP Bitcoin Miner #{i}", 760m + i % 40, 5);
        for (var i = 0; i < 60; i++) Insert($"Bitmain Antminer S19 XP 141TH Bitcoin Miner #{i}", 780m, 3);

        // ── A PLC processor most sellers list by its part number alone.
        foreach (var price in new[] { 30m, 35m, 36m, 38m, 54m })
            Insert("Allen-Bradley 1756-L61 ControlLogix 5561 Processor Module", price, 30);
        foreach (var price in new[] { 95m, 100m, 110m, 120m, 150m, 190m, 200m, 300m, 425m })
            Insert("Allen-Bradley 1756-L61/B PLC Processor Ser B", price, 25);
        for (var i = 0; i < 8; i++) Insert("Allen-Bradley 1756-L62 ControlLogix Processor", 400m, 12);
        for (var i = 0; i < 8; i++) Insert("Allen-Bradley 1756-BA1 Battery For 1756-L61 1756-L62 ControlLogix", 15m, 11);

        // ── One pot size, written five ways, among the other sizes.
        Insert("Le Creuset Signature 5.5 Qt Round Dutch Oven Cerise", 250m, 9);
        Insert("Le Creuset 5 1/2 qt Round Dutch Oven Flame", 255m, 9);
        Insert("Le Creuset 5-1/2 Quart Dutch Oven Blue", 260m, 8);
        Insert("Le Creuset 5.5-Quart Round Dutch Oven Oyster", 265m, 8);
        Insert("Le Creuset Dutch Oven 5.5Qt Marseille", 270m, 7);
        Insert("Le Creuset Round Dutch Oven 5.5 Quarts White", 275m, 7);
        for (var i = 0; i < 20; i++) Insert($"Le Creuset 7.25 Qt Round Dutch Oven #{i}", 400m, 6);
        for (var i = 0; i < 20; i++) Insert($"Le Creuset 2 Qt Dutch Oven #{i}", 90m, 6);

        // ── A console that sells every day. Seven weeks of ordinary sales at about $330, then one
        // dear day - the newest - on which twice as many sold, half of them with extras.
        for (var day = 50; day >= 1; day--)
            for (var i = 0; i < 12; i++)
                Insert($"Microsoft Xbox Series S 512GB Console White #{day}-{i}", 300m + (day * 7 + i * 5) % 61, day);
        for (var i = 0; i < 20; i++) Insert($"Microsoft Xbox Series S 512GB Console White #bf-{i}", 420m + i, 0);
        for (var i = 0; i < 20; i++) Insert($"Microsoft Xbox Series S 512GB Console w/ 2 Controllers & Headset #bf-{i}", 470m + i, 0);
        Insert("Microsoft Xbox Series S 512GB Console White BAD HDMI", 90m, 0);
        Insert("Microsoft Xbox Series S 512GB Console White NO POWER", 80m, 0);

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
        foreach (var path in new[] { WithFtsPath, WithoutFtsPath })
            try { File.Delete(path); } catch { /* best effort */ }
    }
}

[Collection(PooledSqliteTests.Name)]
public class AppraisalRound2RepositoryTests(AppraisalRound2Fixture fixture) : IClassFixture<AppraisalRound2Fixture>
{
    private static readonly ProductNormalizer Normalizer = new(new ProductIdentityExtractor());

    // The lookup exactly as AnalyzeProductAsync (and so /api/snap) makes it.
    private static async Task<MarketplacePricingSummary> Lookup(string path, string typed)
    {
        var repo = new MarketplaceRepository(new ExternalMarketplaceDb(path), new ActionLog(),
            new LiquidityScoringService(), Normalizer, new ComparableMatcher(Normalizer));
        var target = Normalizer.Normalize(typed);
        return await repo.FindComparablesAsync(new MarketplaceLookupRequest
        {
            PartNumber = target.PartNumber, Model = target.Model, Brand = target.Brand,
            Category = target.Category, Keywords = typed, Condition = target.Condition, MaxComparables = 20,
        });
    }

    // What the price is taken from, as AnalyzeProductAsync chooses it.
    private static List<MarketplaceComparableResult> PricedFrom(MarketplacePricingSummary summary) =>
        summary.PriceSample.Count > summary.ComparableListings.Count ? summary.PriceSample : summary.ComparableListings;

    private static decimal Median(List<MarketplaceComparableResult> comps) =>
        MarketplacePricingCalculator.Median(comps.Select(c => c.SoldPrice).ToList());

    public static TheoryData<bool> BothIndexes => new() { true, false };

    private string Path(bool fts) => fts ? fixture.WithFtsPath : fixture.WithoutFtsPath;

    [Theory, MemberData(nameof(BothIndexes))]
    public async Task A_miner_is_priced_as_itself_not_as_its_dearer_relatives(bool fts)
    {
        var summary = await Lookup(Path(fts), "Bitmain Antminer S19 95TH");
        var comps = PricedFrom(summary);

        // Before: the newest "S19" rows were all S19k Pro and S19 XP, hashrate unstated, and the
        // old 95T machine came back at over $700.
        Assert.Equal(14, comps.Count);
        Assert.All(comps, c => Assert.Null(MinerIdentity.Parse("Bitmain Antminer S19 95TH")!.ExclusionFor(c.Title)));
        Assert.InRange(Median(comps), 100m, 125m);
    }

    [Theory, MemberData(nameof(BothIndexes))]
    public async Task A_part_number_finds_its_sales_whatever_else_the_title_says(bool fts)
    {
        var comps = PricedFrom(await Lookup(Path(fts), "Allen Bradley 1756-L61 ControlLogix"));

        // Before: only the five that spell out "ControlLogix", median $36.
        Assert.Equal(14, comps.Count);
        Assert.Contains(comps, c => c.Title.Contains("1756-L61/B"));
        Assert.DoesNotContain(comps, c => c.Title.Contains("L62") || c.Title.Contains("Battery"));
        Assert.InRange(Median(comps), 95m, 110m);
    }

    [Theory, MemberData(nameof(BothIndexes))]
    public async Task A_size_is_found_however_the_seller_wrote_it(bool fts)
    {
        var comps = PricedFrom(await Lookup(Path(fts), "Le Creuset 5.5 qt dutch oven"));

        Assert.Equal(6, comps.Count);
        Assert.DoesNotContain(comps, c => c.Title.Contains("7.25") || c.Title.Contains(" 2 Qt"));
    }

    [Theory, MemberData(nameof(BothIndexes))]
    public async Task A_busy_item_is_priced_from_weeks_of_sales_not_from_the_newest_twenty(bool fts)
    {
        var summary = await Lookup(Path(fts), "Xbox Series S console");

        // What is shown is unchanged: the newest twenty, which are all from the dear day.
        Assert.Equal(20, summary.ComparableListings.Count);
        Assert.Single(summary.ComparableListings.Select(c => c.SoldDate!.Value).Distinct());
        Assert.True(Median(summary.ComparableListings) > 400m);

        // What is priced from reaches back through the seven weeks before it.
        var sample = summary.PriceSample;
        Assert.True(sample.Count >= 150, $"price sample was {sample.Count}");
        var days = sample.Select(c => c.SoldDate!.Value.Date).Distinct().Count();
        Assert.True(days >= 30, $"price sample covered {days} days");
        Assert.InRange(Median(sample), 310m, 350m);

        // ...without the ones sold with extras for more, or the broken ones.
        Assert.DoesNotContain(sample, c => c.Title.Contains("2 Controllers"));
        Assert.DoesNotContain(sample, c => c.Title.Contains("BAD HDMI") || c.Title.Contains("NO POWER"));
    }

    [Theory, MemberData(nameof(BothIndexes))]
    public async Task A_thin_item_is_priced_from_everything_there_is(bool fts)
    {
        // Six sales: nothing wider to sample, so the price set is the set shown.
        var summary = await Lookup(Path(fts), "Le Creuset 5.5 qt dutch oven");
        Assert.Empty(summary.PriceSample);
        Assert.Equal(6, summary.ComparableListings.Count);
    }
}
