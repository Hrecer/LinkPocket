namespace LinkPocket.Services;

/// <summary>
/// 验证窗口"到没到真站点"的判据（纯函数，供轮询与回归测试共用）：
/// ① 标题非空且不是挑战页标题；② 地址仍在原站点。
/// <para>
/// <b>不看 <c>readyState</c></b>：正常站点的子资源（广告 / 统计 / 长连接）可能永远加载不完，
/// 文档会长期停在 <c>loading</c> / <c>interactive</c>；而标题与描述在 head 解析后就可读，
/// 等文档状态只会把窗口白挂到超时（实测：页面早已是真站点，文档状态几十秒都不前进）。
/// 挑战页由标题过滤表挡掉（空标题也不收）。
/// </para>
/// </summary>
public static class HumanVerificationGate
{
    /// <summary>挑战页自带的标题：读到它说明用户还没点完 / 站点还没放行，继续等。</summary>
    private static readonly string[] ChallengeTitles =
    [
        "\u8bf7\u7a0d\u5019", "\u5b89\u5168\u68c0\u6d4b", "\u5b89\u5168\u9a8c\u8bc1",
        "Just a moment", "Checking your browser", "Verify you are human",
    ];

    /// <summary>标题可读且非挑战页、地址仍在原站点，就算到了真站点。地址判据只比主机。</summary>
    public static bool IsRealPage(string? title, string? url, string targetHost)
        => !string.IsNullOrWhiteSpace(title)
           && !IsChallengeTitle(title)
           && url is not null
           && url.Contains(targetHost, StringComparison.OrdinalIgnoreCase);

    /// <summary>标题是不是厂商挑战页自带的那几句。</summary>
    public static bool IsChallengeTitle(string title)
        => ChallengeTitles.Any(t => title.Contains(t, StringComparison.OrdinalIgnoreCase));
}