using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AngleSharp.Html.Parser;
using Ganss.Xss;

namespace ING_eBay_AutoLister.Services;

/// <summary>
/// The public blog at /blog and /blog/{slug}. HeyCatch writes the articles; these pages read them
/// from its API and render them on the server (https://heycatch.ai/blog-agents.md). Hosted build
/// only. Nothing is stored here beyond a two-minute cache, with the last good copy kept for when
/// the API is down.
/// </summary>
public static class Blog
{
    private const string Domain = "https://app.inglisting.com";
    private const string ApiBase = "https://api.heycatch.ai/v1";
    private static readonly TimeSpan Fresh = TimeSpan.FromSeconds(120);

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(6) };
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime At, JsonNode Body)> Cache = new();

    private enum State { Ok, Missing, Unavailable }

    public static void MapBlog(WebApplication app, bool? hosted = null)
    {
        if (!(hosted ?? HostedAuth.IsHostedBuild)) return;
        var key = app.Configuration["HEYCATCH_API_KEY"] ?? "";
        string[] verbs = [HttpMethods.Get, HttpMethods.Head];

        app.MapMethods("/blog", verbs, async () =>
        {
            var (_, articles) = await ListAsync(key);
            return Html(IndexPage(articles));
        }).AllowAnonymous();

        app.MapMethods("/blog/{slug}", verbs, async (string slug) =>
        {
            var (state, body) = await GetAsync(key, "/articles/" + Uri.EscapeDataString(slug), "");
            if (state == State.Ok && body?["article"] is JsonObject article) return Html(ArticlePage(article));
            return state == State.Unavailable
                ? Html(Message("The blog is briefly unavailable", "Please try again in a few minutes."), 503)
                : Html(Message("Page not found", "There is no article at this address."), 404);
        }).AllowAnonymous();

        // Lets the static pages hide their "Blog" link while there is nothing to read.
        app.MapGet("/api/blog/count", async () =>
        {
            var (_, body) = await GetAsync(key, "/articles", "&limit=1&offset=0");
            return Results.Ok(new { total = Int(body?["total"]) });
        }).AllowAnonymous();

        app.MapMethods("/sitemap.xml", verbs, async () =>
        {
            var (_, articles) = await ListAsync(key);
            return Results.Content(Sitemap(articles), "application/xml; charset=utf-8");
        }).AllowAnonymous();
    }

    // ── HeyCatch ──────────────────────────────────────────────────────────────────────────────

    private static async Task<(State, JsonNode?)> GetAsync(string key, string path, string query)
    {
        if (string.IsNullOrWhiteSpace(key)) return (State.Unavailable, null);
        var cacheKey = path + query;
        var have = Cache.TryGetValue(cacheKey, out var cached);
        if (have && DateTime.UtcNow - cached.At < Fresh) return (State.Ok, cached.Body);

        try
        {
            var url = $"{ApiBase}{path}?key={Uri.EscapeDataString(key)}{query}";
            var response = await Http.GetAsync(url);
            if (response.StatusCode == HttpStatusCode.TooManyRequests
                && response.Headers.RetryAfter?.Delta is { TotalSeconds: <= 5 } wait)
            {
                response.Dispose();
                await Task.Delay(wait);
                response = await Http.GetAsync(url); // once, never a loop
            }

            using (response)
            {
                if (response.StatusCode == HttpStatusCode.NotFound) { Cache.TryRemove(cacheKey, out _); return (State.Missing, null); }
                if (response.StatusCode == HttpStatusCode.Forbidden) { Cache.Clear(); return (State.Missing, null); } // revoked: empty state
                if (response.IsSuccessStatusCode && JsonNode.Parse(await response.Content.ReadAsStringAsync()) is { } body)
                {
                    if (Cache.Count > 500) Cache.Clear();
                    Cache[cacheKey] = (DateTime.UtcNow, body);
                    return (State.Ok, body);
                }
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException) { }

        return have ? (State.Ok, cached.Body) : (State.Unavailable, null);
    }

    /// <summary>Every published article, newest first, 50 at a time until <c>total</c> is reached.</summary>
    private static async Task<(State, List<JsonObject>)> ListAsync(string key)
    {
        var all = new List<JsonObject>();
        for (var offset = 0; offset < 5000; offset += 50)
        {
            var (state, body) = await GetAsync(key, "/articles", $"&limit=50&offset={offset}");
            if (state != State.Ok || body?["articles"] is not JsonArray page) return (state, all);
            all.AddRange(page.OfType<JsonObject>());
            if (page.Count == 0 || offset + 50 >= Int(body["total"])) break;
        }
        return (State.Ok, all);
    }

    private static string Text(JsonNode? node) => node is JsonValue v && v.TryGetValue(out string? s) ? s : "";
    private static int Int(JsonNode? node) => node is JsonValue v && v.TryGetValue(out int n) ? n : 0;

    // ── Rendering ─────────────────────────────────────────────────────────────────────────────

    /// <summary>Sanitises article HTML, keeping heading ids for the table of contents.</summary>
    public static string Sanitize(string html)
    {
        var sanitizer = new HtmlSanitizer();
        sanitizer.AllowedTags.Clear();
        foreach (var tag in "h2 h3 h4 p ul ol li table thead tbody tfoot tr th td a blockquote strong em b i code pre br hr".Split(' '))
            sanitizer.AllowedTags.Add(tag);
        sanitizer.AllowedAttributes.Clear();
        foreach (var attribute in new[] { "href", "title", "id", "colspan", "rowspan" })
            sanitizer.AllowedAttributes.Add(attribute);
        sanitizer.AllowedSchemes.Clear();
        foreach (var scheme in new[] { "http", "https", "mailto" }) sanitizer.AllowedSchemes.Add(scheme);
        return sanitizer.Sanitize(html);
    }

    /// <summary>Puts a table of contents after the Key takeaways list, or on top when there is none.</summary>
    public static string WithContents(string cleanHtml)
    {
        var document = new HtmlParser().ParseDocument("<body>" + cleanHtml + "</body>");
        var body = document.Body!;
        var headings = body.QuerySelectorAll("h2[id]").Where(h => h.Id is not (null or "" or "faq")).ToList();
        if (headings.Count == 0) return body.InnerHtml;

        var toc = document.CreateElement("nav");
        toc.ClassName = "toc";
        toc.InnerHtml = "<h2>Table of contents</h2><ul>" + string.Concat(headings.Select(h =>
            $"<li><a href=\"#{E(h.Id!)}\">{E(h.TextContent.Trim())}</a></li>")) + "</ul>";

        var takeaways = body.QuerySelectorAll("h2")
            .FirstOrDefault(h => h.TextContent.Trim().Equals("Key takeaways", StringComparison.OrdinalIgnoreCase));
        var list = takeaways?.NextElementSibling;
        if (list is { LocalName: "ul" or "ol" }) list.ParentElement!.InsertBefore(toc, list.NextSibling);
        else body.InsertBefore(toc, body.FirstChild);
        return body.InnerHtml;
    }

    private static string E(string value) => WebUtility.HtmlEncode(value);

    private static string Byline(JsonObject a)
    {
        var date = Text(a["published"]);
        if (DateTime.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            date = d.ToString("MMMM d, yyyy", CultureInfo.InvariantCulture);
        var minutes = Int(a["read_time"]);
        return E(minutes > 0 ? $"{date} · {minutes} min read" : date);
    }

    private static string IndexPage(List<JsonObject> articles)
    {
        var list = articles.Count == 0
            ? "<p>No articles yet.</p>"
            : "<ul class=\"posts\">" + string.Concat(articles.Select(a =>
                $"<li><a href=\"/blog/{E(Uri.EscapeDataString(Text(a["slug"])))}\">{E(Text(a["title"]))}</a><span>{Byline(a)}</span></li>")) + "</ul>";
        return Layout("Blog | ING Listing Engine",
            "<link rel=\"canonical\" href=\"" + Domain + "/blog\">" +
            "<meta name=\"description\" content=\"Articles on selling on eBay from ING Listing Engine.\">",
            "<h1>Blog</h1>" + list);
    }

    private static string ArticlePage(JsonObject a)
    {
        var title = Text(a["title"]);
        var description = Text(a["meta_description"]);
        var canonical = $"{Domain}/blog/{Uri.EscapeDataString(Text(a["slug"]))}";

        var head = new StringBuilder()
            .Append($"<meta name=\"description\" content=\"{E(description)}\">")
            .Append($"<link rel=\"canonical\" href=\"{E(canonical)}\">")
            .Append($"<meta property=\"og:title\" content=\"{E(title)}\">")
            .Append($"<meta property=\"og:description\" content=\"{E(description)}\">")
            .Append("<meta property=\"og:type\" content=\"article\">")
            .Append($"<meta property=\"og:url\" content=\"{E(canonical)}\">")
            .Append($"<meta name=\"twitter:description\" content=\"{E(description)}\">");

        if (a["jsonLd"] is JsonObject { Count: > 0 } jsonLd)
        {
            var copy = jsonLd.DeepClone().AsObject();
            if (!copy.ContainsKey("url")) { copy["url"] = canonical; copy["mainEntityOfPage"] = canonical; }
            // The default encoder already writes every '<' as <; the Replace states the rule.
            head.Append("<script type=\"application/ld+json\">")
                .Append(copy.ToJsonString().Replace("<", "\\u003c"))
                .Append("</script>");
        }

        var language = Text(a["language"]);
        var attributes = "";
        if (language.Length > 0 && !language.StartsWith("en", StringComparison.OrdinalIgnoreCase))
        {
            attributes = $" lang=\"{E(language)}\"";
            if (language.Split('-')[0] is "ar" or "he" or "fa" or "ur") attributes += " dir=\"rtl\"";
        }

        var image = Text(a["hero_image_url"]);
        if (image.Length == 0) image = Text(a["featured_image"]);
        var picture = image.StartsWith("https://", StringComparison.Ordinal) ? $"<img src=\"{E(image)}\" alt=\"\">" : "";

        return Layout($"{title} | ING Listing Engine", head.ToString(),
            $"<article{attributes}><h1>{E(title)}</h1><p class=\"byline\">{Byline(a)}</p>{picture}" +
            WithContents(Sanitize(Text(a["content_html"]))) + "</article>");
    }

    private static string Message(string title, string line) =>
        Layout(title + " | ING Listing Engine", "<meta name=\"robots\" content=\"noindex\">",
            $"<h1>{E(title)}</h1><p>{E(line)}</p><p><a href=\"/blog\">Back to the blog</a></p>");

    private static string Sitemap(List<JsonObject> articles)
    {
        var xml = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?><urlset xmlns=\"http://www.sitemaps.org/schemas/sitemap/0.9\">")
            .Append($"<url><loc>{Domain}/blog</loc></url>");
        foreach (var a in articles)
        {
            xml.Append($"<url><loc>{Domain}/blog/{E(Uri.EscapeDataString(Text(a["slug"])))}</loc>");
            var updated = Text(a["updated"]);
            if (updated.Length > 0) xml.Append($"<lastmod>{E(updated)}</lastmod>");
            xml.Append("</url>");
        }
        return xml.Append("</urlset>").ToString();
    }

    private static IResult Html(string html, int status = 200) =>
        Results.Content(html, "text/html; charset=utf-8", Encoding.UTF8, status);

    /// <summary>The landing page's own brand: same nav, colours and type as signin.html.</summary>
    private static string Layout(string title, string head, string main) =>
        $$"""
        <!DOCTYPE html>
        <html lang="en">
        <head>
        <meta charset="UTF-8">
        <meta name="viewport" content="width=device-width, initial-scale=1.0">
        <title>{{E(title)}}</title>
        {{head}}
        <link rel="icon" type="image/svg+xml" href="/favicon.svg">
        <style>
          :root{--ink:#082529;--ink-2:#0c3438;--gold:#c79a36;--gold-2:#e0bb63;--gold-ink:#241703;--paper:#eef2f2;--card:#fff;--line:#d6e0e0}
          *{box-sizing:border-box}
          body{margin:0;font-family:-apple-system,BlinkMacSystemFont,"Segoe UI",Roboto,Helvetica,Arial,sans-serif;color:var(--ink-2);background:var(--paper);line-height:1.6}
          .nav{background:var(--ink)}
          .wrap{max-width:780px;margin:0 auto;padding:0 20px}
          .nav .wrap{max-width:1100px;display:flex;align-items:center;justify-content:space-between;min-height:64px;gap:14px}
          .brand{color:#fff;font-weight:800;font-size:18px;text-decoration:none}
          .brand span{color:var(--gold-2)}
          .links{display:flex;align-items:center;gap:22px}
          .links a{color:#cfe0e2;font-weight:600;font-size:15px;text-decoration:none}
          .links a.btn{background:var(--gold);color:var(--gold-ink);padding:10px 16px;border-radius:10px;font-size:14px}
          main{background:var(--card);border:1px solid var(--line);border-radius:14px;padding:32px;margin:32px auto;max-width:780px;overflow-wrap:anywhere}
          h1,h2,h3{font-family:Georgia,"Times New Roman",serif;color:var(--ink);line-height:1.2}
          h1{font-size:36px;margin:0 0 10px}h2{font-size:26px;margin:32px 0 10px}h3{font-size:20px;margin:22px 0 6px}
          a{color:#0e6670}
          img{max-width:100%}
          .byline,.posts span{color:#5b7478;font-size:14px}
          .posts{list-style:none;padding:0;margin:20px 0 0}
          .posts li{padding:16px 0;border-top:1px solid var(--line)}
          .posts a{display:block;font-family:Georgia,serif;font-size:21px;color:var(--ink);text-decoration:none}
          .posts a:hover{color:var(--gold)}
          .toc{border:1px solid var(--line);border-left:4px solid var(--gold);border-radius:8px;padding:2px 18px;margin:24px 0;background:var(--paper)}
          .toc h2{font-size:18px;margin:12px 0 4px}
          table{display:block;overflow-x:auto;border-collapse:collapse}
          th,td{border:1px solid var(--line);padding:8px 10px;text-align:left}
          blockquote{margin:18px 0;padding:2px 18px;border-left:4px solid var(--gold);color:#3d5a5e}
          @media(max-width:600px){main{margin:0;border-radius:0;border:0;padding:24px 18px}h1{font-size:28px} }
        </style>
        <script type="module" src="/analytics.js"></script>
        </head>
        <body>
        <nav class="nav"><div class="wrap">
          <a class="brand" href="/signin.html">ING Listing Engine<span>™</span></a>
          <div class="links"><a href="/blog">Blog</a><a href="/signin.html">Sign in</a><a class="btn" href="/signup.html">Create free account</a></div>
        </div></nav>
        <main>{{main}}</main>
        </body>
        </html>
        """;
}
