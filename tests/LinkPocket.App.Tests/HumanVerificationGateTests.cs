using LinkPocket.Services;
using Xunit;

namespace LinkPocket.App.Tests;

/// <summary>
/// 验证窗口的收工判据：真站点 + 标题可读就该收工。
/// <para>
/// <b>不看 <c>readyState</c></b>：真实页面的子资源可能永远加载不完，文档状态长时间停在
/// <c>loading</c> / <c>interactive</c>；旧判据等文档状态，窗口一直挂着，标题/描述迟迟不来。
/// 判据只剩三条：标题非空、不是挑战页标题、地址仍在原站点。
/// </para>
/// </summary>
public class HumanVerificationGateTests
{
    [Fact]
    public void 标题可读且地址在原站点_收工()
        => Assert.True(HumanVerificationGate.IsRealPage(
            "示例站点标题", "https://example.com/", "example.com"));

    [Theory]
    [InlineData("Just a moment...")]
    [InlineData("Checking your browser before accessing")]
    [InlineData("安全验证")]
    public void 挑战页标题_不收工(string title)
        => Assert.False(HumanVerificationGate.IsRealPage(
            title, "https://example.com/", "example.com"));

    [Fact]
    public void 跳到了别的站点_不收工()
        => Assert.False(HumanVerificationGate.IsRealPage(
            "示例站点标题", "https://other.example/", "example.com"));

    [Fact]
    public void 标题为空_不收工()
        => Assert.False(HumanVerificationGate.IsRealPage(
            "", "https://example.com/", "example.com"));
}