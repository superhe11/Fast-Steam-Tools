using System.Diagnostics;
using System.Text.Json;

namespace Fst.App;

public sealed record ComponentHealth(int Pid, string? SlsError, string? LumaError)
{
    public string Message => string.Join("\n", new[] { SlsError, LumaError }.OfType<string>().Select(L.T));

    public static ComponentHealth? Read()
    {
        try
        {
            if (!int.TryParse(File.ReadAllText(Path.Combine(Settings.Home, ".steam/steam.pid")).Trim(), out var pid) || pid <= 0)
                return null;
            using var steam = Process.GetProcessById(pid);
            if (steam.ProcessName != "steam")
                return null;
            var started = steam.StartTime.ToUniversalTime();
            return Inspect(pid, started, Path.Combine(Settings.Home, ".SLSsteam.log"),
                ReadCurrent(Path.Combine(Settings.Xdg("XDG_CACHE_HOME", ".cache"), "lumalinux/status.json"), started));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private static bool Current(FileInfo file, DateTime started) =>
        file.Exists && file.LinkTarget == null && file.LastWriteTimeUtc >= started.AddSeconds(-1);

    private static string ReadCurrent(string path, DateTime started)
    {
        try
        {
            var file = new FileInfo(path);
            if (!Current(file, started))
                return "";
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buffer = new byte[Math.Min(input.Length, 128 * 1024)];
            var length = input.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            return System.Text.Encoding.UTF8.GetString(buffer, 0, length);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ""; }
    }

    private enum Startup
    {
        Unknown, Loaded, Aborted
    }
    private sealed record LogSnapshot(string Path, int Pid, DateTime Started, DateTime Modified, long Length, Startup State);
    private static LogSnapshot? lastLog;

    private static Startup ReadStartup(string path, int pid, DateTime started)
    {
        try
        {
            var file = new FileInfo(path);
            if (!Current(file, started))
                return Startup.Unknown;
            // The desktop polls every two seconds. Reuse only an unchanged log for the same process.
            if (lastLog is { } cached && cached.Path == path && cached.Pid == pid && cached.Started == started
                && cached.Modified == file.LastWriteTimeUtc && cached.Length == file.Length)
                return cached.State;

            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var state = ScanStartup(input, pid);
            lastLog = new(path, pid, started, file.LastWriteTimeUtc, file.Length, state);
            return state;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return Startup.Unknown; }
    }

    private static Startup ScanStartup(Stream input, int pid)
    {
        const int block = 32 * 1024;
        // Include enough of the next block to recognize a split marker, PID or abort.
        const int overlap = 32;
        var end = input.Length;
        var buffer = new byte[Math.Min(end, block + overlap)];
        var chars = new char[buffer.Length];
        var aborted = false;
        for (var offset = end; offset > 0;)
        {
            offset = Math.Max(0, offset - block);
            input.Position = offset;
            var bytes = buffer.AsSpan(0, (int)Math.Min(end - offset, buffer.Length));
            input.ReadExactly(bytes);
            ReadOnlySpan<char> text = chars.AsSpan(0, System.Text.Encoding.UTF8.GetChars(bytes, chars));
            var marker = text.LastIndexOf("loading in steam (", StringComparison.Ordinal);
            if (marker >= 0 && !text[marker..].StartsWith($"loading in steam ({pid})", StringComparison.Ordinal))
                return Startup.Unknown;
            aborted |= text[Math.Max(0, marker)..].Contains("Aborting...", StringComparison.OrdinalIgnoreCase);
            if (marker >= 0)
                return aborted ? Startup.Aborted : Startup.Loaded;
        }
        return Startup.Unknown;
    }

    internal static ComponentHealth Inspect(int pid, DateTime started, string logPath, string status)
    {
        // Ignore the previous client during restart, including incomplete status files.
        var settled = DateTime.UtcNow - started >= TimeSpan.FromSeconds(60);
        var sls = ReadStartup(logPath, pid, started) switch
        {
            Startup.Unknown when settled => "SLSsteam startup could not be confirmed.",
            Startup.Aborted => "SLSsteam stopped during startup. Check Steam compatibility. Added games may be missing.",
            _ => null
        };
        string? luma = settled ? "LumaLinux startup could not be confirmed." : null;
        try
        {
            if (!string.IsNullOrEmpty(status))
            {
                using var document = JsonDocument.Parse(status);
                var root = document.RootElement;
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("pid", out var id)
                    && id.ValueKind == JsonValueKind.Number && id.TryGetInt32(out var value) && value == pid
                    && root.TryGetProperty("blocked", out var blocked))
                {
                    if (blocked.ValueKind is not (JsonValueKind.Null or JsonValueKind.False))
                        luma = "LumaLinux reports that startup was blocked.";
                    else if (root.TryGetProperty("hooks", out var hooks) && hooks.ValueKind == JsonValueKind.Object)
                    {
                        var states = hooks.EnumerateObject().Select(h => h.Value.ToString()).ToArray();
                        if (states.Contains("failed", StringComparer.OrdinalIgnoreCase))
                            luma = "LumaLinux reported a startup error. Check compatibility.";
                        else if (states.Contains("installed"))
                            luma = null;
                    }
                }
            }
        }
        catch (JsonException) { }
        return new(pid, sls, luma);
    }
}
