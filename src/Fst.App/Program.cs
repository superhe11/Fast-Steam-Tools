using Microsoft.Win32;
using System.Diagnostics;
using System.Text.Json;
using Fst.Core;

namespace Fst.App;

internal static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        try
        {
            var importIndex = Array.IndexOf(args, "--ryuu-config");
            var settings = Settings.Load(importIndex >= 0 ? args[importIndex + 1] : null);
            L.Reload(Path.Combine(AppContext.BaseDirectory, "locales"), Path.Combine(Settings.DataRoot, "locales"));
            L.Language = settings.Language;
            foreach (var error in L.LoadErrors)
                try
                {
                    JobService.Log("Could not load locale: {0}", error);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            if (args.Contains("--preview-en"))
                L.Language = "en";
            if (args.Contains("--install-user"))
            {
                if (File.Exists(Path.Combine(settings.SteamRoot, "steam.exe")))
                    SteamControl.EnsureDebugMarker(settings);
                Startup.Set(!args.Contains("--no-startup"));
                // The setup stops FST first, possibly mid-rollback: bring set-aside loader files back before checking for a loader.
                SteamControl.RecoverLoader();
                // Leave time for the verified loader archive, signature mirrors and the Steam restart.
                var loaderReady = false;
                if (File.Exists(Path.Combine(settings.SteamRoot, "steam.exe")))
                    try
                    {
                        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(240));
                        JobService.EnsureLoaderAsync(settings, budget.Token).GetAwaiter().GetResult();
                        loaderReady = true;
                    }
                    catch (Exception e) { JobService.Log("Could not install BetterSteamTools: {0}", e.Message); Environment.ExitCode = 1; }
                if (loaderReady && args.Contains("--restart-steam") && File.Exists(Path.Combine(settings.SteamRoot, "steam.exe")))
                    SteamControl.RestartAsync(settings).GetAwaiter().GetResult();
                return;
            }
            if (args.Contains("--forget-ryuu"))
            {
                SecretStore.Delete();
                settings.RyuuImportAttempted = true;
                settings.Save();
                return;
            }
            if (args.Contains("--open-data"))
            {
                Application.Run(new FilesForm());
                return;
            }
            if (args.Contains("--verify-language"))
            {
                var original = L.Language;
                L.Language = "ru";
                JobService.Log("Log language check.");
                var ru = File.ReadAllText(Path.Combine(Settings.DataRoot, "fst.log")).Contains("Проверка языка логов.");
                L.Language = "en";
                AppLog.Rebuild();
                var en = File.ReadAllText(Path.Combine(Settings.DataRoot, "fst.log")).Contains("Log language check.");
                L.Language = original;
                AppLog.Rebuild();
                File.WriteAllText(Path.Combine(Settings.DataRoot, "language-check.json"), JsonSerializer.Serialize(new
                {
                    result = ru && en ? "PASS" : "FAIL",
                    ru,
                    en
                }));
                if (!ru || !en)
                    Environment.ExitCode = 1;
                return;
            }
            if (args.Contains("--verify-tray"))
            {
                using var menu = new ContextMenuStrip();
                menu.Items.Add("FST");
                using var popup = new TrayMenu(menu);
                using var host = new Form { Size = new Size(120, 80), ShowInTaskbar = false };
                host.Shown += async (_, _) =>
                {
                    popup.Show();
                    await Task.Delay(350);
                    var opened = menu.Visible;
                    using var other = new Form { Size = new Size(120, 80), ShowInTaskbar = false };
                    other.Show();
                    other.Activate();
                    await Task.Delay(350);
                    var closed = !menu.Visible;
                    File.WriteAllText(Path.Combine(Settings.DataRoot, "tray-check.json"), JsonSerializer.Serialize(new
                    {
                        result = opened && closed ? "PASS" : "FAIL",
                        opened,
                        closed
                    }));
                    if (!opened || !closed)
                        Environment.ExitCode = 1;
                    other.Close();
                    host.Close();
                };
                Application.Run(host);
                return;
            }
            if (args.Contains("--verify-reconnect"))
            {
                var session = new RyuuSession();
                using var connection = new ConnectForm(session, automatic: false);
                connection.Shown += async (_, _) =>
                {
                    try
                    {
                        await connection.VerifyReconnectAsync();
                        connection.Refresh();
                        var folder = Path.Combine(Settings.DataRoot, "ui-preview");
                        Directory.CreateDirectory(folder);
                        using var image = new Bitmap(connection.Width, connection.Height);
                        connection.DrawToBitmap(image, connection.ClientRectangle);
                        image.Save(Path.Combine(folder, "reconnected.png"));
                        File.WriteAllText(Path.Combine(folder, "reconnect-check.json"), JsonSerializer.Serialize(new
                        {
                            result = "PASS",
                            connected = session.Connected,
                            saved = SecretStore.Read().Length > 0
                        }));
                    }
                    catch { File.WriteAllText(Path.Combine(Settings.DataRoot, "reconnect-error.txt"), "Automatic reconnect failed."); Environment.ExitCode = 1; }
                    finally { connection.Close(); }
                };
                Application.Run(connection);
                return;
            }
            if (args.Contains("--preview-ui") || args.Contains("--preview-en"))
            {
                var session = new RyuuSession();
                session.VerifyAsync().GetAwaiter().GetResult();
                var jobs = new JobService(settings, session, _ => { }, () => { });
                if (args.Contains("--preview-unsupported"))
                    JobService.UnsupportedSteamFiles = ["steamclient64.dll", "steamui.dll"];
                var injector = new CdpInjector(jobs);
                var output = Path.Combine(Settings.DataRoot, "ui-preview", L.Language);
                Directory.CreateDirectory(output);
                using var preview = new SettingsForm(settings, injector, session, jobs, () => { });
                preview.Shown += async (_, _) =>
                {
                    using (var picture = new Bitmap(preview.Width, preview.Height))
                    {
                        preview.DrawToBitmap(picture, preview.ClientRectangle);
                        picture.Save(Path.Combine(output, "main.png"));
                    }
                    using var connection = new ConnectForm(session, automatic: false);
                    connection.Show();
                    connection.Refresh();
                    using (var picture = new Bitmap(connection.Width, connection.Height))
                    {
                        connection.DrawToBitmap(picture, connection.ClientRectangle);
                        picture.Save(Path.Combine(output, "connect.png"));
                    }
                    connection.Close();
                    using var paths = new PathsForm(settings);
                    paths.Show();
                    paths.Refresh();
                    using (var picture = new Bitmap(paths.Width, paths.Height))
                    {
                        paths.DrawToBitmap(picture, paths.ClientRectangle);
                        picture.Save(Path.Combine(output, "paths.png"));
                    }
                    paths.Close();
                    using var files = new FilesForm();
                    files.Show();
                    files.Refresh();
                    using (var picture = new Bitmap(files.Width, files.Height))
                    {
                        files.DrawToBitmap(picture, files.ClientRectangle);
                        picture.Save(Path.Combine(output, "files.png"));
                    }
                    files.Close();
                    using var library = new LibraryForm(settings, jobs.Cart, preview: true);
                    library.Show();
                    await Task.Delay(1500);
                    library.SelectForPreview();
                    library.Refresh();
                    using (var picture = new Bitmap(library.Width, library.Height))
                    {
                        library.DrawToBitmap(picture, library.ClientRectangle);
                        picture.Save(Path.Combine(output, "library.png"));
                    }
                    library.Close();
                    using var uninstall = new UninstallForm(settings, session);
                    uninstall.Show();
                    uninstall.Refresh();
                    using (var picture = new Bitmap(uninstall.Width, uninstall.Height))
                    {
                        uninstall.DrawToBitmap(picture, uninstall.ClientRectangle);
                        picture.Save(Path.Combine(output, "uninstall.png"));
                    }
                    uninstall.Close();
                    preview.Close();
                };
                Application.Run(preview);
                return;
            }
            if (args.Contains("--diagnose") || args.Contains("--verify-ryuu"))
            {
                var session = new RyuuSession();
                if (args.Contains("--verify-ryuu"))
                    session.VerifyAsync().GetAwaiter().GetResult();
                var status = new
                {
                    settings.SteamRoot,
                    settings.LuaDirectory,
                    settings.DepotDirectory,
                    additionalLuaDirectories = settings.ActiveLuaDirectories(),
                    steamExists = File.Exists(Path.Combine(settings.SteamRoot, "steam.exe")),
                    luaLoader = LuaLoader.Find(settings.SteamRoot),
                    source = "ryuu",
                    hasSavedConnection = !string.IsNullOrEmpty(SecretStore.Read()),
                    ryuuStatus = session.Status,
                    settings.AutoUpdate,
                    settings.MirrorManifests,
                    settings.RestartAfterInstall
                };
                File.WriteAllText(Path.Combine(Settings.DataRoot, "diagnostics.json"), JsonSerializer.Serialize(status, new JsonSerializerOptions { WriteIndented = true }));
                return;
            }
            if (args.Contains("--setup"))
            {
                if (!File.Exists(Path.Combine(settings.SteamRoot, "steam.exe")))
                    throw new InvalidOperationException("Укажите папку Steam в настройках FST.");
                SteamControl.EnsureDebugMarker(settings);
                Startup.Set(true);
                JobService.Log("Setup complete: startup enabled, Steam prepared.");
            }
            using var mutex = new Mutex(true, @"Local\FST.Tray." + Environment.UserName, out var first);
            if (args.Contains("--rollback-steam"))
            {
                // Same rollback as the main window button, for diagnostics and scripted checks. It holds the tray mutex,
                // so a running tray cannot install games or the loader while Steam is being replaced.
                if (!first)
                    throw new InvalidOperationException("FST is already running. Roll Steam back with the button in the FST window.");
                var rollback = SteamControl.DowngradeAsync(settings, text => JobService.Log("{0}", text)).GetAwaiter().GetResult();
                File.WriteAllText(Path.Combine(Settings.DataRoot, "rollback-check.json"), JsonSerializer.Serialize(new
                {
                    result = "PASS",
                    rollback.Version,
                    rollback.UpdatesBlocked
                }));
                return;
            }
            if (!first)
                return;
            if (Maintenance.Installed)
                FstUpdate.CleanupInstallers(Path.Combine(Settings.DataRoot, "updates"));
            L.Changed += () => { settings.Language = L.Language; settings.Save(); };
            Application.Run(new TrayContext(settings, importIndex >= 0 ? args[importIndex + 1] : null, args.Contains("--show")));
        }
        catch (Exception e)
        {
            Environment.ExitCode = 1;
            Directory.CreateDirectory(Settings.DataRoot);
            JobService.Log("FST error: {0}", e.GetType().Name + ": " + L.T(e.Message));
            if (!args.Contains("--background"))
                MessageBox.Show(L.T(e.Message), "FST", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}

internal static class Startup
{
    public static bool Enabled => Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Run", "FST", null) != null;
    public static void Set(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
        if (enabled)
            key.SetValue("FST", "\"" + Environment.ProcessPath + "\" --background");
        else
            key.DeleteValue("FST", false);
    }
}

internal sealed class TrayContext : ApplicationContext
{
    private readonly JobService jobs;
    private readonly FamilyModuleService familyModule;
    private readonly NotifyIcon tray;
    private readonly CancellationTokenSource cancellation = new();
    private readonly CdpInjector injector;
    private readonly Settings settings;
    private readonly RyuuSession session;
    private ConnectForm? connectionForm;
    private SettingsForm? form;
    private BatchStatusForm? batchForm;
    private string? shownBatchId;
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 3000 };
    private readonly Control dispatcher = new();
    private readonly TrayMenu trayMenu;
    private readonly AppNewsService news;
    private NewsForm? newsForm;
    private readonly HashSet<string> notifiedNews = new(StringComparer.Ordinal);
    public TrayContext(Settings settings, string? ryuuConfig, bool showWindow = false)
    {
        this.settings = settings;
        familyModule = new FamilyModuleService(settings);
        _ = Task.Run(() => familyModule.RunAsync(cancellation.Token));
        dispatcher.CreateControl();
        news = new AppNewsService(Path.Combine(Settings.DataRoot, "news.json"), "windows", typeof(Program).Assembly.GetName().Version!);
        _ = news.RunAsync(cancellation.Token);
        session = new RyuuSession();
        var menu = new ContextMenuStrip { BackColor = UiTheme.Surface, ForeColor = UiTheme.Ink, Font = UiTheme.Font(10), ShowImageMargin = false, Renderer = new FstMenuRenderer() };
        menu.Items.Add("Open FST", null, (_, _) => ShowSettings());
        menu.Items.Add("Connect Ryuu", null, (_, _) => ShowConnection());
        menu.Items.Add("News and updates", null, (_, _) => ShowNews());
        menu.Items.Add("Open logs", null, (_, _) => Shell.OpenLogs());
        menu.Items.Add("Restart Steam", null, async (_, _) =>
        {
            var acquired = false;
            try
            {
                SteamControl.Begin(SteamControl.Install);
                acquired = true;
                await SteamControl.RestartAsync(settings);
            }
            catch (Exception e) { Notify(L.T(e.Message)); }
            finally { if (acquired) SteamControl.End(); }
        });
        menu.Items.Add(new ToolStripSeparator());
        trayMenu = new TrayMenu(menu);
        tray = new NotifyIcon { Text = "", Icon = AppIcon.Load(), Visible = true };
        tray.MouseClick += (_, e) => { if (e.Button is MouseButtons.Left or MouseButtons.Right) trayMenu.Show(); };
        jobs = new JobService(settings, session, Notify, () => dispatcher.BeginInvoke(ShowConnection), text => dispatcher.BeginInvoke(() =>
        {
            if (batchForm is null || batchForm.IsDisposed)
                batchForm = new BatchStatusForm(jobs!.CancelBatch);
            batchForm.ShowResult(text);
        }));
        menu.Items.Add("Exit", null, (_, _) => { if (SteamControl.DowngradeActive) Notify(L.T("Steam rollback in progress. Please wait.")); else if (jobs.IsBusy || SteamControl.Busy) Notify(L.T("Wait for the installation to finish.")); else ExitThread(); });
        foreach (ToolStripItem item in menu.Items)
            item.Tag = item.Text;
        TranslateMenu();
        L.Changed += TranslateMenu;
        void TranslateMenu()
        {
            foreach (ToolStripItem item in menu.Items)
                item.Text = L.T((string?)item.Tag ?? "");
        }
        injector = new CdpInjector(jobs);
        _ = Task.Run(async () => { try { await injector.RunAsync(cancellation.Token); } catch (OperationCanceledException) { } catch (Exception e) { JobService.Log("Store UI injection failed: {0}", e.Message); } });
        var nextComponents = DateTime.UtcNow.AddMinutes(1);
        timer.Tick += (_, _) =>
        {
            if (settings.AutoUpdateComponents && DateTime.UtcNow >= nextComponents && !SteamControl.Busy)
            {
                nextComponents = DateTime.UtcNow.AddMinutes(1);
                if (!Maintenance.SteamRunning())
                {
                    nextComponents = DateTime.UtcNow.AddHours(6);
                    _ = Maintenance.Automatic(settings, cancellation.Token, Notify);
                }
            }
            var items = news.Items(L.Language);
            var fresh = items.Count(item => item.Unread && notifiedNews.Add(item.Id));
            if (fresh > 0)
                Notify(L.F("New FST messages: {0}. Open News and updates to read them.", fresh));
            var unread = items.Count(item => item.Unread);
            tray.Text = NewsTrayText(unread);
            newsForm?.RefreshNews();
            form?.RefreshStatus();
            connectionForm?.RefreshStatus();
            var active = jobs.ActiveBatch;
            if (active != null && active.Job.State is not ("complete" or "partial" or "failed" or "cancelled"))
            {
                if (batchForm is null || batchForm.IsDisposed)
                    batchForm = new BatchStatusForm(jobs.CancelBatch);
                batchForm.ShowProgress(active);
                if (shownBatchId != active.JobId)
                {
                    shownBatchId = active.JobId;
                    batchForm.Show();
                }
            }
            else
                shownBatchId = null;
        };
        timer.Start();
        if (!settings.RyuuImportAttempted)
        {
            settings.RyuuImportAttempted = true;
            settings.Save();
        }
        _ = Task.Run(async () => { try { await session.MaintainAsync(cancellation.Token); } catch (OperationCanceledException) { } catch { JobService.Log("Ryuu connection maintenance stopped."); } });
        JobService.Log("FST started. Source: Ryuu. Connection stored in Windows Credential Manager.");
        if (File.Exists(Path.Combine(settings.SteamRoot, "steam.exe")))
            _ = Task.Run(() => PrepareLoaderOnStartupAsync(async () =>
            {
                SteamControl.RecoverLoader();
                return await JobService.EnsureLoaderAsync(settings, cancellation.Token);
            }, () => SteamControl.RestartAsync(settings), e => JobService.Log("Could not install BetterSteamTools: {0}", e.Message),
                Notify, cancellation.Token));
        if (showWindow)
            ShowSettings();
    }

    internal static async Task PrepareLoaderOnStartupAsync(Func<Task<bool>> prepare, Func<Task> restart,
        Action<Exception> log, Action<string> notify, CancellationToken ct, TimeSpan? retryDelay = null)
    {
        var retryRestart = false;
        for (var attempt = 0; attempt < 3 && !ct.IsCancellationRequested; attempt++)
        {
            var acquired = false;
            try
            {
                SteamControl.Begin(SteamControl.Install);
                acquired = true;
                if (await prepare() || retryRestart)
                    await restart();
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (IncompleteInstallRollbackException e)
            {
                log(e);
                notify(L.F("Rollback was incomplete. Backup and diagnostics: {0}", e.BackupDirectory));
                return;
            }
            catch (Exception e)
            {
                retryRestart |= acquired;
                log(e);
                if (attempt == 2)
                    notify(L.T(e.Message));
            }
            finally { if (acquired) SteamControl.End(); }
            try
            {
                await Task.Delay(retryDelay ?? TimeSpan.FromSeconds(15), ct);
            }
            catch (OperationCanceledException) { return; }
        }
    }

    internal static string NewsTrayText(int unread)
    {
        var text = unread > 0 ? L.F("FST: {0} unread messages", unread) : "Fast Steam Tools";
        const int maxLength = 127;
        if (text.Length <= maxLength)
            return text;
        var length = maxLength;
        if (char.IsHighSurrogate(text[length - 1]) && char.IsLowSurrogate(text[length]))
            length--;
        return text[..length];
    }
    private void ShowSettings()
    {
        if (form is null || form.IsDisposed)
            form = new SettingsForm(settings, injector, session, jobs, ShowConnection, news, ShowNews, familyModule);
        form.Show();
        form.Activate();
        if (batchForm is { IsDisposed: false })
        {
            batchForm.Show();
            batchForm.Activate();
        }
    }
    private void ShowConnection()
    {
        if (connectionForm is null || connectionForm.IsDisposed)
            connectionForm = new ConnectForm(session);
        connectionForm.Show();
        connectionForm.Activate();
    }
    private void ShowNews()
    {
        if (newsForm is null || newsForm.IsDisposed)
            newsForm = new NewsForm(news, cancellation.Token, () => { ShowSettings(); form!.OpenMaintenance(true); });
        newsForm.Show();
        newsForm.Activate();
    }
    private void Notify(string text)
    {
        if (dispatcher.IsDisposed)
            return;
        dispatcher.BeginInvoke(() => tray.ShowBalloonTip(5000, "FST", text, ToolTipIcon.Info));
    }
    private static Icon CreateIcon()
    {
        using var bitmap = new Bitmap(32, 32);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.Clear(Color.FromArgb(32, 36, 42));
        using var font = new Font("Segoe UI", 18, FontStyle.Bold);
        graphics.DrawString("F", font, Brushes.White, 4, 0);
        var handle = bitmap.GetHicon();
        try
        {
            return (Icon)Icon.FromHandle(handle).Clone();
        }
        finally { DestroyIcon(handle); }
    }
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
    protected override void ExitThreadCore()
    {
        cancellation.Cancel();
        timer.Dispose();
        tray.Visible = false;
        tray.Icon?.Dispose();
        tray.Dispose();
        trayMenu.Dispose();
        form?.Dispose();
        connectionForm?.Dispose();
        newsForm?.Dispose();
        dispatcher.Dispose();
        base.ExitThreadCore();
    }
}
