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
    private bool controlsInitialized;
    private string? payloadPath;
    private string? clientKey;
    private DateTime clientRetry;
    private FamilyModuleControl.ClientInfo? clientInfo;
    private string? trackerText;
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
        if (dataRoot == null)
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
                catch (Exception e) { Stop(); StateChanged("error:" + e.GetBaseException().Message); }
                await Task.Delay(2000, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally { Stop(); }
    }
    // Called on one background worker. Kept separate for isolated lifecycle tests.
    internal void Tick()
    {
        // A previous FST version may have left an enabled heartbeat, including one
        // generated from an older spelling of the Steam path. Revoke those first.
        var disabled = FamilyModuleControl.Unsupported.SerializeTargets(session, false, []);
        if (!controlsInitialized)
        {
            if (Directory.Exists(root))
                foreach (var directory in new DirectoryInfo(root).EnumerateDirectories().Where(d => d.Name.Length == 16 && d.Name.All(Uri.IsHexDigit) && !d.Attributes.HasFlag(FileAttributes.ReparsePoint)))
                {
                    var previous = Path.Combine(directory.FullName, "control.txt");
                    if (File.Exists(previous))
                        PublishDisabled(previous, disabled);
                }
            controlsInitialized = true;
        }
        if (!Available)
        {
            StateChanged("unavailable:payload-missing");
            return;
        }
        if (!settings.FamilyCompatibilityEnabled)
        {
            Stop();
            StateChanged("disabled");
            return;
        }
        if (string.IsNullOrWhiteSpace(settings.SteamRoot))
        {
            Stop();
            StateChanged("waiting-steam");
            return;
        }
        var steamRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(settings.SteamRoot));
        var key = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(steamRoot.ToUpperInvariant())))[..16];
        var control = Path.Combine(root, key, "control.txt");
        foreach (var old in controls.Keys.Where(p => !p.Equals(control, StringComparison.OrdinalIgnoreCase) && controls[p] != disabled).ToArray())
            PublishDisabled(old, disabled);
        if (!controls.ContainsKey(control))
            PublishDisabled(control, disabled);
        var targets = FamilyModuleControl.ReadTargets(settings.LuaDirectories());
        if (targets.Length == 0)
        {
            PublishDisabled(control, disabled);
            StateChanged("idle-no-targets");
            return;
        }
        var client = new FileInfo(Path.Combine(steamRoot, "steamclient64.dll"));
        var observed = $"{steamRoot.ToUpperInvariant()}|{(client.Exists ? client.Length : 0)}|{(client.Exists ? client.LastWriteTimeUtc.Ticks : 0)}";
        if (clientKey != observed || clientInfo == null && DateTime.UtcNow >= clientRetry)
        {
            clientInfo = FamilyModuleControl.ReadClient(steamRoot);
            clientKey = observed;
            clientRetry = DateTime.UtcNow.AddSeconds(15);
            trackerText = null;
            metadata = FamilyModuleControl.Unsupported;
        }
        // The small exact-hash TOML can be edited in place without changing its
        // directory timestamp. Compare contents without rehashing the large DLL.
        var currentText = clientInfo == null ? null : FamilyModuleControl.ReadTrackerText(steamRoot, clientInfo.Hash);
        if (currentText != trackerText)
        {
            metadata = clientInfo == null ? FamilyModuleControl.Unsupported : FamilyModuleControl.Read(clientInfo, currentText);
            trackerText = currentText;
        }
        if (metadata == FamilyModuleControl.Unsupported)
        {
            PublishDisabled(control, disabled);
            StateChanged("unsupported:metadata-missing");
            return;
        }
        var expected = payloadPath ??= Path.Combine(payloadRoot, Convert.ToHexString(SHA256.HashData(payload!)), "FstFamilyFix.dll");
        var processes = Process.GetProcessesByName("steam");
        try
        {
            var candidates = processes.Where(process => string.Equals(process.MainModule?.FileName, Path.Combine(steamRoot, "steam.exe"), StringComparison.OrdinalIgnoreCase)).ToArray();
            if (candidates.Length == 0)
            {
                PublishDisabled(control, disabled);
                StateChanged("waiting-steam");
                return;
            }
            // The same control file is shared by processes for this installation.
            // Never enable it while any of them has a different module loaded.
            foreach (var process in candidates)
                if (process.Modules.Cast<ProcessModule>().Any(m => m.ModuleName.Equals("FstFamilyFix.dll", StringComparison.OrdinalIgnoreCase) && !m.FileName.Equals(expected, StringComparison.OrdinalIgnoreCase)))
                {
                    PublishDisabled(control, disabled);
                    StateChanged("restart-required:module-updated");
                    return;
                }

            string? blocked = null;
            var nextState = "waiting-status";
            foreach (var process in candidates)
            {
                var identity = (process.Id, process.StartTime.ToUniversalTime().Ticks);
                var statusFile = Path.Combine(Path.GetDirectoryName(control)!, $"status-{process.Id}.txt");
                if (attempted.Contains(identity))
                {
                    if (startupFailures.TryGetValue(identity, out var failure))
                    {
                        blocked ??= failure;
                        continue;
                    }
                    if (File.Exists(statusFile) && DateTime.UtcNow - File.GetLastWriteTimeUtc(statusFile) < TimeSpan.FromSeconds(10))
                    {
                        var status = FamilyModuleControl.ReadShared(statusFile).Split('\n').Select(l => l.TrimEnd('\r').Split('=', 2)).Where(p => p.Length == 2).ToDictionary(p => p[0], p => p[1]);
                        if (status.GetValueOrDefault("session") == session && status.TryGetValue("state", out var result))
                            nextState = result;
                        else
                            blocked ??= "waiting-status";
                    }
                    else
                        blocked ??= "error:module-status-missing-restart-steam";
                    continue;
                }
                // Attach/start may block or fail; its worker sees a disabled file
                // until the operation has successfully validated the loaded module.
                PublishDisabled(control, disabled);
                if (DateTime.UtcNow - process.StartTime.ToUniversalTime() < TimeSpan.FromSeconds(5) || !process.Modules.Cast<ProcessModule>().Any(m => m.ModuleName.Equals("OpenSteamTool.dll", StringComparison.OrdinalIgnoreCase)))
                {
                    blocked ??= "waiting-bst";
                    continue;
                }
                // Recheck the embedded payload before every new Steam process loads it.
                Deploy(expected);
                attempted.Add(identity); // Never repeatedly inject a process after an uncertain timeout/failure.
                try
                {
                    var result = FamilyModuleInjector.Attach(process, steamRoot, expected, control);
                    if (result != "waiting-status")
                    {
                        startupFailures[identity] = result;
                        blocked ??= result;
                    }
                    else
                        nextState = result;
                }
                catch (Exception e)
                {
                    var failure = "error:" + e.GetBaseException().Message;
                    startupFailures[identity] = failure;
                    blocked ??= failure;
                }
            }
            if (blocked == null)
                Publish(control, metadata.SerializeTargets(session, true, targets));
            else
                PublishDisabled(control, disabled);
            StateChanged(blocked ?? nextState);
        }
        finally { foreach (var process in processes) process.Dispose(); }
    }
    private void Publish(string control, string content)
    {
        FamilyModuleControl.WriteAtomic(control, content); // Heartbeat: a stopped FST disables the worker after 15 seconds.
        controls[control] = content;
    }
    private void PublishDisabled(string control, string disabled)
    {
        // A disabled module needs no heartbeat. Record only successful writes so a
        // transient failure is retried on the next tick.
        if (controls.GetValueOrDefault(control) != disabled)
            Publish(control, disabled);
    }
    private void Deploy(string path)
    {
        var digest = SHA256.HashData(payload!);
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
    }
    internal void Stop()
    {
        var disabled = FamilyModuleControl.Unsupported.SerializeTargets(session, false, []);
        foreach (var path in controls.Keys.ToArray())
            try
            {
                PublishDisabled(path, disabled);
            }
            catch (Exception e) { if (dataRoot == null) JobService.Log("Could not disable family module: {0}", e.Message); }
    }
}
