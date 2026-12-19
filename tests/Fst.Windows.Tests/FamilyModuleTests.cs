using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Fst.App;
using Fst.Core;

static class FamilyModuleTests
{
    public static void Run(string root, string host, Action<bool, string> check)
    {
        host = Path.GetFullPath(host);
        var fixture = Path.GetDirectoryName(host)!;
        var steam = Path.Combine(root, "isolated-steam");
        Directory.CreateDirectory(steam);
        foreach (var name in new[] { "steam.exe", "steamclient64.dll", "OpenSteamTool.dll" })
            File.Copy(Path.Combine(fixture, name), Path.Combine(steam, name));
        File.Copy(Path.Combine(fixture, "OpenSteamTool.dll"), Path.Combine(steam, "OtherHook.dll"));
        var engine = Path.Combine(steam, "steamclient64.dll");
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(engine))).ToLowerInvariant();
        var cache = Path.Combine(steam, "opensteamtool", "pattern", "steamclient", hash + ".toml");
        Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
        var local = NativeLibrary.Load(engine);
        string Entry(string key, string name, string export)
        {
            var address = NativeLibrary.GetExport(local, export);
            var rva = (uint)(address - local);
            var bytes = new byte[16];
            Marshal.Copy(address, bytes, 0, bytes.Length);
            return $"[{key}]\nname = \"{name}\"\nrva = \"0x{rva:X}\"\nsig = \"{string.Join(' ', bytes.Select(b => b.ToString("X2")))}\"\n";
        }
        try
        {
            File.WriteAllText(cache, Entry("0x82428E37", "BBuildAndAsyncSendFrame", "MockSend") + Entry("0x836FF9F0", "RecvPkt", "MockReceive"));
        }
        finally { NativeLibrary.Free(local); }
        var metadata = FamilyModuleControl.Read(steam);
        var validTracker = FamilyModuleControl.ReadShared(cache);
        check(metadata.Hash == hash && metadata.SendRva != 0 && metadata.ReceiveRva != 0, "sidecar resolves signatures for the exact isolated client hash");
        var lua = Path.Combine(steam, "config", "stplug-in");
        Directory.CreateDirectory(lua);
        var target = Path.Combine(lua, "601220.lua");
        File.WriteAllText(target, "");
        var settings = new Settings { SteamRoot = steam, LuaDirectory = lua };
        check(!settings.FamilyCompatibilityEnabled && !JsonSerializer.Deserialize<Settings>("{}")!.FamilyCompatibilityEnabled,
            "new and existing settings require explicit family module opt-in");
        check(JsonSerializer.Deserialize<Settings>("{\"FamilyCompatibilityEnabled\":true}")!.FamilyCompatibilityEnabled,
            "an existing explicit family module opt-in is preserved");
        var data = Path.Combine(root, "module-data");
        var service = new FamilyModuleService(settings, data);
        check(service.Available, "Windows build embeds the independent module");
        var output = Path.Combine(root, "host-observation.txt");
        Dictionary<string, string> Observation()
        {
            try
            {
                return FamilyModuleControl.ReadShared(output).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r').Split('=', 2)).ToDictionary(p => p[0], p => p[1]);
            }
            catch (IOException) { return []; }
        }
        void Wait(Func<bool> ready, string assertion, int seconds = 18)
        {
            var deadline = DateTime.UtcNow.AddSeconds(seconds);
            while (DateTime.UtcNow < deadline)
            {
                service.Tick();
                if (ready())
                {
                    check(true, assertion);
                    return;
                }
                Thread.Sleep(250);
            }
            throw new Exception(assertion + ": state=" + service.State + ", observation=" + string.Join(';', Observation()));
        }
        Process Start(unsignedOffset offset, string? mode = null)
        {
            var start = new ProcessStartInfo(Path.Combine(steam, "steam.exe")) { WorkingDirectory = steam, UseShellExecute = false, CreateNoWindow = true };
            start.ArgumentList.Add(output);
            start.ArgumentList.Add(((int)offset).ToString());
            if (mode != null)
                start.ArgumentList.Add(mode);
            return Process.Start(start)!;
        }
        void Stop(Process p)
        {
            if (!p.HasExited)
            {
                p.Kill();
                p.WaitForExit();
            }
            p.Dispose();
        }
        bool Loaded(Process p)
        {
            p.Refresh();
            return p.Modules.Cast<ProcessModule>().Any(m => m.ModuleName.Equals("FstFamilyFix.dll", StringComparison.OrdinalIgnoreCase));
        }
        Process? process = null;
        try
        {
            service.Tick();
            check(service.State == "disabled", "sidecar stays disabled before explicit opt-in");
            settings.FamilyCompatibilityEnabled = true;
            service.Tick();
            check(service.State == "waiting-steam", "valid tracker metadata is cached before Steam starts");
            settings.FamilyCompatibilityEnabled = false;
            process = Start(unsignedOffset.Stable);
            Wait(() => DateTime.UtcNow - process.StartTime.ToUniversalTime() >= TimeSpan.FromSeconds(6) && Observation().GetValueOrDefault("selected") == "1",
                "the isolated Steam process is ready while the sidecar is disabled");
            check(service.State == "disabled" && !Loaded(process), "a running Steam with Lua targets does not load the DLL without opt-in");
            File.Delete(target);
            settings.FamilyCompatibilityEnabled = true;
            service.Tick();
            check(service.State == "idle-no-targets" && !Loaded(process), "an opted-in module with no Lua targets does not load the DLL");
            File.WriteAllText(target, "");
            var trackerDirectory = Path.GetDirectoryName(cache)!;
            var directoryStamp = Directory.GetLastWriteTimeUtc(trackerDirectory);
            var fileStamp = File.GetLastWriteTimeUtc(cache);
            void EditTracker(string text)
            {
                File.WriteAllText(cache, text);
                File.SetLastWriteTimeUtc(cache, fileStamp);
                Directory.SetLastWriteTimeUtc(trackerDirectory, directoryStamp);
            }
            EditTracker(validTracker.Replace("name = \"RecvPkt\"", "name = \"Invalid\""));
            service.Tick();
            check(service.State == "unsupported:metadata-missing" && !Loaded(process), "in-place tracker edits are detected before injection even if timestamps do not change");
            EditTracker(validTracker);
            Wait(() => service.State == "active" && Observation().GetValueOrDefault("selected") == "0", "remote module loads through FST and chains after existing loader hooks");
            var observation = Observation();
            check(observation["other"] == "1" && observation["cleared"] == "1" && observation["preserved"] == "1", "native receive hook detects stable packet layout, preserves refcount/pointer, and leaves other games alone");
            process.Refresh();
            var module = process.Modules.Cast<ProcessModule>().Single(m => m.ModuleName == "FstFamilyFix.dll");
            check(module.FileName.StartsWith(data, StringComparison.OrdinalIgnoreCase), "module is loaded outside BST/Steam's directory");
            var originalControl = Directory.GetFiles(Path.Combine(data, "family-module"), "control.txt", SearchOption.AllDirectories).Single();
            for (var i = 0; i < 50; ++i)
                service.Tick();
            check(service.State == "active", "concurrent heartbeat replacement remains stable while the native reader polls");
            settings.SteamRoot = steam.ToUpperInvariant() + Path.DirectorySeparatorChar;
            Wait(() => service.State == "active" && Observation().GetValueOrDefault("selected") == "0", "an equivalent Steam path spelling preserves the running module");
            check(Directory.GetFiles(Path.Combine(data, "family-module"), "control.txt", SearchOption.AllDirectories).Single() == originalControl,
                "case and trailing separator use the same heartbeat path");
            settings.SteamRoot = steam;
            // Replace the on-disk BST exactly as an updater would; loaded process/module remain valid.
            var bst = Path.Combine(steam, "OpenSteamTool.dll");
            File.Move(bst, bst + ".previous");
            File.Copy(Path.Combine(fixture, "OpenSteamTool.dll"), bst);
            File.AppendAllText(bst, "simulated-new-build");
            Wait(() => service.State == "active" && Observation().GetValueOrDefault("selected") == "0", "replacing BST does not overwrite or disable the independent module");
            var statusPath = Path.Combine(Path.GetDirectoryName(originalControl)!, $"status-{process.Id}.txt");
            using (var oldStatus = new StreamReader(File.Open(statusPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)))
            {
                settings.FamilyCompatibilityEnabled = false;
                File.SetAttributes(originalControl, FileAttributes.ReadOnly);
                try
                {
                    service.Tick();
                    check(FamilyModuleControl.ReadShared(originalControl).Contains("enabled=1\n"), "an unsuccessful disable write does not mark the active heartbeat as disabled");
                }
                finally { File.SetAttributes(originalControl, FileAttributes.Normal); }
                Wait(() => Observation().GetValueOrDefault("selected") == "1" && Observation().GetValueOrDefault("cleared") == "0", "disabling the feature restores normal messages without restarting Steam");
                Wait(() => FamilyModuleControl.ReadShared(statusPath).Replace("\r\n", "\n").Contains("state=disabled\n"), "native status can replace a document with a shared handle still open");
                check(oldStatus.ReadToEnd().Replace("\r\n", "\n").Contains("state=active\n"), "the native status reader retains the previous complete snapshot");
                check(FamilyModuleControl.ReadShared(originalControl).Contains("enabled=0\n"), "failed disable write is retried successfully on the next tick");
                File.SetLastWriteTimeUtc(originalControl, DateTime.UtcNow.AddSeconds(-5));
                var disabledStamp = File.GetLastWriteTimeUtc(originalControl);
                for (var i = 0; i < 5; i++)
                    service.Tick();
                service.Stop();
                check(File.GetLastWriteTimeUtc(originalControl) == disabledStamp, "disabled ticks and shutdown do not rewrite a successfully disabled control file");
            }
            settings.FamilyCompatibilityEnabled = true;
            Wait(() => Observation().GetValueOrDefault("selected") == "0", "feature can be re-enabled in the same process");
            File.Delete(target);
            Wait(() => service.State == "idle-no-targets" && Observation().GetValueOrDefault("selected") == "1", "removing Lua removes its automatic scope in the running module");
            File.WriteAllText(target, "");
            Wait(() => service.State == "active" && Observation().GetValueOrDefault("selected") == "0", "adding a target back re-enables the existing module");
            var changedSignature = (metadata.SendSignature.StartsWith("00") ? "01" : "00") + metadata.SendSignature[2..];
            EditTracker(validTracker.Replace(metadata.SendSignature, changedSignature));
            Wait(() => service.State == "restart-required:steamclient-changed" && Observation().GetValueOrDefault("selected") == "1" && Observation().GetValueOrDefault("cleared") == "0", "corrected hook metadata for the same DLL hash disables already-installed hooks until restart");
            EditTracker(validTracker);
            Stop(process);
            process = null;
            process = Start(unsignedOffset.Beta);
            Wait(() => service.State == "active" && Observation().GetValueOrDefault("selected") == "0" && Observation().GetValueOrDefault("cleared") == "1", "Steam restart after BST replacement reconnects the module and detects beta packet layout");
            var controls = Directory.GetFiles(Path.Combine(data, "family-module"), "control.txt", SearchOption.AllDirectories);
            check(controls.Length == 1, "restarts reuse one control document per Steam installation");
            service.Stop();
            Thread.Sleep(1500);
            check(Observation().GetValueOrDefault("selected") == "1", "stopping FST disables the injected module");
            // Stale control after a crash must not keep the feature running indefinitely.
            service.Tick();
            Thread.Sleep(1500);
            File.SetLastWriteTimeUtc(controls[0], DateTime.UtcNow.AddSeconds(-30));
            Thread.Sleep(1500);
            check(Observation().GetValueOrDefault("selected") == "1", "expired FST heartbeat disables filtering");
            Stop(process);
            process = null;
            process = Start(unsignedOffset.Stable, "foreign");
            Wait(() => service.State == "unsupported:hook-validation-failed", "unknown hook owner disables module instead of overwriting another hook");
            check(Observation().GetValueOrDefault("selected") == "1" && Observation().GetValueOrDefault("cleared") == "0", "rejected hook validation forwards the original game messages");
            Stop(process);
            process = null;
            process = Start(unsignedOffset.Stable);
            Wait(() => service.State == "active" && Observation().GetValueOrDefault("selected") == "0", "known loader hooks work again in a fresh process");
            var dll = process.Modules.Cast<ProcessModule>().Single(m => m.ModuleName == "FstFamilyFix.dll").FileName;
            var changedPayload = File.ReadAllBytes(dll).Concat(new byte[] { 1 }).ToArray();
            // Older versions used the untrimmed path in their heartbeat key.
            var legacyKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes((steam + Path.DirectorySeparatorChar).ToUpperInvariant())))[..16];
            var legacyControl = Path.Combine(data, "family-module", legacyKey, "control.txt");
            FamilyModuleControl.WriteAtomic(legacyControl, FamilyModuleControl.ReadShared(originalControl));
            var upgraded = new FamilyModuleService(settings, data, changedPayload);
            upgraded.Tick();
            check(upgraded.State == "restart-required:module-updated", "updated module requests Steam restart instead of injecting two versions");
            check(FamilyModuleControl.ReadShared(originalControl).Split('\n').Contains("enabled=0") && FamilyModuleControl.ReadShared(legacyControl).Split('\n').Contains("enabled=0"),
                "module upgrade immediately revokes both current and legacy heartbeats");
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline && (Observation().GetValueOrDefault("selected") != "1" || Observation().GetValueOrDefault("cleared") != "0"))
            {
                upgraded.Tick();
                Thread.Sleep(250);
            }
            upgraded.Tick();
            check(upgraded.State == "restart-required:module-updated" && Observation().GetValueOrDefault("selected") == "1" && Observation().GetValueOrDefault("cleared") == "0",
                "the obsolete DLL forwards unmodified messages while the restart warning persists");
            upgraded.Stop();
            Stop(process);
            process = null;
            process = Start(unsignedOffset.Stable, "storage-stress");
            Wait(() => service.State == "active" && Observation().GetValueOrDefault("selected") == "0", "the module processes outgoing packets before reaching its retention limit");
            Wait(() => service.State == "restart-required:send-buffer-limit" && Observation().GetValueOrDefault("selected") == "1" && Observation().GetValueOrDefault("cleared") == "0",
                "the retention limit safely disables both hooks and reports a specific restart reason", 30);
            check(SettingsForm.SteamDetailStatus("", false, true, service.State) == Localization.T("Family module reached its memory limit. Restart Steam to enable it again."),
                "the memory-limit warning remains visible when Steam updates are blocked");
        }
        finally { service.Stop(); if (process != null) Stop(process); }
        File.WriteAllText(cache, "[0x1]\nname=\"BBuildAndAsyncSendFrame\"\nrva=\"0x123\"\nsig=\"?? ?? ?? ?? ??\"\n");
        check(FamilyModuleControl.Read(steam) == FamilyModuleControl.Unsupported, "missing receive metadata or all-wildcard signature disables sidecar safely");
    }
    private enum unsignedOffset
    {
        Stable = 8, Beta = 16
    }
}
