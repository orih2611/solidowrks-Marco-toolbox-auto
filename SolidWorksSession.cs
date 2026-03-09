// ============================================================================
// SolidWorksSession.cs — Attach / detach to SolidWorks 2026 COM instance
// ============================================================================

using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using System.Reflection;

namespace ToolboxExporter
{
    /// <summary>
    /// Manages the lifecycle of a SolidWorks COM connection.
    /// Can attach to a running instance or launch a new headless one.
    /// </summary>
    public class SolidWorksSession : IDisposable
    {
        private object _swApp;
        private bool _ownInstance; // true if we launched SolidWorks ourselves
        private bool _disposed;
        private readonly Logger _log;

        /// <summary>The live SolidWorks application object.</summary>
        public dynamic App { get { return _swApp ?? throw new InvalidOperationException("Not attached to SolidWorks."); } }

        private object GetComProperty(string name)
        {
            if (_swApp == null) return null;
            try
            {
                return _swApp.GetType().InvokeMember(name,
                    BindingFlags.GetProperty | BindingFlags.Public | BindingFlags.Instance,
                    null, _swApp, null);
            }
            catch (Exception ex)
            {
                _log.Debug($"GetComProperty('{name}') failed: {ex.Message}");
                return null;
            }
        }

        // Helper: invoke a method on the COM object via reflection to avoid
        // dynamic's binder which may request typeinfo that some COM servers
        // don't provide (TYPE_E_ELEMENTNOTFOUND).
        private object InvokeComMethod(string name, object[] args = null)
        {
            if (_swApp == null) return null;
            try
            {
                return _swApp.GetType().InvokeMember(name,
                    BindingFlags.InvokeMethod | BindingFlags.Public | BindingFlags.Instance,
                    null, _swApp, args ?? new object[0]);
            }
            catch (MissingMethodException)
            {
                return null;
            }
            catch (Exception ex)
            {
                _log.Debug($"InvokeComMethod('{name}') failed: {ex.Message}");
                return null;
            }
        }

        private void SetComProperty(string name, object value)
        {
            if (_swApp == null) return;
            try
            {
                _swApp.GetType().InvokeMember(name,
                    BindingFlags.SetProperty | BindingFlags.Public | BindingFlags.Instance,
                    null, _swApp, new object[] { value });
            }
            catch (Exception ex)
            {
                _log.Debug($"SetComProperty('{name}') failed: {ex.Message}");
            }
        }

        public SolidWorksSession(Logger log)
        {
            _log = log ?? throw new ArgumentNullException(nameof(log));
        }

        // =====================================================================
        //  Attach — connect to a running instance or start a new one
        // =====================================================================

        /// <summary>
        /// Attaches to a running SolidWorks instance, or starts a new one if none is found.
        /// Configures the instance for unattended (background) operation.
        /// </summary>
        public void Attach()
        {
            _log.Info("Attempting to attach to a running SolidWorks instance...");

            try
            {
                _swApp = Marshal.GetActiveObject("SldWorks.Application");
                _ownInstance = false;
                _log.Info("Attached to existing SolidWorks instance.");
            }
            catch (COMException)
            {
                _log.Info("No running instance found — launching SolidWorks...");
                LaunchNewInstance();
            }

            ConfigureForUnattended();

            // Use reflection to call RevisionNumber to avoid Dynamic binder issues
            var revObj = InvokeComMethod("RevisionNumber");
            string version = revObj as string ?? "unknown";
            _log.Info($"SolidWorks version: {version}");
        }

        // =====================================================================
        //  Launch a new headless SolidWorks instance
        // =====================================================================

        private void LaunchNewInstance()
        {
            Type swType = Type.GetTypeFromProgID("SldWorks.Application");
            if (swType == null)
                throw new InvalidOperationException(
                    "SolidWorks is not registered on this machine. " +
                    "Ensure SolidWorks 2026 is installed.");

            _swApp = Activator.CreateInstance(swType);
            _ownInstance = true;

            // Wait for SolidWorks to fully initialise (up to 60 seconds)
            _log.Info("Waiting for SolidWorks to initialise...");
            var sw = Stopwatch.StartNew();
            while (true)
            {
                var startedObj = GetComProperty("StartupProcessCompleted");
                if (startedObj is bool started && started)
                    break;

                if (sw.Elapsed.TotalSeconds > 120)
                    throw new TimeoutException("SolidWorks did not finish starting within 120 seconds.");
                Thread.Sleep(500);
            }

            _log.Info($"SolidWorks launched in {sw.Elapsed.TotalSeconds:F1}s.");
        }

        // =====================================================================
        //  Configure for unattended / headless operation
        // =====================================================================

        private void ConfigureForUnattended()
        {
            // Use reflection (InvokeMember) for COM calls to avoid the dynamic binder
            try
            {
                SetComProperty("Visible", false);
                SetComProperty("UserControl", false);

                // Suppress all pop-up dialogs
                InvokeComMethod("SetUserPreferenceToggle", new object[] { (int)swUserPreferenceToggle_e.swInputDimValOnCreate, false });

                // Disable auto-recovery
                InvokeComMethod("SetUserPreferenceToggle", new object[] { (int)swUserPreferenceToggle_e.swAutoSaveEnable, false });

                _log.Info("SolidWorks configured for unattended operation (invisible, no dialogs).");
            }
            catch (Exception ex)
            {
                _log.Warn($"ConfigureForUnattended failed: {ex.Message}");
            }
        }

        // =====================================================================
        //  Utility — get the default assembly template path
        // =====================================================================

        /// <summary>
        /// Returns the path to the default assembly template.
        /// </summary>
        public string GetDefaultAssemblyTemplate()
        {
            var obj = InvokeComMethod("GetUserPreferenceStringValue", new object[] { (int)swUserPreferenceStringValue_e.swDefaultTemplateAssembly });
            string template = obj as string;

            if (string.IsNullOrEmpty(template))
            {
                // Fallback to a well-known path
                template = @"C:\ProgramData\SOLIDWORKS\SOLIDWORKS 2026\templates\Assembly.asmdot";
                _log.Warn($"Default assembly template not found in preferences; using fallback: {template}");
            }

            return template;
        }

        /// <summary>
        /// Returns the path to the default part template.
        /// </summary>
        public string GetDefaultPartTemplate()
        {
            var obj = InvokeComMethod("GetUserPreferenceStringValue", new object[] { (int)swUserPreferenceStringValue_e.swDefaultTemplatePart });
            string template = obj as string;

            if (string.IsNullOrEmpty(template))
            {
                template = @"C:\ProgramData\SOLIDWORKS\SOLIDWORKS 2026\templates\Part.prtdot";
                _log.Warn($"Default part template not found in preferences; using fallback: {template}");
            }

            return template;
        }

        // =====================================================================
        //  Public COM wrappers (reflection-based, avoids dynamic TYPE_E_ELEMENTNOTFOUND)
        // =====================================================================

        /// <summary>Creates a new document. Returns the ModelDoc2 COM object or null.</summary>
        public object NewDocument(string template, int paperSize, double width, double height)
        {
            return InvokeComMethod("NewDocument", new object[] { template, paperSize, width, height });
        }

        /// <summary>Opens a document. Sets err/warn via ref params.</summary>
        public object OpenDoc6(string path, int type, int options, string config, ref int errors, ref int warnings)
        {
            object[] args = new object[] { path, type, options, config, errors, warnings };
            // OpenDoc6 has two ByRef params (errors, warnings) at positions 4 and 5
            var paramMods = new System.Reflection.ParameterModifier(6);
            paramMods[4] = true;
            paramMods[5] = true;

            object result = null;
            try
            {
                result = _swApp.GetType().InvokeMember("OpenDoc6",
                    BindingFlags.InvokeMethod | BindingFlags.Public | BindingFlags.Instance,
                    null, _swApp, args, new[] { paramMods }, null, null);
                errors = (int)args[4];
                warnings = (int)args[5];
            }
            catch (Exception ex)
            {
                _log.Debug($"OpenDoc6 failed: {ex.Message}");
            }
            return result;
        }

        /// <summary>Closes a document by title.</summary>
        public void CloseDoc(string title)
        {
            InvokeComMethod("CloseDoc", new object[] { title });
        }

        /// <summary>Gets an add-in COM object by GUID.</summary>
        public object GetAddInObject(string guid)
        {
            return InvokeComMethod("GetAddInObject", new object[] { guid });
        }

        /// <summary>Gets the SolidWorks executable path.</summary>
        public string GetExecutablePath()
        {
            return InvokeComMethod("GetExecutablePath") as string ?? "";
        }

        // =====================================================================
        //  Close all documents
        // =====================================================================

        /// <summary>
        /// Closes all open documents without saving.
        /// </summary>
        public void CloseAllDocuments()
        {
            try
            {
                InvokeComMethod("CloseAllDocuments", new object[] { true });
                _log.Debug("Closed all open documents.");
            }
            catch (Exception ex)
            {
                _log.Warn($"CloseAllDocuments failed: {ex.Message}");
            }
        }

        // =====================================================================
        //  Detach — release the COM connection
        // =====================================================================

        /// <summary>
        /// Releases the SolidWorks COM object. Optionally closes SolidWorks if we launched it.
        /// </summary>
        public void Detach()
        {
            if (_swApp == null) return;

            try
            {
                CloseAllDocuments();

                if (_ownInstance)
                {
                    _log.Info("Shutting down SolidWorks (we launched it)...");
                    try { InvokeComMethod("ExitApp"); } catch { }
                }
            }
            catch (Exception ex)
            {
                _log.Warn($"Error during SolidWorks detach: {ex.Message}");
            }
            finally
            {
                if (_swApp != null)
                {
                    Marshal.ReleaseComObject(_swApp);
                    _swApp = null;
                }

                _log.Info("Detached from SolidWorks.");
            }
        }

        // =====================================================================
        //  IDisposable
        // =====================================================================

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Detach();
        }
    }
}
