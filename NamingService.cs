// ============================================================================
// NamingService.cs — Deterministic, unique file naming for exported Toolbox parts
// ============================================================================

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace ToolboxExporter
{
    /// <summary>
    /// Generates deterministic, filesystem-safe output paths for exported Toolbox variants.
    /// Mirrors the Toolbox hierarchy in the output folder structure.
    /// </summary>
    public class NamingService
    {
        private readonly string _outputRoot;
        private readonly HashSet<string> _usedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Logger _log;

        // Characters illegal in Windows file names
        private static readonly Regex InvalidChars = new Regex(
            $"[{Regex.Escape(new string(Path.GetInvalidFileNameChars()))}]",
            RegexOptions.Compiled);

        /// <summary>
        /// Creates a new NamingService.
        /// </summary>
        /// <param name="outputRoot">Root directory for exported parts (e.g. C:\SOLIDWORKS Data\Custom Lib).</param>
        /// <param name="log">Logger instance.</param>
        public NamingService(string outputRoot, Logger log)
        {
            _outputRoot = outputRoot ?? throw new ArgumentNullException(nameof(outputRoot));
            _log = log ?? throw new ArgumentNullException(nameof(log));
        }

        /// <summary>
        /// Builds the full output path for a given variant.
        /// Pattern: {OutputRoot}\{Standard}\{Category}\{Standard}_{Family}_{SizeKey}.sldprt
        /// </summary>
        public string GetOutputPath(ToolboxVariant variant)
        {
            // Build directory: OutputRoot / Standard / Category
            string safeStandard = Sanitize(variant.Standard);
            string safeCategory = Sanitize(variant.Category);
            string dir = Path.Combine(_outputRoot, safeStandard, safeCategory);

            // Build file name: Standard_Family_SizeKey.sldprt
            string safeFamily = Sanitize(variant.Family);
            string sizeKey = BuildSizeKey(variant);
            string baseName = $"{safeStandard}_{safeFamily}_{sizeKey}";

            string fullPath = Path.Combine(dir, baseName + ".sldprt");

            // Handle collisions
            fullPath = ResolveCollision(fullPath);

            _usedPaths.Add(fullPath.ToUpperInvariant());

            return fullPath;
        }

        /// <summary>
        /// Checks whether the output file already exists on disk (for skip/resume logic).
        /// </summary>
        public bool OutputExists(ToolboxVariant variant)
        {
            // Peek at the path without reserving it
            string safeStandard = Sanitize(variant.Standard);
            string safeCategory = Sanitize(variant.Category);
            string safeFamily = Sanitize(variant.Family);
            string sizeKey = BuildSizeKey(variant);

            string dir = Path.Combine(_outputRoot, safeStandard, safeCategory);
            string baseName = $"{safeStandard}_{safeFamily}_{sizeKey}.sldprt";
            string fullPath = Path.Combine(dir, baseName);

            return File.Exists(fullPath);
        }

        /// <summary>
        /// Ensures the directory for the given path exists.
        /// </summary>
        public void EnsureDirectory(string filePath)
        {
            string dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
                _log.Debug($"Created directory: {dir}");
            }
        }

        // ---- internals ----

        private string BuildSizeKey(ToolboxVariant variant)
        {
            if (!string.IsNullOrEmpty(variant.ConfigName))
                return Sanitize(variant.ConfigName);

            // Fallback: concatenate sorted properties
            if (variant.Properties != null && variant.Properties.Count > 0)
            {
                var parts = variant.Properties
                    .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(kv => $"{kv.Value}");
                return Sanitize(string.Join("_", parts));
            }

            return "default";
        }

        private string Sanitize(string input)
        {
            if (string.IsNullOrWhiteSpace(input))
                return "_";

            string result = input.Trim();
            result = result.Replace(' ', '_');
            result = result.Replace('/', '-');
            result = result.Replace('\\', '-');
            result = InvalidChars.Replace(result, "");

            // Collapse runs of underscores
            result = Regex.Replace(result, "_{2,}", "_");

            // Truncate to a reasonable length
            if (result.Length > 120)
                result = result.Substring(0, 120);

            return result;
        }

        private string ResolveCollision(string path)
        {
            if (!_usedPaths.Contains(path.ToUpperInvariant()) && !File.Exists(path))
                return path;

            string dir = Path.GetDirectoryName(path);
            string name = Path.GetFileNameWithoutExtension(path);
            string ext = Path.GetExtension(path);

            for (int i = 2; i < 10000; i++)
            {
                string candidate = Path.Combine(dir, $"{name}_v{i}{ext}");
                if (!_usedPaths.Contains(candidate.ToUpperInvariant()) && !File.Exists(candidate))
                    return candidate;
            }

            throw new InvalidOperationException($"Cannot resolve collision for: {path}");
        }
    }
}
