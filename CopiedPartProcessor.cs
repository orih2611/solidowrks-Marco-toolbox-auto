// ============================================================================
// CopiedPartProcessor.cs — Post-process exported Toolbox parts
// ============================================================================

using System;
using System.IO;
using System.Linq;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace ToolboxExporter
{
    public class CopiedPartProcessor
    {
        private readonly SolidWorksSession _session;
        private readonly NamingService _naming;
        private readonly Logger _log;

        private static readonly string[] ModeledThreadTypes = {
            "Helix", "Sweep", "SweepCutFeature", "CutSweep",
            "HelixAndSpiral", "ThreadCoreFeature"
        };

        public CopiedPartProcessor(SolidWorksSession session, NamingService naming, Logger log)
        {
            _session = session;
            _naming = naming;
            _log = log;
        }

        public string Process(string sourcePath, ToolboxVariant variant)
        {
            if (string.IsNullOrEmpty(sourcePath) || !File.Exists(sourcePath))
            {
                _log.Error($"Source not found: {sourcePath}");
                return null;
            }

            string outputPath = _naming.GetOutputPath(variant);
            _naming.EnsureDirectory(outputPath);
            _log.Info($"Processing: {sourcePath} → {outputPath}");

            ModelDoc2 doc = null;
            try
            {
                int err = 0, warn = 0;
                doc = (ModelDoc2)_session.OpenDoc6(sourcePath,
                    (int)swDocumentTypes_e.swDocPART,
                    (int)swOpenDocOptions_e.swOpenDocOptions_Silent, "", ref err, ref warn);
                if (doc == null) { _log.Error($"OpenDoc6 failed ({err})"); return null; }

                EnforceCosmeticThreads(doc);
                ApplyAppearance(doc);

                bool saved = doc.Extension.SaveAs3(outputPath,
                    (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                    (int)(swSaveAsOptions_e.swSaveAsOptions_Silent |
                          swSaveAsOptions_e.swSaveAsOptions_Copy),
                    null, null, ref err, ref warn);

                if (!saved) { _log.Error($"SaveAs failed ({err})"); return null; }
                _log.Info($"  ✓ Saved: {outputPath}");
                return outputPath;
            }
            catch (Exception ex) { _log.Error("Processing error", ex); return null; }
            finally
            {
                if (doc != null)
                    try { _session.CloseDoc(doc.GetTitle()); } catch { }
                CleanupTemp(sourcePath, outputPath);
            }
        }

        private void EnforceCosmeticThreads(ModelDoc2 doc)
        {
            int suppressed = 0, cosmetic = 0;
            IFeature feat = (IFeature)doc.FirstFeature();
            while (feat != null)
            {
                string type = feat.GetTypeName2();
                if (IsModeledThread(type, feat))
                {
                    try
                    {
                        feat.SetSuppression2(
                            (int)swFeatureSuppressionAction_e.swSuppressFeature,
                            (int)swInConfigurationOpts_e.swThisConfiguration, null);
                        suppressed++;
                    }
                    catch { }
                }
                if (type == "CosmeticThread") cosmetic++;
                feat = (IFeature)feat.GetNextFeature();
            }
            _log.Info($"  Threads: {suppressed} suppressed, {cosmetic} cosmetic kept");

            if (cosmetic == 0) InsertCosmeticThreadsHeuristic(doc);
            doc.ForceRebuild3(false);
        }

        private bool IsModeledThread(string type, IFeature feat)
        {
            if (ModeledThreadTypes.Contains(type, StringComparer.OrdinalIgnoreCase))
                return true;
            string name = feat.Name ?? "";
            return name.IndexOf("thread", StringComparison.OrdinalIgnoreCase) >= 0
                   && type != "CosmeticThread";
        }

        private void InsertCosmeticThreadsHeuristic(ModelDoc2 doc)
        {
            try
            {
                PartDoc part = (PartDoc)doc;
                object[] bodies = (object[])part.GetBodies2((int)swBodyType_e.swSolidBody, true);
                if (bodies == null) return;
                int count = 0;
                foreach (object b in bodies)
                {
                    object[] faces = (object[])((IBody2)b).GetFaces();
                    if (faces == null) continue;
                    foreach (object f in faces)
                    {
                        IFace2 face = (IFace2)f;
                        ISurface surf = (ISurface)face.GetSurface();
                        if (!surf.IsCylinder()) continue;
                        double[] p = (double[])surf.CylinderParams;
                        if (p == null || p.Length < 7) continue;
                        double dMm = p[6] * 2000.0;
                        if (dMm < 2.0 || dMm > 200.0) continue;
                        try
                        {
                            ((Entity)face).Select4(false, null);
                            var ct = (IFeature)doc.FeatureManager.InsertCosmeticThread2(
                                0, /* external thread type */
                                0.010, 0.0, "");
                            if (ct != null) count++;
                            doc.ClearSelection2(true);
                        }
                        catch { doc.ClearSelection2(true); }
                    }
                }
                if (count > 0) _log.Info($"  Inserted {count} cosmetic thread(s)");
            }
            catch (Exception ex) { _log.Warn($"  Cosmetic heuristic failed: {ex.Message}"); }
        }

        private void ApplyAppearance(ModelDoc2 doc)
        {
            try
            {
                // Try render material first
                string swDir = Path.GetDirectoryName(_session.GetExecutablePath());
                string[] matPaths = {
                    @"data\graphics\Materials\metal\steel\polished steel.p2m",
                    @"data\graphics\Materials\metal\steel\stainless steel.p2m",
                    @"data\graphics\Materials\metal\chrome\polished chrome.p2m"
                };
                foreach (var rel in matPaths)
                {
                    string full = Path.Combine(swDir, rel);
                    if (!File.Exists(full)) continue;
                    try
                    {
                        RenderMaterial rm = doc.Extension.CreateRenderMaterial(full);
                        if (rm != null)
                        {
                            int matId = 0;
                            doc.Extension.AddRenderMaterial(rm, out matId);
                            _log.Debug($"  Applied render material: {rel} (id={matId})");
                            return;
                        }
                    }
                    catch (Exception rmEx)
                    {
                        _log.Debug($"  CreateRenderMaterial failed for {rel}: {rmEx.Message}");
                    }
                }
                // Fallback: steel-grey colour
                doc.MaterialPropertyValues = new double[]
                    { 0.75, 0.75, 0.78, 0.30, 0.80, 0.90, 0.70, 0.0, 0.0 };
                _log.Debug("  Applied steel-grey colour fallback");
            }
            catch (Exception ex) { _log.Warn($"  Appearance failed: {ex.Message}"); }
        }

        private void CleanupTemp(string src, string dst)
        {
            if (string.Equals(src, dst, StringComparison.OrdinalIgnoreCase)) return;
            try
            {
                if (File.Exists(src) && src.IndexOf(Path.GetTempPath(),
                    StringComparison.OrdinalIgnoreCase) >= 0)
                    File.Delete(src);
            }
            catch { }
        }
    }
}
