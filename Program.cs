// ============================================================================
// Program.cs — CLI entry point for ToolboxExporter
// ============================================================================

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace ToolboxExporter
{
    class Program
    {
        // Defaults
        private const string DefaultToolboxRoot = @"C:\SOLIDWORKS Data";
        private const string DefaultOutputDir = @"C:\SOLIDWORKS Data\Custom Lib";

        static int Main(string[] args)
        {
            var opts = ParseArgs(args);

            string toolboxRoot = opts.GetValueOrDefault("toolbox-root", DefaultToolboxRoot);
            string outputDir = opts.GetValueOrDefault("output-dir", DefaultOutputDir);
            string logDir = opts.GetValueOrDefault("log-dir",
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Logs"));
            string filterStandard = opts.GetValueOrDefault("standard", null);
            string filterFamily = opts.GetValueOrDefault("family", null);
            int maxVariants = int.TryParse(opts.GetValueOrDefault("max", "0"), out int m) ? m : 0;
            bool dryRun = opts.ContainsKey("dry-run");
            bool dbOnly = opts.ContainsKey("db-only");

            using (var log = new Logger(logDir))
            {
                log.Info("╔══════════════════════════════════════════════════╗");
                log.Info("║       SolidWorks Toolbox Parts Exporter          ║");
                log.Info("╚══════════════════════════════════════════════════╝");
                log.Info($"Toolbox root : {toolboxRoot}");
                log.Info($"Output dir   : {outputDir}");
                log.Info($"Filter std   : {filterStandard ?? "(all)"}");
                log.Info($"Filter family: {filterFamily ?? "(all)"}");
                log.Info($"Max variants : {(maxVariants > 0 ? maxVariants.ToString() : "unlimited")}");
                log.Info($"Dry run      : {dryRun}");
                log.Info($"DB-only enum : {dbOnly}");

                if (!Directory.Exists(toolboxRoot))
                {
                    log.Error($"Toolbox root directory not found: {toolboxRoot}");
                    return 1;
                }

                SolidWorksSession session = null;
                ToolboxAssemblyWorkflow workflow = null;

                try
                {
                    // ── Connect to SolidWorks ──
                    if (!dryRun)
                    {
                        session = new SolidWorksSession(log);
                        session.Attach();
                    }

                    // ── Enumerate variants ──
                    var db = new ToolboxDatabase(toolboxRoot,
                        session ?? CreateDummySession(log), log);

                    IEnumerable<ToolboxVariant> variants = dbOnly
                        ? db.EnumerateDatabaseOnly()
                        : db.EnumerateAll();

                    // Apply filters
                    if (!string.IsNullOrEmpty(filterStandard))
                        variants = variants.Where(v =>
                            v.Standard.IndexOf(filterStandard,
                                StringComparison.OrdinalIgnoreCase) >= 0);

                    if (!string.IsNullOrEmpty(filterFamily))
                        variants = variants.Where(v =>
                            v.Family.IndexOf(filterFamily,
                                StringComparison.OrdinalIgnoreCase) >= 0);

                    // Materialise with optional limit
                    var variantList = maxVariants > 0
                        ? variants.Take(maxVariants).ToList()
                        : variants.ToList();

                    log.Info($"Variants to process: {variantList.Count}");

                    if (dryRun)
                    {
                        DoDryRun(variantList, log);
                        return 0;
                    }

                    // ── Initialise workflow ──
                    var naming = new NamingService(outputDir, log);
                    var processor = new CopiedPartProcessor(session, naming, log);
                    workflow = new ToolboxAssemblyWorkflow(session, outputDir, log);
                    workflow.Initialise();

                    // Checkpoint file for resume support
                    string checkpointPath = Path.Combine(logDir, "checkpoint.txt");
                    var completed = LoadCheckpoint(checkpointPath);

                    int total = variantList.Count;
                    int succeeded = 0, failed = 0, skipped = 0;
                    var sw = Stopwatch.StartNew();

                    // ── Main loop ──
                    for (int i = 0; i < total; i++)
                    {
                        var variant = variantList[i];

                        // Progress
                        if (i % 50 == 0 || i == total - 1)
                            log.Info($"Progress: {i + 1}/{total} " +
                                     $"({(double)(i + 1) / total:P0}) — " +
                                     $"elapsed {sw.Elapsed:hh\\:mm\\:ss}");

                        // Skip if already done (resume)
                        if (completed.Contains(variant.CompositeKey))
                        {
                            skipped++;
                            continue;
                        }

                        // Skip if output already exists
                        if (naming.OutputExists(variant))
                        {
                            skipped++;
                            SaveCheckpoint(checkpointPath, variant.CompositeKey);
                            continue;
                        }

                        try
                        {
                            // Insert into temp assembly → get copied-part path
                            string copiedPath = workflow.InsertAndCapture(variant);

                            if (string.IsNullOrEmpty(copiedPath))
                            {
                                failed++;
                                log.Error($"No output for: {variant}");
                                continue;
                            }

                            // Post-process: cosmetic threads + appearance + save
                            string finalPath = processor.Process(copiedPath, variant);

                            if (finalPath != null)
                            {
                                succeeded++;
                                SaveCheckpoint(checkpointPath, variant.CompositeKey);
                            }
                            else
                            {
                                failed++;
                            }
                        }
                        catch (Exception ex)
                        {
                            failed++;
                            log.Error($"Exception for {variant}", ex);
                        }
                    }

                    sw.Stop();
                    log.WriteSummary(total, succeeded, failed, skipped);
                    log.Info($"Total elapsed: {sw.Elapsed:hh\\:mm\\:ss}");

                    return failed > 0 ? 2 : 0;
                }
                catch (Exception ex)
                {
                    log.Error("Fatal error", ex);
                    return 99;
                }
                finally
                {
                    workflow?.Dispose();
                    session?.Dispose();
                }
            }
        }

        // ── Dry-run: just list variants ──

        private static void DoDryRun(List<ToolboxVariant> variants, Logger log)
        {
            log.Info("=== DRY RUN — listing enumerated variants ===");
            int i = 0;
            foreach (var v in variants)
            {
                log.Info($"  [{++i}] {v}");
                if (v.Properties.Count > 0)
                {
                    foreach (var kv in v.Properties)
                        log.Info($"        {kv.Key} = {kv.Value}");
                }
            }
            log.Info($"Total: {variants.Count} variants.");
        }

        // ── Checkpoint for resume ──

        private static HashSet<string> LoadCheckpoint(string path)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!File.Exists(path)) return set;
            foreach (var line in File.ReadLines(path))
                if (!string.IsNullOrWhiteSpace(line))
                    set.Add(line.Trim());
            return set;
        }

        private static void SaveCheckpoint(string path, string key)
        {
            File.AppendAllText(path, key + Environment.NewLine);
        }

        // ── Dummy session for dry-run / db-only enumeration ──

        private static SolidWorksSession CreateDummySession(Logger log)
        {
            // Return a session object that won't actually attach.
            // The ToolboxDatabase Tier-1 (API) enumeration will simply
            // skip when no SolidWorks is connected.
            return new SolidWorksSession(log);
        }

        // ── Argument parser ──

        private static Dictionary<string, string> ParseArgs(string[] args)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                if (!arg.StartsWith("--")) continue;

                string key = arg.Substring(2);

                // Boolean flags (no value)
                if (i + 1 >= args.Length || args[i + 1].StartsWith("--"))
                {
                    dict[key] = "true";
                }
                else
                {
                    dict[key] = args[++i];
                }
            }
            return dict;
        }
    }
}
