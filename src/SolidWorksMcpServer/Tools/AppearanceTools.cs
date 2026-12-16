using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SolidWorksMcpServer.Core;
using SolidWorksMcpServer.Protocol;

namespace SolidWorksMcpServer.Tools
{
    /// <summary>
    /// Fast, native 1-call appearance and texturing tool (sw_apply_appearance) with
    /// selection-aware face/body disambiguation, automatic long-ways wood grain alignment,
    /// multi-board sheet slicing, non-repetitive offset variation, seam checks, and viewport preservation.
    /// </summary>
    public static class AppearanceTools
    {
        private const double IN_TO_M = 0.0254;
        private const double M_TO_IN = 39.37007874015748;

        private static readonly Dictionary<string, string> BuiltInP2mPresets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "satin_walnut", @"organic\wood\walnut\satin finished walnut 2d.p2m" },
            { "satin_oak", @"organic\wood\oak\satin finished oak 2d.p2m" },
            { "satin_brass", @"metal\brass\satin finish brass.p2m" },
            { "marble_green", @"stone\architectural\marble\marble green 2d.p2m" },
            { "grey_cotton", @"fabric\cloth\grey cotton.p2m" },
            { "white_cotton", @"fabric\cloth\cotton white 2d.p2m" },
            { "satin_white", @"plastic\satin finish\white satin finish plastic.p2m" },
            { "low_gloss_white", @"plastic\low gloss\white low gloss plastic.p2m" },
            { "solid_white", @"solid\whitesolid.p2m" }
        };

        public static void Register(McpStdioHost host, SwConnectionManager swMgr)
        {
            Dictionary<string, object> props = new Dictionary<string, object>
            {
                { "target_doc", JsonHelper.Prop("string", "Doc title/path.") },
                { "target_mode", JsonHelper.Prop("string", "Target scope.", "selection", new[] { "selection", "bodies", "faces", "features", "folder", "all_untextured", "part" }) },
                { "selection_scope", JsonHelper.Prop("string", "When faces are selected: ask, faces, or bodies.", "ask", new[] { "ask", "faces", "bodies" }) },
                { "targets", JsonHelper.ArrayProp("string", "Body, feature, or folder names.") },
                { "texture_path", JsonHelper.Prop("string", "Image texture path.") },
                { "texture_paths", JsonHelper.ArrayProp("string", "Pool of texture image paths.") },
                { "board_columns", JsonHelper.Prop("integer", "Slice multi-board sheet into N vertical strips.") },
                { "board_rows", JsonHelper.Prop("integer", "Slice multi-board sheet into N horizontal strips.") },
                { "copy_to_project", JsonHelper.Prop("boolean", "Copy external image into <doc_dir>\\textures\\.", true) },
                { "width_in", JsonHelper.Prop("number", "Texture width (in).") },
                { "height_in", JsonHelper.Prop("number", "Texture height (in).") },
                { "width_mm", JsonHelper.Prop("number", "Texture width (mm).") },
                { "height_mm", JsonHelper.Prop("number", "Texture height (mm).") },
                { "grain_direction", JsonHelper.Prop("string", "Wood grain alignment.", "auto_long", new[] { "auto_long", "horizontal", "vertical", "angle" }) },
                { "source_grain_axis", JsonHelper.Prop("string", "Grain axis in source image.", "vertical", new[] { "vertical", "horizontal", "none" }) },
                { "rotation_deg", JsonHelper.Prop("number", "Explicit angle (deg) when grain_direction=angle.") },
                { "rotate_delta_deg", JsonHelper.Prop("number", "Rotate existing appearance by +delta deg.") },
                { "vary_offsets", JsonHelper.Prop("boolean", "Vary X/Y offsets & slice picks to avoid repetition.", true) },
                { "allow_tiling", JsonHelper.Prop("boolean", "Allow mid-part seams without seam_warnings.", false) },
                { "seed", JsonHelper.Prop("integer", "Optional RNG seed for variation.") },
                { "color_hex", JsonHelper.Prop("string", "Solid color hex (e.g. #C6E3E8).") },
                { "sheen", JsonHelper.Prop("string", "Finish sheen.", "satin", new[] { "matte", "satin", "semi_gloss", "gloss", "metallic" }) },
                { "p2m_preset", JsonHelper.Prop("string", "Built-in preset or relative .p2m path.") },
                { "preserve_viewport", JsonHelper.Prop("boolean", "Preserve current camera view.", true) },
                { "capture_current_view", JsonHelper.Prop("boolean", "Capture PNG of current viewport in-place.", false) }
            };
            PostEditPipeline.AddSchemaProperties(props, defaultReturnSummary: false);

            host.RegisterTool(new McpToolDefinition
            {
                Name = "sw_apply_appearance",
                Description = "Fast 1-call texture/color appearance on selected or named bodies/faces/features with auto long-ways wood grain, offset variation, seam checks, and viewport preservation.",
                InputSchema = JsonHelper.Schema(props),
                Handler = args => HandleApplyAppearance(swMgr, args)
            });
        }

        private sealed class ViewportSnapshot
        {
            public double[] Orient;
            public double[] Trans;
            public double Scale;
        }

        private sealed class ResolvedTarget
        {
            public object Entity;
            public string Kind; // "body", "face", "feature", "part"
            public string Name;
            public double[] BoxM;
            public double[] Normal; // non-null for faces
        }

        private static ViewportSnapshot CaptureViewport(IModelDoc2 doc)
        {
            try
            {
                IModelView mv = doc.ActiveView as IModelView;
                if (mv == null) return null;
                double[] orient = mv.Orientation3 != null ? mv.Orientation3.ArrayData as double[] : null;
                double[] trans = mv.Translation3 != null ? mv.Translation3.ArrayData as double[] : null;
                double scale = mv.Scale2;
                if (orient == null || trans == null || scale <= 0) return null;
                return new ViewportSnapshot { Orient = orient, Trans = trans, Scale = scale };
            }
            catch
            {
                return null;
            }
        }

        private static void RestoreViewport(ISldWorks app, IModelDoc2 doc, ViewportSnapshot snap)
        {
            if (snap == null || doc == null || app == null) return;
            try
            {
                IModelView mv = doc.ActiveView as IModelView;
                IMathUtility math = app.GetMathUtility() as IMathUtility;
                if (mv == null || math == null) return;
                mv.Scale2 = snap.Scale;
                mv.Orientation3 = (MathTransform)math.CreateTransform(snap.Orient);
                mv.Translation3 = (MathVector)math.CreateVector(snap.Trans);
                doc.GraphicsRedraw2();
            }
            catch { }
        }

        private static McpToolResult HandleApplyAppearance(SwConnectionManager swMgr, Dictionary<string, object> args)
        {
            IModelDoc2 doc = swMgr.RequireModel(JsonHelper.GetString(args, "target_doc"));
            ISldWorks app = swMgr.GetApp(false);

            bool preserveViewport = JsonHelper.GetBool(args, "preserve_viewport", true);
            ViewportSnapshot vpSnap = preserveViewport ? CaptureViewport(doc) : null;

            List<string> explicitTargets = JsonHelper.GetStringList(args, "targets");
            string targetMode = (JsonHelper.GetString(args, "target_mode") ?? string.Empty).Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(targetMode))
                targetMode = explicitTargets.Count > 0 ? "bodies" : "selection";
            string selectionScope = (JsonHelper.GetString(args, "selection_scope", "ask") ?? "ask").Trim().ToLowerInvariant();

            // 1. Resolve targets BEFORE touching selection
            List<ResolvedTarget> targets = ResolveTargets(app, doc, targetMode, selectionScope, explicitTargets, out Dictionary<string, object> clarificationPayload);
            if (clarificationPayload != null)
            {
                // Keep user selection intact!
                return McpToolResult.JsonText(clarificationPayload, isError: false);
            }

            if (targets.Count == 0)
            {
                return McpToolResult.JsonText(new Dictionary<string, object>
                {
                    { "applied", false },
                    { "error", "No matching targets resolved. Highlight faces/bodies in SOLIDWORKS or pass target_mode + targets." },
                    { "target_mode", targetMode }
                }, isError: true);
            }

            // 2. Check rotate_delta_deg mode (in-place rotation of existing appearance)
            double? rotateDelta = JsonHelper.GetNullableDouble(args, "rotate_delta_deg");
            List<Dictionary<string, object>> appliedLog = new List<Dictionary<string, object>>();
            List<Dictionary<string, object>> seamWarnings = new List<Dictionary<string, object>>();

            if (rotateDelta.HasValue)
            {
                RotateExistingAppearances(app, doc, targets, rotateDelta.Value, appliedLog);
            }
            else
            {
                // 3. Resolve appearance source (image texture(s), solid color, or built-in .p2m preset)
                string colorHex = JsonHelper.GetString(args, "color_hex");
                string sheen = (JsonHelper.GetString(args, "sheen", "satin") ?? "satin").Trim().ToLowerInvariant();
                string p2mPreset = JsonHelper.GetString(args, "p2m_preset");
                string singleTex = JsonHelper.GetString(args, "texture_path");
                List<string> texPool = JsonHelper.GetStringList(args, "texture_paths");
                if (!string.IsNullOrWhiteSpace(singleTex) && texPool.Count == 0)
                    texPool.Add(singleTex);

                bool copyToProject = JsonHelper.GetBool(args, "copy_to_project", true);
                int boardCols = JsonHelper.GetInt(args, "board_columns", 0);
                int boardRows = JsonHelper.GetInt(args, "board_rows", 0);

                if (texPool.Count > 0)
                {
                    ApplyImageTextures(app, doc, args, targets, texPool, copyToProject, boardCols, boardRows, sheen, p2mPreset, appliedLog, seamWarnings);
                }
                else if (!string.IsNullOrWhiteSpace(colorHex))
                {
                    ApplySolidColor(app, doc, targets, colorHex, sheen, p2mPreset, appliedLog);
                }
                else if (!string.IsNullOrWhiteSpace(p2mPreset))
                {
                    ApplyP2mPreset(app, doc, targets, p2mPreset, sheen, appliedLog);
                }
                else
                {
                    return McpToolResult.JsonText(new Dictionary<string, object>
                    {
                        { "applied", false },
                        { "error", "Provide texture_path/texture_paths, color_hex, p2m_preset, or rotate_delta_deg." }
                    }, isError: true);
                }
            }

            doc.ClearSelection2(true);
            doc.GraphicsRedraw2();

            // Optional in-place current-view screenshot (never moves the camera!)
            byte[] currentViewPng = null;
            if (JsonHelper.GetBool(args, "capture_current_view", false))
            {
                currentViewPng = CaptureCurrentViewPng(doc);
            }

            Dictionary<string, object> payload = new Dictionary<string, object>
            {
                { "applied", true },
                { "document", doc.GetTitle() },
                { "target_mode", targetMode },
                { "applied_count", appliedLog.Count },
                { "items", appliedLog },
                { "seam_warnings", seamWarnings },
                { "has_seam_warnings", seamWarnings.Count > 0 }
            };

            McpToolResult result = PostEditPipeline.Apply(swMgr, doc, args, payload, defaultReturnSummary: false, isError: false);
            if (currentViewPng != null && currentViewPng.Length > 0)
                result.AddImagePng(currentViewPng);

            // Restore exact viewport AFTER capture_quad / save_after when preserve_viewport=true
            if (preserveViewport && vpSnap != null)
            {
                RestoreViewport(app, doc, vpSnap);
            }

            return result;
        }

        private static List<ResolvedTarget> ResolveTargets(
            ISldWorks app,
            IModelDoc2 doc,
            string targetMode,
            string selectionScope,
            List<string> explicitTargets,
            out Dictionary<string, object> clarificationPayload)
        {
            clarificationPayload = null;
            List<ResolvedTarget> list = new List<ResolvedTarget>();
            IPartDoc part = doc as IPartDoc;

            if (targetMode == "selection")
            {
                ISelectionMgr selMgr = doc.SelectionManager as ISelectionMgr;
                int selCount = selMgr != null ? selMgr.GetSelectedObjectCount2(-1) : 0;
                List<IFace2> selFaces = new List<IFace2>();
                List<IBody2> selBodies = new List<IBody2>();
                List<IFeature> selFeats = new List<IFeature>();

                for (int i = 1; i <= selCount; i++)
                {
                    object obj = selMgr.GetSelectedObject6(i, -1);
                    if (obj is IFace2 fc) selFaces.Add(fc);
                    else if (obj is IBody2 bd) selBodies.Add(bd);
                    else if (obj is IFeature ft) selFeats.Add(ft);
                }

                if (selFaces.Count > 0 && selBodies.Count == 0 && selFeats.Count == 0)
                {
                    List<string> owningBodyNames = selFaces
                        .Select(f => (f.GetBody() as IBody2)?.Name)
                        .Where(n => !string.IsNullOrEmpty(n))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    if (selectionScope == "ask")
                    {
                        clarificationPayload = new Dictionary<string, object>
                        {
                            { "needs_clarification", true },
                            { "reason", "faces_selected_confirm_scope" },
                            { "selected_face_count", selFaces.Count },
                            { "owning_bodies", owningBodyNames },
                            { "message", string.Format("You have {0} face(s) highlighted on [{1}]. Ask the user whether to texture only those selected face(s) (selection_scope='faces') or the entire owning body/bodies (selection_scope='bodies'). Selection has been preserved.", selFaces.Count, string.Join(", ", owningBodyNames)) }
                        };
                        return list;
                    }
                    else if (selectionScope == "bodies")
                    {
                        HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (IFace2 fc in selFaces)
                        {
                            IBody2 b = fc.GetBody() as IBody2;
                            if (b != null && seen.Add(b.Name))
                                list.Add(MakeBodyTarget(b));
                        }
                        return list;
                    }
                    else
                    {
                        int idx = 1;
                        foreach (IFace2 fc in selFaces)
                            list.Add(MakeFaceTarget(fc, idx++));
                        return list;
                    }
                }

                foreach (IBody2 b in selBodies) list.Add(MakeBodyTarget(b));
                foreach (IFeature f in selFeats) list.Add(MakeFeatureTarget(f));
                return list;
            }

            if (targetMode == "part")
            {
                list.Add(new ResolvedTarget { Entity = doc, Kind = "part", Name = doc.GetTitle(), BoxM = part != null ? part.GetPartBox(true) as double[] : null });
                return list;
            }

            if (part == null) return list;

            List<IBody2> allBodies = (part.GetBodies2((int)swBodyType_e.swSolidBody, false) as object[])?.Cast<IBody2>().ToList() ?? new List<IBody2>();

            if (targetMode == "bodies")
            {
                foreach (string name in explicitTargets)
                {
                    IBody2 match = allBodies.FirstOrDefault(b => string.Equals(b.Name, name, StringComparison.OrdinalIgnoreCase));
                    if (match != null) list.Add(MakeBodyTarget(match));
                }
            }
            else if (targetMode == "features")
            {
                foreach (string name in explicitTargets)
                {
                    IFeature f = part.FeatureByName(name) as IFeature;
                    if (f != null) list.Add(MakeFeatureTarget(f));
                }
            }
            else if (targetMode == "folder")
            {
                HashSet<string> wanted = new HashSet<string>(explicitTargets, StringComparer.OrdinalIgnoreCase);
                IFeature f = part.FirstFeature() as IFeature;
                while (f != null)
                {
                    if (f.GetTypeName2() == "SolidBodyFolder")
                    {
                        IFeature sub = f.GetFirstSubFeature() as IFeature;
                        while (sub != null)
                        {
                            if (wanted.Contains(sub.Name))
                            {
                                IBodyFolder bf = sub.GetSpecificFeature2() as IBodyFolder;
                                object[] sb = bf != null ? bf.GetBodies() as object[] : null;
                                if (sb != null)
                                {
                                    foreach (IBody2 b in sb) list.Add(MakeBodyTarget(b));
                                }
                            }
                            sub = sub.GetNextSubFeature() as IFeature;
                        }
                        break;
                    }
                    f = f.GetNextFeature() as IFeature;
                }
            }
            else if (targetMode == "all_untextured")
            {
                HashSet<string> textured = GetTexturedBodyNames(doc);
                foreach (IBody2 b in allBodies)
                {
                    if (!textured.Contains(b.Name))
                        list.Add(MakeBodyTarget(b));
                }
            }

            return list;
        }

        private static ResolvedTarget MakeBodyTarget(IBody2 b)
        {
            return new ResolvedTarget
            {
                Entity = b,
                Kind = "body",
                Name = b.Name,
                BoxM = b.GetBodyBox() as double[]
            };
        }

        private static ResolvedTarget MakeFaceTarget(IFace2 fc, int idx)
        {
            IBody2 b = fc.GetBody() as IBody2;
            return new ResolvedTarget
            {
                Entity = fc,
                Kind = "face",
                Name = string.Format("{0}:Face#{1}", b != null ? b.Name : "Body", idx),
                BoxM = fc.GetBox() as double[],
                Normal = fc.Normal as double[]
            };
        }

        private static ResolvedTarget MakeFeatureTarget(IFeature f)
        {
            double[] box = null;
            try
            {
                object[] faces = f.GetFaces() as object[];
                if (faces != null && faces.Length > 0)
                {
                    double minX = 1e9, minY = 1e9, minZ = 1e9, maxX = -1e9, maxY = -1e9, maxZ = -1e9;
                    foreach (IFace2 fc in faces)
                    {
                        double[] fb = fc.GetBox() as double[];
                        if (fb == null || fb.Length < 6) continue;
                        if (fb[0] < minX) minX = fb[0];
                        if (fb[1] < minY) minY = fb[1];
                        if (fb[2] < minZ) minZ = fb[2];
                        if (fb[3] > maxX) maxX = fb[3];
                        if (fb[4] > maxY) maxY = fb[4];
                        if (fb[5] > maxZ) maxZ = fb[5];
                    }
                    if (maxX > minX) box = new[] { minX, minY, minZ, maxX, maxY, maxZ };
                }
            }
            catch { }
            return new ResolvedTarget { Entity = f, Kind = "feature", Name = f.Name, BoxM = box };
        }

        private static HashSet<string> GetTexturedBodyNames(IModelDoc2 doc)
        {
            HashSet<string> names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            object[] rms = doc.Extension.GetRenderMaterials2((int)swDisplayStateOpts_e.swThisDisplayState, null) as object[];
            if (rms == null) return names;
            foreach (object rmo in rms)
            {
                IRenderMaterial rm = rmo as IRenderMaterial;
                if (rm == null) continue;
                object[] ents = rm.GetEntities() as object[];
                if (ents == null) continue;
                foreach (object e in ents)
                {
                    if (e is IBody2 b) names.Add(b.Name);
                }
            }
            return names;
        }

        private static string ResolveP2mPath(ISldWorks app, string presetOrRelPath, string fallbackPreset)
        {
            string swDir = app.GetExecutablePath();
            string matRoot = Path.Combine(swDir, "data", "graphics", "Materials");
            string key = !string.IsNullOrWhiteSpace(presetOrRelPath) ? presetOrRelPath.Trim() : fallbackPreset;

            if (BuiltInP2mPresets.TryGetValue(key, out string rel))
                return Path.Combine(matRoot, rel);

            if (Path.IsPathRooted(key) && File.Exists(key))
                return key;

            string cand = Path.Combine(matRoot, key);
            if (File.Exists(cand))
                return cand;

            return Path.Combine(matRoot, BuiltInP2mPresets[fallbackPreset]);
        }

        private static void ApplySheen(RenderMaterial rm, string sheen)
        {
            switch (sheen)
            {
                case "matte":
                    rm.Ambient = 1.0; rm.Diffuse = 0.90; rm.Specular = 0.02; rm.Glossy = 0.0; rm.Reflectivity = 0.0;
                    break;
                case "semi_gloss":
                    rm.Ambient = 1.0; rm.Diffuse = 1.0; rm.Specular = 0.55; rm.Glossy = 0.25; rm.Reflectivity = 0.12;
                    break;
                case "gloss":
                    rm.Ambient = 1.0; rm.Diffuse = 1.0; rm.Specular = 0.75; rm.Glossy = 0.50; rm.Reflectivity = 0.25;
                    break;
                case "metallic":
                    rm.Ambient = 1.0; rm.Diffuse = 0.85; rm.Specular = 0.70; rm.Glossy = 0.35; rm.Reflectivity = 0.30;
                    break;
                default: // satin
                    rm.Ambient = 1.0; rm.Diffuse = 1.0; rm.Specular = 0.38; rm.Glossy = 0.12; rm.Reflectivity = 0.07;
                    break;
            }
        }

        private static void ApplyImageTextures(
            ISldWorks app,
            IModelDoc2 doc,
            Dictionary<string, object> args,
            List<ResolvedTarget> targets,
            List<string> rawTexPaths,
            bool copyToProject,
            int boardCols,
            int boardRows,
            string sheen,
            string p2mPreset,
            List<Dictionary<string, object>> appliedLog,
            List<Dictionary<string, object>> seamWarnings)
        {
            string docPath = doc.GetPathName();
            string docDir = !string.IsNullOrEmpty(docPath) ? Path.GetDirectoryName(docPath) : Path.GetTempPath();
            string texDir = Path.Combine(docDir, "textures");

            // 1. Copy external images into <doc_dir>\textures\ if requested
            List<string> permanentPaths = new List<string>();
            foreach (string raw in rawTexPaths)
            {
                if (string.IsNullOrWhiteSpace(raw) || !File.Exists(raw))
                    throw new FileNotFoundException("Texture image not found: " + raw);

                if (copyToProject && !raw.StartsWith(texDir, StringComparison.OrdinalIgnoreCase))
                {
                    Directory.CreateDirectory(texDir);
                    string dst = Path.Combine(texDir, Path.GetFileName(raw));
                    if (!File.Exists(dst))
                        File.Copy(raw, dst, false);
                    permanentPaths.Add(dst);
                }
                else
                {
                    permanentPaths.Add(raw);
                }
            }

            // 2. Slice multi-board sheets into seam-free individual board images if requested
            List<string> finalPool = new List<string>();
            if ((boardCols > 1 || boardRows > 1) && permanentPaths.Count == 1)
            {
                finalPool = SliceBoardSheet(permanentPaths[0], Math.Max(1, boardCols), Math.Max(1, boardRows));
            }
            else
            {
                finalPool = permanentPaths;
            }

            // 3. Determine real-world texture dimensions (meters) from provided width/height + pixel aspect ratio
            double? widthIn = JsonHelper.GetNullableDouble(args, "width_in");
            double? heightIn = JsonHelper.GetNullableDouble(args, "height_in");
            double? widthMm = JsonHelper.GetNullableDouble(args, "width_mm");
            double? heightMm = JsonHelper.GetNullableDouble(args, "height_mm");

            if (!widthIn.HasValue && widthMm.HasValue) widthIn = widthMm.Value / 25.4;
            if (!heightIn.HasValue && heightMm.HasValue) heightIn = heightMm.Value / 25.4;

            double aspect = ReadImageAspect(finalPool[0]);
            bool fixedAspect = !(widthIn.HasValue && heightIn.HasValue);

            double resolvedWIn, resolvedHIn;
            if (widthIn.HasValue && heightIn.HasValue)
            {
                resolvedWIn = widthIn.Value;
                resolvedHIn = heightIn.Value;
            }
            else if (heightIn.HasValue)
            {
                resolvedHIn = heightIn.Value;
                resolvedWIn = resolvedHIn * aspect;
            }
            else if (widthIn.HasValue)
            {
                resolvedWIn = widthIn.Value;
                resolvedHIn = resolvedWIn / aspect;
            }
            else
            {
                // Sensible woodworking fallback if neither provided
                resolvedHIn = 36.0;
                resolvedWIn = resolvedHIn * aspect;
            }

            string grainDir = (JsonHelper.GetString(args, "grain_direction", "auto_long") ?? "auto_long").Trim().ToLowerInvariant();
            string srcGrainAxis = (JsonHelper.GetString(args, "source_grain_axis", "vertical") ?? "vertical").Trim().ToLowerInvariant();
            double explicitRot = JsonHelper.GetDouble(args, "rotation_deg", 0.0);
            bool varyOffsets = JsonHelper.GetBool(args, "vary_offsets", true);
            bool allowTiling = JsonHelper.GetBool(args, "allow_tiling", false);
            int seed = JsonHelper.GetInt(args, "seed", 20261215);
            Random rng = new Random(seed);

            string p2mPath = ResolveP2mPath(app, p2mPreset, "satin_walnut");
            IModelDocExtension ext = doc.Extension;

            for (int i = 0; i < targets.Count; i++)
            {
                ResolvedTarget t = targets[i];
                string chosenTex = finalPool.Count == 1
                    ? finalPool[0]
                    : finalPool[(varyOffsets ? rng.Next(finalPool.Count) : i % finalPool.Count)];

                // Compute target in-plane spans (in inches) for auto long-ways grain & seam checking
                ComputeInPlaneSpansIn(t, out double horizIn, out double vertIn);
                double rotDeg = ResolveRotationDeg(grainDir, srcGrainAxis, explicitRot, horizIn, vertIn, varyOffsets, rng);

                // Seam check: compare longest target span along grain vs mapped texture span along grain
                if (!allowTiling && t.BoxM != null)
                {
                    double longestSpanIn = Math.Max(horizIn, vertIn);
                    double texGrainSpanIn = (srcGrainAxis == "horizontal") ? resolvedWIn : Math.Max(resolvedWIn, resolvedHIn);
                    if (longestSpanIn > texGrainSpanIn + 0.5)
                    {
                        seamWarnings.Add(new Dictionary<string, object>
                        {
                            { "target", t.Name },
                            { "target_span_in", Math.Round(longestSpanIn, 2) },
                            { "texture_span_in", Math.Round(texGrainSpanIn, 2) },
                            { "shortfall_in", Math.Round(longestSpanIn - texGrainSpanIn, 2) },
                            { "message", string.Format("Texture span ({0:0.#}\") is shorter than '{1}' ({2:0.#}\"), which would create a mid-part seam. Regenerate a longer texture or set allow_tiling=true.", texGrainSpanIn, t.Name, longestSpanIn) }
                        });
                    }
                }

                double xOffM = 0.0, yOffM = 0.0;
                if (varyOffsets)
                {
                    // Deterministic non-repetitive crop offset within the texture tile
                    xOffM = (rng.NextDouble() * resolvedWIn * 0.85) * IN_TO_M;
                    yOffM = (rng.NextDouble() * resolvedHIn * 0.85) * IN_TO_M;
                }

                RenderMaterial rm = (RenderMaterial)ext.CreateRenderMaterial(p2mPath);
                rm.TextureFilename = chosenTex;
                rm.MappingType = 4; // Box mapping
                rm.FixedAspectRatio = fixedAspect;
                rm.Width = resolvedWIn * IN_TO_M;
                rm.Height = resolvedHIn * IN_TO_M;
                rm.RotationAngle = rotDeg;
                if (varyOffsets)
                {
                    rm.XPosition = xOffM;
                    rm.YPosition = yOffM;
                }
                rm.DoubleSided = true;
                ApplySheen(rm, sheen);
                rm.ColorForm = 4;
                rm.PrimaryColor = 0xFFFFFF;
                rm.AddEntity(t.Entity);

                int id1 = 0, id2 = 0;
                ext.AddDisplayStateSpecificRenderMaterial(rm, (int)swDisplayStateOpts_e.swThisDisplayState, null, out id1, out id2);

                appliedLog.Add(new Dictionary<string, object>
                {
                    { "target", t.Name },
                    { "kind", t.Kind },
                    { "texture", Path.GetFileName(chosenTex) },
                    { "width_in", Math.Round(resolvedWIn, 2) },
                    { "height_in", Math.Round(resolvedHIn, 2) },
                    { "rotation_deg", Math.Round(rotDeg, 1) },
                    { "x_offset_in", Math.Round(xOffM * M_TO_IN, 2) },
                    { "y_offset_in", Math.Round(yOffM * M_TO_IN, 2) }
                });
            }
        }

        private static List<string> SliceBoardSheet(string sheetPath, int cols, int rows)
        {
            string dir = Path.GetDirectoryName(sheetPath);
            string stem = Path.GetFileNameWithoutExtension(sheetPath);
            string sliceDir = Path.Combine(dir, stem + "_slices");
            Directory.CreateDirectory(sliceDir);

            List<string> results = new List<string>();
            using (Bitmap src = new Bitmap(sheetPath))
            {
                double colW = (double)src.Width / cols;
                double rowH = (double)src.Height / rows;
                int idx = 0;
                for (int r = 0; r < rows; r++)
                {
                    for (int c = 0; c < cols; c++)
                    {
                        idx++;
                        string outPath = Path.Combine(sliceDir, string.Format("{0}_slice_{1:00}.jpg", stem, idx));
                        if (!File.Exists(outPath))
                        {
                            int trimX = cols > 1 ? (int)Math.Round(colW * 0.08) : 0;
                            int trimY = rows > 1 ? (int)Math.Round(rowH * 0.08) : 0;
                            int x0 = (int)Math.Round(c * colW) + trimX;
                            int y0 = (int)Math.Round(r * rowH) + trimY;
                            int w = Math.Max(16, (int)Math.Round(colW) - 2 * trimX);
                            int h = Math.Max(16, (int)Math.Round(rowH) - 2 * trimY);
                            if (x0 + w > src.Width) w = src.Width - x0;
                            if (y0 + h > src.Height) h = src.Height - y0;
                            using (Bitmap crop = src.Clone(new Rectangle(x0, y0, w, h), src.PixelFormat))
                            {
                                crop.Save(outPath, ImageFormat.Jpeg);
                            }
                        }
                        results.Add(outPath);
                    }
                }
            }
            return results;
        }

        private static double ReadImageAspect(string imgPath)
        {
            try
            {
                using (Image img = Image.FromFile(imgPath))
                {
                    if (img.Height > 0)
                        return (double)img.Width / img.Height;
                }
            }
            catch { }
            return 4.0 / 3.0;
        }

        private static void ComputeInPlaneSpansIn(ResolvedTarget t, out double horizIn, out double vertIn)
        {
            horizIn = 12.0;
            vertIn = 12.0;
            if (t.BoxM == null || t.BoxM.Length < 6) return;

            double dx = (t.BoxM[3] - t.BoxM[0]) * M_TO_IN;
            double dy = (t.BoxM[4] - t.BoxM[1]) * M_TO_IN;
            double dz = (t.BoxM[5] - t.BoxM[2]) * M_TO_IN;

            if (t.Normal != null && t.Normal.Length >= 3)
            {
                double nx = Math.Abs(t.Normal[0]);
                double ny = Math.Abs(t.Normal[1]);
                double nz = Math.Abs(t.Normal[2]);
                if (ny >= nx && ny >= nz)
                {
                    // Horizontal face (XZ plane): horiz = X, vert = Z
                    horizIn = dx;
                    vertIn = dz;
                    return;
                }
                if (nx >= ny && nx >= nz)
                {
                    // Side vertical face (YZ plane): horiz = Z, vert = Y
                    horizIn = dz;
                    vertIn = dy;
                    return;
                }
            }

            // Default (front/vertical body or face): horiz = max(dx, dz), vert = dy
            horizIn = Math.Max(dx, dz);
            vertIn = dy;
        }

        private static double ResolveRotationDeg(
            string grainDir,
            string srcGrainAxis,
            double explicitRot,
            double horizIn,
            double vertIn,
            bool varyOffsets,
            Random rng)
        {
            if (grainDir == "angle")
                return ((explicitRot % 360.0) + 360.0) % 360.0;

            if (srcGrainAxis == "none")
                return varyOffsets ? (rng.Next(4) * 90.0) : 0.0;

            bool wantHoriz;
            if (grainDir == "horizontal") wantHoriz = true;
            else if (grainDir == "vertical") wantHoriz = false;
            else
            {
                // auto_long: align grain along longest dimension; alternate on near-squares if vary_offsets
                if (Math.Abs(horizIn - vertIn) < 0.5 && varyOffsets)
                    wantHoriz = (rng.Next(2) == 0);
                else
                    wantHoriz = (horizIn > vertIn);
            }

            bool srcIsVert = (srcGrainAxis != "horizontal");
            if (srcIsVert)
                return wantHoriz ? 90.0 : 0.0;
            else
                return wantHoriz ? 0.0 : 90.0;
        }

        private static void ApplySolidColor(
            ISldWorks app,
            IModelDoc2 doc,
            List<ResolvedTarget> targets,
            string colorHex,
            string sheen,
            string p2mPreset,
            List<Dictionary<string, object>> appliedLog)
        {
            ParseHexRgb(colorHex, out int r, out int g, out int b);
            double[] mp = BuildMaterialPropsForSheen(r / 255.0, g / 255.0, b / 255.0, sheen);

            foreach (ResolvedTarget t in targets)
            {
                if (t.Entity is IBody2 body)
                {
                    body.MaterialPropertyValues2 = mp;
                }
                else if (t.Entity is IFace2 face)
                {
                    face.MaterialPropertyValues = mp;
                }
                else if (t.Entity is IFeature feat)
                {
                    feat.SetMaterialPropertyValues2(mp, (int)swInConfigurationOpts_e.swThisConfiguration, null);
                }

                appliedLog.Add(new Dictionary<string, object>
                {
                    { "target", t.Name },
                    { "kind", t.Kind },
                    { "color_hex", string.Format("#{0:X2}{1:X2}{2:X2}", r, g, b) },
                    { "sheen", sheen }
                });
            }

            // Ensure matte has zero reflectivity on the created color.p2m RenderMaterials
            if (sheen == "matte")
            {
                object[] rms = doc.Extension.GetRenderMaterials2((int)swDisplayStateOpts_e.swThisDisplayState, null) as object[];
                if (rms != null)
                {
                    HashSet<string> targetNames = new HashSet<string>(targets.Select(x => x.Name), StringComparer.OrdinalIgnoreCase);
                    foreach (object rmo in rms)
                    {
                        IRenderMaterial rm = rmo as IRenderMaterial;
                        if (rm == null) continue;
                        object[] ents = rm.GetEntities() as object[];
                        if (ents != null && ents.Any(e => e is IBody2 bd && targetNames.Contains(bd.Name)))
                        {
                            rm.Diffuse = 0.90;
                            rm.Specular = 0.02;
                            rm.Glossy = 0.0;
                            rm.Reflectivity = 0.0;
                        }
                    }
                }
            }
        }

        private static void ApplyP2mPreset(
            ISldWorks app,
            IModelDoc2 doc,
            List<ResolvedTarget> targets,
            string p2mPreset,
            string sheen,
            List<Dictionary<string, object>> appliedLog)
        {
            string p2mPath = ResolveP2mPath(app, p2mPreset, "satin_white");
            IModelDocExtension ext = doc.Extension;
            RenderMaterial rm = (RenderMaterial)ext.CreateRenderMaterial(p2mPath);
            if (!string.IsNullOrEmpty(sheen) && sheen != "satin")
                ApplySheen(rm, sheen);

            foreach (ResolvedTarget t in targets)
            {
                rm.AddEntity(t.Entity);
                appliedLog.Add(new Dictionary<string, object>
                {
                    { "target", t.Name },
                    { "kind", t.Kind },
                    { "p2m", Path.GetFileName(p2mPath) }
                });
            }

            int id1 = 0, id2 = 0;
            ext.AddDisplayStateSpecificRenderMaterial(rm, (int)swDisplayStateOpts_e.swThisDisplayState, null, out id1, out id2);
        }

        private static void RotateExistingAppearances(
            ISldWorks app,
            IModelDoc2 doc,
            List<ResolvedTarget> targets,
            double deltaDeg,
            List<Dictionary<string, object>> appliedLog)
        {
            IModelDocExtension ext = doc.Extension;
            List<IRenderMaterial> allRms = (ext.GetRenderMaterials2((int)swDisplayStateOpts_e.swThisDisplayState, null) as object[])?
                .OfType<IRenderMaterial>().ToList() ?? new List<IRenderMaterial>();

            foreach (ResolvedTarget t in targets)
            {
                IRenderMaterial faceRm = null, featRm = null, bodyRm = null;
                IBody2 ownerBody = t.Entity is IFace2 fc ? fc.GetBody() as IBody2 : t.Entity as IBody2;
                IFeature ownerFeat = t.Entity is IFace2 fc2 ? fc2.GetFeature() as IFeature : t.Entity as IFeature;

                foreach (IRenderMaterial rm in allRms)
                {
                    object[] ents = rm.GetEntities() as object[];
                    if (ents == null) continue;
                    foreach (object e in ents)
                    {
                        if (t.Entity is IFace2 tf && e is IFace2 ef && app.IsSame(ef, tf) == (int)swObjectEquality.swObjectSame)
                            faceRm = rm;
                        else if (ownerFeat != null && e is IFeature eft && string.Equals(eft.Name, ownerFeat.Name, StringComparison.OrdinalIgnoreCase))
                            featRm = rm;
                        else if (ownerBody != null && e is IBody2 eb && string.Equals(eb.Name, ownerBody.Name, StringComparison.OrdinalIgnoreCase))
                            bodyRm = rm;
                    }
                }

                IRenderMaterial src = faceRm ?? featRm ?? bodyRm;
                if (src == null) continue;

                double oldRot = src.RotationAngle;
                double newRot = (((oldRot + deltaDeg) % 360.0) + 360.0) % 360.0;

                if ((faceRm != null && faceRm.GetEntitiesCount() == 1 && t.Kind == "face") ||
                    (bodyRm != null && bodyRm.GetEntitiesCount() == 1 && t.Kind == "body"))
                {
                    src.RotationAngle = newRot;
                }
                else
                {
                    RenderMaterial rmNew = (RenderMaterial)ext.CreateRenderMaterial(src.FileName);
                    if (!string.IsNullOrEmpty(src.TextureFilename))
                        rmNew.TextureFilename = src.TextureFilename;
                    rmNew.MappingType = src.MappingType;
                    rmNew.FixedAspectRatio = src.FixedAspectRatio;
                    rmNew.Width = src.Width;
                    rmNew.Height = src.Height;
                    rmNew.RotationAngle = newRot;
                    rmNew.DoubleSided = src.DoubleSided;
                    rmNew.Ambient = src.Ambient;
                    rmNew.Diffuse = src.Diffuse;
                    rmNew.Specular = src.Specular;
                    rmNew.Reflectivity = src.Reflectivity;
                    rmNew.ColorForm = src.ColorForm;
                    rmNew.PrimaryColor = src.PrimaryColor;
                    rmNew.AddEntity(t.Entity);

                    int id1 = 0, id2 = 0;
                    ext.AddDisplayStateSpecificRenderMaterial(rmNew, (int)swDisplayStateOpts_e.swThisDisplayState, null, out id1, out id2);
                }

                appliedLog.Add(new Dictionary<string, object>
                {
                    { "target", t.Name },
                    { "kind", t.Kind },
                    { "old_rotation_deg", Math.Round(oldRot, 1) },
                    { "new_rotation_deg", Math.Round(newRot, 1) }
                });
            }
        }

        private static void ParseHexRgb(string hex, out int r, out int g, out int b)
        {
            string h = (hex ?? string.Empty).Trim().TrimStart('#');
            if (h.Length != 6 ||
                !int.TryParse(h.Substring(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out r) ||
                !int.TryParse(h.Substring(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out g) ||
                !int.TryParse(h.Substring(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out b))
            {
                throw new ArgumentException("Invalid color_hex (expected 6-digit hex like #C6E3E8): " + hex);
            }
        }

        private static double[] BuildMaterialPropsForSheen(double r, double g, double b, string sheen)
        {
            // [R, G, B, Ambient, Diffuse, Specularity, Shininess, Transparency, Emission]
            switch (sheen)
            {
                case "matte":
                    return new[] { r, g, b, 1.0, 0.90, 0.02, 0.05, 0.0, 0.0 };
                case "semi_gloss":
                    return new[] { r, g, b, 1.0, 0.95, 0.55, 0.35, 0.0, 0.0 };
                case "gloss":
                    return new[] { r, g, b, 1.0, 1.00, 0.75, 0.60, 0.0, 0.0 };
                case "metallic":
                    return new[] { r, g, b, 1.0, 0.85, 0.70, 0.50, 0.0, 0.0 };
                default: // satin
                    return new[] { r, g, b, 1.0, 0.95, 0.38, 0.25, 0.0, 0.0 };
            }
        }

        private static byte[] CaptureCurrentViewPng(IModelDoc2 doc)
        {
            string tmpBmp = Path.Combine(Path.GetTempPath(), "sw_mcp_appview_" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".bmp");
            try
            {
                if (!doc.SaveBMP(tmpBmp, 0, 0) || !File.Exists(tmpBmp))
                    return null;
                using (Image bmp = Image.FromFile(tmpBmp))
                using (MemoryStream ms = new MemoryStream())
                {
                    bmp.Save(ms, ImageFormat.Png);
                    return ms.ToArray();
                }
            }
            catch
            {
                return null;
            }
            finally
            {
                try { if (File.Exists(tmpBmp)) File.Delete(tmpBmp); } catch { }
            }
        }
    }
}
