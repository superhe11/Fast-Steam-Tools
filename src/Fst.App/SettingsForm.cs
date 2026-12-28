using Fst.Core;
namespace Fst.App;

internal sealed class SettingsForm : FstWindow
{
    private readonly JobService jobs;
    private readonly FstButton cartButton;
    private CartForm? cartForm;
    private MaintenanceForm? maintenance;
    private readonly Settings settings;
    private readonly CdpInjector injector;
    private readonly RyuuSession session;
    private readonly Label ryuuTitle, ryuuDetail, steamTitle, steamDetail;
    private readonly FstButton connectButton, restartButton, steamAction;
    private string steamNote = "";
    private readonly FstCheckBox familyMode;
    private bool refreshingFamilyMode;
    private readonly FamilyModuleService? familyModule;
    private readonly AppNewsService? news;
    private readonly FstButton? newsButton;
    private readonly Panel? mainNews, homeContent;
    private readonly Action? openNews;
    private string? mainNewsKey;
    public SettingsForm(Settings settings, CdpInjector injector, RyuuSession session, JobService jobs, Action connect, AppNewsService? news = null, Action? openNews = null, FamilyModuleService? familyModule = null) : base("Fast Steam Tools", new Size(660, 622))
    {
        this.jobs = jobs;
        this.settings = settings;
        this.familyModule = familyModule;
        this.injector = injector;
        this.session = session;
        this.news = news;
        this.openNews = openNews;
        var tools = UiTheme.Button("Maintenance", new Rectangle(292, 12, 208, 28));
        tools.Name = "Maintenance";
        tools.Click += (_, _) => OpenMaintenance();
        Controls.Add(tools);
        tools.BringToFront();
        var ryuu = UiTheme.Card(new Rectangle(20, 68, 620, 104));
        Controls.Add(ryuu);
        ryuuTitle = UiTheme.Label("Ryuu", new Rectangle(18, 16, 370, 31), 18, bold: true);
        ryuu.Controls.Add(ryuuTitle);
        ryuuDetail = UiTheme.Label("Connect through Discord", new Rectangle(18, 59, 370, 38), 9, muted: true);
        ryuu.Controls.Add(ryuuDetail);
        connectButton = UiTheme.Button("Connect", new Rectangle(418, 32, 184, 40), true);
        connectButton.Click += (_, _) => connect();
        ryuu.Controls.Add(connectButton);
        var steam = UiTheme.Card(new Rectangle(20, 186, 620, 104));
        Controls.Add(steam);
        steamTitle = UiTheme.Label("Steam", new Rectangle(18, 16, 365, 27), 14, bold: true);
        steam.Controls.Add(steamTitle);
        steamDetail = UiTheme.Label(settings.SteamRoot, new Rectangle(18, 55, 365, 32), 9, muted: true);
        steam.Controls.Add(steamDetail);
        var restart = restartButton = UiTheme.Button("Restart", new Rectangle(418, 32, 184, 38));
        steam.Controls.Add(restart);
        restart.Click += async (_, _) =>
        {
            restart.Enabled = false;
            var acquired = false;
            try
            {
                SteamControl.Begin(SteamControl.Install);
                acquired = true;
                await JobService.EnsureLoaderAsync(settings);
                await SteamControl.RestartAsync(settings);
                steamNote = "";
            }
            catch (Exception e) { steamNote = L.T(e.Message); }
            finally { if (acquired) SteamControl.End(); if (!IsDisposed) { restart.Enabled = true; RefreshStatus(); } }
        };
        // Shown only when BetterSteamTools does not support the installed Steam, or when FST has blocked Steam updates.
        steamAction = UiTheme.Button("Roll back Steam", new Rectangle(418, 56, 184, 36), true);
        steamAction.Visible = false;
        steam.Controls.Add(steamAction);
        steamAction.Click += async (_, _) =>
        {
            if (JobService.UnsupportedSteamFiles.Length == 0)
            {
                try
                {
                    SteamDowngrade.AllowUpdates(settings.SteamRoot);
                    steamNote = L.T("Steam updates enabled. Steam will update on its next start.");
                    JobService.Log("Steam updates enabled.");
                }
                catch (Exception e) { steamNote = L.T(e.Message); }
                RefreshStatus();
                return;
            }
            if (MessageBox.Show(this, L.T("FST will close Steam, install the newest build BetterSteamTools supports and disable Steam updates (steam.cfg). You can allow updates again here. Continue?"), "FST", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;
            steamAction.Enabled = restart.Enabled = false;
            try
            {
                var result = await SteamControl.DowngradeAsync(settings, text => { if (IsHandleCreated && !IsDisposed) BeginInvoke(() => { steamNote = text; RefreshStatus(); }); });
                // The build came from the tracker, so it is supported unless the fresh check below says otherwise.
                JobService.UnsupportedSteamFiles = [];
                await JobService.UnsupportedSteamWarningAsync(settings);
                steamNote = LuaLoader.Broken(settings.SteamRoot, JobService.LoaderStateFile) ? L.F("Steam {0} installed, but the Lua loader is missing. See the logs.", result.Version)
                    : JobService.UnsupportedSteamFiles.Length > 0 ? L.T("BetterSteamTools does not support this Steam build") : L.F(result.UpdatesBlocked ? "Steam {0} installed, updates disabled." : "Steam {0} installed; a steam.cfg already exists, updates were not disabled.", result.Version);
            }
            catch (Exception e)
            {
                steamNote = e is HttpRequestException or TaskCanceledException ? L.T("No connection to the server. Check the internet connection and try again.") : L.T(e.Message);
                JobService.Log("Could not roll back Steam: {0}", e.Message);
            }
            finally { if (!IsDisposed) { steamAction.Enabled = restart.Enabled = true; RefreshStatus(); } }
        };
        var options = UiTheme.Card(new Rectangle(20, 304, 620, 146));
        Controls.Add(options);
        var startup = new FstCheckBox { Text = "Start with Windows", Checked = Startup.Enabled, Bounds = new Rectangle(18, 18, 580, 28) };
        var autoRestart = new FstCheckBox { Text = "Restart Steam after adding a game", Checked = settings.RestartAfterInstall, Bounds = new Rectangle(18, 59, 580, 28) };
        options.Controls.Add(startup);
        options.Controls.Add(autoRestart);
        familyMode = new FstCheckBox { Text = "Experimental family compatibility", Bounds = new Rectangle(18, 100, 580, 28) };
        options.Controls.Add(familyMode);
        familyMode.CheckedChanged += (_, _) =>
        {
            if (refreshingFamilyMode)
                return;
            var previous = settings.FamilyCompatibilityEnabled;
            try
            {
                settings.FamilyCompatibilityEnabled = familyMode.Checked;
                settings.Save();
            }
            catch (Exception e) { settings.FamilyCompatibilityEnabled = previous; steamNote = L.T(e.Message); }
            RefreshStatus();
        };
        startup.CheckedChanged += (_, _) => { try { Startup.Set(startup.Checked); } catch { UiTheme.SetText(steamDetail, "Could not change startup settings."); } };
        autoRestart.CheckedChanged += (_, _) => { settings.RestartAfterInstall = autoRestart.Checked; settings.Save(); };
        var paths = UiTheme.Button("Folders", new Rectangle(20, 464, 303, 36));
        paths.Click += (_, _) => new PathsForm(settings).ShowDialog(this);
        Controls.Add(paths);
        var logs = UiTheme.Button("Logs", new Rectangle(337, 464, 303, 36));
        logs.Click += (_, _) => Shell.OpenLogs();
        Controls.Add(logs);
        var library = UiTheme.Button("Library", new Rectangle(20, 514, 303, 36));
        library.Click += (_, _) =>
        {
            try
            {
                using var form = new LibraryForm(settings, jobs.Cart);
                form.ShowDialog(this);
            }
            catch (Exception e) { MessageBox.Show(this, L.T(e.Message), "FST"); }
        };
        Controls.Add(library);
        var uninstall = UiTheme.Button("Uninstall FST", new Rectangle(337, 514, 303, 36));
        uninstall.Click += (_, _) => new UninstallForm(settings, session).ShowDialog(this);
        Controls.Add(uninstall);
        cartButton = UiTheme.Button("Cart", new Rectangle(20, 564, 303, 36));
        cartButton.Click += (_, _) =>
        {
            if (cartForm is null || cartForm.IsDisposed)
            {
                cartForm = new CartForm(jobs, session, connect);
                cartForm.Show(this);
            }
            cartForm.Activate();
        };
        Controls.Add(cartButton);
        if (news is not null && openNews is not null)
        {
            newsButton = UiTheme.Button("News and updates", new Rectangle(337, 564, 303, 36));
            newsButton.Click += (_, _) => openNews();
            Controls.Add(newsButton);
            homeContent = new Panel { Name = "HomeContent", AutoScroll = true };
            foreach (var control in Controls.Cast<Control>().Where(control => control.Top >= 68).ToArray())
            {
                Controls.Remove(control);
                control.Top -= 68;
                homeContent.Controls.Add(control);
            }
            Controls.Add(homeContent);
            mainNews = new Panel { Name = "MainNews", Location = new Point(20, 68), Width = 620, Visible = false };
            Controls.Add(mainNews);
        }
        RefreshStatus();
    }
    internal void OpenMaintenance(bool update = false)
    {
        if (maintenance is null || maintenance.IsDisposed)
        {
            maintenance = new MaintenanceForm(settings, injector, session, familyModule, connectButton.PerformClick);
            maintenance.Show(this);
        }
        maintenance.Activate();
        if (update)
            maintenance.UpdateFst();
    }
    public void RefreshStatus()
    {
        refreshingFamilyMode = true;
        try
        {
            familyMode.Enabled = familyModule?.Available ?? false;
            familyMode.Checked = settings.FamilyCompatibilityEnabled;
        }
        catch (Exception e) { familyMode.Enabled = false; steamNote = L.T(e.Message); }
        finally { refreshingFamilyMode = false; }
        UiTheme.SetText(cartButton, L.F("Cart ({0})", jobs.Cart.Count));
        RefreshMainNews();
        if (newsButton is not null && news is not null)
        {
            var unread = news.Items(L.Language).Count(item => item.Unread);
            UiTheme.SetText(newsButton, unread > 0 ? L.F("News and updates ({0})", unread) : "News and updates");
            newsButton.Primary = unread > 0;
            newsButton.Invalidate();
        }
        UiTheme.SetText(ryuuTitle, session.Connected ? (string.IsNullOrWhiteSpace(session.Username) ? "Ryuu connected" : session.Username) : "Connect Ryuu");
        UiTheme.SetText(ryuuDetail, session.Connected ? "" : "Sign in with Discord");
        ryuuTitle.Top = session.Connected ? (104 - ryuuTitle.Height) / 2 : 16;
        UiTheme.SetText(connectButton, session.Connected ? "Connection" : "Connect");
        UiTheme.SetText(steamTitle, injector.Connected ? "Steam connected" : "Waiting for Steam");
        var unsupported = JobService.UnsupportedSteamFiles.Length > 0;
        var blocked = !unsupported && SteamDowngrade.UpdatesBlockedByFst(settings.SteamRoot);
        // Control.Visible reads false until the window is shown, so the layout uses its own flag.
        var showAction = unsupported || blocked || SteamControl.DowngradeActive;
        steamAction.Visible = showAction;
        steamAction.Enabled = !SteamControl.DowngradeActive;
        UiTheme.SetText(steamAction, blocked ? "Allow updates" : "Roll back Steam");
        restartButton.Top = showAction ? 12 : 32;
        restartButton.Height = showAction ? 36 : 38;
        UiTheme.SetText(steamDetail, SteamDetailStatus(steamNote, unsupported, blocked, familyModule?.State));
        steamTitle.Top = steamDetail.Text.Length > 0 ? 16 : (104 - steamTitle.Height) / 2;
    }

    internal static string SteamDetailStatus(string note, bool unsupported, bool blocked, string? familyState)
    {
        var family = FamilyModuleStatus(familyState);
        if (note.Length > 0)
            return note;
        if (unsupported)
            return "BetterSteamTools does not support this Steam build";
        if (familyState?.StartsWith("restart-required:") == true)
            return family;
        return blocked ? "Steam updates are disabled by FST" : family;
    }

    internal static string FamilyModuleStatus(string? state)
    {
        if (state == "active")
            return L.T("Family module active");
        if (state == "waiting-packets")
            return L.T("Family module: waiting for Steam traffic");
        if (state?.StartsWith("unsupported:") == true)
            return L.T("Family module does not support this Steam build. See logs.");
        if (state == "restart-required:send-buffer-limit")
            return L.T("Family module reached its memory limit. Restart Steam to enable it again.");
        if (state is "restart-required:hook-changed" or "restart-required:steamclient-changed")
            return L.T("Steam compatibility changed. Restart Steam to enable the family module again.");
        if (state?.StartsWith("restart-required:") == true)
            return L.T("Restart Steam to load the updated family module.");
        if (state?.StartsWith("error:") == true)
            return L.T("Family module failed. See logs and restart Steam.");
        if (state?.StartsWith("unavailable:") == true)
            return L.T("Family module is missing from this FST build.");
        return "";
    }

    private void RefreshMainNews()
    {
        if (news is null || mainNews is null || homeContent is null)
            return;
        var items = news.HomeHighlights(L.Language);
        var key = System.Text.Json.JsonSerializer.Serialize(new
        {
            Language = L.Language,
            items
        });
        if (key == mainNewsKey)
            return;
        mainNewsKey = key;
        mainNews.SuspendLayout();
        while (mainNews.Controls.Count > 0)
            mainNews.Controls[0].Dispose();
        for (var index = 0; index < items.Count; index++)
        {
            var item = items[index];
            var accent = item.IsUpdate ? Color.FromArgb(158, 203, 255) : Color.FromArgb(255, 139, 139);
            var card = UiTheme.Card(new Rectangle(0, index * 104, 620, 94));
            card.Name = item.IsUpdate ? "UpdateBanner" : "CriticalBanner";
            card.BackColor = item.IsUpdate ? Color.FromArgb(24, 37, 54) : Color.FromArgb(48, 25, 28);
            var title = UiTheme.Label(item.Title, new Rectangle(12, 10, 434, 24), 12, bold: true);
            title.ForeColor = accent;
            title.AutoEllipsis = true;
            var body = UiTheme.Label(item.IsUpdate ? "FST will restart after the update." : item.Body, new Rectangle(12, 39, 434, 42), 9);
            body.AutoEllipsis = true;
            card.Controls.Add(title);
            card.Controls.Add(body);
            card.Controls.Add(new Panel { BackColor = accent, Bounds = new Rectangle(0, 0, 4, 94) });
            var action = UiTheme.Button(item.IsUpdate ? "Update" : "Details", new Rectangle(460, 28, 146, 38));
            action.Click += (_, _) =>
            {
                if (!item.IsUpdate || item.Url is null)
                {
                    openNews?.Invoke();
                    return;
                }
                OpenMaintenance(true);
            };
            card.Controls.Add(action);
            mainNews.Controls.Add(card);
        }
        mainNews.Height = items.Count * 104 - (items.Count > 0 ? 10 : 0);
        mainNews.Visible = items.Count > 0;
        var top = items.Count > 0 ? mainNews.Bottom + 14 : 68;
        homeContent.Bounds = new Rectangle(0, top, ClientSize.Width, ClientSize.Height - top);
        mainNews.ResumeLayout();
    }
}
internal sealed class PathsForm : FstWindow
{
    public PathsForm(Settings settings) : base("fst / folders", new Size(660, 420))
    {
        FstInput Field(string label, string value, int y, int width = 615)
        {
            Controls.Add(UiTheme.Label(label, new Rectangle(22, y, 575, 22), 9, muted: true));
            var box = UiTheme.Input(value, new Rectangle(22, y + 27, width, 40));
            Controls.Add(box);
            return box;
        }
        var root = Field("STEAM", settings.SteamRoot, 70, 432);
        var lua = Field("LUA", settings.LuaDirectory, 155);
        var depot = Field("MANIFESTS", settings.DepotDirectory, 240);
        var error = UiTheme.Label("", new Rectangle(22, 350, 365, 48), 9, muted: true);
        Controls.Add(error);
        var browse = UiTheme.Button("Choose folder", new Rectangle(468, 97, 169, 40));
        Controls.Add(browse);
        browse.Click += (_, _) => { using var picker = new FolderBrowserDialog { Description = L.T("Select the folder containing steam.exe"), UseDescriptionForTitle = true, InitialDirectory = Directory.Exists(root.Text) ? root.Text : settings.SteamRoot }; if (picker.ShowDialog(this) != DialogResult.OK) return; if (!File.Exists(Path.Combine(picker.SelectedPath, "steam.exe"))) { UiTheme.SetText(error, "The selected folder has no steam.exe"); return; } root.Text = picker.SelectedPath; lua.Text = Path.Combine(root.Text, "config", "lua"); depot.Text = Path.Combine(root.Text, "config", "depotcache"); error.Text = ""; };
        var save = UiTheme.Button("Save", new Rectangle(453, 350, 184, 38), true);
        Controls.Add(save);
        save.Click += (_, _) =>
        {
            var acquired = false;
            try
            {
                SteamControl.Begin(SteamControl.Install);
                acquired = true;
                var folder = Path.GetFullPath(root.Text.Trim());
                if (!File.Exists(Path.Combine(folder, "steam.exe")))
                    throw new IOException(L.T("steam.exe was not found"));
                var luaPath = Path.GetFullPath(lua.Text.Trim());
                var depotPath = Path.GetFullPath(depot.Text.Trim());
                settings.SteamRoot = folder;
                settings.LuaDirectory = luaPath;
                settings.DepotDirectory = depotPath;
                settings.Save();
                SteamControl.EnsureDebugMarker(settings);
                Close();
            }
            catch (InvalidOperationException e) { UiTheme.SetText(error, e.Message); }
            catch { UiTheme.SetText(error, "Check the folder paths."); }
            finally { if (acquired) SteamControl.End(); }
        };
    }
}
internal sealed class FstMenuRenderer : ToolStripProfessionalRenderer
{
    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
    {
        using var brush = new SolidBrush(e.Item.Selected ? UiTheme.Hover : UiTheme.Surface);
        e.Graphics.FillRectangle(brush, new Rectangle(Point.Empty, e.Item.Size));
    }
    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
    {
        using var pen = new Pen(UiTheme.Border);
        e.Graphics.DrawRectangle(pen, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
    }
}
