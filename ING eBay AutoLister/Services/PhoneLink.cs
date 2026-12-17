using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace ING_eBay_AutoLister.Services;

/// <summary>
/// Hosted "use my phone as the camera". The desktop build does this over the LAN on its own port;
/// the hosted app cannot, so the signed-in browser mints a short-lived link, shows it as a QR code,
/// and the phone opens it, takes a photo and posts it back to the same server. The browser polls
/// for new photos and feeds them to the AI listing.
/// </summary>
/// <remarks>
/// The phone is not signed in, so the link's random token is the only credential it holds. It can do
/// exactly one thing: add a photo to that one link's inbox. It cannot read anything back; only the
/// signed-in owner of the link can poll and fetch. Links expire after 30 minutes and hold 20 photos.
/// </remarks>
public static class PhoneLink
{
    private sealed class Link(long owner)
    {
        public long Owner { get; } = owner;
        public DateTime Created { get; } = DateTime.UtcNow;
        public List<(byte[] Bytes, string Mime)> Photos { get; } = [];
    }

    private static readonly ConcurrentDictionary<string, Link> Links = new();
    private static readonly TimeSpan Life = TimeSpan.FromMinutes(30);
    private const int MaxPhotos = 20;
    private const int MaxBytes = 15 * 1024 * 1024;

    public static void MapPhoneLink(WebApplication app, bool? hosted = null)
    {
        if (!(hosted ?? HostedAuth.IsHostedBuild)) return;

        app.MapPost("/api/phonelink/new", (HttpContext http) =>
        {
            Sweep();
            if (HostedAuth.CurrentUserId(http) is not long owner) return Results.Unauthorized();
            var token = Base64Url(RandomNumberGenerator.GetBytes(18));
            Links[token] = new Link(owner);
            var url = $"{http.Request.Scheme}://{http.Request.Host}/c/{token}";
            return Results.Ok(new { token, url, qrSvg = QrCode.ToSvg(url) });
        });

        app.MapGet("/api/phonelink/{token}/poll", (string token, HttpContext http) =>
            Owned(token, http, out var link)
                ? Results.Ok(new { count = Count(link!) })
                : Results.NotFound());

        app.MapGet("/api/phonelink/{token}/photo/{index:int}", (string token, int index, HttpContext http) =>
        {
            if (!Owned(token, http, out var link)) return Results.NotFound();
            lock (link!.Photos)
                return index >= 0 && index < link.Photos.Count
                    ? Results.File(link.Photos[index].Bytes, link.Photos[index].Mime)
                    : Results.NotFound();
        });

        // The phone's page. Open to anyone holding the token; it shows nothing but a camera button.
        app.MapGet("/c/{token}", (string token) =>
            Valid(token, out _)
                ? Results.Content(PhonePage, "text/html; charset=utf-8")
                : Results.Content("<!doctype html><meta name=viewport content='width=device-width'><body style='font:20px system-ui;padding:32px'>This camera link has expired. Make a new one on your computer.", "text/html; charset=utf-8", null, 404))
            .AllowAnonymous();

        app.MapPost("/api/phonelink/{token}/photo", async (string token, HttpContext http) =>
        {
            if (!Valid(token, out var link)) return Results.NotFound();
            var mime = http.Request.ContentType ?? "";
            if (!mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) return Results.BadRequest(new { error = "Send an image." });
            using var ms = new MemoryStream();
            var buf = new byte[81920]; int n;
            while ((n = await http.Request.Body.ReadAsync(buf)) > 0)
            {
                ms.Write(buf, 0, n);
                if (ms.Length > MaxBytes) return Results.StatusCode(413);
            }
            if (ms.Length == 0) return Results.BadRequest(new { error = "Empty photo." });
            lock (link!.Photos)
            {
                if (link.Photos.Count >= MaxPhotos) return Results.StatusCode(429);
                link.Photos.Add((ms.ToArray(), mime));
                return Results.Ok(new { count = link.Photos.Count });
            }
        }).AllowAnonymous();
    }

    private static int Count(Link l) { lock (l.Photos) return l.Photos.Count; }

    private static bool Valid(string token, out Link? link)
    {
        link = null;
        if (!Links.TryGetValue(token, out var l)) return false;
        if (DateTime.UtcNow - l.Created > Life) { Links.TryRemove(token, out _); return false; }
        link = l; return true;
    }

    private static bool Owned(string token, HttpContext http, out Link? link) =>
        Valid(token, out link) && HostedAuth.CurrentUserId(http) == link!.Owner;

    private static void Sweep()
    {
        foreach (var kv in Links) if (DateTime.UtcNow - kv.Value.Created > Life) Links.TryRemove(kv.Key, out _);
    }

    private static string Base64Url(byte[] b) =>
        Convert.ToBase64String(b).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    private const string PhonePage = """
<!doctype html><html lang="en"><head><meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<title>ING phone camera</title>
<style>
body{margin:0;font:18px system-ui,sans-serif;background:#0b1620;color:#eaf2f8;text-align:center;padding:28px 18px}
h1{font-size:22px;margin:8px 0 6px}p{color:#9fb3c4;margin:6px 0 22px}
button{width:100%;max-width:420px;padding:26px 12px;font-size:24px;font-weight:700;border:0;border-radius:18px;background:#d6a93c;color:#1b1405}
#msg{margin-top:22px;font-size:20px;min-height:30px}.ok{color:#7fe3b0}.bad{color:#ff8a8a}
</style></head><body>
<h1>ING phone camera</h1><p>Take a photo of the item. It appears on your computer and the AI lists it.</p>
<button id="go" type="button">&#128247; Take photo</button>
<input id="f" type="file" accept="image/*" capture="environment" hidden>
<div id="msg"></div>
<script>
const go=document.getElementById('go'),f=document.getElementById('f'),msg=document.getElementById('msg');
const token=location.pathname.split('/').pop();
function cookie(n){return (document.cookie.split('; ').find(c=>c.startsWith(n+'='))||'').slice(n.length+1)}
async function csrf(){ if(!cookie('ing_csrf')) await fetch('/api/auth/csrf',{credentials:'same-origin'}); return decodeURIComponent(cookie('ing_csrf')); }
go.onclick=()=>f.click();
f.onchange=async()=>{
  const file=f.files[0]; if(!file) return;
  msg.className=''; msg.textContent='Sending…'; go.disabled=true;
  try{
    const r=await fetch('/api/phonelink/'+token+'/photo',{method:'POST',credentials:'same-origin',
      headers:{'Content-Type':file.type||'image/jpeg','X-CSRF-Token':await csrf()},body:file});
    if(!r.ok) throw new Error(r.status===404?'This link expired. Make a new one on your computer.':'Could not send ('+r.status+').');
    msg.className='ok'; msg.textContent='Sent \u2713 Look at your computer. Tap to take another.';
  }catch(e){msg.className='bad';msg.textContent=e.message}
  go.disabled=false; f.value='';
};
</script></body></html>
""";
}
