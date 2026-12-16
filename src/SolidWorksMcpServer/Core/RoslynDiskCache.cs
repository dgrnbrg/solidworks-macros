using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SolidWorksMcpServer.Protocol;

namespace SolidWorksMcpServer.Core
{
    /// <summary>
    /// Persistent disk cache for Roslyn-compiled DynamicCSharpTool assemblies (.dll + .pdb)
    /// under %LOCALAPPDATA%\sw-mcp\roslyn-cache\, keyed by SHA256(SwHelper_MVID + wrappedSource).
    /// Also provides /shared VBCSCompiler invocation and background reference pre-warming.
    /// </summary>
    public static class RoslynDiskCache
    {
        private static int _prewarmStarted;

        public static string GetCacheDirectory()
        {
            string overrideDir = System.Environment.GetEnvironmentVariable("SOLIDWORKS_MCP_ROSLYN_CACHE_DIR");
            string dir = !string.IsNullOrWhiteSpace(overrideDir)
                ? overrideDir.Trim()
                : Path.Combine(
                    System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData),
                    "sw-mcp",
                    "roslyn-cache");

            if (!Directory.Exists(dir))
                Directory.CreateDirectory(dir);
            return dir;
        }

        public static string GetSwHelperMvid()
        {
            return typeof(SolidWorksMcpServer.Tools.SwHelper).Module.ModuleVersionId.ToString("N");
        }

        public static string ComputeCacheKey(string wrappedSource)
        {
            string hostFullName = typeof(RoslynDiskCache).Assembly.FullName ?? string.Empty;
            string interopFullName = typeof(ISldWorks).Assembly.FullName ?? string.Empty;
            string payload = GetSwHelperMvid() + "\n" + hostFullName + "\n" + interopFullName + "\n" + (wrappedSource ?? string.Empty);
            using (SHA256 sha = SHA256.Create())
            {
                byte[] bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(payload));
                StringBuilder hex = new StringBuilder(bytes.Length * 2);
                for (int i = 0; i < bytes.Length; i++)
                    hex.Append(bytes[i].ToString("x2"));
                return hex.ToString();
            }
        }

        public static bool TryLoad(
            string cacheKey,
            out byte[] peBytes,
            out byte[] pdbBytes,
            out Assembly loadedAssembly)
        {
            peBytes = null;
            pdbBytes = null;
            loadedAssembly = null;

            if (string.IsNullOrWhiteSpace(cacheKey))
                return false;

            try
            {
                string dir = GetCacheDirectory();
                string dllPath = Path.Combine(dir, cacheKey + ".dll");
                string pdbPath = Path.Combine(dir, cacheKey + ".pdb");
                if (!File.Exists(dllPath))
                    return false;

                peBytes = File.ReadAllBytes(dllPath);
                if (peBytes.Length == 0)
                    return false;

                pdbBytes = File.Exists(pdbPath) ? File.ReadAllBytes(pdbPath) : null;
                loadedAssembly = (pdbBytes != null && pdbBytes.Length > 0)
                    ? Assembly.Load(peBytes, pdbBytes)
                    : Assembly.Load(peBytes);

                try { File.SetLastWriteTimeUtc(dllPath, DateTime.UtcNow); } catch { }
                if (File.Exists(pdbPath))
                {
                    try { File.SetLastWriteTimeUtc(pdbPath, DateTime.UtcNow); } catch { }
                }
                return loadedAssembly != null;
            }
            catch
            {
                peBytes = null;
                pdbBytes = null;
                loadedAssembly = null;
                return false;
            }
        }

        public static void Save(string cacheKey, byte[] peBytes, byte[] pdbBytes)
        {
            if (string.IsNullOrWhiteSpace(cacheKey) || peBytes == null || peBytes.Length == 0)
                return;

            try
            {
                string dir = GetCacheDirectory();
                string dllPath = Path.Combine(dir, cacheKey + ".dll");
                string pdbPath = Path.Combine(dir, cacheKey + ".pdb");
                string tmpDll = dllPath + ".tmp." + Process.GetCurrentProcess().Id;
                File.WriteAllBytes(tmpDll, peBytes);
                if (File.Exists(dllPath))
                    File.Delete(dllPath);
                File.Move(tmpDll, dllPath);

                if (pdbBytes != null && pdbBytes.Length > 0)
                {
                    string tmpPdb = pdbPath + ".tmp." + Process.GetCurrentProcess().Id;
                    File.WriteAllBytes(tmpPdb, pdbBytes);
                    if (File.Exists(pdbPath))
                        File.Delete(pdbPath);
                    File.Move(tmpPdb, pdbPath);
                }
            }
            catch { }
        }

        public static void PruneExpired(int maxAgeDays = 7)
        {
            try
            {
                string dir = GetCacheDirectory();
                if (!Directory.Exists(dir))
                    return;

                DateTime cutoff = DateTime.UtcNow.AddDays(-Math.Max(1, maxAgeDays));
                foreach (string file in Directory.GetFiles(dir))
                {
                    try
                    {
                        DateTime lastWrite = File.GetLastWriteTimeUtc(file);
                        if (lastWrite < cutoff)
                            File.Delete(file);
                    }
                    catch { }
                }
            }
            catch { }
        }

        public static void PrewarmReferencesAsync()
        {
            if (Interlocked.CompareExchange(ref _prewarmStarted, 1, 0) != 0)
                return;

            Thread t = new Thread(() =>
            {
                try
                {
                    PruneExpired(7);
                    List<string> refs = GetDefaultReferencePaths();
                    byte[] sink = new byte[4096];
                    foreach (string path in refs)
                    {
                        try
                        {
                            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                            {
                                while (fs.Read(sink, 0, sink.Length) > 0) { }
                            }
                        }
                        catch { }
                    }
                }
                catch { }
            })
            {
                IsBackground = true,
                Name = "RoslynRefPrewarm"
            };
            t.Start();
        }

        public static List<string> GetDefaultReferencePaths()
        {
            List<string> refs = new List<string>();
            string fxDir = RuntimeEnvironment.GetRuntimeDirectory();
            foreach (string fxAsm in new[]
            {
                "mscorlib.dll",
                "System.dll",
                "System.Core.dll",
                "System.Drawing.dll",
                "System.Xml.dll",
                "System.Xml.Linq.dll",
                "Microsoft.CSharp.dll",
                "System.ValueTuple.dll",
                "netstandard.dll"
            })
            {
                string p = Path.Combine(fxDir, fxAsm);
                if (File.Exists(p))
                    refs.Add(p);
            }

            foreach (string path in new[]
            {
                typeof(ISldWorks).Assembly.Location,
                typeof(swDocumentTypes_e).Assembly.Location,
                typeof(SolidWorks.Interop.swpublished.ISwAddin).Assembly.Location,
                typeof(RoslynDiskCache).Assembly.Location,
                typeof(SolidWorks3DPrintDFMAddin.SwAddin).Assembly.Location,
                typeof(SolidWorksJoineryAddin.SwAddin).Assembly.Location
            })
            {
                if (!string.IsNullOrWhiteSpace(path) && File.Exists(path) && !refs.Contains(path))
                    refs.Add(path);
            }
            return refs;
        }

        public static string FindRoslynCscPath()
        {
            string[] candidates =
            {
                @"C:\Program Files\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\Roslyn\csc.exe",
                @"C:\Program Files\Microsoft Visual Studio\2022\Professional\MSBuild\Current\Bin\Roslyn\csc.exe",
                @"C:\Program Files\Microsoft Visual Studio\2022\Enterprise\MSBuild\Current\Bin\Roslyn\csc.exe",
                @"C:\Program Files\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\Roslyn\csc.exe",
                @"C:\Program Files (x86)\Microsoft Visual Studio\2019\BuildTools\MSBuild\Current\Bin\Roslyn\csc.exe",
                @"C:\Program Files (x86)\Microsoft Visual Studio\2019\Community\MSBuild\Current\Bin\Roslyn\csc.exe",
                @"C:\Program Files (x86)\Microsoft Visual Studio\2019\Professional\MSBuild\Current\Bin\Roslyn\csc.exe",
                @"C:\Program Files (x86)\Microsoft Visual Studio\2019\Enterprise\MSBuild\Current\Bin\Roslyn\csc.exe"
            };
            foreach (string path in candidates)
            {
                if (File.Exists(path))
                    return path;
            }
            return null;
        }

        public static bool TryCompileWithSharedRoslyn(
            string wrappedSource,
            IEnumerable<string> referencePaths,
            out byte[] peBytes,
            out byte[] pdbBytes,
            out List<string> errors,
            out bool hasCs0161)
        {
            peBytes = null;
            pdbBytes = null;
            errors = new List<string>();
            hasCs0161 = false;

            string cscPath = FindRoslynCscPath();
            if (string.IsNullOrEmpty(cscPath))
                return false;

            string workDir = Path.Combine(Path.GetTempPath(), "sw_mcp_cs_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(workDir);
            string csPath = Path.Combine(workDir, "DynamicSwScript.cs");
            string rspPath = Path.Combine(workDir, "compile.rsp");
            string dllPath = Path.Combine(workDir, "DynamicSwScript_" + Guid.NewGuid().ToString("N") + ".dll");
            string pdbPath = Path.ChangeExtension(dllPath, ".pdb");

            try
            {
                File.WriteAllText(csPath, wrappedSource ?? string.Empty, new UTF8Encoding(false));
                StringBuilder rsp = new StringBuilder();
                rsp.AppendLine("/nologo");
                rsp.AppendLine("/utf8output");
                rsp.AppendLine("/target:library");
                rsp.AppendLine("/langversion:latest");
                rsp.AppendLine("/platform:x64");
                rsp.AppendLine("/nostdlib+");
                rsp.AppendLine("/debug:pdbonly");
                if (referencePaths != null)
                {
                    foreach (string r in referencePaths)
                    {
                        if (!string.IsNullOrWhiteSpace(r))
                            rsp.AppendLine("\"/r:" + r + "\"");
                    }
                }
                rsp.AppendLine("\"/pdb:" + pdbPath + "\"");
                rsp.AppendLine("\"/out:" + dllPath + "\"");
                rsp.AppendLine("\"" + csPath + "\"");
                File.WriteAllText(rspPath, rsp.ToString(), new UTF8Encoding(false));

                ProcessStartInfo psi = new ProcessStartInfo(cscPath, "/shared @\"" + rspPath + "\"")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                };

                using (Process proc = Process.Start(psi))
                {
                    string stdout = proc.StandardOutput.ReadToEnd();
                    string stderr = proc.StandardError.ReadToEnd();
                    if (!proc.WaitForExit(15000))
                    {
                        try { proc.Kill(); } catch { }
                        errors.Add("Roslyn csc.exe timed out after 15s.");
                        return false;
                    }

                    if (proc.ExitCode != 0 || !File.Exists(dllPath))
                    {
                        string combined = (stdout + "\n" + stderr).Trim();
                        foreach (string rawLine in combined.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                        {
                            string line = rawLine.Trim();
                            if (line.Contains("CS0161")) hasCs0161 = true;
                            if (line.IndexOf(": error ", StringComparison.OrdinalIgnoreCase) >= 0)
                                errors.Add(line);
                        }
                        if (errors.Count == 0 && !string.IsNullOrWhiteSpace(combined))
                            errors.Add(combined);
                        return false;
                    }

                    peBytes = File.ReadAllBytes(dllPath);
                    pdbBytes = File.Exists(pdbPath) ? File.ReadAllBytes(pdbPath) : null;
                    return peBytes != null && peBytes.Length > 0;
                }
            }
            finally
            {
                try { Directory.Delete(workDir, true); } catch { }
            }
        }
    }
}
