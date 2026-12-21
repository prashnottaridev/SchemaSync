using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SchemaSync;

partial class Program
{
    static IEnumerable<string> Sources(string path)
    {
        foreach (var file in Directory.EnumerateFiles(path, "*.cs")) yield return file;
        foreach (var dir in Directory.EnumerateDirectories(path))
        {
            if (Path.GetFileName(dir) is "obj" or "bin" or "node_modules" or "wwwroot" or ".git") continue;
            foreach (var file in Sources(dir)) yield return file;
        }
    }

    static SyntaxNode Parse(string path) => CSharpSyntaxTree.ParseText(File.ReadAllText(path)).GetRoot();
    static string? Literal(ExpressionSyntax? expression) =>
        expression is LiteralExpressionSyntax l && l.IsKind(SyntaxKind.StringLiteralExpression) ? l.Token.ValueText : null;

    static IEnumerable<AttributeSyntax> Attributes(MemberDeclarationSyntax node, string name) =>
        node.AttributeLists.SelectMany(l => l.Attributes)
            .Where(a => a.Name.ToString().Split('.').Last().Replace("Attribute", "") == name);

    static string? MappingName(AttributeSyntax a) => Literal(a.ArgumentList?.Arguments
        .FirstOrDefault(x => x.NameEquals == null || x.NameEquals.Name.Identifier.Text == "Name")?.Expression);

    // Follow service constructor dependencies instead of assuming every application uses all services.
    static IEnumerable<string> Repositories(string root, string[] folders)
    {
        var services = Sources(Path.Combine(root, "Libraries/Pal.Services"))
            .SelectMany(path => Parse(path).DescendantNodes().OfType<ClassDeclarationSyntax>())
            .SelectMany(c => (c.BaseList?.Types.Select(t => t.Type.ToString().Split('.').Last()) ?? [])
                .Append(c.Identifier.Text).Select(key => (key, c)))
            .ToLookup(x => x.key, x => x.c);
        var pending = new Queue<SyntaxNode>();
        var visited = new HashSet<SyntaxNode>();
        foreach (var folder in folders)
        foreach (var file in Sources(Path.Combine(root, folder)))
            pending.Enqueue(Parse(file));

        while (pending.TryDequeue(out var node))
        {
            if (!visited.Add(node)) continue;
            foreach (var reference in node.DescendantNodes().OfType<GenericNameSyntax>())
            {
                if (reference.Identifier.Text != "IRepository") continue;
                var type = reference.TypeArgumentList.Arguments.Single().ToString().Split('.').Last();
                var alias = reference.SyntaxTree.GetCompilationUnitRoot().Usings
                    .FirstOrDefault(u => u.Alias?.Name.Identifier.Text == type);
                if (alias?.Name != null) type = alias.Name.ToString().Split('.').Last();
                if (type != "" && !reference.Ancestors().OfType<TypeDeclarationSyntax>()
                    .Any(t => t.TypeParameterList?.Parameters.Any(p => p.Identifier.Text == type) == true))
                    yield return type;
            }
            foreach (var ctor in node.DescendantNodes().OfType<ConstructorDeclarationSyntax>())
            foreach (var parameter in ctor.ParameterList.Parameters)
            foreach (var implementation in services[parameter.Type?.ToString().Split('.').Last() ?? ""])
                pending.Enqueue(implementation);
        }
    }

    static Manifest Discover(string root, string project, Scope[] scopes)
    {
        var entities = Sources(Path.Combine(root, "Libraries/Pal.Core/Domain"))
            .SelectMany(path => Parse(path).DescendantNodes().OfType<TypeDeclarationSyntax>())
            .Where(t => Attributes(t, "Table").Any()).ToLookup(t => t.Identifier.ValueText);

        Contract Build(Scope scope)
        {
            var issues = new SortedSet<string>();
            var tables = new Dictionary<string, SortedSet<string>>();
            void Map(string table, string column)
            {
                if (!tables.TryGetValue(table, out var columns))
                    tables[table] = columns = new(StringComparer.OrdinalIgnoreCase);
                columns.Add(column);
            }

            // AuditDbContext maps one entity explicitly via EF's fluent API.
            if (scope.Context != null)
            {
                var calls = Parse(Path.Combine(root, scope.Context)).DescendantNodes().OfType<InvocationExpressionSyntax>();
                string?[] Names(string method) => calls.Where(c => c.Expression is MemberAccessExpressionSyntax m &&
                    m.Name.Identifier.Text == method).Select(c => Literal(c.ArgumentList.Arguments.FirstOrDefault()?.Expression)).ToArray();
                var table = Names("ToTable").SingleOrDefault() ?? throw new Problem("Expected one literal EF table mapping.");
                foreach (var column in Names("HasColumnName"))
                    Map(table, column ?? throw new Problem("Expected literal EF column names."));
                if (Names("Property").Length != Names("HasColumnName").Length) issues.Add("Unmapped EF properties");
            }

            var selected = new SortedSet<string>(scope.Entities ?? []);
            if (scope.All) selected.UnionWith(entities.Select(g => g.Key));
            if (scope.Scan != null) selected.UnionWith(Repositories(root, scope.Scan));

            foreach (var name in selected)
            {
                if (scope.TableOverrides?.TryGetValue(name, out var manual) == true)
                {
                    if (scope.ExtraTables == null || !scope.ExtraTables.TryGetValue(manual, out var columns) || columns.Length == 0)
                        throw new Problem($"Provide explicit extraTables columns for override {name}.");
                    continue;
                }
                var matches = entities[name].ToArray();
                if (matches.Length != 1) { issues.Add($"Missing or ambiguous entity: {name}"); continue; }
                var entity = matches[0];
                var table = MappingName(Attributes(entity, "Table").Single());
                if (table == null) { issues.Add($"Unresolved table: {name}"); continue; }
                foreach (var property in entity.Members.OfType<PropertyDeclarationSyntax>())
                foreach (var attr in Attributes(property, "Column"))
                {
                    var column = MappingName(attr);
                    if (column != null) Map(table, column);
                    else issues.Add($"Unresolved column: {name}.{property.Identifier}");
                }
                if (!tables.ContainsKey(table)) issues.Add($"No mapped columns: {name}");
            }
            foreach (var (table, columns) in scope.ExtraTables ?? [])
            foreach (var column in columns) Map(table, column);
            var mappings = tables.ToDictionary(p => p.Key, p => p.Value.ToArray());
            Console.WriteLine($"{scope.Profile}: {tables.Count} mapped tables, {issues.Count} unresolved");
            foreach (var issue in issues) Console.WriteLine(issue);
            return new Contract(scope.Profile, scope.Production, mappings, issues.ToArray());
        }
        return new Manifest(project, scopes.Select(Build).ToArray());
    }
}
