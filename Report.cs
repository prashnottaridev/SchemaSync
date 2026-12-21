using System.Net;
using System.Text;
using MySqlConnector;

namespace SchemaSync;

record Finding(string Severity, string Profile, string Table, string Column, string Detail);

class Report
{
    public List<string> Checks { get; } = [];
    public List<Finding> Findings { get; } = [];
    public int ExitCode => Findings.Any(f => f.Severity == "Incomplete") ? 2 :
        Findings.Any(f => f.Severity == "Error") ? 1 : 0;

    readonly HashSet<Finding> seen = [];
    public void Add(string severity, string profile, string table, string column, string detail = "")
    {
        var finding = new Finding(severity, profile, table, column, detail);
        if (seen.Add(finding)) Findings.Add(finding);
    }

    public void Validate(string profile, Dictionary<string, string[]> expected, Dictionary<string, TableSchema> actual)
    {
        foreach (var (table, columns) in expected)
        {
            if (!actual.TryGetValue(table, out var found))
            {
                var similar = actual.Keys.FirstOrDefault(t => t.Equals(table, StringComparison.OrdinalIgnoreCase));
                if (similar != null) Add("Error", profile, table, "", $"Table casing differs: {similar}");
                else Add("Error", profile, table, "", "Missing table");
                continue;
            }
            foreach (var column in columns)
            {
                if (!found.Columns.ContainsKey(column))
                    Add("Error", profile, table, column, "Missing column");
                else if (found.Columns[column].ColumnName != column)
                    Add("Info", profile, table, column, $"Column casing: {found.Columns[column].ColumnName}");
            }
        }
    }

    public void Compare(string profile, Dictionary<string, TableSchema> expected, Dictionary<string, TableSchema> actual)
    {
        Validate(profile, expected.ToDictionary(p => p.Key, p => p.Value.Columns.Keys.ToArray()), actual);
        foreach (var (table, target) in actual)
        {
            if (!expected.TryGetValue(table, out var source))
            {
                Add("Info", profile, table, "", "Target-only table");
                continue;
            }
            foreach (var (name, b) in target.Columns)
            {
                if (!source.Columns.TryGetValue(name, out var a))
                {
                    var required = !b.IsNullable && b.DefaultValue == null && string.IsNullOrEmpty(b.Extra);
                    Add(required ? "Warning" : "Info", profile, table, name, required ? "Target-only required column" : "Target-only column");
                    continue;
                }
                static string Shape(ColumnSchema c) => $"{c.ColumnType} {(c.IsNullable ? "NULL" : "NOT NULL")} {c.Extra} {(c.ColumnKey == "PRI" ? "PK" : "")}".Trim();
                if (Shape(a) != Shape(b)) Add("Error", profile, table, name, $"Expected {Shape(a)}, found {Shape(b)}");
                if (a.DefaultValue != b.DefaultValue) Add("Warning", profile, table, name, "Default differs");
            }
            foreach (var (name, index) in source.Indexes)
            {
                if (!target.Indexes.TryGetValue(name, out var other))
                    Add("Warning", profile, table, "", $"Missing index {name}");
                else if (index.IsUnique != other.IsUnique || !index.Columns.SequenceEqual(other.Columns, StringComparer.OrdinalIgnoreCase))
                    Add("Warning", profile, table, "", $"Index differs: {name}");
            }
        }
    }

    public string ReviewSql(string source)
    {
        var sql = new StringBuilder("-- Review only. Select and verify the target schema before use. No changes were applied.\n");
        using var connection = new MySqlConnection(source);
        connection.Open();
        static string Quote(string name) => "`" + name.Replace("`", "``") + "`";
        foreach (var group in Findings.Where(f => f.Detail is "Missing table" or "Missing column").GroupBy(f => f.Table))
        {
            var name = Quote(group.Key);
            using var cmd = new MySqlCommand("SHOW CREATE TABLE " + name, connection);
            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) throw new Problem("Could not retrieve source definition.");
            var ddl = reader.GetString(1);
            if (!ddl.StartsWith("CREATE TABLE ", StringComparison.Ordinal))
            {
                sql.AppendLine("-- View skipped. Review the report.");
                continue;
            }
            if (group.First().Detail == "Missing table") sql.AppendLine(ddl + ";");
            else foreach (var finding in group)
            {
                var definition = ddl.Split('\n').Select(s => s.Trim())
                    .SingleOrDefault(s => s.StartsWith(Quote(finding.Column) + " ", StringComparison.Ordinal));
                if (definition == null) sql.AppendLine("-- Unresolved column. Review the report.");
                else sql.AppendLine($"ALTER TABLE {name} ADD COLUMN {definition.TrimEnd(',')};");
            }
        }
        return sql.ToString();
    }

    public void Print()
    {
        foreach (var check in Checks) Console.WriteLine(check);
        foreach (var f in Findings) Console.WriteLine($"{f.Severity} {f.Profile} {f.Table} {f.Column} {f.Detail}");
        Console.WriteLine($"Findings: {Findings.Count}. Exit code: {ExitCode}");
    }

    public string Html()
    {
        static string E(string text) => WebUtility.HtmlEncode(text);
        var html = new StringBuilder("""
            <!doctype html><html lang="en"><meta charset="utf-8"><title>SchemaSync report</title>
            <style>body{font:16px system-ui;margin:4% auto;width:92%;color:#19324a}table{width:100%;border-collapse:collapse}
            th,td{padding:10px;text-align:left;border-bottom:1px solid #dde5ed;overflow-wrap:anywhere}
            th{background:#183650;color:white;position:sticky;top:0}.Error,.Incomplete{color:#ac2525}.Warning{color:#884e00}
            input{padding:10px;width:45%;margin-bottom:16px}</style><h1>SchemaSync</h1>
            """);
        foreach (var check in Checks) html.Append($"<p>{E(check)}</p>");
        html.Append($"<p>{Findings.Count} findings · Exit {ExitCode} · {DateTime.UtcNow:u}</p>");
        html.Append("""
            <input aria-label="Filter findings" placeholder="Filter by table, column or severity"
             oninput="for(const r of document.querySelectorAll('tbody tr'))r.hidden=!r.textContent.toLowerCase().includes(this.value.toLowerCase())">
            <table><thead><tr><th>Severity<th>Target<th>Table<th>Column<th>Finding</tr></thead><tbody>
            """);
        foreach (var f in Findings)
            html.Append($"<tr><td class='{f.Severity}'>{f.Severity}<td>{E(f.Profile)}<td>{E(f.Table)}<td>{E(f.Column)}<td>{E(f.Detail)}</tr>");
        return html.Append("</tbody></table></html>").ToString();
    }
}
