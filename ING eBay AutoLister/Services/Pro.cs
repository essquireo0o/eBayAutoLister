using Microsoft.Extensions.DependencyInjection.Extensions;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace ING_eBay_AutoLister.Services;

/// <summary>
/// Snapraisal Pro: one price, one payment, one year, no auto-renewal.
/// Paid through PayPal's Orders API; the server (never the browser) captures the order and
/// verifies who paid, how much, and that PayPal says COMPLETED before it records anything.
/// An active Pro account is "unlimited" to <see cref="AiQuotaGate"/>.
/// </summary>
public sealed class ProStore
{
    private readonly string _databasePath;

    public ProStore(ListingDatabase database) : this(database.DatabasePath) { }

    public ProStore(string databasePath)
    {
        _databasePath = databasePath;
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS pro_purchases (
                id              INTEGER PRIMARY KEY AUTOINCREMENT,
                user_id         INTEGER NOT NULL,
                paypal_order_id TEXT NOT NULL UNIQUE,
                amount          TEXT NOT NULL,
                currency        TEXT NOT NULL,
                paid_at         TEXT NOT NULL,
                expires_at      TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_pro_user ON pro_purchases (user_id, expires_at);
            """;
        cmd.ExecuteNonQuery();
        UserOwnedTable.AddColumnIfMissing(c, "pro_purchases", "capture_id", "TEXT NULL");
        UserOwnedTable.AddColumnIfMissing(c, "pro_purchases", "revoked_at", "TEXT NULL");
    }

    /// <summary>When this account's Pro ends, or null if it has none that is still running.</summary>
    public DateTimeOffset? ActiveUntil(long userId, DateTimeOffset? now = null)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT MAX(expires_at) FROM pro_purchases WHERE user_id = $u AND revoked_at IS NULL";
        cmd.Parameters.AddWithValue("$u", userId);
        var raw = cmd.ExecuteScalar() as string;
        if (raw is null || !DateTimeOffset.TryParse(raw, null, System.Globalization.DateTimeStyles.RoundtripKind, out var until))
            return null;
        return until > (now ?? DateTimeOffset.UtcNow) ? until : null;
    }

    public bool IsActive(long userId) => ActiveUntil(userId) is not null;

    /// <summary>
    /// Records a verified payment. Idempotent on the PayPal order id, so a refreshed return page
    /// cannot extend the year twice. A second purchase while Pro is running adds a year on the end.
    /// </summary>
    public DateTimeOffset Record(long userId, string orderId, string amount, string currency, DateTimeOffset? now = null, string? captureId = null)
    {
        var at = now ?? DateTimeOffset.UtcNow;
        using var c = Open();

        using (var existing = c.CreateCommand())
        {
            existing.CommandText = "SELECT expires_at FROM pro_purchases WHERE paypal_order_id = $o";
            existing.Parameters.AddWithValue("$o", orderId);
            if (existing.ExecuteScalar() is string seen)
                return DateTimeOffset.Parse(seen, null, System.Globalization.DateTimeStyles.RoundtripKind);
        }

        var start = ActiveUntil(userId, at) ?? at;
        var expires = start.AddYears(1);

        using var insert = c.CreateCommand();
        insert.CommandText = """
            INSERT INTO pro_purchases (user_id, paypal_order_id, amount, currency, paid_at, expires_at, capture_id)
            VALUES ($u, $o, $a, $c, $p, $e, $k)
            """;
        insert.Parameters.AddWithValue("$u", userId);
        insert.Parameters.AddWithValue("$o", orderId);
        insert.Parameters.AddWithValue("$a", amount);
        insert.Parameters.AddWithValue("$c", currency);
        insert.Parameters.AddWithValue("$p", at.ToString("o"));
        insert.Parameters.AddWithValue("$e", expires.ToString("o"));
        insert.Parameters.AddWithValue("$k", (object?)captureId ?? DBNull.Value);
        insert.ExecuteNonQuery();
        return expires;
    }

    /// <summary>Paid, unrevoked purchases that are still running — what the refund check watches.</summary>
    public IReadOnlyList<(string OrderId, string CaptureId)> OpenCaptures(DateTimeOffset? now = null)
    {
        var at = (now ?? DateTimeOffset.UtcNow).ToString("o");
        var list = new List<(string, string)>();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT paypal_order_id, capture_id FROM pro_purchases WHERE revoked_at IS NULL AND capture_id IS NOT NULL AND expires_at > $now";
        cmd.Parameters.AddWithValue("$now", at);
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add((r.GetString(0), r.GetString(1)));
        return list;
    }

    /// <summary>Ends one purchase (a full refund). Pro for that account stops unless another purchase still runs.</summary>
    public bool Revoke(string orderId, DateTimeOffset? now = null)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE pro_purchases SET revoked_at = $t WHERE paypal_order_id = $o AND revoked_at IS NULL";
        cmd.Parameters.AddWithValue("$t", (now ?? DateTimeOffset.UtcNow).ToString("o"));
        cmd.Parameters.AddWithValue("$o", orderId);
        return cmd.ExecuteNonQuery() > 0;
    }

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _databasePath }.ToString());
        c.Open();
        return c;
    }
}

/// <summary>PayPal Orders v2: create an order, then capture it after the buyer approves.</summary>
public sealed class PayPalClient(IConfiguration config)
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    private string? ClientId => config["PayPal:ClientId"];
    private string? Secret => config["PayPal:Secret"];
    private string Base => string.Equals(config["PayPal:Env"], "sandbox", StringComparison.OrdinalIgnoreCase)
        ? "https://api-m.sandbox.paypal.com" : "https://api-m.paypal.com";

    public bool Configured => !string.IsNullOrWhiteSpace(ClientId) && !string.IsNullOrWhiteSpace(Secret);

    private async Task<string> TokenAsync()
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, Base + "/v1/oauth2/token")
        {
            Content = new StringContent("grant_type=client_credentials", Encoding.UTF8, "application/x-www-form-urlencoded"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{ClientId}:{Secret}")));
        using var res = await Http.SendAsync(req);
        res.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("access_token").GetString()!;
    }

    private async Task<JsonDocument> CallAsync(HttpMethod method, string path, object? body = null)
    {
        using var req = new HttpRequestMessage(method, Base + path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync());
        req.Content = new StringContent(body is null ? "{}" : JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        if (method == HttpMethod.Get) req.Content = null;
        using var res = await Http.SendAsync(req);
        var text = await res.Content.ReadAsStringAsync();
        if (!res.IsSuccessStatusCode)
            throw new HttpRequestException($"PayPal {(int)res.StatusCode} on {path}: {text}");
        return JsonDocument.Parse(text);
    }

    /// <summary>True when PayPal accepts the configured client id and secret.</summary>
    public async Task<bool> CredentialsWorkAsync()
    {
        if (!Configured) return false;
        try { await TokenAsync(); return true; } catch { return false; }
    }

    /// <summary>PayPal's status for a capture: COMPLETED, REFUNDED, PARTIALLY_REFUNDED, ...</summary>
    public async Task<string?> CaptureStatusAsync(string captureId)
    {
        if (captureId.Any(ch => !(char.IsAsciiLetterOrDigit(ch) || ch == '-'))) return null;
        using var doc = await CallAsync(HttpMethod.Get, $"/v2/payments/captures/{captureId}");
        return doc.RootElement.GetProperty("status").GetString();
    }

    /// <summary>Creates the order and returns (orderId, the PayPal page to send the buyer to).</summary>
    public async Task<(string OrderId, string ApproveUrl)> CreateOrderAsync(
        long userId, string price, string returnUrl, string cancelUrl)
    {
        using var doc = await CallAsync(HttpMethod.Post, "/v2/checkout/orders", new
        {
            intent = "CAPTURE",
            purchase_units = new[]
            {
                new
                {
                    custom_id   = userId.ToString(),
                    description = "Snapraisal Pro - 1 year",
                    amount      = new { currency_code = "USD", value = price },
                },
            },
            payment_source = new
            {
                paypal = new
                {
                    experience_context = new
                    {
                        brand_name = "Snapraisal",
                        user_action = "PAY_NOW",
                        shipping_preference = "NO_SHIPPING",
                        return_url = returnUrl,
                        cancel_url = cancelUrl,
                    },
                },
            },
        });
        var root = doc.RootElement;
        var id = root.GetProperty("id").GetString()!;
        foreach (var link in root.GetProperty("links").EnumerateArray())
        {
            var rel = link.GetProperty("rel").GetString();
            if (rel is "payer-action" or "approve")
                return (id, link.GetProperty("href").GetString()!);
        }
        throw new InvalidOperationException("PayPal returned no approval link.");
    }

    /// <summary>
    /// Captures the order if the buyer approved it (or reads it if it was already captured) and
    /// returns what PayPal says happened. Null when the order is not a completed payment.
    /// </summary>
    public async Task<PayPalPayment?> CaptureAsync(string orderId)
    {
        if (orderId.Any(ch => !(char.IsAsciiLetterOrDigit(ch) || ch == '-'))) return null;

        JsonDocument doc = await CallAsync(HttpMethod.Get, $"/v2/checkout/orders/{orderId}");
        var status = doc.RootElement.GetProperty("status").GetString();
        if (status == "APPROVED")
        {
            doc.Dispose();
            doc = await CallAsync(HttpMethod.Post, $"/v2/checkout/orders/{orderId}/capture");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.GetProperty("status").GetString() != "COMPLETED") return null;
            var unit = root.GetProperty("purchase_units")[0];
            var capture = unit.GetProperty("payments").GetProperty("captures")[0];
            if (capture.GetProperty("status").GetString() != "COMPLETED") return null;
            var amount = capture.GetProperty("amount");
            return new PayPalPayment(
                orderId,
                capture.GetProperty("id").GetString()!,
                unit.TryGetProperty("custom_id", out var cid) ? cid.GetString() : null,
                amount.GetProperty("value").GetString()!,
                amount.GetProperty("currency_code").GetString()!);
        }
    }
}

public sealed record PayPalPayment(string OrderId, string CaptureId, string? CustomId, string Amount, string Currency);

/// <summary>
/// Every 30 minutes, asks PayPal about each running purchase and ends Pro on any that was fully
/// refunded. Polling rather than a webhook: the CSRF check deliberately has no exemptions, and a
/// handful of purchases is nothing to ask about.
/// </summary>
public sealed class ProReconciler(ProStore store, PayPalClient paypal, ILogger<ProReconciler> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        try
        {
            if (!paypal.Configured) log.LogInformation("PayPal: not configured, Pro checkout is off.");
            else if (await paypal.CredentialsWorkAsync()) log.LogInformation("PayPal: credentials accepted, Pro checkout is on.");
            else log.LogError("PayPal: credentials REJECTED - Pro checkout will fail until they are fixed.");
        }
        catch (Exception ex) { log.LogError(ex, "PayPal credential check failed"); }

        while (!stop.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromMinutes(30), stop); } catch (OperationCanceledException) { return; }
            if (!paypal.Configured) continue;
            foreach (var (orderId, captureId) in store.OpenCaptures())
            {
                try
                {
                    if (await paypal.CaptureStatusAsync(captureId) == "REFUNDED" && store.Revoke(orderId))
                        log.LogWarning("PayPal order {Order} was refunded - Pro ended for that purchase.", orderId);
                }
                catch (Exception ex) { log.LogWarning("Refund check for {Order} failed: {Message}", orderId, ex.Message); }
            }
        }
    }
}

public static class Pro
{
    public const string PriceSetting = "Pro:PriceUsd";
    public const string DefaultPrice = "149.00";

    public static string PriceFrom(IConfiguration config)
    {
        var raw = config[PriceSetting];
        return decimal.TryParse(raw, System.Globalization.NumberStyles.Number,
                   System.Globalization.CultureInfo.InvariantCulture, out var p) && p > 0
            ? p.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)
            : DefaultPrice;
    }

    /// <summary>Hosted build only: the desktop app has no accounts to sell Pro to.</summary>
    public static void AddPro(WebApplicationBuilder builder, bool? hosted = null)
    {
        if (!(hosted ?? HostedAuth.IsHostedBuild)) return;
        builder.Services.TryAddSingleton(sp => new ProStore(sp.GetRequiredService<ListingDatabase>()));
        builder.Services.AddSingleton<PayPalClient>();
        builder.Services.AddHostedService<ProReconciler>();
    }

    public static void MapPro(WebApplication app)
    {
        // Signed-in only (the hosted fallback policy), and the POST is CSRF-checked like every other.
        app.MapGet("/api/pro/status", (HttpContext ctx, IConfiguration config) =>
        {
            var store = ctx.RequestServices.GetService<ProStore>();
            var price = PriceFrom(config);
            if (store is null || HostedAuth.CurrentUserId(ctx) is not { } id)
                return Results.Ok(new { enabled = false, pro = false, price });
            var until = store.ActiveUntil(id);
            var ready = !LaunchListingQuota.IsEnabled(config) &&
                ctx.RequestServices.GetRequiredService<PayPalClient>().Configured;
            return Results.Ok(new { enabled = ready, pro = until is not null, expiresAt = until, price });
        });

        app.MapPost("/api/pro/checkout", async (HttpContext ctx, IConfiguration config, ILogger<PayPalClient> log) =>
        {
            if (LaunchListingQuota.IsEnabled(config))
                return Results.Json(new { error = "Snapraisal is free during our launch period." }, statusCode: 409);
            var paypal = ctx.RequestServices.GetService<PayPalClient>();
            if (paypal is null || !paypal.Configured || HostedAuth.CurrentUserId(ctx) is not { } id)
                return Results.Json(new { error = "Payments are not switched on yet." }, statusCode: 503);
            try
            {
                var origin = $"{ctx.Request.Scheme}://{ctx.Request.Host}";
                var (_, url) = await paypal.CreateOrderAsync(id, PriceFrom(config),
                    origin + "/api/pro/return", origin + "/?pro=cancelled");
                return Results.Ok(new { url });
            }
            catch (Exception ex)
            {
                log.LogError(ex, "PayPal order creation failed");
                return Results.Json(new { error = "PayPal could not start the payment. Nothing was charged." }, statusCode: 502);
            }
        });

        // PayPal sends the buyer back here (?token=<order id>). Capture, verify, record, go home.
        app.MapGet("/api/pro/return", async (HttpContext ctx, string? token, IConfiguration config, ILogger<PayPalClient> log) =>
        {
            var store = ctx.RequestServices.GetService<ProStore>();
            var paypal = ctx.RequestServices.GetService<PayPalClient>();
            if (store is null || paypal is null || string.IsNullOrWhiteSpace(token)
                || HostedAuth.CurrentUserId(ctx) is not { } id)
                return Results.Redirect("/?pro=error");
            try
            {
                var payment = await paypal.CaptureAsync(token);
                // It must be a finished payment, for THIS account, for the full price.
                if (payment is null || payment.CustomId != id.ToString()
                    || payment.Currency != "USD" || payment.Amount != PriceFrom(config))
                {
                    log.LogWarning("Pro return rejected for user {User}, order {Order}", id, token);
                    return Results.Redirect("/?pro=error");
                }
                store.Record(id, payment.OrderId, payment.Amount, payment.Currency, captureId: payment.CaptureId);
                _ = ctx.RequestServices.GetService<HeyCatchEvents>()?.TrackAsync("pro_purchased", id.ToString(), null);
                return Results.Redirect("/?pro=thanks");
            }
            catch (Exception ex)
            {
                log.LogError(ex, "PayPal capture failed for order {Order}", token);
                return Results.Redirect("/?pro=error");
            }
        });
    }
}
