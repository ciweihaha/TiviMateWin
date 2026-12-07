using System.Text.Json;
using TiviMateWin.Services;
using Xunit;

namespace TiviMateWin.Tests;

/// <summary>OpenList 响应解析（v1.4.53）：畸形形状不抛错、坏条目只跳过该条。</summary>
public class OpenListServiceTests
{
    private static JsonElement Root(string json) => JsonDocument.Parse(json).RootElement;

    [Fact]
    public void ParseListPage_NormalPage_ReturnsEntries()
    {
        var (entries, raw) = OpenListService.ParseListPage(Root(
            "{\"code\":200,\"data\":{\"content\":[" +
            "{\"name\":\"电影\",\"is_dir\":true,\"size\":0}," +
            "{\"name\":\"a.mp4\",\"is_dir\":false,\"size\":123}]}}"), "/");
        Assert.Equal(2, raw);
        Assert.Equal(2, entries.Count);
        Assert.True(entries[0].IsDir);
        Assert.Equal("/电影", entries[0].Path);
        Assert.False(entries[1].IsDir);
        Assert.Equal(123, entries[1].Size);
        Assert.Equal("/a.mp4", entries[1].Path);
    }

    [Fact]
    public void ParseListPage_BadItemShapes_SkipsOnlyBadItems()
    {
        var (entries, raw) = OpenListService.ParseListPage(Root(
            "{\"data\":{\"content\":[" +
            "{\"name\":42,\"is_dir\":false}," +
            "{\"name\":\"b.mkv\",\"is_dir\":\"yes\",\"size\":\"big\"}," +
            "\"junk\"," +
            "{\"name\":\"c.mp4\",\"is_dir\":false,\"size\":7}]}}"), "/电影");
        Assert.Equal(4, raw);
        Assert.Equal(2, entries.Count);
        Assert.Equal("b.mkv", entries[0].Name);
        Assert.False(entries[0].IsDir);
        Assert.Equal(0, entries[0].Size);
        Assert.Equal("/电影/c.mp4", entries[1].Path);
    }

    [Fact]
    public void ParseListPage_MalformedRoots_ReturnEmpty()
    {
        Assert.Empty(OpenListService.ParseListPage(Root("[]"), "/").Entries);
        Assert.Empty(OpenListService.ParseListPage(Root("{\"data\":[]}"), "/").Entries);
        Assert.Empty(OpenListService.ParseListPage(Root("{\"data\":{\"content\":{}}}"), "/").Entries);
        Assert.Equal(0, OpenListService.ParseListPage(Root("{\"code\":500}"), "/").RawCount);
    }

    [Fact]
    public void ParseRawUrl_Normal_ReturnsUrl()
    {
        Assert.Equal("https://x.example/a.mp4?sign=1",
            OpenListService.ParseRawUrl(Root("{\"data\":{\"raw_url\":\"https://x.example/a.mp4?sign=1\"}}")));
    }

    [Fact]
    public void ParseRawUrl_MalformedShapes_ReturnNull()
    {
        Assert.Null(OpenListService.ParseRawUrl(Root("[]")));
        Assert.Null(OpenListService.ParseRawUrl(Root("{\"data\":[]}")));
        Assert.Null(OpenListService.ParseRawUrl(Root("{\"data\":{\"raw_url\":123}}")));
        Assert.Null(OpenListService.ParseRawUrl(Root("{\"data\":{\"raw_url\":\"  \"}}")));
        Assert.Null(OpenListService.ParseRawUrl(Root("{}")));
    }

    // v1.4.54：登录响应畸形形状不抛错——data 非对象、token 非字符串/空白一律 null。
    [Fact]
    public void ParseLoginToken_Normal_ReturnsToken()
    {
        Assert.Equal("tok-abc",
            OpenListService.ParseLoginToken(Root("{\"code\":200,\"message\":\"success\",\"data\":{\"token\":\"tok-abc\"}}")));
    }

    [Fact]
    public void ParseLoginToken_MalformedShapes_ReturnNull()
    {
        Assert.Null(OpenListService.ParseLoginToken(Root("[]")));
        Assert.Null(OpenListService.ParseLoginToken(Root("{\"data\":[]}")));
        Assert.Null(OpenListService.ParseLoginToken(Root("{\"data\":{\"token\":123}}")));
        Assert.Null(OpenListService.ParseLoginToken(Root("{\"data\":{\"token\":null}}")));
        Assert.Null(OpenListService.ParseLoginToken(Root("{\"data\":{\"token\":\"  \"}}")));
        Assert.Null(OpenListService.ParseLoginToken(Root("{\"data\":{}}")));
        Assert.Null(OpenListService.ParseLoginToken(Root("{}")));
    }
}
