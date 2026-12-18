using Fst.Core;

static class FamilyModuleTests
{
    public static void Run(string root, Action<bool, string> check)
    {
        var lua = Path.Combine(root, "module-lua");
        Directory.CreateDirectory(lua);
        foreach (var id in new[] { "601220", "4348910", "480", "16777216", "not-a-game" })
            File.WriteAllText(Path.Combine(lua, id + ".lua"), "");
        var additionalLua = Path.Combine(root, "module-lua-extra");
        Directory.CreateDirectory(additionalLua);
        File.WriteAllText(Path.Combine(additionalLua, "1234567.lua"), "");
        File.WriteAllText(Path.Combine(additionalLua, "601220.lua"), "");
        var c = FamilyModuleControl.Unsupported;
        var text = c.Serialize(new string('a', 32), true, [lua, lua]);
        check(text.Contains("targets=601220,4348910\n") && text.Contains("enabled=1\n"), "independent module scope follows installed Lua and excludes test/non-Steam IDs");
        check(c.Serialize(new string('a', 32), true, [lua, additionalLua]).Contains("targets=601220,1234567,4348910\n"), "scope combines unique entries from multiple Lua locations");
        File.Delete(Path.Combine(lua, "601220.lua"));
        check(c.Serialize(new string('a', 32), false, [lua]).Contains("targets=4348910\n"), "scope removes deleted Lua without a hardcoded AppID");
        check(FamilyModuleControl.Read(root) == FamilyModuleControl.Unsupported, "missing Steam metadata does not guess hook addresses");
        var control = Path.Combine(root, "control-test", "control.txt");
        FamilyModuleControl.WriteAtomic(control, text);
        FamilyModuleControl.WriteAtomic(control, "enabled=0\n");
        check(File.ReadAllText(control) == "enabled=0\n" && Directory.GetFiles(Path.GetDirectoryName(control)!).Length == 1, "control updates replace the complete document atomically");
        using (var snapshot = new StreamReader(File.Open(control, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)))
        {
            FamilyModuleControl.WriteAtomic(control, "enabled=1\n");
            check(snapshot.ReadToEnd() == "enabled=0\n" && FamilyModuleControl.ReadShared(control) == "enabled=1\n", "a shared reader keeps its complete snapshot during atomic replacement");
        }
        if (OperatingSystem.IsWindows())
        {
            using var legacy = File.Open(control, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var started = new ManualResetEventSlim();
            var unlock = Task.Run(() => { started.Set(); Thread.Sleep(35); legacy.Dispose(); });
            started.Wait();
            try
            {
                FamilyModuleControl.WriteAtomic(control, "enabled=0\n");
            }
            finally { unlock.GetAwaiter().GetResult(); }
            check(FamilyModuleControl.ReadShared(control) == "enabled=0\n" && Directory.GetFiles(Path.GetDirectoryName(control)!).Length == 1, "atomic replacement retries a transient legacy sharing conflict without leaking temporary files");
        }
        try
        {
            c.Serialize("bad\nsession", true, [lua]);
            throw new Exception("Expected session validation");
        }
        catch (ArgumentException) { check(true, "control protocol rejects invalid session values"); }
    }
}
