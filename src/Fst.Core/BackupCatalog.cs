using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using L = Fst.Core.Localization;

namespace Fst.Core;

public sealed record BackupFile(string Target, [property: System.Text.Json.Serialization.JsonRequired] string? Backup, string? Expected = null)
{
    public static string Fingerprint(byte[]? bytes) => bytes == null ? "missing" : Convert.ToHexString(SHA256.HashData(bytes));

    internal static string FingerprintFile(string? path)
    {
        if (path == null || !File.Exists(path))
            return "missing";
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}
public sealed record BackupPoint(string DirectoryPath, DateTime Created, BackupFile[] Files)
{
    public override string ToString()
    {
        var ids = Files.Where(f => f.Target.EndsWith(".lua", StringComparison.OrdinalIgnoreCase))
            .Select(f => Path.GetFileNameWithoutExtension(f.Target)).Distinct().Take(3);
        return $"{Created:yyyy-MM-dd HH:mm:ss}   {L.F("Files: {0}", Files.Length)}   {string.Join(", ", ids)}";
    }
    public string Preview => string.Join(Environment.NewLine, Files.Select(f =>
        (f.Backup == null ? L.T("Remove") : L.T("Restore")) + "  " + f.Target));
}

// restore.json is a description, never an authorization to write arbitrary paths.
public sealed class BackupCatalog(string root, string[] luaDirs, string[] depotDirs, string[] extraFiles, Action requireStopped, string[]? steamApps = null)
{
    private static readonly StringComparer Paths = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static InvalidDataException Invalid() => new(L.T("Backup is incomplete or does not match your current folders."));
    public int Unavailable
    {
        get; private set;
    }

    private static string Checked(string path)
    {
        if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path) || !Paths.Equals(Path.GetFullPath(path), path))
            throw Invalid();
        for (string? p = path; p != null; p = Path.GetDirectoryName(p))
            if (new FileInfo(p).LinkTarget != null || ((File.Exists(p) || Directory.Exists(p)) && File.GetAttributes(p).HasFlag(FileAttributes.ReparsePoint)))
                throw Invalid();
        return path;
    }

    private static bool Includes(string[]? folders, string? dir) =>
        folders?.Any(path => Paths.Equals(Path.TrimEndingDirectorySeparator(path), dir)) == true;

    private bool Allowed(string file)
    {
        var dir = Path.GetDirectoryName(file);
        var name = Path.GetFileName(file);
        return Includes(luaDirs, dir) && Regex.IsMatch(name, @"\A[0-9]+\.lua\z")
            || Includes(depotDirs, dir) && Regex.IsMatch(name, @"\A[0-9]+_[0-9]+\.manifest\z")
            || Includes(steamApps, dir) && Regex.IsMatch(name, @"\Aappmanifest_[0-9]+\.acf\z")
            || extraFiles.Contains(file, Paths);
    }

    private BackupPoint Read(string folder)
    {
        if (!Paths.Equals(Path.GetDirectoryName(Checked(folder)), root))
            throw Invalid();
        var plan = new FileInfo(Checked(Path.Combine(folder, "restore.json")));
        if (!plan.Exists || plan.Length > 4 * 1024 * 1024)
            throw Invalid();
        var files = JsonSerializer.Deserialize<BackupFile[]>(File.ReadAllBytes(plan.FullName), Json);
        if (files == null || files.Length is 0 or > 10000)
            throw Invalid();
        var seen = new HashSet<string>(Paths);
        foreach (var f in files)
        {
            if (f == null || !Allowed(Checked(f.Target)) || !seen.Add(f.Target) || Directory.Exists(f.Target))
                throw Invalid();
            if (f.Backup != null && (!Paths.Equals(Path.GetDirectoryName(Checked(f.Backup)), folder)
                || !Regex.IsMatch(Path.GetFileName(f.Backup), @"\A[0-9]+\.[a-zA-Z0-9]+\z") || !File.Exists(f.Backup)))
                throw Invalid();
        }
        return new(folder, plan.LastWriteTime, files);
    }

    public BackupPoint[] List()
    {
        Unavailable = 0;
        var points = new List<BackupPoint>();
        if (Directory.Exists(Checked(root)))
            foreach (var folder in Directory.EnumerateDirectories(root))
                try
                {
                    points.Add(Read(folder));
                }
                catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
                {
                    Unavailable++;
                }
        return points.OrderByDescending(p => p.Created).ToArray();
    }

    public (BackupPoint[] Points, int SelectedIndex, string Status) ListForDisplay(string? undoPath = null)
    {
        var points = List();
        if (undoPath != null)
        {
            // File timestamps can tie or be ahead of the clock. Only the returned path identifies this undo.
            var index = Array.FindIndex(points, point => Paths.Equals(point.DirectoryPath, undoPath));
            return (points, index, index >= 0
                ? L.T("Restored. To undo, restore the selected backup.")
                : L.F("Restored. Could not select the undo backup at {0}.", undoPath));
        }
        var status = L.T(points.Length > 0 ? "A backup will be made before restoring." : "No backups available.");
        if (Unavailable > 0)
            status += " " + L.F("Unavailable: {0}", Unavailable);
        return (points, points.Length > 0 ? 0 : -1, status);
    }

    // Linux game installs share configuration, keys and ownership records. Restoring an
    // older snapshot over later changes would orphan games whose Lua files remain.
    private void CheckSharedFiles(BackupPoint point)
    {
        BackupPoint[]? history = null;
        foreach (var file in point.Files.Where(f => extraFiles.Contains(f.Target, Paths)))
        {
            var expected = file.Expected;
            if (expected == null)
            {
                // Older plans only saved the state before each operation. The next
                // snapshot of this file also describes the state left by this one.
                history ??= List().Where(p => !Paths.Equals(p.DirectoryPath, point.DirectoryPath) && p.Created >= point.Created)
                    .OrderBy(p => p.Created).ToArray();
                var next = history.SelectMany(p => p.Files.Where(f => Paths.Equals(f.Target, file.Target))
                    .Select(f => (p.Created, f.Backup))).Take(2).ToArray();
                if (next.Length == 0)
                    continue;
                if (next[0].Created == point.Created || (next.Length == 2 && next[0].Created == next[1].Created))
                    throw SharedFilesChanged();
                expected = BackupFile.FingerprintFile(next[0].Backup);
            }
            if (BackupFile.FingerprintFile(file.Target) != expected)
                throw SharedFilesChanged();
        }
    }

    private static InvalidOperationException SharedFilesChanged() =>
        new(L.T("Shared game files have changed. Restore newer backups first."));

    public string Restore(BackupPoint selected)
    {
        requireStopped();
        var point = Read(selected.DirectoryPath);
        if (!point.Files.SequenceEqual(selected.Files))
            throw Invalid();
        CheckSharedFiles(point);
        var undo = Path.Combine(root, "undo-" + Guid.NewGuid().ToString("N"));
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(undo);
        else
            Directory.CreateDirectory(undo, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var before = new List<BackupFile>();
        foreach (var file in point.Files)
        {
            var copy = File.Exists(file.Target) ? Path.Combine(undo, before.Count + ".bak") : null;
            if (copy != null)
                File.Copy(file.Target, copy);
            before.Add(new(file.Target, copy, extraFiles.Contains(file.Target, Paths) ? BackupFile.FingerprintFile(file.Backup) : null));
        }
        File.WriteAllBytes(Path.Combine(undo, "restore.json"), JsonSerializer.SerializeToUtf8Bytes(before, Json));
        var written = 0;
        try
        {
            foreach (var file in point.Files)
            {
                requireStopped();
                Write(file);
                written++;
            }
        }
        catch (Exception failure)
        {
            var errors = new List<Exception>();
            while (written > 0)
                try
                {
                    Write(before[--written]);
                }
                catch (Exception e) { errors.Add(e); }
            if (errors.Count > 0)
                throw new IOException(L.F("Rollback was incomplete. Backup and diagnostics: {0}", undo), new AggregateException(errors.Prepend(failure)));
            throw;
        }
        return undo;
    }

    private static void Write(BackupFile file)
    {
        var target = Checked(file.Target);
        if (file.Backup == null)
        {
            File.Delete(target);
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temp = target + ".fst-" + Guid.NewGuid().ToString("N");
        try
        {
            File.Copy(Checked(file.Backup), temp);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(temp, target, true);
        }
        finally { File.Delete(temp); }
    }
}
