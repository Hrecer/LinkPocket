using LinkPocket.Kernel;
using Xunit;

namespace LinkPocket.Modules.Tests;

/// <summary>
/// 页面元数据纯解析（L0 <see cref="RegexMetadataParser"/>）回归：
/// favicon 的书写差异（如 HTML5 **无引号属性**书写
/// &lt;link rel=icon href=//cdn/x.png&gt;），以及 SPA 空壳页
/// （&lt;title&gt; 为空、只有站点描述）的标题回落。
/// </summary>
public class MetadataParseTests
{
    private static string? FaviconOf(string html, string pageUrl = "https://example.com/")
        => RegexMetadataParser.Instance.Parse(html, new Uri(pageUrl)).FaviconUrl;

    private static PageMetadata MetaOf(string html, string pageUrl = "https://example.com/")
        => RegexMetadataParser.Instance.Parse(html, new Uri(pageUrl));

    [Fact]
    public void 无引号属性也能解析出图标_协议相对地址补https()
    {
        var html = "<head><link rel=icon href=//cdn.test/static/favicon.png></head>";
        Assert.Equal("https://cdn.test/static/favicon.png", FaviconOf(html));
    }

    [Fact]
    public void 属性顺序无关_href写在rel之前也能解析()
    {
        var html = "<link href=\"/static/app.png\" rel=\"icon\">";
        Assert.Equal("https://example.com/static/app.png", FaviconOf(html));
    }

    [Fact]
    public void 单引号与shortcut_icon同样识别()
    {
        var html = "<link rel='shortcut icon' href='https://cdn.test/i.ico'>";
        Assert.Equal("https://cdn.test/i.ico", FaviconOf(html));
    }

    [Fact]
    public void apple_touch_icon不算favicon_回落站点根()
    {
        var html = "<link rel=apple-touch-icon href=https://cdn.test/touch.png>";
        Assert.Equal("https://example.com/favicon.ico", FaviconOf(html));
    }

    [Fact]
    public void 跨行书写的标题折叠为单行()
    {
        // 标题元素里逐行书写：换行与缩进都是 HTML 空白
        var html = "<head><title id=\"title\">\n      主页\n      ⚡\n      示例站点\n    </title></head>";
        Assert.Equal("主页 ⚡ 示例站点", MetaOf(html).Title);
    }

    [Fact]
    public void 无图标扩展名的声明地址原样采用_不回落站点根()
    {
        var html = "<link rel=icon href=/handler>";
        Assert.Equal("https://example.com/handler", FaviconOf(html));
    }

    [Fact]
    public void 带查询串的无扩展名图标地址原样采用()
    {
        // 头像 / 图片服务的地址常无图标扩展名：<link rel="icon" href="https://img.test/avatar/<hash>?d=blank">
        // 旧实现按扩展名白名单误判并回落站点根（部分站点的根路径是 404）
        var html = "<link rel=\"icon\" href=\"https://img.test/avatar/2fbd223c8ccde74c2e2ac9f9662249f6?d=blank\">";
        Assert.Equal(
            "https://img.test/avatar/2fbd223c8ccde74c2e2ac9f9662249f6?d=blank",
            FaviconOf(html));
    }

    [Fact]
    public void 没有link标签时回落站点根()
    {
        Assert.Equal("https://example.com/favicon.ico", FaviconOf("<head><title>x</title></head>"));
    }

    [Fact]
    public void 空title时回落到页面描述_SPA空壳也能解析出标题()
    {
        // SPA 首页：<title></title> 由前端脚本稍后写入，HTML 里只有站点描述
        var html = "<head><title></title><meta name=\"keywords\" content=\"示例站点\">"
                   + "<meta name=\"description\" content=\"示例站点\"></head>";
        var meta = MetaOf(html);
        Assert.Equal("示例站点", meta.Title);
        Assert.Equal("示例站点", meta.Description);
    }

    [Fact]
    public void 空title时优先回落到og_site_name()
    {
        var html = "<head><title></title><meta property=\"og:site_name\" content=\"站点名\">"
                   + "<meta name=\"description\" content=\"一段更长的描述\"></head>";
        Assert.Equal("站点名", MetaOf(html).Title);
    }

    [Fact]
    public void 空title时application_name先于描述()
    {
        var html = "<head><title>   </title><meta name=\"application-name\" content=\"应用名\">"
                   + "<meta name=\"description\" content=\"描述\"></head>";
        Assert.Equal("应用名", MetaOf(html).Title);
    }

    [Fact]
    public void 非空title不被描述覆盖()
    {
        var html = "<head><title>真标题</title><meta name=\"description\" content=\"描述\"></head>";
        Assert.Equal("真标题", MetaOf(html).Title);
    }

    [Fact]
    public void 非空title优先于社交标题()
    {
        // 社交标题常写站点通用名（多个语言子站共用）；浏览器标签页显示的是 <title>
        var html = "<head><title>页面标题 - 子站A</title>"
                   + "<meta property=\"og:title\" content=\"站点通用名\">"
                   + "<meta name=\"twitter:title\" content=\"推文标题\"></head>";
        Assert.Equal("页面标题 - 子站A", MetaOf(html).Title);
    }

    [Fact]
    public void 空title时才回落到社交标题()
    {
        var html = "<head><title>   </title><meta name=\"twitter:title\" content=\"推文标题\"></head>";
        Assert.Equal("推文标题", MetaOf(html).Title);
    }
}
