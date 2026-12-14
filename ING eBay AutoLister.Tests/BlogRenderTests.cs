using ING_eBay_AutoLister.Services;

namespace ING_eBay_AutoLister.Tests;

public class BlogRenderTests
{
    [Fact]
    public void Article_html_loses_anything_that_can_run_and_keeps_heading_ids()
    {
        var clean = Blog.Sanitize("<h2 id=\"a\" onclick=\"x()\">A</h2><script>x()</script><iframe src=\"//e\"></iframe><a href=\"javascript:x()\">l</a>");

        Assert.Contains("id=\"a\"", clean);
        Assert.DoesNotContain("onclick", clean);
        Assert.DoesNotContain("<script", clean);
        Assert.DoesNotContain("<iframe", clean);
        Assert.DoesNotContain("javascript:", clean);
    }

    [Fact]
    public void Contents_follow_the_takeaways_and_leave_out_the_faq()
    {
        var html = Blog.WithContents("<h2>Key takeaways</h2><ul><li>k</li></ul><p>p</p><h2 id=\"one\">One</h2><h2 id=\"faq\">FAQ</h2>");

        Assert.True(html.IndexOf("<li>k</li>", StringComparison.Ordinal) < html.IndexOf("Table of contents", StringComparison.Ordinal));
        Assert.True(html.IndexOf("Table of contents", StringComparison.Ordinal) < html.IndexOf("<p>p</p>", StringComparison.Ordinal));
        Assert.Contains("href=\"#one\"", html);
        Assert.DoesNotContain("href=\"#faq\"", html);
    }
}
