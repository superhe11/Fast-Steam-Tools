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
            return Inspect(pid, DateTime.UtcNow - started,
                ReadCurrent(Path.Combine(Settings.Home, ".SLSsteam.log"), started),
                ReadCurrent(Path.Combine(Settings.Xdg("XDG_CACHE_HOME", ".cache"), "lumalinux/status.json"), started));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private static string ReadCurrent(string path, DateTime started)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.LinkTarget != null || file.LastWriteTimeUtc < started.AddSeconds(-1))
                return "";
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buffer = new byte[Math.Min(input.Length, 128 * 1024)];
            var length = input.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            return System.Text.Encoding.UTF8.GetString(buffer, 0, length);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ""; }
    }

    internal static ComponentHealth Inspect(int pid, TimeSpan age, string log, string status)
    {
        // Ignore the previous client during restart, including incomplete status files.
        var settled = age >= TimeSpan.FromSeconds(60);
        string? sls = null;
        var marker = log.LastIndexOf("loading in steam (", StringComparison.Ordinal);
        if (marker < 0 || !log.AsSpan(marker).StartsWith($"loading in steam ({pid})"))
        {
            if (settled)
                sls = "SLSsteam startup could not be confirmed.";
        }
        else if (log.AsSpan(marker).Contains("Aborting...", StringComparison.OrdinalIgnoreCase))
            sls = "SLSsteam stopped during startup. Check Steam compatibility. Added games may be missing.";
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
