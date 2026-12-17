using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;

namespace ING_eBay_AutoLister.Services;

/// <summary>
/// The hosted Photo Box camera: the SAME phone page and the SAME desktop page as the desktop build,
/// with the server in the middle instead of the seller's own network.
/// </summary>
/// <remarks>
/// <para>
/// On the desktop the app opens its own listener and the phone talks to the PC over the home
/// Wi-Fi. A container in a datacentre cannot do that, but it does not need to: the phone can reach
/// <c>https://app…/p/{token}</c> from anywhere, over a publicly trusted certificate (so none of the
/// desktop's "install the certificate" steps exist here), and the signed-in browser reads the
/// phone's viewfinder frames, sends the shutter and the camera settings, and collects the photos
/// through the same <c>/api/photobox/phone/*</c> endpoints the desktop page already uses.
/// </para>
/// <para>
/// One session per signed-in user. The phone is not signed in, so the 32-hex token in its link is
/// its only credential: it can feed frames and photos into that one session and hear the shutter,
/// and cannot read anything back. A session dies after two idle hours, and starting a new one
/// retires the old link. The phone page is the desktop's own (<see cref="PhoneCapture.PageHtml"/>);
/// the only addition is a few lines that echo the CSRF token the hosted app demands on every POST.
/// </para>
/// </remarks>
public static class HostedPhoneBox
{
    private sealed class Session(long owner, string token)
    {
        public long Owner { get; } = owner;
        public string Token { get; } = token;
        public DateTimeOffset Touched = DateTimeOffset.UtcNow;
        public DateTimeOffset LastSeen = DateTimeOffset.MinValue;     // phone's last poll/caps/photo
        public DateTimeOffset PhoneSending = DateTimeOffset.MinValue;
        public bool EverConnected;

        public readonly List<string> Shots = [];
        public byte[]? Preview; public DateTimeOffset PreviewAt; public long PreviewSeq;
        public TaskCompletionSource<bool>? Shutter;
        public string Command = "";
        public long SettingsSeq;

        public double Zoom = 1; public bool Torch;
        public string Flash = "off", Focus = "auto", WhiteBalance = "auto", Lens = "wide", Facing = "environment";
        public double Exposure; public bool Level;
        public bool CanTorch, CanExposure, CanFocus, CanMacro, CanWhiteBalance, CanTap, CanMultiCamera, ZoomOptical;
        public int CapW, CapH; public double ZoomMin = 1, ZoomMax = 1; public string Lenses = "";

        public TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource PreviewReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ShotReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly object Gate = new();

        public static void Fire(ref TaskCompletionSource tcs) =>
            Interlocked.Exchange(ref tcs, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
    }

    private static readonly ConcurrentDictionary<string, Session> ByToken = new();
    private static readonly ConcurrentDictionary<long, string> ByOwner = new();
    private static readonly TimeSpan Idle = TimeSpan.FromHours(2);
    private const int MaxPhotoBytes = 25 * 1024 * 1024;
    private const int MaxShots = 200;

    // ── The seller's side: what /api/photobox/phone/* and /api/photobox/snap do on the hosted build ──

    public static IResult Start(HttpContext http)
    {
        Sweep();
        if (HostedAuth.CurrentUserId(http) is not long owner) return Results.Unauthorized();
        if (ByOwner.TryRemove(owner, out var old)) ByToken.TryRemove(old, out _);
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var s = new Session(owner, token);
        ByToken[token] = s; ByOwner[owner] = token;
        return Results.Ok(StatusOf(s, http));
    }

    public static IResult Status(HttpContext http) =>
        Mine(http) is { } s ? Results.Ok(StatusOf(s, http))
                            : Results.Ok(new PhoneCapture.Status(false, null, false, 0, [], null, null));

    public static IResult Stop(HttpContext http)
    {
        if (Mine(http) is { } s) { ByToken.TryRemove(s.Token, out _); ByOwner.TryRemove(s.Owner, out _); }
        return Results.Ok(new { ok = true });
    }

    public static IResult Settings(PhoneSettingsRequest req, HttpContext http)
    {
        if (Mine(http) is not { } s) return Results.BadRequest(new { error = "The phone camera isn't running." });
        lock (s.Gate)
        {
            if (req.Zoom is { } z) s.Zoom = Math.Clamp(z, 1.0, 8.0);
            if (req.Torch is { } t) s.Torch = t && s.CanTorch;
            if (Pick(req.Flash, "off", "on", "auto") is { } fl) s.Flash = (fl is "on" or "auto") && !s.CanTorch ? "off" : fl;
            if (req.Exposure is { } ev) s.Exposure = Math.Clamp(ev, -2.0, 2.0);
            if (Pick(req.Focus, "auto", "macro", "far") is { } fo) s.Focus = fo;
            if (Pick(req.WhiteBalance, "auto", "daylight", "tungsten", "cool", "shade") is { } wb) s.WhiteBalance = wb;
            if (Pick(req.Lens, "ultra", "wide", "tele") is { } ln) s.Lens = ln;
            if (Pick(req.Facing, "environment", "user") is { } fc) s.Facing = fc;
            if (req.Level is { } lv) s.Level = lv;
            s.SettingsSeq++;
        }
        Session.Fire(ref s.Ready);
        return Results.Ok(StatusOf(s, http));
    }

    public static IResult Preview(HttpContext http) =>
        Mine(http) is { } s && Fresh(s) is { } frame ? Results.File(frame, "image/jpeg") : Results.NoContent();

    public static async Task Stream(HttpContext http, CancellationToken ct)
    {
        if (Mine(http) is not { } s) { http.Response.StatusCode = StatusCodes.Status404NotFound; return; }
        const string boundary = "ingframe";
        http.Response.ContentType = $"multipart/x-mixed-replace; boundary={boundary}";
        http.Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
        http.Response.Headers["X-Accel-Buffering"] = "no";
        var body = http.Response.Body;
        long seq = 0;
        var quiet = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            while (!ct.IsCancellationRequested && ByToken.ContainsKey(s.Token))
            {
                var waiter = s.PreviewReady.Task;                       // before the read, always
                var cur = Interlocked.Read(ref s.PreviewSeq);
                if (cur != seq && Fresh(s) is { } frame)
                {
                    seq = cur; quiet.Restart();
                    await body.WriteAsync(System.Text.Encoding.ASCII.GetBytes(
                        $"\r\n--{boundary}\r\nContent-Type: image/jpeg\r\nContent-Length: {frame.Length}\r\n\r\n"), ct);
                    await body.WriteAsync(frame, ct);
                    await body.FlushAsync(ct);
                    continue;
                }
                if (quiet.Elapsed > TimeSpan.FromSeconds(30)) break;
                await Task.WhenAny(waiter, Task.Delay(TimeSpan.FromSeconds(10), ct));
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
    }

    /// <summary>Presses the shutter on the phone and waits for the photograph it sends back.</summary>
    public static async Task<IResult> Snap(HttpContext http, ActionLog log, CancellationToken ct)
    {
        if (Mine(http) is not { } s || !Live(s))
            return Results.BadRequest(new
            {
                error = "No camera is connected.",
                detail = "Press 📱 Use my phone, scan the code, and leave the camera page open on the phone. The shutter stays here."
            });
        int before; lock (s.Gate) before = s.Shots.Count;
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        s.Shutter = pending;
        Session.Fire(ref s.Ready);
        var end = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(28);
        try
        {
            while (true)
            {
                var landed = s.ShotReady.Task;                          // before the read, always
                lock (s.Gate) if (s.Shots.Count > before) break;
                var left = end - DateTimeOffset.UtcNow;
                if (left <= TimeSpan.Zero) break;
                await Task.WhenAny(landed, Task.Delay(left, ct));
            }
        }
        catch (OperationCanceledException) { }
        finally { s.Shutter = null; }
        string? url; lock (s.Gate) url = s.Shots.Count > before ? s.Shots[^1] : null;
        if (url is null)
            return Results.BadRequest(new { error = "The phone didn't send a photo in time. Is the camera page still on screen?" });
        log.Add("Info", "Phone camera snap", $"saved {url}");
        return Results.Ok(new { url, folder = PhotoLibrary.PhotoBoxFolder, source = "phone" });
    }

    // ── The phone's side: the desktop's own /p/{token}/* protocol, served from the main app ──

    public static void Map(WebApplication app, bool? hosted = null)
    {
        if (!(hosted ?? HostedAuth.IsHostedBuild)) return;
        app.UseWebSockets();

        app.MapGet("/p/{token}", (string token) =>
        {
            if (Phone(token) is not { } s) return Results.Content(Expired, "text/html; charset=utf-8", null, 404);
            Seen(s);
            return Results.Content(PhonePage(token), "text/html; charset=utf-8");
        }).AllowAnonymous();

        app.MapGet("/p/{token}/poll", async (string token, int? seq, CancellationToken ct) =>
        {
            if (Phone(token) is not { } s) return Results.NotFound();
            Seen(s);
            var until = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(25);
            while (!ct.IsCancellationRequested)
            {
                var waiter = s.Ready.Task;
                if (s.Shutter is { Task.IsCompleted: false } sh) { sh.TrySetResult(true); return Results.Ok(Payload(s, true, "shoot")); }
                if (s.Command.Length > 0) { var c = s.Command; s.Command = ""; return Results.Ok(Payload(s, false, c)); }
                if (seq is { } known && known != Interlocked.Read(ref s.SettingsSeq)) return Results.Ok(Payload(s, false, ""));
                var left = until - DateTimeOffset.UtcNow;
                if (left <= TimeSpan.Zero) break;
                try { await Task.WhenAny(waiter, Task.Delay(left, ct)); } catch (OperationCanceledException) { break; }
            }
            return Results.Ok(Payload(s, false, ""));
        }).AllowAnonymous();

        app.MapPost("/p/{token}/caps", async (string token, HttpRequest req) =>
        {
            if (Phone(token) is not { } s) return Results.NotFound();
            Seen(s);
            try
            {
                var caps = await JsonSerializer.DeserializeAsync<PhoneCaps>(req.Body, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                if (caps is not null)
                    lock (s.Gate)
                    {
                        s.CanTorch = caps.Torch; s.CapW = caps.Width; s.CapH = caps.Height; s.CanExposure = caps.Exposure;
                        s.CanFocus = caps.Focus; s.CanMacro = caps.Macro; s.CanWhiteBalance = caps.WhiteBalance;
                        s.CanTap = caps.Tap; s.CanMultiCamera = caps.MultiCamera; s.ZoomMin = caps.ZoomMin;
                        s.ZoomMax = caps.ZoomMax; s.ZoomOptical = caps.ZoomOptical; s.Lenses = caps.Lenses ?? "";
                        if (!s.CanTorch) { s.Flash = "off"; s.Torch = false; }
                        s.SettingsSeq++;
                    }
            }
            catch { /* a phone that cannot describe itself still takes photographs */ }
            return Results.Ok(new { ok = true });
        }).AllowAnonymous();

        app.MapPost("/p/{token}/zoom", async (string token, HttpRequest req) =>
        {
            if (Phone(token) is not { } s) return Results.NotFound();
            Seen(s);
            try
            {
                var r = await JsonSerializer.DeserializeAsync<PhoneZoomReport>(req.Body, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                if (r is { Zoom: > 0 }) lock (s.Gate) { s.Zoom = Math.Clamp(r.Zoom, 1.0, 8.0); s.ZoomOptical = r.Optical; }
            }
            catch { }
            return Results.Ok(new { ok = true });
        }).AllowAnonymous();

        app.MapPost("/p/{token}/preview", async (string token, HttpRequest req) =>
        {
            if (Phone(token) is not { } s) return Results.NotFound();
            using var ms = new MemoryStream();
            await req.Body.CopyToAsync(ms);
            StorePreview(s, ms.ToArray());
            return Results.Ok();
        }).AllowAnonymous();

        app.Map("/p/{token}/preview-stream", async (HttpContext context) =>
        {
            var token = Convert.ToString(context.Request.RouteValues["token"]) ?? "";
            if (Phone(token) is not { } s) { context.Response.StatusCode = StatusCodes.Status404NotFound; return; }
            if (!context.WebSockets.IsWebSocketRequest) { context.Response.StatusCode = StatusCodes.Status400BadRequest; return; }
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            var buffer = new byte[512 * 1024];
            try
            {
                while (socket.State == System.Net.WebSockets.WebSocketState.Open && !context.RequestAborted.IsCancellationRequested)
                {
                    var count = 0;
                    System.Net.WebSockets.ValueWebSocketReceiveResult part;
                    do
                    {
                        if (count == buffer.Length)
                        {
                            await socket.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.MessageTooBig, "frame too large", context.RequestAborted);
                            return;
                        }
                        part = await socket.ReceiveAsync(buffer.AsMemory(count), context.RequestAborted);
                        if (part.MessageType == System.Net.WebSockets.WebSocketMessageType.Close) return;
                        count += part.Count;
                    } while (!part.EndOfMessage);
                    if (part.MessageType == System.Net.WebSockets.WebSocketMessageType.Binary && count > 500)
                        StorePreview(s, buffer.AsSpan(0, count).ToArray());
                }
            }
            catch (OperationCanceledException) { }
            catch (System.Net.WebSockets.WebSocketException) { }
        }).AllowAnonymous();

        app.MapPost("/p/{token}/photo", async (string token, HttpRequest req, PhotoLibrary photos, ActionLog log) =>
        {
            if (Phone(token) is not { } s) return Results.NotFound();
            Seen(s);
            using var ms = new MemoryStream();
            var buf = new byte[81920]; int n;
            while ((n = await req.Body.ReadAsync(buf)) > 0)
            {
                ms.Write(buf, 0, n);
                if (ms.Length > MaxPhotoBytes) return Results.StatusCode(413);
            }
            var bytes = ms.ToArray();
            if (bytes.Length < 2000) return Results.BadRequest(new { error = "empty frame" });
            lock (s.Gate) if (s.Shots.Count >= MaxShots) return Results.StatusCode(429);
            s.PhoneSending = DateTimeOffset.UtcNow;
            var url = await photos.SavePhotoAsync(PhotoLibrary.PhotoBoxFolder, bytes, "jpg");
            lock (s.Gate) s.Shots.Add(url);
            Session.Fire(ref s.ShotReady);
            log.Add("Info", "Phone camera photo", url);
            return Results.Ok(new { url });
        }).AllowAnonymous();

        // Video is a desktop-only extra: it needs room on disk the hosted box does not give each seller.
        app.MapPost("/p/{token}/video", (string token) =>
            Phone(token) is null ? Results.NotFound() : Results.BadRequest(new { error = "Video is not available on the web app." }))
            .AllowAnonymous();
    }

    // ── helpers ──

    private static Session? Phone(string token)
    {
        if (token is not { Length: 32 } || !ByToken.TryGetValue(token, out var s)) return null;
        if (DateTimeOffset.UtcNow - s.Touched > Idle) { ByToken.TryRemove(token, out _); ByOwner.TryRemove(s.Owner, out _); return null; }
        return s;
    }

    private static Session? Mine(HttpContext http)
    {
        if (HostedAuth.CurrentUserId(http) is not long owner) return null;
        if (!ByOwner.TryGetValue(owner, out var token)) return null;
        var s = Phone(token);
        if (s is not null) s.Touched = DateTimeOffset.UtcNow;
        return s;
    }

    private static void Seen(Session s) { s.LastSeen = DateTimeOffset.UtcNow; s.Touched = s.LastSeen; s.EverConnected = true; }

    private static bool Live(Session s) => s.EverConnected && DateTimeOffset.UtcNow - s.LastSeen < TimeSpan.FromSeconds(25);

    private static byte[]? Fresh(Session s) =>
        s.Preview is { } p && DateTimeOffset.UtcNow - s.PreviewAt < TimeSpan.FromSeconds(15) ? p : null;

    private static void StorePreview(Session s, byte[] frame)
    {
        if (frame.Length < 500) return;
        s.Preview = frame; s.PreviewAt = DateTimeOffset.UtcNow; s.Touched = s.PreviewAt;
        Interlocked.Increment(ref s.PreviewSeq);
        Session.Fire(ref s.PreviewReady);
    }

    private static object Payload(Session s, bool shoot, string command) => new
    {
        shoot, command, maxVideoSeconds = 0, seq = Interlocked.Read(ref s.SettingsSeq),
        zoom = s.Zoom, torch = s.Torch, flash = s.Flash, exposure = s.Exposure, focus = s.Focus,
        whiteBalance = s.WhiteBalance, lens = s.Lens, facing = s.Facing, level = s.Level
    };

    private static PhoneCapture.Status StatusOf(Session s, HttpContext http)
    {
        var url = $"{http.Request.Scheme}://{http.Request.Host}/p/{s.Token}";
        string[] shots; lock (s.Gate) shots = [.. s.Shots];
        return new(true, url, Live(s), shots.Length, shots, QrCode.ToSvg(url), null, Fresh(s) is not null,
                   s.EverConnected, false, [], 0,
                   s.Zoom, s.Torch, s.CanTorch, s.CapW, s.CapH,
                   s.Flash, s.Exposure, s.Focus, s.WhiteBalance, s.Lens, s.Facing, s.Level,
                   s.CanExposure, s.CanFocus, s.CanMacro, s.CanWhiteBalance, s.CanTap, s.CanMultiCamera,
                   s.ZoomMin, s.ZoomMax, s.Lenses,
                   "", "", s.ZoomOptical, "",
                   PhoneSending: DateTimeOffset.UtcNow - s.PhoneSending < TimeSpan.FromMinutes(3),
                   QuickPhotoOpen: false, SecureRefused: false, SecureRefusedBy: "");
    }

    private static void Sweep()
    {
        foreach (var kv in ByToken)
            if (DateTimeOffset.UtcNow - kv.Value.Touched > Idle) { ByToken.TryRemove(kv.Key, out _); ByOwner.TryRemove(kv.Value.Owner, out _); }
    }

    private static string? Pick(string? value, params string[] allowed) =>
        value is not null && Array.IndexOf(allowed, value) >= 0 ? value : null;

    /// <summary>
    /// The desktop's phone page, plus a wrapper that adds the CSRF header the hosted app requires on
    /// every POST. The phone never signed in, but it does hold the cookie its first page load issued.
    /// </summary>
    private static string PhonePage(string token) => PhoneCapture.PageHtml(token).Replace("<head>", """
        <head><script>
        (()=>{const of=window.fetch.bind(window);
        const ck=n=>(document.cookie.split('; ').find(c=>c.startsWith(n+'='))||'').slice(n.length+1);
        async function csrf(){let c=ck('ing_csrf');if(!c){await of('/api/auth/csrf',{credentials:'same-origin'});c=ck('ing_csrf');}return decodeURIComponent(c||'');}
        window.fetch=async(u,o)=>{if(o&&o.method&&o.method.toUpperCase()!=='GET'){const h=new Headers(o.headers||{});h.set('X-CSRF-Token',await csrf());o={...o,headers:h,credentials:'same-origin'};}return of(u,o);};})();
        </script>
        """, StringComparison.Ordinal);

    private const string Expired = "<!doctype html><meta name=viewport content='width=device-width'><body style='font:20px system-ui;padding:32px;background:#111;color:#eee'>This camera link has expired. On your computer, open Photo Box and press Use my phone again.";
}
