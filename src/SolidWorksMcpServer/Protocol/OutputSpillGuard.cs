using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace SolidWorksMcpServer.Protocol
{
    public static class OutputSpillGuard
    {
        public const int DefaultSpillThresholdBytes = 2048;

        public static int GetThresholdBytes()
        {
            string raw = Environment.GetEnvironmentVariable("SW_MCP_SPILL_BYTES");
            if (!string.IsNullOrWhiteSpace(raw) &&
                int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) &&
                parsed > 0)
            {
                return parsed;
            }
            return DefaultSpillThresholdBytes;
        }

        public static string Apply(string toolName, string json)
        {
            if (string.IsNullOrEmpty(json))
                return json;

            int threshold = GetThresholdBytes();
            if (string.Equals(toolName, "sw_inspect_helpers", StringComparison.OrdinalIgnoreCase) &&
                string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SW_MCP_SPILL_BYTES")))
            {
                threshold = 8192;
            }
            if (json.Length <= threshold)
                return json;

            try
            {
                string scratchDir = Path.Combine(Path.GetTempPath(), "sw-mcp-scratch");
                if (!Directory.Exists(scratchDir))
                    Directory.CreateDirectory(scratchDir);

                PruneStaleFiles(scratchDir, TimeSpan.FromHours(24));

                string safeTool = SanitizeFileSegment(toolName);
                string stamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
                string rand4 = Guid.NewGuid().ToString("N").Substring(0, 4);
                string fileName = string.Format(CultureInfo.InvariantCulture, "{0}_{1}_{2}.json", safeTool, stamp, rand4);
                string fullPath = Path.Combine(scratchDir, fileName);

                File.WriteAllText(fullPath, json, new UTF8Encoding(false));

                int fullBytes = Encoding.UTF8.GetByteCount(json);
                int lineCount = CountLines(json);
                string summary = BuildCompactSummary(toolName, json, fullBytes, threshold);
                string preview = json.Length > 240 ? json.Substring(0, 240) + "..." : json;

                Dictionary<string, object> envelope = new Dictionary<string, object>
                {
                    { "spilled", true },
                    { "saved_full_output_path", fullPath },
                    { "full_bytes", fullBytes },
                    { "line_count", lineCount },
                    { "summary", summary },
                    { "preview", preview }
                };

                return JsonHelper.Serialize(envelope);
            }
            catch
            {
                return json;
            }
        }

        private static void PruneStaleFiles(string dir, TimeSpan maxAge)
        {
            try
            {
                DateTime cutoff = DateTime.UtcNow - maxAge;
                string[] files = Directory.GetFiles(dir, "*.json");
                foreach (string file in files)
                {
                    try
                    {
                        if (File.GetLastWriteTimeUtc(file) < cutoff)
                            File.Delete(file);
                    }
                    catch { }
                }
            }
            catch { }
        }

        private static string SanitizeFileSegment(string toolName)
        {
            if (string.IsNullOrWhiteSpace(toolName))
                return "tool";
            StringBuilder sb = new StringBuilder(toolName.Length);
            foreach (char c in toolName.Trim())
            {
                if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_' || c == '-')
                    sb.Append(c);
                else
                    sb.Append('_');
            }
            return sb.Length > 0 ? sb.ToString() : "tool";
        }

        private static int CountLines(string text)
        {
            if (string.IsNullOrEmpty(text))
                return 0;
            int count = 1;
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] == '\n')
                    count++;
            }
            return count;
        }

        private static string BuildCompactSummary(string toolName, string json, int fullBytes, int threshold)
        {
            try
            {
                Dictionary<string, object> parsed = JsonHelper.DeserializeDict(json);
                if (parsed != null && parsed.Count > 0)
                {
                    List<string> parts = new List<string>();
                    foreach (KeyValuePair<string, object> kv in parsed)
                    {
                        if (parts.Count >= 6)
                            break;
                        if (kv.Value == null)
                            continue;
                        if (kv.Value is bool || kv.Value is int || kv.Value is long || kv.Value is double)
                        {
                            parts.Add(kv.Key + "=" + Convert.ToString(kv.Value, CultureInfo.InvariantCulture));
                        }
                        else if (kv.Value is string s)
                        {
                            string clipped = s.Length > 48 ? s.Substring(0, 48) + "..." : s;
                            parts.Add(kv.Key + "=" + clipped);
                        }
                        else if (kv.Value is ICollection col)
                        {
                            parts.Add(kv.Key + "[" + col.Count + "]");
                        }
                    }
                    if (parts.Count > 0)
                    {
                        return string.Format(
                            CultureInfo.InvariantCulture,
                            "{0} ({1} bytes > {2}): {3}",
                            string.IsNullOrEmpty(toolName) ? "output" : toolName,
                            fullBytes,
                            threshold,
                            string.Join(", ", parts.ToArray()));
                    }
                }
            }
            catch { }

            return string.Format(
                CultureInfo.InvariantCulture,
                "{0} output ({1} bytes) exceeded {2}-byte limit; read saved_full_output_path.",
                string.IsNullOrEmpty(toolName) ? "Tool" : toolName,
                fullBytes,
                threshold);
        }
    }
}
