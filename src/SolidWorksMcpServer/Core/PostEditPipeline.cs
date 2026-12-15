using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SolidWorksMcpServer.Protocol;
using SolidWorksMcpServer.Tools;

namespace SolidWorksMcpServer.Core
{
    /// <summary>
    /// Shared post-edit pipeline for 1-call chains: optional summary diff, save_after, and capture_quad.
    /// </summary>
    public static class PostEditPipeline
    {
        public static void AddSchemaProperties(Dictionary<string, object> props, bool defaultReturnSummary = true)
        {
            if (props == null)
                return;
            if (!props.ContainsKey("save_after"))
                props["save_after"] = JsonHelper.Prop("boolean", "Save after edit.", false);
            if (!props.ContainsKey("capture_quad"))
                props["capture_quad"] = JsonHelper.Prop("boolean", "Capture quad PNG.", false);
            if (!props.ContainsKey("return_summary"))
                props["return_summary"] = JsonHelper.Prop("boolean", "Return compact summary.", defaultReturnSummary);
        }

        public static McpToolResult Apply(
            SwConnectionManager swMgr,
            IModelDoc2 doc,
            Dictionary<string, object> args,
            Dictionary<string, object> payload,
            bool defaultReturnSummary = true,
            bool isError = false)
        {
            if (payload == null)
                payload = new Dictionary<string, object>();

            bool saveAfter = JsonHelper.GetBool(args, "save_after", false);
            bool captureQuad = JsonHelper.GetBool(args, "capture_quad", false);
            bool returnSummary = JsonHelper.GetBool(args, "return_summary", defaultReturnSummary);
            string units = JsonHelper.GetString(args, "units");

            if (doc != null && saveAfter)
            {
                payload["save_result"] = SaveQuiet(swMgr, doc);
            }

            if (doc != null && returnSummary)
            {
                payload["summary"] = BuildSummary(doc, units);
            }

            byte[] quadPng = null;
            if (doc != null && captureQuad && !isError)
            {
                quadPng = CaptureQuadPng(swMgr, doc, out string quadError);
                payload["capture_quad_ok"] = quadPng != null && quadPng.Length > 0;
                if (!string.IsNullOrEmpty(quadError))
                    payload["capture_quad_error"] = quadError;
            }

            McpToolResult res = McpToolResult.JsonText(payload, isError: isError);
            if (quadPng != null && quadPng.Length > 0)
                res.AddImagePng(quadPng);
            return res;
        }

        public static Dictionary<string, object> BuildSummary(IModelDoc2 doc, string requestedUnits = null)
        {
            if (doc == null)
                return null;

            string units = SwConnectionManager.ResolveUnits(doc, requestedUnits);
            int bodyCount = 0;
            if (doc is IPartDoc part)
            {
                try
                {
                    object[] bodies = part.GetBodies2((int)swBodyType_e.swSolidBody, false) as object[];
                    bodyCount = bodies != null ? bodies.Length : 0;
                }
                catch { }
            }
            else if (doc is IAssemblyDoc assy)
            {
                try
                {
                    object[] comps = assy.GetComponents(true) as object[];
                    bodyCount = comps != null ? comps.Length : 0;
                }
                catch { }
            }

            int featureCount = 0;
            int rebuildErrors = 0;
            try
            {
                IFeature f = doc.FirstFeature() as IFeature;
                while (f != null)
                {
                    string fType = f.GetTypeName2() ?? string.Empty;
                    if (!fType.EndsWith("Folder", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(fType, "HistoryFolder", StringComparison.OrdinalIgnoreCase))
                    {
                        featureCount++;
                        try
                        {
                            bool isWarn = false;
                            if (f.GetErrorCode2(out isWarn) != 0 && !isWarn)
                                rebuildErrors++;
                        }
                        catch { }
                    }
                    f = f.GetNextFeature() as IFeature;
                }
            }
            catch { }

            object bbox = null;
            try
            {
                double[] boxM = null;
                if (doc is IPartDoc p)
                    boxM = p.GetPartBox(true) as double[];
                else if (doc is IAssemblyDoc a)
                    boxM = a.GetBox(0) as double[];

                if (boxM != null && boxM.Length >= 6)
                {
                    bbox = new Dictionary<string, object>
                    {
                        { "size", new[]
                            {
                                Math.Round(ShopCatalogService.FromMeters(boxM[3] - boxM[0], units), 4),
                                Math.Round(ShopCatalogService.FromMeters(boxM[4] - boxM[1], units), 4),
                                Math.Round(ShopCatalogService.FromMeters(boxM[5] - boxM[2], units), 4)
                            }
                        },
                        { "units", units }
                    };
                }
            }
            catch { }

            return new Dictionary<string, object>
            {
                { "bodies", bodyCount },
                { "features", featureCount },
                { "rebuild_errors", rebuildErrors },
                { "bbox", bbox }
            };
        }

        private static Dictionary<string, object> SaveQuiet(SwConnectionManager swMgr, IModelDoc2 doc)
        {
            string path = doc.GetPathName();
            if (string.IsNullOrWhiteSpace(path))
            {
                return new Dictionary<string, object>
                {
                    { "ok", false },
                    { "error", "Document has never been saved; call sw_save_document with save_as_path first." }
                };
            }

            int errs = 0;
            int warns = 0;
            bool ok = false;
            ISldWorks app = null;
            if (swMgr != null)
            {
                try { swMgr.TryAttachOnly(out app); } catch { app = null; }
            }

            Func<bool> doSave = () =>
            {
                try { doc.ClearSelection2(true); } catch { }
                return doc.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref errs, ref warns);
            };

            ok = app != null
                ? SwConnectionManager.RunWithModalGuard(app, doSave, maskControlBars: false)
                : doSave();

            Dictionary<string, object> result = new Dictionary<string, object>
            {
                { "ok", ok && errs == 0 },
                { "path", path },
                { "errors", errs },
                { "warnings", warns }
            };
            if (doc is IAssemblyDoc)
            {
                try { result["mate_health"] = AssemblyMateHealthAuditor.BuildCompactSummary(doc); } catch { }
            }
            return result;
        }

        private static byte[] CaptureQuadPng(SwConnectionManager swMgr, IModelDoc2 doc, out string error)
        {
            error = null;
            if (doc is IDrawingDoc)
            {
                error = "capture_quad in PostEditPipeline supports 3D parts/assemblies; use sw_capture_drawing_sheets for .SLDDRW.";
                return null;
            }

            string tempDir = Path.Combine(Path.GetTempPath(), "sw_mcp_postquad_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            try
            {
                try { SwConnectionManager.RestoreNonMdiControlBarsVisible(swMgr.GetApp(false), force: true); } catch { }
                Directory.CreateDirectory(tempDir);

                List<string> views = ViewportVisionTools.ResolveCaptureViewList(null, true);
                int pw = 480;
                int ph = 360;
                int cols = views.Count <= 4 ? 2 : (views.Count <= 6 ? 3 : 4);
                int rows = Math.Max(1, (views.Count + cols - 1) / cols);

                using (Bitmap composite = new Bitmap(pw * cols, ph * rows))
                using (Graphics g = Graphics.FromImage(composite))
                using (Font labelFont = new Font("Segoe UI", 11, FontStyle.Bold))
                using (SolidBrush bgPill = new SolidBrush(Color.FromArgb(200, 24, 32, 44)))
                using (SolidBrush fgText = new SolidBrush(Color.FromArgb(245, 248, 250)))
                using (Pen borderPen = new Pen(Color.FromArgb(100, 116, 139), 2))
                {
                    g.Clear(Color.FromArgb(24, 28, 36));
                    for (int i = 0; i < views.Count; i++)
                    {
                        string vName = views[i];
                        doc.ShowNamedView2(vName, -1);
                        doc.ViewZoomtofit2();

                        string bmpPath = Path.Combine(tempDir, "v_" + i + ".bmp");
                        doc.SaveBMP(bmpPath, pw, ph);

                        int x0 = (i % cols) * pw;
                        int y0 = (i / cols) * ph;
                        if (File.Exists(bmpPath))
                        {
                            using (Image img = Image.FromFile(bmpPath))
                                g.DrawImage(img, x0, y0, pw, ph);
                        }
                        g.DrawRectangle(borderPen, x0, y0, pw - 1, ph - 1);
                        g.FillRectangle(bgPill, x0 + 8, y0 + 8, 120, 24);
                        g.DrawString(vName.TrimStart('*'), labelFont, fgText, x0 + 14, y0 + 10);
                    }

                    using (MemoryStream ms = new MemoryStream())
                    {
                        composite.Save(ms, ImageFormat.Png);
                        return ms.ToArray();
                    }
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return null;
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
            }
        }
    }
}
