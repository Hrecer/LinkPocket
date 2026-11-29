using System.Net;
using System.Net.Sockets;
using System.Text;
using CurlImpersonate.Enums;
using CurlImpersonate.Http;
using LinkPocket.Contracts;
using LinkPocket.Kernel;

namespace LinkPocket.Modules.Links;

/// <summary>
/// 元数据抓取的<b>网络层</b>（internal）：HttpClient 池化 + 10s 超时 + 手动跟随重定向（每跳校验）+ 浏览器 UA；
/// 外加两条兜底通道——<b>浏览器指纹</b>（curl-impersonate，过 TLS/HTTP2 指纹墙）与<b>浏览器内核渲染</b>
/// （宿主的 <see cref="PageRenderHook"/>，过 JS 人机校验墙）。编排（先试谁、何时算成功）在
/// <see cref="MetadataFetcher"/>；本类型只负责"把字节/HTML 取回来"。
/// </summary>
/// <remarks>
/// <para>
/// <b>抓取是"替用户访问一个地址"</b>，所以每跳都要过同一套判据：只许 http/https（挡 <c>file://</c> 这类
/// 本地协议）、连接前把目标地址解出来检查（挡**环回**与**链路本地** —— 前者是本机服务，后者含云环境的
/// 169.254.169.254 元数据端点）。<b>内网地址（10/172.16/192.168）照常放行</b>：书签管理器本来就会收藏
/// 自家路由器、NAS、内部站点，一刀切会把用户自己的页面挡在门外。
/// </para>
/// <para>
/// 正文只读到 2 MB（解析 &lt;head&gt; 元数据足够）：超出的部分**直接不读、按已有内容解析**，
/// 不因页面大而拒绝抓取（大页面也要能拿到标题与描述）；这个上限是读取预算，不是准入限制。
/// </para>
/// </remarks>
/// <summary>
/// 传输层"拿到了响应、但状态码不是 2xx"：与"连不上"分开表达。
/// 前者可能是站点在挑客户端（拒绝自动化访问），后者才是真的网络故障——
/// 调用方对两者的处置完全不同（前者可以降级成"站点要求验证"，后者必须如实报错）。
/// </summary>
internal sealed class TransportStatusException : Exception
{
    public TransportStatusException(int statusCode, Uri target, bool isHumanChallenge = false)
        : base($"page metadata fetch failed [{statusCode}]: {target}")
    {
        StatusCode = statusCode;
        IsHumanChallenge = isHumanChallenge;
    }

    /// <summary>HTTP 状态码。</summary>
    public int StatusCode { get; }

    /// <summary>
    /// 这次拒绝是不是"厂商在等人点一下"（Cloudflare Turnstile 一族）。
    /// <c>true</c> 才值得开窗口请用户点：静态封禁页点了也没用，开窗只会白打扰。
    /// </summary>
    public bool IsHumanChallenge { get; }
}

internal static class MetadataTransport
{
    /// <summary>正文读取上限（字节）：**截断预算，不是拒绝门槛**（够解析 &lt;head&gt; 即可）。</summary>
    internal const int MaxHtmlBytes = 2 * 1024 * 1024;

    /// <summary>图标资源上限（与 <c>FaviconCache</c> 的单文件护栏同值）：有站点直接拿上千像素的品牌图当图标。</summary>
    internal const int MaxIconBytes = 4 * 1024 * 1024;

    /// <summary>重定向跳数上限（手动跟随：每跳都要重新校验）。</summary>
    private const int MaxRedirects = 5;

    private static readonly HttpClient Client = CreateClient(allowLocalMapping: false);

    /// <summary>
    /// HTTPS 域名专用客户端：允许域名解析到本机回环（证书仍按原域名校验）。
    /// 由 <see cref="TargetGuard.AllowsLocalMapping"/> 判定，字面 IP / localhost / HTTP 不走这里。
    /// </summary>
    private static readonly HttpClient ClientLocalMapping = CreateClient(allowLocalMapping: true);

    /// <summary>
    /// 反爬兜底客户端（curl-impersonate：真实浏览器 TLS/HTTP2 指纹），懒加载。
    /// <c>null</c> = 原生库初始化失败（提取/加载失败）——兜底缺位但主路径照常，抓取整体不因兜底陪葬。
    /// </summary>
    private static readonly Lazy<HttpClient?> ImpersonatingClient = new(CreateImpersonatingClient);

    /// <summary>
    /// 系统代理地址；<c>null</c> = 未配代理。
    /// </summary>
    /// <remarks>
    /// <b>为什么必须单独认出来</b>：本机代理天然是 <c>127.0.0.1</c> / <c>localhost</c>，而下面
    /// <see cref="IsAllowed"/> 的 SSRF 守护又正是要挡环回地址 —— 两者撞在一起，结果就是
    /// <b>只要系统装了代理，元数据抓取就 100% 失败</b>（<c>refused to connect (loopback/link-local)</c>）。
    /// 浏览器走系统代理一切正常、工具却抓不到，就是这一条。
    /// </remarks>
    private static readonly Uri? SystemProxy = ResolveSystemProxy();

    private static Uri? ResolveSystemProxy()
    {
        try
        {
            var proxy = HttpClient.DefaultProxy;
            if (proxy is null) return null;

            // 探测用一个不可能被直连的名字：有代理时返回代理地址，无代理时返回探测目标本身。
            var probe = new Uri("http://linkpocket-proxy-probe.invalid/");
            var resolved = proxy.GetProxy(probe);
            return resolved is not null && resolved.Host != probe.Host ? resolved : null;
        }
        catch
        {
            return null;   // 探测不出代理就当没代理：守护保持最严口径
        }
    }

    private static HttpClient CreateClient(bool allowLocalMapping)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,   // 重定向由 DownloadAsync 手动跟随并逐跳校验
            ConnectTimeout = TimeSpan.FromSeconds(10),
            ConnectCallback = allowLocalMapping ? ConnectAllowingLocalMappingAsync : ConnectPublicAsync,
        };

        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        // 默认是 HTTP/1.1；真实浏览器走 h2。部分站点（Cloudflare 前置的）只对 h2 放行。
        client.DefaultRequestVersion = HttpVersion.Version20;
        client.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
        client.DefaultRequestHeaders.Add("User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
        // 补齐浏览器常规请求头：只带 UA 的"裸请求"会被不少站点（含部分 CDN）直接判为机器人。
        client.DefaultRequestHeaders.Add("Accept",
            "text/html,application/xhtml+xml,application/xml;q=0.9,image/avif,image/webp,*/*;q=0.8");
        client.DefaultRequestHeaders.Add("Accept-Language", "zh-CN,zh;q=0.9,en;q=0.8");
        client.DefaultRequestHeaders.Add("Upgrade-Insecure-Requests", "1");
        return client;
    }

    /// <summary>
    /// 指纹兜底：部分站点（阿里云 WAF / Cloudflare 前置）按客户端指纹拦截脚本类请求——
    /// 同为浏览器 UA + 完整请求头，Chrome 能过、.NET / curl 一律 503/403（部分站点即此例，
    /// 实测 curl-impersonate 的 Chrome 指纹直接 200）。配置与主路径同强度：10s 超时、
    /// 不自动跟随重定向（仍由 <see cref="DownloadAsync"/> 逐跳校验）。
    /// </summary>
    private static HttpClient? CreateImpersonatingClient()
    {
        try
        {
            // 单文件发布：先按完整路径把 curl 原生库装进进程；包内解析器随后按名字即可命中。
            EmbeddedNativeBootstrap.PreloadCurl();

            var options = new CurlHandlerOptions
            {
                // 固定为已实测通过的口径；跟进更新由升级 CurlImpersonate 包完成
                BrowserProfile = BrowserProfile.Chrome142,
                AllowAutoRedirect = false,
                FollowRedirects = false,
                ConnectTimeout = TimeSpan.FromSeconds(10),
                Timeout = TimeSpan.FromSeconds(10),
                MaxResponseBodyBytes = MaxHtmlBytes,
            };

            if (SystemProxy is { } proxy)
            {
                options.UseProxy = true;
                options.ProxyUri = proxy;
            }
            else
            {
                // 与主路径对齐：探测不到系统代理就直连，不引入第三套"环境变量代理"口径
                options.UseProxy = false;
            }

            return new HttpClient(new CurlHandler(options)) { Timeout = TimeSpan.FromSeconds(10) };
        }
        catch (Exception ex)
        {
            // 兜底原生资产缺失/加载失败：如实记录后降级为"无兜底"，主路径与整体抓取不受影响
            LpLog.Warn("curl-impersonate failed to initialize; metadata anti-bot fallback disabled",
                ex, category: "links.metadata");
            return null;
        }
    }

    /// <summary>URL 是否为合法的 http/https 绝对地址（LP.VAL.005 判定口径）。</summary>
    public static bool IsValidUrl(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri)
           && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    /// <summary>抓取 HTML（逐跳校验重定向）；非 2xx / 网络错误一律抛 <see cref="EngineException"/>。
    /// 页面正文过大**不抛错**：只读前 <see cref="MaxHtmlBytes"/> 字节（解析 head 足够）。</summary>
    internal static async Task<(string Html, Uri FinalUri)> DownloadAsync(string url, CancellationToken ct)
    {
        var current = new Uri(url);

        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            using var response = await SendAsync(current, ct).ConfigureAwait(false);

            if (IsRedirect(response.StatusCode))
            {
                var location = response.Headers.Location
                    ?? throw new EngineException(EngineErrors.Of(
                        EngineErrors.NetworkError, $"redirect without Location header: {current}"));

                var next = location.IsAbsoluteUri ? location : new Uri(current, location);
                if (!IsValidUrl(next.AbsoluteUri))
                {
                    throw new EngineException(EngineErrors.Of(
                        EngineErrors.InvalidUrl, $"redirect left http/https: {next.AbsoluteUri}"));
                }

                current = next;
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                // 抛"拿到了响应但状态码不行"这一支：调用方要能区分"站点拒绝了"（有救的说法）
                // 与"根本连不上"（DNS/超时/TLS，如实报错），别让两者都退化成一个 LP.ENG.002。
                // 顺带判一次"是不是在等人点一下"——那决定后面要不要开窗口，而不是白跑一次离屏渲染。
                // 404/410 这类"没有这个页面"不参与判定：页面不存在时不该弹人机窗口。
                var humanChallenge = CanBeHumanChallenge(response.StatusCode)
                    && await LooksLikeHumanChallengeAsync(response).ConfigureAwait(false);
                throw new TransportStatusException((int)response.StatusCode, current, humanChallenge);
            }

            // 不按 Content-Length 拒绝：大页面照样要能抓元数据；读端到 </head> 就停（找不到才读到 2MB）。
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var html = await ReadHtmlAsync(response.Content, ct).ConfigureAwait(false);
            sw.Stop();
            // 快路径的可观测面：正常站点只该看到这一条（debug 级，缺省不刷屏）；兜底另有 Info 日志。
            LpLog.Debug($"metadata http {sw.ElapsedMilliseconds} ms ({html.Length} chars): {current.Host}",
                category: "links.metadata");
            return (html, current);
        }

        throw new EngineException(EngineErrors.Of(
            EngineErrors.NetworkError, $"too many redirects (>{MaxRedirects}): {url}", retryable: false));
    }

    /// <summary>响应头里有没有 Cloudflare 的"这是挑战页"标记（最干净、不必读正文）。</summary>
    private static bool HasChallengeHeader(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("cf-mitigated", out var values)) return false;

        foreach (var value in values)
            if (value.Contains("challenge", StringComparison.OrdinalIgnoreCase))
                return true;

        return false;
    }

    /// <summary>
    /// 这次非 2xx 响应背后是不是"厂商在等人点一下"（Cloudflare Turnstile 一族）。
    /// <para>
    /// 先看头：托管挑战会带 <c>cf-mitigated: challenge</c>，这是最干净的信号；再看正文指纹。
    /// 正文必须**同时**是"挑战页壳"且带人机指纹——只在普通页面里引用一句
    /// <c>challenges.cloudflare.com</c>（例如登录组件）不算，开窗就是白打扰用户。
    /// </para>
    /// </summary>
    private static async Task<bool> LooksLikeHumanChallengeAsync(HttpResponseMessage response)
    {
        if (HasChallengeHeader(response)) return true;

        try
        {
            var html = await ReadExcerptAsync(response.Content).ConfigureAwait(false);
            return AntiBotInterstitial.Detect(html) && AntiBotInterstitial.IsHumanChallenge(html);
        }
        catch (Exception ex)
        {
            // 探测失败只影响"要不要开窗口"这一个判断，不改变错误本身的结论
            LpLog.Debug($"challenge probe failed: {ex.GetType().Name}", "links.metadata");
            return false;
        }
    }

    /// <summary>
    /// 状态码本身是否属于"可能被挑战"的拒绝：404/410 这类"没有这个页面"不参与人机判定，
    /// 否则一个碰巧带 Cloudflare 字样的错误页也会弹窗。
    /// </summary>
    private static bool CanBeHumanChallenge(HttpStatusCode status)
        => status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.MethodNotAllowed
            or HttpStatusCode.NotAcceptable or HttpStatusCode.UnavailableForLegalReasons
            || (int)status >= 500;

    /// <summary>只读一小段正文做指纹匹配（挑战页都在几万字节内，16 KB 足够，不必读满 2 MB）。</summary>
    private static async Task<string> ReadExcerptAsync(HttpContent content)
    {
        const int probeBytes = 16 * 1024;
        await using var stream = await content.ReadAsStreamAsync(CancellationToken.None).ConfigureAwait(false);
        var buffer = new byte[probeBytes];
        var read = await stream.ReadAsync(buffer, CancellationToken.None).ConfigureAwait(false);
        return Encoding.UTF8.GetString(buffer, 0, read);
    }

    /// <summary>
    /// 发一跳 GET。主路径被反爬墙拦下（403/503）时，同一地址改用浏览器指纹客户端重试<b>一次</b>——
    /// 其余响应（含重试后的 4xx/5xx）原样交给调用方按既有口径处理。
    /// </summary>
    private static async Task<HttpResponseMessage> SendAsync(Uri target, CancellationToken ct)
    {
        var client = TargetGuard.AllowsLocalMapping(target) ? ClientLocalMapping : Client;
        var response = await client.GetAsync(target, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!IsBotWall(response.StatusCode))
            return response;

        // 反爬墙（含 Cloudflare 托管挑战）先让浏览器指纹客户端试一次：一次请求通常 <1s，
        // 而真实浏览器窗口要用户亲手点，是最低效的一档。部分站点只挑 TLS/HTTP2 指纹，
        // 指纹客户端能直接拿到真页面；只有指纹仍被挑战时才升级到人机窗口
        // （判据在 DownloadAsync，窗口在 MetadataFetcher）。
        var fallback = ImpersonatingClient.Value;
        if (fallback is null)
            return response;   // 兜底不可用：维持主路径结果，按原口径如实报错

        var blocked = (int)response.StatusCode;
        response.Dispose();

        // 兜底与主路径同一套 SSRF 判据；配了系统代理时由代理解析（等同主路径 ConnectPublicAsync 的 toProxy 口径）
        if (SystemProxy is null)
            await EnsurePublicHostAsync(target, ct).ConfigureAwait(false);

        LpLog.Info($"metadata fetch blocked [{blocked}] (non-browser client?); retrying with browser fingerprint: {target.Host}",
            category: "links.metadata");

        return await fallback.GetAsync(target, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 同一地址改用浏览器指纹客户端再读一次 HTML；失败一律返回 <c>null</c>（兜底不成不影响主路径结论）。
    /// 与主路径同一套判据：连接前环回 / 链路本地校验、2 MB 读取上限（超出截断、不拒绝）、10 s 超时。
    /// </summary>
    internal static async Task<string?> TryGetImpersonatedHtmlAsync(Uri target, CancellationToken ct)
    {
        var fallback = ImpersonatingClient.Value;
        if (fallback is null) return null;

        try
        {
            // 配了系统代理时由代理解析（与 SendAsync 的 toProxy 口径一致）
            if (SystemProxy is null)
                await EnsurePublicHostAsync(target, ct).ConfigureAwait(false);

            using var response = await fallback
                .GetAsync(target, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;

            return await ReadHtmlAsync(response.Content, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LpLog.Warn($"browser fingerprint retry failed: {target.Host}", ex, category: "links.metadata");
            return null;
        }
    }

    /// <summary>
    /// favicon 下载的浏览器指纹兜底（装配给 <c>FaviconCache.ImpersonatedDownloader</c>，由 Links 模块在装配时接上）：
    /// 手动跟随重定向（每跳过环回/链路本地判据）、4 MB 图标资源上限、10s 超时；失败返回 <c>null</c>（调用方按原口径处理）。
    /// 这里的 4 MB 是**图标文件**的护栏（不是页面上限）：超过它按下载失败处理，绝不落半截。
    /// </summary>
    internal static async Task<byte[]?> TryGetBytesImpersonatedAsync(string url, CancellationToken ct)
    {
        var fallback = ImpersonatingClient.Value;
        if (fallback is null || !IsValidUrl(url)) return null;

        var current = new Uri(url);
        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            if (SystemProxy is null)
                await EnsurePublicHostAsync(current, ct).ConfigureAwait(false);

            using var response = await fallback.GetAsync(current, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

            if (IsRedirect(response.StatusCode))
            {
                var location = response.Headers.Location;
                if (location is null) return null;
                var next = location.IsAbsoluteUri ? location : new Uri(current, location);
                if (!IsValidUrl(next.AbsoluteUri)) return null;
                current = next;
                continue;
            }

            if (!response.IsSuccessStatusCode) return null;
            if (response.Content.Headers.ContentLength is long declared && declared > MaxIconBytes) return null;

            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > MaxIconBytes) return null;   // 图标超限：不落半截
                buffer.Write(chunk, 0, read);
            }

            return buffer.Length == 0 ? null : buffer.ToArray();
        }

        return null;
    }

    /// <summary>
    /// 读取正文；**读到 <c>&lt;/head&gt;</c> 就停**（元数据全在 head 里），找不到 head 才读到 2MB 上限。
    /// 字符集按响应头 charset → BOM → 页内 &lt;meta&gt; 声明 → UTF-8 兜底解码（见 <see cref="HtmlTextDecoder"/>）：
    /// 不少站点只发 <c>Content-Type: text/html</c>，charset 写在页内 &lt;meta&gt; 里。
    /// <para>为什么提前停：正文可能有几百 KB～数 MB，而标题/描述/图标声明都在 head。
    /// 慢网络上把整页读完会让"解析"多等好几秒（实测百度首页 ~739 KB，其中 &lt;/head&gt; 在 ~289 KB）；
    /// 停止读取后剩余正文随响应一起丢弃，不占带宽也不进解析器。</para>
    /// </summary>
    private static async Task<string> ReadHtmlAsync(HttpContent content, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxHtmlBytes) break;   // 找不到 head：按 2MB 读取预算截断
            var writtenBefore = buffer.Length;
            buffer.Write(chunk, 0, read);
            if (ContainsHeadEnd(buffer.GetBuffer(), writtenBefore, (int)buffer.Length)) break;
        }

        return HtmlTextDecoder.Decode(
            buffer.GetBuffer(), (int)buffer.Length, content.Headers.ContentType?.CharSet);
    }

    /// <summary>
    /// 在本次新增的字节区间（带 6 字节重叠，防 <c>&lt;/head&gt;</c> 跨块）里找 ASCII 的 <c>&lt;/head&gt;</c>
    /// （大小写不敏感；HTML 标记与编码无关，逐字节比较即可）。
    /// </summary>
    private static bool ContainsHeadEnd(byte[] buffer, long writtenBefore, int length)
    {
        const string headEnd = "</head>";
        var from = Math.Max(0, (int)writtenBefore - (headEnd.Length - 1));
        for (var i = from; i + headEnd.Length <= length; i++)
        {
            var match = true;
            for (var j = 0; j < headEnd.Length; j++)
            {
                var b = buffer[i + j];
                if (b is >= (byte)'A' and <= (byte)'Z') b = (byte)(b + 32);
                if (b != (byte)headEnd[j])
                {
                    match = false;
                    break;
                }
            }
            if (match) return true;
        }
        return false;
    }

    private static bool IsRedirect(HttpStatusCode status)
        => status is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

    /// <summary>反爬墙的两种常见形态：阿里云 WAF 的 503（acw 系，部分站点即此例）与 Cloudflare / 腾讯云的 403。</summary>
    private static bool IsBotWall(HttpStatusCode status)
        => status is HttpStatusCode.Forbidden or HttpStatusCode.ServiceUnavailable;

    /// <summary>
    /// 兜底路径的连接前判据：解析目标主机、要求存在放行地址（与 <see cref="ConnectPublicAsync"/> 同一口径；
    /// 字面 IP 直接判定）。
    /// <para><b>已知差异</b>：curl 不暴露"自选连接地址"的钩子，这里只能"请求前校验"，与 curl 自己的解析
    /// 之间存在极小的 TOCTOU 窗口（DNS 重绑定需先以公网地址通过主路径、再于毫秒级翻转到内网地址——
    /// 触发条件苛刻，且兜底仅在主路径已被反爬拦截后启动。作为已知代价记录，见 WARNINGS）。</para>
    /// </summary>
    /// <summary>
    /// 渲染兜底前的连接前判据（与指纹兜底同一口径：配了系统代理就交由代理解析，
    /// 否则解析目标主机并要求存在放行地址）。**渲染同样不能成为绕过环回 / 链路本地拒绝的后门。**
    /// </summary>
    internal static async Task EnsureRenderTargetAsync(Uri target, CancellationToken ct)
    {
        if (SystemProxy is null)
            await EnsurePublicHostAsync(target, ct).ConfigureAwait(false);
    }

    private static async Task EnsurePublicHostAsync(Uri target, CancellationToken ct)
    {
        if (IPAddress.TryParse(target.Host, out var literal))
        {
            if (!IsAllowed(literal))
                throw new IOException($"refused to connect (loopback/link-local address): {target.Host}");
            return;
        }

        var addresses = await Dns.GetHostAddressesAsync(target.Host, ct).ConfigureAwait(false);
        if (Array.Find(addresses, IsAllowed) is null
            && !(TargetGuard.AllowsLocalMapping(target) && TargetGuard.IsLoopbackOnly(addresses)))
            throw new IOException($"refused to connect (loopback/link-local address): {target.Host}");
    }

    /// <summary>
    /// 连接前解析目标地址并挡掉环回 / 链路本地（含 IPv6 fe80::、以及 v4-mapped 形式）。
    /// 放在连接回调里而不是"先解析再请求"：校验与实际连接用的是同一次解析结果，中间没有可乘之机。
    /// </summary>
    private static ValueTask<Stream> ConnectPublicAsync(
        SocketsHttpConnectionContext context, CancellationToken ct)
        => ConnectAsync(context.DnsEndPoint, allowLocalMapping: false, ct);

    /// <summary>HTTPS 域名专用连接：允许解析到本机回环的目标；证书仍按原域名校验。</summary>
    private static ValueTask<Stream> ConnectAllowingLocalMappingAsync(
        SocketsHttpConnectionContext context, CancellationToken ct)
        => ConnectAsync(context.DnsEndPoint, allowLocalMapping: true, ct);

    private static async ValueTask<Stream> ConnectAsync(
        DnsEndPoint endpoint, bool allowLocalMapping, CancellationToken ct)
    {
        // 配了系统代理时，握手端点就是代理本身：它是用户自己选的出口，不是被抓取的目标，
        // 不能拿环回判据去挡（挡了等于断网）。目标主机的解析交给代理去做。
        var toProxy = IsSystemProxy(endpoint);
        if (!toProxy)
        {
            var addresses = await Dns.GetHostAddressesAsync(endpoint.Host, ct).ConfigureAwait(false);
            var allowed = Array.Find(addresses, IsAllowed);
            if (allowed is not null)
                endpoint = new DnsEndPoint(allowed.ToString(), endpoint.Port);
            else if (allowLocalMapping && TargetGuard.IsLoopbackOnly(addresses))
                endpoint = new DnsEndPoint(Array.Find(addresses, IPAddress.IsLoopback)!.ToString(), endpoint.Port);
            else
                throw new IOException($"refused to connect (loopback/link-local address): {endpoint.Host}");
        }

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(endpoint, ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>该端点是不是系统代理本身（是则免于环回/链路本地判定）。</summary>
    private static bool IsSystemProxy(DnsEndPoint endpoint)
    {
        if (SystemProxy is null) return false;
        if (endpoint.Port != SystemProxy.Port) return false;

        if (string.Equals(endpoint.Host, SystemProxy.Host, StringComparison.OrdinalIgnoreCase)) return true;

        // 代理写的是 127.0.0.1、端点拿到 localhost（或反之）：同为环回即视为同一个出口。
        return IPAddress.TryParse(endpoint.Host, out var a) && IPAddress.IsLoopback(a)
               && IPAddress.TryParse(SystemProxy.Host, out var b) && IPAddress.IsLoopback(b);
    }

    private static bool IsAllowed(IPAddress address) => TargetGuard.IsAllowed(address);
}
