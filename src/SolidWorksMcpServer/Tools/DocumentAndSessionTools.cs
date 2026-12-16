using System;
using System.Collections.Generic;
using System.IO;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SolidWorksMcpServer.Core;
using SolidWorksMcpServer.Protocol;

namespace SolidWorksMcpServer.Tools
{
    public static class DocumentAndSessionTools
    {
        public static void Register(McpStdioHost host, SwConnectionManager swMgr, ShopCatalogService catalog)
        {
            host.RegisterTool(new McpToolDefinition
            {
                Name = "sw_connect_status",
                Description = "Check SOLIDWORKS status/open docs, launch/restart via 3DEXPERIENCE, or manage session lock.",
                InputSchema = JsonHelper.Schema(new Dictionary<string, object>
                {
                    { "lock_action", JsonHelper.Prop("string", "Lock action.", "status", new[] { "status", "claim", "release", "heartbeat", "force_claim", "force_unlock" }) },
                    { "agent_id", JsonHelper.Prop("string", "Agent ID.") },
                    { "task", JsonHelper.Prop("string", "Task summary.") },
                    { "lease_ttl_seconds", JsonHelper.Prop("integer", "Lock TTL (s).", 900) },
                    { "abort_running_worker", JsonHelper.Prop("boolean", "Kill active worker on force.", true) },
                    { "launch_if_closed", JsonHelper.Prop("boolean", "Launch via 3DEXPERIENCE if closed.", false) },
                    { "restart_if_running", JsonHelper.Prop("boolean", "Restart via 3DEXPERIENCE.", false) },
                    { "force_restart", JsonHelper.Prop("boolean", "Ignore unsaved changes.", false) },
                    { "wait_timeout_seconds", JsonHelper.Prop("integer", "COM wait timeout (s).", 90) },
                    { "minimize_cef_ui", JsonHelper.Prop("boolean", "Unpin Task Pane & unload AURA.", false) },
                    { "include_all_loaded_docs", JsonHelper.Prop("boolean", "Include hidden docs.", false) }
                }),
                Handler = args => HandleConnectStatus(swMgr, args)
            });

            host.RegisterTool(new McpToolDefinition
            {
                Name = "sw_open_or_import_document",
                Description = "Open SOLIDWORKS file or import neutral CAD (STEP/IGES/X_T).",
                InputSchema = JsonHelper.Schema(new Dictionary<string, object>
                {
                    { "file_path", JsonHelper.Prop("string", "Absolute CAD path.") },
                    { "unit_override", JsonHelper.Prop("string", "MMGS or IPS.") }
                }, "file_path"),
                Handler = args => HandleOpenOrImport(swMgr, args)
            });

            host.RegisterTool(new McpToolDefinition
            {
                Name = "sw_create_document",
                Description = "Create new part/assembly/drawing with domain units (MMGS or IPS).",
                InputSchema = JsonHelper.Schema(new Dictionary<string, object>
                {
                    { "doc_type", JsonHelper.Prop("string", "Document type.", "part", new[] { "part", "assembly", "drawing" }) },
                    { "domain", JsonHelper.Prop("string", "Shop domain.", "3d_printing", new[] { "3d_printing", "gridfinity", "electronics_kicad", "woodworking", "cnc_furniture_and_jigs", "residential_electrical", "sheet_metal_sendcutsend" }) },
                    { "save_path", JsonHelper.Prop("string", "Save path.") },
                    { "template_path", JsonHelper.Prop("string", "Custom template path.") }
                }),
                Handler = args => HandleCreateDocument(swMgr, args)
            });

            host.RegisterTool(new McpToolDefinition
            {
                Name = "sw_save_document",
                Description = "Save document(s) and auto-export .PDF for drawings.",
                InputSchema = JsonHelper.Schema(new Dictionary<string, object>
                {
                    { "target_doc", JsonHelper.Prop("string", "Document title/path.") },
                    { "target_docs", JsonHelper.ArrayProp("string", "Batch doc titles/paths.") },
                    { "save_path", JsonHelper.Prop("string", "SaveAs path.") },
                    { "save_all_components", JsonHelper.Prop("boolean", "Save dirty sub-components.", false) },
                    { "check_mate_health", JsonHelper.Prop("boolean", "Attach mate_health.", true) },
                    { "export_pdf", JsonHelper.Prop("boolean", "Auto-export drawing PDF.", true) },
                    { "export_pdf_path", JsonHelper.Prop("string", "Custom PDF path.") }
                }),
                Handler = args => HandleSaveDocument(swMgr, args)
            });

            host.RegisterTool(new McpToolDefinition
            {
                Name = "sw_export_document",
                Description = "Export active SOLIDWORKS model to STEP, STL, 3MF, DXF, DWG, or PDF.",
                InputSchema = JsonHelper.Schema(new Dictionary<string, object>
                {
                    { "format", JsonHelper.Prop("string", "Output format.", "step", new[] { "step", "stl", "3mf", "dxf", "dwg", "pdf" }) },
                    { "output_path", JsonHelper.Prop("string", "Target output file path.") },
                    { "target_doc", JsonHelper.Prop("string", "Optional document title/path.") }
                }, "format", "output_path"),
                Handler = args => HandleExportDocument(swMgr, args)
            });

            host.RegisterTool(new McpToolDefinition
            {
                Name = "sw_get_shop_profile",
                Description = "Query the shop equipment profile, manufacturing preference hierarchy, McMaster inserts, CNC bits, woodworking limits, Gridfinity specs, or SendCutSend material/bend catalog.",
                InputSchema = JsonHelper.Schema(new Dictionary<string, object>
                {
                    { "section", JsonHelper.Prop("string", "Profile section to return.", "all", new[] { "all", "hierarchy", "printing_3d", "gridfinity", "electronics_and_electrical", "airflow_and_pneumatics", "cnc_carving", "woodworking", "sheet_metal_sendcutsend", "sendcutsend_catalog" }) },
                    { "material", JsonHelper.Prop("string", "Optional SendCutSend material key (e.g. 5052_aluminum, mild_steel_1008).") },
                    { "thickness_in", JsonHelper.Prop("number", "Optional thickness in inches to look up exact SendCutSend bend/flange rules.") }
                }),
                Handler = args => HandleGetShopProfile(catalog, args)
            });
        }

        private static McpToolResult HandleConnectStatus(SwConnectionManager swMgr, Dictionary<string, object> args)
        {
            string lockAction = (JsonHelper.GetString(args, "lock_action", "status") ?? "status").Trim().ToLowerInvariant();
            string agentId = JsonHelper.GetString(args, "agent_id");
            string task = JsonHelper.GetString(args, "task");
            int? leaseTtl = args != null && args.ContainsKey("lease_ttl_seconds")
                ? (int?)JsonHelper.GetInt(args, "lease_ttl_seconds", SwSessionLockManager.DefaultLeaseTtlSeconds)
                : null;
            bool abortWorker = JsonHelper.GetBool(args, "abort_running_worker", true);

            bool launch = JsonHelper.GetBool(args, "launch_if_closed", false);
            bool restartIfRunning = JsonHelper.GetBool(args, "restart_if_running", false);
            bool forceRestart = JsonHelper.GetBool(args, "force_restart", false);
            int waitTimeoutSeconds = Math.Max(30, JsonHelper.GetInt(args, "wait_timeout_seconds", 120));
            bool autoMinimizeDefault = lockAction == "claim" || lockAction == "force_claim" || launch || restartIfRunning;
            bool minimizeCefUi = JsonHelper.GetBool(args, "minimize_cef_ui", autoMinimizeDefault);
            bool includeAllLoadedDocs = JsonHelper.GetBool(args, "include_all_loaded_docs", false);

            Dictionary<string, object> claimMeta = null;
            if (lockAction == "claim" || lockAction == "force_claim" || lockAction == "heartbeat")
            {
                bool isForce = lockAction == "force_claim";
                if (!SwSessionLockManager.TryClaim(
                    agentId, task, leaseTtl,
                    force: isForce,
                    abortRunningWorker: isForce && abortWorker,
                    out Dictionary<string, object> claimRes,
                    out bool claimErr))
                {
                    return McpToolResult.JsonText(claimRes, isError: claimErr);
                }
                claimMeta = claimRes;
            }
            else if (lockAction == "release" || lockAction == "force_unlock")
            {
                bool isForce = lockAction == "force_unlock";
                SwSessionLockManager.Release(
                    agentId,
                    force: isForce,
                    abortRunningWorker: isForce && abortWorker,
                    out Dictionary<string, object> relRes,
                    out bool relErr);
                if (!relErr)
                {
                    // Pure Win32 unmask pass (no COM STA contention) so releasing/unlocking a session
                    // never leaves SOLIDWORKS menu/ribbon control bars stripped of WS_VISIBLE.
                    try { SwConnectionManager.RestoreNonMdiControlBarsVisible(null, force: true); } catch { }
                }
                if (relErr || (!launch && !restartIfRunning))
                {
                    return McpToolResult.JsonText(relRes, isError: relErr);
                }
            }
            else if (!launch && !restartIfRunning && SwSessionLockManager.IsLockedByOtherAgent(agentId))
            {
                Dictionary<string, object> curLock = SwSessionLockManager.GetStatusPayload();
                return McpToolResult.JsonText(new
                {
                    connected = false,
                    locked_by_other_agent = true,
                    holder_agent_id = curLock.TryGetValue("agent_id", out object hid) ? hid : null,
                    holder_task = curLock.TryGetValue("task", out object htask) ? htask : null,
                    session_lock = curLock,
                    worker_crash_history = McpSupervisorHost.ReadCrashJournalSummary(),
                    message = string.Format(
                        System.Globalization.CultureInfo.InvariantCulture,
                        "SOLIDWORKS is currently locked by another agent (agent_id='{0}', task='{1}'). Tell the user SOLIDWORKS is in use and ask whether to work on something else, wait, or force-override via sw_connect_status(lock_action='force_claim'|'force_unlock').",
                        curLock.TryGetValue("agent_id", out object h1) ? h1 : "unknown",
                        curLock.TryGetValue("task", out object t1) ? t1 : "unspecified")
                });
            }

            if (!launch && !restartIfRunning)
            {
                if (SwComExecutionGate.IsOfflineTestMode())
                {
                    return McpToolResult.JsonText(new
                    {
                        connected = false,
                        lock_acquired = claimMeta != null ? (bool?)JsonHelper.GetBool(claimMeta, "lock_acquired", false) : null,
                        session_lock = SwSessionLockManager.GetStatusPayload(),
                        worker_crash_history = McpSupervisorHost.ReadCrashJournalSummary(),
                        message = "SOLIDWORKS is not running in this desktop session. Call sw_connect_status(launch_if_closed=true) to log into 3DEXPERIENCE in Edge and launch SOLIDWORKS Design."
                    });
                }

                McpToolResult statusRes = null;
                bool acquired = false;
                int[] backoffsMs = { 0, 100 };
                for (int attempt = 0; attempt < backoffsMs.Length; attempt++)
                {
                    if (backoffsMs[attempt] > 0)
                        System.Threading.Thread.Sleep(backoffsMs[attempt]);
                    if (SwComExecutionGate.TryRunSerialized(
                        2500,
                        () => ProbeAndBuildConnectStatus(swMgr, launch, restartIfRunning, forceRestart, waitTimeoutSeconds, minimizeCefUi, includeAllLoadedDocs, claimMeta),
                        out statusRes))
                    {
                        acquired = true;
                        break;
                    }
                }

                if (!acquired)
                {
                    return McpToolResult.JsonText(new
                    {
                        connected = false,
                        com_sta_busy = true,
                        lock_acquired = claimMeta != null ? (bool?)JsonHelper.GetBool(claimMeta, "lock_acquired", false) : null,
                        session_lock = SwSessionLockManager.GetStatusPayload(),
                        message = "SOLIDWORKS COM STA is currently busy executing another operation in another process."
                    });
                }

                return statusRes;
            }

            return ProbeAndBuildConnectStatus(swMgr, launch, restartIfRunning, forceRestart, waitTimeoutSeconds, minimizeCefUi, includeAllLoadedDocs, claimMeta);
        }

        private static McpToolResult ProbeAndBuildConnectStatus(
            SwConnectionManager swMgr,
            bool launch,
            bool restartIfRunning,
            bool forceRestart,
            int waitTimeoutSeconds,
            bool minimizeCefUi,
            bool includeAllLoadedDocs,
            Dictionary<string, object> claimMeta)
        {
            ThreeDExperienceLaunchResult launchResult = null;
            if (restartIfRunning)
            {
                try
                {
                    launchResult = swMgr.LaunchOrRestartVia3DExperience(true, forceRestart, waitTimeoutSeconds);
                }
                catch (Exception ex)
                {
                    return McpToolResult.JsonText(new
                    {
                        connected = false,
                        session_lock = SwSessionLockManager.GetStatusPayload(),
                        message = ex.Message
                    });
                }
            }
            else if (!launch)
            {
                // Fast-path: single non-blocking ROT probe (no 1.75s Sleep loop on warm status checks).
                if (!swMgr.TryAttachOnly(out ISldWorks _))
                {
                    System.Diagnostics.Process[] running = System.Diagnostics.Process.GetProcessesByName("SLDWORKS");
                    if (running.Length > 0)
                    {
                        return McpToolResult.JsonText(new
                        {
                            connected = false,
                            running_pids = Array.ConvertAll(running, p => p.Id),
                            lock_acquired = claimMeta != null ? (bool?)JsonHelper.GetBool(claimMeta, "lock_acquired", false) : null,
                            session_lock = SwSessionLockManager.GetStatusPayload(),
                            message = "SLDWORKS.exe is running but its COM interface is not registered in the ROT yet (still loading, modal dialog, or elevated)."
                        });
                    }

                    return McpToolResult.JsonText(new
                    {
                        connected = false,
                        lock_acquired = claimMeta != null ? (bool?)JsonHelper.GetBool(claimMeta, "lock_acquired", false) : null,
                        session_lock = SwSessionLockManager.GetStatusPayload(),
                        message = "SOLIDWORKS is not running. Call sw_connect_status(launch_if_closed=true) to launch."
                    });
                }
            }
            else if (launch && !swMgr.TryAttachOnly(out ISldWorks _))
            {
                try
                {
                    launchResult = swMgr.LaunchOrRestartVia3DExperience(false, forceRestart, waitTimeoutSeconds);
                }
                catch (Exception ex)
                {
                    return McpToolResult.JsonText(new
                    {
                        connected = false,
                        session_lock = SwSessionLockManager.GetStatusPayload(),
                        message = ex.Message
                    });
                }
            }

            if (launchResult != null && !launchResult.Connected)
            {
                return McpToolResult.JsonText(new
                {
                    connected = false,
                    launched_process = launchResult.LaunchedProcess,
                    restarted = launchResult.Restarted,
                    edge_window_title = launchResult.EdgeWindowTitle,
                    current_url = launchResult.CurrentUrl,
                    clicked_target = launchResult.ClickedTarget,
                    visible_windows = ThreeDExperienceEdgeLauncher.DescribeSolidWorksWindows(),
                    lock_acquired = claimMeta != null ? (bool?)JsonHelper.GetBool(claimMeta, "lock_acquired", false) : null,
                    session_lock = SwSessionLockManager.GetStatusPayload(),
                    message = launchResult.StatusMessage,
                    launch_logs = launchResult.Logs
                });
            }

            ISldWorks app;
            try
            {
                app = swMgr.GetApp(launch);
            }
            catch (InvalidOperationException ex)
            {
                return McpToolResult.JsonText(new
                {
                    connected = false,
                    visible_windows = ThreeDExperienceEdgeLauncher.DescribeSolidWorksWindows(),
                    lock_acquired = claimMeta != null ? (bool?)JsonHelper.GetBool(claimMeta, "lock_acquired", false) : null,
                    session_lock = SwSessionLockManager.GetStatusPayload(),
                    message = ex.Message,
                    worker_crash_history = McpSupervisorHost.ReadCrashJournalSummary(),
                    launch_logs = launchResult != null ? launchResult.Logs : null
                });
            }
            Dictionary<string, object> cefMitigation = null;
            if (minimizeCefUi || (launchResult != null && launchResult.Connected))
            {
                cefMitigation = SwHelper.MinimizeCefUiNoise(app, unloadAura: true);
            }

            List<object> openDocs = new List<object>();
            int hiddenDocumentCount = 0;
            object[] docs = app.GetDocuments() as object[];
            if (docs != null)
            {
                foreach (object dObj in docs)
                {
                    if (dObj is IModelDoc2 d)
                    {
                        bool isVisible = true;
                        try { isVisible = d.Visible; } catch { isVisible = true; }
                        if (!isVisible)
                            hiddenDocumentCount++;

                        if (includeAllLoadedDocs || isVisible)
                        {
                            openDocs.Add(new
                            {
                                title = d.GetTitle(),
                                path = d.GetPathName(),
                                doc_type = d.GetType(),
                                visible = isVisible,
                                units = SwConnectionManager.GetDocumentUnits(d)
                            });
                        }
                    }
                }
            }

            IModelDoc2 active = app.ActiveDoc as IModelDoc2;
            return McpToolResult.JsonText(new
            {
                connected = true,
                revision = app.RevisionNumber(),
                lock_acquired = claimMeta != null ? (bool?)JsonHelper.GetBool(claimMeta, "lock_acquired", false) : null,
                session_lock = SwSessionLockManager.GetStatusPayload(),
                active_doc = active != null ? new
                {
                    title = active.GetTitle(),
                    path = active.GetPathName(),
                    doc_type = active.GetType(),
                    units = SwConnectionManager.GetDocumentUnits(active)
                } : null,
                open_documents = openDocs,
                hidden_document_count = hiddenDocumentCount,
                cef_ui_mitigation = cefMitigation,
                launch_logs = launchResult != null ? launchResult.Logs : null
            });
        }

        private static McpToolResult HandleOpenOrImport(SwConnectionManager swMgr, Dictionary<string, object> args)
        {
            string filePath = JsonHelper.GetString(args, "file_path");
            string unitOverride = JsonHelper.GetString(args, "unit_override");

            ISldWorks app = swMgr.GetApp(true);
            return SwConnectionManager.RunWithModalGuard(app, () =>
            {
                IModelDoc2 doc = swMgr.OpenOrImport(app, filePath, out string warnings);

                string enforced = null;
                if (!string.IsNullOrWhiteSpace(unitOverride))
                    enforced = SwConnectionManager.SetDocumentUnitSystem(doc, unitOverride);

                int bodyCount = 0;
                if (doc is IPartDoc part)
                {
                    object[] bodies = part.GetBodies2((int)swBodyType_e.swAllBodies, false) as object[];
                    bodyCount = bodies != null ? bodies.Length : 0;
                }

                return McpToolResult.JsonText(new
                {
                    title = doc.GetTitle(),
                    path = doc.GetPathName(),
                    doc_type = doc.GetType(),
                    units = SwConnectionManager.GetDocumentUnits(doc),
                    enforced_unit_system = enforced,
                    body_count = bodyCount,
                    warnings = warnings
                });
            });
        }

        private static McpToolResult HandleCreateDocument(SwConnectionManager swMgr, Dictionary<string, object> args)
        {
            string docType = JsonHelper.GetString(args, "doc_type", "part").ToLowerInvariant();
            string domain = JsonHelper.GetString(args, "domain", "3d_printing");
            string savePath = JsonHelper.GetString(args, "save_path");
            string template = JsonHelper.GetString(args, "template_path");

            ISldWorks app = swMgr.GetApp(true);
            SwHelper.MinimizeCefUiNoise(app, unloadAura: true);

            return SwConnectionManager.RunWithModalGuard(app, () =>
            {
                if (string.IsNullOrWhiteSpace(template))
                    template = SwConnectionManager.ResolveDefaultTemplate(app, docType);

                IModelDoc2 doc = app.NewDocument(template, (int)swDwgPaperSizes_e.swDwgPaperBsize, 0, 0) as IModelDoc2;
                if (doc == null)
                {
                    SwConnectionManager.ThrowIfSolidWorksExitedOrDisconnected(app, "NewDocument");
                    return McpToolResult.Error("NewDocument returned null. Check template path: " + template);
                }

                string unitSys = SwConnectionManager.SetDocumentUnitSystem(doc, domain);

                if (!string.IsNullOrWhiteSpace(savePath))
                {
                    string dir = Path.GetDirectoryName(savePath);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                        Directory.CreateDirectory(dir);
                    int errs = 0, warns = 0;
                    doc.Extension.SaveAs3(savePath, (int)swSaveAsVersion_e.swSaveAsCurrentVersion, (int)swSaveAsOptions_e.swSaveAsOptions_Silent, null, null, ref errs, ref warns);
                }

                return McpToolResult.JsonText(new
                {
                    title = doc.GetTitle(),
                    path = doc.GetPathName(),
                    doc_type = doc.GetType(),
                    domain = domain,
                    unit_system = unitSys,
                    units = SwConnectionManager.GetDocumentUnits(doc),
                    template_used = template
                });
            });
        }

        private static McpToolResult HandleSaveDocument(SwConnectionManager swMgr, Dictionary<string, object> args)
        {
            List<string> targetDocs = JsonHelper.GetStringList(args, "target_docs");
            string savePath = JsonHelper.GetString(args, "save_path");
            bool saveAll = JsonHelper.GetBool(args, "save_all_components", false);
            bool checkMateHealth = JsonHelper.GetBool(args, "check_mate_health", true);
            bool exportPdf = JsonHelper.GetBool(args, "export_pdf", true);
            string exportPdfPath = JsonHelper.GetString(args, "export_pdf_path");
            ISldWorks app = swMgr.GetApp(false);

            if (targetDocs.Count > 0)
            {
                List<object> results = new List<object>();
                bool allSaved = true;
                foreach (string td in targetDocs)
                {
                    IModelDoc2 d = swMgr.RequireModel(td);
                    Dictionary<string, object> r = SaveSingleDoc(app, d, null, saveAll, checkMateHealth, exportPdf, null, out bool savedOk);
                    if (!savedOk) allSaved = false;
                    results.Add(r);
                }
                return McpToolResult.JsonText(new
                {
                    batch_count = results.Count,
                    all_saved = allSaved,
                    results = results
                }, isError: !allSaved);
            }

            IModelDoc2 doc = swMgr.RequireModel(JsonHelper.GetString(args, "target_doc"));
            Dictionary<string, object> single = SaveSingleDoc(app, doc, savePath, saveAll, checkMateHealth, exportPdf, exportPdfPath, out bool ok);
            return McpToolResult.JsonText(single, isError: !ok);
        }

        private static Dictionary<string, object> SaveSingleDoc(
            ISldWorks app,
            IModelDoc2 doc,
            string savePath,
            bool saveAll,
            bool checkMateHealth,
            bool exportPdf,
            string exportPdfPath,
            out bool ok)
        {
            int errs = 0, warns = 0;
            int savedDirtyComps = 0;
            int skippedCleanComps = 0;
            if (!string.IsNullOrWhiteSpace(savePath))
            {
                string dir = Path.GetDirectoryName(savePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);
                ok = doc.Extension.SaveAs3(savePath, (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                    (int)swSaveAsOptions_e.swSaveAsOptions_Silent, null, null, ref errs, ref warns);
            }
            else
            {
                if (saveAll && doc is IAssemblyDoc assy)
                {
                    object[] comps = null;
                    try { comps = assy.GetComponents(false) as object[]; } catch { }
                    if (comps != null)
                    {
                        HashSet<string> seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        string rootPath = doc.GetPathName() ?? doc.GetTitle() ?? "";
                        seenPaths.Add(rootPath);
                        foreach (object cObj in comps)
                        {
                            if (!(cObj is IComponent2 c)) continue;
                            IModelDoc2 compDoc = null;
                            try { compDoc = c.GetModelDoc2() as IModelDoc2; } catch { }
                            if (compDoc == null) continue;
                            string cp = compDoc.GetPathName() ?? compDoc.GetTitle() ?? "";
                            if (string.IsNullOrEmpty(cp) || !seenPaths.Add(cp)) continue;

                            bool dirty = false;
                            try { dirty = compDoc.GetSaveFlag(); } catch { }
                            if (!dirty)
                            {
                                skippedCleanComps++;
                                continue;
                            }
                            int ce = 0, cw = 0;
                            try
                            {
                                if (compDoc.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref ce, ref cw))
                                    savedDirtyComps++;
                            }
                            catch { }
                        }
                    }
                }

                int opts = (int)swSaveAsOptions_e.swSaveAsOptions_Silent;
                ok = doc.Save3(opts, ref errs, ref warns);
            }

            string finalDocPath = !string.IsNullOrWhiteSpace(savePath) ? savePath : doc.GetPathName();
            bool isDrawing = (doc is IDrawingDoc) ||
                             (!string.IsNullOrWhiteSpace(finalDocPath) && finalDocPath.EndsWith(".SLDDRW", StringComparison.OrdinalIgnoreCase));
            string resolvedPdfPath = null;
            bool? pdfExported = null;
            if (isDrawing && exportPdf && !string.IsNullOrWhiteSpace(finalDocPath))
            {
                resolvedPdfPath = !string.IsNullOrWhiteSpace(exportPdfPath)
                    ? exportPdfPath
                    : Path.ChangeExtension(finalDocPath, ".pdf");
                pdfExported = DrawingAndMcMasterTools.ExportDrawingPdfSafe(app, doc, resolvedPdfPath, out _, out _);
            }

            object mateHealth = checkMateHealth && doc is IAssemblyDoc ? AssemblyMateHealthAuditor.BuildCompactSummary(doc) : null;
            return new Dictionary<string, object>
            {
                { "saved", ok },
                { "title", doc.GetTitle() },
                { "path", finalDocPath },
                { "errors", errs },
                { "warnings", warns },
                { "saved_dirty_components", saveAll ? (object)savedDirtyComps : null },
                { "skipped_clean_components", saveAll ? (object)skippedCleanComps : null },
                { "mate_health", mateHealth },
                { "exported_pdf_path", resolvedPdfPath },
                { "pdf_exported", pdfExported }
            };
        }

        private static McpToolResult HandleExportDocument(SwConnectionManager swMgr, Dictionary<string, object> args)
        {
            IModelDoc2 doc = swMgr.RequireModel(JsonHelper.GetString(args, "target_doc"));
            string format = JsonHelper.GetString(args, "format", "step").ToLowerInvariant();
            string outputPath = JsonHelper.GetString(args, "output_path");

            string dir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            int errs = 0, warns = 0;
            bool ok = doc.Extension.SaveAs3(
                outputPath,
                (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                (int)swSaveAsOptions_e.swSaveAsOptions_Silent,
                null, null, ref errs, ref warns);

            return McpToolResult.JsonText(new
            {
                exported = ok,
                format = format,
                output_path = outputPath,
                errors = errs,
                warnings = warns
            }, isError: !ok);
        }

        private static McpToolResult HandleGetShopProfile(ShopCatalogService catalog, Dictionary<string, object> args)
        {
            string section = JsonHelper.GetString(args, "section", "all").ToLowerInvariant();
            string material = JsonHelper.GetString(args, "material");
            double? thicknessIn = JsonHelper.GetNullableDouble(args, "thickness_in");

            if (!string.IsNullOrWhiteSpace(material) && thicknessIn.HasValue)
            {
                if (catalog.TryGetSendCutSendGauge(material, thicknessIn.Value, out var matInfo, out var gaugeInfo))
                {
                    return McpToolResult.JsonText(new
                    {
                        vendor = "SendCutSend",
                        priority_warning = JsonHelper.GetString(catalog.SendCutSendCatalog, "priority_warning"),
                        material = JsonHelper.GetString(matInfo, "display_name"),
                        bendable = JsonHelper.GetBool(matInfo, "bendable"),
                        gauge = gaugeInfo
                    });
                }
                return McpToolResult.Error("No SendCutSend gauge match for material '" + material + "' at thickness " + thicknessIn.Value + " in.");
            }

            if (section == "sendcutsend_catalog")
                return McpToolResult.JsonText(catalog.SendCutSendCatalog);

            if (section == "hierarchy")
                return McpToolResult.JsonText(new
                {
                    unit_system_preferences = JsonHelper.GetDict(catalog.ShopProfile, "unit_system_preferences"),
                    manufacturing_preference_hierarchy = JsonHelper.GetList(catalog.ShopProfile, "manufacturing_preference_hierarchy")
                });

            if (section != "all" && catalog.ShopProfile.TryGetValue(section, out object secObj))
                return McpToolResult.JsonText(secObj);

            return McpToolResult.JsonText(catalog.ShopProfile);
        }
    }
}
