using KasuMeta.Analyzers;

namespace Jellyfin.Plugin.KasuMeta.Tests.Analyzers;

public class ApiSchemaNameAnalyzerTests
{
    [Theory]
    [InlineData("public ActionResult<ItemCounts> Get() => new ItemCounts();")]
    [InlineData("public async Task<ActionResult<IReadOnlyList<ItemCounts>>> Get() { await Task.Yield(); return NoContent(); }")]
    [InlineData("public ItemCounts[] Get() => [];")]
    [InlineData("public ActionResult<Wrapper> Get() => new Wrapper();")]
    [InlineData("public IActionResult Set([FromBody] ItemCounts body) => Ok();")]
    [InlineData("[ProducesResponseType(typeof(ItemCounts), 200)] public IActionResult Get() => Ok();")]
    [InlineData("[ProducesResponseType<ItemCounts>(200)] public IActionResult Get() => Ok();")]
    public async Task An_exposed_type_named_like_one_of_Jellyfins_is_reported(string action)
    {
        var diagnostic = Assert.Single(await RunAsync(action));

        Assert.Equal("KM0002", diagnostic.Id);
        Assert.Contains("MediaBrowser.Model.Dto.ItemCounts", diagnostic.GetMessage(null), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("public IActionResult Get() => Ok();")]
    [InlineData("internal ItemCounts Get() => new();")]
    [InlineData("[NonAction] public ItemCounts Get() => new();")]
    [InlineData("public IActionResult Get([FromServices] ItemCounts service) => Ok();")]
    public async Task A_type_the_API_does_not_expose_may_share_a_name(string action)
    {
        Assert.Empty(await RunAsync(action));
    }

    private static async Task<IReadOnlyList<Microsoft.CodeAnalysis.Diagnostic>> RunAsync(string action) =>
        await AnalyzerRunner.RunAsync(
            new ApiSchemaNameAnalyzer(),
            $$"""
            using System.Collections.Generic;
            using System.Threading.Tasks;
            using Microsoft.AspNetCore.Mvc;

            namespace Sample;

            public class ItemCounts;

            public class Wrapper { public IReadOnlyDictionary<string, ItemCounts> Nested { get; set; } }

            public class SampleController : ControllerBase { {{action}} }
            """);
}
