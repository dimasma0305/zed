using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using AvaloniaEdit;
using Zyber.Models;
using Zyber.Services;
using Xunit;

namespace Zyber.Tests;

public sealed class SessionTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "zyber-session-test-" + Guid.NewGuid().ToString("N"));
    private CancellationToken Cancellation => TestContext.Current.CancellationToken;
    public SessionTests() => Directory.CreateDirectory(root);
    private SessionBuffer Buffer(string text) => new(Guid.NewGuid(), Path.Combine(root, "file.txt"), text, true, new string('A', 64), 1201, true, 4, 16);

    [Fact]
    public async Task SessionRoundTripsUnsavedUnicodeEncodingAndPositions()
    {
        var directory = Path.Combine(root, "state");
        var buffer = Buffer("\uFEFFunsaved 😀 café\0\r\n");
        using (var store = new WorkspaceSessionStore(directory))
        {
            Assert.Null(await store.ReadAsync(Cancellation));
            await store.WriteAsync(new(root, [buffer], 0, new(1280, 820, false, 0, 300, "outline", 320, false)));
        }
        using var reopened = new WorkspaceSessionStore(directory);
        var restored = (await reopened.ReadAsync(Cancellation))!;
        Assert.Equal(buffer, Assert.Single(restored.Buffers));
        Assert.Equal(root, restored.Folder);
        Assert.Equal("outline", restored.Layout!.RightPanel);
        Assert.False(File.Exists(buffer.Path));
    }

    [Fact]
    public async Task FailedCheckpointPreservesThePreviousRecoveryManifestAndText()
    {
        var directory = Path.Combine(root, "state");
        using (var store = new WorkspaceSessionStore(directory))
        {
            await store.ReadAsync(Cancellation);
            var valid = Buffer("previous unsaved work");
            await store.WriteAsync(new(null, [valid], 0, null));
            var manifest = await File.ReadAllTextAsync(Path.Combine(directory, "workspace.json"), Cancellation);
            var huge = valid with { RecoveryText = new string('x', (int)TextFileStore.MaximumFileBytes + 1) };
            await Assert.ThrowsAsync<IOException>(() => store.WriteAsync(new(null, [huge], 0, null)));
            Assert.Equal(manifest, await File.ReadAllTextAsync(Path.Combine(directory, "workspace.json"), Cancellation));
        }
        using var reopened = new WorkspaceSessionStore(directory);
        Assert.Equal("previous unsaved work", Assert.Single((await reopened.ReadAsync(Cancellation))!.Buffers).RecoveryText);
    }

    [Fact]
    public async Task RecoveryRejectsCorruptManifestsAndNeverOverwritesThem()
    {
        var directory = Path.Combine(root, "state");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "workspace.json");
        await File.WriteAllTextAsync(path, "{broken", Cancellation);
        using var store = new WorkspaceSessionStore(directory);
        await Assert.ThrowsAsync<IOException>(() => store.ReadAsync(Cancellation));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.WriteAsync(new(null, [], -1, null)));
        Assert.Equal("{broken", await File.ReadAllTextAsync(path, Cancellation));
    }

    [Fact]
    public async Task SingleWriterLeaseAndChangedRecoveryFilesProtectSessionData()
    {
        var directory = Path.Combine(root, "state");
        using var store = new WorkspaceSessionStore(directory);
        Assert.Throws<IOException>(() => new WorkspaceSessionStore(directory));
        await store.ReadAsync(Cancellation);
        var buffer = Buffer("keep this text");
        var session = new WorkspaceSession(null, [buffer], 0, null);
        await store.WriteAsync(session);
        var file = Assert.Single(Directory.GetFiles(Path.Combine(directory, "buffers"), "*.txt"));
        await File.WriteAllTextAsync(file, "unexpected external edit", Cancellation);
        await store.WriteAsync(session);
        Assert.Equal("keep this text", Assert.Single((await store.ReadAsync(Cancellation))!.Buffers).RecoveryText);
        Assert.Single(Directory.GetFiles(Path.Combine(directory, "buffers"), "*.txt"));
    }

    [Fact]
    public async Task RecoveryFileReferencesCannotEscapeTheSessionDirectory()
    {
        var directory = Path.Combine(root, "state");
        using (var store = new WorkspaceSessionStore(directory))
        {
            await store.ReadAsync(Cancellation);
            await store.WriteAsync(new(null, [Buffer("private text")], 0, null));
        }
        var path = Path.Combine(directory, "workspace.json");
        var node = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(path, Cancellation))!;
        node["Buffers"]![0]!["RecoveryFile"] = "../../outside.txt";
        await File.WriteAllTextAsync(path, node.ToJsonString(), Cancellation);
        using var reopened = new WorkspaceSessionStore(directory);
        await Assert.ThrowsAsync<IOException>(() => reopened.ReadAsync(Cancellation));
    }

    [AvaloniaFact]
    public async Task ClosingAndReopeningRestoresDirtyBuffersWithoutOverwritingChangedFiles()
    {
        var path = Path.Combine(root, "file.txt");
        var directory = Path.Combine(root, "state");
        await File.WriteAllTextAsync(path, "original on disk", new UnicodeEncoding(false, true), Cancellation);
        var window = new MainWindow([], sessionDirectory: directory);
        window.Show();
        await Ready(window);
        await window.OpenDocumentAsync(path);
        var fileTab = window.State.ActiveDocument!;
        fileTab.Document.Text = "unsaved work 😀";
        var editor = window.FindControl<TextEditor>("Editor")!;
        editor.CaretOffset = 7;
        window.NewDocument();
        window.State.ActiveDocument!.Document.Text = "untitled recovery";
        await window.Recovery!.FlushAsync(true);
        window.Close();
        await Closed(window);
        Assert.Equal("original on disk", await File.ReadAllTextAsync(path, Cancellation));
        await File.WriteAllTextAsync(path, "changed outside Zyber", Cancellation);
        var reopened = new MainWindow([], sessionDirectory: directory);
        reopened.Show();
        try
        {
            await Ready(reopened);
            Assert.Equal("untitled recovery", reopened.State.ActiveDocument!.Document.Text);
            var restored = Assert.Single(reopened.State.Tabs.OfType<EditorTab>(), tab => tab.FilePath == path);
            Assert.Equal("unsaved work 😀", restored.Document.Text);
            Assert.True(restored.IsDirty);
            Assert.True(restored.HasExternalChanges);
            Assert.Equal(1200, restored.Encoding.CodePage);
            Assert.Equal(7, restored.CaretOffset);
            await Assert.ThrowsAsync<FileConflictException>(() => TextFileStore.WriteAsync(path, restored.Document.Text, restored.Encoding, restored.Fingerprint));
            Assert.Equal("changed outside Zyber", await File.ReadAllTextAsync(path, Cancellation));
        }
        finally { reopened.Close(); await Closed(reopened); }
    }

    [AvaloniaFact]
    public async Task FailedClosingCheckpointKeepsTheWindowEditableAndPreservesUnsavedWork()
    {
        var directory = Path.Combine(root, "state");
        var window = new MainWindow([], sessionDirectory: directory);
        window.Show();
        await Ready(window);
        window.State.ActiveDocument!.Document.Text = "unsaved before failure";
        await window.Recovery!.FlushAsync(true);
        var manifestPath = Path.Combine(directory, "workspace.json");
        var manifest = await File.ReadAllTextAsync(manifestPath, Cancellation);
        await File.WriteAllTextAsync(manifestPath, "external conflicting write", Cancellation);
        window.Close();
        for (var attempt = 0; attempt < 100 && !window.OwnedWindows.Any(); attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(20, Cancellation);
        }
        Assert.True(window.IsVisible);
        Assert.Equal("unsaved before failure", window.State.ActiveDocument.Document.Text);
        Assert.Equal("external conflicting write", await File.ReadAllTextAsync(manifestPath, Cancellation));
        Assert.Single(window.OwnedWindows).Close();
        Dispatcher.UIThread.RunJobs();
        await Task.Delay(20, Cancellation);
        Assert.True(((Control)window.Content!).IsEnabled);
        window.State.ActiveDocument.Document.Text = "edited after failure";
        await File.WriteAllTextAsync(manifestPath, manifest, Cancellation);
        window.Close();
        await Closed(window);
        using var store = new WorkspaceSessionStore(directory);
        Assert.Equal("edited after failure", Assert.Single((await store.ReadAsync(Cancellation))!.Buffers).RecoveryText);
    }

    private async Task Ready(MainWindow window)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            if (window.Recovery?.Available == true && window.State.Tabs.Count > 0) return;
            await Task.Delay(20, Cancellation);
        }
        Assert.Fail(window.State.Status);
    }
    private async Task Closed(MainWindow window)
    {
        for (var attempt = 0; attempt < 100 && window.IsVisible; attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(20, Cancellation);
        }
        Assert.False(window.IsVisible);
    }
    public void Dispose() => Directory.Delete(root, true);
}
