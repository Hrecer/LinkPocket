namespace LinkPocket.Services;

/// <summary>
/// 验证窗口"到没到真站点"的判据（纯函数，供轮询与回归测试共用）：
/// ① 标题非空且不是挑战页标题；② 文档至少已经到了 <c>interactive</c>（DOM 可读）；
/// ③ 地址仍在原站点。
/// <para>
/// <b>不要求 <c>readyState=complete</c></b>：正常站点的子资源（广告 / 统计 / 长连接）可能永远加载不完，
/// 文档会长期停在 <c>interactive</c>；此时标题与描述早已可读，等 <c>complete</c> 只会把窗口白挂到超时
/// （萌娘百科实测：页面 2s 内就是真站点，18s 后仍是 interactive）。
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

    /// <summary>三条同时成立才算到了真站点。地址判据只比主机（跳转后的路径/查询串属于同一站点）。</summary>
    public static bool IsRealPage(string? title, string? url, string? readyState, string targetHost)
        => readyState is "interactive" or "complete"
           && !string.IsNullOrWhiteSpace(title)
           && !IsChallengeTitle(title)
           && url is not null
           && url.Contains(targetHost, StringComparison.OrdinalIgnoreCase);

    /// <summary>标题是不是厂商挑战页自带的那几句。</summary>
    public static bool IsChallengeTitle(string title)
        => ChallengeTitles.Any(t => title.Contains(t, StringComparison.OrdinalIgnoreCase));
}