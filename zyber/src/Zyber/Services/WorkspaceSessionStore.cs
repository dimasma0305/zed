using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Zyber.Services;

public sealed record SessionBuffer(Guid Id, string? Path, string? RecoveryText, bool Dirty, string? Fingerprint, int CodePage, bool ByteOrderMark, int Caret, double Scroll);
public sealed record SessionLayout(double Width, double Height, bool Maximized, double LeftWidth, double RightWidth, string RightPanel, double TerminalHeight, bool TerminalVisible);
public sealed record WorkspaceSession(string? Folder, IReadOnlyList<SessionBuffer> Buffers, int ActiveBuffer, SessionLayout? Layout);

public sealed class WorkspaceSessionStore : IDisposable
{
    private sealed record StoredBuffer(Guid Id, string? Path, string? RecoveryFile, bool Dirty, string? Fingerprint, int CodePage, bool ByteOrderMark, int Caret, double Scroll);
    private sealed record Manifest(int Version, string? Folder, IReadOnlyList<StoredBuffer> Buffers, int ActiveBuffer, SessionLayout? Layout);
    private readonly string directory;
    private readonly string recoveryDirectory;
    private readonly FileStream lease;
    private readonly SemaphoreSlim writes = new(1, 1);
    private readonly Dictionary<Guid, (string Hash, string File)> cached = [];
    private string? manifestFingerprint;
    private bool loaded;
    private bool disposed;
    public static string DefaultDirectory => Path.Combine(Path.GetDirectoryName(RecentProjects.DefaultStoragePath)!, "session");
    public string? CleanupWarning { get; private set; }
    private string ManifestPath => Path.Combine(directory, "workspace.json");

    public WorkspaceSessionStore(string directory)
    {
        this.directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(this.directory);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(this.directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try { lease = new FileStream(Path.Combine(this.directory, "writer.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException exception) { throw new IOException("Another Zyber instance owns session recovery, or its lock cannot be opened. This window will use normal save prompts.", exception); }
        recoveryDirectory = Path.Combine(this.directory, "buffers");
        try { Directory.CreateDirectory(recoveryDirectory); }
        catch { lease.Dispose(); throw; }
    }

    public async Task<WorkspaceSession?> ReadAsync(CancellationToken cancellationToken = default)
    {
        if (disposed) throw new ObjectDisposedException(nameof(WorkspaceSessionStore));
        if (!File.Exists(ManifestPath)) { loaded = true; return null; }
        var snapshot = await TextFileStore.ReadAsync(ManifestPath, cancellationToken);
        Manifest manifest;
        try { manifest = JsonSerializer.Deserialize<Manifest>(snapshot.Text) ?? throw new JsonException("Empty session."); }
        catch (JsonException exception) { throw new IOException("The session manifest is damaged. Recovery files have been preserved.", exception); }
        if (manifest.Version != 1 || manifest.Buffers is null || manifest.Buffers.Count > 512)
            throw new IOException("This session has an unsupported version or too many buffers. Recovery files have been preserved.");
        ValidatePath(manifest.Folder);
        List<SessionBuffer> buffers = [];
        var identifiers = new HashSet<Guid>();
        long totalBytes = 0;
        foreach (var buffer in manifest.Buffers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (buffer is null || buffer.Id == Guid.Empty || !identifiers.Add(buffer.Id)) throw new IOException("Invalid or duplicate session buffer.");
            ValidatePath(buffer.Path);
            if (buffer.Fingerprint is not null && (buffer.Fingerprint.Length != 64 || !buffer.Fingerprint.All(Uri.IsHexDigit))) throw new IOException("Invalid session file fingerprint.");
            GetEncoding(buffer.CodePage, buffer.ByteOrderMark);
            string? text = null;
            if (buffer.RecoveryFile is not null)
            {
                if (!ValidRecoveryName(buffer.RecoveryFile)) throw new IOException("Invalid recovery file name.");
                var path = Path.Combine(recoveryDirectory, buffer.RecoveryFile);
                if (new FileInfo(path).LinkTarget is not null) throw new IOException("Recovery files must not be symbolic links.");
                // Recovery text is verbatim UTF-8: an initial U+FEFF or a pasted NUL is content.
                text = new UTF8Encoding(false, true).GetString(await TextFileStore.ReadBytesAsync(path, cancellationToken));
                totalBytes += Encoding.UTF8.GetByteCount(text);
                if (totalBytes > 128L * 1024 * 1024) throw new IOException("Session recovery exceeds 128 MiB.");
                cached[buffer.Id] = (Hash(text), buffer.RecoveryFile);
            }
            if ((buffer.Dirty || buffer.Path is null) && text is null) throw new IOException("A recovery buffer is missing. The original session has been preserved.");
            buffers.Add(new(buffer.Id, buffer.Path, text, buffer.Dirty, buffer.Fingerprint, buffer.CodePage, buffer.ByteOrderMark, buffer.Caret, buffer.Scroll));
        }
        manifestFingerprint = snapshot.Fingerprint;
        loaded = true;
        return new(manifest.Folder, buffers, manifest.ActiveBuffer, manifest.Layout);
    }

    public async Task WriteAsync(WorkspaceSession session)
    {
        if (!loaded || disposed) throw new InvalidOperationException("Read the session successfully before saving it.");
        await writes.WaitAsync();
        try
        {
            if (session.Buffers.Count > 512) throw new IOException("Session recovery supports up to 512 buffers.");
            List<StoredBuffer> buffers = [];
            Dictionary<Guid, (string Hash, string File)> next = [];
            long totalBytes = 0;
            var identifiers = new HashSet<Guid>();
            ValidatePath(session.Folder);
            foreach (var buffer in session.Buffers)
            {
                if (buffer.Id == Guid.Empty || !identifiers.Add(buffer.Id)) throw new IOException("Invalid or duplicate recovery buffer.");
                ValidatePath(buffer.Path);
                GetEncoding(buffer.CodePage, buffer.ByteOrderMark);
                if ((buffer.Dirty || buffer.Path is null) && buffer.RecoveryText is null) throw new IOException("Unsaved text must be included in session recovery.");
                string? recoveryFile = null;
                if (buffer.RecoveryText is string text)
                {
                    totalBytes += Encoding.UTF8.GetByteCount(text);
                    if (totalBytes > 128L * 1024 * 1024) throw new IOException("Session recovery exceeds 128 MiB. Save some buffers before closing.");
                    var hash = Hash(text);
                    if (cached.TryGetValue(buffer.Id, out var previous) && previous.Hash == hash && new FileInfo(Path.Combine(recoveryDirectory, previous.File)).LinkTarget is null && await TextFileStore.FingerprintAsync(Path.Combine(recoveryDirectory, previous.File)) == hash)
                        recoveryFile = previous.File;
                    else
                    {
                        recoveryFile = Guid.NewGuid().ToString("N") + ".txt";
                        await TextFileStore.WriteAsync(Path.Combine(recoveryDirectory, recoveryFile), text, new UTF8Encoding(false, true), null);
                    }
                    next.Add(buffer.Id, (hash, recoveryFile));
                }
                buffers.Add(new(buffer.Id, buffer.Path, recoveryFile, buffer.Dirty, buffer.Fingerprint, buffer.CodePage, buffer.ByteOrderMark, buffer.Caret, buffer.Scroll));
            }
            var manifest = new Manifest(1, session.Folder, buffers, session.ActiveBuffer, session.Layout);
            manifestFingerprint = await TextFileStore.WriteAsync(ManifestPath, JsonSerializer.Serialize(manifest), new UTF8Encoding(false, true), manifestFingerprint);
            cached.Clear();
            foreach (var pair in next) cached.Add(pair.Key, pair.Value);
            // The manifest is the commit point. Never remove recovery text it still references.
            var keep = next.Values.Select(value => value.File).ToHashSet(StringComparer.Ordinal);
            CleanupWarning = null;
            try
            {
                foreach (var file in Directory.EnumerateFiles(recoveryDirectory, "*.txt"))
                {
                    if (!ValidRecoveryName(Path.GetFileName(file)) || keep.Contains(Path.GetFileName(file))) continue;
                    File.Delete(file);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            { CleanupWarning = "Session saved; old recovery files could not be removed: " + exception.Message; }
        }
        finally { writes.Release(); }
    }

    public static Encoding GetEncoding(int codePage, bool byteOrderMark) => codePage switch
    {
        65001 => new UTF8Encoding(byteOrderMark, true),
        1200 => new UnicodeEncoding(false, byteOrderMark, true),
        1201 => new UnicodeEncoding(true, byteOrderMark, true),
        _ => throw new IOException("Unsupported recovery text encoding.")
    };
    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private static bool ValidRecoveryName(string name) => name.Length == 36 && name.EndsWith(".txt", StringComparison.Ordinal) && Guid.TryParseExact(name[..32], "N", out _);
    private static void ValidatePath(string? path) { if (path is not null && !Path.IsPathFullyQualified(path)) throw new IOException("Session paths must be absolute."); }
    public void Dispose() { if (disposed) return; disposed = true; lease.Dispose(); }
}
