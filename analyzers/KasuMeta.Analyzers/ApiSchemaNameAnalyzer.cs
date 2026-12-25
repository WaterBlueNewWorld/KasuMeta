using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace KasuMeta.Analyzers;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ApiSchemaNameAnalyzer : DiagnosticAnalyzer
{
    public static readonly DiagnosticDescriptor Rule = new(
        "KM0002",
        "API types must not be named like Jellyfin's",
        "Rename '{0}': Jellyfin names API schemas by short name, and '{1}' already uses it, so /api-docs/openapi.json would answer 500",
        "Naming",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = [Rule];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            var compilation = start.Compilation;
            var apiTypes = new Lazy<ImmutableHashSet<ISymbol>>(() => ApiTypes(compilation));
            var jellyfinTypes = new Lazy<ImmutableDictionary<string, string>>(() => JellyfinTypes(compilation));
            start.RegisterSymbolAction(symbol => Analyze(symbol, apiTypes.Value, jellyfinTypes.Value), SymbolKind.NamedType);
        });
    }

    private static void Analyze(
        SymbolAnalysisContext context,
        ImmutableHashSet<ISymbol> apiTypes,
        ImmutableDictionary<string, string> jellyfinTypes)
    {
        if (apiTypes.Contains(context.Symbol) && jellyfinTypes.TryGetValue(context.Symbol.MetadataName, out var taken))
        {
            context.ReportDiagnostic(Diagnostic.Create(Rule, context.Symbol.Locations[0], context.Symbol.Name, taken));
        }
    }

    private static ImmutableDictionary<string, string> JellyfinTypes(Compilation compilation) =>
        compilation.SourceModule.ReferencedAssemblySymbols
            .Where(assembly => IsJellyfin(assembly.Name))
            .SelectMany(assembly => TypesIn(assembly.GlobalNamespace))
            .Where(type => type.DeclaredAccessibility == Accessibility.Public)
            .GroupBy(type => type.MetadataName, StringComparer.Ordinal)
            .ToImmutableDictionary(group => group.Key, group => group.First().ToDisplayString(), StringComparer.Ordinal);

    private static bool IsJellyfin(string assembly) =>
        assembly.StartsWith("MediaBrowser.", StringComparison.Ordinal)
        || (assembly.StartsWith("Jellyfin.", StringComparison.Ordinal) && !assembly.StartsWith("Jellyfin.Plugin.", StringComparison.Ordinal));

    private static ImmutableHashSet<ISymbol> ApiTypes(Compilation compilation)
    {
        var found = ImmutableHashSet.CreateBuilder<ISymbol>(SymbolEqualityComparer.Default);
        var pending = new Stack<ITypeSymbol>(TypesIn(compilation.Assembly.GlobalNamespace).Where(IsController).SelectMany(ExposedTypes));
        while (pending.Count > 0)
        {
            foreach (var next in Follow(pending.Pop(), compilation.Assembly, found))
            {
                pending.Push(next);
            }
        }

        return found.ToImmutable();
    }

    private static IEnumerable<ITypeSymbol> Follow(ITypeSymbol type, IAssemblySymbol source, ImmutableHashSet<ISymbol>.Builder found)
    {
        if (type is IArrayTypeSymbol array)
        {
            return [array.ElementType];
        }

        if (type is not INamedTypeSymbol named)
        {
            return [];
        }

        var isNewSourceType = SymbolEqualityComparer.Default.Equals(named.ContainingAssembly, source) && found.Add(named.OriginalDefinition);
        return isNewSourceType ? named.TypeArguments.Concat(PropertyTypes(named)) : named.TypeArguments;
    }

    private static IEnumerable<ITypeSymbol> PropertyTypes(INamedTypeSymbol type) =>
        WithBases(type)
            .SelectMany(current => current.GetMembers().OfType<IPropertySymbol>())
            .Where(property => property is { DeclaredAccessibility: Accessibility.Public, IsStatic: false })
            .Select(property => property.Type);

    private static IEnumerable<ITypeSymbol> ExposedTypes(INamedTypeSymbol controller) =>
        ResponseTypes(controller).Concat(
            controller.GetMembers()
                .OfType<IMethodSymbol>()
                .Where(IsAction)
                .SelectMany(action => action.Parameters
                    .Where(parameter => !HasAttribute(parameter, "FromServicesAttribute"))
                    .Select(parameter => parameter.Type)
                    .Concat(ResponseTypes(action))
                    .Append(action.ReturnType)));

    private static IEnumerable<ITypeSymbol> ResponseTypes(ISymbol symbol) =>
        symbol.GetAttributes()
            .Where(attribute => attribute.AttributeClass?.Name == "ProducesResponseTypeAttribute")
            .SelectMany(attribute => attribute.ConstructorArguments
                .Where(argument => argument.Kind == TypedConstantKind.Type)
                .Select(argument => argument.Value)
                .OfType<ITypeSymbol>()
                .Concat(attribute.AttributeClass!.TypeArguments));

    private static bool IsAction(IMethodSymbol method) =>
        method is { MethodKind: MethodKind.Ordinary, DeclaredAccessibility: Accessibility.Public, IsStatic: false }
        && !HasAttribute(method, "NonActionAttribute");

    private static bool HasAttribute(ISymbol symbol, string name) =>
        symbol.GetAttributes().Any(attribute => attribute.AttributeClass?.Name == name);

    private static bool IsController(INamedTypeSymbol type) =>
        WithBases(type).Any(current => current.ToDisplayString() == "Microsoft.AspNetCore.Mvc.ControllerBase");

    private static IEnumerable<INamedTypeSymbol> WithBases(INamedTypeSymbol type)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            yield return current;
        }
    }

    private static IEnumerable<INamedTypeSymbol> TypesIn(INamespaceOrTypeSymbol container) =>
        container.GetMembers().OfType<INamespaceOrTypeSymbol>().SelectMany(member =>
            member is INamedTypeSymbol type ? TypesIn(type).Prepend(type) : TypesIn(member));
}
