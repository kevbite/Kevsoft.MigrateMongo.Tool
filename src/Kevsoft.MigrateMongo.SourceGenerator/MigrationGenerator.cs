using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Kevsoft.MigrateMongo.SourceGenerator;

/// <summary>
/// Discovers <c>[Migration]</c> and <c>[ManagedCollection]</c> classes and records at compile time and emits a
/// reflection-free migration source plus a module initializer that registers it with <c>MigrationRegistry</c>.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class MigrationGenerator : IIncrementalGenerator
{
    private const string AttributeName = "Kevsoft.MigrateMongo.MigrationAttribute";
    private const string MigrationInterface = "Kevsoft.MigrateMongo.IMigration";
    private const string CollectionAttributeName = "Kevsoft.MigrateMongo.ManagedCollectionAttribute";
    private const string CollectionInterface = "Kevsoft.MigrateMongo.ICollectionDefinition<TDocument>";
    private const string ViewAttributeName = "Kevsoft.MigrateMongo.ManagedViewAttribute";
    private const string ViewInterface = "Kevsoft.MigrateMongo.IViewDefinition<TDocument>";

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        // [Migration] only applies to classes, which includes `record` and `record class` (but not `record struct`).
        var migrations = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                AttributeName,
                static (node, _) => node.IsKind(SyntaxKind.ClassDeclaration) || node.IsKind(SyntaxKind.RecordDeclaration),
                static (ctx, ct) => Transform(ctx, ct))
            .Collect();

        var collections = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                CollectionAttributeName,
                static (node, _) => node.IsKind(SyntaxKind.ClassDeclaration) || node.IsKind(SyntaxKind.RecordDeclaration),
                static (ctx, ct) => TransformCollection(ctx, CollectionInterface, view: false, ct))
            .Collect();

        var views = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                ViewAttributeName,
                static (node, _) => node.IsKind(SyntaxKind.ClassDeclaration) || node.IsKind(SyntaxKind.RecordDeclaration),
                static (ctx, ct) => TransformCollection(ctx, ViewInterface, view: true, ct))
            .Collect();

        context.RegisterSourceOutput(
            migrations.Combine(collections.Combine(views)),
            static (spc, items) => Emit(spc, items.Left, items.Right.Left.AddRange(items.Right.Right)));
    }

    private static MigrationModel Transform(GeneratorAttributeSyntaxContext ctx, System.Threading.CancellationToken ct)
    {
        var symbol = (INamedTypeSymbol)ctx.TargetSymbol;
        var syntax = (TypeDeclarationSyntax)ctx.TargetNode;
        var attribute = ctx.Attributes[0];
        var location = LocationInfo.From(syntax.Identifier.GetLocation());

        var id = attribute.ConstructorArguments.Length > 0 ? attribute.ConstructorArguments[0].Value as string : null;
        var name = attribute.ConstructorArguments.Length > 1 ? attribute.ConstructorArguments[1].Value as string : null;
        var transaction = 0;
        foreach (var named in attribute.NamedArguments)
        {
            if (named.Key == "Transaction" && named.Value.Value is int value)
            {
                transaction = value;
            }
        }

        var implementsInterface = symbol.AllInterfaces.Any(i => i.ToDisplayString() == MigrationInterface);
        var accessible = IsAccessible(symbol);

        var ctor = Constructor(symbol);
        var parameters = ctor is null
            ? ImmutableArray<string>.Empty
            : ctor.Parameters.Select(p => p.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)).ToImmutableArray();

        ct.ThrowIfCancellationRequested();

        return new MigrationModel(
            Id: id ?? string.Empty,
            Name: name ?? string.Empty,
            TypeName: symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            DisplayName: symbol.ToDisplayString(),
            Transaction: transaction,
            Checksum: ComputeChecksum(syntax),
            Parameters: new EquatableArray<string>(parameters),
            ImplementsInterface: implementsInterface,
            IsAbstract: symbol.IsAbstract,
            IsGeneric: HasGenericContainingType(symbol),
            IsAccessible: accessible,
            HasConstructor: ctor is not null,
            Location: location);
    }

    private static CollectionModel TransformCollection(GeneratorAttributeSyntaxContext ctx, string definitionInterface, bool view, System.Threading.CancellationToken ct)
    {
        var symbol = (INamedTypeSymbol)ctx.TargetSymbol;
        var syntax = (TypeDeclarationSyntax)ctx.TargetNode;
        var attribute = ctx.Attributes[0];
        var name = attribute.ConstructorArguments.Length > 0 ? attribute.ConstructorArguments[0].Value as string : null;
        var on = view && attribute.ConstructorArguments.Length > 1 ? attribute.ConstructorArguments[1].Value as string : null;

        var definitions = symbol.AllInterfaces
            .Where(i => i.OriginalDefinition.ToDisplayString() == definitionInterface)
            .ToList();
        var ctor = Constructor(symbol);
        var parameters = ctor is null
            ? ImmutableArray<string>.Empty
            : ctor.Parameters.Select(p => p.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)).ToImmutableArray();

        ct.ThrowIfCancellationRequested();

        return new CollectionModel(
            Name: name ?? string.Empty,
            TypeName: symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            DisplayName: symbol.ToDisplayString(),
            DocumentType: definitions.Count == 1 ? definitions[0].TypeArguments[0].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) : string.Empty,
            DefinitionCount: definitions.Count,
            Parameters: new EquatableArray<string>(parameters),
            IsAbstract: symbol.IsAbstract,
            IsAccessible: IsAccessible(symbol),
            HasConstructor: ctor is not null,
            Location: LocationInfo.From(syntax.Identifier.GetLocation()),
            ViewOn: view ? on ?? string.Empty : null);
    }

    /// <summary>The public or internal constructor with the most parameters (parameterless if that's all there is).</summary>
    private static IMethodSymbol? Constructor(INamedTypeSymbol symbol) => symbol.InstanceConstructors
        .Where(c => c.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal)
        .OrderByDescending(c => c.Parameters.Length)
        .FirstOrDefault();

    private static bool IsAccessible(INamedTypeSymbol symbol)
    {
        for (var current = symbol; current is not null; current = current.ContainingType)
        {
            if (current.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal))
            {
                return false;
            }
        }

        return true;
    }

    private static bool HasGenericContainingType(INamedTypeSymbol symbol)
    {
        for (var current = symbol; current is not null; current = current.ContainingType)
        {
            if (current.Arity > 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// SHA-256 over the type's tokens joined by single spaces, so whitespace and comment changes don't alter
    /// the checksum but any code change does. Line breaks inside tokens (verbatim, raw and multi-line interpolated
    /// strings) count as LF, so checking a file out with CR LF line endings keeps its checksum. Only this type is
    /// covered, not the code it calls.
    /// </summary>
    internal static string ComputeChecksum(TypeDeclarationSyntax syntax)
    {
        var normalised = string.Join(" ", syntax.DescendantTokens().Select(t => NormaliseLineBreaks(t.Text)));
        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(normalised));
        var builder = new StringBuilder("sha256:", 7 + (hash.Length * 2));
        foreach (var b in hash)
        {
            builder.Append(b.ToString("x2", CultureInfo.InvariantCulture));
        }

        return builder.ToString();
    }

    private static string NormaliseLineBreaks(string text) =>
        text.IndexOf('\r') < 0 ? text : text.Replace("\r\n", "\n").Replace('\r', '\n');

    private static void Emit(SourceProductionContext spc, ImmutableArray<MigrationModel> items, ImmutableArray<CollectionModel> collectionItems)
    {
        var valid = new List<MigrationModel>();
        foreach (var item in items)
        {
            var ok = true;
            var location = item.Location.ToLocation();
            if (!item.ImplementsInterface)
            {
                spc.ReportDiagnostic(Diagnostic.Create(Diagnostics.MustImplementInterface, location, item.DisplayName));
                ok = false;
            }

            if (!IsValidId(item.Id))
            {
                spc.ReportDiagnostic(Diagnostic.Create(Diagnostics.InvalidId, location, item.Id, item.DisplayName));
                ok = false;
            }

            if (string.IsNullOrWhiteSpace(item.Name))
            {
                spc.ReportDiagnostic(Diagnostic.Create(Diagnostics.MissingName, location, item.DisplayName));
                ok = false;
            }

            if (item.IsAbstract || !item.IsAccessible || !item.HasConstructor)
            {
                spc.ReportDiagnostic(Diagnostic.Create(Diagnostics.NotConstructible, location, item.DisplayName));
                ok = false;
            }

            if (item.IsGeneric)
            {
                spc.ReportDiagnostic(Diagnostic.Create(Diagnostics.GenericMigration, location, item.DisplayName));
                ok = false;
            }

            if (ok)
            {
                valid.Add(item);
            }
        }

        foreach (var group in valid.GroupBy(m => m.Id).Where(g => g.Count() > 1))
        {
            foreach (var duplicate in group)
            {
                spc.ReportDiagnostic(Diagnostic.Create(
                    Diagnostics.DuplicateId,
                    duplicate.Location.ToLocation(),
                    duplicate.Id,
                    string.Join(", ", group.Select(g => g.DisplayName))));
            }
        }

        var collections = ValidCollections(spc, collectionItems);
        if (items.Length == 0 && collectionItems.Length == 0)
        {
            return;
        }

        spc.AddSource("MigrateMongo.Migrations.g.cs", Render(
            valid.OrderBy(m => m.Id, StringComparer.Ordinal).ToList(),
            collections.OrderBy(c => c.Name, StringComparer.Ordinal).ToList()));
    }

    private static List<CollectionModel> ValidCollections(SourceProductionContext spc, ImmutableArray<CollectionModel> items)
    {
        var valid = new List<CollectionModel>();
        foreach (var item in items)
        {
            var ok = true;
            var location = item.Location.ToLocation();
            if (item.DefinitionCount != 1)
            {
                spc.ReportDiagnostic(Diagnostic.Create(
                    item.IsView ? Diagnostics.MustImplementViewDefinition : Diagnostics.MustImplementCollectionDefinition, location, item.DisplayName));
                ok = false;
            }

            if (!IsValidCollectionName(item.Name))
            {
                spc.ReportDiagnostic(Diagnostic.Create(Diagnostics.InvalidCollectionName, location, item.Name, item.DisplayName));
                ok = false;
            }

            if (item.ViewOn is { } on && !IsValidCollectionName(on))
            {
                spc.ReportDiagnostic(Diagnostic.Create(Diagnostics.InvalidCollectionName, location, on, item.DisplayName));
                ok = false;
            }

            if (item.IsAbstract || !item.IsAccessible || !item.HasConstructor)
            {
                spc.ReportDiagnostic(Diagnostic.Create(Diagnostics.CollectionNotConstructible, location, item.DisplayName));
                ok = false;
            }

            if (ok)
            {
                valid.Add(item);
            }
        }

        foreach (var group in valid.GroupBy(c => c.Name).Where(g => g.Count() > 1))
        {
            foreach (var duplicate in group)
            {
                spc.ReportDiagnostic(Diagnostic.Create(
                    Diagnostics.DuplicateCollection,
                    duplicate.Location.ToLocation(),
                    duplicate.Name,
                    string.Join(", ", group.Select(g => g.DisplayName))));
            }
        }

        var unique = valid.GroupBy(c => c.Name).Where(g => g.Count() == 1).Select(g => g.First()).ToList();
        var views = unique.Where(c => c.IsView).ToDictionary(c => c.Name, StringComparer.Ordinal);
        foreach (var view in views.Values)
        {
            // Follow the chain of views it reads from; one that comes back to the start is in a cycle.
            var chain = new List<string> { view.Name };
            var current = view.ViewOn!;
            while (views.TryGetValue(current, out var next) && !chain.Contains(current))
            {
                chain.Add(current);
                current = next.ViewOn!;
            }

            if (current == view.Name)
            {
                chain.Add(view.Name);
                spc.ReportDiagnostic(Diagnostic.Create(Diagnostics.ViewCycle, view.Location.ToLocation(), view.Name, string.Join(" → ", chain)));
            }
        }

        return unique;
    }

    private static bool IsValidId(string id) => id.Length == 14 && id.All(c => c is >= '0' and <= '9');

    private static bool IsValidCollectionName(string name) =>
        name.Trim().Length > 0 && name.IndexOf('$') < 0 && name.IndexOf('\0') < 0 &&
        !name.StartsWith("system.", StringComparison.Ordinal);

    private static string Render(IReadOnlyList<MigrationModel> migrations, IReadOnlyList<CollectionModel> collections)
    {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("#pragma warning disable");
        sb.AppendLine("namespace Kevsoft.MigrateMongo.Generated");
        sb.AppendLine("{");
        sb.AppendLine("    [global::System.CodeDom.Compiler.GeneratedCode(\"Kevsoft.MigrateMongo.SourceGenerator\", \"1.0\")]");
        sb.AppendLine("    internal sealed class GeneratedMigrationSource : global::Kevsoft.MigrateMongo.IMigrationSource");
        sb.AppendLine("    {");
        sb.AppendLine("        private static readonly global::Kevsoft.MigrateMongo.MigrationDescriptor[] Migrations = new global::Kevsoft.MigrateMongo.MigrationDescriptor[]");
        sb.AppendLine("        {");
        foreach (var m in migrations)
        {
            sb.Append("            new global::Kevsoft.MigrateMongo.MigrationDescriptor(")
                .Append(Literal(m.Id)).Append(", ")
                .Append(Literal(m.Name)).Append(", ")
                .Append("\"csharp\", ")
                .Append(Literal(m.DisplayName)).Append(", ")
                .Append(Literal(m.Checksum)).Append(", ")
                .Append("(global::Kevsoft.MigrateMongo.TransactionMode)").Append(m.Transaction).Append(", ");
            AppendFactory(sb, m.TypeName, m.DisplayName, "migration", m.Parameters);
            sb.AppendLine("),");
        }

        sb.AppendLine("        };");
        sb.AppendLine();
        sb.AppendLine("        private static readonly global::Kevsoft.MigrateMongo.CollectionDescriptor[] Collections = new global::Kevsoft.MigrateMongo.CollectionDescriptor[]");
        sb.AppendLine("        {");
        foreach (var c in collections)
        {
            if (c.ViewOn is { } on)
            {
                sb.Append("            global::Kevsoft.MigrateMongo.CollectionDescriptor.CreateView<")
                    .Append(c.TypeName).Append(", ").Append(c.DocumentType).Append(">(")
                    .Append(Literal(c.Name)).Append(", ")
                    .Append(Literal(on)).Append(", ")
                    .Append(Literal(c.DisplayName)).Append(", ");
                AppendFactory(sb, c.TypeName, c.DisplayName, "view definition", c.Parameters);
                sb.AppendLine("),");
                continue;
            }

            sb.Append("            global::Kevsoft.MigrateMongo.CollectionDescriptor.Create<")
                .Append(c.TypeName).Append(", ").Append(c.DocumentType).Append(">(")
                .Append(Literal(c.Name)).Append(", ")
                .Append(Literal(c.DisplayName)).Append(", ");
            AppendFactory(sb, c.TypeName, c.DisplayName, "collection definition", c.Parameters);
            sb.AppendLine("),");
        }

        sb.AppendLine("        };");
        sb.AppendLine();
        sb.AppendLine("        private static readonly global::Kevsoft.MigrateMongo.MigrationSourceContents Contents = new global::Kevsoft.MigrateMongo.MigrationSourceContents(Migrations, Collections);");
        sb.AppendLine();
        sb.AppendLine("        public global::System.Threading.Tasks.ValueTask<global::Kevsoft.MigrateMongo.MigrationSourceContents> LoadAsync(global::System.Threading.CancellationToken cancellationToken)");
        sb.AppendLine("            => new global::System.Threading.Tasks.ValueTask<global::Kevsoft.MigrateMongo.MigrationSourceContents>(Contents);");
        sb.AppendLine();
        sb.AppendLine("        private static T Resolve<T>(global::System.IServiceProvider sp, string kind, string type)");
        sb.AppendLine("            => (T?)sp.GetService(typeof(T)) ?? throw new global::System.InvalidOperationException(");
        sb.AppendLine("                $\"Unable to resolve service '{typeof(T)}' for {kind} '{type}'. Register it in the runner's service configuration.\");");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    internal static class GeneratedMigrationSourceRegistration");
        sb.AppendLine("    {");
        sb.AppendLine("        [global::System.Runtime.CompilerServices.ModuleInitializer]");
        sb.AppendLine("        internal static void Register()");
        sb.AppendLine("            => global::Kevsoft.MigrateMongo.MigrationRegistry.Register(typeof(GeneratedMigrationSource).Assembly, new GeneratedMigrationSource());");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static void AppendFactory(StringBuilder sb, string typeName, string displayName, string kind, EquatableArray<string> parameters)
    {
        sb.Append("static sp => new ").Append(typeName).Append('(');
        for (var i = 0; i < parameters.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(", ");
            }

            sb.Append("Resolve<").Append(parameters[i]).Append(">(sp, ").Append(Literal(kind)).Append(", ").Append(Literal(displayName)).Append(')');
        }

        sb.Append(')');
    }

    private static string Literal(string value) =>
        Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(value, quote: true);
}
