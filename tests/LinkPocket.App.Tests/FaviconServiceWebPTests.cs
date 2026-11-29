using System;
using System.IO;
using System.Windows.Media;
using LinkPocket.Contracts;
using LinkPocket.Services;
using Xunit;

namespace LinkPocket.App.Tests;

/// <summary>
/// WebP 图标的显示口径：缓存层照收（有的站点只提供 WebP），**显示层只在解码结果保留 alpha 时采用**——
/// 部分 WebP 在 WPF 里会解成无 alpha 的 Bgr32，透明区直接画成黑块；这种情况回落默认图标。
/// </summary>
public class FaviconServiceWebPTests
{
    /// <summary>64×64 透明背景 + 绿色方块（VP8L，带 alpha），通用夹具。</summary>
    private const string AlphaWebP =
        "UklGRjIAAABXRUJQVlA4TCUAAAAvP8APEA8woOMyQ/Mf8FAMQBGUQf6WGYxAezwj+j8B6h8Af059AA==";

    [Fact]
    public void WebP带alpha_解码后仍保留alpha()
    {
        var (url, path) = WriteIcon(AlphaWebP);
        try
        {
            var icon = FaviconService.LoadFromCache(url);
            Assert.NotNull(icon);
            Assert.Equal(PixelFormats.Bgra32, icon!.Format);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void WebP声明alpha但解不出来_回落默认图标()
    {
        var bytes = new byte[32];
        "RIFF"u8.CopyTo(bytes);
        BitConverter.TryWriteBytes(bytes.AsSpan(4), 24);
        "WEBP"u8.CopyTo(bytes.AsSpan(8));
        "VP8X"u8.CopyTo(bytes.AsSpan(12));
        bytes[20] = 0x10;   // VP8X alpha 标志：声明了 alpha，但后面没有可解码的数据

        var (url, path) = WriteIcon(Convert.ToBase64String(bytes));
        try
        {
            Assert.Null(FaviconService.LoadFromCache(url));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static (string Url, string Path) WriteIcon(string base64)
    {
        var url = "https://example.test/webp-" + Guid.NewGuid().ToString("N") + ".webp";
        var path = FaviconCache.GetCacheFilePath(url);
        Directory.CreateDirectory(FaviconCache.CacheDirectory);
        File.WriteAllBytes(path, Convert.FromBase64String(base64));
        return (url, path);
    }
}