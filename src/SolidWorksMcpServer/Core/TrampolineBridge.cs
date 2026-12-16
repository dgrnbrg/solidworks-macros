using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using SolidWorks.Interop.sldworks;
using SolidWorksMcpServer.Protocol;

namespace SolidWorksMcpServer.Core
{
    /// <summary>
    /// Layer B bridge: dispatches compiled DynamicCSharpTool payloads into the
    /// SwMcpTrampolineAddin running in-process on SOLIDWORKS's STA UI thread,
    /// falling back gracefully to Layer A (out-of-process COM) when unloaded.
    /// </summary>
    public static class TrampolineBridge
    {
        public const string TrampolineAddinGuid = "{7F4B2C91-8A1E-4D63-B502-E9A41D3C8F72}";
        private const string TrampolineProgId = "SwMcpTrampolineAddin.SwMcpTrampolineAddin";

        private static readonly ConcurrentDictionary<string, string> _sentHelpersBySwPid =
            new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        private static readonly ConcurrentDictionary<string, bool> _sentPayloadsBySwPid =
            new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        public static bool IsTrampolineAvailable(ISldWorks swApp)
        {
            if (swApp == null) return false;
            try
            {
                object addin = GetTrampolineObject(swApp);
                if (addin == null) return false;

                object pingObj = addin.GetType().InvokeMember(
                    "PingTrampoline",
                    BindingFlags.InvokeMethod,
                    null,
                    addin,
                    null);
                string pingJson = pingObj as string;
                if (string.IsNullOrEmpty(pingJson)) return false;

                Dictionary<string, object> parsed = JsonHelper.DeserializeDict(pingJson);
                return JsonHelper.GetBool(parsed, "ok", false);
            }
            catch (Exception ex)
            {
                if (SwConnectionManager.IsRpcDisconnectOrServerCrash(ex, out _, out _))
                    throw;
                return false;
            }
        }

        public static bool TryExecuteInProcess(
            ISldWorks swApp,
            string assemblySha256,
            byte[] peBytes,
            byte[] pdbBytes,
            string targetDoc,
            string undoName,
            bool useUndoTransaction,
            bool rollbackOnError,
            out string responseJson,
            out string fallbackReason)
        {
            responseJson = null;
            fallbackReason = null;

            if (swApp == null)
            {
                fallbackReason = "ISldWorks is null.";
                return false;
            }

            object addin;
            try
            {
                addin = GetTrampolineObject(swApp);
            }
            catch (Exception ex)
            {
                fallbackReason = "GetAddInObject failed: " + ex.Message;
                return false;
            }

            if (addin == null)
            {
                fallbackReason = "SwMcpTrampolineAddin is not loaded in SOLIDWORKS.";
                return false;
            }

            int swPid = 0;
            try { swPid = swApp.GetProcessID(); } catch { }

            string shaKey = string.IsNullOrWhiteSpace(assemblySha256) && peBytes != null
                ? ComputeSha256Hex(peBytes)
                : (assemblySha256 ?? string.Empty).Trim();

            string payloadCacheKey = swPid + ":" + shaKey;
            bool includePayloadBytes = !string.IsNullOrEmpty(shaKey) && !_sentPayloadsBySwPid.ContainsKey(payloadCacheKey);
            if (string.IsNullOrEmpty(shaKey))
                includePayloadBytes = true;

            List<Dictionary<string, object>> helpers = BuildPendingHelperPayloads(swPid);

            try
            {
                string reqJson = BuildRequestJson(
                    shaKey,
                    includePayloadBytes ? peBytes : null,
                    includePayloadBytes ? pdbBytes : null,
                    helpers,
                    targetDoc,
                    undoName,
                    useUndoTransaction,
                    rollbackOnError);

                object rawResp = addin.GetType().InvokeMember(
                    "ExecuteInProcess",
                    BindingFlags.InvokeMethod,
                    null,
                    addin,
                    new object[] { reqJson });

                responseJson = rawResp as string;
                if (string.IsNullOrEmpty(responseJson))
                {
                    fallbackReason = "Trampoline returned empty response.";
                    return false;
                }

                Dictionary<string, object> parsed = JsonHelper.DeserializeDict(responseJson);
                bool needRetryWithHelpers = !JsonHelper.GetBool(parsed, "ok", false) &&
                    (JsonHelper.GetBool(parsed, "needs_assembly", false) ||
                     (helpers.Count == 0 && IsHelperAbiMismatchResponse(parsed))) &&
                    peBytes != null;

                if (needRetryWithHelpers)
                {
                    InvalidateSentHelpers(swPid);
                    reqJson = BuildRequestJson(
                        shaKey,
                        peBytes,
                        pdbBytes,
                        BuildAllHelperPayloads(),
                        targetDoc,
                        undoName,
                        useUndoTransaction,
                        rollbackOnError);

                    rawResp = addin.GetType().InvokeMember(
                        "ExecuteInProcess",
                        BindingFlags.InvokeMethod,
                        null,
                        addin,
                        new object[] { reqJson });

                    responseJson = rawResp as string;
                    if (string.IsNullOrEmpty(responseJson))
                    {
                        fallbackReason = "Trampoline retry returned empty response.";
                        return false;
                    }
                    RecordAllHelpersSent(swPid);
                }

                if (!string.IsNullOrEmpty(shaKey))
                    _sentPayloadsBySwPid[payloadCacheKey] = true;

                return true;
            }
            catch (Exception ex)
            {
                if (SwConnectionManager.IsRpcDisconnectOrServerCrash(ex, out _, out _))
                    throw;
                fallbackReason = "Trampoline ExecuteInProcess COM call failed: " + ex.Message;
                return false;
            }
        }

        private static object GetTrampolineObject(ISldWorks swApp)
        {
            object addin = null;
            try { addin = swApp.GetAddInObject(TrampolineAddinGuid); } catch { }
            if (addin == null)
            {
                try { addin = swApp.GetAddInObject(TrampolineProgId); } catch { }
            }
            return addin;
        }

        private static string BuildRequestJson(
            string sha256,
            byte[] peBytes,
            byte[] pdbBytes,
            List<Dictionary<string, object>> helpers,
            string targetDoc,
            string undoName,
            bool useUndoTransaction,
            bool rollbackOnError)
        {
            Dictionary<string, object> req = new Dictionary<string, object>
            {
                { "assembly_sha256", sha256 ?? string.Empty },
                { "type_name", "DynamicSwScript" },
                { "method_name", "Run" },
                { "target_doc", targetDoc ?? string.Empty },
                { "undo_name", undoName ?? "MCP Dynamic C#" },
                { "use_undo_transaction", useUndoTransaction },
                { "rollback_on_error", rollbackOnError }
            };

            if (peBytes != null && peBytes.Length > 0)
                req["assembly_base64"] = Convert.ToBase64String(peBytes);
            if (pdbBytes != null && pdbBytes.Length > 0)
                req["pdb_base64"] = Convert.ToBase64String(pdbBytes);
            if (helpers != null && helpers.Count > 0)
                req["helper_assemblies"] = helpers;

            return JsonHelper.Serialize(req);
        }

        private static List<Dictionary<string, object>> BuildPendingHelperPayloads(int swPid)
        {
            List<Dictionary<string, object>> list = new List<Dictionary<string, object>>();
            foreach (Assembly asm in GetHelperAssemblies())
            {
                if (asm == null || string.IsNullOrEmpty(asm.Location) || !File.Exists(asm.Location))
                    continue;

                string name = asm.GetName().Name;
                string mvid = asm.ManifestModule.ModuleVersionId.ToString("N");
                string trackKey = swPid + ":" + name;

                if (_sentHelpersBySwPid.TryGetValue(trackKey, out string sentMvid) &&
                    string.Equals(sentMvid, mvid, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                Dictionary<string, object> payload = ReadAssemblyPayload(asm);
                if (payload != null)
                {
                    list.Add(payload);
                    _sentHelpersBySwPid[trackKey] = mvid;
                }
            }
            return list;
        }

        public static bool IsHelperAbiMismatch(string exceptionType, string errorMessage)
        {
            if (string.IsNullOrEmpty(exceptionType) && string.IsNullOrEmpty(errorMessage))
                return false;

            bool isMissingMember =
                string.Equals(exceptionType, "System.MissingMethodException", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(exceptionType, "System.MissingFieldException", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(exceptionType, "System.MissingMemberException", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(exceptionType, "System.TypeLoadException", StringComparison.OrdinalIgnoreCase);

            if (!isMissingMember)
                return false;

            string msg = errorMessage ?? string.Empty;
            return msg.IndexOf("SolidWorksMcpServer.", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   msg.IndexOf("SolidWorks3DPrintDFMAddin.", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   msg.IndexOf("SolidWorksJoineryAddin.", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsHelperAbiMismatchResponse(Dictionary<string, object> parsed)
        {
            if (parsed == null) return false;
            return IsHelperAbiMismatch(
                JsonHelper.GetString(parsed, "exception_type", string.Empty),
                JsonHelper.GetString(parsed, "error", string.Empty));
        }

        public static void InvalidateSentHelpers(int swPid)
        {
            string prefix = swPid + ":";
            foreach (string key in _sentHelpersBySwPid.Keys)
            {
                if (swPid == 0 || key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    _sentHelpersBySwPid.TryRemove(key, out _);
            }
        }

        private static void RecordAllHelpersSent(int swPid)
        {
            foreach (Assembly asm in GetHelperAssemblies())
            {
                if (asm == null) continue;
                string name = asm.GetName().Name;
                string mvid = asm.ManifestModule.ModuleVersionId.ToString("N");
                _sentHelpersBySwPid[swPid + ":" + name] = mvid;
            }
        }

        private static List<Dictionary<string, object>> BuildAllHelperPayloads()
        {
            List<Dictionary<string, object>> list = new List<Dictionary<string, object>>();
            foreach (Assembly asm in GetHelperAssemblies())
            {
                Dictionary<string, object> payload = ReadAssemblyPayload(asm);
                if (payload != null)
                    list.Add(payload);
            }
            return list;
        }

        private static Assembly[] GetHelperAssemblies()
        {
            return new[]
            {
                typeof(TrampolineBridge).Assembly,
                typeof(SolidWorks3DPrintDFMAddin.SwAddin).Assembly,
                typeof(SolidWorksJoineryAddin.SwAddin).Assembly
            };
        }

        private static Dictionary<string, object> ReadAssemblyPayload(Assembly asm)
        {
            if (asm == null || string.IsNullOrEmpty(asm.Location) || !File.Exists(asm.Location))
                return null;

            byte[] pe = File.ReadAllBytes(asm.Location);
            string pdbPath = Path.ChangeExtension(asm.Location, ".pdb");
            byte[] pdb = File.Exists(pdbPath) ? File.ReadAllBytes(pdbPath) : null;

            Dictionary<string, object> d = new Dictionary<string, object>
            {
                { "name", asm.GetName().Name },
                { "sha256", ComputeSha256Hex(pe) },
                { "pe_base64", Convert.ToBase64String(pe) }
            };
            if (pdb != null && pdb.Length > 0)
                d["pdb_base64"] = Convert.ToBase64String(pdb);
            return d;
        }

        private static string ComputeSha256Hex(byte[] bytes)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(bytes ?? new byte[0]);
                StringBuilder hex = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++)
                    hex.Append(hash[i].ToString("x2"));
                return hex.ToString();
            }
        }
    }
}
