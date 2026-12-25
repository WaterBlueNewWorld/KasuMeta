using System.Collections.Immutable;
using KasuMeta.Analyzers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace Jellyfin.Plugin.KasuMeta.Tests.Analyzers;

internal static class AnalyzerRunner
{
    private static readonly ImmutableArray<MetadataReference> References =
        [.. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(path => MetadataReference.CreateFromFile(path))];

    public static async Task<ImmutableArray<Diagnostic>> RunAsync(
        DiagnosticAnalyzer analyzer,
        string source,
        string path = "/repo/src/Sample.cs",
        string baseline = "")
    {
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(documentationMode: DocumentationMode.Parse), path);
        var compilation = CSharpCompilation.Create("Sample", [tree], References, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Assert.DoesNotContain(compilation.GetDiagnostics(), d => d.Severity == DiagnosticSeverity.Error);

        var options = new AnalyzerOptions([new BaselineText(baseline)]);
        return await compilation.WithAnalyzers([analyzer], options).GetAnalyzerDiagnosticsAsync();
    }

    private sealed class BaselineText(string content) : AdditionalText
    {
        public override string Path => "/repo/analyzers/" + CommentAnalyzer.BaselineFileName;

        public override SourceText GetText(CancellationToken cancellationToken = default) => SourceText.From(content);
    }
}
