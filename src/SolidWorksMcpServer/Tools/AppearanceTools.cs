using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SolidWorksMcpServer.Core;
using SolidWorksMcpServer.Protocol;

namespace SolidWorksMcpServer.Tools
{
    /// <summary>
    /// Fast, native 1-call appearance and texturing tool (sw_apply_appearance) with
    /// configuration + linked Display State isolation, selection-aware face/body disambiguation,
    /// 3D Box-Mapping wood grain alignment (including companion +90 deg YZ side-face grain fix),
    /// without-replacement slice permutation, per-body bounding-box UV anchoring, seam checks,
    /// and viewport preservation.
    /// </summary>
    public static class AppearanceTools
    {
        private const double IN_TO_M = 0.0254;
        private const double M_TO_IN = 39.37007874015748;
        private const double RAD_TO_DEG = 180.0 / Math.PI;
        private const double SEAM_EPS_IN = 0.05;

        public sealed class BoxMappingPlan
        {
            public string PrimaryPlane;
            public string ChosenGrainAxis3D;
            public double BodyRotationDeg;
            public bool NeedsYzSideFaceCompanion;
            public double YzCompanionRotationDeg;
            public double XOffsetIn;
            public double YOffsetIn;
            public double YzXOffsetIn;
            public double YzYOffsetIn;
            public double TexPeriodUIn;
            public double TexPeriodVIn;
            public double BodySpanUIn;
            public double BodySpanVIn;
            public bool HasSeamU;
            public bool HasSeamV;
            public double? SeamCoordUIn;
            public double? SeamCoordVIn;
            public double ShortfallUIn;
            public double ShortfallVIn;
        }

        private static readonly Dictionary<string, string> BuiltInP2mPresets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "texture", @"texture.p2m" },
            { "custom_texture", @"texture.p2m" },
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
                { "target_doc", JsonHelper.Prop("string", null) },
                { "configuration", JsonHelper.Prop("string", "Config to activate/create.") },
                { "create_configuration_if_missing", JsonHelper.Prop("boolean", null, true) },
                { "link_display_states", JsonHelper.Prop("boolean", null) },
                { "display_state", JsonHelper.Prop("string", null) },
                { "clear_existing", JsonHelper.Prop("boolean", null, true) },
                { "target_mode", JsonHelper.Prop("string", null, "selection", new[] { "selection", "bodies", "faces", "features", "folder", "all_untextured", "part" }) },
                { "selection_scope", JsonHelper.Prop("string", null, "ask", new[] { "ask", "faces", "bodies" }) },
                { "targets", JsonHelper.ArrayProp("string", "Body/feature/folder names.") },
                { "face_normal_filter", JsonHelper.Prop("string", "+x,-x,±x,+y,-y,±y,+z,-z,±z.") },
                { "texture_path", JsonHelper.Prop("string", null) },
                { "texture_paths", JsonHelper.ArrayProp("string", null) },
                { "board_columns", JsonHelper.Prop("integer", "Vertical slice count.") },
                { "board_rows", JsonHelper.Prop("integer", "Horizontal slice count.") },
                { "copy_to_project", JsonHelper.Prop("boolean", null, true) },
                { "width_in", JsonHelper.Prop("number", null) },
                { "height_in", JsonHelper.Prop("number", null) },
                { "width_mm", JsonHelper.Prop("number", null) },
                { "height_mm", JsonHelper.Prop("number", null) },
                { "grain_direction", JsonHelper.Prop("string", null, "auto_long", new[] { "auto_long", "horizontal", "vertical", "parquet", "angle" }) },
                { "source_grain_axis", JsonHelper.Prop("string", null, "vertical", new[] { "vertical", "horizontal", "none" }) },
                { "rotation_deg", JsonHelper.Prop("number", null) },
                { "rotate_delta_deg", JsonHelper.Prop("number", "Rotate existing by +deg.") },
                { "align_to_body_bbox", JsonHelper.Prop("boolean", null, true) },
                { "vary_offsets", JsonHelper.Prop("boolean", null, true) },
                { "x_offset_in", JsonHelper.Prop("number", null) },
                { "y_offset_in", JsonHelper.Prop("number", null) },
                { "allow_tiling", JsonHelper.Prop("boolean", null, false) },
                { "seed", JsonHelper.Prop("integer", null) },
                { "color_hex", JsonHelper.Prop("string", "Hex color (#RRGGBB).") },
                { "sheen", JsonHelper.Prop("string", null, "satin", new[] { "matte", "satin", "semi_gloss", "gloss", "metallic" }) },
                { "p2m_preset", JsonHelper.Prop("string", "Preset or .p2m path.") },
                { "preserve_viewport", JsonHelper.Prop("boolean", null, true) },
                { "capture_current_view", JsonHelper.Prop("boolean", null, false) },
                { "operations", JsonHelper.ArrayProp("object", "Batch appearance specs.") }
            };
            PostEditPipeline.AddSchemaProperties(props, defaultReturnSummary: false);

            host.RegisterTool(new McpToolDefinition
            {
                Name = "sw_apply_appearance",
                Description = "Apply texture, color, sheen, or .p2m appearance to bodies/faces/features (or batch 'operations').",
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
            public double[] Normal; // non-null for planar faces
        }

        private sealed class ClonedMaterialSnapshot
        {
            public string FileName;
            public string TextureFilename;
            public int MappingType;
            public bool FixedAspectRatio;
            public double Width;
            public double Height;
            public double RotationDeg;
            public double XPosition;
            public double YPosition;
            public bool DoubleSided;
            public double Ambient;
            public double Diffuse;
            public double Specular;
            public double Glossy;
            public double Reflectivity;
            public int ColorForm;
            public int PrimaryColor;
            public List<object> SurvivingEntities;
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

        private static Dictionary<string, object> MergeAppearanceOpArgs(
            Dictionary<string, object> rootArgs,
            Dictionary<string, object> opArgs)
        {
            Dictionary<string, object> merged = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            if (rootArgs != null)
            {
                foreach (KeyValuePair<string, object> kv in rootArgs)
                {
                    if (string.Equals(kv.Key, "operations", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(kv.Key, "save_after", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(kv.Key, "capture_quad", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(kv.Key, "capture_current_view", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(kv.Key, "return_summary", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    merged[kv.Key] = kv.Value;
                }
            }
            if (opArgs != null)
            {
                foreach (KeyValuePair<string, object> kv in opArgs)
                    merged[kv.Key] = kv.Value;
            }
            return merged;
        }

        private static bool ExecuteSingleAppearanceOp(
            ISldWorks app,
            IModelDoc2 doc,
            Dictionary<string, object> opArgs,
            out Dictionary<string, object> opPayload,
            out bool isError,
            out bool isClarification)
        {
            isError = false;
            isClarification = false;

            List<string> explicitTargets = JsonHelper.GetStringList(opArgs, "targets");
            string faceNormalFilter = JsonHelper.GetString(opArgs, "face_normal_filter");
            string targetMode = (JsonHelper.GetString(opArgs, "target_mode") ?? string.Empty).Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(targetMode))
            {
                if (!string.IsNullOrWhiteSpace(faceNormalFilter))
                    targetMode = "faces";
                else
                    targetMode = explicitTargets.Count > 0 ? "bodies" : "selection";
            }
            string selectionScope = (JsonHelper.GetString(opArgs, "selection_scope", "ask") ?? "ask").Trim().ToLowerInvariant();

            // 1. If targetMode == "selection", check face vs. body clarification BEFORE mutating configurations
            if (targetMode == "selection")
            {
                ResolveTargets(app, doc, targetMode, selectionScope, explicitTargets, faceNormalFilter, out Dictionary<string, object> preClarify);
                if (preClarify != null)
                {
                    opPayload = preClarify;
                    isClarification = true;
                    return false;
                }
            }

            // 2. Prepare configuration & linked Display State (if requested) before acquiring final body/face COM handles
            if (!PrepareConfigurationAndDisplayState(
                doc,
                opArgs,
                out string activeConfigName,
                out string activeDisplayStateName,
                out bool linkedDisplayStates,
                out bool configurationCreated,
                out bool displayStateCreated,
                out string cfgError))
            {
                opPayload = new Dictionary<string, object>
                {
                    { "applied", false },
                    { "error", cfgError }
                };
                isError = true;
                return false;
            }

            // 2b. In-place migration of custom external image textures onto Visualize-safe texture.p2m
            string earlyPreset = (JsonHelper.GetString(opArgs, "p2m_preset") ?? string.Empty).Trim();
            if (string.Equals(earlyPreset, "migrate_visualize_textures", StringComparison.OrdinalIgnoreCase))
            {
                bool allCfgs = string.IsNullOrWhiteSpace(JsonHelper.GetString(opArgs, "configuration"));
                opPayload = MigrateCustomTexturesToVisualizeP2m(app, doc, allCfgs);
                opPayload["linked_display_states"] = linkedDisplayStates;
                return true;
            }

            // 3. Resolve targets in active configuration
            List<ResolvedTarget> targets = ResolveTargets(app, doc, targetMode, selectionScope, explicitTargets, faceNormalFilter, out Dictionary<string, object> clarificationPayload);
            if (clarificationPayload != null)
            {
                opPayload = clarificationPayload;
                isClarification = true;
                return false;
            }

            if (targets.Count == 0)
            {
                opPayload = new Dictionary<string, object>
                {
                    { "applied", false },
                    { "error", "No matching targets resolved. Highlight faces/bodies in SOLIDWORKS or pass target_mode + targets." },
                    { "target_mode", targetMode },
                    { "configuration", activeConfigName },
                    { "display_state", activeDisplayStateName }
                };
                isError = true;
                return false;
            }

            // 4. Check rotate_delta_deg mode (in-place rotation of existing appearance)
            double? rotateDelta = JsonHelper.GetNullableDouble(opArgs, "rotate_delta_deg");
            List<Dictionary<string, object>> appliedLog = new List<Dictionary<string, object>>();
            List<Dictionary<string, object>> seamWarnings = new List<Dictionary<string, object>>();
            int clearedCount = 0;

            if (rotateDelta.HasValue)
            {
                RotateExistingAppearances(app, doc, targets, rotateDelta.Value, activeDisplayStateName, appliedLog);
            }
            else
            {
                // 5. Validate appearance source BEFORE clearing prior appearances
                string colorHex = JsonHelper.GetString(opArgs, "color_hex");
                string sheen = (JsonHelper.GetString(opArgs, "sheen", "satin") ?? "satin").Trim().ToLowerInvariant();
                string p2mPreset = JsonHelper.GetString(opArgs, "p2m_preset");
                string singleTex = JsonHelper.GetString(opArgs, "texture_path");
                List<string> texPool = JsonHelper.GetStringList(opArgs, "texture_paths");
                if (!string.IsNullOrWhiteSpace(singleTex) && texPool.Count == 0)
                    texPool.Add(singleTex);

                if (texPool.Count == 0 && string.IsNullOrWhiteSpace(colorHex) && string.IsNullOrWhiteSpace(p2mPreset))
                {
                    opPayload = new Dictionary<string, object>
                    {
                        { "applied", false },
                        { "error", "Provide texture_path/texture_paths, color_hex, p2m_preset, or rotate_delta_deg." }
                    };
                    isError = true;
                    return false;
                }

                if (JsonHelper.GetBool(opArgs, "clear_existing", true))
                {
                    clearedCount = ClearTargetAppearancesInDisplayState(app, doc, targets, activeDisplayStateName);
                }

                bool copyToProject = JsonHelper.GetBool(opArgs, "copy_to_project", true);
                int boardCols = JsonHelper.GetInt(opArgs, "board_columns", 0);
                int boardRows = JsonHelper.GetInt(opArgs, "board_rows", 0);

                if (texPool.Count > 0)
                {
                    ApplyImageTextures(
                        app,
                        doc,
                        opArgs,
                        targets,
                        texPool,
                        copyToProject,
                        boardCols,
                        boardRows,
                        sheen,
                        p2mPreset,
                        activeConfigName,
                        activeDisplayStateName,
                        appliedLog,
                        seamWarnings);
                }
                else if (!string.IsNullOrWhiteSpace(colorHex))
                {
                    ApplySolidColor(app, doc, targets, colorHex, sheen, p2mPreset, activeDisplayStateName, appliedLog);
                }
                else
                {
                    ApplyP2mPreset(app, doc, targets, p2mPreset, sheen, activeDisplayStateName, appliedLog);
                }
            }

            opPayload = new Dictionary<string, object>
            {
                { "applied", true },
                { "document", doc.GetTitle() },
                { "configuration", activeConfigName },
                { "configuration_created", configurationCreated },
                { "display_state", activeDisplayStateName },
                { "display_state_created", displayStateCreated },
                { "linked_display_states", linkedDisplayStates },
                { "cleared_prior_materials", clearedCount },
                { "target_mode", targetMode },
                { "applied_count", appliedLog.Count },
                { "items", appliedLog },
                { "seam_warnings", seamWarnings },
                { "has_seam_warnings", seamWarnings.Count > 0 }
            };
            return true;
        }

        private static McpToolResult HandleApplyAppearance(SwConnectionManager swMgr, Dictionary<string, object> args)
        {
            IModelDoc2 doc = swMgr.RequireModel(JsonHelper.GetString(args, "target_doc"));
            ISldWorks app = swMgr.GetApp(false);

            bool preserveViewport = JsonHelper.GetBool(args, "preserve_viewport", true);
            ViewportSnapshot vpSnap = preserveViewport ? CaptureViewport(doc) : null;

            List<object> ops = JsonHelper.GetList(args, "operations");
            Dictionary<string, object> payload;

            if (ops.Count > 0)
            {
                List<Dictionary<string, object>> opResults = new List<Dictionary<string, object>>();
                List<Dictionary<string, object>> allSeamWarnings = new List<Dictionary<string, object>>();
                int totalApplied = 0;
                int totalCleared = 0;

                for (int i = 0; i < ops.Count; i++)
                {
                    Dictionary<string, object> rawOp = ops[i] as Dictionary<string, object>
                        ?? JsonHelper.DeserializeDict(JsonHelper.Serialize(ops[i]));
                    if (rawOp == null) continue;

                    Dictionary<string, object> mergedOp = MergeAppearanceOpArgs(args, rawOp);
                    if (!ExecuteSingleAppearanceOp(app, doc, mergedOp, out Dictionary<string, object> opPayload, out bool opErr, out bool opClarify))
                    {
                        opPayload["operation_index"] = i;
                        if (preserveViewport && vpSnap != null)
                            RestoreViewport(app, doc, vpSnap);
                        return McpToolResult.JsonText(opPayload, isError: opErr && !opClarify);
                    }

                    totalApplied += JsonHelper.GetInt(opPayload, "applied_count", 0);
                    totalCleared += JsonHelper.GetInt(opPayload, "cleared_prior_materials", 0);
                    if (opPayload.TryGetValue("seam_warnings", out object swObj) && swObj is List<Dictionary<string, object>> swList)
                        allSeamWarnings.AddRange(swList);
                    opResults.Add(opPayload);
                }

                payload = new Dictionary<string, object>
                {
                    { "applied", true },
                    { "document", doc.GetTitle() },
                    { "batch_count", opResults.Count },
                    { "applied_count", totalApplied },
                    { "cleared_prior_materials", totalCleared },
                    { "operations", opResults },
                    { "seam_warnings", allSeamWarnings },
                    { "has_seam_warnings", allSeamWarnings.Count > 0 }
                };
            }
            else
            {
                if (!ExecuteSingleAppearanceOp(app, doc, args, out payload, out bool isErr, out bool isClarify))
                {
                    if (preserveViewport && vpSnap != null && !isClarify)
                        RestoreViewport(app, doc, vpSnap);
                    return McpToolResult.JsonText(payload, isError: isErr && !isClarify);
                }
            }

            try { doc.Extension.UpdateRenderMaterialsInSceneGraph(true); } catch { }
            doc.ClearSelection2(true);
            doc.GraphicsRedraw2();

            // Optional in-place current-view screenshot (never moves the camera!)
            byte[] currentViewPng = null;
            if (JsonHelper.GetBool(args, "capture_current_view", false))
            {
                currentViewPng = CaptureCurrentViewPng(doc);
            }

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

        internal static string[] AsStringArray(object comArray)
        {
            if (comArray == null) return new string[0];
            if (comArray is string[] sa) return sa.Where(s => !string.IsNullOrEmpty(s)).ToArray();
            if (comArray is object[] oa)
            {
                return oa
                    .Select(x => x != null ? x.ToString() : null)
                    .Where(s => !string.IsNullOrEmpty(s))
                    .ToArray();
            }
            return new string[0];
        }

        private static bool PrepareConfigurationAndDisplayState(
            IModelDoc2 doc,
            Dictionary<string, object> args,
            out string activeConfigName,
            out string activeDisplayStateName,
            out bool linkedDisplayStates,
            out bool configurationCreated,
            out bool displayStateCreated,
            out string errorMessage)
        {
            activeConfigName = string.Empty;
            activeDisplayStateName = string.Empty;
            linkedDisplayStates = false;
            configurationCreated = false;
            displayStateCreated = false;
            errorMessage = null;

            IConfigurationManager cfgMgr = doc.ConfigurationManager;
            string reqConfig = (JsonHelper.GetString(args, "configuration") ?? string.Empty).Trim();
            string reqDisplayState = (JsonHelper.GetString(args, "display_state") ?? string.Empty).Trim();
            bool createIfMissing = JsonHelper.GetBool(args, "create_configuration_if_missing", true);
            bool hasExplicitLink = args != null && args.ContainsKey("link_display_states");
            bool wantLink = hasExplicitLink
                ? JsonHelper.GetBool(args, "link_display_states", true)
                : !string.IsNullOrEmpty(reqConfig);

            // 1. Set LinkDisplayStatesToConfigurations BEFORE creating any new configuration
            // so SOLIDWORKS automatically allocates a dedicated linked Display State per configuration.
            if (cfgMgr != null && (hasExplicitLink || !string.IsNullOrEmpty(reqConfig)))
            {
                try { cfgMgr.LinkDisplayStatesToConfigurations = wantLink; } catch { }
                try { doc.Extension.LinkedDisplayState = wantLink; } catch { }
            }

            // 2. Activate or create requested configuration
            if (!string.IsNullOrEmpty(reqConfig))
            {
                string[] allCfgs = AsStringArray(doc.GetConfigurationNames());
                string existingMatch = allCfgs.FirstOrDefault(c => string.Equals(c, reqConfig, StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrEmpty(existingMatch))
                {
                    if (!string.Equals(cfgMgr?.ActiveConfiguration?.Name, existingMatch, StringComparison.OrdinalIgnoreCase))
                    {
                        doc.ShowConfiguration2(existingMatch);
                    }
                }
                else
                {
                    if (!createIfMissing)
                    {
                        errorMessage = string.Format(
                            "Configuration '{0}' does not exist in '{1}'. Available: [{2}]. Pass create_configuration_if_missing=true to create it.",
                            reqConfig, doc.GetTitle(), string.Join(", ", allCfgs));
                        return false;
                    }

                    IConfiguration created = null;
                    if (cfgMgr != null)
                    {
                        try
                        {
                            created = cfgMgr.AddConfiguration2(reqConfig, reqConfig, "", 0, "", "", true);
                        }
                        catch { }
                    }
                    if (created == null)
                    {
                        try
                        {
                            created = doc.AddConfiguration3(reqConfig, reqConfig, "", 0) as IConfiguration;
                        }
                        catch { }
                    }

                    doc.ShowConfiguration2(reqConfig);
                    if (created == null && !string.Equals(cfgMgr?.ActiveConfiguration?.Name, reqConfig, StringComparison.OrdinalIgnoreCase))
                    {
                        errorMessage = string.Format("Failed to create or activate configuration '{0}' in '{1}'.", reqConfig, doc.GetTitle());
                        return false;
                    }
                    configurationCreated = true;
                }
            }

            IConfiguration activeCfg = cfgMgr?.ActiveConfiguration;
            activeConfigName = activeCfg?.Name ?? string.Empty;

            // 3. Activate or isolate Display State on the active configuration
            if (activeCfg != null)
            {
                string[] cfgDs = AsStringArray(activeCfg.GetDisplayStates());
                string currentDs = cfgDs.Length > 0 ? cfgDs[0] : string.Empty;

                if (!string.IsNullOrEmpty(reqDisplayState))
                {
                    string dsMatch = cfgDs.FirstOrDefault(d => string.Equals(d, reqDisplayState, StringComparison.OrdinalIgnoreCase));
                    if (!string.IsNullOrEmpty(dsMatch))
                    {
                        if (!string.Equals(currentDs, dsMatch, StringComparison.OrdinalIgnoreCase))
                            activeCfg.ApplyDisplayState(dsMatch);
                    }
                    else
                    {
                        if (activeCfg.CreateDisplayState(reqDisplayState))
                        {
                            activeCfg.ApplyDisplayState(reqDisplayState);
                            displayStateCreated = true;
                        }
                    }
                }
                else if (wantLink && !string.IsNullOrEmpty(currentDs))
                {
                    // Guard against pre-existing configurations that were created while LinkDisplayStatesToConfigurations=false
                    // and therefore still share the exact same Display State name with another configuration.
                    bool sharedWithOtherConfig = false;
                    foreach (string otherCfgName in AsStringArray(doc.GetConfigurationNames()))
                    {
                        if (string.Equals(otherCfgName, activeConfigName, StringComparison.OrdinalIgnoreCase))
                            continue;
                        IConfiguration otherCfg = doc.GetConfigurationByName(otherCfgName) as IConfiguration;
                        if (otherCfg == null) continue;
                        string[] otherDs = AsStringArray(otherCfg.GetDisplayStates());
                        if (otherDs.Any(d => string.Equals(d, currentDs, StringComparison.OrdinalIgnoreCase)))
                        {
                            sharedWithOtherConfig = true;
                            break;
                        }
                    }

                    if (sharedWithOtherConfig)
                    {
                        string dedicatedDs = MakeUniqueDisplayStateName(doc, activeConfigName + "_DS");
                        if (activeCfg.CreateDisplayState(dedicatedDs))
                        {
                            activeCfg.ApplyDisplayState(dedicatedDs);
                            displayStateCreated = true;
                        }
                    }
                }

                string[] refreshedDs = AsStringArray(activeCfg.GetDisplayStates());
                activeDisplayStateName = refreshedDs.Length > 0 ? refreshedDs[0] : currentDs;
            }

            if (cfgMgr != null)
            {
                try { linkedDisplayStates = cfgMgr.LinkDisplayStatesToConfigurations; } catch { linkedDisplayStates = wantLink; }
            }
            return true;
        }

        private static string MakeUniqueDisplayStateName(IModelDoc2 doc, string baseName)
        {
            HashSet<string> used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string cfgName in AsStringArray(doc.GetConfigurationNames()))
            {
                IConfiguration cfg = doc.GetConfigurationByName(cfgName) as IConfiguration;
                if (cfg == null) continue;
                foreach (string ds in AsStringArray(cfg.GetDisplayStates()))
                    used.Add(ds);
            }

            if (!used.Contains(baseName))
                return baseName;

            for (int i = 2; i < 1000; i++)
            {
                string cand = baseName + "_" + i;
                if (!used.Contains(cand))
                    return cand;
            }
            return baseName + "_" + Guid.NewGuid().ToString("N").Substring(0, 6);
        }

        private static void AddRenderMaterialToActiveDisplayState(
            IModelDocExtension ext,
            RenderMaterial rm,
            string activeDisplayStateName,
            out int id1,
            out int id2)
        {
            id1 = 0;
            id2 = 0;
            bool ok = false;
            if (!string.IsNullOrWhiteSpace(activeDisplayStateName))
            {
                try
                {
                    ok = ext.AddDisplayStateSpecificRenderMaterial(
                        rm,
                        (int)swDisplayStateOpts_e.swSpecifyDisplayState,
                        new string[] { activeDisplayStateName },
                        out id1,
                        out id2);
                }
                catch
                {
                    ok = false;
                }
            }
            if (!ok)
            {
                ext.AddDisplayStateSpecificRenderMaterial(
                    rm,
                    (int)swDisplayStateOpts_e.swThisDisplayState,
                    null,
                    out id1,
                    out id2);
            }
        }

        private static int ClearTargetAppearancesInDisplayState(
            ISldWorks app,
            IModelDoc2 doc,
            List<ResolvedTarget> targets,
            string activeDisplayStateName)
        {
            if (doc == null || targets == null || targets.Count == 0)
                return 0;

            bool matchesPartRoot = targets.Any(t => t.Kind == "part");
            HashSet<string> targetBodyNames = new HashSet<string>(
                targets.Where(t => t.Kind == "body" && !string.IsNullOrEmpty(t.Name)).Select(t => t.Name),
                StringComparer.OrdinalIgnoreCase);
            HashSet<string> targetFeatureNames = new HashSet<string>(
                targets.Where(t => t.Kind == "feature" && !string.IsNullOrEmpty(t.Name)).Select(t => t.Name),
                StringComparer.OrdinalIgnoreCase);
            List<IFace2> targetFaces = targets
                .Where(t => t.Kind == "face" && t.Entity is IFace2)
                .Select(t => (IFace2)t.Entity)
                .ToList();

            // 1. Clear configuration-specific MaterialPropertyValues overrides on swThisConfiguration ONLY
            foreach (ResolvedTarget t in targets)
            {
                if (t.Entity is IBody2 body)
                {
                    try { body.RemoveMaterialProperty((int)swInConfigurationOpts_e.swThisConfiguration, null); } catch { }
                    object[] faces = body.GetFaces() as object[];
                    if (faces != null)
                    {
                        foreach (object fo in faces)
                        {
                            if (fo is IFace2 bFace)
                            {
                                try { bFace.RemoveMaterialProperty2((int)swInConfigurationOpts_e.swThisConfiguration, null); } catch { }
                            }
                        }
                    }
                }
                else if (t.Entity is IFace2 face)
                {
                    try { face.RemoveMaterialProperty2((int)swInConfigurationOpts_e.swThisConfiguration, null); } catch { }
                }
                else if (t.Entity is IFeature feat)
                {
                    try { feat.RemoveMaterialProperty2((int)swInConfigurationOpts_e.swThisConfiguration, null); } catch { }
                }
            }

            // 2. Unlink or remove display-state-specific IRenderMaterials overlapping targets in activeDisplayStateName,
            // preserving both other Display States and any non-targeted entities sharing an IRenderMaterial in this Display State.
            IModelDocExtension ext = doc.Extension;
            object[] rms = ext.GetRenderMaterials2((int)swDisplayStateOpts_e.swThisDisplayState, null) as object[];
            if (rms == null || rms.Length == 0)
                return 0;

            int cleared = 0;
            List<ClonedMaterialSnapshot> clonesToRestore = new List<ClonedMaterialSnapshot>();

            foreach (object rmo in rms)
            {
                IRenderMaterial rm = rmo as IRenderMaterial;
                if (rm == null) continue;

                int entCount = rm.GetEntitiesCount();
                object[] ents = entCount > 0 ? (rm.GetEntities() as object[]) : null;

                List<object> matched = new List<object>();
                List<object> surviving = new List<object>();

                if (ents != null)
                {
                    foreach (object eo in ents)
                    {
                        if (eo == null) continue;
                        bool isHit = false;
                        if (eo is IPartDoc || eo is IModelDoc2)
                        {
                            isHit = matchesPartRoot;
                        }
                        else if (eo is IBody2 eb)
                        {
                            isHit = matchesPartRoot || targetBodyNames.Contains(eb.Name ?? string.Empty);
                        }
                        else if (eo is IFace2 ef)
                        {
                            IBody2 ownerBody = ef.GetBody() as IBody2;
                            if (matchesPartRoot || (ownerBody != null && targetBodyNames.Contains(ownerBody.Name ?? string.Empty)))
                            {
                                isHit = true;
                            }
                            else if (targetFaces.Count > 0 && app != null)
                            {
                                isHit = targetFaces.Any(tf => app.IsSame(ef, tf) == (int)swObjectEquality.swObjectSame);
                            }
                        }
                        else if (eo is IFeature eft)
                        {
                            isHit = matchesPartRoot || targetFeatureNames.Contains(eft.Name ?? string.Empty);
                        }

                        if (isHit) matched.Add(eo);
                        else surviving.Add(eo);
                    }
                }

                if (matched.Count == 0 && entCount > 0)
                    continue;

                if (surviving.Count > 0 && !string.IsNullOrEmpty(rm.FileName))
                {
                    clonesToRestore.Add(new ClonedMaterialSnapshot
                    {
                        FileName = rm.FileName,
                        TextureFilename = rm.TextureFilename,
                        MappingType = rm.MappingType,
                        FixedAspectRatio = rm.FixedAspectRatio,
                        Width = rm.Width,
                        Height = rm.Height,
                        RotationDeg = NormalizeAngleDeg(rm.RotationAngle * RAD_TO_DEG),
                        XPosition = rm.XPosition,
                        YPosition = rm.YPosition,
                        DoubleSided = rm.DoubleSided,
                        Ambient = rm.Ambient,
                        Diffuse = rm.Diffuse,
                        Specular = rm.Specular,
                        Glossy = rm.Glossy,
                        Reflectivity = rm.Reflectivity,
                        ColorForm = rm.ColorForm,
                        PrimaryColor = rm.PrimaryColor,
                        SurvivingEntities = surviving
                    });
                }

                string[] linkedStates = AsStringArray(rm.GetLinkedDisplayStates());
                string[] otherStates = !string.IsNullOrWhiteSpace(activeDisplayStateName)
                    ? linkedStates.Where(s => !string.Equals(s, activeDisplayStateName, StringComparison.OrdinalIgnoreCase)).ToArray()
                    : new string[0];

                bool detached = false;
                if (otherStates.Length > 0)
                {
                    try
                    {
                        detached = rm.SetLinkedDisplayStates((int)swDisplayStateOpts_e.swSpecifyDisplayState, otherStates);
                    }
                    catch
                    {
                        detached = false;
                    }
                }

                if (!detached)
                {
                    rm.GetMaterialIds(out int id1, out int id2);
                    try
                    {
                        if (ext.DeleteDisplayStateSpecificRenderMaterial(new int[] { id1 }, new int[] { id2 }))
                            detached = true;
                    }
                    catch { }
                    if (!detached && otherStates.Length == 0)
                    {
                        try
                        {
                            if (ext.DeleteRenderMaterial(id1, true))
                                detached = true;
                        }
                        catch { }
                    }
                }

                if (detached)
                    cleared++;
            }

            // Re-attach surviving non-target entities in activeDisplayStateName so untouched bodies keep their materials
            string swExeDir = app != null ? app.GetExecutablePath() : null;
            foreach (ClonedMaterialSnapshot snap in clonesToRestore)
            {
                try
                {
                    string cloneP2m = NeedsVisualizeTextureP2mMigration(snap.FileName, snap.TextureFilename, swExeDir)
                        ? ResolveImageTextureP2mPath(app, null)
                        : snap.FileName;
                    RenderMaterial clone = (RenderMaterial)ext.CreateRenderMaterial(cloneP2m);
                    if (clone == null) continue;
                    if (!string.IsNullOrEmpty(snap.TextureFilename) && File.Exists(snap.TextureFilename))
                        clone.TextureFilename = snap.TextureFilename;
                    clone.MappingType = snap.MappingType;
                    clone.FixedAspectRatio = snap.FixedAspectRatio;
                    clone.Width = snap.Width;
                    clone.Height = snap.Height;
                    clone.RotationAngle = snap.RotationDeg;
                    clone.XPosition = snap.XPosition;
                    clone.YPosition = snap.YPosition;
                    clone.DoubleSided = snap.DoubleSided;
                    clone.Ambient = snap.Ambient;
                    clone.Diffuse = snap.Diffuse;
                    clone.Specular = snap.Specular;
                    clone.Glossy = snap.Glossy;
                    clone.Reflectivity = snap.Reflectivity;
                    clone.ColorForm = snap.ColorForm;
                    clone.PrimaryColor = snap.PrimaryColor;
                    foreach (object ent in snap.SurvivingEntities)
                        clone.AddEntity(ent);
                    AddRenderMaterialToActiveDisplayState(ext, clone, activeDisplayStateName, out _, out _);
                }
                catch { }
            }

            return cleared;
        }

        private static List<ResolvedTarget> ResolveTargets(
            ISldWorks app,
            IModelDoc2 doc,
            string targetMode,
            string selectionScope,
            List<string> explicitTargets,
            string faceNormalFilter,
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
                        {
                            if (MatchesFaceNormalFilter(fc, faceNormalFilter))
                                list.Add(MakeFaceTarget(fc, idx++));
                        }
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
            else if (targetMode == "faces")
            {
                ISelectionMgr selMgr = doc.SelectionManager as ISelectionMgr;
                int selCount = selMgr != null ? selMgr.GetSelectedObjectCount2(-1) : 0;
                if (explicitTargets.Count == 0 && selCount > 0)
                {
                    int idx = 1;
                    for (int i = 1; i <= selCount; i++)
                    {
                        if (selMgr.GetSelectedObject6(i, -1) is IFace2 fc && MatchesFaceNormalFilter(fc, faceNormalFilter))
                            list.Add(MakeFaceTarget(fc, idx++));
                    }
                    if (list.Count > 0)
                        return list;
                }

                List<IBody2> candidateBodies = explicitTargets.Count > 0
                    ? explicitTargets
                        .Select(n => allBodies.FirstOrDefault(b => string.Equals(b.Name, n, StringComparison.OrdinalIgnoreCase)))
                        .Where(b => b != null)
                        .ToList()
                    : allBodies;

                foreach (IBody2 b in candidateBodies)
                {
                    object[] faces = b.GetFaces() as object[];
                    if (faces == null) continue;
                    int idx = 1;
                    foreach (object fo in faces)
                    {
                        if (fo is IFace2 fc && MatchesFaceNormalFilter(fc, faceNormalFilter))
                            list.Add(MakeFaceTarget(fc, idx++));
                    }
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

        public static bool MatchesFaceNormalVector(double[] normal, string filterSpec)
        {
            if (string.IsNullOrWhiteSpace(filterSpec))
                return true;
            if (normal == null || normal.Length < 3)
                return false;

            double nx = normal[0], ny = normal[1], nz = normal[2];
            double mag = Math.Sqrt(nx * nx + ny * ny + nz * nz);
            if (mag < 1e-6)
                return false;
            nx /= mag; ny /= mag; nz /= mag;

            string f = filterSpec.Trim().ToLowerInvariant().Replace(" ", "");
            const double cosTol = 0.85;
            switch (f)
            {
                case "+x": return nx >= cosTol;
                case "-x": return nx <= -cosTol;
                case "x":
                case "±x":
                case "+-x":
                case "-+x": return Math.Abs(nx) >= cosTol;
                case "+y": return ny >= cosTol;
                case "-y": return ny <= -cosTol;
                case "y":
                case "±y":
                case "+-y":
                case "-+y": return Math.Abs(ny) >= cosTol;
                case "+z": return nz >= cosTol;
                case "-z": return nz <= -cosTol;
                case "z":
                case "±z":
                case "+-z":
                case "-+z": return Math.Abs(nz) >= cosTol;
                default: return true;
            }
        }

        private static bool MatchesFaceNormalFilter(IFace2 fc, string filterSpec)
        {
            if (string.IsNullOrWhiteSpace(filterSpec))
                return true;
            if (fc == null)
                return false;
            try
            {
                ISurface surf = fc.GetSurface() as ISurface;
                if (surf != null && !surf.IsPlane())
                    return false;
                return MatchesFaceNormalVector(fc.Normal as double[], filterSpec);
            }
            catch
            {
                return false;
            }
        }

        private static List<IFace2> CollectYzBoxProjectedFaces(IBody2 body)
        {
            List<IFace2> yzFaces = new List<IFace2>();
            if (body == null) return yzFaces;
            try
            {
                object[] faces = body.GetFaces() as object[];
                if (faces == null) return yzFaces;
                foreach (object fo in faces)
                {
                    if (!(fo is IFace2 fc)) continue;
                    ISurface surf = fc.GetSurface() as ISurface;
                    if (surf != null && surf.IsPlane())
                    {
                        double[] n = fc.Normal as double[];
                        if (n == null || n.Length < 3) continue;
                        double ax = Math.Abs(n[0]), ay = Math.Abs(n[1]), az = Math.Abs(n[2]);
                        if ((ax + ay + az) > 1e-6 && ax > ay && ax > az)
                            yzFaces.Add(fc);
                    }
                }
            }
            catch { }
            return yzFaces;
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
            double[] normal = null;
            try
            {
                ISurface surf = fc.GetSurface() as ISurface;
                if (surf == null || surf.IsPlane())
                    normal = fc.Normal as double[];
            }
            catch { }
            return new ResolvedTarget
            {
                Entity = fc,
                Kind = "face",
                Name = string.Format("{0}:Face#{1}", b != null ? b.Name : "Body", idx),
                BoxM = fc.GetBox() as double[],
                Normal = normal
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

        /// <summary>
        /// Selects SOLIDWORKS's generic <c>data\graphics\Materials\texture.p2m</c> (<c>"sw_shader" texture</c>)
        /// whenever a custom external 2D image texture is applied. Built-in SOLIDWORKS species/stone/fabric
        /// <c>.p2m</c> presets map to predefined <c>DsPbrMaterial</c> shaders in SOLIDWORKS Visualize
        /// (<c>p2mToDspbr.dat</c>) that discard <c>IRenderMaterial.TextureFilename</c> and substitute stock
        /// library textures, whereas <c>texture.p2m</c> imports custom images at 1:1 scale without collapsing slices.
        /// </summary>
        public static string SelectVisualizeSafeImageP2mPath(string swExecutableDir, string requestedPresetOrPath)
        {
            string swDir = (swExecutableDir ?? string.Empty).Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string matRoot = string.IsNullOrEmpty(swDir)
                ? Path.Combine("data", "graphics", "Materials")
                : Path.Combine(swDir, "data", "graphics", "Materials");
            string defaultTexP2m = Path.Combine(matRoot, "texture.p2m");

            if (!string.IsNullOrWhiteSpace(requestedPresetOrPath))
            {
                string key = requestedPresetOrPath.Trim();
                if (!BuiltInP2mPresets.ContainsKey(key) &&
                    Path.IsPathRooted(key) &&
                    key.EndsWith(".p2m", StringComparison.OrdinalIgnoreCase))
                {
                    bool insideSwInstall = !string.IsNullOrEmpty(swDir) &&
                        key.StartsWith(swDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
                    if (!insideSwInstall && File.Exists(key))
                        return key;
                    if (string.Equals(Path.GetFileName(key), "texture.p2m", StringComparison.OrdinalIgnoreCase) && File.Exists(key))
                        return key;
                }
            }

            return defaultTexP2m;
        }

        /// <summary>
        /// Returns true when an existing <c>IRenderMaterial</c> carries a custom external image file in
        /// <paramref name="textureFilename"/> while still bound to a built-in SOLIDWORKS species/stone/fabric
        /// <c>.p2m</c> shader (instead of <c>texture.p2m</c>) that SOLIDWORKS Visualize would override with a stock DsPBR material.
        /// </summary>
        public static bool NeedsVisualizeTextureP2mMigration(string currentP2mFileName, string textureFilename, string swExecutableDir)
        {
            if (string.IsNullOrWhiteSpace(textureFilename))
                return false;

            string tex = textureFilename.Trim();
            if (!Path.IsPathRooted(tex))
                return false;

            string swDir = (swExecutableDir ?? string.Empty).Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!string.IsNullOrEmpty(swDir) &&
                tex.StartsWith(swDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string curP2m = (currentP2mFileName ?? string.Empty).Trim();
            if (string.Equals(Path.GetFileName(curP2m), "texture.p2m", StringComparison.OrdinalIgnoreCase))
                return false;

            if (!string.IsNullOrEmpty(curP2m) &&
                Path.IsPathRooted(curP2m) &&
                !string.IsNullOrEmpty(swDir) &&
                !curP2m.StartsWith(swDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return true;
        }

        private static string ResolveImageTextureP2mPath(ISldWorks app, string requestedPresetOrPath)
        {
            string swDir = app != null ? app.GetExecutablePath() : string.Empty;
            string cand = SelectVisualizeSafeImageP2mPath(swDir, requestedPresetOrPath);
            if (File.Exists(cand))
                return cand;
            return ResolveP2mPath(app, requestedPresetOrPath, "texture");
        }

        /// <summary>
        /// Upgrades all custom-image <c>IRenderMaterial</c> appearances in <paramref name="doc"/> onto
        /// <c>data\graphics\Materials\texture.p2m</c> in-place so SOLIDWORKS Visualize imports their custom
        /// <c>TextureFilename</c>, exact 3D Box-Mapping UVs, rotations, sheens, and Display States at 1:1 scale.
        /// </summary>
        public static Dictionary<string, object> MigrateCustomTexturesToVisualizeP2m(
            ISldWorks app,
            IModelDoc2 doc,
            bool includeAllConfigurations = true)
        {
            if (app == null) throw new ArgumentNullException(nameof(app));
            if (doc == null) throw new ArgumentNullException(nameof(doc));

            string swDir = app.GetExecutablePath();
            string textureP2mPath = ResolveImageTextureP2mPath(app, null);
            IModelDocExtension ext = doc.Extension;
            IConfigurationManager cfgMgr = doc.ConfigurationManager;

            string origCfgName = cfgMgr?.ActiveConfiguration?.Name ?? string.Empty;
            string[] origCfgDs = cfgMgr?.ActiveConfiguration != null
                ? AsStringArray(cfgMgr.ActiveConfiguration.GetDisplayStates())
                : new string[0];
            string origDsName = origCfgDs.Length > 0 ? origCfgDs[0] : string.Empty;

            string[] configNames = includeAllConfigurations
                ? AsStringArray(doc.GetConfigurationNames())
                : (!string.IsNullOrEmpty(origCfgName) ? new[] { origCfgName } : new string[0]);
            if (configNames.Length == 0 && !string.IsNullOrEmpty(origCfgName))
                configNames = new[] { origCfgName };

            HashSet<string> visitedDisplayStates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            List<Dictionary<string, object>> migratedItems = new List<Dictionary<string, object>>();
            int inspectedCount = 0;
            int alreadyCleanCount = 0;

            foreach (string cfgName in configNames)
            {
                if (!string.IsNullOrEmpty(cfgName) &&
                    !string.Equals(cfgMgr?.ActiveConfiguration?.Name, cfgName, StringComparison.OrdinalIgnoreCase))
                {
                    doc.ShowConfiguration2(cfgName);
                }

                IConfiguration cfg = cfgMgr?.ActiveConfiguration ?? (!string.IsNullOrEmpty(cfgName) ? doc.GetConfigurationByName(cfgName) as IConfiguration : null);
                string[] dsList = cfg != null ? AsStringArray(cfg.GetDisplayStates()) : new[] { string.Empty };
                if (dsList.Length == 0) dsList = new[] { string.Empty };
                string cfgStartDs = dsList[0];

                foreach (string dsName in dsList)
                {
                    string visitKey = string.IsNullOrEmpty(dsName) ? ("__cfg__:" + cfgName) : dsName;
                    if (!visitedDisplayStates.Add(visitKey))
                        continue;

                    if (cfg != null && !string.IsNullOrEmpty(dsName))
                    {
                        try { cfg.ApplyDisplayState(dsName); } catch { }
                    }

                    object[] rms = ext.GetRenderMaterials2((int)swDisplayStateOpts_e.swThisDisplayState, null) as object[];
                    if (rms == null || rms.Length == 0)
                        continue;

                    foreach (object rmo in rms)
                    {
                        IRenderMaterial rm = rmo as IRenderMaterial;
                        if (rm == null) continue;
                        inspectedCount++;

                        string texPath = rm.TextureFilename;
                        string oldP2mFull = rm.FileName;
                        if (!NeedsVisualizeTextureP2mMigration(oldP2mFull, texPath, swDir))
                        {
                            if (!string.IsNullOrWhiteSpace(texPath) &&
                                string.Equals(Path.GetFileName(oldP2mFull ?? string.Empty), "texture.p2m", StringComparison.OrdinalIgnoreCase))
                            {
                                alreadyCleanCount++;
                            }
                            continue;
                        }

                        if (!File.Exists(texPath))
                            continue;

                        int entCount = rm.GetEntitiesCount();
                        object[] ents = entCount > 0 ? (rm.GetEntities() as object[]) : null;
                        int mappingType = rm.MappingType;
                        bool fixedAspect = rm.FixedAspectRatio;
                        double widthM = rm.Width;
                        double heightM = rm.Height;
                        double rotDeg = NormalizeAngleDeg(rm.RotationAngle * RAD_TO_DEG);
                        double xPosM = rm.XPosition;
                        double yPosM = rm.YPosition;
                        bool doubleSided = rm.DoubleSided;
                        double ambient = rm.Ambient;
                        double diffuse = rm.Diffuse;
                        double specular = rm.Specular;
                        double glossy = rm.Glossy;
                        double reflectivity = rm.Reflectivity;
                        int primaryColor = (rm.ColorForm == 4 && rm.PrimaryColor != 0) ? rm.PrimaryColor : 0xFFFFFF;

                        string[] linkedStates = AsStringArray(rm.GetLinkedDisplayStates());
                        string[] otherStates = !string.IsNullOrEmpty(dsName)
                            ? linkedStates.Where(s => !string.Equals(s, dsName, StringComparison.OrdinalIgnoreCase)).ToArray()
                            : new string[0];

                        bool detached = false;
                        if (otherStates.Length > 0)
                        {
                            try
                            {
                                detached = rm.SetLinkedDisplayStates((int)swDisplayStateOpts_e.swSpecifyDisplayState, otherStates);
                            }
                            catch { detached = false; }
                        }
                        if (!detached)
                        {
                            rm.GetMaterialIds(out int id1, out int id2);
                            try
                            {
                                if (ext.DeleteDisplayStateSpecificRenderMaterial(new int[] { id1 }, new int[] { id2 }))
                                    detached = true;
                            }
                            catch { }
                            if (!detached && otherStates.Length == 0)
                            {
                                try
                                {
                                    if (ext.DeleteRenderMaterial(id1, true))
                                        detached = true;
                                }
                                catch { }
                            }
                        }

                        RenderMaterial rmNew = (RenderMaterial)ext.CreateRenderMaterial(textureP2mPath);
                        if (rmNew == null)
                            continue;

                        rmNew.TextureFilename = texPath;
                        rmNew.MappingType = mappingType;
                        rmNew.FixedAspectRatio = fixedAspect;
                        rmNew.Width = widthM;
                        rmNew.Height = heightM;
                        rmNew.RotationAngle = rotDeg;
                        rmNew.XPosition = xPosM;
                        rmNew.YPosition = yPosM;
                        rmNew.DoubleSided = doubleSided;
                        rmNew.Ambient = ambient;
                        rmNew.Diffuse = diffuse;
                        rmNew.Specular = specular;
                        rmNew.Glossy = glossy;
                        rmNew.Reflectivity = reflectivity;
                        rmNew.ColorForm = 4;
                        rmNew.PrimaryColor = primaryColor;

                        if (ents != null && ents.Length > 0)
                        {
                            foreach (object e in ents)
                            {
                                if (e != null) rmNew.AddEntity(e);
                            }
                        }
                        else
                        {
                            rmNew.AddEntity(doc);
                        }

                        AddRenderMaterialToActiveDisplayState(ext, rmNew, dsName, out _, out _);

                        migratedItems.Add(new Dictionary<string, object>
                        {
                            { "configuration", cfgName },
                            { "display_state", dsName },
                            { "old_p2m", Path.GetFileName(oldP2mFull ?? string.Empty) },
                            { "new_p2m", Path.GetFileName(textureP2mPath) },
                            { "texture", Path.GetFileName(texPath) },
                            { "entity_count", ents != null ? ents.Length : 1 },
                            { "rotation_deg", Math.Round(rotDeg, 1) }
                        });
                    }
                }

                if (cfg != null && !string.IsNullOrEmpty(cfgStartDs) && dsList.Length > 1)
                {
                    try { cfg.ApplyDisplayState(cfgStartDs); } catch { }
                }
            }

            if (!string.IsNullOrEmpty(origCfgName) &&
                !string.Equals(cfgMgr?.ActiveConfiguration?.Name, origCfgName, StringComparison.OrdinalIgnoreCase))
            {
                try { doc.ShowConfiguration2(origCfgName); } catch { }
            }
            if (!string.IsNullOrEmpty(origDsName) && cfgMgr?.ActiveConfiguration != null)
            {
                try { cfgMgr.ActiveConfiguration.ApplyDisplayState(origDsName); } catch { }
            }

            try { ext.UpdateRenderMaterialsInSceneGraph(true); } catch { }
            try { doc.GraphicsRedraw2(); } catch { }

            return new Dictionary<string, object>
            {
                { "applied", true },
                { "mode", "migrate_visualize_textures" },
                { "document", doc.GetTitle() },
                { "configuration", origCfgName },
                { "display_state", origDsName },
                { "configurations_scanned", configNames.Length },
                { "display_states_scanned", visitedDisplayStates.Count },
                { "materials_inspected", inspectedCount },
                { "already_visualize_safe", alreadyCleanCount },
                { "migrated_count", migratedItems.Count },
                { "applied_count", migratedItems.Count },
                { "items", migratedItems },
                { "seam_warnings", new List<Dictionary<string, object>>() },
                { "has_seam_warnings", false }
            };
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

        public static int ResolveEffectiveSeed(int? explicitSeed, string configurationName, string displayStateName)
        {
            if (explicitSeed.HasValue)
                return explicitSeed.Value;

            bool hasConfigContext =
                (!string.IsNullOrWhiteSpace(configurationName) && !string.Equals(configurationName.Trim(), "Default", StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrWhiteSpace(displayStateName) && !string.Equals(displayStateName.Trim(), "Display State-1", StringComparison.OrdinalIgnoreCase));

            if (!hasConfigContext && string.IsNullOrWhiteSpace(configurationName) && string.IsNullOrWhiteSpace(displayStateName))
                return 20261215;

            string key = ((configurationName ?? string.Empty).Trim().ToLowerInvariant()) + "|" +
                         ((displayStateName ?? string.Empty).Trim().ToLowerInvariant());
            uint hash = 2166136261u;
            for (int i = 0; i < key.Length; i++)
            {
                hash ^= key[i];
                hash *= 16777619u;
            }
            int positive = (int)(hash & 0x7FFFFFFFu);
            return positive == 0 ? 20261215 : positive;
        }

        public static int[] BuildPermutationAssignment(int targetCount, int poolCount, bool vary, int seed)
        {
            if (targetCount <= 0) return new int[0];
            int[] assigned = new int[targetCount];
            if (poolCount <= 1)
                return assigned;

            if (!vary)
            {
                for (int i = 0; i < targetCount; i++)
                    assigned[i] = i % poolCount;
                return assigned;
            }

            Random rng = new Random(seed);
            int[] deck = new int[poolCount];
            int filled = 0;
            int prevLast = -1;

            while (filled < targetCount)
            {
                for (int k = 0; k < poolCount; k++)
                    deck[k] = k;
                for (int k = poolCount - 1; k > 0; k--)
                {
                    int j = rng.Next(k + 1);
                    int tmp = deck[k];
                    deck[k] = deck[j];
                    deck[j] = tmp;
                }
                if (prevLast >= 0 && poolCount >= 2 && deck[0] == prevLast)
                {
                    int swapIdx = 1 + rng.Next(poolCount - 1);
                    int tmp = deck[0];
                    deck[0] = deck[swapIdx];
                    deck[swapIdx] = tmp;
                }
                int take = Math.Min(poolCount, targetCount - filled);
                for (int k = 0; k < take; k++)
                    assigned[filled + k] = deck[k];
                prevLast = deck[take - 1];
                filled += take;
            }
            return assigned;
        }

        private static double NormalizeAngleDeg(double deg)
        {
            double norm = ((deg % 360.0) + 360.0) % 360.0;
            return Math.Abs(norm - 360.0) < 1e-6 ? 0.0 : norm;
        }

        private static bool IsQuarterTurnRotation(double rotDeg)
        {
            double rad = rotDeg * (Math.PI / 180.0);
            return Math.Abs(Math.Sin(rad)) > Math.Abs(Math.Cos(rad));
        }

        public static bool TryFindInteriorWrapSeam(
            double minCoordIn,
            double maxCoordIn,
            double offsetIn,
            double periodIn,
            out double seamCoordIn,
            double epsIn = SEAM_EPS_IN)
        {
            seamCoordIn = 0.0;
            double a = minCoordIn + epsIn;
            double b = maxCoordIn - epsIn;
            if (b <= a || periodIn <= 1e-6)
                return false;

            long kMin = (long)Math.Floor((a - offsetIn) / periodIn);
            long kMax = (long)Math.Floor((b - offsetIn) / periodIn);
            if (kMax > kMin)
            {
                seamCoordIn = offsetIn + (kMin + 1) * periodIn;
                return true;
            }
            return false;
        }

        private static double ComputeAxisAnchoredOffsetIn(
            double minCoordIn,
            double maxCoordIn,
            double periodIn,
            bool alignToBodyBbox,
            bool varyOffsets,
            double? explicitOffsetIn,
            double? secondaryMinIn,
            double? secondaryMaxIn,
            Random rng)
        {
            if (explicitOffsetIn.HasValue)
            {
                return alignToBodyBbox ? (minCoordIn + explicitOffsetIn.Value) : explicitOffsetIn.Value;
            }

            double spanIn = Math.Max(0.0, maxCoordIn - minCoordIn);
            if (!alignToBodyBbox)
            {
                if (!varyOffsets) return 0.0;
                return rng != null ? (rng.NextDouble() * periodIn * 0.85) : 0.0;
            }

            double slackIn = periodIn - spanIn;
            if (slackIn >= 0.0)
            {
                if (!varyOffsets || slackIn <= 1e-4 || rng == null)
                {
                    double baseOffset = minCoordIn;
                    if (secondaryMinIn.HasValue && secondaryMaxIn.HasValue && slackIn > 1e-4 &&
                        TryFindInteriorWrapSeam(secondaryMinIn.Value, secondaryMaxIn.Value, baseOffset, periodIn, out _))
                    {
                        for (int s = 1; s <= 16; s++)
                        {
                            double cand = minCoordIn - (slackIn * s / 16.0);
                            if (!TryFindInteriorWrapSeam(secondaryMinIn.Value, secondaryMaxIn.Value, cand, periodIn, out _))
                                return cand;
                        }
                    }
                    return baseOffset;
                }

                // Try up to 16 random draws within [0, slackIn] to also avoid wrap seams on any secondary cross-face
                double fallback = minCoordIn - rng.NextDouble() * slackIn;
                if (!secondaryMinIn.HasValue || !secondaryMaxIn.HasValue ||
                    !TryFindInteriorWrapSeam(secondaryMinIn.Value, secondaryMaxIn.Value, fallback, periodIn, out _))
                {
                    return fallback;
                }

                for (int attempt = 0; attempt < 15; attempt++)
                {
                    double cand = minCoordIn - rng.NextDouble() * slackIn;
                    if (!TryFindInteriorWrapSeam(secondaryMinIn.Value, secondaryMaxIn.Value, cand, periodIn, out _))
                        return cand;
                }
                return fallback;
            }

            // Texture is genuinely shorter than the body along this axis: stagger tiled planks from minCoordIn
            double tileShift = (varyOffsets && rng != null) ? (rng.NextDouble() * periodIn) : 0.0;
            return minCoordIn - tileShift;
        }

        public static BoxMappingPlan ComputeBoxMappingLayout(
            double[] boxM,
            double[] faceNormal,
            double texWidthIn,
            double texHeightIn,
            string grainDirection,
            string sourceGrainAxis,
            double explicitRotationDeg,
            bool alignToBodyBbox,
            bool varyOffsets,
            double? explicitXOffsetIn,
            double? explicitYOffsetIn,
            int targetIndex,
            Random rng)
        {
            string grainDir = (grainDirection ?? "auto_long").Trim().ToLowerInvariant();
            string srcAxis = (sourceGrainAxis ?? "vertical").Trim().ToLowerInvariant();

            double minX = 0.0, minY = 0.0, minZ = 0.0, maxX = 12.0, maxY = 12.0, maxZ = 1.0;
            bool hasBox = boxM != null && boxM.Length >= 6;
            if (hasBox)
            {
                minX = boxM[0] * M_TO_IN;
                minY = boxM[1] * M_TO_IN;
                minZ = boxM[2] * M_TO_IN;
                maxX = boxM[3] * M_TO_IN;
                maxY = boxM[4] * M_TO_IN;
                maxZ = boxM[5] * M_TO_IN;
            }

            double dx = Math.Max(0.0, maxX - minX);
            double dy = Math.Max(0.0, maxY - minY);
            double dz = Math.Max(0.0, maxZ - minZ);

            string primaryPlane;
            string chosenAxis3D;
            bool isFaceTarget = faceNormal != null && faceNormal.Length >= 3 &&
                                (Math.Abs(faceNormal[0]) + Math.Abs(faceNormal[1]) + Math.Abs(faceNormal[2])) > 1e-6;

            if (isFaceTarget)
            {
                double ax = Math.Abs(faceNormal[0]), ay = Math.Abs(faceNormal[1]), az = Math.Abs(faceNormal[2]);
                if (az >= ax && az >= ay) primaryPlane = "XY";
                else if (ay >= ax && ay > az) primaryPlane = "XZ";
                else primaryPlane = "YZ";

                if (grainDir == "angle") chosenAxis3D = "angle";
                else if (grainDir == "vertical") chosenAxis3D = (primaryPlane == "XZ") ? "Z" : "Y";
                else if (grainDir == "horizontal") chosenAxis3D = (primaryPlane == "YZ") ? "Z" : "X";
                else if (grainDir == "parquet")
                {
                    bool alt = (targetIndex % 2) == 1;
                    if (primaryPlane == "XY") chosenAxis3D = alt ? "X" : "Y";
                    else if (primaryPlane == "XZ") chosenAxis3D = alt ? "Z" : "X";
                    else chosenAxis3D = alt ? "Z" : "Y";
                }
                else
                {
                    // auto_long on a face: compare the face's two in-plane spans
                    if (primaryPlane == "XY")
                        chosenAxis3D = (Math.Abs(dx - dy) < 0.05) ? (srcAxis == "horizontal" ? "X" : "Y") : (dx > dy ? "X" : "Y");
                    else if (primaryPlane == "XZ")
                        chosenAxis3D = (Math.Abs(dx - dz) < 0.05) ? (srcAxis == "horizontal" ? "X" : "Z") : (dx >= dz ? "X" : "Z");
                    else
                        chosenAxis3D = (Math.Abs(dy - dz) < 0.05) ? (srcAxis == "horizontal" ? "Y" : "Z") : (dy >= dz ? "Y" : "Z");
                }
            }
            else
            {
                if (grainDir == "angle")
                {
                    chosenAxis3D = "angle";
                    if (dz <= dx && dz <= dy) primaryPlane = "XY";
                    else if (dy <= dx && dy <= dz) primaryPlane = "XZ";
                    else primaryPlane = "YZ";
                }
                else
                {
                    if (grainDir == "vertical")
                    {
                        chosenAxis3D = "Y";
                    }
                    else if (grainDir == "horizontal")
                    {
                        chosenAxis3D = (dz > dx + 0.25) ? "Z" : "X";
                    }
                    else if (grainDir == "parquet")
                    {
                        string horizAxis = (dz > dx + 0.25) ? "Z" : "X";
                        chosenAxis3D = ((targetIndex % 2) == 0) ? "Y" : horizAxis;
                    }
                    else
                    {
                        // auto_long: deterministic longest 3D axis (keeps near-square XY tiles consistent instead of randomly rotating 90 deg)
                        if (Math.Abs(dx - dy) < 0.05 && dx >= dz)
                            chosenAxis3D = (srcAxis == "horizontal") ? "X" : "Y";
                        else if (dy >= dx && dy >= dz)
                            chosenAxis3D = "Y";
                        else if (dx >= dy && dx >= dz)
                            chosenAxis3D = "X";
                        else
                            chosenAxis3D = "Z";
                    }

                    if (chosenAxis3D == "Y")
                        primaryPlane = "XY";
                    else if (chosenAxis3D == "X")
                        primaryPlane = (dz > dy) ? "XZ" : "XY";
                    else
                        primaryPlane = (dy >= dx) ? "YZ" : "XZ";
                }
            }

            double bodyRotDeg;
            if (grainDir == "angle")
            {
                bodyRotDeg = NormalizeAngleDeg(explicitRotationDeg);
            }
            else if (srcAxis == "none")
            {
                bodyRotDeg = (varyOffsets && rng != null) ? (rng.Next(4) * 90.0) : 0.0;
            }
            else
            {
                // SOLIDWORKS MappingType=4 (Box Mapping) UV axes at RotationAngle=0:
                //   XY (±Z): U = X, V = Y
                //   XZ (±Y): U = X, V = Z
                //   YZ (±X): U = Y, V = Z
                bool wantGrainAlongU;
                if (primaryPlane == "XY") wantGrainAlongU = (chosenAxis3D == "X");
                else if (primaryPlane == "XZ") wantGrainAlongU = (chosenAxis3D == "X");
                else wantGrainAlongU = (chosenAxis3D == "Y");

                if (srcAxis == "horizontal")
                    bodyRotDeg = wantGrainAlongU ? 0.0 : 90.0;
                else
                    bodyRotDeg = wantGrainAlongU ? 90.0 : 0.0;
            }

            bool needsYzCompanion = !isFaceTarget &&
                                    grainDir != "angle" &&
                                    srcAxis != "none" &&
                                    chosenAxis3D == "Y" &&
                                    dy > 1e-4 && dz > 1e-4;
            double yzRotDeg = needsYzCompanion ? NormalizeAngleDeg(bodyRotDeg + 90.0) : bodyRotDeg;

            double minU, maxU, minV, maxV;
            double? secMinV = null, secMaxV = null;
            if (primaryPlane == "XY")
            {
                minU = minX; maxU = maxX;
                minV = minY; maxV = maxY;
                if (chosenAxis3D == "X" && dz > 1e-4) { secMinV = minZ; secMaxV = maxZ; }
            }
            else if (primaryPlane == "XZ")
            {
                minU = minX; maxU = maxX;
                minV = minZ; maxV = maxZ;
                if (chosenAxis3D == "X" && dy > 1e-4) { secMinV = minY; secMaxV = maxY; }
            }
            else
            {
                minU = minY; maxU = maxY;
                minV = minZ; maxV = maxZ;
            }

            bool swapUv = IsQuarterTurnRotation(bodyRotDeg);
            double periodU = swapUv ? texHeightIn : texWidthIn;
            double periodV = swapUv ? texWidthIn : texHeightIn;

            double xOffIn = hasBox
                ? ComputeAxisAnchoredOffsetIn(minU, maxU, periodU, alignToBodyBbox, varyOffsets, explicitXOffsetIn, null, null, rng)
                : (explicitXOffsetIn ?? 0.0);
            double yOffIn = hasBox
                ? ComputeAxisAnchoredOffsetIn(minV, maxV, periodV, alignToBodyBbox, varyOffsets, explicitYOffsetIn, secMinV, secMaxV, rng)
                : (explicitYOffsetIn ?? 0.0);

            double yzXOffIn = 0.0, yzYOffIn = 0.0;
            if (needsYzCompanion && hasBox)
            {
                bool swapYz = IsQuarterTurnRotation(yzRotDeg);
                double yzPeriodU = swapYz ? texHeightIn : texWidthIn;
                double yzPeriodV = swapYz ? texWidthIn : texHeightIn;
                yzXOffIn = ComputeAxisAnchoredOffsetIn(minY, maxY, yzPeriodU, alignToBodyBbox, varyOffsets, explicitXOffsetIn, null, null, rng);
                yzYOffIn = ComputeAxisAnchoredOffsetIn(minZ, maxZ, yzPeriodV, alignToBodyBbox, varyOffsets, explicitYOffsetIn, null, null, rng);
            }

            double spanU = Math.Max(0.0, maxU - minU);
            double spanV = Math.Max(0.0, maxV - minV);
            bool hasSeamU = false, hasSeamV = false;
            double seamU = 0.0, seamV = 0.0;
            if (hasBox)
            {
                hasSeamU = TryFindInteriorWrapSeam(minU, maxU, xOffIn, periodU, out seamU);
                hasSeamV = TryFindInteriorWrapSeam(minV, maxV, yOffIn, periodV, out seamV);
            }

            return new BoxMappingPlan
            {
                PrimaryPlane = primaryPlane,
                ChosenGrainAxis3D = chosenAxis3D,
                BodyRotationDeg = bodyRotDeg,
                NeedsYzSideFaceCompanion = needsYzCompanion,
                YzCompanionRotationDeg = yzRotDeg,
                XOffsetIn = xOffIn,
                YOffsetIn = yOffIn,
                YzXOffsetIn = yzXOffIn,
                YzYOffsetIn = yzYOffIn,
                TexPeriodUIn = periodU,
                TexPeriodVIn = periodV,
                BodySpanUIn = spanU,
                BodySpanVIn = spanV,
                HasSeamU = hasSeamU,
                HasSeamV = hasSeamV,
                SeamCoordUIn = hasSeamU ? (double?)Math.Round(seamU, 2) : null,
                SeamCoordVIn = hasSeamV ? (double?)Math.Round(seamV, 2) : null,
                ShortfallUIn = Math.Max(0.0, spanU - periodU),
                ShortfallVIn = Math.Max(0.0, spanV - periodV)
            };
        }

        private static string ComputeFileSha8(string filePath)
        {
            using (FileStream fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(fs);
                return string.Format(
                    CultureInfo.InvariantCulture,
                    "{0:x2}{1:x2}{2:x2}{3:x2}",
                    hash[0], hash[1], hash[2], hash[3]);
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
            string activeConfigName,
            string activeDisplayStateName,
            List<Dictionary<string, object>> appliedLog,
            List<Dictionary<string, object>> seamWarnings)
        {
            string docPath = doc.GetPathName();
            string docDir = !string.IsNullOrEmpty(docPath) ? Path.GetDirectoryName(docPath) : Path.GetTempPath();
            string texDir = Path.Combine(docDir, "textures");

            // 1. Copy external images into <doc_dir>\textures\ with content-hash suffix so regenerated
            // images with identical source filenames never serve stale files or stale SOLIDWORKS GPU texture caches.
            List<string> permanentPaths = new List<string>();
            foreach (string raw in rawTexPaths)
            {
                if (string.IsNullOrWhiteSpace(raw) || !File.Exists(raw))
                    throw new FileNotFoundException("Texture image not found: " + raw);

                string sha8 = ComputeFileSha8(raw);
                if (copyToProject)
                {
                    string stem = Path.GetFileNameWithoutExtension(raw);
                    string extName = Path.GetExtension(raw);
                    bool alreadyInTexDirWithHash =
                        raw.StartsWith(texDir, StringComparison.OrdinalIgnoreCase) &&
                        stem.EndsWith("_" + sha8, StringComparison.OrdinalIgnoreCase);

                    if (alreadyInTexDirWithHash)
                    {
                        permanentPaths.Add(raw);
                    }
                    else
                    {
                        Directory.CreateDirectory(texDir);
                        string hashedStem = stem.EndsWith("_" + sha8, StringComparison.OrdinalIgnoreCase)
                            ? stem
                            : (stem + "_" + sha8);
                        string dst = Path.Combine(texDir, hashedStem + extName);
                        if (!File.Exists(dst))
                            File.Copy(raw, dst, false);
                        permanentPaths.Add(dst);
                    }
                }
                else
                {
                    permanentPaths.Add(raw);
                }
            }

            // 2. Slice multi-board sheets into seam-free individual board images if requested
            List<string> finalPool = new List<string>();
            if (boardCols > 1 || boardRows > 1)
            {
                int effCols = Math.Max(1, boardCols);
                int effRows = Math.Max(1, boardRows);
                foreach (string sheet in permanentPaths)
                    finalPool.AddRange(SliceBoardSheet(sheet, effCols, effRows));
            }
            else
            {
                finalPool = permanentPaths;
            }

            // 3. Determine real-world texture dimensions (inches) from provided width/height + pixel aspect ratio
            double? widthIn = JsonHelper.GetNullableDouble(args, "width_in");
            double? heightIn = JsonHelper.GetNullableDouble(args, "height_in");
            double? widthMm = JsonHelper.GetNullableDouble(args, "width_mm");
            double? heightMm = JsonHelper.GetNullableDouble(args, "height_mm");

            if (!widthIn.HasValue && widthMm.HasValue) widthIn = widthMm.Value / 25.4;
            if (!heightIn.HasValue && heightMm.HasValue) heightIn = heightMm.Value / 25.4;

            bool fixedAspect = !(widthIn.HasValue && heightIn.HasValue);

            string grainDir = (JsonHelper.GetString(args, "grain_direction", "auto_long") ?? "auto_long").Trim().ToLowerInvariant();
            string srcGrainAxis = (JsonHelper.GetString(args, "source_grain_axis", "vertical") ?? "vertical").Trim().ToLowerInvariant();
            double explicitRot = JsonHelper.GetDouble(args, "rotation_deg", 0.0);
            bool alignToBodyBbox = JsonHelper.GetBool(args, "align_to_body_bbox", true);
            bool varyOffsets = JsonHelper.GetBool(args, "vary_offsets", true);
            bool allowTiling = JsonHelper.GetBool(args, "allow_tiling", false);
            double? explicitXOffIn = JsonHelper.GetNullableDouble(args, "x_offset_in");
            double? explicitYOffIn = JsonHelper.GetNullableDouble(args, "y_offset_in");

            int? explicitSeed = (args != null && args.ContainsKey("seed") && args["seed"] != null)
                ? (int?)JsonHelper.GetInt(args, "seed", 20261215)
                : null;
            int effectiveSeed = ResolveEffectiveSeed(explicitSeed, activeConfigName, activeDisplayStateName);
            Random rng = new Random(effectiveSeed);

            // Shuffle slice/texture assignments WITHOUT replacement so N slices across N tiles assign 1-to-1 uniquely
            int[] poolAssignment = BuildPermutationAssignment(targets.Count, finalPool.Count, varyOffsets, effectiveSeed);

            string p2mPath = ResolveImageTextureP2mPath(app, p2mPreset);
            IModelDocExtension ext = doc.Extension;

            for (int i = 0; i < targets.Count; i++)
            {
                ResolvedTarget t = targets[i];
                string chosenTex = finalPool[poolAssignment[i]];
                double aspect = ReadImageAspect(chosenTex);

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
                    resolvedHIn = 36.0;
                    resolvedWIn = resolvedHIn * aspect;
                }

                BoxMappingPlan plan = ComputeBoxMappingLayout(
                    t.BoxM,
                    t.Normal,
                    resolvedWIn,
                    resolvedHIn,
                    grainDir,
                    srcGrainAxis,
                    explicitRot,
                    alignToBodyBbox,
                    varyOffsets,
                    explicitXOffIn,
                    explicitYOffIn,
                    i,
                    rng);

                if (!allowTiling && t.BoxM != null && (plan.HasSeamU || plan.HasSeamV))
                {
                    string seamAxisLabel = (plan.HasSeamU && plan.HasSeamV) ? "U & V" : (plan.HasSeamU ? "U" : "V");
                    double targetSpanIn = plan.HasSeamU ? plan.BodySpanUIn : plan.BodySpanVIn;
                    double texSpanIn = plan.HasSeamU ? plan.TexPeriodUIn : plan.TexPeriodVIn;
                    double shortfallIn = Math.Max(plan.ShortfallUIn, plan.ShortfallVIn);
                    string msg = shortfallIn > 0.01
                        ? string.Format(
                            "Texture span ({0:0.##}\") is shorter than '{1}' ({2:0.##}\") on {3} ({4}), causing a mid-part wrap seam. Regenerate a larger texture or set allow_tiling=true.",
                            texSpanIn, t.Name, targetSpanIn, plan.PrimaryPlane, seamAxisLabel)
                        : string.Format(
                            "UV offset places a texture wrap boundary inside '{0}' on {1} ({2} at {3:0.##}\"). Use align_to_body_bbox=true or adjust x_offset_in/y_offset_in.",
                            t.Name, plan.PrimaryPlane, seamAxisLabel, plan.SeamCoordUIn ?? plan.SeamCoordVIn ?? 0.0);

                    seamWarnings.Add(new Dictionary<string, object>
                    {
                        { "target", t.Name },
                        { "plane", plan.PrimaryPlane },
                        { "seam_axis", seamAxisLabel },
                        { "target_span_in", Math.Round(targetSpanIn, 2) },
                        { "texture_span_in", Math.Round(texSpanIn, 2) },
                        { "shortfall_in", Math.Round(shortfallIn, 2) },
                        { "seam_coord_u_in", plan.SeamCoordUIn },
                        { "seam_coord_v_in", plan.SeamCoordVIn },
                        { "message", msg }
                    });
                }

                RenderMaterial rm = (RenderMaterial)ext.CreateRenderMaterial(p2mPath);
                rm.TextureFilename = chosenTex;
                rm.MappingType = 4; // Box mapping
                rm.FixedAspectRatio = fixedAspect;
                rm.Width = resolvedWIn * IN_TO_M;
                rm.Height = resolvedHIn * IN_TO_M;
                rm.RotationAngle = plan.BodyRotationDeg;
                rm.XPosition = plan.XOffsetIn * IN_TO_M;
                rm.YPosition = plan.YOffsetIn * IN_TO_M;
                rm.DoubleSided = true;
                ApplySheen(rm, sheen);
                rm.ColorForm = 4;
                rm.PrimaryColor = 0xFFFFFF;
                rm.AddEntity(t.Entity);

                AddRenderMaterialToActiveDisplayState(ext, rm, activeDisplayStateName, out _, out _);

                int yzSideFaceCount = 0;
                if (plan.NeedsYzSideFaceCompanion && t.Kind == "body" && t.Entity is IBody2 solidBody)
                {
                    List<IFace2> yzFaces = CollectYzBoxProjectedFaces(solidBody);
                    if (yzFaces.Count > 0)
                    {
                        RenderMaterial rmYz = (RenderMaterial)ext.CreateRenderMaterial(p2mPath);
                        rmYz.TextureFilename = chosenTex;
                        rmYz.MappingType = 4;
                        rmYz.FixedAspectRatio = fixedAspect;
                        rmYz.Width = resolvedWIn * IN_TO_M;
                        rmYz.Height = resolvedHIn * IN_TO_M;
                        rmYz.RotationAngle = plan.YzCompanionRotationDeg;
                        rmYz.XPosition = plan.YzXOffsetIn * IN_TO_M;
                        rmYz.YPosition = plan.YzYOffsetIn * IN_TO_M;
                        rmYz.DoubleSided = true;
                        ApplySheen(rmYz, sheen);
                        rmYz.ColorForm = 4;
                        rmYz.PrimaryColor = 0xFFFFFF;
                        foreach (IFace2 yzFc in yzFaces)
                            rmYz.AddEntity(yzFc);
                        AddRenderMaterialToActiveDisplayState(ext, rmYz, activeDisplayStateName, out _, out _);
                        yzSideFaceCount = yzFaces.Count;
                    }
                }

                Dictionary<string, object> itemEntry = new Dictionary<string, object>
                {
                    { "target", t.Name },
                    { "kind", t.Kind },
                    { "texture", Path.GetFileName(chosenTex) },
                    { "base_p2m", Path.GetFileName(p2mPath) },
                    { "plane", plan.PrimaryPlane },
                    { "grain_axis_3d", plan.ChosenGrainAxis3D },
                    { "width_in", Math.Round(resolvedWIn, 2) },
                    { "height_in", Math.Round(resolvedHIn, 2) },
                    { "rotation_deg", Math.Round(plan.BodyRotationDeg, 1) },
                    { "x_offset_in", Math.Round(plan.XOffsetIn, 2) },
                    { "y_offset_in", Math.Round(plan.YOffsetIn, 2) }
                };
                if (yzSideFaceCount > 0)
                {
                    itemEntry["yz_side_faces_rotated"] = yzSideFaceCount;
                    itemEntry["yz_rotation_deg"] = Math.Round(plan.YzCompanionRotationDeg, 1);
                }
                appliedLog.Add(itemEntry);
            }
        }

        private static List<string> SliceBoardSheet(string sheetPath, int cols, int rows)
        {
            string dir = Path.GetDirectoryName(sheetPath);
            string stem = Path.GetFileNameWithoutExtension(sheetPath);
            string sliceDir = Path.Combine(dir, string.Format(CultureInfo.InvariantCulture, "{0}_{1}x{2}_slices", stem, cols, rows));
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
                        string outPath = Path.Combine(sliceDir, string.Format(CultureInfo.InvariantCulture, "{0}_{1}x{2}_slice_{3:00}.jpg", stem, cols, rows, idx));
                        if (!File.Exists(outPath))
                        {
                            int trimX = cols > 1 ? (int)Math.Round(colW * 0.06) : 0;
                            int trimY = rows > 1 ? (int)Math.Round(rowH * 0.06) : 0;
                            int x0 = (int)Math.Round(c * colW) + trimX;
                            int y0 = (int)Math.Round(r * rowH) + trimY;
                            int w = Math.Max(16, (int)Math.Round(colW) - 2 * trimX);
                            int h = Math.Max(16, (int)Math.Round(rowH) - 2 * trimY);
                            if (x0 + w > src.Width) w = src.Width - x0;
                            if (y0 + h > src.Height) h = src.Height - y0;
                            using (Bitmap crop = new Bitmap(w, h, PixelFormat.Format24bppRgb))
                            {
                                using (Graphics g = Graphics.FromImage(crop))
                                {
                                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                                    g.DrawImage(src, new Rectangle(0, 0, w, h), new Rectangle(x0, y0, w, h), GraphicsUnit.Pixel);
                                }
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

        private static void ApplySolidColor(
            ISldWorks app,
            IModelDoc2 doc,
            List<ResolvedTarget> targets,
            string colorHex,
            string sheen,
            string p2mPreset,
            string activeDisplayStateName,
            List<Dictionary<string, object>> appliedLog)
        {
            ParseHexRgb(colorHex, out int r, out int g, out int b);
            string p2mPath = ResolveP2mPath(app, p2mPreset, "solid_white");
            IModelDocExtension ext = doc.Extension;

            RenderMaterial rm = (RenderMaterial)ext.CreateRenderMaterial(p2mPath);
            ApplySheen(rm, sheen);
            rm.ColorForm = 0;
            rm.PrimaryColor = (r & 0xFF) | ((g & 0xFF) << 8) | ((b & 0xFF) << 16);
            rm.DoubleSided = true;

            foreach (ResolvedTarget t in targets)
            {
                rm.AddEntity(t.Entity);
                appliedLog.Add(new Dictionary<string, object>
                {
                    { "target", t.Name },
                    { "kind", t.Kind },
                    { "color_hex", string.Format("#{0:X2}{1:X2}{2:X2}", r, g, b) },
                    { "sheen", sheen }
                });
            }

            AddRenderMaterialToActiveDisplayState(ext, rm, activeDisplayStateName, out _, out _);
        }

        private static void ApplyP2mPreset(
            ISldWorks app,
            IModelDoc2 doc,
            List<ResolvedTarget> targets,
            string p2mPreset,
            string sheen,
            string activeDisplayStateName,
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

            AddRenderMaterialToActiveDisplayState(ext, rm, activeDisplayStateName, out _, out _);
        }

        private static void RotateExistingAppearances(
            ISldWorks app,
            IModelDoc2 doc,
            List<ResolvedTarget> targets,
            double deltaDeg,
            string activeDisplayStateName,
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

                // Note: IRenderMaterial.RotationAngle getter returns RADIANS, while setter expects DEGREES!
                double oldRotDeg = NormalizeAngleDeg(src.RotationAngle * RAD_TO_DEG);
                double newRotDeg = NormalizeAngleDeg(oldRotDeg + deltaDeg);

                string[] linkedStates = AsStringArray(src.GetLinkedDisplayStates());
                bool sharedAcrossDisplayStates = !string.IsNullOrWhiteSpace(activeDisplayStateName) &&
                    linkedStates.Any(s => !string.Equals(s, activeDisplayStateName, StringComparison.OrdinalIgnoreCase));
                bool needsVisualizeP2mUpgrade = NeedsVisualizeTextureP2mMigration(src.FileName, src.TextureFilename, app?.GetExecutablePath());

                if (!needsVisualizeP2mUpgrade &&
                    !sharedAcrossDisplayStates &&
                    ((faceRm != null && faceRm.GetEntitiesCount() == 1 && t.Kind == "face") ||
                     (bodyRm != null && bodyRm.GetEntitiesCount() == 1 && t.Kind == "body")))
                {
                    src.RotationAngle = newRotDeg;
                }
                else
                {
                    string targetP2m = needsVisualizeP2mUpgrade ? ResolveImageTextureP2mPath(app, null) : src.FileName;
                    RenderMaterial rmNew = (RenderMaterial)ext.CreateRenderMaterial(targetP2m);
                    if (!string.IsNullOrEmpty(src.TextureFilename))
                        rmNew.TextureFilename = src.TextureFilename;
                    rmNew.MappingType = src.MappingType;
                    rmNew.FixedAspectRatio = src.FixedAspectRatio;
                    rmNew.Width = src.Width;
                    rmNew.Height = src.Height;
                    rmNew.RotationAngle = newRotDeg;
                    rmNew.XPosition = src.XPosition;
                    rmNew.YPosition = src.YPosition;
                    rmNew.DoubleSided = src.DoubleSided;
                    rmNew.Ambient = src.Ambient;
                    rmNew.Diffuse = src.Diffuse;
                    rmNew.Specular = src.Specular;
                    rmNew.Glossy = src.Glossy;
                    rmNew.Reflectivity = src.Reflectivity;
                    rmNew.ColorForm = src.ColorForm;
                    rmNew.PrimaryColor = src.PrimaryColor;
                    rmNew.AddEntity(t.Entity);

                    AddRenderMaterialToActiveDisplayState(ext, rmNew, activeDisplayStateName, out _, out _);
                }

                appliedLog.Add(new Dictionary<string, object>
                {
                    { "target", t.Name },
                    { "kind", t.Kind },
                    { "old_rotation_deg", Math.Round(oldRotDeg, 1) },
                    { "new_rotation_deg", Math.Round(newRotDeg, 1) }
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
