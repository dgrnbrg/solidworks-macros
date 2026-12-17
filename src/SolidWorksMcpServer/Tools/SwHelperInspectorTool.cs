using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Xml.Linq;
using SolidWorksMcpServer.Protocol;

namespace SolidWorksMcpServer.Tools
{
    public static class SwHelperInspectorTool
    {
        private static readonly Dictionary<string, string[]> DomainMethodMap =
            new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
            {
                {
                    "DocUi", new[]
                    {
                        "Activate", "OpenDocSilent", "SuppressUiUpdates", "SuppressDimensionInputPopup",
                        "MinimizeCefUiNoise", "SaveSilent", "Rebuild", "RebuildAll"
                    }
                },
                {
                    "Select", new[]
                    {
                        "Select", "SelectAt", "SelectRay", "SelectRayMm", "ClearSelection", "ClearSel",
                        "DeleteSelectionSafe", "FindPlanarFace", "FindPartPlanarFace",
                        "IsPlanarSolidFaceSelected", "TryResolvePlanarSolidFaceForHole",
                        "FindCylindricalFace", "SelectSketchObject"
                    }
                },
                {
                    "Sketch", new[]
                    {
                        "SketchOn", "InsertSketchSafe", "CreateLine2D",
                        "CreatePolyline2D", "CreatePolylineMm", "CreatePolylineIn",
                        "CreateCornerRectangleSafe", "CreateCenterRectangleSafe", "CreateSlot2D",
                        "ProjectModelToSketch2D", "ProjectModelMmToSketch2D",
                        "GetVisibleSketchNames", "HideSketches",
                        "GetConstrainedStatusLabel", "FullyDefineActiveSketch",
                        "NormalizeSketchRelationName", "AddSketchDimension",
                        "UpsertDimensionEquation", "BuildSketchHealthSummary"
                    }
                },
                {
                    "Feature", new[]
                    {
                        "MakeOffsetPlane", "MakeOffsetPlaneMm", "MakeOffsetPlaneIn",
                        "ExtrudeBoss", "ExtrudeBossM", "ExtrudeBossMm", "ExtrudeBossIn",
                        "ExtrudeCut", "ExtrudeCutM", "ExtrudeCutMm", "ExtrudeCutIn",
                        "FilletMm", "FilletIn", "ChamferMm", "ChamferIn",
                        "SetParam", "SetParamM", "SetParamMm", "SetParamIn",
                        "GetParam", "GetParamMm", "GetParamIn",
                        "BatchDeleteFeatures", "EditHoleWizardLocations"
                    }
                },
                {
                    "Assembly", new[]
                    {
                        "TopComponents", "AddComponent", "MakeTransform",
                        "AddMate", "AddCoincidentMate", "AddDistanceMate",
                        "AddDistanceMateMm", "AddDistanceMateIn", "AddConcentricMate",
                        "MateEntities", "MateByPrincipalPlanes", "BatchDeleteComponents",
                        "BatchDeleteMates", "BatchDeleteMatesForComponents",
                        "MoveComponentsToFolder", "SetComponentConfigurationAndDisplayState",
                        "BeginEditPartInAssembly",
                        "AddInContextRelation", "ConvertEntitiesInContext",
                        "EndEditPartInAssembly"
                    }
                }
            };

        private static Dictionary<string, string> _xmlSummaries;
        private static readonly object XmlLock = new object();

        public static void Register(McpStdioHost host)
        {
            host.RegisterTool(new McpToolDefinition
            {
                Name = "sw_inspect_helpers",
                Description = "List SwHelper C# signatures and units.",
                InputSchema = JsonHelper.Schema(new Dictionary<string, object>
                {
                    {
                        "domain",
                        JsonHelper.Prop(
                            "string",
                            "Domain.",
                            "all_names",
                            new[] { "all_names", "DocUi", "Select", "Sketch", "Feature", "Assembly" })
                    },
                    {
                        "filter",
                        JsonHelper.Prop("string", "Name/summary filter.")
                    },
                    {
                        "include_summaries",
                        JsonHelper.Prop("boolean", "Include XML summaries.")
                    }
                }),
                Handler = args => HandleInspectHelpers(args)
            });
        }

        private static McpToolResult HandleInspectHelpers(Dictionary<string, object> args)
        {
            string domain = JsonHelper.GetString(args, "domain", "all_names");
            string filter = JsonHelper.GetString(args, "filter", string.Empty).Trim();

            Dictionary<string, string> xmlDocs = LoadXmlSummaries();
            MethodInfo[] swHelperMethods = typeof(SwHelper).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly);
            MethodInfo[] sketchScopeMethods = typeof(SwSketchScope).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(m => !m.IsSpecialName)
                .ToArray();

            if (string.IsNullOrWhiteSpace(domain) || string.Equals(domain, "all_names", StringComparison.OrdinalIgnoreCase))
            {
                Dictionary<string, object> byDomain = new Dictionary<string, object>();
                HashSet<string> assigned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (KeyValuePair<string, string[]> kv in DomainMethodMap)
                {
                    List<string> names = new List<string>();
                    foreach (string mName in kv.Value)
                    {
                        assigned.Add(mName);
                        if (MatchesFilter(mName, string.Empty, filter))
                            names.Add(mName);
                    }
                    if (string.Equals(kv.Key, "Sketch", StringComparison.OrdinalIgnoreCase))
                    {
                        foreach (string sName in sketchScopeMethods.Select(m => "SwSketchScope." + m.Name).Distinct())
                        {
                            if (MatchesFilter(sName, string.Empty, filter))
                                names.Add(sName);
                        }
                    }
                    byDomain[kv.Key] = names;
                }

                List<string> other = swHelperMethods
                    .Select(m => m.Name)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Where(n => !assigned.Contains(n) && MatchesFilter(n, string.Empty, filter))
                    .OrderBy(n => n)
                    .ToList();
                if (other.Count > 0)
                    byDomain["Other"] = other;

                Dictionary<string, object> allRes = new Dictionary<string, object>
                {
                    { "domain", "all_names" },
                    { "domains", byDomain }
                };
                if (!string.IsNullOrEmpty(filter))
                    allRes["filter"] = filter;
                return McpToolResult.JsonText(allRes);
            }

            string matchedDomain = DomainMethodMap.Keys.FirstOrDefault(k => string.Equals(k, domain, StringComparison.OrdinalIgnoreCase));
            if (matchedDomain == null)
            {
                return McpToolResult.Error("Unknown domain '" + domain + "'. Valid values: all_names, DocUi, Select, Sketch, Feature, Assembly.");
            }

            HashSet<string> targetNames = new HashSet<string>(DomainMethodMap[matchedDomain], StringComparer.OrdinalIgnoreCase);
            bool includeSummaries = args != null && args.ContainsKey("include_summaries")
                ? JsonHelper.GetBool(args, "include_summaries", false)
                : !string.IsNullOrEmpty(filter);

            List<Dictionary<string, object>> entries = new List<Dictionary<string, object>>();
            List<string> compactSignatures = new List<string>();

            foreach (MethodInfo mi in swHelperMethods)
            {
                if (!targetNames.Contains(mi.Name)) continue;
                string sig = FormatSignature("SwHelper", mi);
                string summary = LookupXmlSummary(xmlDocs, mi);
                if (!MatchesFilter(mi.Name, summary + " " + sig, filter)) continue;
                compactSignatures.Add(sig);
                if (includeSummaries)
                {
                    Dictionary<string, object> entry = new Dictionary<string, object> { { "signature", sig } };
                    if (!string.IsNullOrEmpty(summary))
                        entry["summary"] = summary;
                    entries.Add(entry);
                }
            }

            if (string.Equals(matchedDomain, "Sketch", StringComparison.OrdinalIgnoreCase))
            {
                foreach (MethodInfo mi in sketchScopeMethods)
                {
                    string sig = FormatSignature("SwSketchScope", mi);
                    string summary = LookupXmlSummary(xmlDocs, mi);
                    if (!MatchesFilter("SwSketchScope." + mi.Name, summary + " " + sig, filter)) continue;
                    compactSignatures.Add(sig);
                    if (includeSummaries)
                    {
                        Dictionary<string, object> entry = new Dictionary<string, object> { { "signature", sig } };
                        if (!string.IsNullOrEmpty(summary))
                            entry["summary"] = summary;
                        entries.Add(entry);
                    }
                }
            }

            Dictionary<string, object> res = new Dictionary<string, object>
            {
                { "domain", matchedDomain },
                { "count", compactSignatures.Count }
            };
            if (includeSummaries)
                res["helpers"] = entries;
            else
                res["signatures"] = compactSignatures;
            if (!string.IsNullOrEmpty(filter))
                res["filter"] = filter;
            return McpToolResult.JsonText(res);
        }

        private static bool MatchesFilter(string name, string extra, string filter)
        {
            if (string.IsNullOrEmpty(filter)) return true;
            if (!string.IsNullOrEmpty(name) && name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
            if (!string.IsNullOrEmpty(extra) && extra.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
            return false;
        }

        internal static string FormatSignature(string ownerName, MethodInfo mi)
        {
            ParameterInfo[] ps = mi.GetParameters();
            StringBuilder sb = new StringBuilder();
            sb.Append(FormatTypeName(mi.ReturnType)).Append(' ');
            sb.Append(ownerName).Append('.').Append(mi.Name).Append('(');
            for (int i = 0; i < ps.Length; i++)
            {
                if (i > 0) sb.Append(", ");
                ParameterInfo p = ps[i];
                if (p.IsOut) sb.Append("out ");
                else if (p.ParameterType.IsByRef) sb.Append("ref ");
                Type pt = p.ParameterType.IsByRef ? p.ParameterType.GetElementType() : p.ParameterType;
                sb.Append(FormatTypeName(pt)).Append(' ').Append(p.Name);
                if ((p.Attributes & ParameterAttributes.HasDefault) != 0)
                {
                    object dv = p.DefaultValue;
                    sb.Append(" = ");
                    if (dv == null) sb.Append("null");
                    else if (dv is bool b) sb.Append(b ? "true" : "false");
                    else if (dv is string s) sb.Append("\"").Append(s).Append("\"");
                    else sb.Append(Convert.ToString(dv, System.Globalization.CultureInfo.InvariantCulture));
                }
            }
            sb.Append(')');
            return sb.ToString();
        }

        private static string FormatTypeName(Type t)
        {
            if (t == null) return "void";
            if (t == typeof(void)) return "void";
            if (t == typeof(bool)) return "bool";
            if (t == typeof(int)) return "int";
            if (t == typeof(double)) return "double";
            if (t == typeof(string)) return "string";
            if (t == typeof(object)) return "object";
            if (t.IsGenericType)
            {
                Type def = t.GetGenericTypeDefinition();
                if (def == typeof(Nullable<>))
                    return FormatTypeName(t.GetGenericArguments()[0]) + "?";
                string baseName = def.Name;
                int tick = baseName.IndexOf('`');
                if (tick > 0) baseName = baseName.Substring(0, tick);
                string args = string.Join(", ", t.GetGenericArguments().Select(FormatTypeName));
                return baseName + "<" + args + ">";
            }
            return t.Name;
        }

        private static Dictionary<string, string> LoadXmlSummaries()
        {
            lock (XmlLock)
            {
                if (_xmlSummaries != null) return _xmlSummaries;
                Dictionary<string, string> map = new Dictionary<string, string>(StringComparer.Ordinal);
                try
                {
                    string asmLoc = typeof(SwHelper).Assembly.Location;
                    string origBin = Environment.GetEnvironmentVariable("SOLIDWORKS_MCP_ORIGINAL_BIN_DIR") ?? string.Empty;
                    List<string> candidates = new List<string>
                    {
                        Path.ChangeExtension(asmLoc, ".xml"),
                        Path.Combine(Path.GetDirectoryName(asmLoc) ?? string.Empty, "SwHelper.xml")
                    };
                    if (!string.IsNullOrWhiteSpace(origBin))
                    {
                        candidates.Add(Path.Combine(origBin, "SolidWorksMcpServer.xml"));
                        candidates.Add(Path.Combine(origBin, "SwHelper.xml"));
                    }
                    string xmlPath = candidates.FirstOrDefault(File.Exists);
                    if (!string.IsNullOrEmpty(xmlPath))
                    {
                        XDocument xdoc = XDocument.Load(xmlPath);
                        foreach (XElement member in xdoc.Descendants("member"))
                        {
                            string memberName = (string)member.Attribute("name");
                            XElement summary = member.Element("summary");
                            if (!string.IsNullOrWhiteSpace(memberName) && summary != null)
                            {
                                string text = string.Join(" ", summary.Value.Split(new[] { '\r', '\n', '\t', ' ' }, StringSplitOptions.RemoveEmptyEntries));
                                map[memberName] = text;
                            }
                        }
                    }
                }
                catch { }
                _xmlSummaries = map;
                return _xmlSummaries;
            }
        }

        internal static string LookupXmlSummary(MethodInfo mi)
        {
            return LookupXmlSummary(LoadXmlSummaries(), mi);
        }

        private static string LookupXmlSummary(Dictionary<string, string> xmlDocs, MethodInfo mi)
        {
            if (xmlDocs == null || mi == null || mi.DeclaringType == null) return string.Empty;
            string prefix = "M:" + mi.DeclaringType.FullName + "." + mi.Name;
            ParameterInfo[] ps = mi.GetParameters();
            if (ps.Length == 0)
            {
                return xmlDocs.TryGetValue(prefix, out string exact) ? exact : string.Empty;
            }
            string paramList = string.Join(",", ps.Select(p => FormatXmlParamType(p.ParameterType)));
            string key = prefix + "(" + paramList + ")";
            if (xmlDocs.TryGetValue(key, out string val))
                return val;
            foreach (KeyValuePair<string, string> kv in xmlDocs)
            {
                if (kv.Key.StartsWith(prefix + "(", StringComparison.Ordinal))
                    return kv.Value;
            }
            return string.Empty;
        }

        private static string FormatXmlParamType(Type t)
        {
            if (t.IsByRef) return FormatXmlParamType(t.GetElementType()) + "@";
            if (t.IsArray) return FormatXmlParamType(t.GetElementType()) + "[]";
            if (t.IsGenericType)
            {
                string defName = t.GetGenericTypeDefinition().FullName;
                int tick = defName.IndexOf('`');
                if (tick > 0) defName = defName.Substring(0, tick);
                return defName + "{" + string.Join(",", t.GetGenericArguments().Select(FormatXmlParamType)) + "}";
            }
            return t.FullName ?? t.Name;
        }
    }
}
