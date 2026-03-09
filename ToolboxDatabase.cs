// ============================================================================
// ToolboxDatabase.cs — Enumerate all Toolbox standards, families, and size
//                      variants via the Toolbox Browser API + SQLite fallback
// ============================================================================

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SQLite;
using System.IO;
using System.Linq;
using SolidWorks.Interop.sldworks;

namespace ToolboxExporter
{
    /// <summary>
    /// Enumerates every Toolbox variant (standard → category → family → size)
    /// using a two-tier approach:
    ///   Tier 1: Toolbox Browser API (swbrowser.dll)
    ///   Tier 2: Direct SQLite query of SWBrowser.sldedb
    /// Results are merged and deduplicated.
    /// </summary>
    public class ToolboxDatabase
    {
        private readonly string _toolboxRoot;
        private readonly SolidWorksSession _session;
        private readonly Logger _log;

        // Paths relative to the toolbox root for the database file
        private static readonly string[] DbRelativePaths = new[]
        {
            @"lang\english\SWBrowser.sldedb",
            @"lang\English\SWBrowser.sldedb",
            @"SWBrowser.sldedb",
            @"lang\english\SWBrowser.mdb",
        };

        public ToolboxDatabase(string toolboxRoot, SolidWorksSession session, Logger log)
        {
            _toolboxRoot = toolboxRoot ?? throw new ArgumentNullException(nameof(toolboxRoot));
            _session = session ?? throw new ArgumentNullException(nameof(session));
            _log = log ?? throw new ArgumentNullException(nameof(log));
        }

        // =====================================================================
        //  Public — master enumeration
        // =====================================================================

        /// <summary>
        /// Enumerates all Toolbox variants using both API and DB tiers.
        /// Yields each unique variant exactly once.
        /// </summary>
        public IEnumerable<ToolboxVariant> EnumerateAll()
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // --- Tier 1: Toolbox Browser API ---
            _log.Info("=== Tier 1: Enumerating via Toolbox Browser API ===");
            int tier1Count = 0;

            foreach (var variant in EnumerateViaApi())
            {
                if (seen.Add(variant.CompositeKey))
                {
                    tier1Count++;
                    yield return variant;
                }
            }
            _log.Info($"Tier 1 produced {tier1Count} unique variants.");

            // --- Tier 2: Direct SQLite DB ---
            _log.Info("=== Tier 2: Enumerating via direct SQLite read ===");
            int tier2New = 0;

            foreach (var variant in EnumerateViaDatabase())
            {
                if (seen.Add(variant.CompositeKey))
                {
                    tier2New++;
                    yield return variant;
                }
            }
            _log.Info($"Tier 2 added {tier2New} new variants (not seen in Tier 1).");
            _log.Info($"Total unique variants: {seen.Count}");
        }

        /// <summary>
        /// Enumerate only via the database (quicker, no SolidWorks API dependency for enumeration).
        /// </summary>
        public IEnumerable<ToolboxVariant> EnumerateDatabaseOnly()
        {
            return EnumerateViaDatabase();
        }

        // =====================================================================
        //  Tier 1 — Toolbox Browser API
        // =====================================================================

        private IEnumerable<ToolboxVariant> EnumerateViaApi()
        {
            // The Toolbox Browser API is accessed through a COM add-in.
            // Its ProgID / GUID varies by SolidWorks version; we try the known ones.

            object toolboxAddin = null;

            // Known CLSIDs for SolidWorks Toolbox Browser add-in
            string[] guids = new[]
            {
                "{3113AE99-1136-4E3B-A5E0-0E797CFBB7DE}",  // SW 2020+
                "{C3FDE781-7A6F-11D4-8535-00C04F6C8746}",  // Older
            };

            foreach (var guid in guids)
            {
                try
                {
                    toolboxAddin = _session.GetAddInObject(guid);
                    if (toolboxAddin != null)
                    {
                        _log.Info($"Toolbox Browser add-in obtained via GUID {guid}");
                        break;
                    }
                }
                catch (Exception ex)
                {
                    _log.Debug($"GetAddInObject({guid}) failed: {ex.Message}");
                }
            }

            if (toolboxAddin == null)
            {
                _log.Warn("Could not obtain Toolbox Browser add-in — Tier 1 skipped. " +
                          "Ensure the Toolbox add-in is enabled in SolidWorks.");
                yield break;
            }

            // Use late-binding (reflection) to walk the Toolbox object model,
            // because the swbrowser interop assembly may not be present at compile time.
            // The hierarchy is:  Standards → Categories → Types → Components → Sizes

            dynamic tbApp = toolboxAddin;

            int standardCount = 0;
            try
            {
                standardCount = (int)tbApp.StandardsCount;
            }
            catch (Exception ex)
            {
                _log.Warn($"Toolbox API: cannot read StandardsCount — {ex.Message}");
            }

            if (standardCount == 0)
            {
                yield break;
            }

            _log.Info($"Toolbox API reports {standardCount} standards.");

            for (int si = 0; si < standardCount; si++)
            {
                dynamic standard = null;
                string stdName = $"Standard_{si}";

                try
                {
                    standard = tbApp.get_Standard(si);
                    stdName = (string)standard.Name;
                    _log.Info($"  Standard [{si}]: {stdName}");
                }
                catch (Exception ex)
                {
                    _log.Warn($"  Skipping standard index {si}: {ex.Message}");
                    continue;
                }

                int catCount;
                try { catCount = (int)standard.CategoriesCount; }
                catch { continue; }

                for (int ci = 0; ci < catCount; ci++)
                {
                    dynamic category = null;
                    string catName = $"Category_{ci}";

                    try
                    {
                        category = standard.get_Category(ci);
                        catName = (string)category.Name;
                    }
                    catch (Exception ex)
                    {
                        _log.Debug($"    Skipping category {ci}: {ex.Message}");
                        continue;
                    }

                    // Recurse into types / components
                    foreach (var v in EnumerateCategoryApi(stdName, catName, category))
                        yield return v;
                }
            }
        }

        private IEnumerable<ToolboxVariant> EnumerateCategoryApi(
            string stdName, string catName, dynamic category)
        {
            int typeCount = 0;
            try { typeCount = (int)category.TypesCount; }
            catch { }

            if (typeCount == 0) yield break;

            for (int ti = 0; ti < typeCount; ti++)
            {
                dynamic type = null;
                string typeName;

                try
                {
                    type = category.get_Type(ti);
                    typeName = (string)type.Name;
                }
                catch { continue; }

                int compCount;
                try { compCount = (int)type.ComponentsCount; }
                catch { continue; }

                for (int coi = 0; coi < compCount; coi++)
                {
                    dynamic comp = null;
                    string compName;
                    string partPath;

                    try
                    {
                        comp = type.get_Component(coi);
                        compName = (string)comp.Name;
                        partPath = (string)comp.FileName;
                    }
                    catch { continue; }

                int sizeCount = 0;
                try { sizeCount = (int)comp.SizesCount; }
                catch { }

                if (sizeCount == 0)
                {
                    // No sizes exposed — yield one variant with default config
                    yield return new ToolboxVariant
                    {
                        Standard = stdName,
                        Category = catName,
                        Family = $"{typeName} - {compName}",
                        PartFilePath = partPath,
                        ConfigName = "Default",
                    };
                    continue;
                }

                    for (int szi = 0; szi < sizeCount; szi++)
                    {
                        dynamic size;
                        try
                        {
                            size = comp.get_Size(szi);
                        }
                        catch { continue; }

                        string configName;
                        try { configName = (string)size.ConfigurationName; }
                        catch { configName = $"Size_{szi}"; }

                        var variant = new ToolboxVariant
                        {
                            Standard = stdName,
                            Category = catName,
                            Family = $"{typeName} - {compName}",
                            PartFilePath = partPath,
                            ConfigName = configName,
                        };

                        // Try to read dimensional properties
                        try
                        {
                            int propCount = (int)size.PropertiesCount;
                            for (int pi = 0; pi < propCount; pi++)
                            {
                                string pName = (string)size.get_PropertyName(pi);
                                string pVal = (string)size.get_PropertyValue(pi);
                                variant.Properties[pName] = pVal;
                            }
                        }
                        catch { /* properties not available */ }

                        yield return variant;
                    }
                }
            }
        }

        // =====================================================================
        //  Tier 2 — Direct SQLite read of SWBrowser.sldedb
        // =====================================================================

        private IEnumerable<ToolboxVariant> EnumerateViaDatabase()
        {
            string dbPath = FindDatabaseFile();

            if (dbPath == null)
            {
                _log.Warn("Toolbox database file not found — Tier 2 skipped.");
                yield break;
            }

            _log.Info($"Opening Toolbox database: {dbPath}");

            string connStr = $"Data Source={dbPath};Version=3;Read Only=True;";

            using (var conn = new SQLiteConnection(connStr))
            {
                conn.Open();

                // Discover available tables to handle schema variations
                var tables = GetTableNames(conn);
                _log.Debug($"Tables found: {string.Join(", ", tables)}");

                // ---- Strategy A: Joined query across standard Toolbox schema ----
                if (tables.Contains("STANDARDS") && tables.Contains("COMPONENTS"))
                {
                    foreach (var v in QueryStandardSchema(conn))
                        yield return v;
                }
                // ---- Strategy B: Scan every table that looks like component data ----
                else
                {
                    _log.Warn("Non-standard Toolbox DB schema — using table-scan fallback.");
                    foreach (var v in QueryFallbackSchema(conn))
                        yield return v;
                }
            }
        }

        private IEnumerable<ToolboxVariant> QueryStandardSchema(SQLiteConnection conn)
        {
            // The standard Toolbox DB schema (SW 2020+) typically has:
            //   STANDARDS(Id, Name, ...)
            //   CATEGORIES(Id, StandardId, Name, ...)
            //   TYPES(Id, CategoryId, Name, ...)
            //   COMPONENTS(Id, TypeId, Name, FileName, ...)
            //   SIZES(Id, ComponentId, ConfigurationName, ...)
            //   SIZE_PROPERTIES(SizeId, PropertyName, PropertyValue)

            string sql = @"
                SELECT
                    s.Name     AS StandardName,
                    cat.Name   AS CategoryName,
                    t.Name     AS TypeName,
                    c.Name     AS ComponentName,
                    c.FileName AS PartFilePath,
                    sz.ConfigurationName,
                    sz.Id      AS SizeId
                FROM STANDARDS s
                JOIN CATEGORIES cat ON cat.StandardId = s.Id
                JOIN TYPES t        ON t.CategoryId   = cat.Id
                JOIN COMPONENTS c   ON c.TypeId        = t.Id
                JOIN SIZES sz       ON sz.ComponentId  = c.Id
                ORDER BY s.Name, cat.Name, t.Name, c.Name, sz.ConfigurationName
            ";

            bool hasSizeProps = GetTableNames(conn).Contains("SIZE_PROPERTIES");

            using (var cmd = new SQLiteCommand(sql, conn))
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    var variant = new ToolboxVariant
                    {
                        Standard = reader["StandardName"]?.ToString() ?? "Unknown",
                        Category = reader["CategoryName"]?.ToString() ?? "Unknown",
                        Family = $"{reader["TypeName"]} - {reader["ComponentName"]}",
                        PartFilePath = reader["PartFilePath"]?.ToString() ?? "",
                        ConfigName = reader["ConfigurationName"]?.ToString() ?? "Default",
                    };

                    // Optionally read properties
                    if (hasSizeProps)
                    {
                        long sizeId = (long)reader["SizeId"];
                        ReadSizeProperties(conn, sizeId, variant);
                    }

                    yield return variant;
                }
            }
        }

        private void ReadSizeProperties(SQLiteConnection conn, long sizeId, ToolboxVariant variant)
        {
            string sql = "SELECT PropertyName, PropertyValue FROM SIZE_PROPERTIES WHERE SizeId = @sid";
            using (var cmd = new SQLiteCommand(sql, conn))
            {
                cmd.Parameters.AddWithValue("@sid", sizeId);
                using (var reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        string pn = reader["PropertyName"]?.ToString();
                        string pv = reader["PropertyValue"]?.ToString();
                        if (!string.IsNullOrEmpty(pn))
                            variant.Properties[pn] = pv ?? "";
                    }
                }
            }
        }

        private IEnumerable<ToolboxVariant> QueryFallbackSchema(SQLiteConnection conn)
        {
            // The SolidWorks Toolbox DB uses a naming convention:
            //   *_Categories  → Name, TypeID (points to a TYPE table)
            //   *_TYPE_*      → Name, Filename (relative .sldprt path), ConfigurationTable, DataTable
            //   *_CFG_*       → configuration grid metadata
            //   *_DATA_*      → actual size data rows
            // Standard prefix: AI_ = ANSI Inch, AM_ = ANSI Metric, ISO_, DIN_, JIS_, BSI_, GB_, KS_, AS_, etc.

            var allTables = GetTableNames(conn);

            // Find all *_TYPE_* tables that have a Filename column
            var typeTables = new List<string>();
            foreach (string table in allTables)
            {
                // Match tables like AI_TYPE_BS, ISO_TYPE_NUTS, as_type_bs, etc.
                if (table.IndexOf("TYPE", StringComparison.OrdinalIgnoreCase) < 0) continue;
                if (table.IndexOf("_CFG_", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                if (table.IndexOf("_DATA_", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                if (table.Equals("as_types", StringComparison.OrdinalIgnoreCase)) continue;

                var cols = GetColumnNames(conn, table);
                if (cols.Any(c => c.Equals("Filename", StringComparison.OrdinalIgnoreCase)))
                    typeTables.Add(table);
            }

            _log.Info($"Found {typeTables.Count} TYPE tables with Filename column.");

            // Determine the Toolbox Browser folder (where .sldprt files live)
            string browserFolder = Path.Combine(_toolboxRoot, "browser");
            if (!Directory.Exists(browserFolder))
                browserFolder = _toolboxRoot; // fall back to root

            foreach (string typeTable in typeTables)
            {
                // Extract standard prefix from table name (e.g. "AI_TYPE_BS" → "Ansi Inch")
                string standard = ExtractStandardFromTableName(typeTable);
                // Extract category (e.g. "AI_TYPE_BS" → "Bolts and Screws")
                string categoryHint = ExtractCategoryFromTableName(typeTable);

                string sql = $"SELECT [Name], [Filename], [Title], [ConfigurationTable], [DataTable] FROM [{typeTable}] WHERE [enabled] = 1";
                
                List<(string name, string filename, string title, string configTable, string dataTable)> rows;
                try
                {
                    rows = new List<(string, string, string, string, string)>();
                    using (var cmd = new SQLiteCommand(sql, conn))
                    using (var reader = cmd.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            rows.Add((
                                reader["Name"]?.ToString() ?? "",
                                reader["Filename"]?.ToString() ?? "",
                                reader["Title"]?.ToString() ?? "",
                                reader["ConfigurationTable"]?.ToString() ?? "",
                                reader["DataTable"]?.ToString() ?? ""
                            ));
                        }
                    }
                }
                catch (Exception ex)
                {
                    _log.Debug($"Error reading {typeTable}: {ex.Message}");
                    continue;
                }

                foreach (var row in rows)
                {
                    if (string.IsNullOrEmpty(row.filename)) continue;

                    // Resolve the full file path
                    string fullPath = ResolveToolboxPartPath(row.filename, browserFolder);

                    string familyName = !string.IsNullOrEmpty(row.title) ? row.title : row.name;

                    // Try to get configuration names from the DataTable
                    var configNames = GetConfigNamesFromDataTable(conn, row.dataTable, allTables);

                    if (configNames.Count == 0)
                    {
                        // Yield a single variant with Default config
                        yield return new ToolboxVariant
                        {
                            Standard = standard,
                            Category = categoryHint,
                            Family = familyName,
                            PartFilePath = fullPath,
                            ConfigName = "Default",
                        };
                    }
                    else
                    {
                        foreach (string cfg in configNames)
                        {
                            yield return new ToolboxVariant
                            {
                                Standard = standard,
                                Category = categoryHint,
                                Family = familyName,
                                PartFilePath = fullPath,
                                ConfigName = cfg,
                            };
                        }
                    }
                }
            }
        }

        private string ResolveToolboxPartPath(string relativePath, string browserFolder)
        {
            // The Filename in the DB is e.g. "Ansi Inch\Bearings\Instrument Ball Bearing_AI.SLDPRT"
            // but the actual file may be in a deeper subdirectory like:
            //   browser\Ansi Inch\bearings\ball bearings\instrument ball bearing_ai.sldprt

            // Try direct path first
            string path = Path.Combine(browserFolder, relativePath);
            if (File.Exists(path)) return path;

            path = Path.Combine(_toolboxRoot, relativePath);
            if (File.Exists(path)) return path;

            // Search recursively by filename in the standard's folder
            string fileName = Path.GetFileName(relativePath);
            if (!string.IsNullOrEmpty(fileName))
            {
                // Get the top-level folder from the relative path (e.g. "Ansi Inch")
                string firstDir = relativePath.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                string searchRoot = browserFolder;
                if (!string.IsNullOrEmpty(firstDir))
                {
                    string stdDir = Path.Combine(browserFolder, firstDir);
                    if (Directory.Exists(stdDir))
                        searchRoot = stdDir;
                }

                try
                {
                    var found = Directory.GetFiles(searchRoot, fileName, SearchOption.AllDirectories);
                    if (found.Length > 0) return found[0];
                }
                catch { }
            }

            // Return best-guess path even if not found
            return Path.Combine(browserFolder, relativePath);
        }

        private List<string> GetConfigNamesFromDataTable(SQLiteConnection conn, string dataTableRef, HashSet<string> allTables)
        {
            var configs = new List<string>();
            if (string.IsNullOrEmpty(dataTableRef)) return configs;

            // DataTable reference may start with "+" prefix
            string tableName = dataTableRef.TrimStart('+');
            
            // Find matching table (it may have a prefix like AI_DATA_...)
            string matchedTable = null;
            foreach (var t in allTables)
            {
                if (t.EndsWith(tableName, StringComparison.OrdinalIgnoreCase) ||
                    t.Equals(tableName, StringComparison.OrdinalIgnoreCase))
                {
                    matchedTable = t;
                    break;
                }
            }

            if (matchedTable == null) return configs;

            // Data tables typically have SIZE or DIAMETER columns that define configs
            // We don't try to enumerate all size combinations here — just yield "Default"
            // as the actual config generation happens at SolidWorks runtime
            return configs;
        }

        // Map table prefixes to standard names
        private static readonly Dictionary<string, string> StandardPrefixMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "AI", "Ansi Inch" }, { "AM", "Ansi Metric" }, { "ISO", "ISO" }, { "DIN", "DIN" },
            { "JIS", "JIS" }, { "BSI", "BSI" }, { "GB", "GB" }, { "KS", "KS" },
            { "AS", "AS" }, { "IS", "IS" }, { "MIL", "MIL" }, { "CISC", "CISC" },
            { "DME", "DME" }, { "HASCOM", "Hasco Metric" }, { "HCOILIN", "Helicoil Inch" },
            { "HCOILMM", "Helicoil Metric" }, { "PCS", "PCS" }, { "PROGRESSIVE", "Progressive" },
            { "SUPERIOR", "Superior" }, { "PMI", "PEM Inch" }, { "PMM", "PEM Metric" },
            { "SKF", "SKF" }, { "TFI", "Timken Inch" }, { "TFM", "Timken Metric" },
            { "UNI", "UNI" }, { "WTI", "Waldes Truarc Inch" },
        };

        private string ExtractStandardFromTableName(string tableName)
        {
            // e.g. "AI_TYPE_BS" → prefix = "AI" → "Ansi Inch"
            int idx = tableName.IndexOf("_TYPE", StringComparison.OrdinalIgnoreCase);
            if (idx <= 0) idx = tableName.IndexOf("_type", StringComparison.OrdinalIgnoreCase);
            if (idx <= 0) return "Unknown";

            string prefix = tableName.Substring(0, idx);
            return StandardPrefixMap.TryGetValue(prefix, out string name) ? name : prefix;
        }

        private string ExtractCategoryFromTableName(string tableName)
        {
            // e.g. "AI_TYPE_BS" → "BS" → "Bolts and Screws"
            int idx = tableName.LastIndexOf('_');
            if (idx < 0 || idx >= tableName.Length - 1) return tableName;
            string suffix = tableName.Substring(idx + 1);
            
            switch (suffix.ToUpperInvariant())
            {
                case "BS": return "Bolts and Screws";
                case "NUTS": return "Nuts";
                case "WASHERS": return "Washers";
                case "PINS": return "Pins";
                case "BEARINGS": return "Bearings";
                case "KEYS": return "Keys";
                case "ORINGS": return "O-Rings";
                case "RR": return "Retaining Rings";
                case "JB": return "Jig Bushings";
                case "PT": return "Power Transmission";
                case "STRUCTURAL": return "Structural Members";
                case "HOLES": return "Holes";
                case "RIVETS": return "Rivets";
                case "SEALS": return "Seals";
                default: return suffix;
            }
        }

        // =====================================================================
        //  Helpers
        // =====================================================================

        private string FindDatabaseFile()
        {
            foreach (var rel in DbRelativePaths)
            {
                string path = Path.Combine(_toolboxRoot, rel);
                if (File.Exists(path))
                    return path;
            }

            // Recursive search as ultimate fallback
            _log.Debug("Searching recursively for SWBrowser.sldedb...");
            try
            {
                var files = Directory.GetFiles(_toolboxRoot, "SWBrowser.sldedb",
                    SearchOption.AllDirectories);
                if (files.Length > 0)
                    return files[0];

                files = Directory.GetFiles(_toolboxRoot, "SWBrowser.mdb",
                    SearchOption.AllDirectories);
                if (files.Length > 0)
                    return files[0];
            }
            catch (Exception ex)
            {
                _log.Warn($"Error searching for database: {ex.Message}");
            }

            return null;
        }

        private HashSet<string> GetTableNames(SQLiteConnection conn)
        {
            var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var cmd = new SQLiteCommand(
                "SELECT name FROM sqlite_master WHERE type='table'", conn))
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                    tables.Add(reader.GetString(0));
            }
            return tables;
        }

        private List<string> GetColumnNames(SQLiteConnection conn, string tableName)
        {
            var cols = new List<string>();
            using (var cmd = new SQLiteCommand($"PRAGMA table_info([{tableName}])", conn))
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                    cols.Add(reader["name"].ToString());
            }
            return cols;
        }
    }
}
