using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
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
        check(metadata.Hash == hash && metadata.SendRva != 0 && metadata.ReceiveRva != 0, "sidecar resolves signatures for the exact isolated client hash");
        var lua = Path.Combine(steam, "config", "stplug-in");
        Directory.CreateDirectory(lua);
        File.WriteAllText(Path.Combine(lua, "601220.lua"), "");
        var settings = new Settings { SteamRoot = steam, LuaDirectory = lua };
        var data = Path.Combine(root, "module-data");
        var service = new FamilyModuleService(settings, data);
        check(service.Available, "Windows build embeds the independent module");
        var output = Path.Combine(root, "host-observation.txt");
        Dictionary<string, string> Observation()
        {
            try
            {
                return File.ReadAllLines(output).Select(l => l.Split('=', 2)).ToDictionary(p => p[0], p => p[1]);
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
        Process Start(unsignedOffset offset, bool foreignHook = false)
        {
            var start = new ProcessStartInfo(Path.Combine(steam, "steam.exe")) { WorkingDirectory = steam, UseShellExecute = false, CreateNoWindow = true };
            start.ArgumentList.Add(output);
            start.ArgumentList.Add(((int)offset).ToString());
            if (foreignHook)
                start.ArgumentList.Add("foreign");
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
        Process? process = null;
        try
        {
            service.Tick();
            check(service.State == "waiting-steam", "sidecar waits for the selected Steam without starting it");
            process = Start(unsignedOffset.Stable);
            Wait(() => service.State == "active" && Observation().GetValueOrDefault("selected") == "0", "remote module loads through FST and chains after existing loader hooks");
            var observation = Observation();
            check(observation["other"] == "1" && observation["cleared"] == "1" && observation["preserved"] == "1", "native receive hook detects stable packet layout, preserves refcount/pointer, and leaves other games alone");
            var module = process.Modules.Cast<ProcessModule>().Single(m => m.ModuleName == "FstFamilyFix.dll");
            check(module.FileName.StartsWith(data, StringComparison.OrdinalIgnoreCase), "module is loaded outside BST/Steam's directory");
            // Replace the on-disk BST exactly as an updater would; loaded process/module remain valid.
            var bst = Path.Combine(steam, "OpenSteamTool.dll");
            File.Move(bst, bst + ".previous");
            File.Copy(Path.Combine(fixture, "OpenSteamTool.dll"), bst);
            File.AppendAllText(bst, "simulated-new-build");
            Wait(() => service.State == "active" && Observation().GetValueOrDefault("selected") == "0", "replacing BST does not overwrite or disable the independent module");
            settings.FamilyCompatibilityEnabled = false;
            Wait(() => Observation().GetValueOrDefault("selected") == "1" && Observation().GetValueOrDefault("cleared") == "0", "disabling the feature restores normal messages without restarting Steam");
            settings.FamilyCompatibilityEnabled = true;
            Wait(() => Observation().GetValueOrDefault("selected") == "0", "feature can be re-enabled in the same process");
            File.Delete(Path.Combine(lua, "601220.lua"));
            Wait(() => service.State == "idle-no-targets" && Observation().GetValueOrDefault("selected") == "1", "removing Lua removes its automatic scope in the running module");
            File.WriteAllText(Path.Combine(lua, "601220.lua"), "");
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
            process = Start(unsignedOffset.Stable, foreignHook: true);
            Wait(() => service.State == "unsupported:hook-validation-failed", "unknown hook owner disables module instead of overwriting another hook");
            check(Observation().GetValueOrDefault("selected") == "1" && Observation().GetValueOrDefault("cleared") == "0", "rejected hook validation forwards the original game messages");
            Stop(process);
            process = null;
            process = Start(unsignedOffset.Stable);
            Wait(() => service.State == "active" && Observation().GetValueOrDefault("selected") == "0", "known loader hooks work again in a fresh process");
            var dll = process.Modules.Cast<ProcessModule>().Single(m => m.ModuleName == "FstFamilyFix.dll").FileName;
            var changedPayload = File.ReadAllBytes(dll).Concat(new byte[] { 1 }).ToArray();
            var upgraded = new FamilyModuleService(settings, data, changedPayload);
            upgraded.Tick();
            check(upgraded.State == "restart-required:module-updated", "updated module requests Steam restart instead of injecting two versions");
            upgraded.Tick();
            check(upgraded.State == "restart-required:module-updated", "module upgrade warning persists until the process restarts");
            upgraded.Stop();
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
