// FPB.JS Import/Export Plugin for AutomationML Editor.
//
// v1.5+ architecture: the FPB.JS-Viewer tab hosts a nested TabControl with one
// IhView sub-tab per FPD-bearing InstanceHierarchy in the current document.
// Update / Refresh / Export are scoped to a single IH (the active sub-tab);
// only Import remains on the editor toolbar because it creates a brand-new IH.

using Aml.Editor.Plugin.FPB.Localization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Aml.Editor.Plugin.Contracts;
using Aml.Editor.Plugin.WPFBase;
using Aml.Editor.Plugin.FPB.Bridge;
using Aml.Editor.Plugin.FPB.Diagnostics;
using Aml.Editor.Plugin.FPB.Editions;
using Aml.Editor.Plugin.FPB.Views;
using Aml.Engine.CAEX;
using FpbMapper.Conversion;
using Microsoft.Win32;

namespace Aml.Editor.Plugin.FPB;

public partial class FpbPlugin : PluginViewBase, ISupportsThemes, INotifyAMLDocumentLoad, INotifyAMLDocumentSaved, ISupportsSelection
{
    private CAEXDocument? _currentDocument;

    /// <summary>The AutomationML edition of the document the editor has open; null without one.</summary>
    private AmlEditionInfo? _edition;

    // The document of another edition the plugin has left alone, so a selection
    // in it does not log and tear down again each time.
    private CAEXDocument? _refusedDocument;
    private string? _currentFilePath;
    private CAEXDocument? _lastPushedDocument;

    private PluginSettings _settings = new();
    private const int MaxStatusLogLines = 500;

    // A.5 — per-document state cache survives tab switches between AML files.
    private readonly Dictionary<CAEXDocument, IhView> _ihViews = new();
    private readonly List<IhView> _orderedViews = new();
    private string? _activeTheme;

    /// <summary>Result of the B.3 startup self-test, surfaced in the diagnostics UI.</summary>
    private List<ApiCompatCheck.CheckResult> _compatResults = new();

    /// <summary>
    /// Tracks the most recently rendered doc so multiple back-to-back callbacks
    /// (DocumentLoaded + ChangeSelectedObject) don't trigger redundant rebuilds.
    /// We deliberately do NOT use a semaphore-gate here: if WebView2 init hangs
    /// inside a previous rebuild, the gate never releases and subsequent
    /// rebuilds (e.g. from "+ New Process") wait forever. Without the gate,
    /// the second caller will dedupe via _lastFullyRebuilt instead.
    /// </summary>
    private CAEXDocument? _lastFullyRebuilt;

    // Monotonic rebuild token. RebuildTabsForDocumentInner awaits WebView2 init
    // per IH, and those awaits let a second rebuild (a fast doc-switch, "+ New
    // Process", or a DocumentUnLoaded) interleave on the UI thread. Without a
    // generation check the stale rebuild's continuation resumes after the newer
    // one already cleared the tab strip and adds ghost tabs bound to the wrong /
    // closed document. Each rebuild claims the next token and bails as soon as it
    // sees a newer one; DocumentUnLoaded bumps it to cancel an in-flight rebuild.
    private int _rebuildGeneration;

    // Per-IH pending-snapshot cache, keyed by (OriginID, IH-bare-id) instead
    // of (CAEXDocument, IH-bare-id). The editor occasionally hot-swaps its
    // CAEXDocument wrapper around the same file (see IsAlreadyRebuilt's
    // OriginID-fallback), and a reference-keyed cache would silently drop
    // pending edits on every hot-swap because the new wrapper instance
    // never matched. OriginID survives the swap.
    private readonly Dictionary<(string originId, string ihId), string> _pendingCache = new();

    // B25: changes that were not applied when a file was closed, kept on disk
    private readonly PendingStore _pendingStore = PendingStore.Default;

    // OriginID names the authoring TOOL (same GUID in every editor-saved file);
    // suffix the document's own FileName so two showcase files never share a
    // cache identity.
    private static string OriginIdOf(CAEXDocument? doc) =>
        (doc?.CAEXFile?.SourceDocumentInformation?.FirstOrDefault()?.OriginID ?? "")
        + "|" + (doc?.CAEXFile?.FileName ?? "");

    public FpbPlugin()
    {
        InitializeComponent();
        DisplayName = "AMLFPBjs";
        IsReactive = true;

        // Restore persistent settings before logging is wired up — the verbose
        // toggle wants to influence what we log during startup itself.
        _settings = PluginSettings.Load();
        PluginLog.DebugEnabled = _settings.DebugLogging;

        PluginLog.Init();
        PluginLog.OnLine += OnDiagnosticsLine;

        // An exception of the plugin that no handler caught must not end the
        // editor (016f E3, T19): it goes to the log and the status line.
        PluginSafetyNet.Attach(Dispatcher, ReportUnhandled);
        var asmVersion = typeof(FpbPlugin).Assembly.GetName().Version?.ToString(3) ?? "?";
        PluginLog.Info($"Plugin v{asmVersion} constructing. Log file: {PluginLog.FilePath}");
        PluginLog.Debug($"Settings file: {PluginSettings.FilePath} (debug={_settings.DebugLogging})");

        // B.3 startup self-test — log a compact compatibility report so any
        // silent API drift in the editor or Aml.Engine shows up at startup
        // instead of when the affected feature is first triggered.
        try
        {
            _compatResults = ApiCompatCheck.Run();
            foreach (var line in ApiCompatCheck.FormatReport(_compatResults).Split('\n'))
                if (!string.IsNullOrWhiteSpace(line)) PluginLog.Info(line.TrimEnd());
        }
        catch (Exception ex)
        {
            PluginLog.Error("ApiCompatCheck threw at startup", ex);
            _compatResults = new List<ApiCompatCheck.CheckResult>();
        }

        // Eager-compile the OCL rule set at startup so the first validation pass
        // does not pay the parse/compile latency — important for the smoothness
        // of the live demo. Failures surface in the startup log next to the
        // ApiCompatCheck banner.
        try
        {
            if (Validation.Vdi3682OclRuleSet.EnsureCompiled())
                PluginLog.Info("OCL rule set: compiled OK at startup.");
            else
                PluginLog.Error("OCL rule set: compile FAILED at startup. "
                    + "The structural validator stays available; the OCL pass will "
                    + "report a single warning until the cause is resolved. "
                    + $"Cause: {Validation.Vdi3682OclRuleSet.CompileError?.Message}");
        }
        catch (Exception ex)
        {
            PluginLog.Error("OCL EnsureCompiled threw at startup", ex);
        }

        // New Process and Import FPB.js are not on the editor toolbar. It shows the
        // commands of one plugin at a time, so with AMLPetriNet loaded it put the
        // Petri net commands into this tab, and otherwise the commands appeared
        // twice. They live in each viewer's Process menu and, while there is no
        // FPD hierarchy yet, in the empty placeholder.
        _newProcessCommand = new RelayCommand<object>(p => ExecuteNewProcess(p), p => CanExecuteNewProcess(p));
        _importCommand = new RelayCommand<object>(p => ExecuteImport(p), p => CanExecuteImport(p));
        PlaceholderNewProcessButton.Command = _newProcessCommand;
        PlaceholderImportButton.Command = _importCommand;

        Loaded += (_, __) =>
        {
            if (LogFilePathLabel != null)
                LogFilePathLabel.Text = "→ " + PluginLog.FilePath;
            if (DebugToggle != null)               DebugToggle.IsChecked               = PluginLog.DebugEnabled;
            if (AutoSaveToggle != null)            AutoSaveToggle.IsChecked            = _settings.AutoSaveAfterUpdate;
            if (ConfirmLargeUpdatesToggle != null) ConfirmLargeUpdatesToggle.IsChecked = _settings.ConfirmLargeUpdates;
            if (SafetyThresholdInput != null)      SafetyThresholdInput.Text           = _settings.UpdateSafetyThreshold.ToString();

            // B.4 — re-run the compatibility checks now that the main window's
            // DataContext is reliably populated, then refresh the banner. The
            // constructor-time run logs the early state; this is the one whose
            // result the user sees.
            try
            {
                _compatResults = ApiCompatCheck.Run();
                foreach (var line in ApiCompatCheck.FormatReport(_compatResults).Split('\n'))
                    if (!string.IsNullOrWhiteSpace(line)) PluginLog.Debug(line.TrimEnd());
            }
            catch (Exception ex) { PluginLog.Error("ApiCompatCheck (Loaded) threw", ex); }
            UpdateCompatibilityBanner();
            UpdateEditionLine();

            // Re-subscribe to the diagnostics stream — Unloaded detaches us
            // (and undock/redock fires both Unloaded and Loaded on the same view).
            PluginLog.OnLine -= OnDiagnosticsLine;  // defensive: avoid double-add
            PluginLog.OnLine += OnDiagnosticsLine;

            // Lazy document recovery. Two scenarios that the editor does NOT
            // signal with another DocumentLoaded callback, leaving the plugin
            // stuck on the empty placeholder until the user re-opens the file:
            //   1) Editor restart while a document was open (session restore).
            //   2) Undock + redock of the plugin view, which tears down the
            //      view hierarchy via Unloaded and rebuilds it via Loaded.
            EnsureCurrentDocumentBound();
        };
        Unloaded += (_, __) =>
        {
            // WPF fires Loaded/Unloaded on every visual-tree reparent — that
            // includes when the editor switches its own active tab or just
            // resizes panels. Disposing the IhViews here was triggering an
            // endless rebuild cycle (Unloaded → DisposeAll → Loaded → discover
            // → Rebuild → state accumulates in FPB.JS). Real teardown happens
            // in ApplicationClose / DocumentUnLoaded, so leave the IH views
            // alone here; just detach the diagnostics subscription.
            PluginLog.Debug("Plugin Unloaded — keeping IH views (real teardown is in ApplicationClose/DocumentUnLoaded).");
            PluginLog.OnLine -= OnDiagnosticsLine;
        };
    }

    // ── Plugin identity ─────────────────────────────────────────────────

    public override string PackageName => "Aml.Editor.Plugin.FPB";
    public override DockPositionEnum InitialDockPosition => DockPositionEnum.DockContent;
    public override bool CanClose => true;

    // New Process and Import FPB.js, shared by every viewer's Process menu and the
    // empty placeholder, so enabling follows the document everywhere at once.
    private readonly System.Windows.Input.ICommand _newProcessCommand;
    private readonly System.Windows.Input.ICommand _importCommand;

    // ── Editor callbacks ────────────────────────────────────────────────

    public override void ChangeAMLFilePath(string amlFilePath)
    {
        base.ChangeAMLFilePath(amlFilePath);
        _currentFilePath = amlFilePath;
    }

    /// <summary>
    /// The plugin selects in the AML tree what was selected in the diagram
    /// (016f E3, V26). The editor applies it without reporting it back through
    /// ChangeSelectedObject.
    /// </summary>
    public event EventHandler<SelectionEventArgs>? Selected;

    // a selection that only goes back to where it came from is not passed on again
    private readonly SelectionEcho _selectionEcho = new();

    private void OnElementSelectedInDiagram(IhView view, CAEXObject selected)
    {
        if (!_selectionEcho.ToTree(selected.ID)) return;
        try
        {
            Selected?.Invoke(this, new ExtendedSelectionEventArgs(selected) { Select = true, Expand = true });
        }
        catch (Exception ex)
        {
            PluginLog.Error("Selecting in the AML tree failed", ex);
            return;
        }
        // the editor focuses the plugin after a selection; the keys belong to the diagram
        Dispatcher.BeginInvoke(new Action(view.FocusDiagram), System.Windows.Threading.DispatcherPriority.Input);
    }

    /// <summary>
    /// Show in the diagram what was selected in the AML tree (V26): the tab of
    /// its InstanceHierarchy, and the element on its layer.
    /// </summary>
    private void FollowEditorSelection(CAEXBasicObject selectedObject)
    {
        // whatever the tree selected, the diagram's next selection goes there again
        _selectionEcho.FromTree(null);
        InstanceHierarchyType? ih = null;
        for (var o = selectedObject; o != null; o = o.CAEXParent as CAEXBasicObject)
            if (o is InstanceHierarchyType found) { ih = found; break; }
        if (ih == null) return;
        var view = _orderedViews.FirstOrDefault(v => v.Ih != null && string.Equals(v.Ih.ID, ih.ID, StringComparison.OrdinalIgnoreCase));
        if (view == null) return;
        var tab = IhTabs.Items.OfType<TabItem>().FirstOrDefault(t => ReferenceEquals(t.Content, view));
        if (tab != null && !ReferenceEquals(IhTabs.SelectedItem, tab)) IhTabs.SelectedItem = tab;
        if (selectedObject is InstanceHierarchyType) return;
        _selectionEcho.FromTree(view.SelectFromEditor(selectedObject));
    }

    public override void ChangeSelectedObject(CAEXBasicObject selectedObject)
    {
        base.ChangeSelectedObject(selectedObject);
        var doc = selectedObject?.CAEXDocument;
        PluginLog.Debug($"ChangeSelectedObject: doc={DescribeDoc(doc)} lastPushed={DescribeDoc(_lastPushedDocument)} sameRef={ReferenceEquals(doc, _lastPushedDocument)}");

        if (doc != null && !ReferenceEquals(doc, _lastPushedDocument))
        {
            // The trees of external libraries report their selections too, with
            // objects of other documents; they are not what the viewer shows.
            if (!DocumentIdentity.IsOpenDocument(doc, _currentDocument, DocumentDiscoverer.TryFindCurrentDocument))
            {
                PluginLog.Debug($"ChangeSelectedObject: selection from another document ignored ({DescribeDoc(doc)}).");
                return;
            }
            AttachDocument(doc);
            if (_currentDocument == null) return;   // another edition: left alone
            _lastPushedDocument = doc;
            _ = RebuildTabsForDocumentAsync(doc);
        }
        else if (doc != null)
        {
            AttachDocument(doc);
            if (_currentDocument == null) return;
            try { if (selectedObject != null) FollowEditorSelection(selectedObject); }
            catch (Exception ex) { PluginLog.Error("Following the selection of the AML tree failed", ex); }
        }
        // Selection cleared (doc == null) leaves _currentDocument alone — see audit P0 #4.
    }

    private static string DescribeDoc(CAEXDocument? doc)
    {
        if (doc == null) return "<null>";
        var hash = doc.GetHashCode().ToString("X8");
        var source = doc.CAEXFile?.SourceDocumentInformation?.FirstOrDefault();
        var origin = source?.OriginID ?? "<no-origin>";
        return $"hash={hash},origin={origin}";
    }

    /// <summary>
    /// Make sure the viewer is wired up to whatever document the editor has
    /// open right now, even when no INotifyAMLDocumentLoad callback fires.
    /// Called on every Loaded, so safe to invoke when nothing needs doing.
    ///
    /// Deferred to Dispatcher background priority so a doc-open in progress
    /// finishes loading first — otherwise reflecting onto MainWindow.DataContext
    /// while the editor is mid-load can crash Aml.Engine (it isn't thread-safe).
    /// </summary>
    private void EnsureCurrentDocumentBound()
    {
        // Case A: we still hold a document reference but Unloaded tore the IH
        // views down. Rebuild against the same document we already know.
        if (_currentDocument != null && _ihViews.Count == 0)
        {
            PluginLog.Debug("Loaded: existing document but no IH tabs — rebuilding.");
            _lastPushedDocument = null;  // force RebuildTabsForDocumentAsync to act
            _lastFullyRebuilt = null;
            _ = RebuildTabsForDocumentAsync(_currentDocument);
            return;
        }

        // Case B: cold start (editor restart, fresh plugin construction) but
        // the editor already has a document open. The DocumentLoaded event
        // fired before our subscription existed; ask the editor's own
        // view-model via reflection. Defer to background priority so the
        // editor finishes any in-flight doc load before we poke its viewmodel.
        if (_currentDocument == null)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_currentDocument != null) return; // DocumentLoaded raced in — abort discovery.
                var doc = DocumentDiscoverer.TryFindCurrentDocument();
                if (doc == null) return;
                if (_currentDocument != null) return; // double-check after the async reflection call.

                PluginLog.Info("Discovered an already-open AML document on mount — binding viewer.");
                AttachDocument(doc);
                if (_currentDocument == null) return;   // another edition: left alone
                _lastPushedDocument = doc;
                _ = RebuildTabsForDocumentAsync(doc);
            }), System.Windows.Threading.DispatcherPriority.Background);
            return;
        }
    }

    // ── INotifyAMLDocumentLoad ──────────────────────────────────────────

    public event EventHandler<CAEXDocument>? IsDocumentLoaded;

    public void DocumentLoaded(CAEXDocument document)
    {
        PluginLog.Debug($"DocumentLoaded: doc={DescribeDoc(document)} lastPushed={DescribeDoc(_lastPushedDocument)} sameRef={ReferenceEquals(document, _lastPushedDocument)}");
        if (document == null) { DocumentUnLoaded(); return; }
        AttachDocument(document);
        if (_currentDocument == null) return;   // another edition: left alone
        if (!ReferenceEquals(document, _lastPushedDocument))
        {
            _lastPushedDocument = document;
            _ = RebuildTabsForDocumentAsync(document);
        }
        // DO NOT invoke IsDocumentLoaded here — the editor subscribes to that
        // event and reacts by calling DocumentLoaded() again, which would feed
        // itself in an infinite loop (40 calls/sec observed in v0.6.4). The
        // event is part of the INotifyAMLDocumentLoad contract for OTHER
        // subscribers (e.g. nested plugins), not for the editor itself.
    }

    public void DocumentUnLoaded()
    {
        // B25: the editor has unloaded the document already (another file opens,
        // or the editor closes), so changes of the diagram that are not applied
        // can no longer go into it. Keep them on disk; the tab offers them when
        // the same file is opened again.
        foreach (var view in _orderedViews)
        {
            try
            {
                var entry = view.PendingEntryNow();
                if (entry == null) continue;
                _pendingStore.Save(entry);
                PluginLog.Info($"[{view.IhLabel}] Kept diagram changes that were not applied for '{entry.FileName}'.");
            }
            catch (Exception ex) { PluginLog.Error("Keeping diagram changes that were not applied failed", ex); }
        }

        // Document is closing for real — drop any pending-snapshot cache entries
        // tied to it. (Undock/redock goes through DisposeAllIhViews directly and
        // KEEPS the cache, so this method must only nuke truly-closed documents.)
        if (_currentDocument != null)
        {
            var originId = OriginIdOf(_currentDocument);
            var toRemove = _pendingCache.Keys.Where(k => k.originId == originId).ToList();
            foreach (var k in toRemove) _pendingCache.Remove(k);
        }

        // Cancel any rebuild still awaiting WebView2 init: bump the token so its
        // continuation bails instead of adding tabs for a now-closed document.
        _rebuildGeneration++;
        DisposeAllIhViews();
        _currentDocument = null;
        _currentFilePath = null;
        _lastPushedDocument = null;
        _lastFullyRebuilt = null;
        _refusedDocument = null;
        _edition = null;
        UpdateEditionLine();
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
    }

    /// <summary>
    /// The one way a document enters the plugin: DocumentLoaded, the selection of the
    /// AML tree and the lookup on mount all call this. Only AutomationML Edition 2 is
    /// worked with, and Edition 1 as before; a document of another edition is left
    /// alone, as if none were open: no reference is kept, so every command that needs
    /// a document is off, and whatever ran on the previous document is stopped.
    /// </summary>
    private void AttachDocument(CAEXDocument document)
    {
        var edition = AmlEditions.Of(document);
        if (edition.Edition == AmlEdition.Other)
        {
            if (ReferenceEquals(document, _refusedDocument)) return;
            // Stops what runs on the previous document: tabs, pending changes, rebuilds.
            DocumentUnLoaded();
            _edition = edition;
            _refusedDocument = document;
            PluginLog.Warn($"The open document is written for {edition.Describe()}; AMLFPBjs works with AutomationML Edition 2 only and leaves it alone.");
            NoIhPlaceholder.Visibility = Visibility.Visible;
            UpdateEditionLine();
            return;
        }
        _refusedDocument = null;
        _edition = edition;
        _currentDocument = document;
        UpdateEditionLine();
    }

    /// <summary>The line at the top of the view (EditionBand, EditionText in the XAML).</summary>
    private void UpdateEditionLine()
    {
        if (EditionBand == null || EditionText == null) return;
        var e = _edition;
        EditionBand.Visibility = e == null ? Visibility.Collapsed : Visibility.Visible;
        if (e == null) return;
        var other = e.Edition == AmlEdition.Other;
        var name = e.Standard ?? "CAEX " + e.CaexVersion;
        EditionText.Text = e.Edition switch
        {
            AmlEdition.Edition2 => L.T("AutomationML Edition 2 ({0})", name),
            AmlEdition.Edition1 => L.T("AutomationML Edition 1 (CAEX {0})", e.CaexVersion),
            _ => L.T("This document is written for {0}. AMLFPBjs works with AutomationML Edition 2 (CAEX 3.0, AutomationML 2.10) only and leaves it alone.", name),
        };
        EditionBand.Background = other
            ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0xF4, 0xCE))
            : System.Windows.Media.Brushes.Transparent;
        if (other) EditionText.Foreground = System.Windows.Media.Brushes.Black;
        else EditionText.SetResourceReference(TextBlock.ForegroundProperty, "MahApps.Brushes.Gray2");
        EditionText.FontSize = other ? 12 : 11;
    }

    /// <summary>
    /// Not always the end: the editor also sends it when a plugin makes it open
    /// another document, and loads that one next (UnloadFile with
    /// closeApplication in the decompiled editor 6.4.3.5). Tearing down there
    /// left the viewer without tabs when the same file was opened again (the
    /// rebuild took it for rendered already), and the log closed for the rest
    /// of the session. So the viewer is emptied as for a closed document and
    /// the log stays open; it flushes every line, so a real exit loses nothing.
    /// </summary>
    public void ApplicationClose()
    {
        PluginLog.Debug("ApplicationClose: emptying the viewer (also sent before the editor opens another document).");
        DocumentUnLoaded();
    }

    private void ReportUnhandled(Exception ex)
    {
        PluginLog.Error("Unhandled exception in the plugin, caught by its safety net", ex);
        if (IhTabs.SelectedItem is TabItem { Content: IhView view })
            view.ShowStatus(L.T("Something in the plugin went wrong: {0} Details are in the log.", ex.Message));
    }

    // ── ISupportsThemes ─────────────────────────────────────────────────

    /// <summary>
    /// The editor saved the document (016f E3, V23). A tab with diagram changes
    /// that are not applied says that the file was saved without them.
    /// </summary>
    public void DocumentSaved(string savedToFile)
    {
        foreach (var view in _orderedViews)
        {
            try
            {
                if (view.HasPendingSnapshot) view.ShowStatus(SaveFlow.SavedWithoutPendingText(view.IhLabel));
            }
            catch (Exception ex) { PluginLog.Error("Reporting the save of the editor failed", ex); }
        }
    }

    public void OnThemeChanged(ApplicationTheme theme)
    {
        _activeTheme = theme.ToString().Contains("Dark", StringComparison.OrdinalIgnoreCase)
            ? "dark" : "light";
        foreach (var view in _orderedViews)
        {
            try { view.SendTheme(_activeTheme); }
            catch (Exception ex) { PluginLog.Error("Theme push failed", ex); }
        }
    }

    // ── Multi-tab orchestration ─────────────────────────────────────────

    private async Task RebuildTabsForDocumentAsync(CAEXDocument doc)
    {
        // Dedup by reference AND by SourceDocumentInformation OriginID because
        // the editor occasionally hands the plugin two different CAEXDocument
        // wrappers around the same underlying XML.
        if (IsAlreadyRebuilt(doc))
        {
            PluginLog.Debug($"Rebuild skipped — already rendered: {DescribeDoc(doc)}");
            return;
        }
        // Optimistically claim ownership BEFORE running so a parallel callback
        // dedups against us. If the rebuild throws we clear the marker again
        // AND log the exception so it's visible — fire-and-forget callers
        // (DocumentLoaded, ChangeSelectedObject, ExecuteNewProcess) discard
        // the returned Task with `_ =`, which would otherwise swallow the
        // exception entirely (audit-fix #5).
        _lastFullyRebuilt = doc;
        PluginLog.Debug($"RebuildTabsForDocument running for {DescribeDoc(doc)}");
        try
        {
            await RebuildTabsForDocumentInner(doc);
        }
        catch (Exception ex)
        {
            _lastFullyRebuilt = null;
            PluginLog.Error($"RebuildTabsForDocument failed for {DescribeDoc(doc)}", ex);
            try
            {
                if (NoIhPlaceholder != null) NoIhPlaceholder.Visibility = Visibility.Visible;
            }
            catch { /* UI may be unloaded */ }
            // Deliberately NOT rethrowing — the caller is fire-and-forget by
            // design; rethrowing only feeds the unobserved-exception path.
        }
    }

    /// <summary>
    /// Reference-or-origin compare. CAEXDocument wrappers around the same
    /// file aren't always reference-equal; falling back to OriginID closes
    /// the dedup loop.
    /// </summary>
    private bool IsAlreadyRebuilt(CAEXDocument doc)
    {
        if (_lastFullyRebuilt == null) return false;
        if (ReferenceEquals(doc, _lastFullyRebuilt)) return true;
        // OriginID identifies the AUTHORING TOOL, not the document — every file
        // the AML editor ever saved carries the same GUID. Origin alone made a
        // second showcase file look "already rebuilt": its tabs never rendered
        // and Update wrote into the wrong document. Require the document's own
        // FileName to match too.
        var docOrigin = doc.CAEXFile?.SourceDocumentInformation?.FirstOrDefault()?.OriginID;
        var lastOrigin = _lastFullyRebuilt.CAEXFile?.SourceDocumentInformation?.FirstOrDefault()?.OriginID;
        if (string.IsNullOrEmpty(docOrigin) || !string.Equals(docOrigin, lastOrigin, StringComparison.Ordinal))
            return false;
        var docName = doc.CAEXFile?.FileName;
        var lastName = _lastFullyRebuilt.CAEXFile?.FileName;
        return !string.IsNullOrEmpty(docName)
            && string.Equals(docName, lastName, StringComparison.OrdinalIgnoreCase);
    }

    private async Task RebuildTabsForDocumentInner(CAEXDocument doc)
    {
        // Claim this rebuild's token AFTER the synchronous teardown below, so our
        // own DisposeAllIhViews (which does not touch the token) never trips our
        // own generation check. Any rebuild or DocumentUnLoaded that starts later
        // bumps the token and makes this run bail at its next checkpoint.
        // Capture pending snapshots from the views we're about to tear down so
        // unsaved edits survive an undock/redock. A switch to another document
        // goes through DocumentUnLoaded first, which keeps them on disk (B25).
        CapturePendingSnapshotsToCache();

        DisposeAllIhViews();

        var myGen = ++_rebuildGeneration;

        var ihs = CaexToFpbJson.FindFpdInstanceHierarchies(doc).ToList();
        if (ihs.Count == 0)
        {
            PluginLog.Info("No FPD InstanceHierarchy in this document — viewer remains empty.");
            NoIhPlaceholder.Visibility = Visibility.Visible;
            return;
        }
        NoIhPlaceholder.Visibility = Visibility.Collapsed;

        int fallbackIndex = 1;
        foreach (var ih in ihs)
        {
            // A newer rebuild (or a DocumentUnLoaded) superseded us while we were
            // awaiting a previous IH's WebView2 init — stop before adding a tab
            // that would belong to the wrong document.
            if (myGen != _rebuildGeneration)
            {
                PluginLog.Debug($"Rebuild superseded (gen {myGen} < {_rebuildGeneration}) — aborting stale tab build.");
                return;
            }

            var label = !string.IsNullOrWhiteSpace(ih.Name) ? ih.Name : L.T("InstanceHierarchy {0}", fallbackIndex++);

            var view = new IhView();
            view.UseDocumentCommands(_newProcessCommand, _importCommand);
            var tab = new TabItem
            {
                Content = view,
                FontSize = 12,  // the content as before; the header gets its own size below
            };
            UpdateTabHeader(tab, label, false);
            view.PendingChanged += (v, hasPending) => UpdateTabHeader(tab, v.IhLabel, hasPending);
            // Tab title follows IH.Name changes the user makes in the AML tree —
            // IhView raises LabelChanged after each Convert push when it notices drift.
            view.LabelChanged += (v, newLabel) => UpdateTabHeader(tab, newLabel, v.HasPendingSnapshot);
            view.ViewOnlyChanged += (_, viewOnly) => SetViewOnly(viewOnly);
            view.ElementSelected += OnElementSelectedInDiagram;

            IhTabs.Items.Add(tab);
            _orderedViews.Add(view);
            _ihViews[doc] = view; // last one for this doc — primarily for theme push lookup

            try
            {
                await view.BindAsync(doc, ih, label, _settings);

                // BindAsync awaited WebView2 init — re-check we weren't superseded
                // while it ran. If so, dispose the view we just built (its browser
                // process is live) and bail; DisposeAllIhViews already ran for the
                // newer rebuild, so this orphan view is not in _orderedViews-of-record.
                if (myGen != _rebuildGeneration)
                {
                    PluginLog.Debug($"Rebuild superseded (gen {myGen} < {_rebuildGeneration}) during BindAsync — discarding '{label}'.");
                    try { view.Dispose(); } catch { /* best effort */ }
                    return;
                }

                if (!string.IsNullOrEmpty(_activeTheme)) view.SendTheme(_activeTheme);

                // Restore any cached pending snapshot for this (OriginID, IH) pair.
                var key = (OriginIdOf(doc), NormalizeIhId(ih.ID));
                if (_pendingCache.Remove(key, out var snapshot))
                {
                    view.RestorePendingSnapshot(snapshot);
                    PluginLog.Info($"[{label}] Restored pending edits cached from before the tab rebuild.");
                }
                // B25: changes kept when this file was closed last time
                else if (_pendingStore.Find(view.FileName, view.IhId) is { } saved)
                {
                    view.OfferSavedChanges(saved, _pendingStore);
                }
            }
            catch (Exception ex)
            {
                PluginLog.Error($"Failed to initialise IhView '{label}'", ex);
            }
        }

        if (myGen != _rebuildGeneration) return;
        if (IhTabs.Items.Count > 0) IhTabs.SelectedIndex = 0;
        PluginLog.Info($"Document opened: {ihs.Count} FPD InstanceHierarchy(ies) → {ihs.Count} viewer tab(s).");
    }

    private void CapturePendingSnapshotsToCache()
    {
        foreach (var view in _orderedViews)
        {
            try
            {
                var snap = view.PeekPendingSnapshot();
                if (string.IsNullOrEmpty(snap)) continue;
                if (view.Ih == null) continue;
                var doc = view.Ih.CAEXDocument;
                if (doc == null) continue;
                _pendingCache[(OriginIdOf(doc), NormalizeIhId(view.Ih.ID))] = snap;
            }
            catch (Exception ex)
            {
                PluginLog.Error("Failed to capture pending snapshot to cache", ex);
            }
        }
    }

    private static string NormalizeIhId(string? id)
    {
        if (string.IsNullOrEmpty(id)) return string.Empty;
        if (id.Length >= 2 && id[0] == '{' && id[^1] == '}') return id.Substring(1, id.Length - 2);
        return id;
    }

    private static void UpdateTabHeader(TabItem tab, string label, bool hasPending)
    {
        // A header of its own keeps the editor's Aml.Skins TabItem style and
        // only sets the size (016f E3, V17). Pending state is signalled by a
        // leading bullet glyph in the same colour.
        tab.Header = new TextBlock { Text = hasPending ? "● " + label : label, FontSize = 12 };
    }

    private void DisposeAllIhViews()
    {
        foreach (var view in _orderedViews)
        {
            try { view.Dispose(); } catch (Exception ex) { PluginLog.Error("IhView dispose failed", ex); }
        }
        _orderedViews.Clear();
        _ihViews.Clear();
        IhTabs?.Items.Clear();
        if (NoIhPlaceholder != null) NoIhPlaceholder.Visibility = Visibility.Visible;
    }

    // ── New Process command (creates a fresh empty IH → new sub-tab) ────

    private bool CanExecuteNewProcess(object? parameter) => _currentDocument != null;

    private void ExecuteNewProcess(object? parameter)
    {
        if (_currentDocument == null)
        {
            MessageBox.Show(L.T("Open an AML document first — the new InstanceHierarchy will be added to it."),
                L.T("FPB.js — New Process"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        try
        {
            var dialog = new InputDialog(L.T("New FPD Process"),
                L.T("Process name:"),
                "NewProcess");
            if (dialog.ShowDialog() != true) return;

            var processName = string.IsNullOrWhiteSpace(dialog.Result) ? "NewProcess" : dialog.Result.Trim();
            var ihName = processName.Replace(" ", "_") + "_IH";

            var newIh = FpbJsonToCaex.CreateEmptyFpdInstanceHierarchy(_currentDocument, ihName, processName, _settings.MapperOptions(null));
            LogStatus($"Created empty InstanceHierarchy '{ihName}' with process '{processName}'. Press Ctrl+S to persist.");

            // The editor sometimes hot-swaps its CAEXDocument wrapper after our
            // in-memory mutation, leaving us with a stale `_currentDocument`
            // reference and the rebuild rendered against a doc that no longer
            // contains the new IH. Anchor on the IH's OWN document so we
            // always rebuild against the wrapper that actually carries the
            // mutation.
            var docForRebuild = newIh.CAEXDocument ?? _currentDocument;
            _currentDocument = docForRebuild;
            _lastPushedDocument = docForRebuild;

            var fpdIhList = CaexToFpbJson.FindFpdInstanceHierarchies(docForRebuild);
            PluginLog.Debug($"After CreateEmpty '{ihName}': fpdIHs={fpdIhList.Count} names: {string.Join(", ", fpdIhList.Select(ih => $"'{ih.Name}'"))}");

            // Force rebuild even if the editor's reload already triggered one
            // against the (stale) wrapper — clearing the dedup key picks up
            // the new IH regardless of who got there first.
            _lastFullyRebuilt = null;
            _ = RebuildTabsForDocumentAsync(docForRebuild);
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        }
        catch (Exception ex)
        {
            PluginLog.Error("New Process failed", ex);
            MessageBox.Show(L.T("Could not create the new InstanceHierarchy:\n\n{0}", ex.Message),
                L.T("FPB.js — New Process Error"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // ── Import command (creates a new IH → new sub-tab) ─────────────────

    private bool CanExecuteImport(object? parameter) => true;

    private void ExecuteImport(object? parameter)
    {
        try
        {
            var openDialog = new OpenFileDialog
            {
                Filter = L.T("FPB.js JSON") + " (*.json)|*.json|" + L.T("All files") + " (*.*)|*.*",
                DefaultExt = ".json",
            };
            if (openDialog.ShowDialog() != true) return;

            var jsonString = File.ReadAllText(openDialog.FileName, System.Text.Encoding.UTF8);

            if (_currentDocument != null)
            {
                var importResult = FpbJsonToCaex.ImportInto(_currentDocument, jsonString, _settings.MapperOptions(null));
                LogStatus($"Imported '{Path.GetFileName(openDialog.FileName)}' as a new InstanceHierarchy. " +
                          "Press Ctrl+S in the editor to persist.");
                foreach (var w in importResult.Warnings) PluginLog.Warn(w);
                // Anchor on the importer's returned doc reference so a later
                // editor wrapper-swap doesn't strand the rebuild.
                var docForRebuild = importResult.Value ?? _currentDocument;
                _currentDocument = docForRebuild;
                _lastPushedDocument = docForRebuild;
                _lastFullyRebuilt = null;
                _ = RebuildTabsForDocumentAsync(docForRebuild);
            }
            else
            {
                var convertResult = FpbJsonToCaex.Convert(jsonString, _settings.MapperOptions(null));
                var saveDialog = new SaveFileDialog
                {
                    Filter = "AutomationML (*.aml)|*.aml|" + L.T("All files") + " (*.*)|*.*",
                    DefaultExt = ".aml",
                    FileName = Path.GetFileNameWithoutExtension(openDialog.FileName) + ".aml",
                };
                if (saveDialog.ShowDialog() != true) return;
                convertResult.Value.SaveToFile(saveDialog.FileName, true);
                LogStatus($"Imported into new file: {saveDialog.FileName}. Open it in the editor to view.");
                foreach (var w in convertResult.Warnings) PluginLog.Warn(w);
            }
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        }
        catch (Exception ex)
        {
            PluginLog.Error("Import failed", ex);
            MessageBox.Show(L.T("Import failed:\n\n{0}", ex.Message), L.T("FPB.js Import Error"),
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // ── Status logging ──────────────────────────────────────────────────

    private void LogStatus(string message) => PluginLog.Info(message);

    private void OnDiagnosticsLine(string line)
    {
        if (StatusLog == null) return;
        try
        {
            if (Dispatcher.CheckAccess()) AppendCapped(line);
            else Dispatcher.BeginInvoke(new Action(() => AppendCapped(line)));
        }
        catch { /* during teardown the textbox may be gone */ }
    }

    private void AppendCapped(string line)
    {
        var current = StatusLog.Text ?? string.Empty;
        int newlines = 0, idx = -1;
        while ((idx = current.IndexOf('\n', idx + 1)) >= 0)
        {
            newlines++;
            if (newlines >= MaxStatusLogLines) break;
        }
        if (newlines >= MaxStatusLogLines)
        {
            int cut = 0, seen = 0;
            for (int i = 0; i < current.Length && seen < MaxStatusLogLines - 1; i++)
            {
                if (current[i] == '\n') { seen++; cut = i + 1; }
            }
            current = current.Substring(0, cut);
        }
        StatusLog.Text = line + "\n" + current;
    }

    // ── Diagnostics controls ────────────────────────────────────────────

    private void DebugToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (DebugToggle == null) return;
        var on = DebugToggle.IsChecked == true;
        PluginLog.DebugEnabled = on;
        if (_settings.DebugLogging != on)
        {
            _settings.DebugLogging = on;
            _settings.Save();
        }
    }

    /// <summary>View only for all viewer tabs, remembered in the settings.</summary>
    private void SetViewOnly(bool viewOnly)
    {
        if (_settings.ViewOnly != viewOnly)
        {
            _settings.ViewOnly = viewOnly;
            _settings.Save();
        }
        foreach (var view in _orderedViews)
        {
            try { view.ApplyViewOnly(viewOnly); }
            catch (Exception ex) { PluginLog.Error("View only could not be applied to a tab", ex); }
        }
        LogStatus(viewOnly
            ? "View only: the diagrams take no edits. Click View only again to edit."
            : "Editing: the diagrams take edits again.");
    }

    private void AutoSaveToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (AutoSaveToggle == null) return;
        var on = AutoSaveToggle.IsChecked == true;
        if (_settings.AutoSaveAfterUpdate != on)
        {
            _settings.AutoSaveAfterUpdate = on;
            _settings.Save();
        }
    }

    private void UpdateCompatibilityBanner()
    {
        if (CompatBanner == null || CompatBannerText == null) return;
        if (_compatResults.Count == 0)
        {
            CompatBanner.Visibility = Visibility.Collapsed;
            return;
        }
        var failed = _compatResults.Count(r => !r.Ok);
        if (failed == 0)
        {
            CompatBanner.Visibility = Visibility.Collapsed;
            return;
        }
        CompatBanner.Visibility = Visibility.Visible;
        CompatBannerText.Text = L.T("⚠ Editor API compatibility: {0} of {1} checks failed", failed, _compatResults.Count);
        var failedDetails = string.Join("\n",
            _compatResults.Where(r => !r.Ok).Select(r => $"• {r.Name}: {r.Detail}"));
        // the names and details of the checks stay English: they are for the support
        CompatBanner.ToolTip = L.T("Startup self-test results:") + "\n" + failedDetails +
            "\n\n" + L.T("Plugin falls back to manual workflow where possible. Open the log for full output.");
    }

    private void ConfirmLargeUpdatesToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (ConfirmLargeUpdatesToggle == null) return;
        var on = ConfirmLargeUpdatesToggle.IsChecked == true;
        if (_settings.ConfirmLargeUpdates != on)
        {
            _settings.ConfirmLargeUpdates = on;
            _settings.Save();
        }
    }

    private void SafetyThresholdInput_LostFocus(object sender, RoutedEventArgs e)
        => CommitSafetyThreshold();

    private void SafetyThresholdInput_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter)
        {
            CommitSafetyThreshold();
            // Keep focus on a non-textbox so subsequent enter presses don't re-fire.
            ConfirmLargeUpdatesToggle?.Focus();
            e.Handled = true;
        }
    }

    private void CommitSafetyThreshold()
    {
        if (SafetyThresholdInput == null) return;
        if (int.TryParse(SafetyThresholdInput.Text, out var value) && value >= 0)
        {
            if (_settings.UpdateSafetyThreshold != value)
            {
                _settings.UpdateSafetyThreshold = value;
                _settings.Save();
            }
        }
        else
        {
            // Invalid input — revert displayed value to the persisted setting so
            // the user doesn't see e.g. "abc" linger in the box.
            SafetyThresholdInput.Text = _settings.UpdateSafetyThreshold.ToString();
        }
    }

    private void LibrariesButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            // the open document, unless the plugin leaves it alone (edition) or only shows it
            var document = _settings.ViewOnly ? null : _currentDocument;
            var dialog = new Views.LibrariesDialog(_settings.Libraries, document, () =>
            {
                // IDs changed: build the process views again; pending edits are kept
                _lastFullyRebuilt = null;
                if (_currentDocument != null) _ = RebuildTabsForDocumentAsync(_currentDocument);
            })
            { Owner = Window.GetWindow(this) };
            // the settings follow what the open document took, also on Cancel
            if (dialog.ShowDialog() == true || dialog.AppliedToDocument)
            {
                _settings.SetLibraries(dialog.Locations);
                _settings.Save();
                PluginLog.Info($"Library locations: {dialog.Locations.AmlBase} | {dialog.Locations.ObjectReferences} | {dialog.Locations.DiagramInterchange}");
            }
        }
        catch (Exception ex)
        {
            PluginLog.Error("The libraries dialog failed", ex);
        }
    }

    private void OpenLogFolderButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dir = PluginLog.LogDirectory;
            if (!System.IO.Directory.Exists(dir)) System.IO.Directory.CreateDirectory(dir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = dir,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            PluginLog.Error("Failed to open log folder", ex);
        }
    }
}
