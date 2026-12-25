using System.Globalization;
using System.Net;
using System.Text.Json;
using ING_eBay_AutoLister.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;

namespace ING_eBay_AutoLister.Services;

// ── One item on eBay and on Amazon must not sell twice ────────────────────────────────────────
//
// Five parts:
//
//   1. The decision (StockSyncDecision.Decide). Pure: a sale on one marketplace and the linked
//      listing on the other go in, the quantity the other side should become comes out.
//
//   2. The record (AmazonSalesStore): which Amazon SKU came from which eBay listing or draft,
//      the Amazon orders that were read, what the sync decided about each sale, and the switch.
//
//   3. Reading Amazon orders (AmazonSalesService). Orders API v0 getOrders and getOrderItems,
//      read only, the last 30 days, at most one request every two seconds, stopped by a 429.
//      Kept from an order: its id, date and status; from a line: its id, SKU, quantity and item
//      price. Nothing about the buyer is read out of Amazon's answer, so nothing about the buyer
//      can be stored.
//
//   4. The sync run (StockSyncService). An Amazon sale lowers or ends the linked eBay listing;
//      an eBay sale (a row the earnings import already wrote) lowers the linked Amazon quantity.
//      Both are real writes, so both only happen when the seller has turned on "Keep eBay and
//      Amazon stock in step". The switch is off until they do. With it off a sale is still
//      recorded, with the note that nothing was changed.
//
//   5. The routes. All owner-only on the hosted build.
//
// Each sale is decided once. A change that failed is not sent again by itself: after a failure it
// is not known whether the other side took it, and sending it twice would take stock off twice.

// ── 1. The decision ───────────────────────────────────────────────────────────────────────────

/// <param name="SoldOn"><c>ebay</c> or <c>amazon</c>.</param>
/// <param name="Quantity">How many were bought in this sale.</param>
/// <param name="Cancelled">The order was cancelled, so nothing left the shelf.</param>
public sealed record StockSale(string SoldOn, int Quantity, bool Cancelled);

/// <summary>The same item on the other marketplace, as last known.</summary>
/// <param name="ListedOn"><c>ebay</c> or <c>amazon</c>.</param>
/// <param name="Quantity">What that listing has for sale now. Null when nobody has said.</param>
/// <param name="Active">False when that listing has ended or is being removed.</param>
public sealed record LinkedStock(string ListedOn, int? Quantity, bool Active);

/// <param name="Action"><c>none</c>, <c>set_quantity</c> or <c>end</c>.</param>
/// <param name="NewQuantity">The quantity the other listing should have. Null when nothing changes.</param>
/// <param name="Reason">Why, as one word. See the constants on <see cref="StockSyncDecision"/>.</param>
public sealed record StockDecision(string Action, int? NewQuantity, string Reason);

public static class StockSyncDecision
{
    public const string Ebay = "ebay";
    public const string Amazon = "amazon";

    public const string None = "none";
    public const string SetQuantity = "set_quantity";
    public const string End = "end";

    public const string Unlinked = "unlinked";
    public const string Cancelled = "cancelled";
    public const string NothingSold = "nothing_sold";
    public const string SameMarketplace = "same_marketplace";
    public const string AlreadyOutOfStock = "already_out_of_stock";
    public const string QuantityUnknown = "quantity_unknown";
    public const string Lowered = "lowered";
    public const string SoldOut = "sold_out";

    /// <summary>
    /// Given a sale on one marketplace and the linked listing on the other, what the other side
    /// should become.
    /// </summary>
    /// <remarks>
    /// Nothing is guessed. A listing whose quantity is not known is left alone rather than set to
    /// a number worked out from one that was never read. The last unit sold ends an eBay listing
    /// (a fixed-price listing with nothing for sale is an ended one) and sets an Amazon quantity
    /// to zero (the offer stays, with nothing to buy).
    /// </remarks>
    public static StockDecision Decide(StockSale sale, LinkedStock? other)
    {
        ArgumentNullException.ThrowIfNull(sale);

        if (other is null) return new(None, null, Unlinked);
        if (sale.Cancelled) return new(None, null, Cancelled);
        if (sale.Quantity <= 0) return new(None, null, NothingSold);
        if (string.Equals(sale.SoldOn, other.ListedOn, StringComparison.OrdinalIgnoreCase)) return new(None, null, SameMarketplace);
        if (!other.Active || other.Quantity is <= 0) return new(None, null, AlreadyOutOfStock);
        if (other.Quantity is not { } has) return new(None, null, QuantityUnknown);

        var left = Math.Max(0, has - sale.Quantity);
        if (left > 0) return new(SetQuantity, left, Lowered);

        return string.Equals(other.ListedOn, Ebay, StringComparison.OrdinalIgnoreCase)
            ? new(End, 0, SoldOut)
            : new(SetQuantity, 0, SoldOut);
    }
}

// ── 2. The record ─────────────────────────────────────────────────────────────────────────────

/// <summary>An Amazon SKU and the eBay listing or draft it was made from.</summary>
/// <param name="EbayItemId">The eBay item number. Empty until the draft is on eBay and its number is known.</param>
/// <param name="DraftKey">The app's key for the draft the Amazon submission was made from. May be empty.</param>
public sealed record AmazonEbayLink(string Sku, string EbayItemId, string DraftKey, string CreatedAt);

/// <summary>One line of an Amazon order, with the order's date and status.</summary>
/// <param name="Status">Amazon's own word: Pending, Unshipped, Shipped, Canceled and so on.</param>
/// <param name="ItemPrice">Amazon's ItemPrice for the line (the whole quantity). Null while Amazon gives none, as on a pending order.</param>
public sealed record AmazonSale(
    string OrderId, string OrderItemId, string PurchasedAt, string Status, string Sku, int Quantity, decimal? ItemPrice, string Currency)
{
    public bool Cancelled => Status.Equals("Canceled", StringComparison.OrdinalIgnoreCase) ||
                             Status.Equals("Cancelled", StringComparison.OrdinalIgnoreCase);

    public bool Pending => Status.StartsWith("Pending", StringComparison.OrdinalIgnoreCase);
}

/// <summary>What the sync decided about one sale, and what became of it.</summary>
/// <param name="Source">Where it sold: <c>amazon</c> or <c>ebay</c>.</param>
/// <param name="Outcome">
/// <c>sent</c> (the other side was changed, or Amazon accepted the change), <c>off</c> (the switch
/// was off, nothing was changed), <c>none</c> (nothing needed changing) or <c>failed</c>.
/// </param>
public sealed record StockSyncEvent(
    string Source, string OrderId, string LineId, string Sku, string EbayItemId, int SoldQuantity,
    string Action, int? NewQuantity, string Outcome, string Reason, string Detail, string At);

/// <summary>
/// Tables <c>amazon_ebay_links</c>, <c>amazon_orders</c>, <c>amazon_order_lines</c>,
/// <c>stock_sync_events</c> and <c>amazon_sync_state</c> in the app database.
/// </summary>
/// <remarks>
/// Additive: <c>CREATE TABLE IF NOT EXISTS</c> only, no existing table is changed. Every table has
/// a <c>user_id</c> column, so deleting an account removes its rows (see <see cref="AccountDeletion"/>).
/// There is no column for a buyer's name, address, email or phone, by design.
/// </remarks>
public sealed class AmazonSalesStore
{
    /// <summary>The most sales one answer carries. Newest first.</summary>
    public const int MaxListed = 200;

    /// <summary>Orders older than this are deleted when new ones are read.</summary>
    public const int KeepDays = 90;

    private readonly string _databasePath;
    private readonly object _gate = new();

    public Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.UtcNow;

    public AmazonSalesStore(ListingDatabase database) : this(database.DatabasePath) { }

    public AmazonSalesStore(string databasePath)
    {
        _databasePath = databasePath;

        using var connection = Open();
        using var create = connection.CreateCommand();
        create.CommandText = """
            CREATE TABLE IF NOT EXISTS amazon_ebay_links (
                user_id      INTEGER NOT NULL,
                sku          TEXT    NOT NULL,
                ebay_item_id TEXT    NOT NULL DEFAULT '',
                draft_key    TEXT    NOT NULL DEFAULT '',
                created_at   TEXT    NOT NULL,
                PRIMARY KEY (user_id, sku)
            );
            CREATE TABLE IF NOT EXISTS amazon_orders (
                user_id      INTEGER NOT NULL,
                order_id     TEXT    NOT NULL,
                purchased_at TEXT    NOT NULL DEFAULT '',
                status       TEXT    NOT NULL DEFAULT '',
                items_status TEXT    NOT NULL DEFAULT '',
                seen_at      TEXT    NOT NULL DEFAULT '',
                PRIMARY KEY (user_id, order_id)
            );
            CREATE TABLE IF NOT EXISTS amazon_order_lines (
                user_id       INTEGER NOT NULL,
                order_id      TEXT    NOT NULL,
                order_item_id TEXT    NOT NULL,
                sku           TEXT    NOT NULL DEFAULT '',
                quantity      INTEGER NOT NULL DEFAULT 0,
                item_price    TEXT    NOT NULL DEFAULT '',
                currency      TEXT    NOT NULL DEFAULT '',
                PRIMARY KEY (user_id, order_id, order_item_id)
            );
            CREATE TABLE IF NOT EXISTS stock_sync_events (
                user_id       INTEGER NOT NULL,
                source        TEXT    NOT NULL,
                order_id      TEXT    NOT NULL,
                line_id       TEXT    NOT NULL,
                sku           TEXT    NOT NULL,
                ebay_item_id  TEXT    NOT NULL DEFAULT '',
                sold_quantity INTEGER NOT NULL DEFAULT 0,
                action        TEXT    NOT NULL DEFAULT '',
                new_quantity  INTEGER NULL,
                outcome       TEXT    NOT NULL DEFAULT '',
                reason        TEXT    NOT NULL DEFAULT '',
                detail        TEXT    NOT NULL DEFAULT '',
                at            TEXT    NOT NULL,
                PRIMARY KEY (user_id, source, order_id, line_id, sku)
            );
            CREATE TABLE IF NOT EXISTS amazon_sync_state (
                user_id        INTEGER NOT NULL PRIMARY KEY,
                enabled        INTEGER NOT NULL DEFAULT 0,
                enabled_at     TEXT    NOT NULL DEFAULT '',
                orders_read_at TEXT    NOT NULL DEFAULT ''
            );
            """;
        create.ExecuteNonQuery();
    }

    public static string Stamp(DateTimeOffset at) =>
        at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private string Now() => Stamp(Clock());

    // ── Links ────────────────────────────────────────────────────────────────

    /// <summary>An eBay item number as eBay writes one: digits only. Anything else is treated as not given.</summary>
    public static string CleanEbayItemId(string? value)
    {
        var text = (value ?? "").Trim();
        return text.Length is >= 9 and <= 19 && text.All(char.IsAsciiDigit) ? text : "";
    }

    /// <summary>The app's draft key: letters, digits, dot, dash, underscore and colon, at most 120.</summary>
    public static string CleanDraftKey(string? value)
    {
        var text = (value ?? "").Trim();
        return text.Length is > 0 and <= 120 && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or ':') ? text : "";
    }

    /// <summary>
    /// Records where an Amazon SKU came from. Does nothing when neither an eBay item nor a draft
    /// was named. A value that is given replaces the recorded one; a blank one leaves it alone.
    /// </summary>
    public bool NoteLink(long userId, string? sku, string? ebayItemId, string? draftKey)
    {
        var key = (sku ?? "").Trim();
        var item = CleanEbayItemId(ebayItemId);
        var draft = CleanDraftKey(draftKey);
        if (key.Length == 0 || item.Length == 0 && draft.Length == 0) return false;

        lock (_gate)
        {
            using var connection = Open();
            using var write = connection.CreateCommand();
            write.CommandText = """
                INSERT INTO amazon_ebay_links (user_id, sku, ebay_item_id, draft_key, created_at)
                VALUES (@user, @sku, @item, @draft, @at)
                ON CONFLICT(user_id, sku) DO UPDATE SET
                    ebay_item_id = CASE WHEN excluded.ebay_item_id <> '' THEN excluded.ebay_item_id ELSE ebay_item_id END,
                    draft_key    = CASE WHEN excluded.draft_key    <> '' THEN excluded.draft_key    ELSE draft_key    END;
                """;
            write.Parameters.AddWithValue("@user", userId);
            write.Parameters.AddWithValue("@sku", key);
            write.Parameters.AddWithValue("@item", item);
            write.Parameters.AddWithValue("@draft", draft);
            write.Parameters.AddWithValue("@at", Now());
            write.ExecuteNonQuery();
            return true;
        }
    }

    /// <summary>The draft went up on eBay: its item number is written onto every link made from that draft that has none yet.</summary>
    public int AttachEbayItem(long userId, string? draftKey, string? ebayItemId)
    {
        var draft = CleanDraftKey(draftKey);
        var item = CleanEbayItemId(ebayItemId);
        if (draft.Length == 0 || item.Length == 0) return 0;

        lock (_gate)
        {
            using var connection = Open();
            using var write = connection.CreateCommand();
            write.CommandText = """
                UPDATE amazon_ebay_links SET ebay_item_id = @item
                WHERE user_id = @user AND draft_key = @draft AND ebay_item_id = '';
                """;
            write.Parameters.AddWithValue("@item", item);
            write.Parameters.AddWithValue("@user", userId);
            write.Parameters.AddWithValue("@draft", draft);
            return write.ExecuteNonQuery();
        }
    }

    public List<AmazonEbayLink> Links(long userId)
    {
        lock (_gate)
        {
            using var connection = Open();
            using var read = connection.CreateCommand();
            read.CommandText = """
                SELECT sku, ebay_item_id, draft_key, created_at FROM amazon_ebay_links
                WHERE user_id = @user ORDER BY created_at DESC, sku ASC;
                """;
            read.Parameters.AddWithValue("@user", userId);

            var rows = new List<AmazonEbayLink>();
            using var reader = read.ExecuteReader();
            while (reader.Read()) rows.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
            return rows;
        }
    }

    // ── Amazon orders ────────────────────────────────────────────────────────

    /// <summary>An order Amazon listed: its id, date and status. A later status replaces the earlier one.</summary>
    public void NoteOrder(long userId, AmazonOrderHeader order)
    {
        lock (_gate)
        {
            using var connection = Open();
            using var write = connection.CreateCommand();
            write.CommandText = """
                INSERT INTO amazon_orders (user_id, order_id, purchased_at, status, seen_at)
                VALUES (@user, @order, @purchased, @status, @at)
                ON CONFLICT(user_id, order_id) DO UPDATE SET
                    purchased_at = CASE WHEN excluded.purchased_at <> '' THEN excluded.purchased_at ELSE purchased_at END,
                    status = excluded.status, seen_at = excluded.seen_at;
                """;
            write.Parameters.AddWithValue("@user", userId);
            write.Parameters.AddWithValue("@order", order.OrderId);
            write.Parameters.AddWithValue("@purchased", order.PurchasedAt);
            write.Parameters.AddWithValue("@status", order.Status);
            write.Parameters.AddWithValue("@at", Now());
            write.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Orders whose lines have not been read, or were read while the order was pending (Amazon
    /// gives no price then) and are not pending any more. A cancelled order nobody read is skipped:
    /// nothing was sold. Newest first.
    /// </summary>
    public List<AmazonOrderHeader> OrdersNeedingItems(long userId)
    {
        lock (_gate)
        {
            using var connection = Open();
            using var read = connection.CreateCommand();
            read.CommandText = """
                SELECT order_id, purchased_at, status FROM amazon_orders
                WHERE user_id = @user
                  AND ( (items_status = '' AND status NOT IN ('Canceled', 'Cancelled'))
                     OR (items_status LIKE 'Pending%' AND status NOT LIKE 'Pending%' AND status NOT IN ('Canceled', 'Cancelled')) )
                ORDER BY purchased_at DESC, order_id ASC;
                """;
            read.Parameters.AddWithValue("@user", userId);

            var rows = new List<AmazonOrderHeader>();
            using var reader = read.ExecuteReader();
            while (reader.Read()) rows.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
            return rows;
        }
    }

    /// <summary>The lines of one order, as read while the order had <paramref name="statusWhenRead"/>.</summary>
    public void NoteLines(long userId, string orderId, IReadOnlyList<AmazonOrderLine> lines, string statusWhenRead)
    {
        lock (_gate)
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction();

            foreach (var line in lines)
            {
                using var write = connection.CreateCommand();
                write.Transaction = transaction;
                write.CommandText = """
                    INSERT INTO amazon_order_lines (user_id, order_id, order_item_id, sku, quantity, item_price, currency)
                    VALUES (@user, @order, @item, @sku, @quantity, @price, @currency)
                    ON CONFLICT(user_id, order_id, order_item_id) DO UPDATE SET
                        sku = excluded.sku, quantity = excluded.quantity,
                        item_price = CASE WHEN excluded.item_price <> '' THEN excluded.item_price ELSE item_price END,
                        currency   = CASE WHEN excluded.currency   <> '' THEN excluded.currency   ELSE currency   END;
                    """;
                write.Parameters.AddWithValue("@user", userId);
                write.Parameters.AddWithValue("@order", orderId);
                write.Parameters.AddWithValue("@item", line.OrderItemId);
                write.Parameters.AddWithValue("@sku", line.Sku);
                write.Parameters.AddWithValue("@quantity", line.Quantity);
                write.Parameters.AddWithValue("@price", AmazonListingStore.Money(line.ItemPrice));
                write.Parameters.AddWithValue("@currency", line.Currency);
                write.ExecuteNonQuery();
            }

            using var mark = connection.CreateCommand();
            mark.Transaction = transaction;
            mark.CommandText = "UPDATE amazon_orders SET items_status = @status WHERE user_id = @user AND order_id = @order;";
            mark.Parameters.AddWithValue("@status", statusWhenRead.Length > 0 ? statusWhenRead : "read");
            mark.Parameters.AddWithValue("@user", userId);
            mark.Parameters.AddWithValue("@order", orderId);
            mark.ExecuteNonQuery();

            transaction.Commit();
        }
    }

    /// <summary>This user's Amazon order lines from the last <paramref name="days"/> days, newest first.</summary>
    public List<AmazonSale> Sales(long userId, int days = AmazonSalesService.WindowDays)
    {
        lock (_gate)
        {
            using var connection = Open();
            using var read = connection.CreateCommand();
            read.CommandText = $"""
                SELECT o.order_id, l.order_item_id, o.purchased_at, o.status, l.sku, l.quantity, l.item_price, l.currency
                FROM amazon_order_lines l
                JOIN amazon_orders o ON o.user_id = l.user_id AND o.order_id = l.order_id
                WHERE l.user_id = @user AND o.purchased_at >= @since
                ORDER BY o.purchased_at DESC, o.order_id ASC, l.order_item_id ASC LIMIT {MaxListed};
                """;
            read.Parameters.AddWithValue("@user", userId);
            read.Parameters.AddWithValue("@since", Stamp(Clock().AddDays(-days)));

            var rows = new List<AmazonSale>();
            using var reader = read.ExecuteReader();
            while (reader.Read())
                rows.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                    reader.GetInt32(5),
                    decimal.TryParse(reader.GetString(6), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var price) ? price : null,
                    reader.GetString(7)));
            return rows;
        }
    }

    /// <summary>Deletes orders, and their lines, bought more than <see cref="KeepDays"/> days ago.</summary>
    public void Prune(long userId)
    {
        lock (_gate)
        {
            using var connection = Open();
            using var write = connection.CreateCommand();
            write.CommandText = """
                DELETE FROM amazon_order_lines WHERE user_id = @user AND order_id IN
                    (SELECT order_id FROM amazon_orders WHERE user_id = @user AND purchased_at <> '' AND purchased_at < @before);
                DELETE FROM amazon_orders WHERE user_id = @user AND purchased_at <> '' AND purchased_at < @before;
                """;
            write.Parameters.AddWithValue("@user", userId);
            write.Parameters.AddWithValue("@before", Stamp(Clock().AddDays(-KeepDays)));
            write.ExecuteNonQuery();
        }
    }

    // ── What the sync did ────────────────────────────────────────────────────

    public bool HasEvent(long userId, string source, string orderId, string lineId, string sku)
    {
        lock (_gate)
        {
            using var connection = Open();
            using var read = connection.CreateCommand();
            read.CommandText = """
                SELECT 1 FROM stock_sync_events
                WHERE user_id = @user AND source = @source AND order_id = @order AND line_id = @line AND sku = @sku LIMIT 1;
                """;
            read.Parameters.AddWithValue("@user", userId);
            read.Parameters.AddWithValue("@source", source);
            read.Parameters.AddWithValue("@order", orderId);
            read.Parameters.AddWithValue("@line", lineId);
            read.Parameters.AddWithValue("@sku", sku);
            return read.ExecuteScalar() is not null;
        }
    }

    /// <summary>Records a decision. The first one for a sale stands: a second is ignored.</summary>
    public bool NoteEvent(long userId, StockSyncEvent e)
    {
        lock (_gate)
        {
            using var connection = Open();
            using var write = connection.CreateCommand();
            write.CommandText = """
                INSERT OR IGNORE INTO stock_sync_events
                    (user_id, source, order_id, line_id, sku, ebay_item_id, sold_quantity, action, new_quantity, outcome, reason, detail, at)
                VALUES (@user, @source, @order, @line, @sku, @item, @sold, @action, @new, @outcome, @reason, @detail, @at);
                """;
            write.Parameters.AddWithValue("@user", userId);
            write.Parameters.AddWithValue("@source", e.Source);
            write.Parameters.AddWithValue("@order", e.OrderId);
            write.Parameters.AddWithValue("@line", e.LineId);
            write.Parameters.AddWithValue("@sku", e.Sku);
            write.Parameters.AddWithValue("@item", e.EbayItemId);
            write.Parameters.AddWithValue("@sold", e.SoldQuantity);
            write.Parameters.AddWithValue("@action", e.Action);
            write.Parameters.AddWithValue("@new", e.NewQuantity is { } n ? n : DBNull.Value);
            write.Parameters.AddWithValue("@outcome", e.Outcome);
            write.Parameters.AddWithValue("@reason", e.Reason);
            write.Parameters.AddWithValue("@detail", e.Detail.Length <= 300 ? e.Detail : e.Detail[..300]);
            write.Parameters.AddWithValue("@at", e.At.Length > 0 ? e.At : Now());
            return write.ExecuteNonQuery() > 0;
        }
    }

    /// <summary>The newest decisions, at most <see cref="MaxListed"/>.</summary>
    public List<StockSyncEvent> Events(long userId)
    {
        lock (_gate)
        {
            using var connection = Open();
            using var read = connection.CreateCommand();
            read.CommandText = $"""
                SELECT source, order_id, line_id, sku, ebay_item_id, sold_quantity, action, new_quantity, outcome, reason, detail, at
                FROM stock_sync_events WHERE user_id = @user ORDER BY at DESC, order_id ASC, line_id ASC LIMIT {MaxListed};
                """;
            read.Parameters.AddWithValue("@user", userId);

            var rows = new List<StockSyncEvent>();
            using var reader = read.ExecuteReader();
            while (reader.Read())
                rows.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                    reader.GetInt32(5), reader.GetString(6), reader.IsDBNull(7) ? null : reader.GetInt32(7), reader.GetString(8),
                    reader.GetString(9), reader.GetString(10), reader.GetString(11)));
            return rows;
        }
    }

    // ── The switch ───────────────────────────────────────────────────────────

    /// <summary>"Keep eBay and Amazon stock in step". Off until the seller turns it on.</summary>
    public bool SyncEnabled(long userId) => State(userId).Enabled;

    public string OrdersReadAt(long userId) => State(userId).OrdersReadAt;

    public void SetSyncEnabled(long userId, bool enabled) =>
        Write(userId, "enabled = @value, enabled_at = @at", enabled ? 1 : 0);

    public void NoteOrdersRead(long userId) =>
        Write(userId, "orders_read_at = @at", 0);

    private (bool Enabled, string OrdersReadAt) State(long userId)
    {
        lock (_gate)
        {
            using var connection = Open();
            using var read = connection.CreateCommand();
            read.CommandText = "SELECT enabled, orders_read_at FROM amazon_sync_state WHERE user_id = @user;";
            read.Parameters.AddWithValue("@user", userId);
            using var reader = read.ExecuteReader();
            return reader.Read() ? (reader.GetInt32(0) == 1, reader.GetString(1)) : (false, "");
        }
    }

    private void Write(long userId, string assignment, int value)
    {
        lock (_gate)
        {
            using var connection = Open();
            using var write = connection.CreateCommand();
            write.CommandText = $"""
                INSERT OR IGNORE INTO amazon_sync_state (user_id) VALUES (@user);
                UPDATE amazon_sync_state SET {assignment} WHERE user_id = @user;
                """;
            write.Parameters.AddWithValue("@user", userId);
            write.Parameters.AddWithValue("@value", value);
            write.Parameters.AddWithValue("@at", Now());
            write.ExecuteNonQuery();
        }
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _databasePath }.ToString());
        connection.Open();
        return connection;
    }
}

// ── 3. Reading Amazon orders ──────────────────────────────────────────────────────────────────

public sealed record AmazonOrderHeader(string OrderId, string PurchasedAt, string Status);

public sealed record AmazonOrderLine(string OrderItemId, string Sku, int Quantity, decimal? ItemPrice, string Currency);

/// <summary>
/// Paths and parsing for Orders API v0. Pure.
/// </summary>
/// <remarks>
/// Names are from Amazon's published model (selling-partner-api-models, ordersV0.json, read
/// 2026-12-22): <c>GET /orders/v0/orders</c> with <c>MarketplaceIds</c> (required) and
/// <c>CreatedAfter</c>, answer <c>payload.Orders[]</c> and <c>payload.NextToken</c>;
/// <c>GET /orders/v0/orders/{orderId}/orderItems</c>, answer <c>payload.OrderItems[]</c>. Amazon's
/// model marks v0 deprecated in favour of v2026-01-01; no end date is given there.
/// <para>
/// Only the fields named here are read. <c>BuyerInfo</c>, <c>ShippingAddress</c> and every other
/// part of Amazon's answer are never looked at, so they cannot reach the database or a reply.
/// </para>
/// </remarks>
public static class AmazonOrdersRead
{
    public const string OrdersRoot = "/orders/v0/orders";

    /// <summary>Amazon's largest page.</summary>
    public const int PageSize = 100;

    public static string OrdersPath(string marketplaceId, DateTimeOffset createdAfter) =>
        $"{OrdersRoot}?MarketplaceIds={Uri.EscapeDataString(marketplaceId ?? "")}" +
        $"&CreatedAfter={Uri.EscapeDataString(AmazonSalesStore.Stamp(createdAfter))}" +
        $"&MaxResultsPerPage={PageSize}";

    public static string OrdersNextPath(string marketplaceId, string nextToken) =>
        $"{OrdersRoot}?MarketplaceIds={Uri.EscapeDataString(marketplaceId ?? "")}&NextToken={Uri.EscapeDataString(nextToken)}";

    public static string ItemsPath(string orderId, string nextToken = "") =>
        $"{OrdersRoot}/{Uri.EscapeDataString(orderId)}/orderItems" +
        (nextToken.Length > 0 ? $"?NextToken={Uri.EscapeDataString(nextToken)}" : "");

    /// <summary>The orders of a getOrders answer and its NextToken, or null when the body is not one.</summary>
    public static (List<AmazonOrderHeader> Orders, string NextToken)? Orders(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (Payload(doc.RootElement) is not { } payload ||
                !payload.TryGetProperty("Orders", out var list) || list.ValueKind != JsonValueKind.Array)
                return null;

            var orders = new List<AmazonOrderHeader>();
            foreach (var order in list.EnumerateArray())
            {
                if (order.ValueKind != JsonValueKind.Object) continue;
                var id = AmazonIssueReader.Str(order, "AmazonOrderId");
                if (id.Length == 0 || id.Length > 40) continue;
                orders.Add(new(id, Date(AmazonIssueReader.Str(order, "PurchaseDate")), Word(AmazonIssueReader.Str(order, "OrderStatus"))));
            }
            return (orders, AmazonIssueReader.Str(payload, "NextToken"));
        }
        catch (JsonException) { return null; }
    }

    /// <summary>The lines of a getOrderItems answer and its NextToken, or null when the body is not one.</summary>
    public static (List<AmazonOrderLine> Items, string NextToken)? Items(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (Payload(doc.RootElement) is not { } payload ||
                !payload.TryGetProperty("OrderItems", out var list) || list.ValueKind != JsonValueKind.Array)
                return null;

            var lines = new List<AmazonOrderLine>();
            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var id = AmazonIssueReader.Str(item, "OrderItemId");
                if (id.Length == 0 || id.Length > 40) continue;

                var quantity = item.TryGetProperty("QuantityOrdered", out var q) && q.ValueKind == JsonValueKind.Number && q.TryGetInt32(out var n)
                    ? Math.Max(0, n) : 0;

                decimal? price = null;
                var currency = "";
                if (item.TryGetProperty("ItemPrice", out var money) && money.ValueKind == JsonValueKind.Object)
                {
                    price = Amount(money);
                    currency = Word(AmazonIssueReader.Str(money, "CurrencyCode"));
                }

                var sku = AmazonIssueReader.Str(item, "SellerSKU");
                lines.Add(new(id, sku.Length <= 60 ? sku : sku[..60], quantity, price, currency));
            }
            return (lines, AmazonIssueReader.Str(payload, "NextToken"));
        }
        catch (JsonException) { return null; }
    }

    private static JsonElement? Payload(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        return root.TryGetProperty("payload", out var payload) && payload.ValueKind == JsonValueKind.Object ? payload : root;
    }

    /// <summary>Amazon writes a money amount as a string. A number is read too.</summary>
    private static decimal? Amount(JsonElement money)
    {
        if (!money.TryGetProperty("Amount", out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number)) return number >= 0m ? number : null;
        return value.ValueKind == JsonValueKind.String &&
               decimal.TryParse(value.GetString(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var parsed) && parsed >= 0m
            ? parsed : null;
    }

    /// <summary>Amazon's date as a UTC stamp, so dates compare as text. Empty when it does not parse.</summary>
    private static string Date(string text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
            ? AmazonSalesStore.Stamp(at) : "";

    /// <summary>A status or currency word: letters only, at most 30. Anything else is dropped.</summary>
    private static string Word(string text) =>
        text.Length is > 0 and <= 30 && text.All(char.IsAsciiLetter) ? text : "";
}

/// <param name="Status">
/// <c>ok</c>, <c>partial</c> (stopped early, or more order lines are left to read),
/// <c>unavailable</c>, <c>not_allowed</c> (Amazon refused: the application has no role that covers
/// orders) or <c>not_configured</c>.
/// </param>
public sealed record AmazonSalesRead(string Status, string Message, int OrdersSeen, int OrdersRead, int Remaining);

public sealed class AmazonSalesService(AmazonService amazon, AmazonSalesStore store, ActionLog log)
{
    /// <summary>How far back orders are read.</summary>
    public const int WindowDays = 30;

    /// <summary>The pause between two requests to Amazon: at most one every two seconds.</summary>
    public static readonly TimeSpan Pace = TimeSpan.FromSeconds(2);

    /// <summary>The most pages of orders one read asks for (100 orders a page).</summary>
    public const int MaxOrderPages = 3;

    /// <summary>The most orders whose lines one read asks for. The rest are read next time.</summary>
    public const int MaxOrdersRead = 10;

    /// <summary>How the pause is taken. Replaced in tests.</summary>
    public Func<TimeSpan, CancellationToken, Task> Wait { get; set; } = Task.Delay;

    public AmazonSalesStore Store => store;

    /// <summary>Reads the last 30 days of orders into the record. Reads only; one request at a time; no retry.</summary>
    public async Task<AmazonSalesRead> ReadAsync(long userId, CancellationToken ct = default)
    {
        var options = amazon.Options;
        if (options.CallProblem is { } problem)
            return new("not_configured", "Amazon orders could not be read. " + problem.Reason, 0, 0, 0);

        var marketplace = options.MarketplaceId.Trim();
        var seen = 0;
        var read = 0;
        var stopped = "";
        var refused = false;
        var asked = 0;

        async Task PauseAsync() { if (asked++ > 0) await Wait(Pace, ct); }

        try
        {
            // 1. getOrders, newest window first, a page at a time.
            var path = AmazonOrdersRead.OrdersPath(marketplace, store.Clock().AddDays(-WindowDays));
            for (var page = 0; page < MaxOrderPages && path.Length > 0; page++)
            {
                await PauseAsync();
                using var response = await amazon.SendAsync(HttpMethod.Get, path, cancellationToken: ct);
                var body = await response.Content.ReadAsStringAsync(ct);

                if (Stop(response.StatusCode, "orders") is { } why) { stopped = why; refused = response.StatusCode == HttpStatusCode.Forbidden; break; }
                if (AmazonOrdersRead.Orders(body) is not { } answer) { stopped = "Amazon's answer about orders could not be read."; break; }

                foreach (var order in answer.Orders) store.NoteOrder(userId, order);
                seen += answer.Orders.Count;
                path = answer.NextToken.Length > 0 ? AmazonOrdersRead.OrdersNextPath(marketplace, answer.NextToken) : "";
            }

            // 2. getOrderItems for the orders whose lines are not on record yet.
            if (stopped.Length == 0)
            {
                foreach (var order in store.OrdersNeedingItems(userId).Take(MaxOrdersRead))
                {
                    var lines = new List<AmazonOrderLine>();
                    var token = "";
                    var complete = false;

                    for (var page = 0; page < 3; page++)
                    {
                        await PauseAsync();
                        using var response = await amazon.SendAsync(HttpMethod.Get, AmazonOrdersRead.ItemsPath(order.OrderId, token), cancellationToken: ct);
                        var body = await response.Content.ReadAsStringAsync(ct);

                        if (Stop(response.StatusCode, "order items") is { } why) { stopped = why; refused = response.StatusCode == HttpStatusCode.Forbidden; break; }
                        if (AmazonOrdersRead.Items(body) is not { } answer) { stopped = "Amazon's answer about an order's items could not be read."; break; }

                        lines.AddRange(answer.Items);
                        token = answer.NextToken;
                        if (token.Length == 0) { complete = true; break; }
                    }

                    if (stopped.Length > 0) break;
                    if (!complete) continue;   // more than three pages of lines: left for a later read

                    store.NoteLines(userId, order.OrderId, lines, order.Status);
                    read++;
                }
            }

            store.Prune(userId);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException or AmazonTokenException ||
                                   ex is TaskCanceledException && !ct.IsCancellationRequested)
        {
            // The type only: a message here can quote a URL.
            log.Add("Warning", "Amazon orders read failed", ex.GetType().Name);
            stopped = "Amazon could not be reached.";
        }

        var remaining = store.OrdersNeedingItems(userId).Count;

        if (stopped.Length > 0)
        {
            var status = refused ? "not_allowed" : seen == 0 && read == 0 ? "unavailable" : "partial";
            return new(status, stopped + " Sales already on record are shown.", seen, read, remaining);
        }

        store.NoteOrdersRead(userId);
        return remaining > 0
            ? new("partial", $"{remaining} more order{(remaining == 1 ? "" : "s")} to read. Refresh again in a moment.", seen, read, remaining)
            : new("ok", "", seen, read, 0);
    }

    private string? Stop(HttpStatusCode status, string what)
    {
        if (status == HttpStatusCode.OK) return null;

        log.Add("Warning", $"Amazon {what} read stopped", $"HTTP {(int)status}");
        return status switch
        {
            HttpStatusCode.TooManyRequests => "Amazon is limiting requests right now.",
            HttpStatusCode.Forbidden       => "Amazon refused to show orders to this application. Its Amazon roles may not include orders.",
            _                              => $"Amazon did not answer about {what} (HTTP {(int)status}).",
        };
    }
}

// ── 4. The sync run ───────────────────────────────────────────────────────────────────────────

/// <summary>An active eBay listing: what it has for sale, and its price (eBay's quantity change is sent with the price).</summary>
public sealed record EbayStock(string ItemId, int Quantity, decimal Price);

/// <summary>The eBay half of the sync. Real in production, a stand-in in every test.</summary>
public interface IStockSyncEbay
{
    /// <summary>The seller's active listings by item number. An item that is not here has ended.</summary>
    Task<IReadOnlyDictionary<string, EbayStock>> ActiveAsync(CancellationToken ct);

    Task SetQuantityAsync(EbayStock listing, int quantity);

    Task EndAsync(string itemId);
}

/// <summary>eBay through the engine's own <see cref="EbayService"/>, as whoever is signed in on this request.</summary>
public sealed class EbayStockSync(EbayService ebay) : IStockSyncEbay
{
    public async Task<IReadOnlyDictionary<string, EbayStock>> ActiveAsync(CancellationToken ct)
    {
        var active = new Dictionary<string, EbayStock>(StringComparer.Ordinal);
        foreach (var listing in await ebay.GetListingsAsync())
            if (listing.ListingId.Length > 0)
                active[listing.ListingId] = new(listing.ListingId, listing.Quantity, listing.Price);
        return active;
    }

    public Task SetQuantityAsync(EbayStock listing, int quantity) =>
        ebay.ReviseInventoryStatusAsync(listing.ItemId, listing.Price, quantity);

    public Task EndAsync(string itemId) => ebay.EndFixedPriceItemAsync(itemId);
}

public sealed class StockSyncService(
    AmazonSalesStore store, AmazonListingStore listings, AmazonListingsService amazonListings, IStockSyncEbay ebay, ActionLog log)
{
    public const string Sent = "sent";
    public const string Off = "off";
    public const string NoChange = "none";
    public const string Failed = "failed";

    /// <summary>The one sentence the app shows beside the switch.</summary>
    public const string Sentence =
        "When an item that is on both eBay and Amazon sells on one, the quantity on the other is lowered, or the eBay listing is ended when none are left.";

    public AmazonSalesStore Store => store;

    /// <summary>
    /// Decides every sale of a linked item that has not been decided yet.
    /// </summary>
    /// <param name="ebaySales">The eBay sales the earnings import has on record for this user.</param>
    /// <param name="ebayItemForDraft">The eBay item number a draft went up as, when the engine knows it.</param>
    /// <returns>The decisions made in this run.</returns>
    public async Task<List<StockSyncEvent>> RunAsync(long userId, IReadOnlyList<FlipRecord> ebaySales,
        Func<string, string?>? ebayItemForDraft = null, CancellationToken ct = default)
    {
        var made = new List<StockSyncEvent>();
        var links = store.Links(userId);
        if (links.Count == 0) return made;

        // A draft that has gone up on eBay since the link was made: its item number is filled in.
        if (ebayItemForDraft is not null)
        {
            var filled = false;
            foreach (var link in links.Where(l => l.EbayItemId.Length == 0 && l.DraftKey.Length > 0))
                if (AmazonSalesStore.CleanEbayItemId(ebayItemForDraft(link.DraftKey)) is { Length: > 0 } item)
                    filled |= store.AttachEbayItem(userId, link.DraftKey, item) > 0;
            if (filled) links = store.Links(userId);
        }

        var enabled = store.SyncEnabled(userId);
        var bySku = links.ToDictionary(l => l.Sku, StringComparer.Ordinal);

        void Note(string source, string orderId, string lineId, AmazonEbayLink link, int sold, StockDecision decision, string outcome, string detail = "")
        {
            var e = new StockSyncEvent(source, orderId, lineId, link.Sku, link.EbayItemId, sold,
                decision.Action, decision.NewQuantity, outcome, decision.Reason, detail, AmazonSalesStore.Stamp(store.Clock()));
            if (!store.NoteEvent(userId, e)) return;
            made.Add(e);
            log.Add(outcome == Failed ? "Warning" : "Info", $"Stock sync: sold on {source}",
                $"SKU {link.Sku}; {decision.Action} ({decision.Reason}); {outcome}");
        }

        // ── Sold on Amazon: the eBay listing ──
        IReadOnlyDictionary<string, EbayStock>? active = null;
        Dictionary<string, EbayStock>? known = null;
        var ebayReadFailed = false;

        foreach (var sale in store.Sales(userId).AsEnumerable().Reverse())   // oldest first
        {
            if (!bySku.TryGetValue(sale.Sku, out var link)) continue;
            if (store.HasEvent(userId, StockSyncDecision.Amazon, sale.OrderId, sale.OrderItemId, link.Sku)) continue;
            if (string.CompareOrdinal(sale.PurchasedAt, link.CreatedAt) < 0) continue;   // sold before the two were linked

            var sold = new StockSale(StockSyncDecision.Amazon, sale.Quantity, sale.Cancelled);

            if (sale.Cancelled || sale.Quantity <= 0)
            {
                Note(StockSyncDecision.Amazon, sale.OrderId, sale.OrderItemId, link, sale.Quantity,
                    StockSyncDecision.Decide(sold, new(StockSyncDecision.Ebay, null, true)), NoChange);
                continue;
            }

            if (link.EbayItemId.Length == 0)
            {
                Note(StockSyncDecision.Amazon, sale.OrderId, sale.OrderItemId, link, sale.Quantity,
                    new(StockSyncDecision.None, null, "ebay_listing_unknown"), NoChange);
                continue;
            }

            if (!enabled)
            {
                Note(StockSyncDecision.Amazon, sale.OrderId, sale.OrderItemId, link, sale.Quantity,
                    new(StockSyncDecision.None, null, "switch_off"), Off);
                continue;
            }

            if (active is null && !ebayReadFailed)
            {
                try
                {
                    active = await ebay.ActiveAsync(ct);
                    known = new(active, StringComparer.Ordinal);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    ebayReadFailed = true;
                    log.Add("Warning", "Stock sync could not read eBay listings", ex.GetType().Name);
                }
            }

            // eBay could not be read: left undecided, so the next run tries again. Nothing was sent.
            if (known is null) continue;

            var has = known.TryGetValue(link.EbayItemId, out var listing);
            var decision = StockSyncDecision.Decide(sold, has ? new(StockSyncDecision.Ebay, listing!.Quantity, true) : new(StockSyncDecision.Ebay, 0, false));

            if (decision.Action == StockSyncDecision.None)
            {
                Note(StockSyncDecision.Amazon, sale.OrderId, sale.OrderItemId, link, sale.Quantity, decision, NoChange);
                continue;
            }

            try
            {
                if (decision.Action == StockSyncDecision.End)
                {
                    await ebay.EndAsync(link.EbayItemId);
                    known.Remove(link.EbayItemId);
                }
                else
                {
                    await ebay.SetQuantityAsync(listing!, decision.NewQuantity!.Value);
                    known[link.EbayItemId] = listing! with { Quantity = decision.NewQuantity.Value };
                }
                Note(StockSyncDecision.Amazon, sale.OrderId, sale.OrderItemId, link, sale.Quantity, decision, Sent);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Whether eBay took it is not known, so it is not sent again. The seller is told to look.
                known.Remove(link.EbayItemId);
                Note(StockSyncDecision.Amazon, sale.OrderId, sale.OrderItemId, link, sale.Quantity, decision, Failed, ex.GetType().Name);
            }
        }

        // ── Sold on eBay: the Amazon quantity ──
        var byItem = links.Where(l => l.EbayItemId.Length > 0).ToLookup(l => l.EbayItemId, StringComparer.Ordinal);

        foreach (var flip in ebaySales
                     .Where(f => f.Source == "ebay" && f.ListingId.Length > 0 && f.OrderId.Length > 0 && f.LineItemId.Length > 0)
                     .OrderBy(f => f.SoldUtc))
        {
            foreach (var link in byItem[flip.ListingId])
            {
                if (store.HasEvent(userId, StockSyncDecision.Ebay, flip.OrderId, flip.LineItemId, link.Sku)) continue;
                if (string.CompareOrdinal(AmazonSalesStore.Stamp(flip.SoldUtc), link.CreatedAt) < 0) continue;

                var cancelled = flip.Status.Equals("cancelled", StringComparison.OrdinalIgnoreCase);
                var sold = new StockSale(StockSyncDecision.Ebay, flip.Quantity, cancelled);

                if (cancelled)
                {
                    Note(StockSyncDecision.Ebay, flip.OrderId, flip.LineItemId, link, flip.Quantity,
                        StockSyncDecision.Decide(sold, new(StockSyncDecision.Amazon, null, true)), NoChange);
                    continue;
                }

                if (!enabled)
                {
                    Note(StockSyncDecision.Ebay, flip.OrderId, flip.LineItemId, link, flip.Quantity,
                        new(StockSyncDecision.None, null, "switch_off"), Off);
                    continue;
                }

                // The Amazon side as this app last knew it. A quantity change still waiting on Amazon
                // is counted as made, so two eBay sales in a row take two off, not one.
                var record = listings.Find(userId, link.Sku);
                var quantity = record is null ? null
                    : record.PendingKind == "quantity" && int.TryParse(record.PendingValue, NumberStyles.None, CultureInfo.InvariantCulture, out var waiting) ? waiting
                    : record.Quantity;
                var decision = StockSyncDecision.Decide(sold,
                    new(StockSyncDecision.Amazon, quantity, record is not null && record.AmazonState != "not_found" && record.PendingKind != "remove"));

                if (decision.Action == StockSyncDecision.None)
                {
                    Note(StockSyncDecision.Ebay, flip.OrderId, flip.LineItemId, link, flip.Quantity, decision, NoChange);
                    continue;
                }

                // The same guarded write the seller's own quantity change uses: owner's record only,
                // production agreement required, one request, no retry.
                var submission = await amazonListings.ChangeQuantityAsync(userId,
                    new AmazonListingChange { Sku = link.Sku, Quantity = decision.NewQuantity }, ct);

                Note(StockSyncDecision.Ebay, flip.OrderId, flip.LineItemId, link, flip.Quantity, decision,
                    submission.State == AmazonSubmissionState.Submitted ? Sent : Failed,
                    submission.State == AmazonSubmissionState.Submitted ? "" : submission.Headline);
            }
        }

        return made;
    }

    /// <summary>What happened, in one plain sentence for the app.</summary>
    public static string Line(StockSyncEvent e)
    {
        var onAmazon = e.Source == StockSyncDecision.Amazon;
        var sold = onAmazon ? "Sold on Amazon." : "Sold on eBay.";
        var other = onAmazon ? "eBay listing" : "Amazon quantity";

        return e.Outcome switch
        {
            Sent when onAmazon && e.Action == StockSyncDecision.End => $"{sold} The eBay listing was ended.",
            Sent when onAmazon => $"{sold} eBay quantity lowered to {e.NewQuantity}.",
            Sent => $"{sold} Amazon quantity change to {e.NewQuantity} submitted, awaiting Amazon.",
            Off => $"{sold} Stock sync is off, so your {other} was not changed.",
            Failed when onAmazon => $"{sold} The eBay listing could not be changed. Check it on eBay.",
            Failed => $"{sold} The Amazon quantity could not be changed. Check it in your Amazon listings.",
            _ => e.Reason switch
            {
                StockSyncDecision.Cancelled => "Order cancelled. Nothing was changed.",
                StockSyncDecision.AlreadyOutOfStock => onAmazon
                    ? $"{sold} The eBay listing had already ended or had none left."
                    : $"{sold} Amazon already had none left.",
                StockSyncDecision.QuantityUnknown => $"{sold} The {other} is not known yet, so it was not changed.",
                "ebay_listing_unknown" => $"{sold} The eBay listing it came from is not known yet, so nothing was changed.",
                _ => $"{sold} Nothing needed changing.",
            },
        };
    }
}

// ── Writing the link from the submit routes ───────────────────────────────────────────────────

public static class AmazonLinkRecorder
{
    /// <summary>
    /// A submission that was sent named the eBay listing or draft it came from. Never throws: a
    /// link that cannot be written must not change what the seller is told about the submission.
    /// </summary>
    public static void Note(HttpContext context, AmazonSubmission submission, string requestSku, string? ebayItemId, string? draftKey)
    {
        try
        {
            var sent = submission.State == AmazonSubmissionState.Submitted ||
                       submission.State == AmazonSubmissionState.Error && submission.Call is not null;
            if (!sent) return;

            context.RequestServices.GetService<AmazonSalesStore>()?.NoteLink(AmazonListingRecorder.UserId(context),
                submission.Sku.Length > 0 ? submission.Sku : requestSku, ebayItemId, draftKey);
        }
        catch (Exception ex) when (ex is SqliteException or InvalidOperationException or IOException)
        {
            context.RequestServices.GetService<ActionLog>()?.Add("Warning", "Amazon link not written", ex.GetType().Name);
        }
    }
}

// ── 5. Routes ─────────────────────────────────────────────────────────────────────────────────

/// <summary>
/// <c>GET /api/amazon/sales</c>, <c>POST /api/amazon/sales/refresh</c>, <c>GET</c> and
/// <c>POST /api/amazon/stock-sync</c>, <c>GET</c> and <c>POST /api/amazon/links</c>. All owner-only
/// on the hosted build.
/// </summary>
public static class AmazonStockSyncEndpoints
{
    public const string SalesPath   = "/api/amazon/sales";
    public const string RefreshPath = "/api/amazon/sales/refresh";
    public const string SwitchPath  = "/api/amazon/stock-sync";
    public const string LinksPath   = "/api/amazon/links";

    public sealed record SwitchRequest(bool? Enabled);

    public sealed class LinkRequest
    {
        public string Sku { get; set; } = "";
        public string EbayItemId { get; set; } = "";
        public string DraftKey { get; set; } = "";
    }

    public static void AddServices(IServiceCollection services)
    {
        services.AddSingleton<AmazonSalesStore>();
        services.AddSingleton<AmazonSalesService>();
        services.AddSingleton<IStockSyncEbay, EbayStockSync>();
        services.AddSingleton<StockSyncService>();
    }

    public static void Map(WebApplication app)
    {
        // What is on record. Asks Amazon nothing.
        app.MapGet(SalesPath, (HttpContext context, AmazonSalesStore store, AmazonListingStore listings) =>
            Results.Ok(Describe(AmazonListingRecorder.UserId(context), store, listings, null, [])))
            .AmazonOwnerOnly();

        // Reads Amazon's orders (paced, read only), then decides every undecided sale of a linked item.
        app.MapPost(RefreshPath, async (HttpContext context, AmazonSalesService sales, StockSyncService sync,
            AmazonListingStore listings, EarningsStore earnings, WorkRecoveryStore work, CancellationToken ct) =>
        {
            var user = AmazonListingRecorder.UserId(context);
            var read = await sales.ReadAsync(user, ct);
            var made = await sync.RunAsync(user, earnings.GetAll(), key => work.Get(key)?.ListingId, ct);
            return Results.Ok(Describe(user, sales.Store, listings, read, made));
        }).AmazonOwnerOnly();

        app.MapGet(SwitchPath, (HttpContext context, AmazonSalesStore store) =>
            Results.Ok(DescribeSwitch(store.SyncEnabled(AmazonListingRecorder.UserId(context)), "ok")))
            .AmazonOwnerOnly();

        // The switch moves only when the request says which way.
        app.MapPost(SwitchPath, (SwitchRequest request, HttpContext context, AmazonSalesStore store, ActionLog log) =>
        {
            var user = AmazonListingRecorder.UserId(context);
            if (request.Enabled is not { } enabled)
                return Results.Ok(DescribeSwitch(store.SyncEnabled(user), "bad_request"));

            store.SetSyncEnabled(user, enabled);
            log.Add("Info", "Stock sync switch", enabled ? "on" : "off");
            return Results.Ok(DescribeSwitch(enabled, "ok"));
        }).AmazonOwnerOnly();

        app.MapGet(LinksPath, (HttpContext context, AmazonSalesStore store, AmazonListingStore listings) =>
        {
            var user = AmazonListingRecorder.UserId(context);
            return Results.Ok(new { status = "ok", links = store.Links(user).Select(l => Describe(l, listings.Find(user, l.Sku))) });
        }).AmazonOwnerOnly();

        // The app says which eBay item a draft went up as, or which eBay item one of the seller's own
        // Amazon SKUs came from. Sends nothing to Amazon or eBay.
        app.MapPost(LinksPath, (LinkRequest request, HttpContext context, AmazonSalesStore store, AmazonListingStore listings) =>
        {
            var user = AmazonListingRecorder.UserId(context);
            var changed = 0;

            if (!string.IsNullOrWhiteSpace(request.Sku))
            {
                // Only a SKU this app put on Amazon for this user can be linked.
                if (listings.Find(user, request.Sku) is null)
                    return Results.Ok(new { status = "blocked", message = "That SKU was not submitted to Amazon from this app.", changed = 0 });
                if (store.NoteLink(user, request.Sku, request.EbayItemId, request.DraftKey)) changed++;
            }
            else
            {
                changed = store.AttachEbayItem(user, request.DraftKey, request.EbayItemId);
            }

            return Results.Ok(new
            {
                status = "ok", message = "", changed,
                links = store.Links(user).Select(l => Describe(l, listings.Find(user, l.Sku))),
            });
        }).AmazonOwnerOnly();
    }

    /// <summary>
    /// Called after an eBay sales import. For the Amazon owner it decides the eBay sales of linked
    /// items; for everybody else it does nothing. Never throws: the import's own answer stands.
    /// </summary>
    public static async Task AfterEbayImportAsync(HttpContext context, CancellationToken ct)
    {
        try
        {
            if (!AmazonAccess.Decide(context).Allowed) return;
            if (context.RequestServices.GetService<StockSyncService>() is not { } sync) return;
            if (context.RequestServices.GetService<EarningsStore>() is not { } earnings) return;

            var user = AmazonListingRecorder.UserId(context);
            if (sync.Store.Links(user).Count == 0) return;

            var work = context.RequestServices.GetService<WorkRecoveryStore>();
            await sync.RunAsync(user, earnings.GetAll(), key => work?.Get(key)?.ListingId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            context.RequestServices.GetService<ActionLog>()?.Add("Warning", "Stock sync after the eBay import did not run", ex.GetType().Name);
        }
    }

    public static object DescribeSwitch(bool enabled, string status) => new
    {
        status,
        enabled,
        label    = "Keep eBay and Amazon stock in step",
        sentence = StockSyncService.Sentence,
    };

    public static object Describe(long userId, AmazonSalesStore store, AmazonListingStore listings,
        AmazonSalesRead? read, IReadOnlyList<StockSyncEvent> made)
    {
        var links = store.Links(userId).ToDictionary(l => l.Sku, StringComparer.Ordinal);
        var events = store.Events(userId);
        var amazonEvents = events.Where(e => e.Source == StockSyncDecision.Amazon)
            .ToDictionary(e => (e.OrderId, e.LineId), e => e);
        var titles = new Dictionary<string, AmazonListingRecord?>(StringComparer.Ordinal);
        AmazonListingRecord? Record(string sku) => titles.TryGetValue(sku, out var hit) ? hit : titles[sku] = listings.Find(userId, sku);

        return new
        {
            status      = "ok",
            windowDays  = AmazonSalesService.WindowDays,
            ordersReadAt = store.OrdersReadAt(userId),
            read = read is null ? null : new
            {
                status = read.Status, message = read.Message, ordersSeen = read.OrdersSeen, ordersRead = read.OrdersRead, remaining = read.Remaining,
            },
            sync = DescribeSwitch(store.SyncEnabled(userId), "ok"),
            sales = store.Sales(userId).Select(s => new
            {
                orderId     = s.OrderId,
                orderItemId = s.OrderItemId,
                purchasedAt = s.PurchasedAt,
                // Amazon's own word, unchanged.
                amazonStatus = s.Status,
                cancelled   = s.Cancelled,
                pending     = s.Pending,
                sku         = s.Sku,
                title       = Record(s.Sku)?.Title ?? "",
                quantity    = s.Quantity,
                // Amazon's ItemPrice for the line: the whole quantity, before Amazon's fees. Null while Amazon gives none.
                itemPrice   = s.ItemPrice,
                currency    = s.Currency,
                ebayItemId  = links.TryGetValue(s.Sku, out var link) ? link.EbayItemId : "",
                stock       = amazonEvents.TryGetValue((s.OrderId, s.OrderItemId), out var e) ? Describe(e) : null,
            }),
            // Sold on eBay, for an item that is also on Amazon.
            ebaySales = events.Where(e => e.Source == StockSyncDecision.Ebay).Select(Describe),
            links     = links.Values.Select(l => Describe(l, Record(l.Sku))),
            decided   = made.Count,
        };
    }

    private static object Describe(StockSyncEvent e) => new
    {
        source      = e.Source,
        orderId     = e.OrderId,
        sku         = e.Sku,
        ebayItemId  = e.EbayItemId,
        soldQuantity = e.SoldQuantity,
        action      = e.Action,
        newQuantity = e.NewQuantity,
        outcome     = e.Outcome,
        reason      = e.Reason,
        at          = e.At,
        line        = StockSyncService.Line(e),
    };

    private static object Describe(AmazonEbayLink link, AmazonListingRecord? record) => new
    {
        sku        = link.Sku,
        ebayItemId = link.EbayItemId,
        draftKey   = link.DraftKey,
        createdAt  = link.CreatedAt,
        title      = record?.Title ?? "",
        asin       = record?.Asin ?? "",
        ebayUrl    = link.EbayItemId.Length > 0 ? "https://www.ebay.com/itm/" + link.EbayItemId : "",
        amazonUrl  = record is { Asin.Length: > 0 } ? "https://www.amazon.com/dp/" + record.Asin : "",
    };
}
