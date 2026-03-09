# SolidWorks 2026 Toolbox Parts Exporter

Enumerates **every** Toolbox variant across all installed standards (ANSI, ISO, DIN, JIS, etc.) and exports each as a standalone `.sldprt` file with cosmetic threads and a steel appearance applied.

---

## Prerequisites

| Requirement | Details |
|---|---|
| **SolidWorks 2026** | Must be installed on the machine that builds & runs this tool |
| **Visual Studio 2022+** | .NET Framework 4.8 targeting pack |
| **SolidWorks Interop DLLs** | Copy from `C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS\api\redist\` into the `lib\` folder, or add as COM references in VS |
| **Toolbox add-in enabled** | In SolidWorks → Tools → Add-Ins → ensure "SOLIDWORKS Toolbox" and "SOLIDWORKS Toolbox Browser" are checked |

## Setup

```bash
# 1. Clone / copy this folder to your Windows machine
# 2. Open ToolboxExporter.csproj in Visual Studio
# 3. Copy interop DLLs into lib\ (or add COM references):
#      SolidWorks.Interop.sldworks.dll
#      SolidWorks.Interop.swconst.dll
#      SolidWorks.Interop.swdocumentmgr.dll
# 4. Restore NuGet packages (System.Data.SQLite.Core)
# 5. Build in x64 / Release
```

## Usage

```
ToolboxExporter.exe [options]

Options:
  --toolbox-root <path>   Toolbox data root (default: C:\SOLIDWORKS Data)
  --output-dir   <path>   Where to save parts (default: C:\SOLIDWORKS Data\Custom Lib)
  --log-dir      <path>   Log file directory (default: .\Logs)
  --standard     <name>   Filter to one standard (e.g. "ANSI Inch")
  --family       <name>   Filter to one family (e.g. "Hex Bolt")
  --max          <n>      Process at most n variants (for testing)
  --dry-run               Enumerate only — no SolidWorks interaction
  --db-only               Use only SQLite DB enumeration (skip Toolbox API)
```

### Examples

```bash
# Full export (all standards, all sizes) — will take hours
ToolboxExporter.exe

# Dry-run: list all discovered variants
ToolboxExporter.exe --dry-run

# Export only 5 ANSI hex bolts (quick test)
ToolboxExporter.exe --standard "ANSI Inch" --family "Hex Bolt" --max 5

# Enumerate from database only (faster, no SolidWorks needed for enumeration)
ToolboxExporter.exe --dry-run --db-only
```

## Output Structure

```
C:\SOLIDWORKS Data\Custom Lib\
  ANSI_Inch\
    Bolts_and_Screws\
      ANSI_Inch_Hex_Bolt_0.250-20_x_1.000.sldprt
      ANSI_Inch_Hex_Bolt_0.250-20_x_1.500.sldprt
      ...
    Nuts\
      ANSI_Inch_Hex_Nut_0.250-20.sldprt
      ...
  ISO\
    ...
```

## Resume Support

The tool writes a `checkpoint.txt` in the log directory. If the process is interrupted, simply re-run—already-exported variants are skipped automatically.

## Architecture

| File | Purpose |
|---|---|
| `Program.cs` | CLI entry point, orchestration loop |
| `SolidWorksSession.cs` | COM attach/detach, headless configuration |
| `ToolboxDatabase.cs` | Two-tier variant enumeration (API + SQLite) |
| `ToolboxVariant.cs` | Data model for a single variant |
| `ToolboxAssemblyWorkflow.cs` | Temp assembly insert → copied-part detection |
| `CopiedPartProcessor.cs` | Cosmetic threads, appearance, save |
| `NamingService.cs` | Deterministic file naming & directory structure |
| `Logger.cs` | Console + file logging with summary |

## Known Limitations

- **Toolbox DB schema varies by SW version** — the SQLite fallback queries may need adjustment for non-standard schemas
- **Enumeration completeness** — no method guarantees 100% of all Toolbox variants; some are generated dynamically
- **Full export is slow** — ~2-5 seconds per variant; tens of thousands exist across all standards
- **Cosmetic thread insertion is heuristic** — only cylindrical faces with 2–200mm diameter are processed
- **Must run on a machine with SolidWorks 2026** — COM interop is required
