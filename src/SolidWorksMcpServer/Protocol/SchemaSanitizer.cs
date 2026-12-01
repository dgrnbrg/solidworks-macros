using System;
using System.Collections;
using System.Collections.Generic;

namespace SolidWorksMcpServer.Protocol
{
    /// <summary>
    /// Post-processes tool input schemas for tools/list to strip redundant metadata
    /// and collapse nullable wrappers.
    /// </summary>
    public static class SchemaSanitizer
    {
        public static Dictionary<string, object> SanitizeInputSchema(string toolName, Dictionary<string, object> schema)
        {
            if (schema == null)
                return JsonHelper.Schema(null);

            Dictionary<string, object> sanitized = SanitizeNode(schema) as Dictionary<string, object>;
            if (sanitized == null)
                return JsonHelper.Schema(null);

            if (!string.Equals(toolName, "sw_connect_status", StringComparison.OrdinalIgnoreCase))
            {
                if (sanitized.TryGetValue("properties", out object propsObj) &&
                    propsObj is Dictionary<string, object> props)
                {
                    props.Remove("agent_id");
                }

                if (sanitized.TryGetValue("required", out object reqObj) && reqObj is IEnumerable reqEnum && !(reqObj is string))
                {
                    List<string> filteredReq = new List<string>();
                    foreach (object item in reqEnum)
                    {
                        string s = item as string;
                        if (!string.IsNullOrEmpty(s) && !string.Equals(s, "agent_id", StringComparison.OrdinalIgnoreCase))
                            filteredReq.Add(s);
                    }
                    if (filteredReq.Count > 0)
                        sanitized["required"] = filteredReq.ToArray();
                    else
                        sanitized.Remove("required");
                }
            }

            return sanitized;
        }

        private static object SanitizeNode(object node)
        {
            if (node == null)
                return null;

            if (node is IDictionary<string, object> dict)
            {
                Dictionary<string, object> result = new Dictionary<string, object>(StringComparer.Ordinal);
                foreach (KeyValuePair<string, object> kv in dict)
                {
                    if (string.Equals(kv.Key, "title", StringComparison.Ordinal) ||
                        string.Equals(kv.Key, "$comment", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (string.Equals(kv.Key, "default", StringComparison.Ordinal) && kv.Value == null)
                    {
                        continue;
                    }

                    result[kv.Key] = SanitizeNode(kv.Value);
                }

                CollapseNullableAnyOf(result);
                return result;
            }

            if (node is string || node.GetType().IsPrimitive || node is decimal)
                return node;

            if (node is string[] strArr)
                return strArr;

            if (node is IEnumerable enumerable)
            {
                List<object> list = new List<object>();
                foreach (object item in enumerable)
                    list.Add(SanitizeNode(item));
                return list;
            }

            return node;
        }

        private static void CollapseNullableAnyOf(Dictionary<string, object> schemaDict)
        {
            if (!schemaDict.TryGetValue("anyOf", out object anyOfObj))
                return;

            List<object> branches = JsonHelper.AsObjectList(anyOfObj);
            if (branches.Count != 2)
                return;

            Dictionary<string, object> nonNullBranch = null;
            bool hasNullBranch = false;

            foreach (object branch in branches)
            {
                if (branch is Dictionary<string, object> bDict && IsNullTypeSchema(bDict))
                {
                    hasNullBranch = true;
                }
                else if (branch is Dictionary<string, object> otherDict)
                {
                    nonNullBranch = otherDict;
                }
            }

            if (!hasNullBranch || nonNullBranch == null)
                return;

            schemaDict.Remove("anyOf");
            foreach (KeyValuePair<string, object> kv in nonNullBranch)
            {
                if (!schemaDict.ContainsKey(kv.Key))
                    schemaDict[kv.Key] = kv.Value;
            }
        }

        private static bool IsNullTypeSchema(Dictionary<string, object> dict)
        {
            if (dict == null || dict.Count != 1)
                return false;
            return dict.TryGetValue("type", out object typeVal) &&
                   string.Equals(typeVal as string, "null", StringComparison.Ordinal);
        }
    }
}
