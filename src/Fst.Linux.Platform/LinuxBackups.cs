using Fst.Core;
using System.Text.RegularExpressions;

namespace Fst.App;

public static class LinuxBackups
{
    public static BackupCatalog Create(Settings settings)
    {
        if (!Path.IsPathFullyQualified(settings.SteamRoot))
            throw new InvalidOperationException(L.T("Steam folder not found. Check Folders."));
        var extra = new HashSet<string>(StringComparer.Ordinal)
        {
            settings.SlsConfig, settings.LumaKeys, Path.Combine(Settings.DataRoot, "sls-owned.json"),
            Path.Combine(settings.SteamRoot, "config/config.vdf")
        };
        var libraries = new HashSet<string>(StringComparer.Ordinal) { settings.SteamRoot };
        foreach (var relative in new[] { "steamapps/libraryfolders.vdf", "config/libraryfolders.vdf" })
        {
            var source = Path.Combine(settings.SteamRoot, relative);
            SlsBackend.RejectLinks(source);
            if (!File.Exists(source))
                continue;
            foreach (Match match in Regex.Matches(File.ReadAllText(source), "\"path\"\\s*\"((?:\\\\.|[^\"\\\\])*)\""))
            {
                var path = match.Groups[1].Value.Replace("\\\"", "\"").Replace("\\\\", "\\");
                if (Path.IsPathFullyQualified(path))
                    libraries.Add(Settings.CanonicalDirectory(path));
            }
        }
        return new BackupCatalog(Path.Combine(Settings.DataRoot, "backups"), settings.LuaDirectories(), [settings.DepotDirectory],
            extra.ToArray(), () => SteamControl.RequireStopped("Close Steam before restoring."),
            libraries.Select(p => Path.Combine(p, "steamapps")).ToArray());
    }
}
