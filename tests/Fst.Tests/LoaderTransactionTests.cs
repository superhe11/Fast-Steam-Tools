using System.IO.Compression;
using System.Security.Cryptography;
using Fst.Core;

static class LoaderTransactionTests
{
    public static void Run(string root, Action<bool, string> check)
    {
        string Archive(string name, char fill)
        {
            var path = Path.Combine(root, name + ".zip");
            using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
            foreach (var file in LuaLoader.Files)
            {
                using var writer = new StreamWriter(zip.CreateEntry(file).Open());
                writer.Write("MZ" + new string(fill, 100));
            }
            return path;
        }
        string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
        var oldArchive = Archive("transaction-old", 'a');
        var newArchive = Archive("transaction-new", 'b');
        foreach (var readOnly in OperatingSystem.IsWindows() ? new[] { false, true } : new[] { false })
        {
            var steam = Path.Combine(root, "transaction-" + readOnly);
            Directory.CreateDirectory(steam);
            File.WriteAllText(Path.Combine(steam, "steam.exe"), "");
            var state = Path.Combine(steam, "state.json");
            LuaLoader.Install(oldArchive, steam, state, Hash(oldArchive), "1.0.4");
            var config = Path.Combine(steam, "opensteamtool.toml");
            File.WriteAllText(config, readOnly ? "[lua]\npaths = []\n" : "family_sharing = { experimental_presence_filter = true }\n");
            var stateBytes = File.ReadAllBytes(state);
            var configBytes = File.ReadAllBytes(config);
            var backup = Path.Combine(root, "transaction-backup-" + readOnly);
            if (readOnly)
                File.SetAttributes(config, FileAttributes.ReadOnly);
            try
            {
                LuaLoader.Install(newArchive, steam, state, Hash(newArchive), backupRoot: backup);
            }
            finally { if (readOnly) File.SetAttributes(config, FileAttributes.Normal); }
            check(LuaLoader.Files.All(name => File.ReadAllText(Path.Combine(steam, name)) == "MZ" + new string('b', 100)) && File.ReadAllBytes(config).SequenceEqual(configBytes), "stock loader upgrade leaves all BST configuration byte-identical, including read-only config: " + readOnly);
            check(File.ReadAllBytes(Directory.GetFiles(backup, "loader-state.json", SearchOption.AllDirectories).Single()).SequenceEqual(stateBytes), "stock loader upgrade backs up the old managed state");
            check(LuaLoader.ManagedVersion(steam, state) == LuaLoader.Version, "component version from managed file hashes");
            LuaLoader.Install(oldArchive, steam, state, Hash(oldArchive), backupRoot: backup, reinstall: true);
            check(Directory.GetFiles(backup, "loader-state.json", SearchOption.AllDirectories).Length == 2 &&
                LuaLoader.Files.All(name => File.ReadAllText(Path.Combine(steam, name)) == "MZ" + new string('a', 100)), "reinstall replaces same-version managed files and saves a backup");
            File.WriteAllText(Path.Combine(steam, LuaLoader.Files[0]), "custom");
            try
            {
                LuaLoader.Install(newArchive, steam, state, Hash(newArchive), reinstall: true);
                throw new Exception("custom loader overwritten");
            }
            catch (InvalidOperationException) { }
            check(LuaLoader.ManagedVersion(steam, state) == null && File.ReadAllText(Path.Combine(steam, LuaLoader.Files[0])) == "custom",
                "reinstall preserves user-modified files");
        }
        var fresh = Path.Combine(root, "transaction-state-failure");
        Directory.CreateDirectory(fresh);
        File.WriteAllText(Path.Combine(fresh, "steam.exe"), "");
        var stateDirectory = Path.Combine(fresh, "state.json");
        Directory.CreateDirectory(stateDirectory);
        try
        {
            LuaLoader.Install(newArchive, fresh, stateDirectory, Hash(newArchive));
            throw new Exception("Expected state failure");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { check(LuaLoader.Files.All(name => !File.Exists(Path.Combine(fresh, name))) && !File.Exists(Path.Combine(fresh, "opensteamtool.toml")), "state-write failure rolls back a fresh installation completely"); }
        if (OperatingSystem.IsWindows())
        {
            var steam = Path.Combine(root, "transaction-upgrade-state-failure");
            Directory.CreateDirectory(steam);
            File.WriteAllText(Path.Combine(steam, "steam.exe"), "");
            var state = Path.Combine(steam, "state.json");
            LuaLoader.Install(oldArchive, steam, state, Hash(oldArchive), "old-family-version");
            var original = File.ReadAllBytes(state);
            File.SetAttributes(state, FileAttributes.ReadOnly);
            try
            {
                try
                {
                    LuaLoader.Install(newArchive, steam, state, Hash(newArchive));
                    throw new Exception("Expected read-only state failure");
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    check(LuaLoader.Files.All(name => File.ReadAllText(Path.Combine(steam, name)) == "MZ" + new string('a', 100)) && File.ReadAllBytes(state).SequenceEqual(original), "state-write failure restores old DLLs and state during a loader upgrade");
                }
            }
            finally { File.SetAttributes(state, FileAttributes.Normal); }
        }
    }
}
