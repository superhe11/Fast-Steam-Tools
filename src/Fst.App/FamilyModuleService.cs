using System.Diagnostics;
using System.Security.Cryptography;
using Fst.Core;

namespace Fst.App;

/// <summary>FST owns this module; BST may update all its own DLLs independently.</summary>
internal sealed class FamilyModuleService(Settings settings, string? dataRoot = null, byte[]? payload = null)
{
    private readonly string root = Path.Combine(dataRoot ?? Settings.DataRoot, "family-module");
    // Like a single-file .NET extraction cache, the loaded DLL may remain locked until Steam exits.
    // Keep it outside DataRoot so uninstall can remove all FST settings/control files immediately.
    private readonly string payloadRoot = dataRoot == null ? Path.Combine(Path.GetTempPath(), "FST-family-module") : Path.Combine(dataRoot, "family-module");
    private readonly string session = Guid.NewGuid().ToString("N");
    private readonly byte[]? payload = payload ?? ReadPayload();
    private readonly HashSet<(int Pid, long Start)> attempted = [];
    private readonly Dictionary<(int Pid, long Start), string> startupFailures = [];
    private readonly Dictionary<string, string> controls = new(StringComparer.OrdinalIgnoreCase);
    private string? metadataKey;
    private DateTime metadataRetry;
    private FamilyModuleControl metadata = FamilyModuleControl.Unsupported;
    private string state = "waiting-steam";
    public string State => Volatile.Read(ref state);
    public bool Available => payload != null;
    private static byte[]? ReadPayload()
    {
        using var resource = typeof(FamilyModuleService).Assembly.GetManifestResourceStream("Fst.App.FstFamilyFix.dll");
        if (resource == null)
            return null;
        using var buffer = new MemoryStream();
        resource.CopyTo(buffer);
        return buffer.ToArray();
    }
    private void StateChanged(string value)
    {
        if (State == value)
            return;
        Volatile.Write(ref state, value);
        JobService.Log("Family module: {0}", value);
    }
    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    Tick();
                }
                catch (Exception e) { StateChanged("error:" + e.GetBaseException().Message); }
                await Task.Delay(2000, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally { Stop(); }
    }
    // Called on one background worker. Kept separate for isolated lifecycle tests.
    internal void Tick()
    {
        if (!Available)
        {
            StateChanged("unavailable:payload-missing");
            return;
        }
        var steamRoot = Path.GetFullPath(settings.SteamRoot);
        var key = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(steamRoot.ToUpperInvariant())))[..16];
        var control = Path.Combine(root, key, "control.txt");
        foreach (var old in controls.Keys.Where(p => !p.Equals(control, StringComparison.OrdinalIgnoreCase)).ToArray())
            FamilyModuleControl.WriteAtomic(old, controls[old].Replace("enabled=1\n", "enabled=0\n"));
        var client = new FileInfo(Path.Combine(steamRoot, "steamclient64.dll"));
        var cacheRoot = Path.Combine(steamRoot, "opensteamtool", "pattern", "steamclient");
        var cacheStamp = Directory.Exists(cacheRoot) ? Directory.GetLastWriteTimeUtc(cacheRoot).Ticks : 0;
        var observed = $"{steamRoot}|{(client.Exists ? client.Length : 0)}|{(client.Exists ? client.LastWriteTimeUtc.Ticks : 0)}|{cacheStamp}";
        if (metadataKey != observed || metadata == FamilyModuleControl.Unsupported && DateTime.UtcNow >= metadataRetry)
        {
            metadata = FamilyModuleControl.Read(steamRoot);
            metadataKey = observed;
            metadataRetry = DateTime.UtcNow.AddSeconds(15);
        }
        var content = metadata.Serialize(session, settings.FamilyCompatibilityEnabled, settings.LuaDirectories());
        FamilyModuleControl.WriteAtomic(control, content); // Heartbeat: a stopped FST disables the worker after 15 seconds.
        controls[control] = content;
        if (!settings.FamilyCompatibilityEnabled)
        {
            StateChanged("disabled");
            return;
        }
        var processes = Process.GetProcessesByName("steam");
        try
        {
            var found = false;
            foreach (var process in processes)
            {
                if (!string.Equals(process.MainModule?.FileName, Path.Combine(steamRoot, "steam.exe"), StringComparison.OrdinalIgnoreCase))
                    continue;
                found = true;
                var identity = (process.Id, process.StartTime.ToUniversalTime().Ticks);
                var statusFile = Path.Combine(Path.GetDirectoryName(control)!, $"status-{process.Id}.txt");
                if (attempted.Contains(identity))
                {
                    if (startupFailures.TryGetValue(identity, out var failure))
                    {
                        StateChanged(failure);
                        continue;
                    }
                    if (File.Exists(statusFile) && DateTime.UtcNow - File.GetLastWriteTimeUtc(statusFile) < TimeSpan.FromSeconds(10))
                    {
                        var status = File.ReadAllLines(statusFile).Select(l => l.Split('=', 2)).Where(p => p.Length == 2).ToDictionary(p => p[0], p => p[1]);
                        if (status.GetValueOrDefault("session") == session && status.TryGetValue("state", out var result))
                            StateChanged(result);
                        else
                            StateChanged("waiting-status");
                    }
                    else if (!State.StartsWith("error:", StringComparison.Ordinal) && !State.StartsWith("restart-required:", StringComparison.Ordinal))
                        StateChanged("error:module-status-missing-restart-steam");
                    continue;
                }
                if (DateTime.UtcNow - process.StartTime.ToUniversalTime() < TimeSpan.FromSeconds(5) || !process.Modules.Cast<ProcessModule>().Any(m => m.ModuleName.Equals("OpenSteamTool.dll", StringComparison.OrdinalIgnoreCase)))
                {
                    StateChanged("waiting-bst");
                    continue;
                }
                if (metadata == FamilyModuleControl.Unsupported)
                {
                    StateChanged("unsupported:metadata-missing");
                    continue;
                }
                // Recheck the embedded payload before every new Steam process loads it.
                var deployed = Deploy();
                attempted.Add(identity); // Never repeatedly inject a process after an uncertain timeout/failure.
                try
                {
                    var result = FamilyModuleInjector.Attach(process, steamRoot, deployed, control);
                    if (result != "waiting-status")
                        startupFailures[identity] = result;
                    StateChanged(result);
                }
                catch (Exception e)
                {
                    var failure = "error:" + e.GetBaseException().Message;
                    startupFailures[identity] = failure;
                    StateChanged(failure);
                }
            }
            if (!found)
                StateChanged("waiting-steam");
        }
        finally { foreach (var process in processes) process.Dispose(); }
    }
    private string Deploy()
    {
        var digest = SHA256.HashData(payload!);
        var hash = Convert.ToHexString(digest);
        var path = Path.Combine(payloadRoot, hash, "FstFamilyFix.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var license = typeof(FamilyModuleService).Assembly.GetManifestResourceStream("Fst.App.Detours-LICENSE.txt"))
            if (license != null)
            {
                using var output = File.Create(Path.Combine(Path.GetDirectoryName(path)!, "Detours-LICENSE.txt"));
                license.CopyTo(output);
            }
        if (!File.Exists(path) || !SHA256.HashData(File.ReadAllBytes(path)).SequenceEqual(digest))
        {
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temp, payload!);
                File.Move(temp, path, true);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        return path;
    }
    internal void Stop()
    {
        foreach (var (path, content) in controls)
            try
            {
                FamilyModuleControl.WriteAtomic(path, content.Replace("enabled=1\n", "enabled=0\n"));
            }
            catch (Exception e) { JobService.Log("Could not disable family module: {0}", e.Message); }
    }
}
