using Avalonia.Controls;
using Fst.App;
using Fst.Core;

namespace Fst.Linux;

public sealed partial class DesktopApp
{
    private void OpenDiagnostics()
    {
        var window = Window(584);
        var report = Text("", 14);
        var warning = Text("", 13, true);
        void Refresh()
        {
            string FileState(string path) => L.T(File.Exists(path) ? "Installed" : "Missing files");
            report.Text = string.Join("\n\n",
                "FST  v" + typeof(DesktopApp).Assembly.GetName().Version!.ToString(3),
                L.T(!File.Exists(Path.Combine(settings.SteamRoot, "steam.sh")) ? "Steam folder not found. Check Folders." :
                    injector.Connected ? "Steam connected" : "Waiting for Steam"),
                L.T("Steam Store") + "   " + (injector.Connected && injector.StoreTabs > 0 ? L.F("Store tabs: {0}", injector.StoreTabs) : L.T("Open the store in Steam.")),
                "Ryuu   " + (session.Connected ? (string.IsNullOrWhiteSpace(session.Username) ? L.T("Ryuu connected") : session.Username) : L.T("Sign in with Discord")),
                "SLSsteam   " + FileState(settings.SlsLibrary),
                "LumaLinux   " + FileState(settings.LumaLibrary),
                "steamidra_lite.py   " + FileState(LumaBackend.FindTool(settings)));
            warning.Text = health?.Message ?? "";
            warning.IsVisible = warning.Text.Length > 0;
        }
        var body = Stack(Text("Diagnostics", 20), Card(Stack(report, warning)),
            Row(Button("Folders", OpenPaths), Button("Connection", OpenConnection), "*,*"),
            Row(Button("Logs", OpenLogs), Button("Restart Steam", () => RunUi(async () =>
            {
                using var lease = jobs.BeginMaintenance();
                await SteamControl.RestartAsync(settings);
            })), "*,*"));
        window.Content = Frame(window, new ScrollViewer { Content = body });
        void Tick(object? sender, EventArgs e) => Refresh();
        timer.Tick += Tick;
        window.Closed += (_, _) => timer.Tick -= Tick;
        Refresh();
        window.Show();
    }

    private void OpenBackups()
    {
        var window = Window(614);
        var list = new ListBox { Height = 146 };
        var detail = Text("", 12);
        var status = Text("", 12, true);
        var confirm = false;
        var saving = false;
        Button restore = null!;
        restore = Button("Restore", () => RunUi(Restore), true);
        void Reset()
        {
            confirm = false;
            LocalizedLabels.Set(restore, "Restore");
            detail.Text = (list.SelectedItem as BackupPoint)?.Preview ?? "";
            restore.IsEnabled = list.SelectedItem != null;
        }
        void Reload()
        {
            var catalog = LinuxBackups.Create(settings);
            var points = catalog.List();
            list.ItemsSource = points;
            list.SelectedIndex = points.Length > 0 ? 0 : -1;
            Reset();
            status.Text = L.T(points.Length > 0 ? "A backup will be made before restoring." : "No backups available.");
            if (catalog.Unavailable > 0)
                status.Text += " " + L.F("Unavailable: {0}", catalog.Unavailable);
        }
        async Task Restore()
        {
            if (saving || list.SelectedItem is not BackupPoint point)
                return;
            if (!confirm)
            {
                confirm = true;
                LocalizedLabels.Set(restore, "Confirm restore");
                status.Text = L.T("Apply the listed changes? A backup will be made first.");
                return;
            }
            using var lease = jobs.BeginMaintenance();
            saving = true;
            list.IsEnabled = restore.IsEnabled = false;
            try
            {
                var undo = await Task.Run(() => LinuxBackups.Create(settings).Restore(point));
                JobService.Log("{0}", undo);
                Reload();
                status.Text = L.T("Restored. The newest backup undoes this change.");
            }
            catch (Exception e) { status.Text = L.T(e.Message); }
            finally
            {
                saving = false;
                list.IsEnabled = true;
                Reset();
            }
        }
        list.SelectionChanged += (_, _) => { Reset(); status.Text = L.T("A backup will be made before restoring."); };
        window.Closing += (_, e) => e.Cancel = saving;
        window.Content = Frame(window, Stack(Text("Backups", 20), list, new ScrollViewer { Height = 140, Content = detail },
            status, Row(Button("Back", window.Close), restore, "*,*")));
        try
        {
            Reload();
        }
        catch (Exception e) { restore.IsEnabled = false; status.Text = L.T(e.Message); }
        window.Show();
    }
}
