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
            var failed = false;
            try
            {
                LuaLoader.Install(newArchive, steam, state, Hash(newArchive), configureFamily: true, backupRoot: backup);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { failed = true; }
            finally { if (readOnly) File.SetAttributes(config, FileAttributes.Normal); }
            check(failed, "configuration failure interrupts loader installation: " + readOnly);
            check(LuaLoader.Files.All(name => File.ReadAllText(Path.Combine(steam, name)) == "MZ" + new string('a', 100)) && File.ReadAllBytes(state).SequenceEqual(stateBytes) && File.ReadAllBytes(config).SequenceEqual(configBytes), "configuration failure restores every DLL, state and original config: " + readOnly);
            check(!Directory.EnumerateFiles(steam, "*.fst-*").Any(), "successful rollback leaves no replacement or temporary files: " + readOnly);
        }
        var fresh = Path.Combine(root, "transaction-state-failure");
        Directory.CreateDirectory(fresh);
        File.WriteAllText(Path.Combine(fresh, "steam.exe"), "");
        var stateDirectory = Path.Combine(fresh, "state.json");
        Directory.CreateDirectory(stateDirectory);
        try
        {
            LuaLoader.Install(newArchive, fresh, stateDirectory, Hash(newArchive), configureFamily: true);
            throw new Exception("Expected state failure");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { check(LuaLoader.Files.All(name => !File.Exists(Path.Combine(fresh, name))) && !File.Exists(Path.Combine(fresh, "opensteamtool.toml")), "state-write failure rolls back a fresh installation completely"); }
    }
}
