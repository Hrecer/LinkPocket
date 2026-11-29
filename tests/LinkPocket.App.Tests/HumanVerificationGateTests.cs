using LinkPocket.Services;
using Xunit;

namespace LinkPocket.App.Tests;

/// <summary>
/// 验证窗口的收工判据：真站点 + 标题可读就该收工，**不能等 <c>readyState=complete</c>**。
/// <para>
/// 实测（萌娘百科）：真实页面 2 s 内就已是 interactive，子资源永远加载不完、18 s 后仍未 complete；
/// 旧判据要求 complete，于是窗口一直挂着，标题/描述迟迟不来。
/// </para>
/// </summary>
public class HumanVerificationGateTests
{
    [Theory]
    [InlineData("interactive", "萌娘百科 万物皆可萌的百科全书 - zh.moegirl.org.cn", "https://zh.moegirl.org.cn/", true)]
    [InlineData("complete", "Example Domain", "https://example.com/", true)]
    public void 真站点_interactive或complete都收工(string ready, string title, string url, bool expected)
        => Assert.Equal(expected, HumanVerificationGate.IsRealPage(title, url, ready, new Uri(url).Host));

    [Fact]
    public void 还在加载_不收工()
        => Assert.False(HumanVerificationGate.IsRealPage(
            "Example Domain", "https://example.com/", "loading", "example.com"));

    [Theory]
    [InlineData("Just a moment...")]
    [InlineData("Checking your browser before accessing")]
    [InlineData("安全验证")]
    public void 挑战页标题_不收工(string title)
        => Assert.False(HumanVerificationGate.IsRealPage(
            title, "https://example.com/", "complete", "example.com"));

    [Fact]
    public void 跳到了别的站点_不收工()
        => Assert.False(HumanVerificationGate.IsRealPage(
            "Example Domain", "https://other.example/", "interactive", "example.com"));

    [Fact]
    public void 标题为空_不收工()
        => Assert.False(HumanVerificationGate.IsRealPage(
            "", "https://example.com/", "interactive", "example.com"));
}