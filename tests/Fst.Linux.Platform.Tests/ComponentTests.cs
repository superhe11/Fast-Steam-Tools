using Fst.App;

internal static class ComponentTests
{
    internal static async Task Run(string root, Action<bool, string> check)
    {
        const string failed = "SLSsteam X86_64 release loading in steam (131688)\n[Notify Long|Error in src/main.cpp:load:243] Failed to find all patterns! Aborting...";
        const string ok = """{"pid":131688,"blocked":null,"hooks":{"one":"installed","optional":"disabled"}}""";
        var started = DateTime.UtcNow.AddMinutes(-2);
        var recent = DateTime.UtcNow.AddSeconds(-10);
        var log = Path.Combine(root, ".SLSsteam.log");
        File.WriteAllText(log, failed);
        var status = ComponentHealth.Inspect(131688, recent, log, ok);
        check(status.SlsError != null && status.LumaError == null, "Defilade regression: SLSsteam abort is reported despite active LumaLinux");
        check(ComponentHealth.Inspect(42, recent, log, ok).Message == "", "old PID does not raise an alert during startup");
        var missing = ComponentHealth.Inspect(42, started, log, "{");
        check(missing.SlsError != null && missing.SlsError != status.SlsError && missing.LumaError != null, "unconfirmed start distinguished from explicit failure after grace period");
        var loading = failed.Split('\n')[0];
        File.WriteAllText(log, loading);
        check(ComponentHealth.Inspect(131688, started, log, ok).Message == "", "normal startup with optional disabled components has no error");
        check(ComponentHealth.Inspect(131688, started, log, ok.Replace("null", "true")).LumaError != null &&
            ComponentHealth.Inspect(131688, started, log, ok.Replace("installed", "failed")).LumaError != null, "blocked and failed LumaLinux are reported");

        File.AppendAllText(log, "\n" + new string('x', 135000) + "\nAborting...");
        check(ComponentHealth.Inspect(131688, started, log, ok).SlsError == status.SlsError,
            "large log reports an abort beyond the first 128 KiB after a healthy poll");
        File.AppendAllText(log, "\n" + loading + "\n" + new string('x', 65536 - 12));
        check(ComponentHealth.Inspect(131688, started, log, ok).Message == "",
            "latest startup across a block boundary supersedes an earlier abort");
        File.AppendAllText(log, "\nABORTING...\n" + new string('x', 65536 - 6));
        check(ComponentHealth.Inspect(131688, started, log, ok).SlsError == status.SlsError,
            "case-insensitive abort across a block boundary is detected");
        File.AppendAllText(log, "\nloading in steam (42)");
        check(ComponentHealth.Inspect(131688, started, log, ok).SlsError == missing.SlsError,
            "a later process prevents a stale abort from being attributed to the current PID");
        File.SetLastWriteTimeUtc(log, started.AddMinutes(-1));
        check(ComponentHealth.Inspect(42, started, log, ok).SlsError == missing.SlsError,
            "a stale log cannot confirm startup even if its PID matches");

        var custom = new Settings { SlsLibrary = "/usr/lib/SLSsteam.so" };
        try
        {
            await ComponentUpdates.UpdateAsync(custom, default);
            throw new Exception("system files eligible for update");
        }
        catch (InvalidOperationException) { check(!custom.AutoUpdateComponents, "component update is opt-in and rejects system paths before network access"); }
        var data = Settings.Xdg("XDG_DATA_HOME", ".local/share");
        var sls = Path.Combine(data, "SLSsteam", "x86_64", "SLSsteam.so");
        var luma = Path.Combine(data, "lumalinux", "liblumalinux-x86_64.so");
        foreach (var library in new[] { sls, luma })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(library)!);
            File.WriteAllText(library, "fixture");
        }
        var detected = Settings.Load();
        check(detected.SlsLibrary == sls && detected.LumaLibrary == luma && ComponentUpdates.SupportedPaths(detected),
            "fresh profile detects the supported desktop library layout");
        detected.LumaTool = Path.Combine(data, "lumalinux", "tools", "steamidra_lite.py");
        check(ComponentUpdates.SupportedPaths(detected), "explicit default CLI path is recognized");
        detected.LumaTool = Path.Combine(data, "custom", "steamidra_lite.py");
        check(!ComponentUpdates.SupportedPaths(detected), "custom CLI remains excluded from updates");
        detected.AutoUpdateComponents = true;
        detected.Save();
        check(Settings.Load().AutoUpdateComponents, "opt-in survives restart");
        File.Delete(Settings.FilePath);
        File.Delete(sls);
        File.Delete(luma);
        var invalid = new byte[64];
        try
        {
            ComponentUpdates.Verify(invalid, "sha256:" + new string('0', 64));
            throw new Exception("corrupted component accepted");
        }
        catch (InvalidDataException) { check(true, "corrupted release rejected before extraction"); }
        try
        {
            ComponentUpdates.CheckLibrary(invalid, true);
            throw new Exception("invalid library accepted");
        }
        catch (InvalidDataException) { check(true, "library format checked before replacement"); }

        var first = Path.Combine(root, "first.so");
        var second = Path.Combine(root, "second.so");
        File.WriteAllText(first, "old");
        File.WriteAllText(second, "unchanged");
        var permissions = OperatingSystem.IsWindows() ? default : File.GetUnixFileMode(first);
        var calls = 0;
        try
        {
            SlsBackend.CommitFiles(new()
            {
                [first] = "new"u8.ToArray(),
                [second] = "new"u8.ToArray()
            }, beforeWrite: () =>
            {
                if (++calls == 2)
                {
                    check(File.ReadAllText(first) == "new", "first component committed before external Steam restart");
                    throw new IOException("Steam started");
                }
            });
            throw new Exception("update continued after Steam restarted");
        }
        catch (IOException e) when (e.Message == "Steam started") { }
        check(File.ReadAllText(first) == "old" && (OperatingSystem.IsWindows() || File.GetUnixFileMode(first) == permissions) && File.ReadAllText(second) == "unchanged",
            "mid-update restart rolls back changed files without touching game state");
    }
}
