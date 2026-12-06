using Fst.Core;

static class FamilySharingConfigTests
{
    public static void Run(string root, Action<bool, string> check)
    {
        var steam = Path.Combine(root, "family-config");
        var backups = Path.Combine(root, "family-backups");
        Directory.CreateDirectory(steam);
        var path = Path.Combine(steam, "opensteamtool.toml");
        const string original = "# keep this comment\r\n[lua]\r\npaths = [\"custom-lua\"]\r\n[stats]\r\nenable_api = false\r\n";
        File.WriteAllText(path, original);
        check(FamilySharingConfig.EnsureDefaults(steam, backups), "first install adds automatic family settings");
        var installed = File.ReadAllText(path);
        check(installed.StartsWith(original) && installed.Contains("all_lua_apps = true") && installed.Contains("all_family_apps = false") && installed.Contains("appids = []"), "automatic Lua scope preserves unrelated settings and contains no manual AppIDs");
        check(File.ReadAllText(Directory.GetFiles(backups).Single()) == original, "original configuration is backed up before editing");
        check(!FamilySharingConfig.EnsureDefaults(steam, backups), "family defaults are idempotent");
        check(FamilySharingConfig.SetEnabled(steam, backups, false) && !FamilySharingConfig.Enabled(steam), "family experiment can be disabled");
        check(!FamilySharingConfig.EnsureDefaults(steam, backups) && !FamilySharingConfig.Enabled(steam), "subsequent installs preserve the user's disabled switch");
        const string custom = "[family_sharing] # manual scope\nexperimental_presence_filter = false # user choice\nappids = [12345]\n[other]\nvalue = 7\n";
        File.WriteAllText(path, custom);
        FamilySharingConfig.EnsureDefaults(steam, backups);
        check(File.ReadAllText(path).Contains("all_lua_apps = false") && File.ReadAllText(path).Contains("appids = [12345]"), "existing manual scope is not silently expanded");
        FamilySharingConfig.SetEnabled(steam, backups, true);
        check(File.ReadAllText(path).Contains("experimental_presence_filter = true # user choice") && File.ReadAllText(path).EndsWith("[other]\nvalue = 7\n"), "toggle preserves inline comments and following sections");
        File.WriteAllText(path, "[family_sharing\n");
        try
        {
            FamilySharingConfig.EnsureDefaults(steam, backups);
            throw new Exception("Expected malformed TOML failure");
        }
        catch (InvalidDataException) { check(File.ReadAllText(path) == "[family_sharing\n", "malformed TOML is preserved and rejected"); }
    }
}
