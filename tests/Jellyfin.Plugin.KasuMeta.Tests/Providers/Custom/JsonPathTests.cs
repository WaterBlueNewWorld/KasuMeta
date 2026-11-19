using System.Text.Json;
using Jellyfin.Plugin.KasuMeta.Providers.Custom;

namespace Jellyfin.Plugin.KasuMeta.Tests.Providers.Custom;

public class JsonPathTests
{
    private const string Json = """
        {
          "data": {
            "title": "  Frieren  ",
            "year": 2023,
            "adult": false,
            "genres": [ { "name": "Fantasy" }, { "name": "Adventure" }, { "name": "fantasy" } ],
            "tags": [ "elf", "magic", 42, null, "" ],
            "posters": [ { "w": "680", "path": "/a.jpg" }, { "w": 1000, "path": "/b.jpg" } ],
            "odd key": { "value": "x" },
            "titles": { "en": "Frieren", "ja": "葬送のフリーレン" }
          },
          "list": [ [1, 2], [3] ]
        }
        """;

    private static readonly JsonElement Root = JsonDocument.Parse(Json).RootElement;

    [Theory]
    [InlineData("data.title", "Frieren")]
    [InlineData("$.data.title", "Frieren")]
    [InlineData("$data.title", "Frieren")]
    [InlineData("data.year", "2023")]
    [InlineData("data.adult", "false")]
    [InlineData("data.genres[0].name", "Fantasy")]
    [InlineData("data.genres[-1].name", "fantasy")]
    [InlineData("data.genres[*].name", "Fantasy")]
    [InlineData("data['odd key'].value", "x")]
    [InlineData("data[\"odd key\"][\"value\"]", "x")]
    [InlineData("data.titles.ja", "葬送のフリーレン")]
    [InlineData("list[1][0]", "3")]
    public void Reads_the_first_scalar(string path, string expected) =>
        Assert.Equal(expected, JsonPath.FirstText(Root, path));

    [Theory]
    [InlineData("data.missing")]
    [InlineData("data.genres[7].name")]
    [InlineData("data.title.inner")]
    [InlineData("data.genres")] // an array isn't a scalar
    [InlineData("")]
    [InlineData(null)]
    public void Selects_nothing_rather_than_throwing(string? path) =>
        Assert.Null(JsonPath.FirstText(Root, path));

    [Fact]
    public void Lists_flatten_arrays_and_drop_blanks_and_case_duplicates()
    {
        Assert.Equal(["Fantasy", "Adventure"], JsonPath.Texts(Root, "data.genres[*].name"));
        Assert.Equal(["elf", "magic", "42"], JsonPath.Texts(Root, "data.tags"));
        Assert.Equal(["elf", "magic", "42"], JsonPath.Texts(Root, "data.tags[*]"));
        Assert.Equal(["Frieren", "葬送のフリーレン"], JsonPath.Texts(Root, "data.titles[*]"));
    }

    [Fact]
    public void Numbers_read_from_numbers_or_text()
    {
        Assert.Equal(680, JsonPath.FirstInt(Root, "data.posters[0].w"));
        Assert.Equal(1000, JsonPath.FirstInt(Root, "data.posters[1].w"));
        Assert.Null(JsonPath.FirstInt(Root, "data.title"));
    }

    [Fact]
    public void The_root_alone_is_the_root()
    {
        Assert.True(JsonPath.TryParse("$", out var path, out _));
        Assert.Equal(JsonValueKind.Object, Assert.Single(path.Select(Root)).ValueKind);
    }

    [Theory]
    [InlineData("data..title")]
    [InlineData(".data")]
    [InlineData("data.")]
    [InlineData("data[")]
    [InlineData("data[abc]")]
    [InlineData("data['open")]
    [InlineData("data title")]
    [InlineData("data.[0]")]
    [InlineData("data[0]name")]
    public void Rejects_malformed_paths(string path)
    {
        Assert.False(JsonPath.TryParse(path, out _, out var error));
        Assert.NotEmpty(error);
    }

    [Theory]
    [InlineData("data.name | data.title", "Frieren")]
    [InlineData("data.title|data.name", "Frieren")]
    [InlineData("data['a|b'] | data.year", "2023")]
    public void Alternatives_take_the_first_that_selects_something(string path, string expected) =>
        Assert.Equal(expected, JsonPath.FirstText(Root, path));

    [Theory]
    [InlineData("data.title |")]
    [InlineData("| data.title")]
    public void Rejects_empty_alternatives(string path) =>
        Assert.False(JsonPath.TryParse(path, out _, out _));

    [Fact]
    public void Rejects_overlong_paths()
    {
        Assert.False(JsonPath.TryParse(string.Join('.', Enumerable.Repeat("a", JsonPath.MaxSegments + 1)), out _, out _));
        Assert.False(JsonPath.TryParse(new string('a', JsonPath.MaxLength + 1), out _, out _));
    }
}
