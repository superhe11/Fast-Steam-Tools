using Fst.Core;
using System.Diagnostics;

namespace Fst.App;

internal sealed class MaintenanceForm : FstWindow
{
    private readonly Settings settings;
    private readonly Label result;
    private readonly Action refresh;
    private bool busy;

    internal MaintenanceForm(Settings settings, CdpInjector injector, RyuuSession session, FamilyModuleService? family, Action connect)
        : base("FST", new Size(660, 632))
    {
        this.settings = settings;
        var title = UiTheme.Label("Diagnostics", new Rectangle(20, 60, 350, 34), 16, bold: true);
        var backups = UiTheme.Button("Backups", new Rectangle(384, 58, 256, 38));
        backups.Click += (_, _) =>
        {
            try
            {
                using var dialog = new BackupForm(settings);
                dialog.ShowDialog(this);
            }
            catch (Exception e) { result!.Text = L.T(e.Message); }
        };
        Controls.AddRange([title, backups]);
        var info = UiTheme.Card(new Rectangle(20, 108, 620, 202));
        Controls.Add(info);
        Label Row(int index, string name)
        {
            var top = 10 + index * 36;
            info.Controls.Add(UiTheme.Label(name, new Rectangle(14, top, 174, 34), 10, true));
            var value = UiTheme.Label("", new Rectangle(194, top, 412, 34), 9);
            value.AutoEllipsis = true;
            info.Controls.Add(value);
            return value;
        }
        var steam = Row(0, "Steam");
        var store = Row(1, "Steam Store");
        var ryuu = Row(2, "Ryuu");
        var loader = Row(3, "BetterSteamTools");
        var module = Row(4, "Family module");
        var sessionButton = UiTheme.Button("Connection", new Rectangle(20, 322, 304, 38));
        sessionButton.Click += (_, _) => connect();
        var restart = UiTheme.Button("Restart Steam", new Rectangle(336, 322, 304, 38));
        restart.Click += (_, _) => Run(async () =>
        {
            await SteamControl.RestartAsync(settings);
            return "";
        });
        Controls.AddRange([sessionButton, restart]);
        var panel = UiTheme.Card(new Rectangle(20, 374, 620, 130));
        var target = UiTheme.Label(L.F("Supported version: {0}", "BetterSteamTools " + LuaLoader.Version), new Rectangle(14, 8, 590, 23), 10);
        var automatic = new FstCheckBox { Text = L.T("Check every 6 hours when Steam is closed"), Checked = settings.AutoUpdateComponents, Bounds = new Rectangle(14, 35, 590, 30) };
        automatic.CheckedChanged += (_, _) =>
        {
            if (automatic.Checked == settings.AutoUpdateComponents)
                return;
            settings.AutoUpdateComponents = automatic.Checked;
            try
            {
                settings.Save();
            }
            catch (Exception e)
            {
                settings.AutoUpdateComponents = !automatic.Checked;
                automatic.Checked = settings.AutoUpdateComponents;
                result!.Text = L.T(e.Message);
            }
        };
        var update = UiTheme.Button("Update components", new Rectangle(14, 78, 290, 38));
        var reinstall = UiTheme.Button("Reinstall", new Rectangle(316, 78, 290, 38));
        void Components(bool force) => Run(async () =>
        {
            await Task.Run(() => Maintenance.Components(settings, force, CancellationToken.None));
            return L.T("Components are up to date.");
        });
        update.Click += (_, _) => Components(false);
        reinstall.Click += (_, _) => Components(true);
        panel.Controls.AddRange([target, automatic, update, reinstall]);
        Controls.Add(panel);
        var fst = UiTheme.Button("Update FST", new Rectangle(336, 518, 304, 38), true);
        fst.Click += (_, _) => UpdateFst();
        result = UiTheme.Label("", new Rectangle(20, 567, 620, 56), 9, muted: true);
        result.AutoEllipsis = true;
        Controls.AddRange([UiTheme.Label("FST  v" + Maintenance.Version.ToString(3), new Rectangle(20, 518, 290, 38), 12, bold: true), fst, result]);
        refresh = () =>
        {
            try
            {
                steam.Text = L.T(injector.Connected ? "Steam connected" : Maintenance.SteamRunning() ? "Waiting for Steam" : "Steam is closed");
                store.Text = injector.Connected && injector.StoreTabs > 0 ? L.F("Store tabs: {0}", injector.StoreTabs) : L.T("Open the store in Steam.");
                ryuu.Text = session.Connected ? (string.IsNullOrWhiteSpace(session.Username) ? L.T("Ryuu connected") : session.Username) : L.T("Sign in with Discord");
                module.Text = settings.FamilyCompatibilityEnabled ? SettingsForm.FamilyModuleStatus(family?.State) : L.T("Disabled");
                if (module.Text.Length == 0)
                    module.Text = L.T("Waiting for Steam");
                if (!busy)
                    loader.Text = Maintenance.LoaderStatus(settings);
                automatic.Checked = settings.AutoUpdateComponents;
                foreach (var b in new Control[] { backups, restart, update, reinstall, fst, automatic })
                    b.Enabled = !busy && !SteamControl.Busy;
            }
            catch (Exception e) { result.Text = L.T(e.Message); }
        };
        var timer = new System.Windows.Forms.Timer { Interval = 5000 };
        timer.Tick += (_, _) => refresh();
        Load += (_, _) => { refresh(); timer.Start(); };
        FormClosing += (_, e) => { if (busy && e.CloseReason == CloseReason.UserClosing) e.Cancel = true; };
        Disposed += (_, _) => timer.Dispose();
    }

    internal void UpdateFst() => Run(async () =>
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var update = await FstUpdate.CheckAsync(Maintenance.Version, budget.Token);
        if (update == null)
            return L.T("FST is up to date.");
        if (!Maintenance.Installed)
        {
            Process.Start(new ProcessStartInfo($"https://github.com/{AppNews.Repository}/releases/tag/{update.Tag}") { UseShellExecute = true });
            return L.T("Use the installer for this copy of FST.");
        }
        if (MessageBox.Show(this, L.F("Install FST {0} and restart the app?", update.Tag), "FST",
            MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            return "";
        result.Text = L.F("Downloading FST {0}…", update.Tag);
        var path = await update.DownloadAsync(Path.Combine(Settings.DataRoot, "updates"), budget.Token);
        Maintenance.LaunchUpdate(path);
        busy = false;
        Application.Exit();
        return "";
    });

    private async void Run(Func<Task<string>> action)
    {
        if (busy || SteamControl.Busy)
            return;
        busy = true;
        var held = false;
        try
        {
            SteamControl.Begin(SteamControl.Install);
            held = true;
            refresh();
            result.Text = L.T("Checking…");
            var message = await action();
            if (!IsDisposed)
                result.Text = message;
        }
        catch (Exception e)
        {
            JobService.Log("{0}", e.Message);
            if (!IsDisposed)
                result.Text = L.T(e.Message);
        }
        finally
        {
            if (held)
                SteamControl.End();
            busy = false;
            if (!IsDisposed)
                refresh();
        }
    }
}

internal sealed class BackupForm : FstWindow
{
    internal BackupForm(Settings settings) : base("FST", new Size(660, 594))
    {
        var list = new ListBox { Bounds = new Rectangle(20, 107, 620, 150), BorderStyle = BorderStyle.None, BackColor = UiTheme.Surface, ForeColor = UiTheme.Ink, Font = UiTheme.Font() };
        var preview = new TextBox { Bounds = new Rectangle(20, 274, 620, 175), Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, BackColor = UiTheme.Surface, ForeColor = UiTheme.Ink, Font = UiTheme.Font(9), BorderStyle = BorderStyle.None };
        var status = UiTheme.Label("", new Rectangle(20, 460, 620, 51), 9, true);
        var restore = UiTheme.Button("Restore", new Rectangle(336, 526, 304, 40), true);
        var cancel = UiTheme.Button("Back", new Rectangle(20, 526, 304, 40));
        cancel.Click += (_, _) => Close();
        Controls.AddRange([UiTheme.Label("Backups", new Rectangle(20, 59, 620, 36), 16, bold: true), list, preview, status, restore, cancel]);
        list.SelectedIndexChanged += (_, _) =>
        {
            preview.Text = (list.SelectedItem as BackupPoint)?.Preview ?? "";
            restore.Enabled = list.SelectedIndex >= 0;
            status.Text = L.T("A backup will be made before restoring.");
        };
        void Reload(string? undoPath = null)
        {
            var (points, selectedIndex, message) = Maintenance.Backups(settings).ListForDisplay(undoPath);
            list.Items.Clear();
            list.Items.AddRange(points);
            list.SelectedIndex = selectedIndex;
            restore.Enabled = list.SelectedIndex >= 0;
            status.Text = message;
        }
        var saving = false;
        FormClosing += (_, e) => e.Cancel = saving;
        restore.Click += async (_, _) =>
        {
            if (list.SelectedItem is not BackupPoint point || saving ||
                MessageBox.Show(this, L.T("Apply the listed changes? A backup will be made first."), "FST", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return;
            var held = false;
            try
            {
                SteamControl.Begin(SteamControl.Install);
                held = saving = true;
                list.Enabled = restore.Enabled = false;
                var undo = await Task.Run(() => Maintenance.Backups(settings).Restore(point));
                JobService.Log("{0}", undo);
                Reload(undo);
            }
            catch (Exception e) { status.Text = L.T(e.Message); }
            finally
            {
                if (held)
                    SteamControl.End();
                saving = false;
                list.Enabled = true;
                restore.Enabled = list.SelectedIndex >= 0;
            }
        };
        Reload();
    }
}
