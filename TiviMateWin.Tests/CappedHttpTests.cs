using System.Net.Http;
using System.Text;
using TiviMateWin.Services;
using Xunit;

namespace TiviMateWin.Tests;

/// <summary>限长读响应体：超限返回 null 不撑爆内存，未超限完整读出，CharSet 口径不变。</summary>
public class CappedHttpTests
{
    [Fact]
    public async Task UnderLimit_ReturnsFullText()
    {
        using var content = new StringContent("hello 世界", Encoding.UTF8, "application/json");
        Assert.Equal("hello 世界", await CappedHttp.ReadTextCappedAsync(content, 1024));
    }

    [Fact]
    public async Task ExactlyAtLimit_ReturnsText()
    {
        using var content = new ByteArrayContent(new byte[1024]);
        var text = await CappedHttp.ReadTextCappedAsync(content, 1024);
        Assert.NotNull(text);
        Assert.Equal(1024, text!.Length);
    }

    [Fact]
    public async Task OverLimit_ReturnsNull()
    {
        using var content = new ByteArrayContent(new byte[1025]);
        Assert.Null(await CappedHttp.ReadTextCappedAsync(content, 1024));
    }

    [Fact]
    public async Task Empty_ReturnsEmpty()
    {
        using var content = new ByteArrayContent(Array.Empty<byte>());
        Assert.Equal("", await CappedHttp.ReadTextCappedAsync(content, 1024));
    }

    [Fact]
    public void Decode_InvalidCharset_FallsBackUtf8()
    {
        Assert.Equal("abc", CappedHttp.Decode(Encoding.UTF8.GetBytes("abc"), "no-such-charset"));
        Assert.Equal("abc", CappedHttp.Decode(Encoding.UTF8.GetBytes("abc"), null));
    }
}
