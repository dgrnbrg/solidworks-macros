using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Text;
using System.Threading;
using SolidWorksMcpServer.Protocol;

namespace SolidWorksMcpServer.Core
{
    /// <summary>
    /// Isolates SOLIDWORKS COM / Roslyn execution in a supervised --worker child process.
    /// Metadata requests (initialize, ping, tools/list, notifications) run in-process (&lt;1ms)
    /// with zero COM involvement. If a COM or native fault kills the worker process, the
    /// supervisor logs the crash to %APPDATA%\SolidWorksMcpServer\crash_journal.jsonl,
    /// returns a structured error to the MCP client, and auto-respawns a fresh worker on the
    /// next tool call without dropping the MCP stdio connection.
    /// </summary>
    public static class McpSupervisorHost
    {
        private const string ShutdownCommand = "@@SHUTDOWN@@";
        private const string ShutdownAck = "@@SHUTDOWN_ACK@@";
        private static long _daemonSeq;
        private static readonly string SupervisorStartupFingerprint =
            ComputeBinFingerprint(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location));

        private sealed class WorkerSession : IDisposable
        {
            public Process Process;
            public NamedPipeClientStream PipeClient;
            public StreamWriter PipeWriter;
            public StreamReader PipeReader;
            public Thread StderrThread;
            public string Fingerprint;
            public string PipeName;
            private readonly object _stderrLock = new object();
            private readonly List<string> _stderrRing = new List<string>();
            private bool _disposed;

            public void AppendStderr(string line)
            {
                if (string.IsNullOrEmpty(line)) return;
                lock (_stderrLock)
                {
                    _stderrRing.Add(line);
                    if (_stderrRing.Count > 40)
                        _stderrRing.RemoveAt(0);
                }
            }

            public List<string> SnapshotStderr()
            {
                lock (_stderrLock)
                {
                    return new List<string>(_stderrRing);
                }
            }

            public void GracefulDrainAndDispose()
            {
                if (_disposed) return;
                try
                {
                    if (PipeWriter != null && Process != null && !Process.HasExited)
                    {
                        PipeWriter.WriteLine(ShutdownCommand);
                        PipeWriter.Flush();
                        Process.WaitForExit(800);
                    }
                }
                catch { }
                Dispose();
            }

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                try { PipeWriter?.Close(); } catch { }
                try { PipeReader?.Close(); } catch { }
                try { PipeClient?.Close(); } catch { }
                if (Process != null)
                {
                    try
                    {
                        if (!Process.HasExited)
                        {
                            if (!Process.WaitForExit(400))
                            {
                                Process.Kill();
                                Process.WaitForExit(500);
                            }
                        }
                    }
                    catch { }
                    try { Process.Dispose(); } catch { }
                }
            }
        }

        public static void RunWorkerDaemon(McpStdioHost host, string pipeName)
        {
            if (host == null) throw new ArgumentNullException("host");
            if (string.IsNullOrWhiteSpace(pipeName))
                throw new ArgumentException("Pipe name is required for --worker-daemon.", "pipeName");

            RoslynDiskCache.PrewarmReferencesAsync();

            UTF8Encoding utf8NoBom = new UTF8Encoding(false);
            using (NamedPipeServerStream pipeServer = new NamedPipeServerStream(
                pipeName,
                PipeDirection.InOut,
                1,
                PipeTransmissionMode.Byte,
                PipeOptions.None))
            {
                pipeServer.WaitForConnection();
                using (StreamReader reader = new StreamReader(pipeServer, utf8NoBom))
                using (StreamWriter writer = new StreamWriter(pipeServer, utf8NoBom) { AutoFlush = true })
                {
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        if (string.IsNullOrWhiteSpace(line))
                            continue;
                        if (string.Equals(line, ShutdownCommand, StringComparison.Ordinal))
                        {
                            writer.WriteLine(ShutdownAck);
                            writer.Flush();
                            break;
                        }

                        string response = host.ProcessRawLine(line);
                        if (!string.IsNullOrEmpty(response))
                            writer.WriteLine(response);
                        else
                            writer.WriteLine(string.Empty);
                    }
                }
            }
        }

        internal static string GetCrashJournalPath()
        {
            string overrideDir = System.Environment.GetEnvironmentVariable("SOLIDWORKS_MCP_CRASH_JOURNAL_DIR");
            if (!string.IsNullOrWhiteSpace(overrideDir))
            {
                if (!Directory.Exists(overrideDir))
                    Directory.CreateDirectory(overrideDir);
                return Path.Combine(overrideDir, "crash_journal.jsonl");
            }

            string dir = Path.Combine(
                System.Environment.GetFolderPath(System.Environment.SpecialFolder.ApplicationData),
                "SolidWorksMcpServer");
            try
            {
                if (!Directory.Exists(dir))
                    Directory.CreateDirectory(dir);
                return Path.Combine(dir, "crash_journal.jsonl");
            }
            catch
            {
                string fallbackDir = Path.Combine(Path.GetTempPath(), "SolidWorksMcpServer");
                if (!Directory.Exists(fallbackDir))
                    Directory.CreateDirectory(fallbackDir);
                return Path.Combine(fallbackDir, "crash_journal.jsonl");
            }
        }

        public static void Run(McpStdioHost localMetadataHost)
        {
            Console.InputEncoding = new UTF8Encoding(false);
            Console.OutputEncoding = new UTF8Encoding(false);

            WorkerSession worker = null;
            try
            {
                using (StreamReader reader = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false)))
                using (StreamWriter writer = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true })
                {
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        if (string.IsNullOrWhiteSpace(line))
                            continue;

                        string response = DispatchSupervisorLine(line, localMetadataHost, ref worker);
                        if (!string.IsNullOrEmpty(response))
                            writer.WriteLine(response);
                    }
                }
            }
            finally
            {
                if (worker != null)
                {
                    worker.Dispose();
                    worker = null;
                }
            }
        }

        private static string DispatchSupervisorLine(string rawJson, McpStdioHost metadataHost, ref WorkerSession worker)
        {
            object id = null;
            string method = string.Empty;
            Dictionary<string, object> paramsDict = null;

            try
            {
                Dictionary<string, object> req = JsonHelper.DeserializeDict(rawJson);
                req.TryGetValue("id", out id);
                method = JsonHelper.GetString(req, "method", string.Empty);
                paramsDict = JsonHelper.GetDict(req, "params");
            }
            catch (Exception ex)
            {
                McpStdioHost.Log("Supervisor JSON parse error: " + ex.Message);
                return metadataHost.ProcessRawLine(rawJson);
            }

            if (id == null ||
                string.IsNullOrEmpty(method) ||
                !string.Equals(method, "tools/call", StringComparison.Ordinal))
            {
                return metadataHost.ProcessRawLine(rawJson);
            }

            string toolName = paramsDict != null ? JsonHelper.GetString(paramsDict, "name", string.Empty) : string.Empty;
            Dictionary<string, object> toolArgs = paramsDict != null ? JsonHelper.GetDict(paramsDict, "arguments") : null;
            string argsPreview = BuildArgsPreview(toolArgs);

            if (string.Equals(toolName, "sw_connect_status", StringComparison.OrdinalIgnoreCase))
            {
                string lockAction = toolArgs != null
                    ? (JsonHelper.GetString(toolArgs, "lock_action", "status") ?? "status").Trim().ToLowerInvariant()
                    : "status";
                bool abortWorker = toolArgs == null || JsonHelper.GetBool(toolArgs, "abort_running_worker", true);
                bool mutatesSw = toolArgs != null &&
                    (JsonHelper.GetBool(toolArgs, "launch_if_closed", false) ||
                     JsonHelper.GetBool(toolArgs, "restart_if_running", false));

                if ((lockAction == "force_unlock" || lockAction == "force_claim") && abortWorker && worker != null && !IsWorkerDead(worker))
                {
                    worker.Dispose();
                    worker = null;
                }

                if ((lockAction == "release" || lockAction == "force_unlock") && !mutatesSw)
                {
                    string agentId = toolArgs != null ? JsonHelper.GetString(toolArgs, "agent_id") : null;
                    SwSessionLockManager.Release(
                        agentId,
                        force: lockAction == "force_unlock",
                        abortRunningWorker: abortWorker,
                        out Dictionary<string, object> relRes,
                        out bool relErr);
                    return McpStdioHost.MakeToolCallResultJson(id, McpToolResult.JsonText(relRes, isError: relErr));
                }
            }

            // Hot-swap daemon if bin/ fingerprint changed (<1 ms check), or spawn if dead.
            string currentFp = ComputeBinFingerprint(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location));
            if (string.Equals(toolName, "sw_inspect_helpers", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(currentFp, SupervisorStartupFingerprint, StringComparison.Ordinal))
            {
                return metadataHost.ProcessRawLine(rawJson);
            }

            if (worker == null || IsWorkerDead(worker))
            {
                worker?.Dispose();
                worker = SpawnWorker(currentFp);
            }
            else if (!string.Equals(worker.Fingerprint, currentFp, StringComparison.Ordinal))
            {
                McpStdioHost.Log("Supervisor detected bin/ update (" + worker.Fingerprint + " -> " + currentFp + "); draining old shadow daemon and spawning fresh daemon.");
                worker.GracefulDrainAndDispose();
                worker = SpawnWorker(currentFp);
            }

            try
            {
                worker.PipeWriter.WriteLine(rawJson);
                worker.PipeWriter.Flush();
            }
            catch (Exception writeEx)
            {
                McpStdioHost.Log("Supervisor failed writing to dead daemon before '" + toolName + "': " + writeEx.Message + "; respawning.");
                worker.Dispose();
                worker = SpawnWorker(currentFp);
                worker.PipeWriter.WriteLine(rawJson);
                worker.PipeWriter.Flush();
            }

            string outLine = worker.PipeReader.ReadLine();
            if (outLine != null)
            {
                return outLine;
            }

            // Worker stdout reached EOF cleanly or via crash without writing our framed response!
            int crashedPid = 0;
            int exitCode = -1;
            try
            {
                if (worker.Process != null)
                    crashedPid = worker.Process.Id;
                if (!worker.Process.HasExited)
                    worker.Process.WaitForExit(500);
                if (worker.Process.HasExited)
                    exitCode = worker.Process.ExitCode;
            }
            catch { }

            // Briefly allow background stderr reader thread to flush last lines
            try { worker.StderrThread?.Join(150); } catch { }
            List<string> stderrTail = worker.SnapshotStderr();

            worker.Dispose();
            worker = null;

            string exitHex = "0x" + unchecked((uint)exitCode).ToString("X8", CultureInfo.InvariantCulture);
            SwSessionLockManager.NotifyWorkerCrashed(crashedPid, toolName, exitHex);
            List<string> swJournalTail = ExtractRecentSwJournalCrashTail();
            string journalPath = RecordCrashEvent(toolName, argsPreview, exitCode, exitHex, stderrTail, swJournalTail);

            McpToolResult errRes = McpToolResult.Error(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "SolidWorksMcpServer worker terminated unexpectedly during '{0}' (exit {1}, {2}) and self-recovered. The MCP server connection remains alive (no plugin reload needed); inspect crash_journal_path before retrying the failing API pattern.",
                    toolName, exitCode, exitHex),
                new Dictionary<string, object>
                {
                    { "worker_recovered", true },
                    { "tool_name", toolName },
                    { "exit_code", exitCode },
                    { "exit_code_hex", exitHex },
                    { "crash_journal_path", journalPath },
                    { "arguments_preview", argsPreview },
                    { "stderr_tail", stderrTail },
                    { "sw_journal_tail", swJournalTail }
                });

            return McpStdioHost.MakeToolCallResultJson(id, errRes);
        }

        private static bool IsWorkerDead(WorkerSession worker)
        {
            if (worker == null || worker.Process == null) return true;
            try { return worker.Process.HasExited; }
            catch { return true; }
        }

        private static string ComputeBinFingerprint(string binDir)
        {
            if (string.IsNullOrEmpty(binDir) || !Directory.Exists(binDir))
                return "unknown";

            long maxTicks = 0;
            long totalBytes = 0;
            int count = 0;
            DirectoryInfo di = new DirectoryInfo(binDir);
            foreach (FileInfo fi in di.GetFiles())
            {
                string ext = fi.Extension;
                if (!string.Equals(ext, ".dll", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(ext, ".exe", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                count++;
                totalBytes += fi.Length;
                long ticks = fi.LastWriteTimeUtc.Ticks;
                if (ticks > maxTicks)
                    maxTicks = ticks;
            }
            return maxTicks.ToString("x", CultureInfo.InvariantCulture) + "_" +
                   count.ToString(CultureInfo.InvariantCulture) + "_" +
                   totalBytes.ToString("x", CultureInfo.InvariantCulture);
        }

        private static string PrepareShadowDirectory(string binDir, string fingerprint)
        {
            string shadowRoot = Path.Combine(Path.GetTempPath(), "sw-mcp-shadow");
            string shadowDir = Path.Combine(shadowRoot, fingerprint);
            string shadowExe = Path.Combine(shadowDir, Path.GetFileName(Assembly.GetExecutingAssembly().Location));

            if (!File.Exists(shadowExe))
            {
                Directory.CreateDirectory(shadowDir);
                foreach (FileInfo fi in new DirectoryInfo(binDir).GetFiles())
                {
                    string ext = fi.Extension;
                    if (string.Equals(ext, ".exe", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(ext, ".dll", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(ext, ".pdb", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(ext, ".xml", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(ext, ".config", StringComparison.OrdinalIgnoreCase))
                    {
                        string dest = Path.Combine(shadowDir, fi.Name);
                        File.Copy(fi.FullName, dest, true);
                    }
                }
            }

            PruneStaleShadowDirectoriesBestEffort(shadowRoot, shadowDir);
            return shadowExe;
        }

        private static void PruneStaleShadowDirectoriesBestEffort(string shadowRoot, string activeShadowDir)
        {
            try
            {
                if (!Directory.Exists(shadowRoot))
                    return;
                DateTime cutoff = DateTime.UtcNow.AddHours(-24);
                foreach (string dir in Directory.GetDirectories(shadowRoot))
                {
                    if (string.Equals(dir, activeShadowDir, StringComparison.OrdinalIgnoreCase))
                        continue;
                    try
                    {
                        if (Directory.GetLastWriteTimeUtc(dir) < cutoff)
                            Directory.Delete(dir, true);
                    }
                    catch { }
                }
            }
            catch { }
        }

        private static WorkerSession SpawnWorker(string fingerprint)
        {
            string originalExe = Assembly.GetExecutingAssembly().Location;
            string binDir = Path.GetDirectoryName(originalExe);
            string shadowExe = PrepareShadowDirectory(binDir, fingerprint);

            int supPid = Process.GetCurrentProcess().Id;
            long seq = Interlocked.Increment(ref _daemonSeq);
            string pipeName = "sw-mcp-worker-" + supPid.ToString(CultureInfo.InvariantCulture) + "-" + seq.ToString(CultureInfo.InvariantCulture);
            UTF8Encoding utf8NoBom = new UTF8Encoding(false);

            ProcessStartInfo psi = new ProcessStartInfo
            {
                FileName = shadowExe,
                Arguments = "--worker-daemon --pipe \"" + pipeName + "\"",
                WorkingDirectory = Path.GetDirectoryName(shadowExe),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = false,
                RedirectStandardOutput = false,
                RedirectStandardError = true,
                StandardErrorEncoding = utf8NoBom
            };
            psi.EnvironmentVariables["SOLIDWORKS_MCP_SUPERVISOR_PID"] = supPid.ToString(CultureInfo.InvariantCulture);
            psi.EnvironmentVariables["SOLIDWORKS_MCP_ORIGINAL_BIN_DIR"] = binDir;

            Process proc = new Process { StartInfo = psi };
            if (!proc.Start())
                throw new InvalidOperationException("Failed to start SolidWorksMcpServer --worker-daemon subprocess.");

            NamedPipeClientStream pipeClient = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut);
            try
            {
                pipeClient.Connect(10000);
            }
            catch
            {
                try { pipeClient.Dispose(); } catch { }
                try { if (!proc.HasExited) proc.Kill(); } catch { }
                proc.Dispose();
                throw;
            }

            WorkerSession session = new WorkerSession
            {
                Process = proc,
                PipeClient = pipeClient,
                PipeWriter = new StreamWriter(pipeClient, utf8NoBom) { AutoFlush = true },
                PipeReader = new StreamReader(pipeClient, utf8NoBom),
                Fingerprint = fingerprint,
                PipeName = pipeName
            };

            Thread errThread = new Thread(() =>
            {
                try
                {
                    string errLine;
                    while ((errLine = proc.StandardError.ReadLine()) != null)
                        session.AppendStderr(errLine);
                }
                catch { }
            })
            {
                IsBackground = true,
                Name = "McpWorkerStderrDrain"
            };
            errThread.Start();
            session.StderrThread = errThread;

            McpStdioHost.Log("Supervisor spawned shadow --worker-daemon PID=" + proc.Id + " pipe=" + pipeName + " fp=" + fingerprint);
            return session;
        }

        internal static string BuildArgsPreview(Dictionary<string, object> toolArgs, int maxLen = 4000)
        {
            if (toolArgs == null || toolArgs.Count == 0) return "{}";
            try
            {
                string raw = JsonHelper.Serialize(toolArgs);
                return raw.Length <= maxLen ? raw : (raw.Substring(0, maxLen) + "...");
            }
            catch
            {
                return "{}";
            }
        }

        private static string[] ReadTailLinesSafe(string path, int maxLines)
        {
            List<string> lines = new List<string>();
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (StreamReader sr = new StreamReader(fs, Encoding.Default, true))
            {
                string line;
                while ((line = sr.ReadLine()) != null)
                {
                    lines.Add(line);
                    if (lines.Count > maxLines)
                        lines.RemoveAt(0);
                }
            }
            return lines.ToArray();
        }

        internal static List<string> ExtractRecentSwJournalCrashTail(int maxLines = 40)
        {
            List<string> result = new List<string>();
            if (SwComExecutionGate.IsOfflineTestMode())
                return result;
            try
            {
                string appData = System.Environment.GetFolderPath(System.Environment.SpecialFolder.ApplicationData);
                string swRoot = Path.Combine(appData, "SolidWorks");
                if (!Directory.Exists(swRoot))
                    return result;

                List<FileInfo> candidates = new List<FileInfo>();
                foreach (string dir in Directory.GetDirectories(swRoot, "SOLIDWORKS *"))
                {
                    foreach (string fname in new[] { "swxJRNL.swj", "swxJRNL.BAK" })
                    {
                        string p = Path.Combine(dir, fname);
                        if (File.Exists(p))
                            candidates.Add(new FileInfo(p));
                    }
                }
                if (candidates.Count == 0)
                    return result;

                candidates.Sort((a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
                FileInfo chosen = null;
                foreach (FileInfo fi in candidates)
                {
                    if ((DateTime.UtcNow - fi.LastWriteTimeUtc).TotalHours > 12)
                        continue;
                    string[] probeLines = ReadTailLinesSafe(fi.FullName, 120);
                    for (int i = 0; i < probeLines.Length; i++)
                    {
                        if (probeLines[i].IndexOf("stack trace for this error", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            chosen = fi;
                            break;
                        }
                    }
                    if (chosen != null)
                        break;
                }
                if (chosen == null)
                    chosen = candidates[0];

                string[] tail = ReadTailLinesSafe(chosen.FullName, Math.Max(40, maxLines * 2));
                int stackIdx = -1;
                for (int i = tail.Length - 1; i >= 0; i--)
                {
                    if (tail[i].IndexOf("stack trace for this error", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        stackIdx = i;
                        break;
                    }
                }

                result.Add("[" + chosen.FullName + " @ " + chosen.LastWriteTimeUtc.ToString("o", CultureInfo.InvariantCulture) + "]");
                if (stackIdx >= 0)
                {
                    int ctxStart = Math.Max(0, stackIdx - 12);
                    for (int i = ctxStart; i < tail.Length; i++)
                    {
                        string line = tail[i];
                        if (!string.IsNullOrWhiteSpace(line))
                            result.Add(line);
                    }
                }
                else
                {
                    int start = Math.Max(0, tail.Length - maxLines);
                    for (int i = start; i < tail.Length; i++)
                    {
                        string line = tail[i];
                        if (!string.IsNullOrWhiteSpace(line))
                            result.Add(line);
                    }
                }
            }
            catch { }
            return result;
        }

        internal static string RecordCrashEvent(
            string toolName,
            string argsPreview,
            int exitCode,
            string exitHex,
            List<string> stderrTail,
            List<string> swJournalTail = null)
        {
            string journalPath = GetCrashJournalPath();
            try
            {
                Dictionary<string, object> entry = new Dictionary<string, object>
                {
                    { "timestamp_utc", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture) },
                    { "tool_name", toolName },
                    { "exit_code", exitCode },
                    { "exit_code_hex", exitHex },
                    { "arguments_preview", argsPreview },
                    { "stderr_tail", stderrTail ?? new List<string>() },
                    { "sw_journal_tail", swJournalTail ?? new List<string>() }
                };
                string jsonLine = JsonHelper.Serialize(entry);
                try
                {
                    File.AppendAllText(journalPath, jsonLine + System.Environment.NewLine, new UTF8Encoding(false));
                }
                catch
                {
                    string fallbackDir = Path.Combine(Path.GetTempPath(), "SolidWorksMcpServer");
                    if (!Directory.Exists(fallbackDir))
                        Directory.CreateDirectory(fallbackDir);
                    journalPath = Path.Combine(fallbackDir, "crash_journal.jsonl");
                    File.AppendAllText(journalPath, jsonLine + System.Environment.NewLine, new UTF8Encoding(false));
                }
                McpStdioHost.Log("Worker crash recovered (" + exitHex + " in " + toolName + ") -> " + journalPath);
            }
            catch (Exception ex)
            {
                McpStdioHost.Log("Failed to append crash_journal.jsonl: " + ex.Message);
            }
            return journalPath;
        }

        public static object ReadCrashJournalSummary(int maxRecent = 5)
        {
            string journalPath = GetCrashJournalPath();
            if (!File.Exists(journalPath))
            {
                string fallback = Path.Combine(Path.GetTempPath(), "SolidWorksMcpServer", "crash_journal.jsonl");
                if (File.Exists(fallback))
                    journalPath = fallback;
                else
                    return null;
            }

            try
            {
                string[] lines = File.ReadAllLines(journalPath, new UTF8Encoding(false));
                if (lines.Length == 0)
                    return null;

                List<object> recent = new List<object>();
                int start = Math.Max(0, lines.Length - Math.Max(1, maxRecent));
                for (int i = lines.Length - 1; i >= start; i--)
                {
                    string l = (lines[i] ?? string.Empty).Trim();
                    if (string.IsNullOrEmpty(l)) continue;
                    try { recent.Add(JsonHelper.DeserializeDict(l)); }
                    catch { recent.Add(l); }
                }

                return new
                {
                    crash_journal_path = journalPath,
                    total_recorded_crashes = lines.Length,
                    recent_crashes = recent
                };
            }
            catch
            {
                return null;
            }
        }
    }
}
