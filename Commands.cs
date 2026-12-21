using MySqlConnector;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace SchemaSync;

class Problem(string message) : Exception(message);
record Profile(string? File, string? Key);
record Scope(string Profile, string Production, string[]? Scan, string[]? Entities, string? Context, bool All,
    Dictionary<string, string[]>? ExtraTables, Dictionary<string, string>? TableOverrides);
record Settings(Dictionary<string, Profile> Profiles, Dictionary<string, Scope[]> Projects);
record Contract(string Profile, string Production, Dictionary<string, string[]> Tables, string[] Unresolved);
record Manifest(string Project, Contract[] Stores);

partial class Program
{
    const string Help = """
        SchemaSync | read-only checks
          compare --source Dev --target WebApi [--generate-sql review.sql]
          validate --project NotificationAPI [--production]
          validate --project Domain --source Dev --target WebApi
          manifest --project NotificationAPI --out release.json
          validate --manifest release.json --production
          snapshot [--file baseline.json]    legacy local snapshot + migration files
        Optional: --config profiles.json, --root solution-path
        Reports: --html report.html --json report.json
        Outputs must be new files. Exit 0 = no errors, 1 = differences, 2 = incomplete check.
        """;

    static T Read<T>(string file)
    {
        var token = JToken.Parse(File.ReadAllText(file), new JsonLoadSettings
        {
            DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error
        });
        return token.ToObject<T>() ?? throw new Problem($"Empty configuration: {file}");
    }

    static void Save(string path, string content, string extension)
    {
        if (!path.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            throw new Problem($"Expected a {extension} output file.");
        using var writer = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write));
        writer.Write(content);
        Console.WriteLine($"Wrote {path}");
    }

    static TValue Lookup<TValue>(Dictionary<string, TValue> map, string key) =>
        map.FirstOrDefault(p => p.Key.Equals(key, StringComparison.OrdinalIgnoreCase)) is { Key: not null } pair
            ? pair.Value : throw new Problem($"Unknown name '{key}'. Choose from {string.Join(", ", map.Keys)}.");

    static int Main(string[] args)
    {
        try { return Run(args); }
        catch (Problem e) { Console.Error.WriteLine(e.Message); }
        catch (MySqlException e) { Console.Error.WriteLine($"MySQL error {e.Number}. Check connection and schema permissions."); }
        catch (JsonException e) { Console.Error.WriteLine($"Invalid JSON or duplicate property ({e.GetType().Name}). Check configuration and snapshots."); }
        catch (IOException e) { Console.Error.WriteLine(e.Message); }
        catch (Exception e) { Console.Error.WriteLine($"Check failed ({e.GetType().Name}). Check configuration, paths and permissions."); }
        return 2;
    }

    static int Run(string[] args)
    {
        if (args.Length == 0 || args[0] is "help" or "--help") { Console.WriteLine(Help); return 0; }
        var allowed = args[0] switch
        {
            "compare" => "--source --target --generate-sql --json --html",
            "validate" => "--project --manifest --production --source --target --json --html",
            "manifest" => "--project --out",
            "snapshot" => "--file",
            _ => throw new Problem(Help)
        };
        var options = new Dictionary<string, string>();
        for (var i = 1; i < args.Length; i++)
        {
            var key = args[i];
            if (!(allowed + " --config --root").Split(' ').Contains(key) || options.ContainsKey(key))
                throw new Problem($"Unexpected or duplicate option {key}");
            if (key == "--production") options.Add(key, "true");
            else if (++i == args.Length || args[i].StartsWith("--")) throw new Problem($"Missing value for {key}");
            else options.Add(key, args[i]);
        }
        string Need(string key) => options.GetValueOrDefault(key) ?? throw new Problem($"Specify {key}.");
        var root = options.GetValueOrDefault("--root") ?? GetSolutionRoot();
        var settings = Read<Settings>(options.GetValueOrDefault("--config") ?? Path.Combine(AppContext.BaseDirectory, "profiles.json"));
        string Connection(string name)
        {
            var profile = Lookup(settings.Profiles, name);
            var env = "SCHEMASYNC_" + name.ToUpperInvariant();
            string? value = Environment.GetEnvironmentVariable(env);
            if (value == null && profile.File != null && profile.Key != null)
            {
                JToken? token = Read<JObject>(Path.Combine(root, profile.File));
                foreach (var part in profile.Key.Split(':')) token = token?[part];
                value = token?.Value<string>();
            }
            if (string.IsNullOrWhiteSpace(value) || string.IsNullOrWhiteSpace(GetDatabaseName(value)))
                throw new Problem($"Configure {env} with a named database. No fallback used.");
            return value;
        }

        var report = new Report();
        Dictionary<string, TableSchema> Load(string name, string connection)
        {
            var db = GetDatabaseName(connection);
            Console.WriteLine($"Reading {name} ({db})");
            var schema = GetCurrentSchema(connection, db);
            report.Checks.Add($"{name} ({db}) · {schema.Count} tables/views · {schema.Values.Sum(t => t.Columns.Count)} columns");
            return schema;
        }

        if (args[0] == "snapshot")
        {
            Snapshot(Connection("Dev"), options.GetValueOrDefault("--file") ?? Path.Combine(root, "SchemaSync", "schema.snapshot.json"), root);
            return 0;
        }
        if (args[0] == "compare")
        {
            var source = Need("--source");
            var target = Need("--target");
            var from = Connection(source);
            var to = Connection(target);
            var a = new MySqlConnectionStringBuilder(from);
            var b = new MySqlConnectionStringBuilder(to);
            if (a.Server.Equals(b.Server, StringComparison.OrdinalIgnoreCase) && a.Port == b.Port && a.Database == b.Database)
                throw new Problem("Both profiles point to the same database.");
            report.Compare(target, Load(source, from), Load(target, to));
            if (options.TryGetValue("--generate-sql", out var sql))
                Save(sql, report.ReviewSql(from), ".sql");
        }
        else
        {
            if (options.ContainsKey("--manifest") == options.ContainsKey("--project"))
                throw new Problem("Specify a project or a manifest.");
            var manifest = options.TryGetValue("--manifest", out var file)
                ? Read<Manifest>(file)
                : Discover(root, Need("--project"), Lookup(settings.Projects, Need("--project")));
            if (manifest.Stores.Length == 0 || manifest.Stores.Any(s => s.Tables.Count == 0 || s.Tables.Values.Any(c => c.Length == 0)))
                throw new Problem("Empty schema contract. Check mapping configuration.");
            if (args[0] == "manifest")
            {
                Save(Need("--out"), JsonConvert.SerializeObject(manifest, Formatting.Indented), ".json");
                return manifest.Stores.Any(s => s.Unresolved.Length > 0) ? 2 : 0;
            }
            if (options.ContainsKey("--source") && manifest.Stores.Length != 1)
                throw new Problem("--source requires one store.");
            if (options.ContainsKey("--target") && (manifest.Stores.Length != 1 || options.ContainsKey("--production")))
                throw new Problem("--target requires one store and cannot be combined with --production.");
            foreach (var store in manifest.Stores)
            {
                var name = options.GetValueOrDefault("--target") ?? (options.ContainsKey("--production") ? store.Production : store.Profile);
                var schema = Load(name, Connection(name));
                report.Checks.Add($"{manifest.Project} / {name} · {store.Tables.Count} mapped tables");
                foreach (var issue in store.Unresolved) report.Add("Incomplete", name, issue, "");
                report.Validate(name, store.Tables, schema);
                if (options.TryGetValue("--source", out var source))
                {
                    var baseline = Load(source, Connection(source));
                    report.Validate(source, store.Tables, baseline);
                    report.Compare(name, baseline, schema);
                }
            }
        }
        report.Print();
        if (options.TryGetValue("--html", out var html)) Save(html, report.Html(), ".html");
        if (options.TryGetValue("--json", out var json)) Save(json, JsonConvert.SerializeObject(report, Formatting.Indented), ".json");
        return report.ExitCode;
    }
}
