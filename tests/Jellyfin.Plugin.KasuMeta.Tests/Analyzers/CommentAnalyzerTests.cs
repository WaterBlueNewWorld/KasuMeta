using KasuMeta.Analyzers;

namespace Jellyfin.Plugin.KasuMeta.Tests.Analyzers;

public class CommentAnalyzerTests
{
    [Theory]
    [InlineData("// line\nclass C;")]
    [InlineData("class C; // trailing")]
    [InlineData("/* block */ class C;")]
    [InlineData("/// <summary>Doc.</summary>\nclass C;")]
    [InlineData("/** <summary>Doc.</summary> */\nclass C;")]
    [InlineData("#pragma warning disable CA1031 // reason\nclass C;")]
    public async Task Every_comment_style_is_reported(string source)
    {
        var diagnostic = Assert.Single(await AnalyzerRunner.RunAsync(new CommentAnalyzer(), source));

        Assert.Equal("KM0001", diagnostic.Id);
    }

    [Fact]
    public async Task Slashes_in_a_string_are_not_a_comment()
    {
        Assert.Empty(await AnalyzerRunner.RunAsync(new CommentAnalyzer(), "class C { string url = \"https://example.com\"; }"));
    }

    [Theory]
    [InlineData("/repo/src/Old.cs")]
    [InlineData("C:\\repo\\src\\Old.cs")]
    public async Task A_file_in_the_baseline_is_exempt(string path)
    {
        Assert.Empty(await AnalyzerRunner.RunAsync(new CommentAnalyzer(), "// old\nclass C;", path, "src/Old.cs\n"));
    }

    [Fact]
    public async Task A_file_whose_name_only_ends_like_a_listed_one_is_reported()
    {
        Assert.Single(await AnalyzerRunner.RunAsync(new CommentAnalyzer(), "// new\nclass C;", "/repo/src/NotOld.cs", "Old.cs\n"));
    }
}
