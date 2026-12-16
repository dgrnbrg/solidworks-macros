using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SolidWorks.Interop.swpublished;

[assembly: AssemblyTitle("SwMcpTrampolineAddin")]
[assembly: AssemblyDescription("Zero-UI in-process STA trampoline for SolidWorksMcpServer")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]

namespace SwMcpTrampolineAddin
{
    [ComVisible(true)]
    [Guid("7F4B2C91-8A1E-4D63-B502-E9A41D3C8F72")]
    [ProgId("SwMcpTrampolineAddin.SwMcpTrampolineAddin")]
    public class SwMcpTrampolineAddin : ISwAddin
    {
        public const string ADDIN_GUID = "{7F4B2C91-8A1E-4D63-B502-E9A41D3C8F72}";

        private ISldWorks _swApp;
        private int _addinCookie;
        private Control _uiMarshaler;

        private static readonly ConcurrentDictionary<string, Assembly> _payloadAssemblies =
            new ConcurrentDictionary<string, Assembly>(StringComparer.OrdinalIgnoreCase);

        private static readonly ConcurrentDictionary<string, Assembly> _helperAssembliesByName =
            new ConcurrentDictionary<string, Assembly>(StringComparer.OrdinalIgnoreCase);

        private static readonly ConcurrentDictionary<string, string> _helperShaByName =
            new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        [ThreadStatic]
        private static int _resolveScopeDepth;

        private static int _resolveHookInstalled;

        static SwMcpTrampolineAddin()
        {
            EnsureAssemblyResolveHook();
        }

        public bool ConnectToSW(object ThisSW, int cookie)
        {
            _swApp = (ISldWorks)ThisSW;
            _addinCookie = cookie;
            _swApp.SetAddinCallbackInfo2(0, this, _addinCookie);

            // Create a hidden Control on SOLIDWORKS's STA UI thread for deterministic Invoke marshaling.
            try
            {
                _uiMarshaler = new Control();
                IntPtr unused = _uiMarshaler.Handle;
            }
            catch
            {
                _uiMarshaler = null;
            }

            EnsureAssemblyResolveHook();
            return true;
        }

        public bool DisconnectFromSW()
        {
            try
            {
                if (_uiMarshaler != null && !_uiMarshaler.IsDisposed)
                    _uiMarshaler.Dispose();
            }
            catch { }
            _uiMarshaler = null;
            _swApp = null;
            return true;
        }

        [ComVisible(true)]
        public string PingTrampoline()
        {
            JavaScriptSerializer js = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            string interopVersion = string.Empty;
            try { interopVersion = typeof(ISldWorks).Assembly.GetName().Version.ToString(); } catch { }
            return js.Serialize(new Dictionary<string, object>
            {
                { "ok", true },
                { "pid", Process.GetCurrentProcess().Id },
                { "addin_guid", "7F4B2C91-8A1E-4D63-B502-E9A41D3C8F72" },
                { "interop_version", interopVersion },
                { "loaded_payloads", _payloadAssemblies.Count },
                { "loaded_helpers", _helperAssembliesByName.Count },
                { "helper_shas", new Dictionary<string, string>(_helperShaByName) }
            });
        }

        [ComVisible(true)]
        public string ExecuteInProcess(string requestJson)
        {
            if (_uiMarshaler != null && !_uiMarshaler.IsDisposed && _uiMarshaler.InvokeRequired)
            {
                return (string)_uiMarshaler.Invoke(new Func<string>(() => ExecuteInProcessCore(requestJson)));
            }
            return ExecuteInProcessCore(requestJson);
        }

        private string ExecuteInProcessCore(string requestJson)
        {
            EnsureAssemblyResolveHook();
            JavaScriptSerializer js = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            List<string> logs = new List<string>();

            _resolveScopeDepth++;
            try
            {
                Dictionary<string, object> req = js.Deserialize<Dictionary<string, object>>(requestJson ?? "{}")
                    ?? new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);

                string sha256 = GetString(req, "assembly_sha256", string.Empty).Trim();
                string peBase64 = GetString(req, "assembly_base64", string.Empty);
                string pdbBase64 = GetString(req, "pdb_base64", string.Empty);
                string typeName = GetString(req, "type_name", "DynamicSwScript");
                string methodName = GetString(req, "method_name", "Run");
                string targetDoc = GetString(req, "target_doc", string.Empty);
                string undoName = GetString(req, "undo_name", "MCP Dynamic C#");
                bool useUndo = GetBool(req, "use_undo_transaction", true);
                bool rollbackOnError = GetBool(req, "rollback_on_error", true);

                RegisterHelperAssemblies(_swApp, req);

                if (string.IsNullOrEmpty(sha256) && !string.IsNullOrEmpty(peBase64))
                    sha256 = ComputeSha256Hex(Convert.FromBase64String(peBase64));

                bool cacheHit = false;
                Assembly payloadAsm = null;
                if (!string.IsNullOrEmpty(sha256) && _payloadAssemblies.TryGetValue(sha256, out payloadAsm))
                {
                    cacheHit = true;
                }
                else
                {
                    if (string.IsNullOrEmpty(peBase64))
                    {
                        return js.Serialize(new Dictionary<string, object>
                        {
                            { "ok", false },
                            { "needs_assembly", true },
                            { "error", "Payload assembly not cached in trampoline and assembly_base64 was omitted." }
                        });
                    }

                    byte[] peBytes = Convert.FromBase64String(peBase64);
                    byte[] pdbBytes = !string.IsNullOrEmpty(pdbBase64) ? Convert.FromBase64String(pdbBase64) : null;
                    payloadAsm = pdbBytes != null ? Assembly.Load(peBytes, pdbBytes) : Assembly.Load(peBytes);
                    if (!string.IsNullOrEmpty(sha256))
                        _payloadAssemblies[sha256] = payloadAsm;
                }

                Type scriptType = payloadAsm.GetType(typeName, throwOnError: true);
                MethodInfo runMethod = scriptType.GetMethod(methodName, BindingFlags.Public | BindingFlags.Static);
                if (runMethod == null)
                    throw new MissingMethodException(typeName, methodName);

                IModelDoc2 swModel = ResolveTargetDoc(_swApp, targetDoc);
                IPartDoc swPart = swModel as IPartDoc;
                IAssemblyDoc swAssy = swModel as IAssemblyDoc;
                IDrawingDoc swDraw = swModel as IDrawingDoc;

                Action<string> logFn = msg =>
                {
                    if (msg != null)
                        logs.Add(msg);
                };

                bool undoStarted = false;
                IModelDocExtension ext = swModel != null ? swModel.Extension : null;
                if (useUndo && ext != null)
                {
                    try
                    {
                        ext.StartRecordingUndoObject();
                        undoStarted = true;
                    }
                    catch
                    {
                        undoStarted = false;
                    }
                }

                object resultObj = null;
                try
                {
                    resultObj = runMethod.Invoke(null, new object[] { _swApp, swModel, swPart, swAssy, swDraw, logFn });
                    if (undoStarted && ext != null)
                    {
                        try { ext.FinishRecordingUndoObject2(undoName, false); } catch { }
                    }
                }
                catch (TargetInvocationException tie)
                {
                    if (undoStarted && ext != null)
                    {
                        try
                        {
                            ext.FinishRecordingUndoObject2(undoName + " (failed)", false);
                            if (rollbackOnError && swModel != null)
                                swModel.EditUndo2(1);
                        }
                        catch { }
                    }

                    Exception inner = tie.InnerException ?? tie;
                    return js.Serialize(new Dictionary<string, object>
                    {
                        { "ok", false },
                        { "cache_hit", cacheHit },
                        { "error", inner.Message },
                        { "exception_type", inner.GetType().FullName },
                        { "stack_trace", inner.ToString() },
                        { "logs", logs }
                    });
                }

                return js.Serialize(new Dictionary<string, object>
                {
                    { "ok", true },
                    { "cache_hit", cacheHit },
                    { "result", NormalizeForJson(resultObj) },
                    { "logs", logs }
                });
            }
            catch (Exception ex)
            {
                return js.Serialize(new Dictionary<string, object>
                {
                    { "ok", false },
                    { "error", ex.Message },
                    { "exception_type", ex.GetType().FullName },
                    { "stack_trace", ex.ToString() },
                    { "logs", logs }
                });
            }
            finally
            {
                try { RestoreHelperControlBarsIfLoaded(_swApp, force: false); } catch { }
                _resolveScopeDepth--;
            }
        }

        private static void InvokeRestoreOnHelperAssembly(Assembly asm, ISldWorks swApp, bool force)
        {
            if (asm == null)
                return;
            try
            {
                Type mgrType = asm.GetType("SolidWorksMcpServer.Core.SwConnectionManager", throwOnError: false);
                if (mgrType == null)
                    return;

                try
                {
                    MethodInfo restoreDimMethod = mgrType.GetMethod(
                        "RestoreInputDimValToBaseline",
                        BindingFlags.Public | BindingFlags.Static,
                        null,
                        new[] { typeof(ISldWorks) },
                        null);
                    if (restoreDimMethod != null)
                        restoreDimMethod.Invoke(null, new object[] { swApp });
                }
                catch { }

                MethodInfo restoreMethod = mgrType.GetMethod(
                    "RestoreNonMdiControlBarsVisible",
                    BindingFlags.Public | BindingFlags.Static,
                    null,
                    new[] { typeof(ISldWorks), typeof(bool) },
                    null);
                if (restoreMethod != null)
                    restoreMethod.Invoke(null, new object[] { swApp, force });
            }
            catch { }
        }

        private static void RestoreHelperControlBarsIfLoaded(ISldWorks swApp, bool force)
        {
            HashSet<Assembly> visited = new HashSet<Assembly>();
            foreach (Assembly asm in _helperAssembliesByName.Values)
            {
                if (asm != null && visited.Add(asm))
                    InvokeRestoreOnHelperAssembly(asm, swApp, force);
            }
        }

        private static void RegisterHelperAssemblies(ISldWorks swApp, Dictionary<string, object> req)
        {
            if (req == null || !req.TryGetValue("helper_assemblies", out object helpersObj) || !(helpersObj is ArrayList list))
                return;

            foreach (object item in list)
            {
                if (!(item is Dictionary<string, object> h))
                    continue;

                string name = GetString(h, "name", string.Empty).Trim();
                string sha = GetString(h, "sha256", string.Empty).Trim();
                string peB64 = GetString(h, "pe_base64", string.Empty);
                string pdbB64 = GetString(h, "pdb_base64", string.Empty);

                if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(peB64))
                    continue;

                if (!string.IsNullOrEmpty(sha) &&
                    _helperShaByName.TryGetValue(name, out string existingSha) &&
                    string.Equals(existingSha, sha, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (_helperAssembliesByName.TryGetValue(name, out Assembly outgoingAsm) && outgoingAsm != null)
                {
                    InvokeRestoreOnHelperAssembly(outgoingAsm, swApp, force: true);
                }

                byte[] pe = Convert.FromBase64String(peB64);
                byte[] pdb = !string.IsNullOrEmpty(pdbB64) ? Convert.FromBase64String(pdbB64) : null;
                Assembly asm = pdb != null ? Assembly.Load(pe, pdb) : Assembly.Load(pe);
                _helperAssembliesByName[name] = asm;
                if (!string.IsNullOrEmpty(asm.GetName().Name))
                    _helperAssembliesByName[asm.GetName().Name] = asm;
                if (!string.IsNullOrEmpty(sha))
                    _helperShaByName[name] = sha;
            }
        }

        private static void EnsureAssemblyResolveHook()
        {
            if (System.Threading.Interlocked.CompareExchange(ref _resolveHookInstalled, 1, 0) == 0)
            {
                AppDomain.CurrentDomain.AssemblyResolve += OnScopedAssemblyResolve;
            }
        }

        private static Assembly OnScopedAssemblyResolve(object sender, ResolveEventArgs args)
        {
            if (string.IsNullOrEmpty(args.Name))
                return null;

            try
            {
                AssemblyName an = new AssemblyName(args.Name);
                string simpleName = an.Name;
                if (string.IsNullOrEmpty(simpleName))
                    return null;

                if (_resolveScopeDepth > 0 && _helperAssembliesByName.TryGetValue(simpleName, out Assembly cached))
                    return cached;

                bool isSwInterop = simpleName.StartsWith("SolidWorks.Interop.", StringComparison.OrdinalIgnoreCase);
                if (isSwInterop && (_resolveScopeDepth > 0 || args.RequestingAssembly == typeof(SwMcpTrampolineAddin).Assembly))
                {
                    foreach (Assembly loaded in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        try
                        {
                            if (string.Equals(loaded.GetName().Name, simpleName, StringComparison.OrdinalIgnoreCase))
                                return loaded;
                        }
                        catch { }
                    }

                    string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                    string addinDir = Path.GetDirectoryName(typeof(SwMcpTrampolineAddin).Assembly.Location);
                    string[] probeDirs = new[]
                    {
                        string.IsNullOrEmpty(baseDir) ? null : Path.Combine(baseDir, @"api\redist"),
                        baseDir,
                        addinDir
                    };
                    foreach (string dir in probeDirs)
                    {
                        if (string.IsNullOrWhiteSpace(dir)) continue;
                        string candidate = Path.Combine(dir, simpleName + ".dll");
                        if (File.Exists(candidate))
                        {
                            try { return Assembly.LoadFrom(candidate); } catch { }
                        }
                    }
                }
            }
            catch { }

            return null;
        }

        private static IModelDoc2 ResolveTargetDoc(ISldWorks app, string targetDoc)
        {
            if (app == null) return null;
            if (string.IsNullOrWhiteSpace(targetDoc))
                return app.ActiveDoc as IModelDoc2;

            string needle = targetDoc.Trim();
            object[] docs = app.GetDocuments() as object[];
            if (docs != null)
            {
                foreach (object dObj in docs)
                {
                    if (dObj is IModelDoc2 d)
                    {
                        string title = d.GetTitle() ?? string.Empty;
                        string path = d.GetPathName() ?? string.Empty;
                        if (string.Equals(title, needle, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(path, needle, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(Path.GetFileName(path), needle, StringComparison.OrdinalIgnoreCase))
                        {
                            return d;
                        }
                    }
                }
            }
            return app.ActiveDoc as IModelDoc2;
        }

        private static object NormalizeForJson(object value)
        {
            if (value == null) return null;
            if (value is string || value is bool || value is int || value is long || value is double || value is float || value is decimal)
                return value;
            if (value is DateTime dt)
                return dt.ToString("o");
            if (value is IDictionary || value is IEnumerable)
                return value;
            return value;
        }

        private static string ComputeSha256Hex(byte[] bytes)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(bytes ?? new byte[0]);
                StringBuilder sb = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++)
                    sb.Append(hash[i].ToString("x2"));
                return sb.ToString();
            }
        }

        private static string GetString(Dictionary<string, object> d, string key, string fallback)
        {
            if (d != null && d.TryGetValue(key, out object v) && v != null)
                return Convert.ToString(v);
            return fallback;
        }

        private static bool GetBool(Dictionary<string, object> d, string key, bool fallback)
        {
            if (d != null && d.TryGetValue(key, out object v) && v != null)
            {
                if (v is bool b) return b;
                if (bool.TryParse(Convert.ToString(v), out bool parsed)) return parsed;
            }
            return fallback;
        }

        #region COM Registration Functions
        [ComRegisterFunction]
        public static void RegisterFunction(Type t)
        {
            try
            {
                string guid = t.GUID.ToString("B").ToUpper();
                List<string> hklmPaths = new List<string> { @"SOFTWARE\SolidWorks\AddIns\" + guid };
                try
                {
                    using (RegistryKey swRoot = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\SolidWorks"))
                    {
                        if (swRoot != null)
                        {
                            foreach (string sub in swRoot.GetSubKeyNames())
                            {
                                if (sub.StartsWith("SOLIDWORKS 20", StringComparison.OrdinalIgnoreCase))
                                    hklmPaths.Add(@"SOFTWARE\SolidWorks\" + sub + @"\Addins\" + guid);
                            }
                        }
                    }
                }
                catch { }
                if (hklmPaths.Count == 1)
                    hklmPaths.Add(@"SOFTWARE\SolidWorks\SOLIDWORKS 2027\Addins\" + guid);

                foreach (string path in hklmPaths)
                {
                    using (RegistryKey key = Registry.LocalMachine.CreateSubKey(path))
                    {
                        if (key != null)
                        {
                            key.SetValue(null, 1, RegistryValueKind.DWord);
                            key.SetValue("Default", 1, RegistryValueKind.DWord);
                            key.SetValue("Title", "SOLIDWORKS MCP In-Process Trampoline", RegistryValueKind.String);
                            key.SetValue("Description", "Zero-UI in-process STA trampoline for SolidWorksMcpServer", RegistryValueKind.String);
                        }
                    }
                }

                using (RegistryKey startupKey = Registry.CurrentUser.CreateSubKey(@"Software\SolidWorks\AddInsStartup\" + guid))
                {
                    if (startupKey != null)
                        startupKey.SetValue(null, 1, RegistryValueKind.DWord);
                }
            }
            catch { }
        }

        [ComUnregisterFunction]
        public static void UnregisterFunction(Type t)
        {
            try
            {
                string guid = t.GUID.ToString("B").ToUpper();
                Registry.LocalMachine.DeleteSubKeyTree(@"SOFTWARE\SolidWorks\AddIns\" + guid, false);
                try
                {
                    using (RegistryKey swRoot = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\SolidWorks"))
                    {
                        if (swRoot != null)
                        {
                            foreach (string sub in swRoot.GetSubKeyNames())
                            {
                                if (sub.StartsWith("SOLIDWORKS 20", StringComparison.OrdinalIgnoreCase))
                                    Registry.LocalMachine.DeleteSubKeyTree(@"SOFTWARE\SolidWorks\" + sub + @"\Addins\" + guid, false);
                            }
                        }
                    }
                }
                catch { }
                Registry.CurrentUser.DeleteSubKeyTree(@"Software\SolidWorks\AddInsStartup\" + guid, false);
                Registry.CurrentUser.DeleteSubKeyTree(@"Software\SolidWorks\AddIns\" + guid, false);
            }
            catch { }
        }
        #endregion
    }
}
