// ============================================================================
// ToolboxAssemblyWorkflow.cs — Insert Toolbox components into a temp assembly
//                               to trigger "copied part" creation
// ============================================================================

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace ToolboxExporter
{
    /// <summary>
    /// Creates a temporary assembly, inserts each Toolbox variant into it
    /// (triggering SolidWorks' copied-part generation), detects the new file,
    /// then removes the component for the next iteration.
    /// </summary>
    public class ToolboxAssemblyWorkflow : IDisposable
    {
        private readonly SolidWorksSession _session;
        private readonly Logger _log;
        private readonly string _copiedPartsFolder;
        private readonly string _tempDir;

        private ModelDoc2 _tempAsmDoc;
        private AssemblyDoc _tempAsm;
        private string _tempAsmPath;
        private bool _disposed;

        /// <summary>
        /// Creates the workflow manager.
        /// </summary>
        /// <param name="session">Active SolidWorks session.</param>
        /// <param name="copiedPartsFolder">
        /// Folder where SolidWorks writes copied Toolbox parts
        /// (default: C:\SOLIDWORKS Data\Custom Lib).
        /// </param>
        /// <param name="log">Logger.</param>
        public ToolboxAssemblyWorkflow(
            SolidWorksSession session,
            string copiedPartsFolder,
            Logger log)
        {
            _session = session ?? throw new ArgumentNullException(nameof(session));
            _copiedPartsFolder = copiedPartsFolder ?? throw new ArgumentNullException(nameof(copiedPartsFolder));
            _log = log ?? throw new ArgumentNullException(nameof(log));

            _tempDir = Path.Combine(Path.GetTempPath(), "ToolboxExporter_Temp");
            if (!Directory.Exists(_tempDir))
                Directory.CreateDirectory(_tempDir);
        }

        // =====================================================================
        //  Initialise — create the temp assembly once, reuse across variants
        // =====================================================================

        /// <summary>
        /// Creates (or reopens) a temporary assembly document.
        /// Call once before processing variants.
        /// </summary>
        public void Initialise()
        {
            if (_tempAsmDoc != null) return;

            string template = _session.GetDefaultAssemblyTemplate();
            _log.Info($"Creating temp assembly from template: {template}");

            int errors = 0, warnings = 0;

            _tempAsmDoc = (ModelDoc2)_session.NewDocument(
                template,
                (int)swDwgPaperSizes_e.swDwgPapersUserDefined,
                0, 0);

            if (_tempAsmDoc == null)
                throw new InvalidOperationException(
                    $"Failed to create temp assembly. Template: {template}");

            _tempAsm = (AssemblyDoc)_tempAsmDoc;
            _tempAsmPath = Path.Combine(_tempDir, "_TempToolboxAsm.sldasm");

            bool saved = _tempAsmDoc.Extension.SaveAs3(
                _tempAsmPath,
                (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                (int)swSaveAsOptions_e.swSaveAsOptions_Silent,
                null, null,
                ref errors, ref warnings);

            if (!saved)
                _log.Warn($"Temp assembly save returned errors={errors}, warnings={warnings}");

            _log.Info($"Temp assembly ready: {_tempAsmPath}");
        }

        // =====================================================================
        //  InsertAndCapture — core per-variant method
        // =====================================================================

        /// <summary>
        /// Inserts a Toolbox variant into the temp assembly, waits for the
        /// copied part to appear in the output folder, and returns the path
        /// to the newly created file.
        /// </summary>
        /// <param name="variant">The variant to insert.</param>
        /// <returns>
        /// Full path to the copied .sldprt file, or null if detection failed.
        /// </returns>
        public string InsertAndCapture(ToolboxVariant variant)
        {
            if (_tempAsmDoc == null)
                throw new InvalidOperationException("Call Initialise() first.");

            _log.Info($"Inserting: {variant}");

            // 1. Snapshot existing files in the copied-parts folder
            var preExisting = SnapshotFolder(_copiedPartsFolder);

            // 2. Insert the Toolbox component
            string compPath = InsertComponent(variant);

            if (string.IsNullOrEmpty(compPath))
            {
                _log.Warn($"InsertComponent returned null for {variant} — trying config-switch approach.");

                // Fallback: open the part directly and activate the configuration
                compPath = TryDirectConfigSwitch(variant);

                if (string.IsNullOrEmpty(compPath))
                {
                    _log.Error($"Could not insert or create part for: {variant}");
                    return null;
                }

                return compPath;
            }

            // 3. Force rebuild to trigger any Toolbox copy logic
            _tempAsmDoc.ForceRebuild3(false);

            // 4. Detect newly created file
            string newFile = DetectNewFile(preExisting, timeout: TimeSpan.FromSeconds(10));

            // 5. Remove the component from the assembly for the next iteration
            RemoveAllComponents();

            if (newFile != null)
            {
                _log.Info($"Detected copied part: {newFile}");
            }
            else
            {
                // The part might already exist or SolidWorks reused an existing config.
                // In that case, the component's referenced file *is* the output.
                _log.Warn($"No new file detected for {variant}. " +
                          "Using the component reference path as output.");
                newFile = compPath;
            }

            return newFile;
        }

        // =====================================================================
        //  Insert a component into the temp assembly
        // =====================================================================

        private string InsertComponent(ToolboxVariant variant)
        {
            if (string.IsNullOrEmpty(variant.PartFilePath) ||
                !File.Exists(variant.PartFilePath))
            {
                _log.Warn($"Part file does not exist: {variant.PartFilePath}");
                return null;
            }

            int errors = 0, warnings = 0;

            // AddComponent5 parameters:
            //   filePath, configName, x, y, z
            Component2 comp = _tempAsm.AddComponent5(
                variant.PartFilePath,
                (int)swAddComponentConfigOptions_e.swAddComponentConfigOptions_CurrentSelectedConfig,
                "",           // Use default config initially
                false,        // Don't use virtual component
                "",           // No name override
                0, 0, 0);     // Origin

            if (comp == null)
            {
                _log.Warn($"AddComponent5 returned null for {variant.PartFilePath}");
                return null;
            }

            // Now switch to the target configuration
            if (!string.IsNullOrEmpty(variant.ConfigName) &&
                variant.ConfigName != "Default")
            {
                comp.ReferencedConfiguration = variant.ConfigName;
                bool switched = string.Equals(comp.ReferencedConfiguration, variant.ConfigName, StringComparison.OrdinalIgnoreCase);
                if (!switched)
                {
                    _log.Warn($"Could not switch to config '{variant.ConfigName}' " +
                              $"on component '{comp.Name2}'");
                }
                else
                {
                    _log.Debug($"Switched component to config: {variant.ConfigName}");
                }
            }

            // Force a rebuild so that Toolbox processes the config change
            _tempAsmDoc.ForceRebuild3(false);

            // Return the path that the component actually references
            string refPath = comp.GetPathName();
            return string.IsNullOrEmpty(refPath) ? variant.PartFilePath : refPath;
        }

        // =====================================================================
        //  Fallback: Open part directly and activate configuration
        // =====================================================================

        /// <summary>
        /// Fallback approach: instead of inserting into an assembly, open the
        /// Toolbox master part directly, activate the configuration, and save
        /// a copy. Some Toolbox parts work better with this method.
        /// </summary>
        private string TryDirectConfigSwitch(ToolboxVariant variant)
        {
            if (string.IsNullOrEmpty(variant.PartFilePath) ||
                !File.Exists(variant.PartFilePath))
                return null;

            _log.Info($"Trying direct config-switch for: {variant}");

            int errors = 0, warnings = 0;

            ModelDoc2 partDoc = (ModelDoc2)_session.OpenDoc6(
                variant.PartFilePath,
                (int)swDocumentTypes_e.swDocPART,
                (int)swOpenDocOptions_e.swOpenDocOptions_Silent |
                (int)swOpenDocOptions_e.swOpenDocOptions_ReadOnly,
                variant.ConfigName ?? "",
                ref errors, ref warnings);

            if (partDoc == null)
            {
                _log.Warn($"OpenDoc6 failed for {variant.PartFilePath} " +
                          $"(errors={errors}, warnings={warnings})");
                return null;
            }

            // Activate the target configuration
            if (!string.IsNullOrEmpty(variant.ConfigName))
            {
                bool activated = partDoc.ShowConfiguration2(variant.ConfigName);
                if (!activated)
                {
                    _log.Warn($"ShowConfiguration2('{variant.ConfigName}') failed.");
                }
            }

            partDoc.ForceRebuild3(false);

            // Save a standalone copy to the temp directory
            string safeName = MakeSafeFileName(
                $"{variant.Standard}_{variant.Family}_{variant.ConfigName}");
            string copyPath = Path.Combine(_tempDir, safeName + ".sldprt");

            bool saved = partDoc.Extension.SaveAs3(
                copyPath,
                (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                (int)swSaveAsOptions_e.swSaveAsOptions_Copy |
                (int)swSaveAsOptions_e.swSaveAsOptions_Silent,
                null, null,
                ref errors, ref warnings);

            _session.CloseDoc(partDoc.GetTitle());

            if (saved && File.Exists(copyPath))
            {
                _log.Info($"Direct config-switch saved: {copyPath}");
                return copyPath;
            }

            _log.Warn($"Direct config-switch SaveAs failed (errors={errors}).");
            return null;
        }

        // =====================================================================
        //  File detection helpers
        // =====================================================================

        private HashSet<string> SnapshotFolder(string folder)
        {
            var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (!Directory.Exists(folder))
            {
                Directory.CreateDirectory(folder);
                return result;
            }

            foreach (var f in Directory.GetFiles(folder, "*.sldprt", SearchOption.AllDirectories))
                result.Add(f);

            return result;
        }

        private string DetectNewFile(HashSet<string> preExisting, TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;

            while (DateTime.UtcNow < deadline)
            {
                try
                {
                    var currentFiles = Directory.GetFiles(
                        _copiedPartsFolder, "*.sldprt", SearchOption.AllDirectories);

                    foreach (var f in currentFiles)
                    {
                        if (!preExisting.Contains(f))
                            return f;
                    }
                }
                catch (Exception ex)
                {
                    _log.Debug($"DetectNewFile scan error: {ex.Message}");
                }

                Thread.Sleep(250);
            }

            return null;
        }

        // =====================================================================
        //  Cleanup helpers
        // =====================================================================

        private void RemoveAllComponents()
        {
            try
            {
                var components = (object[])_tempAsm.GetComponents(true); // top-level only
                if (components == null || components.Length == 0) return;

                // Select all components
                _tempAsmDoc.ClearSelection2(true);

                foreach (var c in components)
                {
                    var comp = (Component2)c;
                    var selMgr = (ISelectionMgr)_tempAsmDoc.SelectionManager;
                    var selectData = (SelectData)selMgr.CreateSelectData();
                    comp.Select4(true, selectData, false);
                }

                _tempAsm.DeleteSelections(0);
                _tempAsmDoc.ClearSelection2(true);

                _log.Debug("Removed all components from temp assembly.");
            }
            catch (Exception ex)
            {
                _log.Warn($"Error removing components: {ex.Message}");
            }
        }

        private string MakeSafeFileName(string input)
        {
            if (string.IsNullOrWhiteSpace(input)) return "part";

            char[] invalid = Path.GetInvalidFileNameChars();
            var clean = new char[input.Length];
            for (int i = 0; i < input.Length; i++)
                clean[i] = Array.IndexOf(invalid, input[i]) >= 0 ? '_' : input[i];

            string result = new string(clean).Replace(' ', '_');
            if (result.Length > 100) result = result.Substring(0, 100);
            return result;
        }

        // =====================================================================
        //  IDisposable
        // =====================================================================

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            try
            {
                if (_tempAsmDoc != null)
                {
                    _session.CloseDoc(_tempAsmDoc.GetTitle());
                    _tempAsmDoc = null;
                    _tempAsm = null;
                }

                // Clean up temp directory
                if (Directory.Exists(_tempDir))
                {
                    try { Directory.Delete(_tempDir, true); }
                    catch { /* best effort */ }
                }
            }
            catch (Exception ex)
            {
                _log.Warn($"Cleanup error: {ex.Message}");
            }
        }
    }
}
