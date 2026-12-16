using System;
using System.CodeDom.Compiler;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CSharp;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SolidWorksMcpServer.Core;
using SolidWorksMcpServer.Protocol;

namespace SolidWorksMcpServer.Tools
{
    public static class DynamicCSharpTool
    {
        private class CachedCompilation
        {
            public Assembly CompiledAssembly;
            public string CompilerKind;
            public byte[] PeBytes;
            public byte[] PdbBytes;
            public string CacheKey;
        }

        private static readonly ConcurrentDictionary<string, CachedCompilation> CompiledScriptCache =
            new ConcurrentDictionary<string, CachedCompilation>(StringComparer.Ordinal);

        public static void Register(McpStdioHost host, SwConnectionManager swMgr)
        {
            Dictionary<string, object> props = new Dictionary<string, object>
            {
                { "code_body", JsonHelper.Prop("string", "C# body (globals: swApp, swModel, swPart, swAssy, swDraw, log; see sw_inspect_helpers).") },
                { "undo_name", JsonHelper.Prop("string", "Undo label.", "MCP Dynamic C#") },
                { "rollback_on_error", JsonHelper.Prop("boolean", "Undo on error.", true) },
                { "use_undo_transaction", JsonHelper.Prop("boolean", "Undo scope.", true) },
                { "suppress_ui", JsonHelper.Prop("boolean", "Suppress UI & auto-rebuild.", true) },
                { "additional_usings", JsonHelper.ArrayProp("string", "Extra usings.") },
                { "compile_only", JsonHelper.Prop("boolean", "Compile only.", false) },
                { "allow_disconnected", JsonHelper.Prop("boolean", "Run if SW closed.", false) },
                { "target_doc", JsonHelper.Prop("string", "Doc title/path.") }
            };
            PostEditPipeline.AddSchemaProperties(props, defaultReturnSummary: false);

            host.RegisterTool(new McpToolDefinition
            {
                Name = "sw_execute_csharp",
                Description = "Compile & run C# against SOLIDWORKS COM + SwHelper (auto UI suppress & rebuild).",
                InputSchema = JsonHelper.Schema(props, "code_body"),
                Handler = args => HandleExecuteCSharp(swMgr, args)
            });
        }

        private static string StripCSharpComments(string code)
        {
            if (string.IsNullOrEmpty(code)) return string.Empty;
            string noBlock = Regex.Replace(code, @"/\*[\s\S]*?\*/", " ");
            return Regex.Replace(noBlock, @"//[^\r\n]*", " ");
        }

        private static string FindRoslynCscPath()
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

        private static string BuildSource(string codeBody, List<string> extraUsings, bool forceTrailingReturn)
        {
            StringBuilder src = new StringBuilder();
            src.AppendLine("using System;");
            src.AppendLine("using System.Collections.Generic;");
            src.AppendLine("using System.IO;");
            src.AppendLine("using System.Linq;");
            src.AppendLine("using SolidWorks.Interop.sldworks;");
            src.AppendLine("using SolidWorks.Interop.swconst;");
            src.AppendLine("using SolidWorksMcpServer.Core;");
            src.AppendLine("using SolidWorksMcpServer.Tools;");
            foreach (string u in extraUsings)
            {
                if (!string.IsNullOrWhiteSpace(u))
                    src.AppendLine("using " + u.Trim().TrimEnd(';') + ";");
            }
            src.AppendLine("public static class DynamicSwScript");
            src.AppendLine("{");
            src.AppendLine("    public static object Run(ISldWorks swApp, IModelDoc2 swModel, IPartDoc swPart, IAssemblyDoc swAssy, IDrawingDoc swDraw, Action<string> log)");
            src.AppendLine("    {");
            src.AppendLine("        bool __swMcpHasInputDim = false; bool __swMcpPrevInputDim = false;");
            src.AppendLine("        if (swApp != null) { try { __swMcpPrevInputDim = swApp.GetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate); __swMcpHasInputDim = true; swApp.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate, false); } catch { } }");
            src.AppendLine("        try");
            src.AppendLine("        {");
            string rewrittenBody = Regex.Replace(codeBody ?? string.Empty, @"\.InsertSketch\s*\(", ".InsertSketchSafe(");
            rewrittenBody = Regex.Replace(rewrittenBody, @"\.CreateCornerRectangle\s*\(", ".CreateCornerRectangleSafe(");
            rewrittenBody = Regex.Replace(rewrittenBody, @"\.CreateCenterRectangle\s*\(", ".CreateCenterRectangleSafe(");
            rewrittenBody = Regex.Replace(rewrittenBody, @"\.DeleteSelection2\s*\(", ".DeleteSelectionSafe(");
            src.AppendLine(rewrittenBody);
            if (forceTrailingReturn || !Regex.IsMatch(rewrittenBody, @"\breturn\b"))
                src.AppendLine("            return null;");
            src.AppendLine("        }");
            src.AppendLine("        finally");
            src.AppendLine("        {");
            src.AppendLine("            if (__swMcpHasInputDim && swApp != null) { try { swApp.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate, __swMcpPrevInputDim); } catch { } }");
            src.AppendLine("        }");
            src.AppendLine("    }");
            src.AppendLine("}");
            return src.ToString();
        }

        private static string ComputeSha256Hex(string input)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(input ?? string.Empty));
                StringBuilder hex = new StringBuilder(bytes.Length * 2);
                foreach (byte b in bytes)
                    hex.Append(b.ToString("x2"));
                return hex.ToString();
            }
        }

        private static Assembly CompileScript(
            string source,
            out string compilerKind,
            out List<string> errors,
            out bool hasCs0161,
            out bool cacheHit,
            out string cacheKey,
            out byte[] peBytes,
            out byte[] pdbBytes)
        {
            errors = new List<string>();
            hasCs0161 = false;
            cacheHit = false;
            peBytes = null;
            pdbBytes = null;

            cacheKey = RoslynDiskCache.ComputeCacheKey(source);
            if (CompiledScriptCache.TryGetValue(cacheKey, out CachedCompilation cached) && cached.CompiledAssembly != null)
            {
                compilerKind = cached.CompilerKind;
                peBytes = cached.PeBytes;
                pdbBytes = cached.PdbBytes;
                cacheHit = true;
                return cached.CompiledAssembly;
            }

            if (RoslynDiskCache.TryLoad(cacheKey, out byte[] diskPe, out byte[] diskPdb, out Assembly diskAsm) && diskAsm != null)
            {
                compilerKind = "roslyn_disk_cache";
                peBytes = diskPe;
                pdbBytes = diskPdb;
                cacheHit = true;
                CompiledScriptCache[cacheKey] = new CachedCompilation
                {
                    CompiledAssembly = diskAsm,
                    CompilerKind = compilerKind,
                    PeBytes = diskPe,
                    PdbBytes = diskPdb,
                    CacheKey = cacheKey
                };
                return diskAsm;
            }

            List<string> refs = RoslynDiskCache.GetDefaultReferencePaths();
            string cscPath = RoslynDiskCache.FindRoslynCscPath();
            if (!string.IsNullOrEmpty(cscPath))
            {
                compilerKind = "roslyn_shared";
                if (RoslynDiskCache.TryCompileWithSharedRoslyn(source, refs, out peBytes, out pdbBytes, out errors, out hasCs0161) &&
                    peBytes != null && peBytes.Length > 0)
                {
                    RoslynDiskCache.Save(cacheKey, peBytes, pdbBytes);
                    Assembly roslynAsm = (pdbBytes != null && pdbBytes.Length > 0)
                        ? Assembly.Load(peBytes, pdbBytes)
                        : Assembly.Load(peBytes);
                    if (roslynAsm != null)
                    {
                        CompiledScriptCache[cacheKey] = new CachedCompilation
                        {
                            CompiledAssembly = roslynAsm,
                            CompilerKind = compilerKind,
                            PeBytes = peBytes,
                            PdbBytes = pdbBytes,
                            CacheKey = cacheKey
                        };
                    }
                    return roslynAsm;
                }
                return null;
            }

            // Fallback to CodeDom CSharpCodeProvider
            compilerKind = "codedom_legacy";
            CSharpCodeProvider provider = new CSharpCodeProvider();
            CompilerParameters cp = new CompilerParameters
            {
                GenerateInMemory = true,
                TreatWarningsAsErrors = false
            };
            foreach (string r in refs)
            {
                if (!r.EndsWith("mscorlib.dll", StringComparison.OrdinalIgnoreCase))
                    cp.ReferencedAssemblies.Add(r);
            }
            CompilerResults cr = provider.CompileAssemblyFromSource(cp, source);
            if (cr.Errors.HasErrors)
            {
                foreach (CompilerError ce in cr.Errors)
                {
                    if (!ce.IsWarning)
                    {
                        if (string.Equals(ce.ErrorNumber, "CS0161", StringComparison.OrdinalIgnoreCase))
                            hasCs0161 = true;
                        errors.Add(string.Format("Line {0} ({1}): {2}", ce.Line, ce.ErrorNumber, ce.ErrorText));
                    }
                }
                return null;
            }
            if (cr.CompiledAssembly != null)
            {
                CompiledScriptCache[cacheKey] = new CachedCompilation
                {
                    CompiledAssembly = cr.CompiledAssembly,
                    CompilerKind = compilerKind,
                    CacheKey = cacheKey
                };
            }
            return cr.CompiledAssembly;
        }

        private static Exception PrepareRethrowPreservingStackTrace(Exception ex)
        {
            if (ex == null) return new InvalidOperationException("Unknown script execution error.");
            Action throwAction = null;
            try
            {
                Type ediType = Type.GetType("System.Runtime.ExceptionServices.ExceptionDispatchInfo, mscorlib", false);
                if (ediType != null)
                {
                    MethodInfo captureMi = ediType.GetMethod(
                        "Capture",
                        BindingFlags.Public | BindingFlags.Static,
                        null,
                        new[] { typeof(Exception) },
                        null);
                    MethodInfo throwMi = ediType.GetMethod(
                        "Throw",
                        BindingFlags.Public | BindingFlags.Instance,
                        null,
                        Type.EmptyTypes,
                        null);
                    if (captureMi != null && throwMi != null)
                    {
                        object edi = captureMi.Invoke(null, new object[] { ex });
                        throwAction = (Action)Delegate.CreateDelegate(typeof(Action), edi, throwMi);
                    }
                }
            }
            catch
            {
                throwAction = null;
            }

            if (throwAction != null)
                throwAction();

            try
            {
                MethodInfo preserveMi = typeof(Exception).GetMethod(
                    "InternalPreserveStackTrace",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                if (preserveMi != null)
                    preserveMi.Invoke(ex, null);
            }
            catch { }

            return ex;
        }

        private static List<string> BuildSelfHealingDiagnosticHints(List<string> errors, string source)
        {
            List<string> hints = new List<string>();
            if (errors == null || errors.Count == 0) return hints;

            HashSet<string> offendingTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool sawTargetDiag = false;
            string[] srcLines = (source ?? string.Empty).Split(new[] { '\r', '\n' });

            foreach (string err in errors)
            {
                if (string.IsNullOrWhiteSpace(err)) continue;
                bool isTarget =
                    err.IndexOf("CS0103", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    err.IndexOf("CS0117", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    err.IndexOf("CS1061", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    err.IndexOf("CS1501", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    err.IndexOf("CS1503", StringComparison.OrdinalIgnoreCase) >= 0;
                if (!isTarget) continue;
                sawTargetDiag = true;

                Match mName = Regex.Match(err, @"The name '([A-Za-z_]\w*)' does not exist", RegexOptions.IgnoreCase);
                if (mName.Success) offendingTokens.Add(mName.Groups[1].Value);

                Match mDef = Regex.Match(err, @"does not contain a definition for '([A-Za-z_]\w*)'", RegexOptions.IgnoreCase);
                if (mDef.Success) offendingTokens.Add(mDef.Groups[1].Value);

                Match mOverload = Regex.Match(err, @"No overload for method '([A-Za-z_]\w*)'", RegexOptions.IgnoreCase);
                if (mOverload.Success) offendingTokens.Add(mOverload.Groups[1].Value);

                Match mLine = Regex.Match(err, @"\((\d+),\d+\):\s*error\s+CS1503", RegexOptions.IgnoreCase);
                if (mLine.Success && int.TryParse(mLine.Groups[1].Value, out int lineNum) && lineNum >= 1 && lineNum <= srcLines.Length)
                {
                    foreach (Match callMatch in Regex.Matches(srcLines[lineNum - 1], @"\b([A-Za-z_]\w*)\s*\("))
                        offendingTokens.Add(callMatch.Groups[1].Value);
                }
            }

            if (!sawTargetDiag || offendingTokens.Count == 0)
                return hints;

            var candidates = new List<Tuple<string, MethodInfo, string>>();
            foreach (MethodInfo mi in typeof(SwHelper).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
                candidates.Add(Tuple.Create("SwHelper", mi, SwHelperInspectorTool.LookupXmlSummary(mi)));
            foreach (MethodInfo mi in typeof(SwSketchScope).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                if (!mi.IsSpecialName)
                    candidates.Add(Tuple.Create("SwSketchScope", mi, SwHelperInspectorTool.LookupXmlSummary(mi)));
            }
            foreach (Type t in new[] { typeof(IModelDoc2), typeof(ISketchManager), typeof(IFeatureManager), typeof(IAssemblyDoc), typeof(ISelectionMgr) })
            {
                foreach (MethodInfo mi in t.GetMethods(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (!mi.IsSpecialName)
                        candidates.Add(Tuple.Create(t.Name, mi, string.Empty));
                }
            }

            var scored = new List<Tuple<int, int, int, string>>();
            HashSet<string> seenSigs = new HashSet<string>(StringComparer.Ordinal);
            foreach (string token in offendingTokens)
            {
                string tokLower = token.ToLowerInvariant();
                HashSet<string> tokWords = SplitIdentifierWords(token);
                foreach (var c in candidates)
                {
                    string mName = c.Item2.Name;
                    string mLower = mName.ToLowerInvariant();
                    int dist = LevenshteinDistance(tokLower, mLower);
                    bool starts = mLower.StartsWith(tokLower, StringComparison.Ordinal);
                    bool substr = mLower.Contains(tokLower) || tokLower.Contains(mLower);
                    int sharedWords = CountSharedWords(tokWords, SplitIdentifierWords(mName));
                    int maxDist = Math.Max(3, tokLower.Length / 2);
                    if (!starts && !substr && sharedWords < 2 && dist > maxDist) continue;

                    bool isHelperOwner =
                        string.Equals(c.Item1, "SwHelper", StringComparison.Ordinal) ||
                        string.Equals(c.Item1, "SwSketchScope", StringComparison.Ordinal);
                    int ownerTier = isHelperOwner ? 0 : 1;
                    int matchTier = starts ? 0 : (substr ? 1 : (sharedWords >= 2 ? 2 : 3));

                    string sig = SwHelperInspectorTool.FormatSignature(c.Item1, c.Item2);
                    string line = string.IsNullOrEmpty(c.Item3) ? sig : sig + " // " + c.Item3;
                    if (seenSigs.Add(sig))
                        scored.Add(Tuple.Create(ownerTier, matchTier, dist, line));
                }
            }

            scored.Sort((a, b) =>
            {
                int cmp = a.Item1.CompareTo(b.Item1);
                if (cmp != 0) return cmp;
                cmp = a.Item2.CompareTo(b.Item2);
                if (cmp != 0) return cmp;
                return a.Item3.CompareTo(b.Item3);
            });
            for (int i = 0; i < scored.Count && i < 5; i++)
                hints.Add("Did you mean: " + scored[i].Item4);

            return hints;
        }

        private static HashSet<string> SplitIdentifierWords(string ident)
        {
            HashSet<string> words = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(ident)) return words;
            foreach (Match m in Regex.Matches(ident, @"[A-Z]?[a-z]+|[A-Z]+(?![a-z])|\d+"))
            {
                string w = m.Value.ToLowerInvariant();
                if (w.Length >= 2)
                    words.Add(w);
            }
            return words;
        }

        private static int CountSharedWords(HashSet<string> a, HashSet<string> b)
        {
            if (a.Count == 0 || b.Count == 0) return 0;
            int count = 0;
            foreach (string w in a)
            {
                if (b.Contains(w)) count++;
            }
            return count;
        }

        private static int LevenshteinDistance(string a, string b)
        {
            if (string.IsNullOrEmpty(a)) return b == null ? 0 : b.Length;
            if (string.IsNullOrEmpty(b)) return a.Length;
            int[,] d = new int[a.Length + 1, b.Length + 1];
            for (int i = 0; i <= a.Length; i++) d[i, 0] = i;
            for (int j = 0; j <= b.Length; j++) d[0, j] = j;
            for (int i = 1; i <= a.Length; i++)
            {
                for (int j = 1; j <= b.Length; j++)
                {
                    int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                    d[i, j] = Math.Min(
                        Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1),
                        d[i - 1, j - 1] + cost);
                }
            }
            return d[a.Length, b.Length];
        }

        private static McpToolResult HandleExecuteCSharp(SwConnectionManager swMgr, Dictionary<string, object> args)
        {
            string codeBody = JsonHelper.GetString(args, "code_body", string.Empty);
            if (string.IsNullOrWhiteSpace(codeBody))
                codeBody = JsonHelper.GetString(args, "code", string.Empty);
            string undoName = JsonHelper.GetString(args, "undo_name", "MCP Dynamic C#");
            bool rollback = JsonHelper.GetBool(args, "rollback_on_error", true);
            bool suppressUi = JsonHelper.GetBool(args, "suppress_ui", true);
            bool compileOnly = JsonHelper.GetBool(args, "compile_only", false);
            bool allowDisconnected = JsonHelper.GetBool(args, "allow_disconnected", false);
            List<string> extraUsings = JsonHelper.GetStringList(args, "additional_usings");

            // Static guard against modal-dialog & footgun API calls
            string stripped = StripCSharpComments(codeBody);
            if (stripped.IndexOf("swUserDecision", StringComparison.Ordinal) >= 0)
            {
                return McpToolResult.Error(
                    "Blocked 'swUserDecision' in sw_execute_csharp because it can pop a modal rebuild confirmation dialog and hang the STA COM thread. Use SwHelper.Activate(docName) or swRebuildOnActivation_e.swDontRebuildActiveDoc instead.");
            }
            if (Regex.IsMatch(stripped, @"\.EditDelete\s*\("))
            {
                return McpToolResult.Error(
                    "Blocked '.EditDelete()' in sw_execute_csharp because it can trigger modal delete confirmation prompts. Use doc.Extension.DeleteSelection2(0) instead.");
            }
            if (stripped.IndexOf("CommandInProgress", StringComparison.Ordinal) >= 0)
            {
                return McpToolResult.Error(
                    "Blocked 'CommandInProgress' in sw_execute_csharp because setting CommandInProgress = true triggers an Access Violation in slduiu:uiModelDoc_c::conditionalBlockCmd during sketch/feature operations in SOLIDWORKS 2026 SP04.");
            }
            if (Regex.IsMatch(stripped, @"DisplayDimension2\s*\["))
            {
                return McpToolResult.Error(
                    "Blocked 'DisplayDimension2[...]' in sw_execute_csharp because COM indexed property access on DisplayDimension2 triggers a native 0xC0000005 Access Violation in slduiu. Use doc.Parameter(\"D1@MateName\") or iterate via IFeature.GetFirstDisplayDimension() / IFeature.GetNextDisplayDimension() instead.");
            }
            if (Regex.IsMatch(stripped, @"\.GetWhatsWrong\s*\("))
            {
                return McpToolResult.Error(
                    "Blocked '.GetWhatsWrong(...)' in sw_execute_csharp because dynamic out-object array marshaling can trigger native COM Access Violations. Use the structured sw_audit_assembly_mates tool or check IFeature.GetErrorCode2(out bool isWarning) per feature instead.");
            }
            if (Regex.IsMatch(stripped, @"\.CreateSketchSlot\s*\("))
            {
                return McpToolResult.Error(
                    "Blocked '.CreateSketchSlot(...)' in sw_execute_csharp because SOLIDWORKS crashes hard (0x800706BE + 20-min 3DEXPERIENCE license lock) when center-to-center < width. Use SwHelper.CreateSlot2D(sm, x1, y1, x2, y2, widthM, fullLength, construction) or sw_build_part_features / sw_create_2d_sketch instead.");
            }
            if (Regex.IsMatch(stripped, @"\bToolsCheckInterference\w*\s*\("))
            {
                return McpToolResult.Error(
                    "Blocked 'ToolsCheckInterference*' in sw_execute_csharp because legacy COM variant/DispatchWrapper marshaling triggers 0x80010105 (RPC_E_SERVERFAULT). Use sw_measure_clearance(include_components=[...], group_by_pair=true) instead.");
            }
            if (Regex.IsMatch(stripped, @"\.(Save3|SaveAs\d*)\s*\("))
            {
                return McpToolResult.Error(
                    "Blocked raw '.Save3(...)' / '.SaveAs*(...)' in sw_execute_csharp because unguarded saves after error/selection state mutations can crash the COM host. Use the sw_save_document tool or SwHelper.SaveSilent(doc) instead.");
            }
            if (Regex.IsMatch(stripped, @"DeleteSelection2\s*\(") &&
                Regex.IsMatch(stripped, @"\.(Reference|ReferenceComponent)\b"))
            {
                return McpToolResult.Error(
                    "Blocked mixing 'DeleteSelection2(...)' with 'IMateEntity2.Reference / ReferenceComponent' in the same sw_execute_csharp snippet because accessing cached mate entity references after deleting features/mates causes a native 0xffffffff COM marshaling crash. Split destructive deletes and inspection/re-mating into separate tool calls or use sw_manage_assembly_components / sw_audit_assembly_mates.");
            }
            if (Regex.IsMatch(stripped, @"\.FeatureExtrusion\d*\s*\(\s*[^,]+,\s*(?!false\b)(true|[A-Za-z_]\w*)\s*,\s*\1\b"))
            {
                return McpToolResult.Error(
                    "Blocked '.FeatureExtrusion*(sd, flip, dir, ...)' passing the same flag ('true' or direction variable) to both Parameter 2 (Flip = flip side to cut/extrude outside profile, which must be 'false' for boss extrusions) and Parameter 3 (Dir = reverse extrude direction). Pass 'false' for Parameter 2: FeatureExtrusion3(sd, false, flipDir, ...).");
            }
            if (Regex.IsMatch(stripped, @"\.MultiplyTransform\s*\("))
            {
                return McpToolResult.Error(
                    "Blocked '.MultiplyTransform(...)' in sw_execute_csharp because repeated out-of-process IMathUtility.CreatePoint + IMathPoint.MultiplyTransform COM calls inside an active 2D sketch crash SLDWORKS.exe (0x800706BA / 0x800706BE in slduiu:uiModelDoc_c::conditionalBlockCmd). Cache 'var m2s = (double[])sm.ActiveSketch.ModelToSketchTransform.ArrayData;' once and call 'var (u, v) = SwHelper.ProjectModelToSketch2D(m2s, xM, yM, zM);' (or 'SwHelper.ProjectModelMmToSketch2D(m2s, xMm, yMm, zMm)' / 'AssemblyGeometryHelper.TransformPointFast(m, xM, yM, zM)').");
            }
            if (Regex.IsMatch(stripped, @"\.CreatePolygon\s*\("))
            {
                return McpToolResult.Error(
                    "Blocked '.CreatePolygon(...)' in sw_execute_csharp because interactive UI-macro polygon creation bypasses AddToDB and can trigger uoSelRefGeom_c::getRefGeom crashes. Draw N sides directly with sm.CreateLine(...) while sm.AddToDB = true, or use sw_create_2d_sketch / sw_build_part_features ({type: \"polygon\"}).");
            }

            List<string> logs = new List<string>();
            if (Regex.IsMatch(stripped, @"\b(for|foreach|while)\b") &&
                stripped.IndexOf("ForceRebuild3", StringComparison.Ordinal) >= 0)
            {
                logs.Add("WARNING: ForceRebuild3 detected inside a loop; prefer doc.EditRebuild3() for assembly mate changes (<0.5s vs ~10s per call) to avoid 3m0s timeouts.");
            }

            string src = BuildSource(codeBody, extraUsings, false);
            Assembly compiledAsm = CompileScript(src, out string compilerKind, out List<string> errs, out bool hasCs0161, out bool cacheHit, out string cacheKey, out byte[] peBytes, out byte[] pdbBytes);
            if (compiledAsm == null && hasCs0161)
            {
                // code_body likely had local functions with return statements or an early return; append trailing return null
                string srcRetry = BuildSource(codeBody, extraUsings, true);
                Assembly retryAsm = CompileScript(srcRetry, out compilerKind, out List<string> retryErrs, out _, out bool retryCacheHit, out string retryCacheKey, out byte[] retryPe, out byte[] retryPdb);
                if (retryAsm != null)
                {
                    compiledAsm = retryAsm;
                    errs = retryErrs;
                    cacheHit = retryCacheHit;
                    cacheKey = retryCacheKey;
                    peBytes = retryPe;
                    pdbBytes = retryPdb;
                }
            }

            if (compiledAsm == null)
            {
                List<string> hints = BuildSelfHealingDiagnosticHints(errs, src);
                if (hints.Count > 0)
                    errs.AddRange(hints);
                return McpToolResult.Error("C# compilation failed (" + compilerKind + ").", errs);
            }

            if (compileOnly)
            {
                return McpToolResult.JsonText(new
                {
                    compiled = true,
                    executed = false,
                    compiler = compilerKind,
                    cache_hit = cacheHit,
                    logs = logs
                });
            }

            ISldWorks app = null;
            IModelDoc2 model = null;
            if (allowDisconnected)
            {
                if (swMgr.TryAttachOnly(out ISldWorks attached))
                {
                    app = attached;
                    string td = JsonHelper.GetString(args, "target_doc");
                    if (!string.IsNullOrWhiteSpace(td))
                    {
                        try { model = swMgr.RequireModel(td); } catch { }
                    }
                    else
                    {
                        try { model = app.ActiveDoc as IModelDoc2; } catch { }
                    }
                }
            }
            else
            {
                app = swMgr.GetApp(false);
                string targetDoc = JsonHelper.GetString(args, "target_doc");
                if (!string.IsNullOrWhiteSpace(targetDoc))
                    model = swMgr.RequireModel(targetDoc);
                else
                    model = app.ActiveDoc as IModelDoc2;
            }

            Action<string> logFn = msg => logs.Add(msg ?? string.Empty);

            bool touchesOtherDocs =
                stripped.IndexOf("NewDocument", StringComparison.Ordinal) >= 0 ||
                stripped.IndexOf("OpenDoc", StringComparison.Ordinal) >= 0 ||
                stripped.IndexOf("LoadFile", StringComparison.Ordinal) >= 0 ||
                stripped.IndexOf("CloseDoc", StringComparison.Ordinal) >= 0 ||
                stripped.IndexOf("ActivateDoc", StringComparison.Ordinal) >= 0 ||
                stripped.IndexOf("SwHelper.Activate", StringComparison.Ordinal) >= 0;

            bool hasExplicitUndo = args.ContainsKey("use_undo_transaction");
            bool useUndo = hasExplicitUndo
                ? JsonHelper.GetBool(args, "use_undo_transaction", true)
                : (rollback && model != null && !touchesOtherDocs);

            if (touchesOtherDocs && !hasExplicitUndo && model != null && rollback)
            {
                logs.Add("Auto-skipped StartRecordingUndoObject because code_body creates/opens/activates/closes documents.");
            }

            bool useUiSuppress = suppressUi && model != null && !compileOnly && !allowDisconnected && !touchesOtherDocs;
            bool suppressTree = (model is IAssemblyDoc) ||
                                (stripped.IndexOf("InsertSketch", StringComparison.Ordinal) < 0 &&
                                 stripped.IndexOf("SketchOn", StringComparison.Ordinal) < 0);
            string initialDocTitle = null;
            if (useUiSuppress)
            {
                try { initialDocTitle = model.GetTitle(); } catch { }
            }

            MethodInfo mi = compiledAsm.GetType("DynamicSwScript").GetMethod("Run");
            Func<object> invoke = () =>
            {
                return SwConnectionManager.RunWithModalGuard(app, () =>
                {
                    SwHelper.BindSession(app, model, logFn);
                    try
                    {
                        using (useUiSuppress ? SwHelper.SuppressUiUpdates(model, suppressTree) : null)
                        {
                            IPartDoc swPart = model as IPartDoc;
                            IAssemblyDoc swAssy = model as IAssemblyDoc;
                            IDrawingDoc swDraw = model as IDrawingDoc;
                            if (model != null && swPart == null && swAssy == null && swDraw == null)
                            {
                                SwConnectionManager.ThrowIfSolidWorksExitedOrDisconnected(app, "sw_execute_csharp");
                            }
                            return mi.Invoke(null, new object[]
                            {
                                app,
                                model,
                                swPart,
                                swAssy,
                                swDraw,
                                logFn
                            });
                        }
                    }
                    catch (TargetInvocationException tie) when (tie.InnerException != null)
                    {
                        throw PrepareRethrowPreservingStackTrace(tie.InnerException);
                    }
                    finally
                    {
                        if (useUiSuppress && model != null && app != null)
                        {
                            try
                            {
                                string currentTitle = model.GetTitle();
                                IModelDoc2 activeDoc = app.ActiveDoc as IModelDoc2;
                                string activeTitle = activeDoc != null ? activeDoc.GetTitle() : null;
                                if (!string.IsNullOrEmpty(currentTitle) &&
                                    (activeDoc == null ||
                                     ReferenceEquals(activeDoc, model) ||
                                     string.Equals(activeTitle, initialDocTitle, StringComparison.OrdinalIgnoreCase)))
                                {
                                    model.EditRebuild3();
                                }
                            }
                            catch { }
                        }
                        SwHelper.ClearSession();
                    }
                });
            };

            string targetDocArg = JsonHelper.GetString(args, "target_doc", string.Empty);
            if (app != null)
            {
                try { SwConnectionManager.SuppressInputDimValRememberingBaseline(app); } catch { }
            }

            try
            {
                if (app != null && peBytes != null && peBytes.Length > 0 && TrampolineBridge.IsTrampolineAvailable(app))
                {
                    bool trampExecuted = false;
                    string trampJson = null;
                    string fallbackReason = null;
                    try
                    {
                        trampExecuted = TrampolineBridge.TryExecuteInProcess(
                            app,
                            cacheKey,
                            peBytes,
                            pdbBytes,
                            targetDocArg,
                            undoName,
                            useUndo,
                            rollback,
                            out trampJson,
                            out fallbackReason);
                    }
                    finally
                    {
                        try { SwConnectionManager.RestoreNonMdiControlBarsVisible(app, force: false); } catch { }
                    }

                    if (trampExecuted)
                    {
                        Dictionary<string, object> trampRes = JsonHelper.DeserializeDict(trampJson);
                        bool trampOk = JsonHelper.GetBool(trampRes, "ok", false);
                        List<string> trampLogs = new List<string>(logs);
                        foreach (string tl in JsonHelper.GetStringList(trampRes, "logs"))
                            trampLogs.Add(tl);

                        if (trampOk)
                        {
                            trampRes.TryGetValue("result", out object tResult);
                            Dictionary<string, object> tPayload = new Dictionary<string, object>
                            {
                                { "compiled", true },
                                { "executed", true },
                                { "execution_layer", "trampoline" },
                                { "compiler", compilerKind },
                                { "cache_hit", cacheHit },
                                { "result", tResult },
                                { "logs", trampLogs }
                            };
                            return PostEditPipeline.Apply(swMgr, model, args, tPayload, defaultReturnSummary: false, isError: false);
                        }

                        string trampErr = JsonHelper.GetString(trampRes, "error", "Trampoline execution failed.");
                        string trampExType = JsonHelper.GetString(trampRes, "exception_type", string.Empty);
                        bool isInteropBindingFailure =
                            string.Equals(trampExType, "System.IO.FileLoadException", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(trampExType, "System.IO.FileNotFoundException", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(trampExType, "System.BadImageFormatException", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(trampExType, "System.TypeLoadException", StringComparison.OrdinalIgnoreCase) ||
                            trampErr.IndexOf("Could not load file or assembly 'SolidWorks.Interop", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            TrampolineBridge.IsHelperAbiMismatch(trampExType, trampErr);

                        if (isInteropBindingFailure)
                        {
                            logs.Add("WARNING: Trampoline Layer B hit interop/helper ABI binding error (" + trampExType + ": " + trampErr + "); falling back to out-of-process Layer A.");
                        }
                        else
                        {
                            return McpToolResult.JsonText(new
                            {
                                compiled = true,
                                executed = false,
                                execution_layer = "trampoline",
                                compiler = compilerKind,
                                cache_hit = cacheHit,
                                error = trampErr,
                                exception_type = trampExType,
                                details = JsonHelper.GetString(trampRes, "stack_trace"),
                                logs = trampLogs
                            }, isError: true);
                        }
                    }
                    else if (!string.IsNullOrWhiteSpace(fallbackReason))
                    {
                        logs.Add("Trampoline fallback to Layer A: " + fallbackReason);
                    }
                }

                object result = useUndo && model != null
                    ? swMgr.ExecuteInUndoTransaction(model, undoName, rollback, invoke)
                    : invoke();

                Dictionary<string, object> payload = new Dictionary<string, object>
                {
                    { "compiled", true },
                    { "executed", true },
                    { "compiler", compilerKind },
                    { "cache_hit", cacheHit },
                    { "result", result },
                    { "logs", logs }
                };
                return PostEditPipeline.Apply(swMgr, model, args, payload, defaultReturnSummary: false, isError: false);
            }
            catch (Exception ex)
            {
                string crashJournalPath = null;
                string hresultHex = null;
                List<string> swJournalTail = null;
                if (SwConnectionManager.IsRpcDisconnectOrServerCrash(ex, out int hr, out string hrHex))
                {
                    hresultHex = hrHex;
                    swJournalTail = McpSupervisorHost.ExtractRecentSwJournalCrashTail();
                    string preview = McpSupervisorHost.BuildArgsPreview(args);
                    List<string> combinedTail = new List<string>(logs);
                    combinedTail.Add(ex.ToString());
                    crashJournalPath = McpSupervisorHost.RecordCrashEvent(
                        "sw_execute_csharp",
                        preview,
                        hr,
                        hrHex,
                        combinedTail,
                        swJournalTail);
                }

                return McpToolResult.JsonText(new
                {
                    compiled = true,
                    executed = false,
                    compiler = compilerKind,
                    cache_hit = cacheHit,
                    error = ex.Message,
                    exception_type = ex.GetType().FullName,
                    hresult_hex = hresultHex,
                    crash_journal_path = crashJournalPath,
                    sw_journal_crash_tail = swJournalTail,
                    details = ex.ToString(),
                    logs = logs
                }, isError: true);
            }
            finally
            {
                if (app != null)
                {
                    try { SwConnectionManager.RestoreInputDimValToBaseline(app); } catch { }
                }
            }
        }
    }
}
