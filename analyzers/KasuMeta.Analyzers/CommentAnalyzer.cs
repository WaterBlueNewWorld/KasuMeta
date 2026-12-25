using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace KasuMeta.Analyzers;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class CommentAnalyzer : DiagnosticAnalyzer
{
    public const string BaselineFileName = "comment-baseline.txt";

    public static readonly DiagnosticDescriptor Rule = new(
        "KM0001",
        "Code must not contain comments",
        "Remove this comment: make the code say it, turn a constraint into a lint rule, or explain it in docs/context",
        "Documentation",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = [Rule];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            var baseline = ReadBaseline(start.Options.AdditionalFiles, start.CancellationToken);
            start.RegisterSyntaxTreeAction(tree => Analyze(tree, baseline));
        });
    }

    private static ImmutableArray<string> ReadBaseline(ImmutableArray<AdditionalText> files, CancellationToken cancellationToken) =>
        [.. files
            .Where(file => Path.GetFileName(file.Path) == BaselineFileName)
            .SelectMany(file => file.GetText(cancellationToken)?.Lines.Select(line => line.ToString().Trim()) ?? [])
            .Where(path => path.Length > 0)
            .Select(path => "/" + path)];

    private static void Analyze(SyntaxTreeAnalysisContext context, ImmutableArray<string> baseline)
    {
        var path = context.Tree.FilePath.Replace('\\', '/');
        if (baseline.Any(listed => path.EndsWith(listed, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        foreach (var trivia in context.Tree.GetRoot(context.CancellationToken).DescendantTrivia(descendIntoTrivia: true).Where(IsComment))
        {
            context.ReportDiagnostic(Diagnostic.Create(Rule, trivia.GetLocation()));
        }
    }

    private static bool IsComment(SyntaxTrivia trivia) =>
        trivia.Kind() is SyntaxKind.SingleLineCommentTrivia
            or SyntaxKind.MultiLineCommentTrivia
            or SyntaxKind.SingleLineDocumentationCommentTrivia
            or SyntaxKind.MultiLineDocumentationCommentTrivia;
}
