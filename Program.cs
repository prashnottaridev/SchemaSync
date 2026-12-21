using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MySqlConnector;
using Newtonsoft.Json;

namespace SchemaSync
{
    partial class Program
    {
        // Helper to find the solution root
        static string GetSolutionRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "PalWebAdminAPI.sln")))
                    return dir.FullName;
                dir = dir.Parent;
            }
            return Directory.GetCurrentDirectory();
        }

        static void Snapshot(string connection, string snapshotPath, string root)
        {
            if (!snapshotPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                throw new Problem("Snapshot requires a JSON file.");
            var snapshot = File.Exists(snapshotPath) ? Read<Dictionary<string, TableSchema>>(snapshotPath) : null;
            if (snapshot != null && (snapshot.Count == 0 || snapshot.Any(x => x.Value.TableName != x.Key)))
                throw new Problem("Invalid baseline. Choose a SchemaSync snapshot.");
            string dbName = GetDatabaseName(connection);
            Console.WriteLine($"Connecting to DEV database: '{dbName}'...");

            var currentSchema = GetCurrentSchema(connection, dbName);
            Console.WriteLine($"  Found {currentSchema.Count} tables.");

            if (snapshot == null)
            {
                Save(snapshotPath, JsonConvert.SerializeObject(currentSchema, Formatting.Indented), ".json");
                return;
            }

            Console.WriteLine("Loaded existing snapshot. Comparing...");
            Console.WriteLine();

            var changes = DetectChanges(snapshot, currentSchema);

            if (changes.Count == 0)
            {
                Console.WriteLine("No schema changes detected. Everything is in sync.");
                return;
            }

            Console.WriteLine("Changes detected:");
            foreach (var change in changes)
            {
                Console.WriteLine($"  {change.Summary}");
            }
            Console.WriteLine();

            var migrationsPath = Directory.CreateDirectory(Path.Combine(root, "Database", "migrations")).FullName;
            string migrationFile = GenerateMigration(changes, dbName, migrationsPath);
            File.WriteAllText(snapshotPath, JsonConvert.SerializeObject(currentSchema, Formatting.Indented));

            Console.WriteLine("Migration file created:");
            Console.WriteLine($"   {Path.GetRelativePath(GetSolutionRoot(), migrationFile)}");
            Console.WriteLine();
            Console.WriteLine("Snapshot updated.");
        }

        static string GetDatabaseName(string connectionString)
        {
            var builder = new MySqlConnectionStringBuilder(connectionString);
            return builder.Database;
        }

        static Dictionary<string, TableSchema> GetCurrentSchema(string connectionString, string dbName)
        {
            var schema = new Dictionary<string, TableSchema>();

            using var conn = new MySqlConnection(connectionString);
            conn.Open();

            // Get columns
            using (var cmd = new MySqlCommand(
                "SELECT TABLE_NAME, COLUMN_NAME, DATA_TYPE, IS_NULLABLE, COLUMN_TYPE, COLUMN_DEFAULT, EXTRA, COLUMN_KEY " +
                "FROM information_schema.COLUMNS " +
                "WHERE TABLE_SCHEMA = @dbName AND TABLE_NAME <> 'db_migrations' " +
                "ORDER BY TABLE_NAME, ORDINAL_POSITION", conn))
            {
                cmd.Parameters.AddWithValue("@dbName", dbName);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    string tableName = reader.GetString("TABLE_NAME");
                    if (!schema.ContainsKey(tableName)) schema[tableName] = new TableSchema { TableName = tableName };

                    var column = new ColumnSchema
                    {
                        ColumnName = reader.GetString("COLUMN_NAME"),
                        DataType = reader.GetString("DATA_TYPE"),
                        IsNullable = reader.GetString("IS_NULLABLE") == "YES",
                        ColumnType = reader.GetString("COLUMN_TYPE"),
                        DefaultValue = reader.IsDBNull(reader.GetOrdinal("COLUMN_DEFAULT")) ? null : reader.GetString("COLUMN_DEFAULT"),
                        Extra = reader.GetString("EXTRA"),
                        ColumnKey = reader.GetString("COLUMN_KEY")
                    };
                    schema[tableName].Columns[column.ColumnName] = column;
                }
            }

            // Get indexes
            using (var cmd = new MySqlCommand(
                "SELECT TABLE_NAME, INDEX_NAME, COLUMN_NAME, NON_UNIQUE " +
                "FROM information_schema.STATISTICS " +
                "WHERE TABLE_SCHEMA = @dbName " +
                "ORDER BY TABLE_NAME, INDEX_NAME, SEQ_IN_INDEX", conn))
            {
                cmd.Parameters.AddWithValue("@dbName", dbName);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    string tableName = reader.GetString("TABLE_NAME");
                    if (!schema.ContainsKey(tableName)) continue;

                    string indexName = reader.GetString("INDEX_NAME");
                    if (indexName == "PRIMARY") continue;

                    if (!schema[tableName].Indexes.ContainsKey(indexName))
                    {
                        schema[tableName].Indexes[indexName] = new IndexSchema
                        {
                            IndexName = indexName,
                            IsUnique = reader.GetInt32("NON_UNIQUE") == 0
                        };
                    }
                    schema[tableName].Indexes[indexName].Columns.Add(reader.GetString("COLUMN_NAME"));
                }
            }

            if (schema.Count == 0) throw new Problem("No visible tables. Check the database and metadata permissions.");
            return schema;
        }

        static List<SchemaChange> DetectChanges(Dictionary<string, TableSchema> oldSchema, Dictionary<string, TableSchema> newSchema)
        {
            var changes = new List<SchemaChange>();

            foreach (var tablePair in newSchema)
            {
                string tableName = tablePair.Key;
                var newTable = tablePair.Value;

                if (!oldSchema.ContainsKey(tableName))
                {
                    changes.Add(new SchemaChange { Type = ChangeType.NewTable, TableName = tableName, Table = newTable, Summary = $"[NEW TABLE]      {tableName}" });
                    continue;
                }

                var oldTable = oldSchema[tableName];

                // Check columns
                foreach (var colPair in newTable.Columns)
                {
                    string colName = colPair.Key;
                    var newCol = colPair.Value;

                    if (!oldTable.Columns.ContainsKey(colName))
                    {
                        changes.Add(new SchemaChange { Type = ChangeType.NewColumn, TableName = tableName, ColumnName = colName, Column = newCol, Summary = $"[NEW COLUMN]     {tableName}.{colName} ({newCol.ColumnType})" });
                    }
                    else
                    {
                        var oldCol = oldTable.Columns[colName];
                        if (newCol.ColumnType != oldCol.ColumnType || newCol.IsNullable != oldCol.IsNullable || newCol.DefaultValue != oldCol.DefaultValue || newCol.Extra != oldCol.Extra)
                        {
                            changes.Add(new SchemaChange { Type = ChangeType.ModifyColumn, TableName = tableName, ColumnName = colName, Column = newCol, Summary = $"[MODIFY COLUMN]  {tableName}.{colName} ({newCol.ColumnType})" });
                        }
                    }
                }

                // Check indexes
                foreach (var idxPair in newTable.Indexes)
                {
                    string idxName = idxPair.Key;
                    var newIdx = idxPair.Value;

                    if (!oldTable.Indexes.ContainsKey(idxName))
                    {
                        changes.Add(new SchemaChange { Type = ChangeType.NewIndex, TableName = tableName, IndexName = idxName, Index = newIdx, Summary = $"[NEW INDEX]      {tableName}.{idxName}" });
                    }
                }
            }

            // Detect drops (warning only)
            foreach (var tablePair in oldSchema)
            {
                if (!newSchema.ContainsKey(tablePair.Key))
                {
                    changes.Add(new SchemaChange { Type = ChangeType.DropTable, TableName = tablePair.Key, Summary = $"[DROPPED TABLE]  {tablePair.Key} (Note: Never auto-dropped, manually review)" });
                }
                else
                {
                    var newTable = newSchema[tablePair.Key];
                    foreach (var colPair in tablePair.Value.Columns)
                    {
                        if (!newTable.Columns.ContainsKey(colPair.Key))
                        {
                            changes.Add(new SchemaChange { Type = ChangeType.DropColumn, TableName = tablePair.Key, ColumnName = colPair.Key, Summary = $"[DROPPED COLUMN] {tablePair.Key}.{colPair.Key} (Note: Never auto-dropped, manually review)" });
                        }
                    }
                }
            }

            return changes;
        }

        static string GenerateMigration(List<SchemaChange> changes, string dbName, string migrationsDir)
        {
            int lastVersion = 0;
            var sqlFiles = Directory.GetFiles(migrationsDir, "V*__*.sql");
            if (sqlFiles.Length > 0)
            {
                lastVersion = sqlFiles
                    .Select(f => Path.GetFileName(f).Split("__")[0].Substring(1))
                    .Select(v => int.TryParse(v, out int r) ? r : 0)
                    .DefaultIfEmpty(0)
                    .Max();
            }

            string version = $"V{(lastVersion + 1):D3}";
            string fileName = $"{version}__auto_{DateTime.Now:yyyy-MM-dd}.sql";
            string filePath = Path.Combine(migrationsDir, fileName);

            using var sw = new StreamWriter(filePath);
            sw.WriteLine($"-- Auto-generated by SchemaSync on {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            sw.WriteLine("-- Review before applying to PROD");
            sw.WriteLine();
            sw.WriteLine($"USE `{dbName}`;");
            sw.WriteLine();

            foreach (var change in changes)
            {
                if (change.Type == ChangeType.NewTable)
                {
                    sw.WriteLine($"CREATE TABLE IF NOT EXISTS `{change.TableName}` (");
                    var colLines = change.Table.Columns.Values.Select(c => 
                        "  " + FormatColumnDefinition(c, true)
                    ).ToList();
                    
                    // Add Primary Key if exists (found in Extra or implicitly if 'id')
                    // Actually, information_schema.STATISTICS contains it, but I skipped PRIMARY in GetCurrentSchema
                    // Let's just trust what's in ColumnSchema.Extra (like 'auto_increment')
                    
                    sw.WriteLine(string.Join(",\n", colLines));
                    sw.WriteLine(");");
                    sw.WriteLine();

                    // Also add indexes for the new table
                    foreach (var idx in change.Table.Indexes.Values)
                    {
                        string cols = string.Join(", ", idx.Columns.Select(c => $"`{c}`"));
                        sw.WriteLine($"ALTER TABLE `{change.TableName}` ADD {(idx.IsUnique ? "UNIQUE" : "")} INDEX `{idx.IndexName}` ({cols});");
                    }
                }
                else if (change.Type == ChangeType.NewColumn)
                {
                    sw.WriteLine($"ALTER TABLE `{change.TableName}` ADD COLUMN {FormatColumnDefinition(change.Column, true)};");
                }
                else if (change.Type == ChangeType.ModifyColumn)
                {
                    sw.WriteLine($"ALTER TABLE `{change.TableName}` MODIFY COLUMN {FormatColumnDefinition(change.Column, true)};");
                }
                else if (change.Type == ChangeType.NewIndex)
                {
                    string cols = string.Join(", ", change.Index.Columns.Select(c => $"`{c}`"));
                    sw.WriteLine($"ALTER TABLE `{change.TableName}` ADD {(change.Index.IsUnique ? "UNIQUE" : "")} INDEX `{change.IndexName}` ({cols});");
                }
            }

            return filePath;
        }

        static string FormatColumnDefinition(ColumnSchema c, bool includePrimaryKey)
        {
            var parts = new List<string> { $"`{c.ColumnName}`", c.ColumnType, c.IsNullable ? "NULL" : "NOT NULL" };
            if (c.DefaultValue != null) parts.Add($"DEFAULT {FormatDefault(c.DefaultValue)}");
            if (includePrimaryKey && c.ColumnKey == "PRI") parts.Add("PRIMARY KEY");
            if (!string.IsNullOrEmpty(c.Extra)) parts.Add(c.Extra);
            return string.Join(" ", parts);
        }

        static string FormatDefault(string val)
        {
            if (val == "CURRENT_TIMESTAMP") return val;
            if (double.TryParse(val, out _)) return val;
            return $"'{val}'";
        }
    }

    class TableSchema
    {
        public string TableName { get; set; } = null!;
        public Dictionary<string, ColumnSchema> Columns { get; set; } = new Dictionary<string, ColumnSchema>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, IndexSchema> Indexes { get; set; } = new Dictionary<string, IndexSchema>();
    }

    class ColumnSchema
    {
        public string ColumnName { get; set; } = null!;
        public string DataType { get; set; } = null!;
        public bool IsNullable { get; set; }
        public string ColumnType { get; set; } = null!;
        public string? DefaultValue { get; set; }
        public string Extra { get; set; } = null!;
        public string ColumnKey { get; set; } = null!;
    }

    class IndexSchema
    {
        public string IndexName { get; set; } = null!;
        public bool IsUnique { get; set; }
        public List<string> Columns { get; set; } = new List<string>();
    }

    enum ChangeType { NewTable, NewColumn, ModifyColumn, DropTable, DropColumn, NewIndex }

    class SchemaChange
    {
        public ChangeType Type { get; set; }
        public string TableName { get; set; } = null!;
        public string ColumnName { get; set; } = null!;
        public string IndexName { get; set; } = null!;
        public ColumnSchema Column { get; set; } = null!;
        public IndexSchema Index { get; set; } = null!;
        public TableSchema Table { get; set; } = null!;
        public string Summary { get; set; } = null!;
    }
}
