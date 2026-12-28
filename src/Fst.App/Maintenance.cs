using Fst.Core;
using System.Diagnostics;

namespace Fst.App;

internal static class Maintenance
{
    internal static readonly Version Version = typeof(Maintenance).Assembly.GetName().Version!;
    internal static string InstalledExe => Path.Combine(Settings.DataRoot, "bin", "FST.exe");
    internal static bool Installed => string.Equals(Environment.ProcessPath, InstalledExe, StringComparison.OrdinalIgnoreCase);

    internal static bool SteamRunning()
    {
        foreach (var name in new[] { "steam", "steamwebhelper" })
        {
            var processes = Process.GetProcessesByName(name);
            foreach (var p in processes)
                p.Dispose();
            if (processes.Length != 0)
                return true;
        }
        return false;
    }

    private static void RequireStopped() => RequireStopped("Close Steam first.");

    private static void RequireStopped(string message)
    {
        if (SteamRunning())
            throw new InvalidOperationException(L.T(message));
    }

    internal static BackupCatalog Backups(Settings settings) => new(Path.Combine(Settings.DataRoot, "backups"),
        settings.LuaDirectories(), [settings.DepotDirectory, Path.Combine(settings.SteamRoot, "depotcache")], [],
        () => RequireStopped("Close Steam before restoring."));

    internal static string LoaderStatus(Settings settings)
    {
        var root = settings.SteamRoot;
        if (!File.Exists(Path.Combine(root, "steam.exe")))
            return L.T("Steam folder not found. Check Folders.");
        if (LuaLoader.Find(root) == null)
            return L.T("Not installed");
        var version = LuaLoader.ManagedVersion(root, JobService.LoaderStateFile);
        if (version == null)
            return L.T("External or modified loader. Manage it separately.");
        if (LuaLoader.Broken(root, JobService.LoaderStateFile))
            return version + " · " + L.T("Missing files");
        if (JobService.UnsupportedSteamFiles.Length > 0)
            return L.T("BetterSteamTools does not support this Steam build");
        foreach (var p in Process.GetProcessesByName("steam"))
            using (p)
            {
                try
                {
                    if (!string.Equals(p.MainModule?.FileName, Path.Combine(root, "steam.exe"), StringComparison.OrdinalIgnoreCase))
                        continue;
                    var loaded = p.Modules.Cast<ProcessModule>().Any(m =>
                        string.Equals(m.FileName, Path.Combine(root, "OpenSteamTool.dll"), StringComparison.OrdinalIgnoreCase));
                    return version + " · " + L.T(loaded ? "Module loaded" : "Module not detected. Restart Steam.");
                }
                catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
                {
                    return version + " · " + L.T("Unable to check the running module.");
                }
            }
        return version + " · " + L.T("Steam is closed");
    }

    internal static async Task Components(Settings settings, bool reinstall, CancellationToken ct)
    {
        RequireStopped();
        if (!File.Exists(Path.Combine(settings.SteamRoot, "steam.exe")))
            throw new InvalidOperationException(L.T("Steam folder not found. Check Folders."));
        if (LuaLoader.Find(settings.SteamRoot) != null && LuaLoader.ManagedVersion(settings.SteamRoot, JobService.LoaderStateFile) == null)
            throw new InvalidOperationException(L.T("External or modified loader. Manage it separately."));
        if (reinstall || LuaLoader.NeedsInstall(settings.SteamRoot, JobService.LoaderStateFile))
            await LuaLoader.DownloadAndInstallAsync(settings.SteamRoot, Settings.DataRoot, JobService.LoaderStateFile,
                ct: ct, reinstall: true, beforeInstall: RequireStopped);
        RequireStopped();
        await JobService.EnsureLoaderAsync(settings, ct);
    }

    internal static async Task Automatic(Settings settings, CancellationToken ct, Action<string> notify)
    {
        if (SteamControl.Busy || SteamRunning())
            return;
        try
        {
            SteamControl.Begin(SteamControl.Install);
        }
        catch (InvalidOperationException) { return; }
        try
        {
            await Task.Run(() => Components(settings, false, ct), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e)
        {
            JobService.Log("{0}", e.Message);
            if (e is IncompleteInstallRollbackException)
            {
                settings.AutoUpdateComponents = false;
                BatchReporting.TryLog(settings.Save);
                notify(e.Message);
            }
        }
        finally { SteamControl.End(); }
    }

    internal static void LaunchUpdate(string path)
    {
        using var setup = Process.Start(new ProcessStartInfo(path)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(path)!,
            ArgumentList = { "--update-user", Environment.ProcessId.ToString() }
        }) ?? throw new IOException(L.T("Could not verify the FST update."));
    }
}
