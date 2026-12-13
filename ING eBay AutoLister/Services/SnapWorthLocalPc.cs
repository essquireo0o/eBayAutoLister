using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QRCoder;

namespace ING_eBay_AutoLister.Services;

/// <summary>Opt-in LAN access to the desktop engine's photo analysis and sold comparisons.</summary>
internal sealed class SnapWorthLocalPc(Uri engineBase) : IAsyncDisposable
{
    public const string Page = "/snapworth/pair";
    private const int LanPort = 9333;
    private const long MaxPhotoRequest = 12 * 1024 * 1024;
    private readonly SemaphoreSlim _changes = new(1, 1);
    private readonly HttpClient _engine = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
    }) { BaseAddress = engineBase, Timeout = TimeSpan.FromSeconds(90) };
    private sealed record ActiveSession(WebApplication Server, Pairing Pair);
    private ActiveSession? _active;

    internal sealed record Pairing(IPAddress Address, string Token, DateTimeOffset ExpiresAt)
    {
        public string Url => $"http://{Address}:{LanPort}";
    }

    public void MapPairingPage(WebApplication desktop)
    {
        desktop.MapGet(Page, (HttpContext context) =>
        {
            if (!IsDesktopRequest(context)) return Results.NotFound();
            return RenderPage(context);
        });
        desktop.MapPost(Page, async (HttpContext context) =>
        {
            if (!IsDesktopRequest(context)) return Results.NotFound();
            var origin = $"{context.Request.Scheme}://{context.Request.Host}";
            if (!string.Equals(context.Request.Headers.Origin, origin, StringComparison.OrdinalIgnoreCase))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (!context.Request.HasFormContentType)
                return Results.BadRequest();

            var form = await context.Request.ReadFormAsync(context.RequestAborted);
            await _changes.WaitAsync(context.RequestAborted);
            try
            {
                if (form["action"] == "stop")
                {
                    await StopListenerAsync();
                    return RenderPage(context, "PC pairing is off.");
                }
                if (form["action"] != "start") return Results.BadRequest();

                try
                {
                    var address = FindPrivateRoute();
                    if (address is null)
                        return RenderPage(context, "Connect this PC to your home network first.");
                    await StopListenerAsync();
                    var pairing = new Pairing(address, Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),
                        DateTimeOffset.UtcNow.AddHours(12));
                    var lan = CreateListener(address, LanPort);
                    MapPhoneRoutes(lan, pairing);
                    try
                    {
                        await lan.StartAsync(context.RequestAborted);
                    }
                    catch
                    {
                        await lan.DisposeAsync();
                        throw;
                    }
                    _active = new ActiveSession(lan, pairing);
                    return RenderPage(context);
                }
                catch (Exception ex) when (ex is IOException or SocketException)
                {
                    return RenderPage(context, "The PC pairing port is unavailable. Close the other pairing window or restart the desktop app.");
                }
            }
            finally
            {
                _changes.Release();
            }
        });
    }

    // Allows the currently installed engine to keep serving the desktop while a paired phone is tested.
    internal static async Task RunCompanionAsync(Uri engineBase)
    {
        await using var pairing = new SnapWorthLocalPc(engineBase);
        await using var page = CreateListener(IPAddress.Loopback, 9334);
        page.MapGet("/", () => Results.Redirect(Page));
        pairing.MapPairingPage(page);
        await page.RunAsync();
    }

    private void MapPhoneRoutes(WebApplication lan, Pairing pairing)
    {
        lan.MapGet("/api/local/ping", (HttpContext context) =>
            Authorize(context, pairing) ? Results.Ok(new { paired = true }) : Results.Unauthorized());
        lan.MapGet("/api/sold-comps", (HttpContext context) =>
            ForwardAsync(context, pairing, HttpMethod.Get, "/api/sold-comps"));
        lan.MapPost("/api/analyze", (HttpContext context) =>
            ForwardAsync(context, pairing, HttpMethod.Post, "/api/analyze"));
    }

    private async Task ForwardAsync(HttpContext context, Pairing pairing, HttpMethod method, string path)
    {
        var response = context.Response;
        response.Headers.CacheControl = "no-store";
        if (!Authorize(context, pairing))
        {
            response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        using var request = new HttpRequestMessage(method, path + context.Request.QueryString);
        if (method == HttpMethod.Post)
        {
            if (!context.Request.HasJsonContentType())
            {
                response.StatusCode = StatusCodes.Status415UnsupportedMediaType;
                return;
            }
            request.Content = new StreamContent(context.Request.Body);
            request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        }

        HttpResponseMessage upstream;
        try
        {
            upstream = await _engine.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted);
        }
        catch (HttpRequestException)
        {
            response.StatusCode = StatusCodes.Status502BadGateway;
            return;
        }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            response.StatusCode = StatusCodes.Status504GatewayTimeout;
            return;
        }
        using (upstream)
        {
            response.StatusCode = (int)upstream.StatusCode;
            response.ContentType = upstream.Content.Headers.ContentType?.ToString() ?? "application/json";
            await upstream.Content.CopyToAsync(response.Body, context.RequestAborted);
        }
    }

    private static bool Authorize(HttpContext context, Pairing pairing)
    {
        var header = context.Request.Headers.Authorization.ToString();
        return pairing.ExpiresAt > DateTimeOffset.UtcNow
            && context.Connection.RemoteIpAddress is { } remote && IsPrivate(remote)
            && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            && header.Length == pairing.Token.Length + 7
            && CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(header[7..]), Encoding.ASCII.GetBytes(pairing.Token));
    }

    private static bool IsDesktopRequest(HttpContext context)
    {
        if (context.Connection.RemoteIpAddress is not { } remote || !IPAddress.IsLoopback(remote))
            return false;
        var host = context.Request.Host.Host.Trim('[', ']');
        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address);
    }

    private static WebApplication CreateListener(IPAddress address, int port)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server =>
        {
            server.AddServerHeader = false;
            server.Limits.MaxRequestBodySize = MaxPhotoRequest;
            server.Listen(address, port);
        });
        return builder.Build();
    }

    private static IPAddress? FindPrivateRoute()
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            // A connected UDP socket selects the default adapter without sending traffic.
            socket.Connect(IPAddress.Parse("192.0.2.1"), 9);
            return socket.LocalEndPoint is IPEndPoint local && IsPrivate(local.Address) ? local.Address : null;
        }
        catch (SocketException)
        {
            return null;
        }
    }

    private static bool IsPrivate(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var parts = address.GetAddressBytes();
        return parts.Length == 4 && (parts[0] == 10 || (parts[0] == 192 && parts[1] == 168)
            || (parts[0] == 172 && parts[1] is >= 16 and <= 31));
    }

    private IResult RenderPage(HttpContext context, string? message = null)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["Content-Security-Policy"] =
            "default-src 'none'; img-src data:; style-src 'unsafe-inline'; form-action 'self'; frame-ancestors 'none'; base-uri 'none'";
        var pairing = _active?.Pair;
        var code = "";
        if (pairing is not null && pairing.ExpiresAt > DateTimeOffset.UtcNow)
        {
            var payload = JsonSerializer.Serialize(new { u = pairing.Url, t = pairing.Token });
            var png = Convert.ToBase64String(PngByteQRCodeHelper.GetQRCode(payload, QRCodeGenerator.ECCLevel.M, 9));
            code = $"""<img src="data:image/png;base64,{png}" width="340" height="340" alt="SnapWorth Local PC pairing QR">""";
        }
        var status = message is null ? "" : $"<p role=\"status\">{WebUtility.HtmlEncode(message)}</p>";
        return Results.Content($$"""
            <!doctype html><html lang="en"><head><meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <title>Pair iPhone · SnapWorth by ING</title>
            <style>
              body{font:16px system-ui;background:#101923;color:#f8f4eb;margin:2rem}
              main{max-width:37rem;margin:auto} p{line-height:1.55;color:#cbd3da}
              img{display:block;width:min(100%,340px);height:auto;border-radius:12px;margin:1rem 0}
              button{background:#edbb67;color:#17212b;padding:.75rem 1rem;font:inherit;border:0;border-radius:8px;margin-right:.5rem}
            </style></head><body><main>
            <h1>Pair your iPhone with SnapWorth</h1>
            <p>Keep both devices on your home Wi-Fi. In SnapWorth by ING, open Settings, choose Local PC, and scan the code here.</p>
            <p>Photo analysis and sold comparisons can use this PC. Drafts, publishing, and eBay sign-in use your hosted connection.</p>
            {{status}}{{code}}
            <form method="post" action="{{Page}}">
              <button name="action" value="start">{{(code.Length == 0 ? "Generate pairing code" : "Replace pairing code")}}</button>
              {{(code.Length == 0 ? "" : """<button name="action" value="stop">Turn off pairing</button>""")}}
            </form>
            </main></body></html>
            """, "text/html; charset=utf-8");
    }

    private async Task StopListenerAsync()
    {
        if (_active is not { } active) return;
        _active = null;
        try { await active.Server.StopAsync(TimeSpan.FromSeconds(4)); }
        finally { await active.Server.DisposeAsync(); }
    }

    public async ValueTask DisposeAsync()
    {
        await StopListenerAsync();
        _engine.Dispose();
        _changes.Dispose();
    }
}
