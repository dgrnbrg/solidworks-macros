using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SolidWorksMcpServer.Core;

namespace SolidWorksMcpServer.Tools
{
    /// <summary>
    /// Built-in helper utilities exposed directly inside sw_execute_csharp scripts (and internal tools).
    /// Prevents common SOLIDWORKS COM traps (swUserDecision, EditDelete, ForceRebuild3 loops, raw PlaneParams normals).
    /// </summary>
    public static class SwHelper
    {
        [ThreadStatic]
        private static ISldWorks _ctxApp;

        [ThreadStatic]
        private static IModelDoc2 _ctxModel;

        [ThreadStatic]
        private static Action<string> _ctxLog;

        [ThreadStatic]
        private static bool _pendingPostDeleteRebuild;

        internal static void BindSession(ISldWorks app, IModelDoc2 model, Action<string> log)
        {
            _ctxApp = app;
            _ctxModel = model;
            _ctxLog = log;
            _pendingPostDeleteRebuild = false;
        }

        internal static void EnsureAppBound(ISldWorks app, IModelDoc2 model)
        {
            if (_ctxApp == null && app != null)
                _ctxApp = app;
            if (_ctxModel == null && model != null)
                _ctxModel = model;
        }

        private static ISldWorks ResolveActiveApp()
        {
            if (_ctxApp != null)
                return _ctxApp;
            if (SwComExecutionGate.IsOfflineTestMode())
                return null;
            try
            {
                return Marshal.GetActiveObject("SldWorks.Application") as ISldWorks;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>Temporarily disables the interactive dimension-value input popup on sketch dimension creation while preserving the user's baseline setting for post-call restoration.</summary>
        public static void SuppressDimensionInputPopup(ISldWorks app = null)
        {
            ISldWorks target = app ?? ResolveActiveApp();
            if (target == null) return;
            SwConnectionManager.SuppressInputDimValRememberingBaseline(target);
        }

        /// <summary>
        /// Opens or closes a 2D sketch safely without leaving stale Plane / RefGeom selections
        /// (uoSelRefGeom_c) active when SOLIDWORKS enters idle CommandManager ribbon updates,
        /// and exits cleanly with AddToDB = false and ClearSelection2(true) prior to close so
        /// the newly closed sketch remains selected for an immediate FeatureExtrusion3 / FeatureCut4.
        /// </summary>
        public static void InsertSketchSafe(this ISketchManager sm, bool updateEditRebuild = true)
        {
            if (sm == null) return;
            ISldWorks app = _ctxApp ?? ResolveActiveApp();
            IModelDoc2 doc = _ctxModel;
            if (doc == null && app != null)
            {
                try { doc = app.ActiveDoc as IModelDoc2; } catch { }
            }

            bool wasInSketch = false;
            try { wasInSketch = sm.ActiveSketch != null; } catch { }

            if (!wasInSketch)
            {
                FlushPendingPostDeleteRebuildIfNeeded(doc);
                SuppressDimensionInputPopup(app);
                SwConnectionManager.MaskNonMdiControlBarsVisible(app);
                sm.InsertSketch(updateEditRebuild);
                SwConnectionManager.MaskNonMdiControlBarsVisible(app);
                ClearResidualDatumPlaneSelection(doc);
                try { sm.AddToDB = true; } catch { }
                SwConnectionManager.MaskNonMdiControlBarsVisible(app);
            }
            else
            {
                SwConnectionManager.MaskNonMdiControlBarsVisible(app);
                try { if (sm.AddToDB) sm.AddToDB = false; } catch { }
                if (doc != null)
                {
                    try
                    {
                        ISelectionMgr selMgr = doc.SelectionManager as ISelectionMgr;
                        int selCount = selMgr != null ? selMgr.GetSelectedObjectCount2(-1) : 0;
                        bool onlyDatumPlane = selCount == 1 && selMgr.GetSelectedObjectType3(1, -1) == (int)swSelectType_e.swSelDATUMPLANES;
                        if (selCount > 0 && !onlyDatumPlane)
                            doc.ClearSelection2(true);
                    }
                    catch { }
                }
                sm.InsertSketch(updateEditRebuild);
                SwConnectionManager.MaskNonMdiControlBarsVisible(app);
            }
        }

        private static void ClearResidualDatumPlaneSelection(IModelDoc2 doc)
        {
            if (doc == null) return;
            try
            {
                ISelectionMgr selMgr = doc.SelectionManager as ISelectionMgr;
                if (selMgr == null) return;
                int count = selMgr.GetSelectedObjectCount2(-1);
                for (int i = 1; i <= count; i++)
                {
                    if (selMgr.GetSelectedObjectType3(i, -1) == (int)swSelectType_e.swSelDATUMPLANES)
                    {
                        doc.ClearSelection2(true);
                        break;
                    }
                }
            }
            catch { }
        }

        private static void FlushPendingPostDeleteRebuildIfNeeded(IModelDoc2 doc)
        {
            if (doc == null) return;
            try
            {
                IFeatureManager fm = doc.FeatureManager;
                if (fm != null)
                {
                    if (!fm.EnableFeatureTree) fm.EnableFeatureTree = true;
                    if (!fm.EnableFeatureTreeWindow) fm.EnableFeatureTreeWindow = true;
                }
            }
            catch { }

            if (!_pendingPostDeleteRebuild)
                return;

            object selObj = null;
            int selType = 0;
            string selFeatName = null;
            try
            {
                ISelectionMgr selMgr = doc.SelectionManager as ISelectionMgr;
                if (selMgr != null && selMgr.GetSelectedObjectCount2(-1) > 0)
                {
                    selObj = selMgr.GetSelectedObject6(1, -1);
                    selType = selMgr.GetSelectedObjectType3(1, -1);
                    if (selObj is IFeature sf)
                        selFeatName = sf.Name;
                }
            }
            catch { }

            try { doc.ClearSelection2(true); } catch { }
            try { doc.EditRebuild3(); } catch { }
            _pendingPostDeleteRebuild = false;

            if (selObj != null || !string.IsNullOrEmpty(selFeatName))
            {
                bool reselected = false;
                if (selObj is IFeature feat)
                {
                    try { reselected = feat.Select2(false, 0); } catch { }
                }
                if (!reselected && selObj is IEntity ent)
                {
                    try { reselected = ent.Select4(false, null); } catch { }
                }
                if (!reselected && !string.IsNullOrEmpty(selFeatName))
                {
                    if (selType == (int)swSelectType_e.swSelDATUMPLANES)
                    {
                        try { reselected = doc.Extension.SelectByID2(selFeatName, "PLANE", 0, 0, 0, false, 0, null, 0); } catch { }
                    }
                    if (!reselected)
                        SwConnectionManager.TrySelectByToken(doc, selFeatName, false, 0);
                }
            }
        }

        /// <summary>
        /// Deletes the current selection via DeleteSelection2, clears any lingering selection cache entry,
        /// and records that an intermediate EditRebuild3() is required before the next InsertSketch(true)
        /// so deleted reference planes/sketches (uoSelRefGeom_c) never remain stale in uiModelDoc_c::conditionalBlockCmd.
        /// </summary>
        public static bool DeleteSelectionSafe(this IModelDocExtension ext, int deleteOptions)
        {
            if (ext == null) return false;
            IModelDoc2 doc = _ctxModel;
            if (doc == null && _ctxApp != null)
            {
                try { doc = _ctxApp.ActiveDoc as IModelDoc2; } catch { }
            }
            bool ok = ext.DeleteSelection2(deleteOptions);
            if (doc != null)
            {
                try { doc.ClearSelection2(true); } catch { }
            }
            _pendingPostDeleteRebuild = true;
            return ok;
        }

        /// <summary>
        /// Selects and deletes named features (and optionally their absorbed ProfileFeature / 3DProfileFeature sketches),
        /// ensures FeatureManager.EnableFeatureTree = true, and flushes EditRebuild3() when rebuild = true.
        /// </summary>
        public static int BatchDeleteFeatures(
            IModelDoc2 doc,
            IEnumerable<string> featureNames,
            bool includeAbsorbedSketches = true,
            bool rebuild = true)
        {
            doc = doc ?? _ctxModel;
            if (doc == null || featureNames == null) return 0;

            List<IFeature> features = new List<IFeature>();
            List<string> absorbedSketchNames = new List<string>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string rawName in featureNames)
            {
                if (string.IsNullOrWhiteSpace(rawName)) continue;
                IFeature feat = FindDocFeatureRecursive(doc, rawName.Trim());
                if (feat == null) continue;
                string fKey = feat.Name ?? rawName.Trim();
                if (seen.Add(fKey))
                    features.Add(feat);

                if (includeAbsorbedSketches)
                {
                    IFeature sub = feat.GetFirstSubFeature() as IFeature;
                    while (sub != null)
                    {
                        string st = sub.GetTypeName2() ?? string.Empty;
                        if (string.Equals(st, "ProfileFeature", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(st, "3DProfileFeature", StringComparison.OrdinalIgnoreCase))
                        {
                            string sName = sub.Name ?? string.Empty;
                            if (!string.IsNullOrEmpty(sName) && seen.Add(sName))
                                absorbedSketchNames.Add(sName);
                        }
                        sub = sub.GetNextSubFeature() as IFeature;
                    }
                }
            }

            if (features.Count == 0) return 0;

            doc.ClearSelection2(true);
            int sel = 0;
            for (int i = features.Count - 1; i >= 0; i--)
            {
                try
                {
                    if (features[i].Select2(sel > 0, 0))
                        sel++;
                }
                catch { }
            }

            bool ok = false;
            int delOpts = includeAbsorbedSketches ? (int)swDeleteSelectionOptions_e.swDelete_Absorbed : 0;
            if (sel > 0)
                ok = doc.Extension.DeleteSelection2(delOpts);
            doc.ClearSelection2(true);

            int extraSketchesDeleted = 0;
            if (includeAbsorbedSketches && absorbedSketchNames.Count > 0)
            {
                int skSel = 0;
                foreach (string skName in absorbedSketchNames)
                {
                    IFeature skFeat = FindDocFeatureRecursive(doc, skName);
                    if (skFeat != null)
                    {
                        try
                        {
                            if (skFeat.Select2(skSel > 0, 0))
                                skSel++;
                        }
                        catch { }
                    }
                }
                if (skSel > 0 && doc.Extension.DeleteSelection2(0))
                    extraSketchesDeleted = skSel;
                doc.ClearSelection2(true);
            }

            if (rebuild)
            {
                try
                {
                    IFeatureManager fm = doc.FeatureManager;
                    if (fm != null && !fm.EnableFeatureTree)
                        fm.EnableFeatureTree = true;
                    doc.EditRebuild3();
                    _pendingPostDeleteRebuild = false;
                }
                catch { }
            }
            else if (ok || extraSketchesDeleted > 0)
            {
                _pendingPostDeleteRebuild = true;
            }

            return ok ? (sel + extraSketchesDeleted) : extraSketchesDeleted;
        }

        /// <summary>Draws a 2D sketch line from (x1M, y1M) to (x2M, y2M) in meters with AddToDB = true.</summary>
        public static ISketchSegment CreateLine2D(
            this ISketchManager sm,
            double x1M,
            double y1M,
            double x2M,
            double y2M,
            bool construction = false)
        {
            if (sm == null) return null;
            bool prevDb = false;
            try { prevDb = sm.AddToDB; } catch { }
            try
            {
                if (!prevDb)
                {
                    try { sm.AddToDB = true; } catch { }
                }
                ISketchSegment seg = sm.CreateLine(x1M, y1M, 0.0, x2M, y2M, 0.0);
                if (seg != null && construction) seg.ConstructionGeometry = true;
                return seg;
            }
            finally
            {
                if (!prevDb)
                {
                    try { sm.AddToDB = false; } catch { }
                }
            }
        }

        /// <summary>Draws a 2D polyline from flat [x0, y0, x1, y1, ...] coordinates in meters with AddToDB = true.</summary>
        public static List<ISketchSegment> CreatePolyline2D(
            this ISketchManager sm,
            double[] xyPairsM,
            bool closed = true,
            bool construction = false)
        {
            List<ISketchSegment> segs = new List<ISketchSegment>();
            if (sm == null || xyPairsM == null || xyPairsM.Length < 4) return segs;
            int count = xyPairsM.Length / 2;
            bool prevDb = false;
            try { prevDb = sm.AddToDB; } catch { }
            try
            {
                if (!prevDb)
                {
                    try { sm.AddToDB = true; } catch { }
                }
                for (int i = 0; i < count - 1; i++)
                {
                    ISketchSegment s = sm.CreateLine(xyPairsM[i * 2], xyPairsM[i * 2 + 1], 0.0, xyPairsM[(i + 1) * 2], xyPairsM[(i + 1) * 2 + 1], 0.0);
                    if (s != null)
                    {
                        if (construction) s.ConstructionGeometry = true;
                        segs.Add(s);
                    }
                }
                if (closed && count >= 3)
                {
                    ISketchSegment sClose = sm.CreateLine(xyPairsM[(count - 1) * 2], xyPairsM[(count - 1) * 2 + 1], 0.0, xyPairsM[0], xyPairsM[1], 0.0);
                    if (sClose != null)
                    {
                        if (construction) sClose.ConstructionGeometry = true;
                        segs.Add(sClose);
                    }
                }
                return segs;
            }
            finally
            {
                if (!prevDb)
                {
                    try { sm.AddToDB = false; } catch { }
                }
            }
        }

        /// <summary>Draws a 2D polyline from flat [x0, y0, x1, y1, ...] coordinates in millimeters.</summary>
        public static List<ISketchSegment> CreatePolylineMm(
            this ISketchManager sm,
            double[] xyPairsMm,
            bool closed = true,
            bool construction = false)
        {
            if (xyPairsMm == null) return new List<ISketchSegment>();
            double[] scaled = new double[xyPairsMm.Length];
            for (int i = 0; i < xyPairsMm.Length; i++) scaled[i] = xyPairsMm[i] * 0.001;
            return CreatePolyline2D(sm, scaled, closed, construction);
        }

        /// <summary>Draws a 2D polyline from flat [x0, y0, x1, y1, ...] coordinates in inches.</summary>
        public static List<ISketchSegment> CreatePolylineIn(
            this ISketchManager sm,
            double[] xyPairsIn,
            bool closed = true,
            bool construction = false)
        {
            if (xyPairsIn == null) return new List<ISketchSegment>();
            double[] scaled = new double[xyPairsIn.Length];
            for (int i = 0; i < xyPairsIn.Length; i++) scaled[i] = xyPairsIn[i] * 0.0254;
            return CreatePolyline2D(sm, scaled, closed, construction);
        }

        /// <summary>
        /// Draws a closed 4-line corner rectangle directly via ISketchManager.CreateLine with AddToDB = true,
        /// bypassing SOLIDWORKS's interactive UI CreateCornerRectangle macro (which clears active selection,
        /// toggles user preferences, and triggers uoSelRefGeom_c::getRefGeom crashes when corners coincide
        /// with existing 3D model vertices).
        /// </summary>
        public static object CreateCornerRectangleSafe(
            this ISketchManager sm,
            double x1,
            double y1,
            double z1,
            double x2,
            double y2,
            double z2)
        {
            if (sm == null) return null;
            bool prevDb = false;
            try { prevDb = sm.AddToDB; } catch { }
            try
            {
                if (!prevDb)
                {
                    try { sm.AddToDB = true; } catch { }
                }
                ISketchSegment s0 = sm.CreateLine(x1, y1, z1, x2, y1, z1);
                ISketchSegment s1 = sm.CreateLine(x2, y1, z1, x2, y2, z2);
                ISketchSegment s2 = sm.CreateLine(x2, y2, z2, x1, y2, z2);
                ISketchSegment s3 = sm.CreateLine(x1, y2, z2, x1, y1, z1);
                return new object[] { s0, s1, s2, s3 };
            }
            finally
            {
                if (!prevDb)
                {
                    try { sm.AddToDB = false; } catch { }
                }
            }
        }

        /// <summary>
        /// Draws a closed 4-line center rectangle directly via CreateCornerRectangleSafe (AddToDB = true),
        /// avoiding interactive CreateCenterRectangle UI selection/preference mutations.
        /// </summary>
        public static object CreateCenterRectangleSafe(
            this ISketchManager sm,
            double xc,
            double yc,
            double zc,
            double xp,
            double yp,
            double zp)
        {
            double dx = Math.Abs(xp - xc);
            double dy = Math.Abs(yp - yc);
            return CreateCornerRectangleSafe(sm, xc - dx, yc - dy, zc, xc + dx, yc + dy, zp);
        }

        /// <summary>2D sketch coordinate pair in meters (u, v).</summary>
        public struct SketchPoint2D
        {
            public double u;
            public double v;

            public SketchPoint2D(double u, double v)
            {
                this.u = u;
                this.v = v;
            }

            public double U { get { return u; } }
            public double V { get { return v; } }
            public double X { get { return u; } }
            public double Y { get { return v; } }
            public double this[int index] { get { return index == 0 ? u : (index == 1 ? v : 0.0); } }

            public void Deconstruct(out double outU, out double outV)
            {
                outU = u;
                outV = v;
            }
        }

        /// <summary>Projects a 3D model point (meters) into active 2D sketch (u, v) coordinates (meters) using raw transform array data.</summary>
        public static SketchPoint2D ProjectModelToSketch2D(double[] modelToSketchArrayData, double xMeters, double yMeters, double zMeters)
        {
            SwConnectionManager.MapPointToSketch2D(modelToSketchArrayData, xMeters, yMeters, zMeters, out double sx, out double sy);
            return new SketchPoint2D(sx, sy);
        }

        /// <summary>Projects a 3D model point (meters) into active 2D sketch (u, v) coordinates (meters) using an IMathTransform.</summary>
        public static SketchPoint2D ProjectModelToSketch2D(IMathTransform modelToSketch, double xMeters, double yMeters, double zMeters)
        {
            double[] arr = modelToSketch != null ? modelToSketch.ArrayData as double[] : null;
            SwConnectionManager.MapPointToSketch2D(arr, xMeters, yMeters, zMeters, out double sx, out double sy);
            return new SketchPoint2D(sx, sy);
        }

        /// <summary>Projects a 3D model point (mm) into active 2D sketch (u, v) coordinates (meters) using raw transform array data.</summary>
        public static SketchPoint2D ProjectModelMmToSketch2D(double[] modelToSketchArrayData, double xMm, double yMm, double zMm)
        {
            SwConnectionManager.MapPointToSketch2D(modelToSketchArrayData, xMm * 0.001, yMm * 0.001, zMm * 0.001, out double sx, out double sy);
            return new SketchPoint2D(sx, sy);
        }

        /// <summary>Projects a 3D model point (mm) into active 2D sketch (u, v) coordinates (meters) using an IMathTransform.</summary>
        public static SketchPoint2D ProjectModelMmToSketch2D(IMathTransform modelToSketch, double xMm, double yMm, double zMm)
        {
            double[] arr = modelToSketch != null ? modelToSketch.ArrayData as double[] : null;
            SwConnectionManager.MapPointToSketch2D(arr, xMm * 0.001, yMm * 0.001, zMm * 0.001, out double sx, out double sy);
            return new SketchPoint2D(sx, sy);
        }

        internal static void ClearSession()
        {
            _ctxApp = null;
            _ctxModel = null;
            _ctxLog = null;
            _pendingPostDeleteRebuild = false;
        }

        /// <summary>Safely activates an open SOLIDWORKS document by title or file path without swUserDecision modal prompts.</summary>
        public static IModelDoc2 Activate(string docName)
        {
            return Activate(_ctxApp, docName);
        }

        /// <summary>
        /// Temporarily suppresses OpenGL viewport repaints (EnableGraphicsUpdate = false) and,
        /// on assemblies (IAssemblyDoc) only, FeatureManager tree updates (EnableFeatureTree = false)
        /// to speed up bulk assembly edits and prevent SWCEFComWrapper (libcef) UI notification
        /// storms in SOLIDWORKS 2026 while keeping part FeatureManager nodes synchronized before
        /// InsertSketch. Also masks CommandManager / DockBar visibility via Win32 WS_VISIBLE.
        /// Always wrap in a using block and dispose before calling EditRebuild3().
        /// </summary>
        public sealed class UiUpdateScope : IDisposable
        {
            private readonly IFeatureManager _fm;
            private readonly bool _prevTree;
            private readonly bool _hadTree;
            private readonly bool _prevTreeWin;
            private readonly bool _hadTreeWin;
            private readonly IModelView _view;
            private readonly bool _prevGfx;
            private readonly bool _hadGfx;
            private bool _disposed;

            internal UiUpdateScope(IModelDoc2 doc, bool suppressFeatureTree = true)
            {
                if (doc == null) return;
                try { SwConnectionManager.MaskNonMdiControlBarsVisible(_ctxApp); } catch { }

                if (suppressFeatureTree && (doc is IAssemblyDoc || doc is IPartDoc))
                {
                    try
                    {
                        _fm = doc.FeatureManager;
                        if (_fm != null)
                        {
                            _prevTree = _fm.EnableFeatureTree;
                            _hadTree = true;
                            if (_prevTree) _fm.EnableFeatureTree = false;

                            _prevTreeWin = _fm.EnableFeatureTreeWindow;
                            _hadTreeWin = true;
                            if (_prevTreeWin) _fm.EnableFeatureTreeWindow = false;
                        }
                    }
                    catch { }
                }

                try
                {
                    _view = doc.ActiveView as IModelView;
                    if (_view != null)
                    {
                        _prevGfx = _view.EnableGraphicsUpdate;
                        _hadGfx = true;
                        if (_prevGfx) _view.EnableGraphicsUpdate = false;
                    }
                }
                catch { }
            }

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                if (_hadTree && _fm != null)
                {
                    try { _fm.EnableFeatureTree = _prevTree; } catch { }
                }
                if (_hadTreeWin && _fm != null)
                {
                    try { _fm.EnableFeatureTreeWindow = _prevTreeWin; } catch { }
                }
                if (_hadGfx && _view != null)
                {
                    try { _view.EnableGraphicsUpdate = _prevGfx; } catch { }
                }
            }
        }

        /// <summary>Suppresses viewport graphics updates (all docs) and FeatureManager tree updates when safe; dispose before EditRebuild3().</summary>
        public static IDisposable SuppressUiUpdates(IModelDoc2 doc = null, bool suppressFeatureTree = true)
        {
            return new UiUpdateScope(doc ?? _ctxModel, suppressFeatureTree);
        }

        /// <summary>
        /// Selects all matching components with append=true and deletes them in ONE
        /// DeleteSelection2(0) call inside SuppressUiUpdates (avoids per-item rebuild/repaint storms).
        /// </summary>
        public static int BatchDeleteComponents(IModelDoc2 doc, IEnumerable<string> componentNames, bool rebuild = false)
        {
            doc = doc ?? _ctxModel;
            if (!(doc is IAssemblyDoc assy) || componentNames == null) return 0;

            int selected = 0;
            bool ok = false;
            using (SuppressUiUpdates(doc))
            {
                doc.ClearSelection2(true);
                foreach (string name in componentNames)
                {
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    IComponent2 comp = AssemblyGeometryHelper.FindComponentByName(assy, name.Trim());
                    if (comp != null && comp.Select4(selected > 0, null, false))
                        selected++;
                }
                if (selected > 0)
                    ok = doc.Extension.DeleteSelection2(0);
                doc.ClearSelection2(true);
            }

            if (rebuild && ok && selected > 0)
            {
                try { doc.EditRebuild3(); } catch { }
            }
            return ok ? selected : 0;
        }

        /// <summary>
        /// Folder-safe batch deletion of named mates in ONE DeleteSelection2(0) call inside SuppressUiUpdates.
        /// </summary>
        public static int BatchDeleteMates(IModelDoc2 doc, IEnumerable<string> mateNames, bool rebuild = false)
        {
            doc = doc ?? _ctxModel;
            if (doc == null || mateNames == null) return 0;

            HashSet<string> targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string mn in mateNames)
            {
                if (!string.IsNullOrWhiteSpace(mn))
                    targets.Add(mn.Trim());
            }
            if (targets.Count == 0) return 0;

            List<IFeature> matched = new List<IFeature>();
            CollectMatesRecursive(doc, (feat, mate) => targets.Contains(feat.Name ?? string.Empty), matched);
            return DeleteMateFeaturesBatch(doc, matched, rebuild);
        }

        /// <summary>
        /// Folder-safe batch deletion of all mates referencing any of the specified components
        /// in ONE DeleteSelection2(0) call inside SuppressUiUpdates.
        /// </summary>
        public static int BatchDeleteMatesForComponents(
            IModelDoc2 doc,
            IEnumerable<string> componentNames,
            bool topLevelOnly = true,
            bool rebuild = false)
        {
            doc = doc ?? _ctxModel;
            if (!(doc is IAssemblyDoc) || componentNames == null) return 0;

            HashSet<string> targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string cn in componentNames)
            {
                if (!string.IsNullOrWhiteSpace(cn))
                    targets.Add(cn.Trim());
            }
            if (targets.Count == 0) return 0;

            List<IFeature> matched = new List<IFeature>();
            CollectMatesRecursive(doc, (feat, mate) =>
            {
                if (mate == null) return false;
                int entCount = 0;
                try { entCount = mate.GetMateEntityCount(); } catch { return false; }
                for (int k = 0; k < entCount; k++)
                {
                    IMateEntity2 ent = null;
                    try { ent = mate.MateEntity(k); } catch { }
                    IComponent2 rc = null;
                    try { rc = ent != null ? ent.ReferenceComponent : null; } catch { }
                    string rcName = rc != null ? (rc.Name2 ?? string.Empty) : string.Empty;
                    if (string.IsNullOrEmpty(rcName)) continue;
                    if (topLevelOnly && rcName.IndexOf('/') >= 0) continue;
                    if (targets.Contains(rcName)) return true;
                }
                return false;
            }, matched);

            return DeleteMateFeaturesBatch(doc, matched, rebuild);
        }

        /// <summary>
        /// Returns the names of all currently visible 2D/3D sketches (including absorbed sub-feature sketches)
        /// so callers can preserve pre-existing sketch visibility while hiding newly created sketches.
        /// </summary>
        public static HashSet<string> GetVisibleSketchNames(IModelDoc2 doc = null)
        {
            doc = doc ?? _ctxModel;
            HashSet<string> visible = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (doc == null) return visible;

            foreach (IFeature skFeat in EnumerateSketchFeatures(doc))
            {
                try
                {
                    if (skFeat.Visible == (int)swVisibilityState_e.swVisibilityStateShown && !string.IsNullOrEmpty(skFeat.Name))
                        visible.Add(skFeat.Name);
                }
                catch { }
            }
            return visible;
        }

        /// <summary>
        /// Hides specified 2D/3D sketches (or all currently visible sketches when sketchNames is null)
        /// using BlankSketch(), optionally preserving any names in preserveVisibleNames.
        /// </summary>
        public static int HideSketches(
            IModelDoc2 doc = null,
            IEnumerable<string> sketchNames = null,
            ISet<string> preserveVisibleNames = null)
        {
            doc = doc ?? _ctxModel;
            if (doc == null) return 0;

            HashSet<string> targetSet = null;
            if (sketchNames != null)
            {
                targetSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string s in sketchNames)
                {
                    if (!string.IsNullOrWhiteSpace(s))
                        targetSet.Add(s.Trim());
                }
                if (targetSet.Count == 0) return 0;
            }

            List<IFeature> toHide = new List<IFeature>();
            foreach (IFeature skFeat in EnumerateSketchFeatures(doc))
            {
                string name = skFeat.Name ?? string.Empty;
                if (preserveVisibleNames != null && preserveVisibleNames.Contains(name))
                    continue;
                if (targetSet != null)
                {
                    if (!targetSet.Contains(name)) continue;
                }
                else
                {
                    bool isShown = false;
                    try { isShown = skFeat.Visible == (int)swVisibilityState_e.swVisibilityStateShown; } catch { }
                    if (!isShown) continue;
                }
                toHide.Add(skFeat);
            }

            if (toHide.Count == 0) return 0;

            int hidden = 0;
            doc.ClearSelection2(true);
            foreach (IFeature skFeat in toHide)
            {
                try
                {
                    if (skFeat.Select2(hidden > 0, 0))
                        hidden++;
                }
                catch { }
            }
            if (hidden > 0)
            {
                try { doc.BlankSketch(); } catch { }
            }
            doc.ClearSelection2(true);
            return hidden;
        }

        private static List<IFeature> EnumerateSketchFeatures(IModelDoc2 doc)
        {
            List<IFeature> result = new List<IFeature>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            IFeature f = doc.FirstFeature() as IFeature;
            while (f != null)
            {
                CollectSketchFeatureIfMatch(f, seen, result);
                IFeature sub = f.GetFirstSubFeature() as IFeature;
                while (sub != null)
                {
                    CollectSketchFeatureIfMatch(sub, seen, result);
                    sub = sub.GetNextSubFeature() as IFeature;
                }
                f = f.GetNextFeature() as IFeature;
            }
            return result;
        }

        private static void CollectSketchFeatureIfMatch(IFeature feat, HashSet<string> seen, List<IFeature> result)
        {
            if (feat == null) return;
            string t = feat.GetTypeName2() ?? string.Empty;
            if (!string.Equals(t, "ProfileFeature", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(t, "3DProfileFeature", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            string name = feat.Name ?? string.Empty;
            if (!string.IsNullOrEmpty(name) && seen.Add(name))
                result.Add(feat);
        }

        /// <summary>
        /// Unpins the SOLIDWORKS Task Pane and optionally unloads the CEF-heavy AURA add-in
        /// (SldAuraEx.dll) at runtime to reduce SWCEFComWrapper background message traffic.
        /// </summary>
        public static Dictionary<string, object> MinimizeCefUiNoise(ISldWorks swApp = null, bool unloadAura = true)
        {
            ISldWorks app = swApp ?? _ctxApp;
            bool taskPaneUnpinned = false;
            bool auraUnloaded = false;
            string auraStatus = "skipped";

            if (app != null)
            {
                try
                {
                    if (app.TaskPaneIsPinned)
                    {
                        app.TaskPaneIsPinned = false;
                        taskPaneUnpinned = true;
                    }
                }
                catch { }

                if (unloadAura)
                {
                    string rev = null;
                    try { rev = app.RevisionNumber(); } catch { }
                    List<string> auraCandidates = new List<string>();
                    foreach (string swInstallDir in SwConnectionManager.EnumerateSolidWorksInstallDirs(null, rev))
                    {
                        string rRoot = Path.GetDirectoryName(swInstallDir);
                        if (!string.IsNullOrWhiteSpace(rRoot))
                        {
                            auraCandidates.Add(Path.Combine(rRoot, @"win_b64\code\bin\SWAura\sldAuraEx.dll"));
                            auraCandidates.Add(Path.Combine(rRoot, @"win_b64\code\bin\SWAura\SldAuraEx.DLL"));
                        }
                    }
                    string foundPath = null;
                    foreach (string c in auraCandidates)
                    {
                        if (File.Exists(c)) { foundPath = c; break; }
                    }
                    if (!string.IsNullOrEmpty(foundPath))
                    {
                        try
                        {
                            int rc = app.UnloadAddIn(foundPath);
                            auraUnloaded = rc == 0 || rc == 1;
                            auraStatus = "UnloadAddIn_rc_" + rc.ToString(CultureInfo.InvariantCulture);
                        }
                        catch (Exception ex)
                        {
                            auraStatus = "error: " + ex.Message;
                        }
                    }
                    else
                    {
                        auraStatus = "not_installed";
                    }
                }
            }

            return new Dictionary<string, object>
            {
                { "task_pane_unpinned", taskPaneUnpinned },
                { "aura_unloaded", auraUnloaded },
                { "aura_status", auraStatus }
            };
        }

        private static int DeleteMateFeaturesBatch(IModelDoc2 doc, List<IFeature> mates, bool rebuild)
        {
            if (doc == null || mates == null || mates.Count == 0) return 0;
            int selected = 0;
            bool ok = false;
            using (SuppressUiUpdates(doc))
            {
                doc.ClearSelection2(true);
                foreach (IFeature mf in mates)
                {
                    if (mf != null && mf.Select2(selected > 0, 0))
                        selected++;
                }
                if (selected > 0)
                    ok = doc.Extension.DeleteSelection2(0);
                doc.ClearSelection2(true);
            }
            if (rebuild && ok && selected > 0)
            {
                try { doc.EditRebuild3(); } catch { }
            }
            return ok ? selected : 0;
        }

        private static void CollectMatesRecursive(IModelDoc2 doc, Func<IFeature, IMate2, bool> predicate, List<IFeature> results)
        {
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            IFeature f = doc.FirstFeature() as IFeature;
            while (f != null)
            {
                if (string.Equals(f.GetTypeName2(), "MateGroup", StringComparison.OrdinalIgnoreCase))
                {
                    IFeature sub = f.GetFirstSubFeature() as IFeature;
                    while (sub != null)
                    {
                        VisitMateOrFolder(sub, predicate, seen, results);
                        sub = sub.GetNextSubFeature() as IFeature;
                    }
                }
                f = f.GetNextFeature() as IFeature;
            }
        }

        private static void VisitMateOrFolder(IFeature feat, Func<IFeature, IMate2, bool> predicate, HashSet<string> seen, List<IFeature> results)
        {
            if (feat == null) return;
            string fType = feat.GetTypeName2() ?? string.Empty;
            string fName = feat.Name ?? string.Empty;
            if (fName.EndsWith("___EndTag___", StringComparison.OrdinalIgnoreCase)) return;

            if (string.Equals(fType, "FtrFolder", StringComparison.OrdinalIgnoreCase))
            {
                IFeatureFolder folder = null;
                try { folder = feat.GetSpecificFeature2() as IFeatureFolder; } catch { }
                if (folder != null)
                {
                    object[] folderFeats = null;
                    try { folderFeats = folder.GetFeatures() as object[]; } catch { }
                    if (folderFeats != null)
                    {
                        foreach (object o in folderFeats)
                            if (o is IFeature child) VisitMateOrFolder(child, predicate, seen, results);
                    }
                }
                IFeature sub = feat.GetFirstSubFeature() as IFeature;
                while (sub != null)
                {
                    VisitMateOrFolder(sub, predicate, seen, results);
                    sub = sub.GetNextSubFeature() as IFeature;
                }
                return;
            }

            IMate2 mate = null;
            try { mate = feat.GetSpecificFeature2() as IMate2; } catch { }
            if (mate == null) return;
            if (!seen.Add(fName)) return;
            if (predicate(feat, mate))
                results.Add(feat);
        }

        /// <summary>Safely activates an open SOLIDWORKS document by title or file path using the given ISldWorks instance.</summary>
        public static IModelDoc2 Activate(ISldWorks swApp, string docName)
        {
            ISldWorks app = swApp ?? _ctxApp;
            if (app == null)
                throw new InvalidOperationException("No active ISldWorks session is bound to SwHelper.Activate.");

            if (string.IsNullOrWhiteSpace(docName))
            {
                IModelDoc2 act = app.ActiveDoc as IModelDoc2;
                if (act == null) throw new InvalidOperationException("No active SOLIDWORKS document.");
                return act;
            }

            IModelDoc2 active = app.ActiveDoc as IModelDoc2;
            if (active != null && SwConnectionManager.MatchesDocumentIdentifier(active, docName))
                return active;

            object[] docs = app.GetDocuments() as object[];
            if (docs != null)
            {
                foreach (object dObj in docs)
                {
                    if (dObj is IModelDoc2 candidate && SwConnectionManager.MatchesDocumentIdentifier(candidate, docName))
                    {
                        SwConnectionManager.ActivateDocumentSafe(app, candidate);
                        return candidate;
                    }
                }
            }

            if (File.Exists(docName))
            {
                SwConnectionManager mgr = new SwConnectionManager();
                IModelDoc2 opened = mgr.OpenOrImport(app, docName, out _);
                if (opened != null)
                {
                    SwConnectionManager.ActivateDocumentSafe(app, opened);
                    return opened;
                }
            }

            throw new InvalidOperationException("Could not find or open SOLIDWORKS document matching: " + docName);
        }

        /// <summary>Silently opens a SOLIDWORKS document (.SLDPRT/.SLDASM/.SLDDRW or neutral CAD) without modal prompts, reusing any already-loaded instance.</summary>
        public static IModelDoc2 OpenDocSilent(
            this ISldWorks swApp,
            string filePath,
            bool readOnly = false,
            bool activate = false,
            string configuration = "")
        {
            ISldWorks app = swApp ?? _ctxApp ?? ResolveActiveApp();
            if (app == null)
                throw new InvalidOperationException("No active ISldWorks session is bound to SwHelper.OpenDocSilent.");
            if (string.IsNullOrWhiteSpace(filePath))
                throw new ArgumentNullException("filePath");

            string fullPath = Path.GetFullPath(filePath.Trim());
            object[] docs = app.GetDocuments() as object[];
            if (docs != null)
            {
                foreach (object dObj in docs)
                {
                    if (dObj is IModelDoc2 existing && SwConnectionManager.MatchesDocumentIdentifier(existing, fullPath))
                    {
                        if (activate)
                            SwConnectionManager.ActivateDocumentSafe(app, existing);
                        return existing;
                    }
                }
            }

            string ext = (Path.GetExtension(fullPath) ?? string.Empty).ToLowerInvariant();
            int docType;
            if (ext == ".sldprt") docType = (int)swDocumentTypes_e.swDocPART;
            else if (ext == ".sldasm") docType = (int)swDocumentTypes_e.swDocASSEMBLY;
            else if (ext == ".slddrw") docType = (int)swDocumentTypes_e.swDocDRAWING;
            else
            {
                SwConnectionManager mgr = new SwConnectionManager();
                IModelDoc2 imported = mgr.OpenOrImport(app, fullPath, out _);
                if (activate && imported != null)
                    SwConnectionManager.ActivateDocumentSafe(app, imported);
                return imported;
            }

            int opts = (int)swOpenDocOptions_e.swOpenDocOptions_Silent;
            if (readOnly)
                opts |= (int)swOpenDocOptions_e.swOpenDocOptions_ReadOnly;

            int errs = 0, warns = 0;
            IModelDoc2 opened = app.OpenDoc6(fullPath, docType, opts, configuration ?? string.Empty, ref errs, ref warns) as IModelDoc2;
            if (opened == null)
            {
                throw new InvalidOperationException(string.Format(
                    CultureInfo.InvariantCulture,
                    "OpenDoc6 returned null for '{0}' (errors={1}, warnings={2}).",
                    fullPath, errs, warns));
            }
            if (activate)
                SwConnectionManager.ActivateDocumentSafe(app, opened);
            return opened;
        }

        /// <summary>Creates a reference plane offset by signedOffsetMeters (meters) from basePlane and blanks it.</summary>
        public static IFeature MakeOffsetPlane(IModelDoc2 doc, string basePlane, double signedOffsetMeters, string name = null)
        {
            if (doc == null) doc = _ctxModel;
            if (doc == null) throw new ArgumentNullException("doc");
            if (string.IsNullOrWhiteSpace(basePlane)) throw new ArgumentNullException("basePlane");

            TryGetPlaneOriginAndNormal(doc, basePlane, out double[] baseOrigin, out double[] baseNormal);

            doc.ClearSelection2(true);
            if (!SwConnectionManager.TrySelectByToken(doc, basePlane, false, 0))
                throw new InvalidOperationException("Could not select base plane or planar face: " + basePlane);

            IFeature feat;
            if (Math.Abs(signedOffsetMeters) < 1e-9)
            {
                feat = doc.FeatureManager.InsertRefPlane(
                    (int)swRefPlaneReferenceConstraints_e.swRefPlaneReferenceConstraint_Coincident,
                    0.0, 0, 0.0, 0, 0.0) as IFeature;
            }
            else
            {
                double absOffset = Math.Abs(signedOffsetMeters);
                int cBase = (int)swRefPlaneReferenceConstraints_e.swRefPlaneReferenceConstraint_Distance;
                int cFlip = signedOffsetMeters < 0
                    ? (cBase | (int)swRefPlaneReferenceConstraints_e.swRefPlaneReferenceConstraint_OptionFlip)
                    : cBase;

                feat = doc.FeatureManager.InsertRefPlane(cFlip, absOffset, 0, 0.0, 0, 0.0) as IFeature;
                if (feat == null)
                    throw new InvalidOperationException("InsertRefPlane returned null for base plane: " + basePlane);

                if (TryGetRefPlaneTransform(feat, out double[] newOrigin, out _))
                {
                    double delta = (newOrigin[0] - baseOrigin[0]) * baseNormal[0] +
                                   (newOrigin[1] - baseOrigin[1]) * baseNormal[1] +
                                   (newOrigin[2] - baseOrigin[2]) * baseNormal[2];
                    if (Math.Abs(delta - signedOffsetMeters) > 1e-5 && (delta * signedOffsetMeters < 0))
                    {
                        doc.ClearSelection2(true);
                        feat.Select2(false, 0);
                        doc.Extension.DeleteSelection2(0);
                        doc.ClearSelection2(true);
                        try { doc.EditRebuild3(); } catch { }

                        if (!SwConnectionManager.TrySelectByToken(doc, basePlane, false, 0))
                            throw new InvalidOperationException("Could not reselect base plane after sign check: " + basePlane);

                        int altConstraint = cFlip == cBase
                            ? (cBase | (int)swRefPlaneReferenceConstraints_e.swRefPlaneReferenceConstraint_OptionFlip)
                            : cBase;
                        feat = doc.FeatureManager.InsertRefPlane(altConstraint, absOffset, 0, 0.0, 0, 0.0) as IFeature;
                    }
                }
            }

            if (feat == null)
                throw new InvalidOperationException("Failed to create offset reference plane from: " + basePlane);

            if (!string.IsNullOrWhiteSpace(name))
            {
                try { feat.Name = name.Trim(); } catch { }
            }

            try
            {
                doc.ClearSelection2(true);
                feat.Select2(false, 0);
                doc.BlankRefGeom();
                doc.ClearSelection2(true);
            }
            catch { }

            return feat;
        }

        /// <summary>Finds a planar face entity in a part or assembly component matching normal and position criteria (meters).</summary>
        public static IEntity FindPlanarFace(
            IComponent2 comp,
            double[] worldPointMm,
            double[] worldOutwardNormal,
            double minAreaMm2 = 0.0,
            double tolMm = 1.5)
        {
            if (comp == null || worldPointMm == null || worldPointMm.Length < 3 ||
                worldOutwardNormal == null || worldOutwardNormal.Length < 3)
                return null;
            if (!(comp.GetModelDoc2() is IPartDoc part))
                return null;

            double[] m = comp.Transform2 != null ? comp.Transform2.ArrayData as double[] : null;
            double[] inv = AssemblyGeometryHelper.InvertTransform16(m);
            double[] ptM = { worldPointMm[0] * 0.001, worldPointMm[1] * 0.001, worldPointMm[2] * 0.001 };
            double[] localPtM = AssemblyGeometryHelper.TransformPointFast(inv, ptM[0], ptM[1], ptM[2]);
            double[] norm = AssemblyGeometryHelper.Normalize(worldOutwardNormal);
            double[] localNorm = AssemblyGeometryHelper.TransformVectorFast(inv, norm[0], norm[1], norm[2]);

            IFace2 face = FindPartPlanarFace(
                part,
                new[] { localPtM[0] * 1000.0, localPtM[1] * 1000.0, localPtM[2] * 1000.0 },
                localNorm,
                minAreaMm2,
                tolMm);
            return face != null ? comp.GetCorrespondingEntity(face) as IEntity : null;
        }

        /// <summary>Finds a planar face in a part document matching normal and position criteria (meters).</summary>
        public static IFace2 FindPartPlanarFace(
            IPartDoc part,
            double[] localPointMm,
            double[] localOutwardNormal,
            double minAreaMm2 = 0.0,
            double tolMm = 1.5)
        {
            if (part == null || localPointMm == null || localPointMm.Length < 3 ||
                localOutwardNormal == null || localOutwardNormal.Length < 3)
                return null;

            object[] bodies = part.GetBodies2((int)swBodyType_e.swSolidBody, false) as object[];
            if (bodies == null) return null;

            double[] targetPtM = { localPointMm[0] * 0.001, localPointMm[1] * 0.001, localPointMm[2] * 0.001 };
            double[] targetNorm = AssemblyGeometryHelper.Normalize(localOutwardNormal);
            double minAreaM2 = Math.Max(0.0, minAreaMm2) * 1e-6;
            double tolM = Math.Max(0.0001, tolMm * 0.001);

            IFace2 bestContained = null;
            double bestContainedDist = double.MaxValue;
            double bestContainedArea = -1.0;

            IFace2 bestAny = null;
            double bestAnyDist = double.MaxValue;
            double bestAnyArea = -1.0;

            foreach (object bObj in bodies)
            {
                if (!(bObj is IBody2 body)) continue;
                object[] faces = body.GetFaces() as object[];
                if (faces == null) continue;

                foreach (object fObj in faces)
                {
                    if (!(fObj is IFace2 face)) continue;
                    ISurface surf = face.GetSurface() as ISurface;
                    if (surf == null || !surf.IsPlane()) continue;
                    double area = face.GetArea();
                    if (area < minAreaM2) continue;

                    if (!AssemblyGeometryHelper.TryGetPlanarFaceNormalAndPoint(face, surf, out double[] ln, out double[] lp))
                        continue;

                    if (AssemblyGeometryHelper.Dot(ln, targetNorm) < 0.98) continue;

                    double pDist = Math.Abs(
                        (targetPtM[0] - lp[0]) * ln[0] +
                        (targetPtM[1] - lp[1]) * ln[1] +
                        (targetPtM[2] - lp[2]) * ln[2]);
                    if (pDist > tolM) continue;

                    double[] fBox = face.GetBox() as double[];
                    bool contained = fBox != null && fBox.Length >= 6 &&
                        targetPtM[0] >= fBox[0] - tolM && targetPtM[0] <= fBox[3] + tolM &&
                        targetPtM[1] >= fBox[1] - tolM && targetPtM[1] <= fBox[4] + tolM &&
                        targetPtM[2] >= fBox[2] - tolM && targetPtM[2] <= fBox[5] + tolM;

                    if (contained)
                    {
                        if (pDist < bestContainedDist - 0.00002 ||
                            (Math.Abs(pDist - bestContainedDist) <= 0.00002 && area > bestContainedArea))
                        {
                            bestContainedDist = pDist;
                            bestContainedArea = area;
                            bestContained = face;
                        }
                    }

                    if (pDist < bestAnyDist - 0.00002 ||
                        (Math.Abs(pDist - bestAnyDist) <= 0.00002 && area > bestAnyArea))
                    {
                        bestAnyDist = pDist;
                        bestAnyArea = area;
                        bestAny = face;
                    }
                }
            }

            return bestContained ?? bestAny;
        }

        /// <summary>Returns true if a planar solid face is currently selected in the document.</summary>
        public static bool IsPlanarSolidFaceSelected(IModelDoc2 doc = null)
        {
            doc = doc ?? _ctxModel;
            if (doc == null) return false;
            try
            {
                ISelectionMgr selMgr = doc.SelectionManager as ISelectionMgr;
                if (selMgr == null || selMgr.GetSelectedObjectCount2(-1) != 1)
                    return false;
                if (selMgr.GetSelectedObjectType3(1, -1) != (int)swSelectType_e.swSelFACES)
                    return false;
                IFace2 face = selMgr.GetSelectedObject6(1, -1) as IFace2;
                ISurface surf = face != null ? face.GetSurface() as ISurface : null;
                return surf != null && surf.IsPlane();
            }
            catch
            {
                return false;
            }
        }

        /// <summary>Resolves a planar solid face from a token or active selection for Hole Wizard placement.</summary>
        public static IFace2 TryResolvePlanarSolidFaceForHole(
            IModelDoc2 doc,
            string faceOrPlaneToken,
            double[] samplePointMeters,
            bool preferPointOnPlane = true)
        {
            doc = doc ?? _ctxModel;
            if (!(doc is IPartDoc part)) return null;

            if (!string.IsNullOrWhiteSpace(faceOrPlaneToken))
            {
                try
                {
                    doc.ClearSelection2(true);
                    if (SwConnectionManager.TrySelectByToken(doc, faceOrPlaneToken, false, 0) &&
                        IsPlanarSolidFaceSelected(doc))
                    {
                        ISelectionMgr selMgr = doc.SelectionManager as ISelectionMgr;
                        IFace2 directFace = selMgr != null ? selMgr.GetSelectedObject6(1, -1) as IFace2 : null;
                        doc.ClearSelection2(true);
                        if (directFace != null)
                            return directFace;
                    }
                    doc.ClearSelection2(true);
                }
                catch { }
            }

            TryGetPlaneOriginAndNormal(doc, faceOrPlaneToken, out double[] pRef, out double[] nRef);
            nRef = AssemblyGeometryHelper.Normalize(nRef);
            double[] sample = (samplePointMeters != null && samplePointMeters.Length >= 3)
                ? samplePointMeters
                : pRef;

            object[] bodies = part.GetBodies2((int)swBodyType_e.swSolidBody, false) as object[];
            if (bodies == null || bodies.Length == 0)
                return null;

            const double tolM = 0.0015;
            IFace2 bestFace = null;
            bool bestInBounds = false;
            double bestPerpDist = double.MaxValue;
            double bestAlignScore = -2.0;

            foreach (object bObj in bodies)
            {
                if (!(bObj is IBody2 body)) continue;
                object[] faces = body.GetFaces() as object[];
                if (faces == null) continue;

                foreach (object fObj in faces)
                {
                    if (!(fObj is IFace2 face)) continue;
                    ISurface surf = face.GetSurface() as ISurface;
                    if (surf == null || !surf.IsPlane()) continue;

                    if (!AssemblyGeometryHelper.TryGetPlanarFaceNormalAndPoint(face, surf, out double[] nFace, out double[] pFace))
                        continue;

                    double align = AssemblyGeometryHelper.Dot(nFace, nRef);
                    if (Math.Abs(align) < 0.98) continue;

                    double signedToSample =
                        (sample[0] - pFace[0]) * nFace[0] +
                        (sample[1] - pFace[1]) * nFace[1] +
                        (sample[2] - pFace[2]) * nFace[2];
                    double perpDist = Math.Abs(signedToSample);

                    double denom = AssemblyGeometryHelper.Dot(nRef, nFace);
                    double tProj = Math.Abs(denom) > 1e-6
                        ? ((pFace[0] - sample[0]) * nFace[0] + (pFace[1] - sample[1]) * nFace[1] + (pFace[2] - sample[2]) * nFace[2]) / denom
                        : 0.0;
                    double projX = sample[0] + tProj * nRef[0];
                    double projY = sample[1] + tProj * nRef[1];
                    double projZ = sample[2] + tProj * nRef[2];

                    double[] fBox = face.GetBox() as double[];
                    bool inBounds = fBox != null && fBox.Length >= 6 &&
                        projX >= fBox[0] - tolM && projX <= fBox[3] + tolM &&
                        projY >= fBox[1] - tolM && projY <= fBox[4] + tolM &&
                        projZ >= fBox[2] - tolM && projZ <= fBox[5] + tolM;

                    bool isBetter = false;
                    if (bestFace == null)
                    {
                        isBetter = true;
                    }
                    else if (inBounds != bestInBounds)
                    {
                        isBetter = inBounds;
                    }
                    else if (preferPointOnPlane && Math.Abs(perpDist - bestPerpDist) > 1e-5)
                    {
                        isBetter = perpDist < bestPerpDist;
                    }
                    else if (Math.Abs(align - bestAlignScore) > 1e-3)
                    {
                        isBetter = align > bestAlignScore;
                    }
                    else if (perpDist < bestPerpDist)
                    {
                        isBetter = true;
                    }

                    if (isBetter)
                    {
                        bestFace = face;
                        bestInBounds = inBounds;
                        bestPerpDist = perpDist;
                        bestAlignScore = align;
                    }
                }
            }

            return bestFace;
        }

        /// <summary>Finds a cylindrical face entity matching axis, radius (meters), and position criteria (meters).</summary>
        public static IEntity FindCylindricalFace(
            IComponent2 comp,
            double[] worldPointMm,
            double[] worldAxis,
            double radiusMm,
            double radiusTolMm = 0.5)
        {
            if (comp == null || worldPointMm == null || worldPointMm.Length < 3 ||
                worldAxis == null || worldAxis.Length < 3)
                return null;
            if (!(comp.GetModelDoc2() is IPartDoc part))
                return null;

            double[] cMat = comp.Transform2 != null ? comp.Transform2.ArrayData as double[] : null;
            double[] ptM = { worldPointMm[0] * 0.001, worldPointMm[1] * 0.001, worldPointMm[2] * 0.001 };
            double[] axisU = AssemblyGeometryHelper.Normalize(worldAxis);
            double targetRadM = radiusMm * 0.001;
            double radTolM = Math.Max(0.00005, radiusTolMm * 0.001);

            object[] bodies = part.GetBodies2((int)swBodyType_e.swSolidBody, false) as object[];
            if (bodies == null) return null;

            IFace2 best = null;
            double bestScore = double.MaxValue;

            foreach (object bObj in bodies)
            {
                if (!(bObj is IBody2 body)) continue;
                object[] faces = body.GetFaces() as object[];
                if (faces == null) continue;

                foreach (object fObj in faces)
                {
                    if (!(fObj is IFace2 face)) continue;
                    ISurface surf = face.GetSurface() as ISurface;
                    if (surf == null || !surf.IsCylinder()) continue;

                    double[] cp = surf.CylinderParams as double[];
                    if (cp == null || cp.Length < 7) continue;

                    double rad = cp[6];
                    if (targetRadM > 0.0 && Math.Abs(rad - targetRadM) > radTolM) continue;

                    double[] gAxis = AssemblyGeometryHelper.TransformVectorFast(cMat, cp[3], cp[4], cp[5]);
                    if (Math.Abs(AssemblyGeometryHelper.Dot(gAxis, axisU)) < 0.98) continue;

                    double[] gOrig = AssemblyGeometryHelper.TransformPointFast(cMat, cp[0], cp[1], cp[2]);
                    double dx = ptM[0] - gOrig[0], dy = ptM[1] - gOrig[1], dz = ptM[2] - gOrig[2];
                    double proj = dx * gAxis[0] + dy * gAxis[1] + dz * gAxis[2];
                    double px = dx - proj * gAxis[0], py = dy - proj * gAxis[1], pz = dz - proj * gAxis[2];
                    double perp = Math.Sqrt(px * px + py * py + pz * pz);

                    double[] fBox = face.GetBox() as double[];
                    double axGap = 0.0;
                    if (fBox != null && fBox.Length >= 6)
                    {
                        AssemblyGeometryHelper.TransformAabbFast(cMat, fBox, out double[] bMin, out double[] bMax);
                        double pad = 0.005;
                        if (ptM[0] < bMin[0] - pad) axGap += bMin[0] - ptM[0];
                        else if (ptM[0] > bMax[0] + pad) axGap += ptM[0] - bMax[0];
                        if (ptM[1] < bMin[1] - pad) axGap += bMin[1] - ptM[1];
                        else if (ptM[1] > bMax[1] + pad) axGap += ptM[1] - bMax[1];
                        if (ptM[2] < bMin[2] - pad) axGap += bMin[2] - ptM[2];
                        else if (ptM[2] > bMax[2] + pad) axGap += ptM[2] - bMax[2];
                    }

                    double score = perp * 100.0 + axGap * 10.0 + Math.Abs(rad - targetRadM);
                    if (score < bestScore)
                    {
                        bestScore = score;
                        best = face;
                    }
                }
            }

            return best != null ? comp.GetCorrespondingEntity(best) as IEntity : null;
        }

        /// <summary>Moves components into a named FeatureManager folder in an assembly.</summary>
        public static int MoveComponentsToFolder(IAssemblyDoc assy, IEnumerable<IComponent2> comps, string folderName = "McMaster Hardware")
        {
            if (assy == null || comps == null) return 0;
            List<IComponent2> list = new List<IComponent2>();
            foreach (IComponent2 c in comps)
                if (c != null) list.Add(c);
            return AssemblyGeometryHelper.MoveComponentsToFolder(assy as IModelDoc2, assy, list, folderName);
        }

        /// <summary>Moves named components into a named FeatureManager folder in an assembly.</summary>
        public static int MoveComponentsToFolder(IAssemblyDoc assy, IEnumerable<string> compNames, string folderName = "McMaster Hardware")
        {
            if (assy == null || compNames == null) return 0;
            List<IComponent2> list = AssemblyGeometryHelper.ResolveComponentsMatching(assy, compNames, includeSuppressed: true);
            return AssemblyGeometryHelper.MoveComponentsToFolder(assy as IModelDoc2, assy, list, folderName);
        }

        /// <summary>Moves a raw object array of components into a named FeatureManager folder in an assembly.</summary>
        public static int MoveComponentsToFolder(IAssemblyDoc assy, object[] comps, string folderName = "McMaster Hardware")
        {
            if (assy == null || comps == null) return 0;
            List<IComponent2> list = new List<IComponent2>();
            foreach (object o in comps)
                if (o is IComponent2 c) list.Add(c);
            return AssemblyGeometryHelper.MoveComponentsToFolder(assy as IModelDoc2, assy, list, folderName);
        }

        /// <summary>Mates two components by aligning their principal planes with optional offsets (meters).</summary>
        public static List<IMate2> MateByPrincipalPlanes(
            IAssemblyDoc assy,
            IComponent2 comp,
            IComponent2 targetRefComponentOrRoot = null,
            IMathTransform transform = null)
        {
            return MateByPrincipalPlanesCore(
                assy,
                comp,
                targetRefComponentOrRoot,
                transform,
                deferRebuild: false,
                skipUnfixCheck: false,
                planeCache: null,
                deferredChecks: null);
        }

        internal static List<IMate2> MateByPrincipalPlanesCore(
            IAssemblyDoc assy,
            IComponent2 comp,
            IComponent2 targetRefComponentOrRoot,
            IMathTransform transform,
            bool deferRebuild,
            bool skipUnfixCheck,
            Dictionary<string, LocalPlaneTriplet> planeCache,
            List<PendingPrincipalPlaneCheck> deferredChecks)
        {
            if (assy == null) throw new ArgumentNullException("assy");
            if (comp == null) throw new ArgumentNullException("comp");

            IModelDoc2 assyDoc = assy as IModelDoc2;
            if (!skipUnfixCheck && comp.IsFixed())
            {
                assyDoc.ClearSelection2(true);
                comp.Select4(false, null, false);
                assy.UnfixComponent();
                assyDoc.ClearSelection2(true);
            }

            if (transform != null)
            {
                MathTransform concreteXf = transform as MathTransform;
                if (concreteXf != null)
                {
                    comp.Transform2 = concreteXf;
                }
            }

            double[] compMat = comp.Transform2 != null ? comp.Transform2.ArrayData as double[] : AssemblyGeometryHelper.IdentityTransform16();
            double[] expectedOrigin = { compMat[9], compMat[10], compMat[11] };

            double[] refMat = (targetRefComponentOrRoot != null && targetRefComponentOrRoot.Transform2 != null)
                ? targetRefComponentOrRoot.Transform2.ArrayData as double[]
                : AssemblyGeometryHelper.IdentityTransform16();

            IModelDoc2 compDoc = comp.GetModelDoc2() as IModelDoc2;
            if (compDoc == null)
                throw new InvalidOperationException("Cannot mate principal planes of lightweight/unloaded component: " + comp.Name2);

            IModelDoc2 refDoc = targetRefComponentOrRoot != null
                ? (targetRefComponentOrRoot.GetModelDoc2() as IModelDoc2 ?? assyDoc)
                : assyDoc;

            string[] stdNames = { "Front Plane", "Top Plane", "Right Plane" };
            List<PlaneSpec> compPlanes = ReadPrincipalPlanes(compDoc, comp, compMat, stdNames, planeCache);
            List<PlaneSpec> refPlanes = ReadPrincipalPlanes(refDoc, targetRefComponentOrRoot, refMat, stdNames, planeCache);

            List<IMate2> createdMates = new List<IMate2>(3);
            List<DistCheckItem> distChecks = new List<DistCheckItem>(3);
            HashSet<int> usedRef = new HashSet<int>();

            foreach (PlaneSpec cp in compPlanes)
            {
                int matchIdx = -1;
                double bestDot = 0.0;
                for (int j = 0; j < refPlanes.Count; j++)
                {
                    if (usedRef.Contains(j)) continue;
                    double d = Math.Abs(AssemblyGeometryHelper.Dot(cp.WorldNormal, refPlanes[j].WorldNormal));
                    if (d > bestDot)
                    {
                        bestDot = d;
                        matchIdx = j;
                    }
                }

                if (matchIdx < 0 || bestDot < 0.999)
                {
                    throw new InvalidOperationException(string.Format(
                        CultureInfo.InvariantCulture,
                        "Component '{0}' is not orthogonal to target reference frame (best plane dot={1:F4}); MateByPrincipalPlanes requires axis-aligned orthogonality.",
                        comp.Name2, bestDot));
                }

                usedRef.Add(matchIdx);
                PlaneSpec rp = refPlanes[matchIdx];

                double dot = AssemblyGeometryHelper.Dot(cp.WorldNormal, rp.WorldNormal);
                int align = dot >= 0
                    ? (int)swMateAlign_e.swMateAlignALIGNED
                    : (int)swMateAlign_e.swMateAlignANTI_ALIGNED;

                double[] diff =
                {
                    cp.WorldOrigin[0] - rp.WorldOrigin[0],
                    cp.WorldOrigin[1] - rp.WorldOrigin[1],
                    cp.WorldOrigin[2] - rp.WorldOrigin[2]
                };
                double signedDist = AssemblyGeometryHelper.Dot(diff, rp.WorldNormal);

                int mateType = Math.Abs(signedDist) < 1e-6
                    ? (int)swMateType_e.swMateCOINCIDENT
                    : (int)swMateType_e.swMateDISTANCE;
                bool flip = signedDist < 0.0;
                double distAbs = Math.Abs(signedDist);

                assyDoc.ClearSelection2(true);
                bool s1 = cp.Feature.Select2(false, 1);
                bool s2 = rp.Feature.Select2(true, 1);
                if (!s1 || !s2)
                    throw new InvalidOperationException(string.Format("Failed to select planes '{0}' / '{1}' for MateByPrincipalPlanes.", cp.Name, rp.Name));

                int mErr;
                IMate2 mate = assy.AddMate5(
                    mateType,
                    align,
                    flip,
                    distAbs, distAbs, distAbs,
                    1.0, 1.0,
                    0.0, 0.0, 0.0,
                    false,
                    false,
                    0,
                    out mErr);
                assyDoc.ClearSelection2(true);

                if (mate == null || mErr != (int)swAddMateError_e.swAddMateError_NoError)
                {
                    throw new InvalidOperationException(string.Format(
                        "AddMate5 failed for principal plane pair '{0}' <-> '{1}' with error code {2}.",
                        cp.Name, rp.Name, mErr));
                }

                createdMates.Add(mate);
                if (mateType == (int)swMateType_e.swMateDISTANCE)
                {
                    distChecks.Add(new DistCheckItem
                    {
                        Mate = mate,
                        RefNormal = rp.WorldNormal,
                        AbsDist = distAbs
                    });
                }
            }

            if (distChecks.Count > 0)
            {
                PendingPrincipalPlaneCheck pending = new PendingPrincipalPlaneCheck
                {
                    Component = comp,
                    ExpectedOrigin = expectedOrigin,
                    DistChecks = distChecks
                };

                if (deferRebuild && deferredChecks != null)
                {
                    deferredChecks.Add(pending);
                }
                else
                {
                    VerifyAndFlipPrincipalPlaneMates(assyDoc, new List<PendingPrincipalPlaneCheck> { pending }, runPostFlipRebuild: true);
                }
            }
            else if (!deferRebuild)
            {
                assyDoc.EditRebuild3();
            }

            return createdMates;
        }

        internal static bool VerifyAndFlipPrincipalPlaneMates(
            IModelDoc2 assyDoc,
            List<PendingPrincipalPlaneCheck> checks,
            bool runPostFlipRebuild)
        {
            if (assyDoc == null || checks == null || checks.Count == 0)
                return false;

            // One EditRebuild3 solve across all queued components in the batch (never ForceRebuild3)
            assyDoc.EditRebuild3();

            bool flippedAny = false;
            foreach (PendingPrincipalPlaneCheck item in checks)
            {
                if (item == null || item.Component == null || item.DistChecks == null || item.DistChecks.Count == 0)
                    continue;
                MathTransform xf = item.Component.Transform2;
                double[] actualMat = xf != null ? xf.ArrayData as double[] : null;
                if (actualMat == null || actualMat.Length < 12)
                    continue;

                foreach (DistCheckItem dc in item.DistChecks)
                {
                    double errAlong =
                        (actualMat[9] - item.ExpectedOrigin[0]) * dc.RefNormal[0] +
                        (actualMat[10] - item.ExpectedOrigin[1]) * dc.RefNormal[1] +
                        (actualMat[11] - item.ExpectedOrigin[2]) * dc.RefNormal[2];
                    if (Math.Abs(errAlong) > Math.Max(0.00005, 0.5 * dc.AbsDist))
                    {
                        IFeature mateFeat = dc.Mate as IFeature;
                        IDistanceMateFeatureData dData = mateFeat != null ? mateFeat.GetDefinition() as IDistanceMateFeatureData : null;
                        if (dData != null)
                        {
                            dData.FlipDimension = !dData.FlipDimension;
                            if (!mateFeat.ModifyDefinition(dData, assyDoc, null) && dc.Mate.CanBeFlipped)
                                dc.Mate.Flipped = !dc.Mate.Flipped;
                            flippedAny = true;
                        }
                        else if (dc.Mate.CanBeFlipped)
                        {
                            dc.Mate.Flipped = !dc.Mate.Flipped;
                            flippedAny = true;
                        }
                    }
                }
            }

            if (flippedAny && runPostFlipRebuild)
                assyDoc.EditRebuild3();

            return flippedAny;
        }

        private class PlaneSpec
        {
            public string Name;
            public IFeature Feature;
            public double[] WorldOrigin;
            public double[] WorldNormal;
        }

        internal class DistCheckItem
        {
            public IMate2 Mate;
            public double[] RefNormal;
            public double AbsDist;
        }

        internal class PendingPrincipalPlaneCheck
        {
            public IComponent2 Component;
            public double[] ExpectedOrigin;
            public List<DistCheckItem> DistChecks;
        }

        internal class LocalPlaneTriplet
        {
            public string[] Names = new string[3];
            public IFeature[] DocFeatures = new IFeature[3];
            public double[][] LocalOrigins = new double[3][];
            public double[][] LocalNormals = new double[3][];
        }

        private static LocalPlaneTriplet GetOrReadLocalPlaneTriplet(
            IModelDoc2 doc,
            string[] stdNames,
            Dictionary<string, LocalPlaneTriplet> cache)
        {
            string key = null;
            if (cache != null && doc != null)
            {
                try
                {
                    key = (doc.GetPathName() ?? string.Empty) + "|" + (doc.GetTitle() ?? string.Empty);
                    if (cache.TryGetValue(key, out LocalPlaneTriplet cached) && cached != null)
                        return cached;
                }
                catch { }
            }

            double[][] defaultNorms =
            {
                new[] { 0.0, 0.0, 1.0 },
                new[] { 0.0, 1.0, 0.0 },
                new[] { 1.0, 0.0, 0.0 }
            };

            List<IFeature> allRefPlanes = CollectFirstThreeRefPlanes(doc);
            LocalPlaneTriplet triplet = new LocalPlaneTriplet();

            for (int i = 0; i < 3; i++)
            {
                IFeature partFeat = null;
                foreach (IFeature rf in allRefPlanes)
                {
                    if (string.Equals(rf.Name, stdNames[i], StringComparison.OrdinalIgnoreCase))
                    {
                        partFeat = rf;
                        break;
                    }
                }
                if (partFeat == null && i < allRefPlanes.Count)
                    partFeat = allRefPlanes[i];
                if (partFeat == null)
                    partFeat = FindRefPlaneFeatureByName(doc, stdNames[i]);

                double[] localOrigin = { 0.0, 0.0, 0.0 };
                double[] localNormal = defaultNorms[i];
                if (partFeat != null && TryGetRefPlaneTransform(partFeat, out double[] ro, out double[] rn))
                {
                    localOrigin = ro;
                    localNormal = rn;
                }

                triplet.Names[i] = partFeat != null && !string.IsNullOrEmpty(partFeat.Name) ? partFeat.Name : stdNames[i];
                triplet.DocFeatures[i] = partFeat;
                triplet.LocalOrigins[i] = localOrigin;
                triplet.LocalNormals[i] = localNormal;
            }

            if (cache != null && !string.IsNullOrEmpty(key))
                cache[key] = triplet;

            return triplet;
        }

        private static List<PlaneSpec> ReadPrincipalPlanes(
            IModelDoc2 doc,
            IComponent2 comp,
            double[] worldMat,
            string[] stdNames,
            Dictionary<string, LocalPlaneTriplet> cache = null)
        {
            List<PlaneSpec> list = new List<PlaneSpec>(3);
            LocalPlaneTriplet triplet = GetOrReadLocalPlaneTriplet(doc, stdNames, cache);

            List<IFeature> allCompRefPlanes = null;
            for (int i = 0; i < 3; i++)
            {
                string preferredName = triplet.Names[i] ?? stdNames[i];
                IFeature compFeat = null;
                if (comp != null)
                {
                    compFeat = comp.FeatureByName(preferredName);
                    if (compFeat == null && !string.Equals(preferredName, stdNames[i], StringComparison.OrdinalIgnoreCase))
                        compFeat = comp.FeatureByName(stdNames[i]);
                    if (compFeat == null)
                    {
                        if (allCompRefPlanes == null) allCompRefPlanes = CollectFirstThreeCompRefPlanes(comp);
                        if (i < allCompRefPlanes.Count) compFeat = allCompRefPlanes[i];
                    }
                }
                else
                {
                    compFeat = triplet.DocFeatures[i];
                }

                if (compFeat == null)
                    throw new InvalidOperationException("Could not locate standard reference plane '" + stdNames[i] + "' on " + (comp != null ? comp.Name2 : doc.GetTitle()));

                double[] localOrigin = triplet.LocalOrigins[i];
                double[] localNormal = triplet.LocalNormals[i];

                list.Add(new PlaneSpec
                {
                    Name = compFeat.Name,
                    Feature = compFeat,
                    WorldOrigin = AssemblyGeometryHelper.TransformPointFast(worldMat, localOrigin[0], localOrigin[1], localOrigin[2]),
                    WorldNormal = AssemblyGeometryHelper.TransformVectorFast(worldMat, localNormal[0], localNormal[1], localNormal[2])
                });
            }
            return list;
        }

        private static List<IFeature> CollectFirstThreeCompRefPlanes(IComponent2 comp)
        {
            List<IFeature> list = new List<IFeature>(3);
            if (comp == null) return list;
            IFeature f = comp.FirstFeature() as IFeature;
            int guard = 0;
            while (f != null && guard++ < 30 && list.Count < 3)
            {
                if (string.Equals(f.GetTypeName2(), "RefPlane", StringComparison.OrdinalIgnoreCase))
                    list.Add(f);
                f = f.GetNextFeature() as IFeature;
            }
            return list;
        }

        private static IFeature FindRefPlaneFeatureByName(IModelDoc2 doc, string name)
        {
            if (doc == null || string.IsNullOrWhiteSpace(name)) return null;
            IFeature f = doc.FirstFeature() as IFeature;
            int guard = 0;
            while (f != null && guard++ < 50)
            {
                if (string.Equals(f.GetTypeName2(), "RefPlane", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase))
                    return f;
                f = f.GetNextFeature() as IFeature;
            }
            return null;
        }

        private static List<IFeature> CollectFirstThreeRefPlanes(IModelDoc2 doc)
        {
            List<IFeature> list = new List<IFeature>(3);
            IFeature f = doc.FirstFeature() as IFeature;
            int guard = 0;
            while (f != null && guard++ < 30 && list.Count < 3)
            {
                if (string.Equals(f.GetTypeName2(), "RefPlane", StringComparison.OrdinalIgnoreCase))
                    list.Add(f);
                f = f.GetNextFeature() as IFeature;
            }
            return list;
        }

        private static void TryGetPlaneOriginAndNormal(IModelDoc2 doc, string selector, out double[] origin, out double[] normal)
        {
            origin = new[] { 0.0, 0.0, 0.0 };
            normal = new[] { 0.0, 0.0, 1.0 };

            string clean = (selector ?? "").Trim();
            if (clean.StartsWith("face:", StringComparison.OrdinalIgnoreCase))
            {
                IFace2 f = SwConnectionManager.FindFaceByToken(doc, clean);
                if (f != null && AssemblyGeometryHelper.TryGetPlanarFaceNormalAndPoint(f, null, out double[] fn, out double[] fp))
                {
                    origin = fp;
                    normal = fn;
                    return;
                }
            }

            IFeature rf = FindRefPlaneFeatureByName(doc, clean);
            if (rf != null && TryGetRefPlaneTransform(rf, out double[] ro, out double[] rn))
            {
                origin = ro;
                normal = rn;
                return;
            }

            string up = clean.ToUpperInvariant();
            if (up.Contains("TOP")) normal = new[] { 0.0, 1.0, 0.0 };
            else if (up.Contains("RIGHT")) normal = new[] { 1.0, 0.0, 0.0 };
            else normal = new[] { 0.0, 0.0, 1.0 };
        }

        private static bool TryGetRefPlaneTransform(IFeature planeFeat, out double[] origin, out double[] normal)
        {
            origin = null;
            normal = null;
            if (planeFeat == null) return false;
            IRefPlane rp = planeFeat.GetSpecificFeature2() as IRefPlane;
            if (rp == null) return false;
            MathTransform xf = rp.Transform;
            double[] d = xf != null ? xf.ArrayData as double[] : null;
            if (d == null || d.Length < 12) return false;
            origin = new[] { d[9], d[10], d[11] };
            normal = AssemblyGeometryHelper.Normalize(new[] { d[6], d[7], d[8] });
            return true;
        }

        /// <summary>Returns the top-level components in an assembly (optionally filtering out suppressed ones).</summary>
        public static List<IComponent2> TopComponents(
            IAssemblyDoc assy = null,
            string prefix = null,
            bool includeSuppressed = false)
        {
            assy = assy ?? (_ctxModel as IAssemblyDoc);
            List<IComponent2> list = new List<IComponent2>();
            if (assy == null) return list;

            object[] raw = assy.GetComponents(true) as object[];
            if (raw == null) return list;

            foreach (object co in raw)
            {
                if (!(co is IComponent2 c)) continue;
                if (!includeSuppressed && c.IsSuppressed()) continue;
                if (!string.IsNullOrEmpty(prefix))
                {
                    string n = c.Name2 ?? string.Empty;
                    if (!n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                }
                list.Add(c);
            }
            return list;
        }

        /// <summary>Preloads partOrAssyPath silently if needed, inserts it into the assembly at (xM, yM, zM) in meters, syncs configuration + linked Display State, and optionally floats it.</summary>
        public static IComponent2 AddComponent(
            this IAssemblyDoc assy,
            string partOrAssyPath,
            double xM = 0.0,
            double yM = 0.0,
            double zM = 0.0,
            string configuration = "",
            bool unfix = true)
        {
            assy = assy ?? (_ctxModel as IAssemblyDoc);
            IModelDoc2 assyDoc = (assy as IModelDoc2) ?? _ctxModel;
            if (assy == null || assyDoc == null)
                throw new InvalidOperationException("AddComponent requires an active IAssemblyDoc.");
            if (string.IsNullOrWhiteSpace(partOrAssyPath))
                throw new ArgumentNullException("partOrAssyPath");

            string fullPath = Path.GetFullPath(partOrAssyPath.Trim());
            string cfg = (configuration ?? string.Empty).Trim();
            ISldWorks app = _ctxApp ?? ResolveActiveApp();
            if (app != null && File.Exists(fullPath))
            {
                OpenDocSilent(app, fullPath, readOnly: false, activate: false, configuration: cfg);
                SwConnectionManager.ActivateDocumentSafe(app, assyDoc);
            }

            IComponent2 comp = assy.AddComponent5(
                fullPath,
                (int)swAddComponentConfigOptions_e.swAddComponentConfigOptions_CurrentSelectedConfig,
                string.Empty,
                !string.IsNullOrEmpty(cfg),
                cfg,
                xM, yM, zM);
            if (comp == null)
                throw new InvalidOperationException("AddComponent5 returned null for: " + fullPath);

            if (!string.IsNullOrEmpty(cfg))
                SetComponentConfigurationAndDisplayState(comp, cfg, null, out _, out _, out _);

            if (unfix && comp.IsFixed())
            {
                assyDoc.ClearSelection2(true);
                if (comp.Select4(false, null, false))
                    assy.UnfixComponent();
                assyDoc.ClearSelection2(true);
            }
            return comp;
        }

        private static void SelectMatePairIfProvided(IModelDoc2 assyDoc, IAssemblyDoc assy, string selA, string selB)
        {
            bool hasA = !string.IsNullOrWhiteSpace(selA);
            bool hasB = !string.IsNullOrWhiteSpace(selB);
            if (!hasA && !hasB) return;
            if (!hasA || !hasB)
                throw new ArgumentException("Pass both selA and selB (or omit both when entities are already selected with mark=1).");

            assyDoc.ClearSelection2(true);
            if (!TrySelectSingleMateTarget(assyDoc, assy, selA.Trim(), append: false) ||
                !TrySelectSingleMateTarget(assyDoc, assy, selB.Trim(), append: true))
            {
                assyDoc.ClearSelection2(true);
                throw new InvalidOperationException("Failed to select mate pair: '" + selA + "' and '" + selB + "'.");
            }
        }

        private static bool TrySelectSingleMateTarget(IModelDoc2 assyDoc, IAssemblyDoc assy, string token, bool append)
        {
            if (AssemblyGeometryHelper.TrySelectAssemblyTarget(assyDoc, assy, token, append, 1))
                return true;
            if (SwConnectionManager.TrySelectByToken(assyDoc, token, append, 1))
                return true;
            string[] types = { "PLANE", "AXIS", "FACE", "EDGE", "SKETCHPOINT", "ORIGIN", "" };
            foreach (string t in types)
            {
                if (assyDoc.Extension.SelectByID2(token, t, 0, 0, 0, append, 1, null, 0))
                    return true;
            }
            return false;
        }

        /// <summary>Creates an assembly mate on currently selected mark-1 entities (distM in meters, angleRad in radians), verifying swAddMateError_NoError == 1.</summary>
        public static IMate2 AddMate(
            this IAssemblyDoc assy,
            int mateType,
            int align = (int)swMateAlign_e.swMateAlignCLOSEST,
            double distM = 0.0,
            double angleRad = 0.0,
            bool flip = false,
            bool lockRotation = false)
        {
            assy = assy ?? (_ctxModel as IAssemblyDoc);
            IModelDoc2 doc = (assy as IModelDoc2) ?? _ctxModel;
            if (assy == null || doc == null)
                throw new InvalidOperationException("AddMate requires an active IAssemblyDoc.");

            int errCode;
            IMate2 mate = assy.AddMate5(
                mateType, align, flip,
                distM, distM, distM,
                1.0, 1.0,
                angleRad, angleRad, angleRad,
                false, lockRotation, 0, out errCode);
            doc.ClearSelection2(true);

            if (mate == null || errCode != (int)swAddMateError_e.swAddMateError_NoError)
            {
                throw new InvalidOperationException(string.Format(
                    CultureInfo.InvariantCulture,
                    "AddMate5 failed (error_code={0}, mate_type={1}).",
                    errCode, mateType));
            }
            return mate;
        }

        /// <summary>Creates a Coincident mate between selA and selB (or currently selected mark-1 entities if both omitted).</summary>
        public static IMate2 AddCoincidentMate(
            this IAssemblyDoc assy,
            string selA = null,
            string selB = null,
            int align = (int)swMateAlign_e.swMateAlignCLOSEST)
        {
            assy = assy ?? (_ctxModel as IAssemblyDoc);
            IModelDoc2 doc = (assy as IModelDoc2) ?? _ctxModel;
            if (assy == null || doc == null)
                throw new InvalidOperationException("AddCoincidentMate requires an active IAssemblyDoc.");
            SelectMatePairIfProvided(doc, assy, selA, selB);
            return AddMate(assy, (int)swMateType_e.swMateCOINCIDENT, align);
        }

        /// <summary>Creates a Distance mate of distM (meters) between selA and selB (or currently selected mark-1 entities).</summary>
        public static IMate2 AddDistanceMate(
            this IAssemblyDoc assy,
            double distM,
            bool flip = false,
            int align = (int)swMateAlign_e.swMateAlignALIGNED,
            string selA = null,
            string selB = null)
        {
            assy = assy ?? (_ctxModel as IAssemblyDoc);
            IModelDoc2 doc = (assy as IModelDoc2) ?? _ctxModel;
            if (assy == null || doc == null)
                throw new InvalidOperationException("AddDistanceMate requires an active IAssemblyDoc.");
            SelectMatePairIfProvided(doc, assy, selA, selB);
            return AddMate(assy, (int)swMateType_e.swMateDISTANCE, align, Math.Abs(distM), 0.0, flip);
        }

        /// <summary>Creates a Distance mate of distMm (millimeters) between selA and selB (or currently selected mark-1 entities).</summary>
        public static IMate2 AddDistanceMateMm(
            this IAssemblyDoc assy,
            double distMm,
            bool flip = false,
            int align = (int)swMateAlign_e.swMateAlignALIGNED,
            string selA = null,
            string selB = null)
        {
            return AddDistanceMate(assy, distMm * 0.001, flip, align, selA, selB);
        }

        /// <summary>Creates a Distance mate of distIn (inches) between selA and selB (or currently selected mark-1 entities).</summary>
        public static IMate2 AddDistanceMateIn(
            this IAssemblyDoc assy,
            double distIn,
            bool flip = false,
            int align = (int)swMateAlign_e.swMateAlignALIGNED,
            string selA = null,
            string selB = null)
        {
            return AddDistanceMate(assy, distIn * 0.0254, flip, align, selA, selB);
        }

        /// <summary>Creates a Concentric mate between selA and selB (or currently selected mark-1 entities).</summary>
        public static IMate2 AddConcentricMate(
            this IAssemblyDoc assy,
            string selA = null,
            string selB = null,
            bool lockRotation = false,
            int align = (int)swMateAlign_e.swMateAlignCLOSEST)
        {
            assy = assy ?? (_ctxModel as IAssemblyDoc);
            IModelDoc2 doc = (assy as IModelDoc2) ?? _ctxModel;
            if (assy == null || doc == null)
                throw new InvalidOperationException("AddConcentricMate requires an active IAssemblyDoc.");
            SelectMatePairIfProvided(doc, assy, selA, selB);
            return AddMate(assy, (int)swMateType_e.swMateCONCENTRIC, align, 0.0, 0.0, false, lockRotation);
        }

        /// <summary>Creates a translation MathTransform in meters (x, y, z).</summary>
        public static MathTransform MakeTransform(
            double[] ex,
            double[] ey,
            double[] ez,
            double[] originMm)
        {
            return MakeTransform(_ctxApp, ex, ey, ez, originMm);
        }

        /// <summary>Creates a translation MathTransform in meters (x, y, z).</summary>
        public static MathTransform MakeTransform(
            ISldWorks app,
            double[] ex,
            double[] ey,
            double[] ez,
            double[] originMm)
        {
            app = app ?? _ctxApp;
            if (app == null) throw new InvalidOperationException("No active ISldWorks instance for MakeTransform.");
            IMathUtility mu = app.GetMathUtility() as IMathUtility;
            if (mu == null) throw new InvalidOperationException("Failed to obtain IMathUtility.");

            if (ex != null && ey != null && ez == null)
                ez = AssemblyGeometryHelper.Cross(ex, ey);
            else if (ex != null && ez != null && ey == null)
                ey = AssemblyGeometryHelper.Cross(ez, ex);
            else if (ey != null && ez != null && ex == null)
                ex = AssemblyGeometryHelper.Cross(ey, ez);

            double[] ux = AssemblyGeometryHelper.Normalize(ex ?? new[] { 1.0, 0.0, 0.0 });
            double[] uz = AssemblyGeometryHelper.Normalize(AssemblyGeometryHelper.Cross(ux, ey ?? new[] { 0.0, 1.0, 0.0 }));
            double[] uy = AssemblyGeometryHelper.Normalize(AssemblyGeometryHelper.Cross(uz, ux));
            double oxM = originMm != null && originMm.Length > 0 ? originMm[0] * 0.001 : 0.0;
            double oyM = originMm != null && originMm.Length > 1 ? originMm[1] * 0.001 : 0.0;
            double ozM = originMm != null && originMm.Length > 2 ? originMm[2] * 0.001 : 0.0;

            return mu.CreateTransform(new[]
            {
                ux[0], ux[1], ux[2],
                uy[0], uy[1], uy[2],
                uz[0], uz[1], uz[2],
                oxM, oyM, ozM,
                1.0, 0.0, 0.0, 0.0
            }) as MathTransform;
        }

        /// <summary>Creates an assembly mate between two entity objects with optional distance/angle (meters/radians).</summary>
        public static IMate2 MateEntities(
            IAssemblyDoc assy,
            IEntity entA,
            IEntity entB,
            int mateType,
            int align = (int)swMateAlign_e.swMateAlignCLOSEST,
            double distMm = 0.0,
            double angleDeg = 0.0,
            bool flip = false,
            bool lockRotation = false)
        {
            assy = assy ?? (_ctxModel as IAssemblyDoc);
            IModelDoc2 doc = assy as IModelDoc2 ?? _ctxModel;
            if (assy == null || doc == null)
                throw new InvalidOperationException("MateEntities requires an active assembly.");
            if (entA == null || entB == null)
                throw new InvalidOperationException("MateEntities requires non-null entA and entB.");

            ISelectionMgr selMgr = doc.SelectionManager as ISelectionMgr;
            SelectData sd = selMgr != null ? (SelectData)selMgr.CreateSelectData() : null;
            if (sd != null) sd.Mark = 1;

            doc.ClearSelection2(true);
            if (!entA.Select4(false, sd) || !entB.Select4(true, sd))
            {
                doc.ClearSelection2(true);
                throw new InvalidOperationException("MateEntities failed to select one or both entities.");
            }

            double distM = distMm * 0.001;
            double angRad = angleDeg * Math.PI / 180.0;
            int errCode;
            IMate2 mate = assy.AddMate5(
                mateType, align, flip,
                distM, distM, distM,
                1.0, 1.0,
                angRad, angRad, angRad,
                false, lockRotation, 0, out errCode);
            doc.ClearSelection2(true);

            if (mate == null || errCode != (int)swAddMateError_e.swAddMateError_NoError)
            {
                throw new InvalidOperationException(string.Format(
                    "MateEntities AddMate5 failed (error_code={0}, mate_type={1}).", errCode, mateType));
            }
            return mate;
        }

        /// <summary>
        /// Safely draws a closed 2D straight slot using 2 lines and 2 3-point arcs (or a circle when
        /// center-to-center distance collapses to zero). Avoids ISketchManager.CreateSketchSlot, which
        /// hard-crashes SOLIDWORKS 2026 (0x800706BE) whenever center-to-center length is less than slot width.
        /// </summary>
        public static int CreateSlot2D(
            ISketchManager sm,
            double x1,
            double y1,
            double x2,
            double y2,
            double widthM,
            bool fullLength = false,
            bool construction = false)
        {
            if (sm == null)
                throw new ArgumentNullException("sm");
            if (widthM <= 1e-7)
                throw new ArgumentOutOfRangeException("widthM", "Slot width must be positive (in meters).");

            double r = 0.5 * widthM;
            double dx = x2 - x1;
            double dy = y2 - y1;
            double rawLen = Math.Sqrt(dx * dx + dy * dy);

            double c1x, c1y, c2x, c2y, centerLen;
            if (fullLength)
            {
                if (rawLen <= widthM + 1e-7)
                {
                    c1x = c2x = 0.5 * (x1 + x2);
                    c1y = c2y = 0.5 * (y1 + y2);
                    centerLen = 0.0;
                }
                else
                {
                    double uxF = dx / rawLen;
                    double uyF = dy / rawLen;
                    c1x = x1 + uxF * r;
                    c1y = y1 + uyF * r;
                    c2x = x2 - uxF * r;
                    c2y = y2 - uyF * r;
                    centerLen = rawLen - widthM;
                }
            }
            else
            {
                c1x = x1;
                c1y = y1;
                c2x = x2;
                c2y = y2;
                centerLen = rawLen;
            }

            bool prevDb = false;
            try { prevDb = sm.AddToDB; } catch { }
            if (!prevDb)
            {
                try { sm.AddToDB = true; } catch { }
            }

            try
            {
                if (centerLen <= 1e-7)
                {
                    ISketchSegment circ = sm.CreateCircleByRadius(0.5 * (c1x + c2x), 0.5 * (c1y + c2y), 0.0, r);
                    if (circ != null && construction) circ.ConstructionGeometry = true;
                    return circ != null ? 1 : 0;
                }

                double ux = (c2x - c1x) / centerLen;
                double uy = (c2y - c1y) / centerLen;
                double nx = -uy;
                double ny = ux;

                double p1MinusX = c1x - r * nx;
                double p1MinusY = c1y - r * ny;
                double p2MinusX = c2x - r * nx;
                double p2MinusY = c2y - r * ny;
                double p2PlusX = c2x + r * nx;
                double p2PlusY = c2y + r * ny;
                double p1PlusX = c1x + r * nx;
                double p1PlusY = c1y + r * ny;

                double m2X = c2x + r * ux;
                double m2Y = c2y + r * uy;
                double m1X = c1x - r * ux;
                double m1Y = c1y - r * uy;

                ISketchSegment[] segs = new ISketchSegment[4];
                segs[0] = sm.CreateLine(p1MinusX, p1MinusY, 0.0, p2MinusX, p2MinusY, 0.0);
                segs[1] = sm.Create3PointArc(p2MinusX, p2MinusY, 0.0, p2PlusX, p2PlusY, 0.0, m2X, m2Y, 0.0);
                segs[2] = sm.CreateLine(p2PlusX, p2PlusY, 0.0, p1PlusX, p1PlusY, 0.0);
                segs[3] = sm.Create3PointArc(p1PlusX, p1PlusY, 0.0, p1MinusX, p1MinusY, 0.0, m1X, m1Y, 0.0);

                int count = 0;
                foreach (ISketchSegment seg in segs)
                {
                    if (seg != null)
                    {
                        if (construction) seg.ConstructionGeometry = true;
                        count++;
                    }
                }
                return count;
            }
            finally
            {
                if (!prevDb)
                {
                    try { sm.AddToDB = false; } catch { }
                }
            }
        }

        /// <summary>Converts a swConstrainedStatus_e integer code into a readable status label.</summary>
        public static string GetConstrainedStatusLabel(int status)
        {
            switch (status)
            {
                case (int)swConstrainedStatus_e.swFullyConstrained:
                    return "FullyConstrained";
                case (int)swConstrainedStatus_e.swUnderConstrained:
                    return "UnderConstrained";
                case (int)swConstrainedStatus_e.swOverConstrained:
                    return "OverConstrained";
                case (int)swConstrainedStatus_e.swNoSolution:
                    return "NoSolution";
                case (int)swConstrainedStatus_e.swInvalidSolution:
                    return "InvalidSolution";
                case (int)swConstrainedStatus_e.swAutosolveOff:
                    return "AutosolveOff";
                default:
                    return "Unknown";
            }
        }

        /// <summary>
        /// Automatically runs SOLIDWORKS FullyDefineSketch on the active 2D sketch (anchored to Origin),
        /// disabling AddToDB while solving and optionally applying sgFIXED as a last resort for
        /// non-analytic entities (splines/text) so no unintended (-) under-defined flags remain.
        /// </summary>
        public static int FullyDefineActiveSketch(
            IModelDoc2 doc = null,
            bool useRelations = true,
            bool useDimensions = true,
            bool fixRemainingSplines = true)
        {
            doc = doc ?? _ctxModel;
            if (doc == null) return -1;

            ISketchManager sm = doc.SketchManager;
            ISketch activeSketch = sm != null ? sm.ActiveSketch : null;
            if (activeSketch == null) return -1;

            bool prevDb = false;
            try { prevDb = sm.AddToDB; } catch { }

            try
            {
                if (prevDb)
                {
                    try { sm.AddToDB = false; } catch { }
                }

                int status = activeSketch.GetConstrainedStatus();
                if (status != (int)swConstrainedStatus_e.swFullyConstrained)
                {
                    object datum = null;
                    try
                    {
                        doc.ClearSelection2(true);
                        if (SwConnectionManager.TrySelectOriginPoint(doc, false, 6))
                        {
                            ISelectionMgr selMgr = doc.SelectionManager as ISelectionMgr;
                            if (selMgr != null && selMgr.GetSelectedObjectCount2(-1) > 0)
                                datum = selMgr.GetSelectedObject6(1, -1);
                        }
                        doc.ClearSelection2(true);
                    }
                    catch { datum = null; }

                    int allRelMask =
                        (int)swSketchFullyDefineRelationType_e.swSketchFullyDefineRelationType_Equal |
                        (int)swSketchFullyDefineRelationType_e.swSketchFullyDefineRelationType_Horizontal |
                        (int)swSketchFullyDefineRelationType_e.swSketchFullyDefineRelationType_Vertical |
                        (int)swSketchFullyDefineRelationType_e.swSketchFullyDefineRelationType_Tangent |
                        (int)swSketchFullyDefineRelationType_e.swSketchFullyDefineRelationType_Perpendicular |
                        (int)swSketchFullyDefineRelationType_e.swSketchFullyDefineRelationType_Colinear |
                        (int)swSketchFullyDefineRelationType_e.swSketchFullyDefineRelationType_Concentric |
                        (int)swSketchFullyDefineRelationType_e.swSketchFullyDefineRelationType_Parallel |
                        (int)swSketchFullyDefineRelationType_e.swSketchFullyDefineRelationType_Midpoint |
                        (int)swSketchFullyDefineRelationType_e.swSketchFullyDefineRelationType_Coincident;

                    try
                    {
                        sm.FullyDefineSketch(
                            true,
                            useRelations,
                            useRelations ? allRelMask : 0,
                            useDimensions,
                            (int)swAutodimScheme_e.swAutodimSchemeBaseline,
                            datum,
                            (int)swAutodimScheme_e.swAutodimSchemeBaseline,
                            datum,
                            (int)swAutodimHorizontalPlacement_e.swAutodimHorizontalPlacementAbove,
                            (int)swAutodimVerticalPlacement_e.swAutodimVerticalPlacementRight);
                    }
                    catch { }

                    doc.ClearSelection2(true);
                    status = activeSketch.GetConstrainedStatus();

                    if (status != (int)swConstrainedStatus_e.swFullyConstrained && datum != null)
                    {
                        try
                        {
                            sm.FullyDefineSketch(
                                true,
                                useRelations,
                                useRelations ? allRelMask : 0,
                                useDimensions,
                                (int)swAutodimScheme_e.swAutodimSchemeBaseline,
                                null,
                                (int)swAutodimScheme_e.swAutodimSchemeBaseline,
                                null,
                                (int)swAutodimHorizontalPlacement_e.swAutodimHorizontalPlacementAbove,
                                (int)swAutodimVerticalPlacement_e.swAutodimVerticalPlacementRight);
                        }
                        catch { }

                        doc.ClearSelection2(true);
                        status = activeSketch.GetConstrainedStatus();
                    }

                    if (status == (int)swConstrainedStatus_e.swUnderConstrained && fixRemainingSplines)
                    {
                        try
                        {
                            List<SketchRelation> preExistingFixed = SnapshotFixedRelations(activeSketch);
                            int relCount = GetTotalSketchRelationsCount(activeSketch);
                            bool hasDims = HasAnyDisplayDimension(doc, activeSketch);
                            object[] segs = activeSketch.GetSketchSegments() as object[];
                            object[] pts = activeSketch.GetSketchPoints2() as object[];

                            if (relCount == 0 && !hasDims && segs != null && segs.Length > 0)
                            {
                                doc.ClearSelection2(true);
                                int selCount = 0;
                                foreach (object sObj in segs)
                                {
                                    if (sObj is ISketchSegment seg && seg.Select4(selCount > 0, null))
                                        selCount++;
                                }
                                if (selCount > 0)
                                {
                                    doc.SketchAddConstraints("sgFIXED");
                                    doc.ClearSelection2(true);
                                    status = activeSketch.GetConstrainedStatus();
                                }
                            }

                            if (status == (int)swConstrainedStatus_e.swOverConstrained)
                            {
                                DeleteFixedRelationsOnLastAttempt(activeSketch, null, preExistingFixed);
                                status = activeSketch.GetConstrainedStatus();
                            }

                            if (status == (int)swConstrainedStatus_e.swUnderConstrained && pts != null && pts.Length > 0)
                            {
                                List<ISketchPoint> orderedPts = OrderSketchPointsExtremalFirst(pts);
                                foreach (ISketchPoint pt in orderedPts)
                                {
                                    if (status == (int)swConstrainedStatus_e.swFullyConstrained)
                                        break;
                                    doc.ClearSelection2(true);
                                    if (!pt.Select4(false, null))
                                        continue;
                                    doc.SketchAddConstraints("sgFIXED");
                                    doc.ClearSelection2(true);
                                    status = activeSketch.GetConstrainedStatus();
                                    if (status == (int)swConstrainedStatus_e.swOverConstrained)
                                    {
                                        DeleteFixedRelationsOnLastAttempt(activeSketch, pt, preExistingFixed);
                                        status = activeSketch.GetConstrainedStatus();
                                    }
                                }
                            }

                            if (status == (int)swConstrainedStatus_e.swUnderConstrained && segs != null && segs.Length > 0)
                            {
                                foreach (object sObj in segs)
                                {
                                    if (status == (int)swConstrainedStatus_e.swFullyConstrained)
                                        break;
                                    if (!(sObj is ISketchSegment seg))
                                        continue;
                                    doc.ClearSelection2(true);
                                    if (!seg.Select4(false, null))
                                        continue;
                                    doc.SketchAddConstraints("sgFIXED");
                                    doc.ClearSelection2(true);
                                    status = activeSketch.GetConstrainedStatus();
                                    if (status == (int)swConstrainedStatus_e.swOverConstrained)
                                    {
                                        foreach (object endPt in GetSketchSegmentPoints(seg))
                                            DeleteFixedRelationsOnLastAttempt(activeSketch, endPt, preExistingFixed);
                                        status = activeSketch.GetConstrainedStatus();
                                    }
                                    if (status == (int)swConstrainedStatus_e.swOverConstrained)
                                    {
                                        DeleteFixedRelationsOnLastAttempt(activeSketch, seg, preExistingFixed);
                                        status = activeSketch.GetConstrainedStatus();
                                    }
                                }
                            }

                            if (status == (int)swConstrainedStatus_e.swUnderConstrained && !hasDims && segs != null && segs.Length > 0)
                            {
                                DeleteNonExternalAutoRelations(activeSketch);
                                doc.ClearSelection2(true);
                                int selCount = 0;
                                foreach (object sObj in segs)
                                {
                                    if (sObj is ISketchSegment seg && seg.Select4(selCount > 0, null))
                                        selCount++;
                                }
                                if (selCount > 0)
                                {
                                    doc.SketchAddConstraints("sgFIXED");
                                    doc.ClearSelection2(true);
                                    status = activeSketch.GetConstrainedStatus();
                                }
                            }
                        }
                        catch { }
                    }
                }

                return status;
            }
            finally
            {
                if (prevDb)
                {
                    try { sm.AddToDB = true; } catch { }
                }
            }
        }

        private static bool SameComObject(object a, object b)
        {
            if (a == null || b == null) return false;
            if (ReferenceEquals(a, b) || a.Equals(b)) return true;
            IntPtr pa = IntPtr.Zero;
            IntPtr pb = IntPtr.Zero;
            try
            {
                pa = Marshal.GetIUnknownForObject(a);
                pb = Marshal.GetIUnknownForObject(b);
                return pa == pb;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (pa != IntPtr.Zero) Marshal.Release(pa);
                if (pb != IntPtr.Zero) Marshal.Release(pb);
            }
        }

        private static bool ContainsComObject(object[] items, object target)
        {
            if (items == null || target == null) return false;
            foreach (object o in items)
            {
                if (SameComObject(o, target))
                    return true;
            }
            return false;
        }

        private static bool ContainsComObject(List<SketchRelation> items, object target)
        {
            if (items == null || target == null) return false;
            foreach (SketchRelation o in items)
            {
                if (SameComObject(o, target))
                    return true;
            }
            return false;
        }

        private static int GetTotalSketchRelationsCount(ISketch sketch)
        {
            if (sketch == null) return 0;
            try
            {
                SketchRelationManager relMgr = sketch.RelationManager;
                return relMgr != null ? relMgr.GetRelationsCount((int)swSketchRelationFilterType_e.swAll) : 0;
            }
            catch
            {
                return 0;
            }
        }

        private static bool HasAnyDisplayDimension(IModelDoc2 doc, ISketch sketch)
        {
            try
            {
                IFeature skFeat = sketch as IFeature;
                if (skFeat != null && skFeat.GetFirstDisplayDimension() != null)
                    return true;
            }
            catch { }
            return false;
        }

        private static List<SketchRelation> SnapshotFixedRelations(ISketch sketch)
        {
            List<SketchRelation> fixedRels = new List<SketchRelation>();
            if (sketch == null) return fixedRels;
            try
            {
                SketchRelationManager relMgr = sketch.RelationManager;
                object[] allRels = relMgr != null ? relMgr.GetRelations((int)swSketchRelationFilterType_e.swAll) as object[] : null;
                if (allRels == null) return fixedRels;
                foreach (object rObj in allRels)
                {
                    if (rObj is SketchRelation rel &&
                        rel.GetRelationType() == (int)swConstraintType_e.swConstraintType_FIXED)
                    {
                        fixedRels.Add(rel);
                    }
                }
            }
            catch { }
            return fixedRels;
        }

        private static void DeleteFixedRelationsOnLastAttempt(
            ISketch sketch,
            object targetEntity,
            List<SketchRelation> preExistingFixed)
        {
            if (sketch == null) return;
            try
            {
                SketchRelationManager relMgr = sketch.RelationManager;
                object[] allRels = relMgr != null ? relMgr.GetRelations((int)swSketchRelationFilterType_e.swAll) as object[] : null;
                if (allRels == null) return;

                bool deletedSpecific = false;
                for (int i = allRels.Length - 1; i >= 0; i--)
                {
                    if (!(allRels[i] is SketchRelation rel)) continue;
                    if (rel.GetRelationType() != (int)swConstraintType_e.swConstraintType_FIXED) continue;
                    if (ContainsComObject(preExistingFixed, rel)) continue;

                    if (targetEntity == null)
                    {
                        try
                        {
                            relMgr.DeleteRelation(rel);
                            deletedSpecific = true;
                        }
                        catch { }
                    }
                    else
                    {
                        object[] ents = rel.GetEntities() as object[];
                        if (ContainsComObject(ents, targetEntity))
                        {
                            try
                            {
                                relMgr.DeleteRelation(rel);
                                deletedSpecific = true;
                            }
                            catch { }
                        }
                    }
                }

                if (!deletedSpecific && targetEntity != null)
                {
                    for (int i = allRels.Length - 1; i >= 0; i--)
                    {
                        if (!(allRels[i] is SketchRelation rel)) continue;
                        if (rel.GetRelationType() != (int)swConstraintType_e.swConstraintType_FIXED) continue;
                        if (ContainsComObject(preExistingFixed, rel)) continue;
                        try { relMgr.DeleteRelation(rel); } catch { }
                        break;
                    }
                }
            }
            catch { }
        }

        private static void DeleteNonExternalAutoRelations(ISketch sketch)
        {
            if (sketch == null) return;
            try
            {
                SketchRelationManager relMgr = sketch.RelationManager;
                if (relMgr == null) return;
                object[] extRels = relMgr.GetRelations((int)swSketchRelationFilterType_e.swExternal) as object[];
                object[] allRels = relMgr.GetRelations((int)swSketchRelationFilterType_e.swAll) as object[];
                if (allRels == null) return;

                foreach (object rObj in allRels)
                {
                    if (!(rObj is SketchRelation rel)) continue;
                    if (ContainsComObject(extRels, rel)) continue;
                    int rType = rel.GetRelationType();
                    if (rType == (int)swConstraintType_e.swConstraintType_HORIZONTAL ||
                        rType == (int)swConstraintType_e.swConstraintType_VERTICAL ||
                        rType == (int)swConstraintType_e.swConstraintType_SAMELENGTH ||
                        rType == (int)swConstraintType_e.swConstraintType_FIXED)
                    {
                        try { relMgr.DeleteRelation(rel); } catch { }
                    }
                }
            }
            catch { }
        }

        private static List<ISketchPoint> OrderSketchPointsExtremalFirst(object[] pts)
        {
            List<ISketchPoint> list = new List<ISketchPoint>();
            if (pts == null) return list;
            foreach (object pObj in pts)
            {
                if (pObj is ISketchPoint pt)
                    list.Add(pt);
            }
            if (list.Count <= 2) return list;

            int minIdx = 0, maxIdx = 0;
            double minSum = double.MaxValue, maxSum = double.MinValue;
            for (int i = 0; i < list.Count; i++)
            {
                double s = list[i].X + list[i].Y;
                if (s < minSum) { minSum = s; minIdx = i; }
                if (s > maxSum) { maxSum = s; maxIdx = i; }
            }

            List<ISketchPoint> ordered = new List<ISketchPoint>(list.Count);
            ordered.Add(list[minIdx]);
            if (maxIdx != minIdx)
                ordered.Add(list[maxIdx]);
            for (int i = 0; i < list.Count; i++)
            {
                if (i != minIdx && i != maxIdx)
                    ordered.Add(list[i]);
            }
            return ordered;
        }

        private static List<object> GetSketchSegmentPoints(ISketchSegment seg)
        {
            List<object> pts = new List<object>();
            if (seg is ISketchLine line)
            {
                object sp = line.GetStartPoint2();
                object ep = line.GetEndPoint2();
                if (sp != null) pts.Add(sp);
                if (ep != null) pts.Add(ep);
            }
            else if (seg is ISketchArc arc)
            {
                object cp = arc.GetCenterPoint2();
                object sp = arc.GetStartPoint2();
                object ep = arc.GetEndPoint2();
                if (cp != null) pts.Add(cp);
                if (sp != null) pts.Add(sp);
                if (ep != null) pts.Add(ep);
            }
            return pts;
        }

        /// <summary>Selects a sketch segment, sketch point, or named entity in the active sketch.</summary>
        public static bool SelectSketchObject(IModelDoc2 doc, object entity, bool append = false, int mark = 0)
        {
            if (doc == null || entity == null) return false;

            ISelectionMgr selMgr = doc.SelectionManager as ISelectionMgr;
            SelectData sd = selMgr != null ? (SelectData)selMgr.CreateSelectData() : null;
            if (sd != null) sd.Mark = mark;

            if (entity is ISketchSegment seg)
                return seg.Select4(append, sd);
            if (entity is ISketchPoint pt)
                return pt.Select4(append, sd);
            if (entity is IEntity ent)
                return ent.Select4(append, sd);
            if (entity is IFeature feat)
                return feat.Select2(append, mark);

            if (entity is string tok)
            {
                string clean = tok.Trim();
                if (string.Equals(clean, "Origin", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(clean, "Point1@Origin", StringComparison.OrdinalIgnoreCase))
                {
                    if (SwConnectionManager.TrySelectOriginPoint(doc, append, mark))
                        return true;
                }
                if (doc is IAssemblyDoc assy)
                {
                    if (AssemblyGeometryHelper.TrySelectAssemblyTarget(doc, assy, clean, append, mark))
                        return true;
                }
                if (SwConnectionManager.TrySelectByToken(doc, clean, append, mark))
                    return true;

                string[] extraTypes = { "SKETCHPOINT", "SKETCHSEGMENT", "EXTSKETCHPOINT", "EXTSKETCHSEGMENT", "PLANE", "AXIS", "FACE", "EDGE", "" };
                foreach (string t in extraTypes)
                {
                    if (doc.Extension.SelectByID2(clean, t, 0, 0, 0, append, mark, null, 0))
                        return true;
                }
            }

            return false;
        }

        /// <summary>Normalizes a sketch relation alias (e.g. horizontal, coincident, tangent) to its SOLIDWORKS sg* name.</summary>
        public static string NormalizeSketchRelationName(string relation)
        {
            if (string.IsNullOrWhiteSpace(relation)) return string.Empty;
            string r = relation.Trim();
            if (r.StartsWith("sg", StringComparison.OrdinalIgnoreCase))
                return r;

            switch (r.ToLowerInvariant().Replace("-", "_").Replace(" ", "_"))
            {
                case "coincident": return "sgCOINCIDENT";
                case "concentric": return "sgCONCENTRIC";
                case "coradial": return "sgCORADIAL";
                case "colinear":
                case "collinear": return "sgCOLINEAR";
                case "parallel": return "sgPARALLEL";
                case "perpendicular": return "sgPERPENDICULAR";
                case "tangent": return "sgTANGENT";
                case "equal":
                case "same_length":
                case "equal_length":
                case "equal_radius": return "sgSAMELENGTH";
                case "symmetric":
                case "symmetry": return "sgSYMMETRIC";
                case "midpoint":
                case "at_middle": return "sgATMIDDLE";
                case "horizontal":
                case "horiz": return "sgHORIZ2D";
                case "vertical":
                case "vert": return "sgVERT2D";
                case "fix":
                case "fixed": return "sgFIXED";
                default: return r;
            }
        }

        /// <summary>Adds a sketch dimension (value in meters or radians; optional equation expression) and returns its Dim@Sketch ref.</summary>
        public static string AddSketchDimension(
            IModelDoc2 doc,
            object entityA,
            object entityB = null,
            string dimType = "linear",
            double? valueMetersOrRad = null,
            string name = null,
            string expression = null,
            double textX = 0.015,
            double textY = 0.015)
        {
            doc = doc ?? _ctxModel;
            if (doc == null || entityA == null) return null;

            ISketchManager sm = doc.SketchManager;
            ISketch activeSketch = sm != null ? sm.ActiveSketch : null;
            bool prevDb = false;
            try { if (sm != null) prevDb = sm.AddToDB; } catch { }

            try
            {
                if (sm != null && prevDb)
                {
                    try { sm.AddToDB = false; } catch { }
                }

                doc.ClearSelection2(true);
                if (!SelectSketchObject(doc, entityA, false, 0))
                {
                    doc.ClearSelection2(true);
                    return null;
                }
                if (entityB != null && !SelectSketchObject(doc, entityB, true, 0))
                {
                    doc.ClearSelection2(true);
                    return null;
                }

                string kind = (dimType ?? "linear").Trim().ToLowerInvariant();
                SuppressDimensionInputPopup();
                object rawDisp = null;
                using (new Timer(_ =>
                {
                    if (!SwComExecutionGate.IsOfflineTestMode())
                        ThreeDExperienceEdgeLauncher.DismissActiveSolidWorksModalDialogs();
                }, null, 450, 450))
                {
                    if (kind == "horizontal" || kind == "horiz")
                        rawDisp = doc.AddHorizontalDimension2(textX, textY, 0.0);
                    else if (kind == "vertical" || kind == "vert")
                        rawDisp = doc.AddVerticalDimension2(textX, textY, 0.0);
                    else if (kind == "diameter" || kind == "dia")
                        rawDisp = doc.AddDiameterDimension2(textX, textY, 0.0);
                    else if (kind == "radius" || kind == "rad")
                        rawDisp = doc.AddRadialDimension2(textX, textY, 0.0);
                    else
                        rawDisp = doc.AddDimension2(textX, textY, 0.0);

                    if (rawDisp == null && kind != "linear")
                        rawDisp = doc.AddDimension2(textX, textY, 0.0);
                }

                IDisplayDimension dispDim = rawDisp as IDisplayDimension;
                if (dispDim == null)
                {
                    doc.ClearSelection2(true);
                    return null;
                }

                IDimension dim = dispDim.GetDimension2(0) as IDimension;
                if (dim == null)
                {
                    doc.ClearSelection2(true);
                    return null;
                }

                if (valueMetersOrRad.HasValue && string.IsNullOrWhiteSpace(expression))
                {
                    try
                    {
                        dim.SetSystemValue3(
                            valueMetersOrRad.Value,
                            (int)swSetValueInConfiguration_e.swSetValue_InThisConfiguration,
                            null);
                    }
                    catch { }
                }

                IFeature skFeat = activeSketch as IFeature;
                string skName = skFeat != null ? skFeat.Name : "Sketch1";

                if (!string.IsNullOrWhiteSpace(name))
                {
                    try { dim.Name = name.Trim(); } catch { }
                }

                string fullRef = dim.Name + "@" + skName;
                if (!string.IsNullOrWhiteSpace(expression))
                {
                    string rhs = expression.Trim();
                    if (rhs.StartsWith("=", StringComparison.Ordinal))
                        rhs = rhs.Substring(1).Trim();
                    if (!string.IsNullOrEmpty(rhs))
                        UpsertDimensionEquation(doc, fullRef, rhs);
                }

                doc.ClearSelection2(true);
                return fullRef;
            }
            finally
            {
                if (sm != null && prevDb)
                {
                    try { sm.AddToDB = true; } catch { }
                }
            }
        }

        /// <summary>Creates or updates a SOLIDWORKS dimension equation ("Dim@Sketch" = expr) and evaluates equations.</summary>
        public static bool UpsertDimensionEquation(IModelDoc2 doc, string lhsDimRef, string rhsExpression)
        {
            doc = doc ?? _ctxModel;
            if (doc == null || string.IsNullOrWhiteSpace(lhsDimRef) || string.IsNullOrWhiteSpace(rhsExpression))
                return false;

            IEquationMgr eqMgr = doc.GetEquationMgr() as IEquationMgr;
            if (eqMgr == null) return false;

            string lhsNorm = lhsDimRef.Trim();
            string rhsNorm = rhsExpression.Trim();
            if (rhsNorm.StartsWith("=", StringComparison.Ordinal))
                rhsNorm = rhsNorm.Substring(1).Trim();

            string eqLine = "\"" + lhsNorm + "\" = " + rhsNorm;
            string prefix = "\"" + lhsNorm + "\"";

            int count = eqMgr.GetCount();
            for (int i = 0; i < count; i++)
            {
                string existing = null;
                try { existing = eqMgr.get_Equation(i); } catch { }
                if (!string.IsNullOrWhiteSpace(existing) &&
                    existing.TrimStart().StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    eqMgr.set_Equation(i, eqLine);
                    try { eqMgr.EvaluateAll(); } catch { }
                    return true;
                }
            }

            int added = eqMgr.Add3(-1, eqLine, true, (int)swInConfigurationOpts_e.swAllConfiguration, null);
            if (added < 0)
                added = eqMgr.Add2(-1, eqLine, true);
            try { eqMgr.EvaluateAll(); } catch { }
            return added >= 0;
        }

        /// <summary>
        /// Opens Sub-Sketch 1 (the Hole Wizard location point sketch) of an existing Hole Wizard feature,
        /// invokes optional configuration callback on its user ISketchPoints, auto-constrains remaining DOFs,
        /// closes the sketch, and rebuilds.
        /// </summary>
        public static int EditHoleWizardLocations(
            IModelDoc2 doc,
            IFeature holeWizardFeat,
            Action<ISketch, IList<ISketchPoint>> configurePoints = null,
            bool autoFullyDefine = true)
        {
            doc = doc ?? _ctxModel;
            if (doc == null || holeWizardFeat == null) return -1;

            IFeature posSketchFeat = null;
            IFeature sub = holeWizardFeat.GetFirstSubFeature() as IFeature;
            while (sub != null)
            {
                if (string.Equals(sub.GetTypeName2(), "ProfileFeature", StringComparison.OrdinalIgnoreCase))
                {
                    posSketchFeat = sub;
                    break;
                }
                sub = sub.GetNextSubFeature() as IFeature;
            }
            if (posSketchFeat == null) return -1;

            doc.ClearSelection2(true);
            if (!posSketchFeat.Select2(false, 0))
                return -1;
            ISldWorks app = _ctxApp ?? ResolveActiveApp();
            SwConnectionManager.MaskNonMdiControlBarsVisible(app);
            doc.EditSketch();
            SwConnectionManager.MaskNonMdiControlBarsVisible(app);

            ISketchManager sm = doc.SketchManager;
            ISketch activeSketch = sm != null ? sm.ActiveSketch : null;
            if (activeSketch == null) return -1;

            bool prevDb = false;
            try { prevDb = sm.AddToDB; } catch { }
            try
            {
                try { sm.AddToDB = true; } catch { }

                List<ISketchPoint> pts = new List<ISketchPoint>();
                object[] rawPts = activeSketch.GetSketchPoints2() as object[];
                if (rawPts != null)
                {
                    foreach (object pObj in rawPts)
                    {
                        if (pObj is ISketchPoint sp)
                            pts.Add(sp);
                    }
                }

                if (configurePoints != null)
                    configurePoints(activeSketch, pts);

                int status = activeSketch.GetConstrainedStatus();
                if (autoFullyDefine && status != (int)swConstrainedStatus_e.swFullyConstrained)
                    status = FullyDefineActiveSketch(doc);

                sm.InsertSketchSafe(true);
                doc.EditRebuild3();
                return status;
            }
            finally
            {
                try
                {
                    if (sm.AddToDB != prevDb)
                        sm.AddToDB = prevDb;
                }
                catch { }
            }
        }

        /// <summary>Enters in-context Edit Part mode for a component in an assembly.</summary>
        public static bool BeginEditPartInAssembly(
            IAssemblyDoc assy,
            string componentName,
            string planeOrFaceToken = null,
            string sketchName = null)
        {
            assy = assy ?? (_ctxModel as IAssemblyDoc);
            IModelDoc2 assyDoc = assy as IModelDoc2;
            if (assy == null || assyDoc == null || string.IsNullOrWhiteSpace(componentName))
                return false;

            IComponent2 comp = AssemblyGeometryHelper.ResolveComponentByPath(assy, componentName);
            if (comp == null) return false;

            assyDoc.ClearSelection2(true);
            if (!comp.Select4(false, null, false))
                return false;

            int info = -1;
            int status = assy.EditPart2(true, false, ref info);
            assyDoc.ClearSelection2(true);

            bool edited = status == (int)swEditPartCommandStatus_e.swEditPartSuccessful;
            if (!edited) return false;

            if (!string.IsNullOrWhiteSpace(sketchName))
            {
                IFeature skFeat = FindComponentFeatureRecursive(comp, sketchName.Trim());
                if (skFeat == null)
                    skFeat = FindDocFeatureRecursive(assyDoc, sketchName.Trim());
                if (skFeat != null && skFeat.Select2(false, 0))
                {
                    ISldWorks app = _ctxApp ?? ResolveActiveApp();
                    SwConnectionManager.MaskNonMdiControlBarsVisible(app);
                    assyDoc.EditSketch();
                    SwConnectionManager.MaskNonMdiControlBarsVisible(app);
                    try { assyDoc.SketchManager.AddToDB = true; } catch { }
                    return assyDoc.SketchManager.ActiveSketch != null;
                }
                return false;
            }

            if (!string.IsNullOrWhiteSpace(planeOrFaceToken))
            {
                string tok = planeOrFaceToken.Trim();
                bool selected = false;
                if (tok.StartsWith("face:", StringComparison.OrdinalIgnoreCase) && comp.GetModelDoc2() is IModelDoc2 compDoc)
                {
                    IFace2 f = SwConnectionManager.FindFaceByToken(compDoc, tok);
                    if (f != null && comp.GetCorrespondingEntity(f) is IEntity fEnt)
                        selected = fEnt.Select4(false, null);
                }
                if (!selected)
                {
                    IFeature compPlane = comp.FeatureByName(tok);
                    if (compPlane != null)
                        selected = compPlane.Select2(false, 0);
                }
                if (!selected)
                    selected = SwConnectionManager.TrySelectByToken(assyDoc, tok, false, 0);

                if (selected)
                {
                    assyDoc.SketchManager.InsertSketchSafe(true);
                    return assyDoc.SketchManager.ActiveSketch != null;
                }
            }

            return true;
        }

        /// <summary>Adds an in-context sketch relation between a sketch entity and an external assembly entity.</summary>
        public static bool AddInContextRelation(
            IModelDoc2 assyDoc,
            object localSketchEntityOrPoint,
            object externalEntityOrSpec,
            string relation = "sgCONCENTRIC",
            bool replaceConflictingDimensions = false)
        {
            assyDoc = assyDoc ?? _ctxModel;
            if (assyDoc == null || localSketchEntityOrPoint == null || externalEntityOrSpec == null)
                return false;

            ISketchManager sm = assyDoc.SketchManager;
            ISketch activeSketch = sm != null ? sm.ActiveSketch : null;
            if (activeSketch == null) return false;

            string relConst = NormalizeSketchRelationName(relation);
            if (string.IsNullOrEmpty(relConst)) relConst = "sgCONCENTRIC";

            bool prevDb = false;
            try { prevDb = sm.AddToDB; } catch { }
            try
            {
                if (prevDb)
                {
                    try { sm.AddToDB = false; } catch { }
                }

                if (replaceConflictingDimensions)
                {
                    DeleteLocalSketchDimensionsOnActiveSketch(assyDoc, activeSketch);
                }

                assyDoc.ClearSelection2(true);
                if (!SelectSketchObject(assyDoc, localSketchEntityOrPoint, false, 0))
                {
                    assyDoc.ClearSelection2(true);
                    return false;
                }
                if (!SelectSketchObject(assyDoc, externalEntityOrSpec, true, 0))
                {
                    assyDoc.ClearSelection2(true);
                    return false;
                }

                assyDoc.SketchAddConstraints(relConst);
                assyDoc.ClearSelection2(true);

                int st = activeSketch.GetConstrainedStatus();
                if (replaceConflictingDimensions && st == (int)swConstrainedStatus_e.swOverConstrained)
                {
                    DeleteLocalSketchDimensionsOnActiveSketch(assyDoc, activeSketch);
                }

                return true;
            }
            finally
            {
                if (prevDb)
                {
                    try { sm.AddToDB = true; } catch { }
                }
            }
        }

        /// <summary>Projects external assembly edges/entities into the active in-context sketch via SketchUseEdge2.</summary>
        public static bool ConvertEntitiesInContext(
            IModelDoc2 assyDoc,
            IList<object> externalEntities,
            double offsetMm = 0.0,
            bool flipOffset = false,
            bool capEnds = false,
            bool construction = false)
        {
            assyDoc = assyDoc ?? _ctxModel;
            if (assyDoc == null || externalEntities == null || externalEntities.Count == 0)
                return false;

            ISketchManager sm = assyDoc.SketchManager;
            if (sm == null || sm.ActiveSketch == null) return false;

            bool prevDb = false;
            try { prevDb = sm.AddToDB; } catch { }
            try
            {
                if (prevDb)
                {
                    try { sm.AddToDB = false; } catch { }
                }

                assyDoc.ClearSelection2(true);
                int selCount = 0;
                foreach (object item in externalEntities)
                {
                    if (SelectSketchObject(assyDoc, item, selCount > 0, 0))
                        selCount++;
                }
                if (selCount == 0) return false;

                bool ok;
                if (Math.Abs(offsetMm) > 1e-6)
                {
                    double offM = (flipOffset ? -offsetMm : offsetMm) * 0.001;
                    ok = sm.SketchOffset(offM, false, false, capEnds, construction, true);
                }
                else
                {
                    ISketch activeSk = sm.ActiveSketch;
                    int preSegs = 0;
                    if (construction && activeSk != null)
                    {
                        object[] beforeArr = activeSk.GetSketchSegments() as object[];
                        preSegs = beforeArr != null ? beforeArr.Length : 0;
                    }
                    ok = sm.SketchUseEdge3(false, false);
                    if (ok && construction && activeSk != null)
                    {
                        object[] afterArr = activeSk.GetSketchSegments() as object[];
                        if (afterArr != null)
                        {
                            for (int i = preSegs; i < afterArr.Length; i++)
                            {
                                if (afterArr[i] is ISketchSegment seg)
                                    seg.ConstructionGeometry = true;
                            }
                        }
                    }
                }

                assyDoc.ClearSelection2(true);
                return ok;
            }
            finally
            {
                if (prevDb)
                {
                    try { sm.AddToDB = true; } catch { }
                }
            }
        }

        /// <summary>Exits in-context Edit Part mode in an assembly, optionally fully defining the active sketch first.</summary>
        public static void EndEditPartInAssembly(IAssemblyDoc assy = null, bool autoFullyDefine = true)
        {
            IModelDoc2 assyDoc = (assy as IModelDoc2) ?? _ctxModel;
            assy = assy ?? (assyDoc as IAssemblyDoc);

            try
            {
                if (assyDoc != null && assyDoc.SketchManager != null && assyDoc.SketchManager.ActiveSketch != null)
                {
                    if (autoFullyDefine)
                        FullyDefineActiveSketch(assyDoc);
                    assyDoc.SketchManager.InsertSketchSafe(true);
                }
            }
            catch { }

            if (assy != null)
            {
                try { assy.EditAssembly(); } catch { }
            }
            if (assyDoc != null)
            {
                try { assyDoc.EditRebuild3(); } catch { }
            }
        }

        /// <summary>Builds a diagnostic summary of sketch constraint status, under-defined segments, and relation counts.</summary>
        public static Dictionary<string, object> BuildSketchHealthSummary(IModelDoc2 doc = null)
        {
            doc = doc ?? _ctxModel;
            List<string> underDefined = new List<string>();
            List<string> overDefined = new List<string>();
            int total = 0;
            int fullyDefined = 0;

            if (doc != null)
            {
                foreach (IFeature skFeat in EnumerateSketchFeatures(doc))
                {
                    try
                    {
                        if (skFeat.IsSuppressed()) continue;
                        ISketch sk = skFeat.GetSpecificFeature2() as ISketch;
                        if (sk == null) continue;
                        total++;
                        int status = sk.GetConstrainedStatus();
                        string skName = skFeat.Name ?? "Sketch";
                        if (status == (int)swConstrainedStatus_e.swFullyConstrained)
                            fullyDefined++;
                        else if (status == (int)swConstrainedStatus_e.swUnderConstrained)
                            underDefined.Add(skName);
                        else if (status == (int)swConstrainedStatus_e.swOverConstrained ||
                                 status == (int)swConstrainedStatus_e.swNoSolution ||
                                 status == (int)swConstrainedStatus_e.swInvalidSolution)
                            overDefined.Add(skName);
                    }
                    catch { }
                }
            }

            return new Dictionary<string, object>
            {
                { "total_sketches", total },
                { "fully_defined_count", fullyDefined },
                { "under_defined_count", underDefined.Count },
                { "over_defined_count", overDefined.Count },
                { "under_defined_sketches", underDefined },
                { "over_defined_sketches", overDefined },
                { "clean", underDefined.Count == 0 && overDefined.Count == 0 }
            };
        }

        private static void DeleteLocalSketchDimensionsOnActiveSketch(IModelDoc2 doc, ISketch activeSketch)
        {
            if (doc == null || !(activeSketch is IFeature skFeat)) return;
            try
            {
                List<IAnnotation> annots = new List<IAnnotation>();
                IDisplayDimension dd = skFeat.GetFirstDisplayDimension() as IDisplayDimension;
                while (dd != null)
                {
                    try
                    {
                        IAnnotation ann = dd.GetAnnotation() as IAnnotation;
                        if (ann != null) annots.Add(ann);
                    }
                    catch { }
                    try { dd = skFeat.GetNextDisplayDimension(dd) as IDisplayDimension; }
                    catch { dd = null; }
                }
                if (annots.Count == 0) return;

                doc.ClearSelection2(true);
                int selCount = 0;
                foreach (IAnnotation ann in annots)
                {
                    try
                    {
                        if (ann.Select3(selCount > 0, null))
                            selCount++;
                    }
                    catch { }
                }
                if (selCount > 0)
                    doc.Extension.DeleteSelection2(0);
                doc.ClearSelection2(true);
            }
            catch { }
        }

        private static IFeature FindComponentFeatureRecursive(IComponent2 comp, string featName)
        {
            if (comp == null || string.IsNullOrWhiteSpace(featName)) return null;
            IFeature direct = comp.FeatureByName(featName);
            if (direct != null) return direct;

            IFeature f = comp.FirstFeature() as IFeature;
            while (f != null)
            {
                if (string.Equals(f.Name, featName, StringComparison.OrdinalIgnoreCase))
                    return f;
                IFeature sub = f.GetFirstSubFeature() as IFeature;
                while (sub != null)
                {
                    if (string.Equals(sub.Name, featName, StringComparison.OrdinalIgnoreCase))
                        return sub;
                    sub = sub.GetNextSubFeature() as IFeature;
                }
                f = f.GetNextFeature() as IFeature;
            }
            return null;
        }

        private static IFeature FindDocFeatureRecursive(IModelDoc2 doc, string featName)
        {
            if (doc == null || string.IsNullOrWhiteSpace(featName)) return null;
            IFeature f = doc.FirstFeature() as IFeature;
            while (f != null)
            {
                if (string.Equals(f.Name, featName, StringComparison.OrdinalIgnoreCase))
                    return f;
                IFeature sub = f.GetFirstSubFeature() as IFeature;
                while (sub != null)
                {
                    if (string.Equals(sub.Name, featName, StringComparison.OrdinalIgnoreCase))
                        return sub;
                    sub = sub.GetNextSubFeature() as IFeature;
                }
                f = f.GetNextFeature() as IFeature;
            }
            return null;
        }

        /// <summary>Saves the document silently using swSaveAsOptions_Silent.</summary>
        public static bool SaveSilent(IModelDoc2 doc = null)
        {
            doc = doc ?? _ctxModel;
            if (doc == null) return false;
            try { doc.ClearSelection2(true); } catch { }
            int errs = 0, warns = 0;
            return doc.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref errs, ref warns);
        }

        // -----------------------------------------------------------------
        // Fluent Selection, Sketching, Feature & Parameter Helpers (Mm/M/In)
        // -----------------------------------------------------------------

        /// <summary>Selects a named feature, plane, face/edge token, or entity by optional type.</summary>
        public static bool Select(this IModelDoc2 doc, string name, string type = "", bool append = false, int mark = 0)
        {
            doc = doc ?? _ctxModel;
            if (doc == null || string.IsNullOrWhiteSpace(name)) return false;
            string trimmed = name.Trim();
            if (!string.IsNullOrWhiteSpace(type))
            {
                if (doc.Extension.SelectByID2(trimmed, type.Trim(), 0, 0, 0, append, mark, null, 0))
                    return true;
            }
            return SwConnectionManager.TrySelectByToken(doc, trimmed, append, mark);
        }

        /// <summary>Selects an entity by type and 3D coordinates (xM, yM, zM) in meters via SelectByID2.</summary>
        public static bool SelectAt(
            this IModelDoc2 doc,
            string type,
            double xM,
            double yM,
            double zM,
            string name = "",
            bool append = false,
            int mark = 0)
        {
            doc = doc ?? _ctxModel;
            if (doc == null) return false;
            return doc.Extension.SelectByID2(name ?? string.Empty, (type ?? string.Empty).Trim(), xM, yM, zM, append, mark, null, 0);
        }

        /// <summary>Selects an entity by firing a ray from (xM, yM, zM) (meters) along (dx, dy, dz) with hit radiusM (meters).</summary>
        public static bool SelectRay(
            IModelDoc2 doc,
            double xM,
            double yM,
            double zM,
            double dx,
            double dy,
            double dz,
            double radiusM = 0.001,
            int typeWanted = (int)swSelectType_e.swSelFACES,
            bool append = false,
            int mark = 0)
        {
            doc = doc ?? _ctxModel;
            if (doc == null) return false;
            return doc.Extension.SelectByRay(xM, yM, zM, dx, dy, dz, radiusM, typeWanted, append, mark, 0);
        }

        /// <summary>Selects an entity by firing a ray from (xMm, yMm, zMm) (mm) along (dx, dy, dz) with hit radiusMm (mm).</summary>
        public static bool SelectRayMm(
            IModelDoc2 doc,
            double xMm,
            double yMm,
            double zMm,
            double dx,
            double dy,
            double dz,
            double radiusMm = 1.0,
            int typeWanted = (int)swSelectType_e.swSelFACES,
            bool append = false,
            int mark = 0)
        {
            return SelectRay(doc, xMm * 0.001, yMm * 0.001, zMm * 0.001, dx, dy, dz, radiusMm * 0.001, typeWanted, append, mark);
        }

        /// <summary>Clears the active selection list in the bound session document.</summary>
        public static void ClearSelection()
        {
            ClearSelection(_ctxModel, true);
        }

        /// <summary>Clears the active selection list in the document.</summary>
        public static void ClearSelection(this IModelDoc2 doc, bool all = true)
        {
            doc = doc ?? _ctxModel;
            if (doc == null) return;
            try { doc.ClearSelection2(all); } catch { }
        }

        /// <summary>Shorthand extension to clear the active selection list in the document.</summary>
        public static void ClearSel(this IModelDoc2 doc, bool all = true)
        {
            ClearSelection(doc, all);
        }

        /// <summary>Opens a 2D sketch on planeOrFace, runs build(SwSketchScope), optionally auto-fully-defines, and closes the sketch.</summary>
        public static IFeature SketchOn(
            IModelDoc2 doc,
            string planeOrFace,
            Action<SwSketchScope> build,
            bool autoFullyDefine = true,
            string name = null)
        {
            doc = doc ?? _ctxModel;
            if (doc == null) throw new ArgumentNullException("doc");
            if (string.IsNullOrWhiteSpace(planeOrFace)) throw new ArgumentNullException("planeOrFace");
            if (build == null) throw new ArgumentNullException("build");

            doc.ClearSelection2(true);
            if (!SwConnectionManager.TrySelectByToken(doc, planeOrFace, false, 0))
                throw new InvalidOperationException("Could not select plane or face: " + planeOrFace);

            ISketchManager sm = doc.SketchManager;
            if (sm == null) throw new InvalidOperationException("Document SketchManager is unavailable.");

            sm.InsertSketchSafe(true);
            ISketch activeSketch = sm.ActiveSketch;
            IFeature sketchFeat = activeSketch as IFeature;
            if (sketchFeat != null && !string.IsNullOrWhiteSpace(name))
            {
                try { sketchFeat.Name = name.Trim(); } catch { }
            }

            bool bodySucceeded = false;
            try
            {
                build(new SwSketchScope(doc, sm));
                bodySucceeded = true;
            }
            finally
            {
                if (bodySucceeded && autoFullyDefine)
                {
                    try { FullyDefineActiveSketch(doc); } catch { }
                }
                try
                {
                    if (sm.ActiveSketch != null)
                        sm.InsertSketchSafe(true);
                }
                catch { }
            }

            return sketchFeat;
        }

        /// <summary>Creates a reference plane offset by signedOffsetMm (mm) from basePlane and blanks it.</summary>
        public static IFeature MakeOffsetPlaneMm(IModelDoc2 doc, string basePlane, double signedOffsetMm, string name = null)
        {
            return MakeOffsetPlane(doc, basePlane, signedOffsetMm * 0.001, name);
        }

        /// <summary>Creates a reference plane offset by signedOffsetIn (inches) from basePlane and blanks it.</summary>
        public static IFeature MakeOffsetPlaneIn(IModelDoc2 doc, string basePlane, double signedOffsetIn, string name = null)
        {
            return MakeOffsetPlane(doc, basePlane, signedOffsetIn * 0.0254, name);
        }

        private static void ResolveExtrudeEndCondition(
            string endCondition,
            out bool singleDir,
            out int endCond1,
            out int endCond2)
        {
            string norm = (endCondition ?? "Blind").Trim().ToLowerInvariant();
            singleDir = true;
            endCond2 = (int)swEndConditions_e.swEndCondBlind;
            switch (norm)
            {
                case "throughall":
                case "through_all":
                    endCond1 = (int)swEndConditions_e.swEndCondThroughAll;
                    break;
                case "throughallboth":
                case "through_all_both":
                    singleDir = false;
                    endCond1 = (int)swEndConditions_e.swEndCondThroughAll;
                    endCond2 = (int)swEndConditions_e.swEndCondThroughAll;
                    break;
                case "midplane":
                case "mid_plane":
                    endCond1 = (int)swEndConditions_e.swEndCondMidPlane;
                    break;
                default:
                    endCond1 = (int)swEndConditions_e.swEndCondBlind;
                    break;
            }
        }

        private static void EnsureSketchSelected(IModelDoc2 doc, string sketchName)
        {
            if (string.IsNullOrWhiteSpace(sketchName)) return;
            doc.ClearSelection2(true);
            if (!SwConnectionManager.TrySelectByToken(doc, sketchName.Trim(), false, 0))
                throw new InvalidOperationException("Could not select sketch: " + sketchName);
        }

        /// <summary>Extrudes a boss feature by depthM (meters) from the currently selected sketch (or sketchName if given).</summary>
        public static IFeature ExtrudeBoss(
            this IModelDoc2 doc,
            double depthM,
            bool midPlane = false,
            bool reverseDir = false,
            bool merge = true,
            string sketchName = null,
            string name = null)
        {
            return ExtrudeBossM(doc, sketchName, depthM, midPlane ? "MidPlane" : "Blind", reverseDir, merge, name);
        }

        /// <summary>Extrudes a boss feature from sketchName by depthM (meters) with Blind/ThroughAll/ThroughAllBoth/MidPlane end condition.</summary>
        public static IFeature ExtrudeBossM(
            IModelDoc2 doc,
            string sketchName,
            double depthM,
            string endCondition = "Blind",
            bool reverseDir = false,
            bool merge = true,
            string name = null)
        {
            doc = doc ?? _ctxModel;
            if (doc == null) throw new ArgumentNullException("doc");
            EnsureSketchSelected(doc, sketchName);
            ResolveExtrudeEndCondition(endCondition, out bool sd, out int ec1, out int ec2);

            IFeature feat = doc.FeatureManager.FeatureExtrusion3(
                sd, false, reverseDir, ec1, ec2,
                depthM, depthM, false, false, false, false, 0.0, 0.0,
                false, false, false, false, merge, true, true,
                0, 0.0, false);
            if (feat == null)
                throw new InvalidOperationException("ExtrudeBoss failed for sketch: " + (sketchName ?? "<selected>"));
            if (!string.IsNullOrWhiteSpace(name))
            {
                try { feat.Name = name.Trim(); } catch { }
            }
            return feat;
        }

        /// <summary>Extrudes a boss feature from sketchName by depthMm (mm) with Blind/ThroughAll/ThroughAllBoth/MidPlane end condition.</summary>
        public static IFeature ExtrudeBossMm(
            IModelDoc2 doc,
            string sketchName,
            double depthMm,
            string endCondition = "Blind",
            bool reverseDir = false,
            bool merge = true,
            string name = null)
        {
            return ExtrudeBossM(doc, sketchName, depthMm * 0.001, endCondition, reverseDir, merge, name);
        }

        /// <summary>Extrudes a boss feature from sketchName by depthIn (inches) with Blind/ThroughAll/ThroughAllBoth/MidPlane end condition.</summary>
        public static IFeature ExtrudeBossIn(
            IModelDoc2 doc,
            string sketchName,
            double depthIn,
            string endCondition = "Blind",
            bool reverseDir = false,
            bool merge = true,
            string name = null)
        {
            return ExtrudeBossM(doc, sketchName, depthIn * 0.0254, endCondition, reverseDir, merge, name);
        }

        /// <summary>Extrudes a cut feature by depthM (meters) from the currently selected sketch (or sketchName if given).</summary>
        public static IFeature ExtrudeCut(
            this IModelDoc2 doc,
            double depthM,
            bool throughAll = false,
            bool midPlane = false,
            bool reverseDir = false,
            string sketchName = null,
            string name = null)
        {
            string cond = (throughAll && midPlane) ? "ThroughAllBoth" : (throughAll ? "ThroughAll" : (midPlane ? "MidPlane" : "Blind"));
            return ExtrudeCutM(doc, sketchName, depthM, cond, reverseDir, name);
        }

        /// <summary>Extrudes a cut feature from sketchName by depthM (meters) with Blind/ThroughAll/ThroughAllBoth/MidPlane end condition.</summary>
        public static IFeature ExtrudeCutM(
            IModelDoc2 doc,
            string sketchName,
            double depthM,
            string endCondition = "Blind",
            bool reverseDir = false,
            string name = null)
        {
            doc = doc ?? _ctxModel;
            if (doc == null) throw new ArgumentNullException("doc");
            EnsureSketchSelected(doc, sketchName);
            ResolveExtrudeEndCondition(endCondition, out bool sd, out int ec1, out int ec2);

            IFeature feat = doc.FeatureManager.FeatureCut4(
                sd, false, reverseDir, ec1, ec2,
                depthM, depthM, false, false, false, false, 0.0, 0.0,
                false, false, false, false, false, true, true, true, true, false,
                0, 0.0, false, false);
            if (feat == null)
                throw new InvalidOperationException("ExtrudeCut failed for sketch: " + (sketchName ?? "<selected>"));
            if (!string.IsNullOrWhiteSpace(name))
            {
                try { feat.Name = name.Trim(); } catch { }
            }
            return feat;
        }

        /// <summary>Extrudes a cut feature from sketchName by depthMm (mm) with Blind/ThroughAll/ThroughAllBoth/MidPlane end condition.</summary>
        public static IFeature ExtrudeCutMm(
            IModelDoc2 doc,
            string sketchName,
            double depthMm,
            string endCondition = "Blind",
            bool reverseDir = false,
            string name = null)
        {
            return ExtrudeCutM(doc, sketchName, depthMm * 0.001, endCondition, reverseDir, name);
        }

        /// <summary>Extrudes a cut feature from sketchName by depthIn (inches) with Blind/ThroughAll/ThroughAllBoth/MidPlane end condition.</summary>
        public static IFeature ExtrudeCutIn(
            IModelDoc2 doc,
            string sketchName,
            double depthIn,
            string endCondition = "Blind",
            bool reverseDir = false,
            string name = null)
        {
            return ExtrudeCutM(doc, sketchName, depthIn * 0.0254, endCondition, reverseDir, name);
        }

        private static void SelectTokensForEdgeFeature(IModelDoc2 doc, IEnumerable<string> edgeOrFaceTokens)
        {
            if (edgeOrFaceTokens == null) return;
            List<string> tokens = new List<string>();
            foreach (string t in edgeOrFaceTokens)
            {
                if (!string.IsNullOrWhiteSpace(t)) tokens.Add(t.Trim());
            }
            if (tokens.Count == 0) return;

            doc.ClearSelection2(true);
            for (int i = 0; i < tokens.Count; i++)
            {
                if (!SwConnectionManager.TrySelectByToken(doc, tokens[i], i > 0, 1))
                    throw new InvalidOperationException("Could not select edge/face: " + tokens[i]);
            }
        }

        /// <summary>Creates a constant-radius fillet of radiusMm (mm) on the given edge/face tokens (or current selection if null).</summary>
        public static IFeature FilletMm(
            IModelDoc2 doc,
            IEnumerable<string> edgeOrFaceTokens,
            double radiusMm,
            bool tangentPropagation = true,
            string name = null)
        {
            doc = doc ?? _ctxModel;
            if (doc == null) throw new ArgumentNullException("doc");
            SelectTokensForEdgeFeature(doc, edgeOrFaceTokens);

            int opts = (int)swFeatureFilletOptions_e.swFeatureFilletUniformRadius;
            if (tangentPropagation)
                opts |= (int)swFeatureFilletOptions_e.swFeatureFilletPropagate;

            IFeature feat = doc.FeatureManager.FeatureFillet3(
                opts, radiusMm * 0.001, 0.0, 0.0, 0, 0, 0,
                null, null, null, null, null, null, null) as IFeature;
            if (feat == null)
                throw new InvalidOperationException("FilletMm returned null.");
            if (!string.IsNullOrWhiteSpace(name))
            {
                try { feat.Name = name.Trim(); } catch { }
            }
            return feat;
        }

        /// <summary>Creates a constant-radius fillet of radiusIn (inches) on the given edge/face tokens (or current selection if null).</summary>
        public static IFeature FilletIn(
            IModelDoc2 doc,
            IEnumerable<string> edgeOrFaceTokens,
            double radiusIn,
            bool tangentPropagation = true,
            string name = null)
        {
            return FilletMm(doc, edgeOrFaceTokens, radiusIn * 25.4, tangentPropagation, name);
        }

        /// <summary>Creates an angle-distance chamfer of distanceMm (mm) and angleDeg (degrees) on the given edge/face tokens.</summary>
        public static IFeature ChamferMm(
            IModelDoc2 doc,
            IEnumerable<string> edgeOrFaceTokens,
            double distanceMm,
            double angleDeg = 45.0,
            bool tangentPropagation = true,
            string name = null)
        {
            doc = doc ?? _ctxModel;
            if (doc == null) throw new ArgumentNullException("doc");
            SelectTokensForEdgeFeature(doc, edgeOrFaceTokens);

            int opts = tangentPropagation
                ? (int)swFeatureChamferOption_e.swFeatureChamferTangentPropagation
                : 0;
            IFeature feat = doc.FeatureManager.InsertFeatureChamfer(
                opts,
                (int)swChamferType_e.swChamferAngleDistance,
                distanceMm * 0.001,
                angleDeg * (Math.PI / 180.0),
                0.0, 0.0, 0.0, 0.0);
            if (feat == null)
                throw new InvalidOperationException("ChamferMm returned null.");
            if (!string.IsNullOrWhiteSpace(name))
            {
                try { feat.Name = name.Trim(); } catch { }
            }
            return feat;
        }

        /// <summary>Creates an angle-distance chamfer of distanceIn (inches) and angleDeg (degrees) on the given edge/face tokens.</summary>
        public static IFeature ChamferIn(
            IModelDoc2 doc,
            IEnumerable<string> edgeOrFaceTokens,
            double distanceIn,
            double angleDeg = 45.0,
            bool tangentPropagation = true,
            string name = null)
        {
            return ChamferMm(doc, edgeOrFaceTokens, distanceIn * 25.4, angleDeg, tangentPropagation, name);
        }

        /// <summary>Sets a SOLIDWORKS dimension equation or global variable ("name" = expr) using SOLIDWORKS equation syntax.</summary>
        public static bool SetParam(this IModelDoc2 doc, string name, string expr)
        {
            doc = doc ?? _ctxModel;
            if (doc == null || string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(expr))
                return false;
            return UpsertDimensionEquation(doc, name, expr);
        }

        /// <summary>Sets a SOLIDWORKS dimension parameter (e.g. "D1@Sketch1") to valueMetersOrRad (meters or radians).</summary>
        public static bool SetParamM(this IModelDoc2 doc, string dimName, double valueMetersOrRad)
        {
            doc = doc ?? _ctxModel;
            if (doc == null || string.IsNullOrWhiteSpace(dimName)) return false;
            IDimension dim = doc.Parameter(dimName.Trim()) as IDimension;
            if (dim == null) return false;
            int rc = dim.SetSystemValue3(
                valueMetersOrRad,
                (int)swSetValueInConfiguration_e.swSetValue_InThisConfiguration,
                null);
            return rc == (int)swSetValueReturnStatus_e.swSetValue_Successful;
        }

        /// <summary>Sets a SOLIDWORKS dimension parameter (e.g. "D1@Sketch1") to valueMm (mm).</summary>
        public static bool SetParamMm(this IModelDoc2 doc, string dimName, double valueMm)
        {
            return SetParamM(doc, dimName, valueMm * 0.001);
        }

        /// <summary>Sets a SOLIDWORKS dimension parameter (e.g. "D1@Sketch1") to valueIn (inches).</summary>
        public static bool SetParamIn(this IModelDoc2 doc, string dimName, double valueIn)
        {
            return SetParamM(doc, dimName, valueIn * 0.0254);
        }

        /// <summary>Gets a SOLIDWORKS dimension parameter system value (meters or radians), or null if not found.</summary>
        public static double? GetParam(this IModelDoc2 doc, string dimName)
        {
            doc = doc ?? _ctxModel;
            if (doc == null || string.IsNullOrWhiteSpace(dimName)) return null;
            IDimension dim = doc.Parameter(dimName.Trim()) as IDimension;
            if (dim == null) return null;
            object raw = dim.GetSystemValue3((int)swInConfigurationOpts_e.swThisConfiguration, null);
            double[] arr = raw as double[];
            if (arr != null && arr.Length > 0)
                return arr[0];
            return null;
        }

        /// <summary>Gets a SOLIDWORKS dimension parameter value in millimeters (mm), or null if not found.</summary>
        public static double? GetParamMm(this IModelDoc2 doc, string dimName)
        {
            double? m = GetParam(doc, dimName);
            return m.HasValue ? m.Value * 1000.0 : (double?)null;
        }

        /// <summary>Gets a SOLIDWORKS dimension parameter value in inches (in), or null if not found.</summary>
        public static double? GetParamIn(this IModelDoc2 doc, string dimName)
        {
            double? m = GetParam(doc, dimName);
            return m.HasValue ? (m.Value / 0.0254) : (double?)null;
        }

        /// <summary>Rebuilds the bound session document using EditRebuild3().</summary>
        public static bool Rebuild()
        {
            return Rebuild(_ctxModel, false);
        }

        /// <summary>Rebuilds the document using EditRebuild3() (or ForceRebuild3(false) when force = true).</summary>
        public static bool Rebuild(this IModelDoc2 doc, bool force = false)
        {
            doc = doc ?? _ctxModel;
            if (doc == null) return false;
            _pendingPostDeleteRebuild = false;
            return force ? doc.ForceRebuild3(false) : doc.EditRebuild3();
        }

        /// <summary>Rebuilds each distinct non-null SOLIDWORKS document in order via EditRebuild3() and returns how many succeeded.</summary>
        public static int RebuildAll(params IModelDoc2[] docs)
        {
            if (docs == null || docs.Length == 0)
                return Rebuild(_ctxModel) ? 1 : 0;
            int okCount = 0;
            List<IModelDoc2> seen = new List<IModelDoc2>();
            foreach (IModelDoc2 d in docs)
            {
                if (d == null) continue;
                bool dup = false;
                for (int i = 0; i < seen.Count; i++)
                {
                    if (SameComObject(seen[i], d)) { dup = true; break; }
                }
                if (dup) continue;
                seen.Add(d);
                if (d.EditRebuild3())
                    okCount++;
            }
            _pendingPostDeleteRebuild = false;
            return okCount;
        }

        /// <summary>Sets an assembly component's ReferencedConfiguration and syncs ReferencedDisplayState2 to the configuration's linked/active Display State.</summary>
        public static bool SetComponentConfigurationAndDisplayState(
            IComponent2 comp,
            string referencedConfiguration,
            string referencedDisplayState,
            out string appliedConfiguration,
            out string appliedDisplayState,
            out string errorMessage)
        {
            appliedConfiguration = string.Empty;
            appliedDisplayState = string.Empty;
            errorMessage = null;

            if (comp == null)
            {
                errorMessage = "Component is null.";
                return false;
            }

            IModelDoc2 compDoc = null;
            try { compDoc = comp.GetModelDoc2() as IModelDoc2; } catch { }

            string reqCfg = (referencedConfiguration ?? string.Empty).Trim();
            string reqDs = (referencedDisplayState ?? string.Empty).Trim();

            if (!string.IsNullOrEmpty(reqCfg))
            {
                string[] availCfgs = compDoc != null
                    ? AppearanceTools.AsStringArray(compDoc.GetConfigurationNames())
                    : AppearanceTools.AsStringArray(comp.GetConfigurationNames());

                if (availCfgs.Length > 0)
                {
                    string matchedCfg = null;
                    foreach (string c in availCfgs)
                    {
                        if (string.Equals(c, reqCfg, StringComparison.OrdinalIgnoreCase))
                        {
                            matchedCfg = c;
                            break;
                        }
                    }
                    if (string.IsNullOrEmpty(matchedCfg))
                    {
                        errorMessage = string.Format(
                            "Configuration '{0}' does not exist on component '{1}' (available: [{2}]).",
                            reqCfg, comp.Name2, string.Join(", ", availCfgs));
                        return false;
                    }
                    reqCfg = matchedCfg;
                }

                comp.ReferencedConfiguration = reqCfg;
                appliedConfiguration = comp.ReferencedConfiguration ?? reqCfg;
            }
            else
            {
                try { appliedConfiguration = comp.ReferencedConfiguration ?? string.Empty; } catch { }
            }

            IConfiguration targetCfgObj = null;
            if (compDoc != null && !string.IsNullOrEmpty(appliedConfiguration))
            {
                try { targetCfgObj = compDoc.GetConfigurationByName(appliedConfiguration) as IConfiguration; } catch { }
            }

            string[] cfgDisplayStates = targetCfgObj != null
                ? AppearanceTools.AsStringArray(targetCfgObj.GetDisplayStates())
                : new string[0];

            string dsToApply = null;
            if (!string.IsNullOrEmpty(reqDs))
            {
                string matchedDs = null;
                foreach (string d in cfgDisplayStates)
                {
                    if (string.Equals(d, reqDs, StringComparison.OrdinalIgnoreCase))
                    {
                        matchedDs = d;
                        break;
                    }
                }
                dsToApply = matchedDs ?? reqDs;
            }
            else if (cfgDisplayStates.Length > 0)
            {
                // Per SOLIDWORKS API IConfiguration::GetDisplayStates spec, index 0 is always the active/linked Display State.
                dsToApply = cfgDisplayStates[0];
            }

            if (!string.IsNullOrEmpty(dsToApply))
            {
                try { comp.ReferencedDisplayState2 = dsToApply; } catch { }
                try { comp.SetReferencedDisplayStates(dsToApply, (int)swDisplayStateOpts_e.swThisDisplayState, null); } catch { }
                try { appliedDisplayState = comp.ReferencedDisplayState2 ?? dsToApply; } catch { appliedDisplayState = dsToApply; }
            }
            else
            {
                try { appliedDisplayState = comp.ReferencedDisplayState2 ?? string.Empty; } catch { }
            }

            return true;
        }
    }

    /// <summary>Fluent 2D sketch drawing scope with explicit mm/in/m units inside an active SOLIDWORKS sketch.</summary>
    public sealed class SwSketchScope
    {
        /// <summary>The owning SOLIDWORKS document.</summary>
        public IModelDoc2 Doc { get; private set; }

        /// <summary>The active ISketchManager.</summary>
        public ISketchManager SketchManager { get; private set; }

        internal SwSketchScope(IModelDoc2 doc, ISketchManager sm)
        {
            Doc = doc;
            SketchManager = sm;
        }

        /// <summary>Draws a 2D sketch line from (x1Mm, y1Mm) to (x2Mm, y2Mm) in millimeters.</summary>
        public ISketchSegment LineMm(double x1Mm, double y1Mm, double x2Mm, double y2Mm, bool construction = false)
        {
            return LineM(x1Mm * 0.001, y1Mm * 0.001, x2Mm * 0.001, y2Mm * 0.001, construction);
        }

        /// <summary>Draws a 2D sketch line from (x1In, y1In) to (x2In, y2In) in inches.</summary>
        public ISketchSegment LineIn(double x1In, double y1In, double x2In, double y2In, bool construction = false)
        {
            return LineM(x1In * 0.0254, y1In * 0.0254, x2In * 0.0254, y2In * 0.0254, construction);
        }

        /// <summary>Draws a 2D sketch line from (x1M, y1M) to (x2M, y2M) in meters.</summary>
        public ISketchSegment LineM(double x1M, double y1M, double x2M, double y2M, bool construction = false)
        {
            ISketchSegment seg = SketchManager.CreateLine(x1M, y1M, 0.0, x2M, y2M, 0.0);
            if (seg != null && construction) seg.ConstructionGeometry = true;
            return seg;
        }

        /// <summary>Draws a 2D polyline from flat [x0, y0, x1, y1, ...] coordinates in millimeters.</summary>
        public List<ISketchSegment> PolylineMm(double[] xyPairsMm, bool closed = false, bool construction = false)
        {
            return SketchManager.CreatePolylineMm(xyPairsMm, closed, construction);
        }

        /// <summary>Draws a 2D polyline from flat [x0, y0, x1, y1, ...] coordinates in inches.</summary>
        public List<ISketchSegment> PolylineIn(double[] xyPairsIn, bool closed = false, bool construction = false)
        {
            return SketchManager.CreatePolylineIn(xyPairsIn, closed, construction);
        }

        /// <summary>Draws a center rectangle centered at (cxMm, cyMm) with widthMm x heightMm in millimeters.</summary>
        public object RectCenterMm(double cxMm, double cyMm, double widthMm, double heightMm)
        {
            double hw = 0.5 * Math.Abs(widthMm) * 0.001;
            double hh = 0.5 * Math.Abs(heightMm) * 0.001;
            double cx = cxMm * 0.001;
            double cy = cyMm * 0.001;
            return SketchManager.CreateCornerRectangleSafe(cx - hw, cy - hh, 0.0, cx + hw, cy + hh, 0.0);
        }

        /// <summary>Draws a center rectangle centered at (cxIn, cyIn) with widthIn x heightIn in inches.</summary>
        public object RectCenterIn(double cxIn, double cyIn, double widthIn, double heightIn)
        {
            return RectCenterMm(cxIn * 25.4, cyIn * 25.4, widthIn * 25.4, heightIn * 25.4);
        }

        /// <summary>Draws a corner rectangle from (x1Mm, y1Mm) to (x2Mm, y2Mm) in millimeters.</summary>
        public object RectCornerMm(double x1Mm, double y1Mm, double x2Mm, double y2Mm)
        {
            return SketchManager.CreateCornerRectangleSafe(
                x1Mm * 0.001, y1Mm * 0.001, 0.0,
                x2Mm * 0.001, y2Mm * 0.001, 0.0);
        }

        /// <summary>Draws a corner rectangle from (x1In, y1In) to (x2In, y2In) in inches.</summary>
        public object RectCornerIn(double x1In, double y1In, double x2In, double y2In)
        {
            return RectCornerMm(x1In * 25.4, y1In * 25.4, x2In * 25.4, y2In * 25.4);
        }

        /// <summary>Draws a circle centered at (cxMm, cyMm) with diameterMm in millimeters.</summary>
        public ISketchSegment CircleMm(double cxMm, double cyMm, double diameterMm, bool construction = false)
        {
            ISketchSegment seg = SketchManager.CreateCircleByRadius(cxMm * 0.001, cyMm * 0.001, 0.0, 0.5 * diameterMm * 0.001);
            if (seg != null && construction) seg.ConstructionGeometry = true;
            return seg;
        }

        /// <summary>Draws a circle centered at (cxIn, cyIn) with diameterIn in inches.</summary>
        public ISketchSegment CircleIn(double cxIn, double cyIn, double diameterIn, bool construction = false)
        {
            return CircleMm(cxIn * 25.4, cyIn * 25.4, diameterIn * 25.4, construction);
        }

        /// <summary>Draws a 3-point arc from (x1Mm, y1Mm) to (x2Mm, y2Mm) passing through (xmMm, ymMm) in millimeters.</summary>
        public ISketchSegment Arc3PtMm(double x1Mm, double y1Mm, double x2Mm, double y2Mm, double xmMm, double ymMm, bool construction = false)
        {
            ISketchSegment seg = SketchManager.Create3PointArc(
                x1Mm * 0.001, y1Mm * 0.001, 0.0,
                x2Mm * 0.001, y2Mm * 0.001, 0.0,
                xmMm * 0.001, ymMm * 0.001, 0.0);
            if (seg != null && construction) seg.ConstructionGeometry = true;
            return seg;
        }

        /// <summary>Draws a safe 2D slot between (x1Mm, y1Mm) and (x2Mm, y2Mm) with widthMm in millimeters.</summary>
        public int SlotMm(double x1Mm, double y1Mm, double x2Mm, double y2Mm, double widthMm, bool fullLength = false, bool construction = false)
        {
            return SwHelper.CreateSlot2D(
                SketchManager,
                x1Mm * 0.001, y1Mm * 0.001,
                x2Mm * 0.001, y2Mm * 0.001,
                widthMm * 0.001,
                fullLength, construction);
        }

        /// <summary>Adds a sketch dimension (valueMm in mm, or degrees if angular) and returns its Dim@Sketch ref.</summary>
        public string Dim(
            object entityA,
            object entityB = null,
            string dimType = "linear",
            double? valueMm = null,
            string name = null,
            string expression = null)
        {
            double? sysVal = null;
            if (valueMm.HasValue)
            {
                string kind = (dimType ?? "linear").Trim().ToLowerInvariant();
                sysVal = (kind == "angular" || kind == "angle")
                    ? valueMm.Value * (Math.PI / 180.0)
                    : valueMm.Value * 0.001;
            }
            return SwHelper.AddSketchDimension(Doc, entityA, entityB, dimType, sysVal, name, expression);
        }
    }
}
