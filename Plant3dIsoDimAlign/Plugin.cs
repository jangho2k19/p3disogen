using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Runtime;
using CoreApp = Autodesk.AutoCAD.ApplicationServices.Core.Application;

[assembly: ExtensionApplication(typeof(Plant3dIsoDimAlign.Plugin))]
[assembly: CommandClass(typeof(Plant3dIsoDimAlign.Plugin))]

namespace Plant3dIsoDimAlign
{
    public sealed class Plugin : IExtensionApplication
    {
        private const string DefaultWatchFolder = @"C:\acad_temp\P3D\Drawings";
        private const double SettleDelaySeconds = 1.5;
        private const double DedupWindowSeconds = 5.0;
        private const int MaxRetries = 10;

        private sealed class PendingFile
        {
            public string FilePath { get; set; }
            public DateTime EnqueuedUtc { get; set; }
            public int Retries { get; set; }
        }

        private static readonly object WatchLock = new object();
        private static readonly List<FileSystemWatcher> Watchers = new List<FileSystemWatcher>();
        private static readonly List<string> WatchedFolders = new List<string>();
        private static readonly ConcurrentQueue<PendingFile> Queue = new ConcurrentQueue<PendingFile>();
        private static readonly ConcurrentDictionary<string, DateTime> RecentProcessed =
            new ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        private static bool _watchEnabled = true;
        private static bool _autoRenameEnabled = true;
        private static bool _idleHooked;
        private static bool _docEventsHooked;
        private static bool _draining;
        private static bool _inIsoCommand;
        private static Document _isoCommandDoc;
        private static readonly HashSet<ObjectId> ActiveIsoSelection = new HashSet<ObjectId>();
        private static IsoNamer.IsoCaptureContext _lastIsoCapture;
        private static readonly HashSet<Document> HookedDocs = new HashSet<Document>();
        private static readonly Dictionary<Document, SelectionAddedEventHandler> SelectionHandlers =
            new Dictionary<Document, SelectionAddedEventHandler>();

        public void Initialize()
        {
            LoadWatchFolders();
            RebuildWatchers();
            HookDocumentEvents();

            if (!_idleHooked)
            {
                CoreApp.Idle += OnApplicationIdle;
                _idleHooked = true;
            }

            WriteEditorMessage($"\nPlant3dIsoDimAlign loaded. Watching {Watchers.Count} folder(s). Auto-rename: {(_autoRenameEnabled ? "ON" : "OFF")} (ISO-L-<LineNumber>-<SHT_NO>.dwg). Commands: ALIGNISODIM, ALIGNISOWATCH");
        }

        public void Terminate()
        {
            if (_idleHooked)
            {
                CoreApp.Idle -= OnApplicationIdle;
                _idleHooked = false;
            }
            UnhookDocumentEvents();
            DisposeWatchers();
        }

        [CommandMethod("ALIGNISODIM")]
        public static void AlignIsoDimCommand()
        {
            Document doc = CoreApp.DocumentManager.MdiActiveDocument;
            if (doc == null) return;

            string stem = Path.GetFileNameWithoutExtension(doc.Name);
            int count = DimAligner.AlignDatabase(doc.Database, stem, doc);
            doc.Editor.WriteMessage($"\nALIGNISODIM: Aligned {count} dimension(s).");
        }

        [CommandMethod("ALIGNISOWATCH")]
        public static void AlignIsoWatchCommand()
        {
            Document doc = CoreApp.DocumentManager.MdiActiveDocument;
            if (doc == null) return;
            Editor ed = doc.Editor;

            var pko = new PromptKeywordOptions("\nALIGNISOWATCH [Status/On/Off/Add/RenameOn/RenameOff] <Status>: ");
            pko.Keywords.Add("Status");
            pko.Keywords.Add("On");
            pko.Keywords.Add("Off");
            pko.Keywords.Add("Add");
            pko.Keywords.Add("RenameOn");
            pko.Keywords.Add("RenameOff");
            pko.Keywords.Default = "Status";
            pko.AllowNone = true;

            PromptResult res = ed.GetKeywords(pko);
            if (res.Status != PromptStatus.OK) return;

            string choice = string.IsNullOrEmpty(res.StringResult) ? "Status" : res.StringResult;
            switch (choice)
            {
                case "On":
                    _watchEnabled = true;
                    RebuildWatchers();
                    ed.WriteMessage($"\nALIGNISOWATCH: Enabled ({Watchers.Count} active watcher(s)).");
                    break;

                case "Off":
                    _watchEnabled = false;
                    DisposeWatchers();
                    ed.WriteMessage("\nALIGNISOWATCH: Disabled.");
                    break;

                case "RenameOn":
                    _autoRenameEnabled = true;
                    ed.WriteMessage("\nALIGNISOWATCH: AutoRename ON (ISO-L-<LineNumber>-<SHT_NO>.dwg).");
                    break;

                case "RenameOff":
                    _autoRenameEnabled = false;
                    ed.WriteMessage("\nALIGNISOWATCH: AutoRename OFF.");
                    break;

                case "Add":
                    var pso = new PromptStringOptions("\nEnter folder path to watch for generated isometric DWGs: ")
                    {
                        AllowSpaces = true
                    };
                    PromptResult pathRes = ed.GetString(pso);
                    if (pathRes.Status != PromptStatus.OK || string.IsNullOrWhiteSpace(pathRes.StringResult))
                    {
                        return;
                    }

                    string folder = pathRes.StringResult.Trim().Trim('"');
                    if (!Directory.Exists(folder))
                    {
                        ed.WriteMessage($"\nALIGNISOWATCH: Folder does not exist: {folder}");
                        return;
                    }

                    lock (WatchLock)
                    {
                        if (!WatchedFolders.Exists(f => string.Equals(f, folder, StringComparison.OrdinalIgnoreCase)))
                        {
                            WatchedFolders.Add(folder);
                            SaveWatchFolders();
                        }
                    }
                    RebuildWatchers();
                    ed.WriteMessage($"\nALIGNISOWATCH: Added '{folder}'. Active watchers: {Watchers.Count}");
                    break;

                default:
                    lock (WatchLock)
                    {
                        ed.WriteMessage($"\nALIGNISOWATCH: {(_watchEnabled ? "ON" : "OFF")} | AutoRename: {(_autoRenameEnabled ? "ON" : "OFF")} | Watchers: {Watchers.Count}");
                        foreach (string f in WatchedFolders)
                        {
                            string existsTag = Directory.Exists(f) ? "OK" : "MISSING";
                            ed.WriteMessage($"\n  - {f} [{existsTag}]");
                        }
                    }
                    break;
            }
        }

        private static string GetConfigFilePath()
        {
            string dllDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? AppDomain.CurrentDomain.BaseDirectory;
            return Path.Combine(dllDir, "watch_folders.txt");
        }

        private static void LoadWatchFolders()
        {
            lock (WatchLock)
            {
                WatchedFolders.Clear();
                string cfg = GetConfigFilePath();
                if (File.Exists(cfg))
                {
                    foreach (string line in File.ReadAllLines(cfg))
                    {
                        string trimmed = line.Trim();
                        if (!string.IsNullOrEmpty(trimmed)
                            && !trimmed.StartsWith("#")
                            && !WatchedFolders.Exists(f => string.Equals(f, trimmed, StringComparison.OrdinalIgnoreCase)))
                        {
                            WatchedFolders.Add(trimmed);
                        }
                    }
                }

                if (WatchedFolders.Count == 0)
                {
                    WatchedFolders.Add(DefaultWatchFolder);
                }
            }
        }

        private static void SaveWatchFolders()
        {
            try
            {
                string cfg = GetConfigFilePath();
                File.WriteAllLines(cfg, WatchedFolders);
            }
            catch
            {
                // Ignore config write failures if plugin folder is read-only.
            }
        }

        private static void RebuildWatchers()
        {
            lock (WatchLock)
            {
                DisposeWatchersInternal();
                if (!_watchEnabled) return;

                foreach (string folder in WatchedFolders)
                {
                    if (!Directory.Exists(folder)) continue;

                    var watcher = new FileSystemWatcher(folder, "*.dwg")
                    {
                        IncludeSubdirectories = false,
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
                    };
                    watcher.Created += OnDwgEvent;
                    watcher.Changed += OnDwgEvent;
                    watcher.Renamed += OnDwgRenamed;
                    watcher.EnableRaisingEvents = true;
                    Watchers.Add(watcher);
                }
            }
        }

        private static void DisposeWatchers()
        {
            lock (WatchLock)
            {
                DisposeWatchersInternal();
            }
        }

        private static void DisposeWatchersInternal()
        {
            foreach (FileSystemWatcher w in Watchers)
            {
                try
                {
                    w.EnableRaisingEvents = false;
                    w.Created -= OnDwgEvent;
                    w.Changed -= OnDwgEvent;
                    w.Renamed -= OnDwgRenamed;
                    w.Dispose();
                }
                catch
                {
                    // Ignore disposal errors on shutdown.
                }
            }
            Watchers.Clear();
        }

        private static void OnDwgEvent(object sender, FileSystemEventArgs e)
        {
            EnqueueIfCandidate(e.FullPath);
        }

        private static void OnDwgRenamed(object sender, RenamedEventArgs e)
        {
            EnqueueIfCandidate(e.FullPath);
        }

        private static void EnqueueIfCandidate(string fullPath)
        {
            if (!_watchEnabled || string.IsNullOrWhiteSpace(fullPath)) return;

            string name = Path.GetFileName(fullPath);
            if (string.IsNullOrEmpty(name)) return;
            if (!name.EndsWith(".dwg", StringComparison.OrdinalIgnoreCase)) return;
            if (name.StartsWith("~$", StringComparison.OrdinalIgnoreCase)) return;

            if (RecentProcessed.TryGetValue(fullPath, out DateTime lastProcessed))
            {
                if ((DateTime.UtcNow - lastProcessed).TotalSeconds < DedupWindowSeconds)
                {
                    return;
                }
            }

            Queue.Enqueue(new PendingFile
            {
                FilePath = fullPath,
                EnqueuedUtc = DateTime.UtcNow,
                Retries = 0
            });
        }

        private static void OnApplicationIdle(object sender, EventArgs e)
        {
            if (!_watchEnabled || _draining || Queue.IsEmpty) return;

            _draining = true;
            try
            {
                var requeue = new List<PendingFile>();
                var seenThisTick = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                while (Queue.TryDequeue(out PendingFile item))
                {
                    if (!seenThisTick.Add(item.FilePath))
                    {
                        continue;
                    }

                    if (!File.Exists(item.FilePath))
                    {
                        continue;
                    }

                    if (RecentProcessed.TryGetValue(item.FilePath, out DateTime lastProcessed)
                        && (DateTime.UtcNow - lastProcessed).TotalSeconds < DedupWindowSeconds)
                    {
                        continue;
                    }

                    double age = (DateTime.UtcNow - item.EnqueuedUtc).TotalSeconds;
                    if (age < SettleDelaySeconds)
                    {
                        requeue.Add(item);
                        continue;
                    }

                    if (!CanOpenExclusively(item.FilePath))
                    {
                        if (item.Retries < MaxRetries)
                        {
                            item.Retries++;
                            item.EnqueuedUtc = DateTime.UtcNow;
                            requeue.Add(item);
                        }
                        continue;
                    }

                    try
                    {
                        RecentProcessed[item.FilePath] = DateTime.UtcNow;

                        string fileName = Path.GetFileName(item.FilePath);
                        string targetPath = item.FilePath;
                        string renamedPath = null;
                        string renameReason = null;
                        bool renamed = _autoRenameEnabled
                            && IsoNamer.TryRenameIsoDwg(
                                item.FilePath,
                                _lastIsoCapture,
                                CoreApp.DocumentManager.MdiActiveDocument,
                                p => RecentProcessed[p] = DateTime.UtcNow,
                                out renamedPath,
                                out renameReason);

                        if (renamed && !string.IsNullOrEmpty(renamedPath))
                        {
                            targetPath = renamedPath;
                        }

                        int count = DimAligner.AlignDwgFile(targetPath, CoreApp.DocumentManager.MdiActiveDocument);
                        RecentProcessed[targetPath] = DateTime.UtcNow;

                        if (renamed)
                        {
                            WriteEditorMessage($"\n[Plant3dIsoDimAlign] {fileName} -> {Path.GetFileName(targetPath)} (aligned {count} item(s)).");
                        }
                        else if (!string.IsNullOrEmpty(renameReason))
                        {
                            WriteEditorMessage($"\n[Plant3dIsoDimAlign] {fileName}: aligned {count} item(s). Rename skipped: {renameReason}");
                        }
                        else
                        {
                            WriteEditorMessage($"\n[Plant3dIsoDimAlign] {fileName}: aligned {count} item(s).");
                        }
                    }
                    catch (System.Exception ex)
                    {
                        WriteEditorMessage($"\n[Plant3dIsoDimAlign] Failed on {Path.GetFileName(item.FilePath)}: {ex.Message}");
                    }
                }

                foreach (PendingFile r in requeue)
                {
                    Queue.Enqueue(r);
                }
            }
            finally
            {
                _draining = false;
            }
        }

        private static bool CanOpenExclusively(string path)
        {
            try
            {
                using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        private static void HookDocumentEvents()
        {
            if (!_docEventsHooked)
            {
                CoreApp.DocumentManager.DocumentCreated += OnDocumentCreated;
                CoreApp.DocumentManager.DocumentToBeDestroyed += OnDocumentToBeDestroyed;
                _docEventsHooked = true;
            }

            foreach (Document doc in CoreApp.DocumentManager)
            {
                HookDocument(doc);
            }
        }

        private static void UnhookDocumentEvents()
        {
            if (_docEventsHooked)
            {
                CoreApp.DocumentManager.DocumentCreated -= OnDocumentCreated;
                CoreApp.DocumentManager.DocumentToBeDestroyed -= OnDocumentToBeDestroyed;
                _docEventsHooked = false;
            }

            foreach (Document doc in HookedDocs.ToList())
            {
                UnhookDocument(doc);
            }
            HookedDocs.Clear();
            SelectionHandlers.Clear();
        }

        private static void OnDocumentCreated(object sender, DocumentCollectionEventArgs e)
        {
            if (e?.Document != null)
            {
                HookDocument(e.Document);
            }
        }

        private static void OnDocumentToBeDestroyed(object sender, DocumentCollectionEventArgs e)
        {
            if (e?.Document != null)
            {
                UnhookDocument(e.Document);
            }
        }

        private static void HookDocument(Document doc)
        {
            if (doc == null || !HookedDocs.Add(doc)) return;

            doc.CommandWillStart += OnCommandWillStart;
            doc.CommandEnded += OnCommandEnded;
            doc.CommandCancelled += OnCommandAbort;
            doc.CommandFailed += OnCommandAbort;

            SelectionAddedEventHandler selHandler = (s, e) => OnSelectionAdded(doc, e);
            SelectionHandlers[doc] = selHandler;
            doc.Editor.SelectionAdded += selHandler;
        }

        private static void UnhookDocument(Document doc)
        {
            if (doc == null) return;
            HookedDocs.Remove(doc);

            try
            {
                doc.CommandWillStart -= OnCommandWillStart;
                doc.CommandEnded -= OnCommandEnded;
                doc.CommandCancelled -= OnCommandAbort;
                doc.CommandFailed -= OnCommandAbort;

                if (SelectionHandlers.TryGetValue(doc, out SelectionAddedEventHandler selHandler))
                {
                    doc.Editor.SelectionAdded -= selHandler;
                    SelectionHandlers.Remove(doc);
                }
            }
            catch
            {
                // Ignore if document/editor is already disposed.
            }

            if (ReferenceEquals(_isoCommandDoc, doc))
            {
                _inIsoCommand = false;
                _isoCommandDoc = null;
                ActiveIsoSelection.Clear();
            }
        }

        private static bool IsIsoCommand(string cmd)
        {
            if (string.IsNullOrWhiteSpace(cmd)) return false;
            return string.Equals(cmd, "PLANTQUICKISO", StringComparison.OrdinalIgnoreCase)
                || string.Equals(cmd, "PLANTPRODUCTIONISO", StringComparison.OrdinalIgnoreCase)
                || cmd.IndexOf("QUICKISO", StringComparison.OrdinalIgnoreCase) >= 0
                || cmd.IndexOf("ISOCREATE", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static void OnCommandWillStart(object sender, CommandEventArgs e)
        {
            if (!(sender is Document doc) || !IsIsoCommand(e?.GlobalCommandName)) return;

            _inIsoCommand = true;
            _isoCommandDoc = doc;
            ActiveIsoSelection.Clear();

            try
            {
                PromptSelectionResult implied = doc.Editor.SelectImplied();
                if (implied.Status == PromptStatus.OK && implied.Value != null)
                {
                    foreach (ObjectId id in implied.Value.GetObjectIds())
                    {
                        ActiveIsoSelection.Add(id);
                    }
                }
            }
            catch
            {
                // Ignore if implied selection is unavailable.
            }
        }

        private static void OnSelectionAdded(Document doc, SelectionAddedEventArgs e)
        {
            if (!_inIsoCommand || !ReferenceEquals(doc, _isoCommandDoc) || e?.AddedObjects == null) return;

            foreach (ObjectId id in e.AddedObjects.GetObjectIds())
            {
                ActiveIsoSelection.Add(id);
            }
        }

        private static void OnCommandEnded(object sender, CommandEventArgs e)
        {
            if (!_inIsoCommand || !(sender is Document doc) || !ReferenceEquals(doc, _isoCommandDoc)) return;
            if (!IsIsoCommand(e?.GlobalCommandName)) return;

            try
            {
                if (ActiveIsoSelection.Count == 0)
                {
                    PromptSelectionResult prev = doc.Editor.SelectPrevious();
                    if (prev.Status == PromptStatus.OK && prev.Value != null)
                    {
                        foreach (ObjectId id in prev.Value.GetObjectIds())
                        {
                            ActiveIsoSelection.Add(id);
                        }
                    }
                }

                if (ActiveIsoSelection.Count > 0)
                {
                    IsoNamer.IsoCaptureContext captured = IsoNamer.CaptureFromObjectIds(doc, ActiveIsoSelection);
                    if (captured.Parts.Count > 0)
                    {
                        _lastIsoCapture = captured;
                        WriteEditorMessage($"\n[Plant3dIsoDimAlign] Captured {captured.Parts.Count} piping part(s) for ISO naming.");
                    }
                }
            }
            catch
            {
                // Ignore metadata capture failures so AutoCAD workflow is unaffected.
            }
            finally
            {
                _inIsoCommand = false;
                _isoCommandDoc = null;
                ActiveIsoSelection.Clear();
            }
        }

        private static void OnCommandAbort(object sender, CommandEventArgs e)
        {
            if (!_inIsoCommand || !(sender is Document doc) || !ReferenceEquals(doc, _isoCommandDoc)) return;
            if (!IsIsoCommand(e?.GlobalCommandName)) return;

            _inIsoCommand = false;
            _isoCommandDoc = null;
            ActiveIsoSelection.Clear();
        }

        private static void WriteEditorMessage(string message)
        {
            try
            {
                Document doc = CoreApp.DocumentManager.MdiActiveDocument;
                if (doc?.Editor == null) return;
                string msg = message.EndsWith("\n") ? message : message + "\n";
                doc.Editor.WriteMessage(msg);
                doc.Editor.PostCommandPrompt();
            }
            catch
            {
                // Ignore if no active document/editor is available yet.
            }
        }
    }
}
