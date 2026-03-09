// ============================================================================
// ToolboxVariant.cs — Data model representing a single Toolbox part variant
// ============================================================================

using System.Collections.Generic;

namespace ToolboxExporter
{
    /// <summary>
    /// Represents one specific size/configuration variant of a Toolbox component.
    /// </summary>
    public class ToolboxVariant
    {
        /// <summary>Toolbox standard name (e.g. "ANSI Inch", "ISO", "DIN").</summary>
        public string Standard { get; set; }

        /// <summary>Category within the standard (e.g. "Bolts and Screws", "Nuts").</summary>
        public string Category { get; set; }

        /// <summary>Part family / type (e.g. "Hex Bolt", "Socket Head Cap Screw").</summary>
        public string Family { get; set; }

        /// <summary>Full path to the Toolbox master part file on disk.</summary>
        public string PartFilePath { get; set; }

        /// <summary>Configuration name in the master part (e.g. "1/4-20 x 1").</summary>
        public string ConfigName { get; set; }

        /// <summary>
        /// Additional dimensional properties (diameter, thread pitch, length, etc.)
        /// keyed by property name.
        /// </summary>
        public Dictionary<string, string> Properties { get; set; }
            = new Dictionary<string, string>();

        /// <summary>
        /// Unique composite key for deduplication.
        /// </summary>
        public string CompositeKey =>
            $"{Standard}|{Category}|{Family}|{ConfigName}".ToUpperInvariant();

        public override string ToString() =>
            $"[{Standard}] {Category} / {Family} — {ConfigName}";
    }
}
