using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia.Threading;
using AvaloniaEdit;
using Zyber.Models;

namespace Zyber.Services;

public sealed class WorkspaceRecovery(MainWindow window, TextEditor editor, string directory) : IAsyncDisposable
{
    private readonly Dictionary<EditorTab, Guid> documents = [];
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly SemaphoreSlim writes = new(1, 1);
    private WorkspaceSessionStore? store;
    private bool tracking;
    private bool initialized;
    private bool disposed;
    private long revision;
    private long savedRevision = -1;
    public bool Available => store is not null && tracking && !disposed;
    public string? LastError { get; private set; }

    public async Task InitializeAsync()
    {
        if (initialized) return;
        initialized = true;
        List<string> warnings = [];
        try
        {
            store = new WorkspaceSessionStore(directory);
            var session = await store.ReadAsync();
            if (session is not null)
            {
                if (session.Folder is string folder)
                {
                    try { await window.OpenFolderAsync(folder); }
                    catch (Exception exception) when (Expected(exception)) { warnings.Add("Project could not be reopened: " + exception.Message); }
                }
                EditorTab? selected = null;
                for (var index = 0; index < session.Buffers.Count; index++)
                {
                    var buffer = session.Buffers[index];
                    EditorTab tab;
                    if (buffer.RecoveryText is string recovered)
                    {
                        var encoding = WorkspaceSessionStore.GetEncoding(buffer.CodePage, buffer.ByteOrderMark);
                        tab = buffer.Path is null ? new EditorTab() : new EditorTab(new TextFileSnapshot(buffer.Path, recovered, encoding, buffer.Fingerprint ?? ""));
                        tab.RestoreRecovery(recovered, buffer.Dirty, encoding);
                        if (buffer.Path is not null)
                        {
                            try { tab.HasExternalChanges = await TextFileStore.FingerprintAsync(buffer.Path) != buffer.Fingerprint; }
                            catch (Exception exception) when (Expected(exception)) { tab.HasExternalChanges = true; warnings.Add("Could not verify " + tab.Name + ": " + exception.Message); }
                        }
                    }
                    else
                    {
                        try { tab = new EditorTab(await TextFileStore.ReadAsync(buffer.Path!)); }
                        catch (Exception exception) when (Expected(exception)) { warnings.Add("Could not reopen " + Path.GetFileName(buffer.Path) + ": " + exception.Message); continue; }
                    }
                    tab.CaretOffset = Math.Clamp(buffer.Caret, 0, tab.Document.TextLength);
                    tab.VerticalOffset = double.IsFinite(buffer.Scroll) ? Math.Max(0, buffer.Scroll) : 0;
                    documents[tab] = buffer.Id;
                    window.State.Tabs.Add(tab);
                    if (index == session.ActiveBuffer) selected = tab;
                }
                window.State.ActiveTab = selected ?? window.State.Tabs.FirstOrDefault();
                if (session.Layout is not null) await window.RestoreSessionLayoutAsync(session.Layout);
                if (session.Buffers.Count > 0) window.State.Status = "Restored previous session";
            }
            tracking = true;
            window.State.Tabs.CollectionChanged += TabsChanged;
            window.State.PropertyChanged += StateChanged;
            editor.TextArea.Caret.PositionChanged += PositionChanged;
            timer.Tick += SaveOnTimer;
            SubscribeDocuments();
            if (warnings.Count > 0) window.State.Status = string.Join(" · ", warnings.Take(4));
        }
        catch (Exception exception) when (Expected(exception))
        {
            LastError = "Session recovery unavailable: " + exception.Message;
            window.State.Status = LastError;
            store?.Dispose(); store = null;
        }
    }

    private readonly HashSet<EditorTab> subscribed = [];
    private void SubscribeDocuments()
    {
        foreach (var tab in window.State.Tabs.OfType<EditorTab>())
        {
            documents.TryAdd(tab, Guid.NewGuid());
            if (subscribed.Add(tab)) { tab.Document.TextChanged += DocumentChanged; tab.PropertyChanged += DocumentDetailsChanged; }
        }
        foreach (var tab in subscribed.Where(tab => !window.State.Tabs.Contains(tab)).ToArray())
        {
            tab.Document.TextChanged -= DocumentChanged; tab.PropertyChanged -= DocumentDetailsChanged;
            subscribed.Remove(tab); documents.Remove(tab);
        }
    }
    private void TabsChanged(object? sender, NotifyCollectionChangedEventArgs arguments) { SubscribeDocuments(); Schedule(); }
    private void StateChanged(object? sender, PropertyChangedEventArgs arguments)
    {
        if (arguments.PropertyName is nameof(WorkspaceState.ActiveTab) or nameof(WorkspaceState.Folder) or nameof(WorkspaceState.ShowGitPanel) or nameof(WorkspaceState.ShowOutlinePanel)) Schedule();
    }
    private void DocumentDetailsChanged(object? sender, PropertyChangedEventArgs arguments)
    {
        if (arguments.PropertyName is nameof(EditorTab.FilePath) or nameof(EditorTab.IsDirty)) Schedule();
    }
    private void DocumentChanged(object? sender, EventArgs arguments) => Schedule();
    private void PositionChanged(object? sender, EventArgs arguments) => Schedule();
    private void Schedule()
    {
        revision++;
        if (Available && !timer.IsEnabled) timer.Start();
    }
    private async void SaveOnTimer(object? sender, EventArgs arguments)
    {
        timer.Stop();
        try { await FlushAsync(); }
        catch (Exception exception) when (Expected(exception))
        {
            LastError = "Session recovery could not be saved: " + exception.Message;
            window.State.Status = LastError;
        }
    }

    public async Task FlushAsync(bool force = false)
    {
        if (!Available) return;
        var capturedRevision = revision;
        if (!force && capturedRevision <= savedRevision) return;
        var tabs = window.State.Tabs.OfType<EditorTab>().ToArray();
        var buffers = tabs.Select(tab => new SessionBuffer(documents[tab], tab.FilePath,
            tab.IsDirty || tab.FilePath is null ? tab.Document.Text : null, tab.IsDirty, tab.Fingerprint,
            tab.Encoding.CodePage, tab.Encoding.Preamble.Length > 0,
            tab == window.State.ActiveDocument ? editor.CaretOffset : tab.CaretOffset,
            tab == window.State.ActiveDocument ? editor.VerticalOffset : tab.VerticalOffset)).ToArray();
        var session = new WorkspaceSession(window.State.Folder, buffers, Array.IndexOf(tabs, window.State.ActiveDocument), window.CaptureSessionLayout());
        await writes.WaitAsync();
        try
        {
            if (disposed || capturedRevision < savedRevision || !force && capturedRevision == savedRevision) return;
            await store!.WriteAsync(session);
            savedRevision = capturedRevision;
            LastError = store.CleanupWarning;
            if (LastError is not null) window.State.Status = LastError;
        }
        finally { writes.Release(); }
    }

    private static bool Expected(Exception exception) => exception is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException;
    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        timer.Stop();
        window.State.Tabs.CollectionChanged -= TabsChanged;
        window.State.PropertyChanged -= StateChanged;
        editor.TextArea.Caret.PositionChanged -= PositionChanged;
        foreach (var tab in subscribed) { tab.Document.TextChanged -= DocumentChanged; tab.PropertyChanged -= DocumentDetailsChanged; }
        await writes.WaitAsync();
        try { store?.Dispose(); store = null; }
        finally { writes.Release(); }
    }
}
