using Fst.Core;
namespace Fst.App;

internal static class Shell
{
    public static void OpenLogs()
    {
        var path = Path.Combine(Settings.DataRoot, "fst.log");
        if (!File.Exists(path))
            File.WriteAllText(path, "");
        var start = new System.Diagnostics.ProcessStartInfo("notepad.exe") { UseShellExecute = false };
        start.ArgumentList.Add(path);
        System.Diagnostics.Process.Start(start);
    }
}
internal sealed class LibraryForm : FstWindow
{
    private readonly Settings settings;
    private readonly InstallCart cart;
    private readonly LibraryView view;
    private readonly bool preview;
    private readonly CancellationTokenSource lifetime = new();
    private readonly ToolTip tips = new();
    private readonly ContextMenuStrip menu = new() { Name = "LibraryMenu", ShowImageMargin = false, BackColor = UiTheme.Surface, ForeColor = UiTheme.Ink };
    private readonly Panel gallery = new() { Name = "LibraryGallery", Bounds = new Rectangle(20, 162, 920, 420) };
    private readonly Label status = UiTheme.Label("", new Rectangle(20, 596, 920, 30), 10, true);
    private readonly FstInput search = UiTheme.Input("", new Rectangle(20, 108, 302, 40));
    private readonly FstButton section, state, sort, prev, next, all, remove, export;
    private readonly Label page = UiTheme.Label("", new Rectangle(580, 634, 86, 38));

    public LibraryForm(Settings settings, InstallCart cart, bool preview = false, string? directory = null) : base("Library", new Size(960, 692))
    {
        this.settings = settings;
        this.cart = cart;
        this.preview = preview;
        view = new LibraryView(directory ?? Settings.DataRoot);
        Controls.AddRange([UiTheme.Label("Library", new Rectangle(20, 66, 300, 32), 16, bold: true), search, gallery, status, page]);
        page.TextAlign = ContentAlignment.MiddleCenter;
        var refresh = Add("Refresh", 452, 60, 138, Reload);
        Add("Import to cart", 604, 60, 192, Import);
        export = Add("Export", 810, 60, 130, Export);
        section = Add("", 336, 109, 210, () => Choose(section!, view.Sections, i => view.Section = i));
        state = Add("", 560, 109, 183, () => Choose(state!, LibraryView.States.Select(key => L.T(key)), i => view.State = i));
        sort = Add("", 757, 109, 183, () => Choose(sort!, LibraryView.Sorts.Select(key => L.T(key)), i => view.Sort = i));
        foreach (var filter in new[] { section, state, sort })
            filter.ShowDropdownArrow();
        search.Click += (_, _) => search.Select();
        all = Add("Select all", 20, 634, 240, () => { view.ToggleAll(); Render(); });
        var manage = UiTheme.Button("Collections", new Rectangle(274, 634, 240, 38));
        manage.Click += (_, _) => Manage(manage);
        Controls.Add(manage);
        prev = Add("‹", 540, 634, 40, () => { view.Page--; Render(); });
        next = Add("›", 666, 634, 40, () => { view.Page++; Render(); });
        remove = Add("Delete selected", 735, 634, 205, Remove);
        KeyPreview = true;
        KeyDown += (_, e) =>
        {
            if (!search.ContainsFocus && e.Control && e.KeyCode == Keys.A)
            {
                if (!view.AllSelected)
                {
                    view.ToggleAll();
                    Render();
                }
                e.SuppressKeyPress = true;
            }
        };
        search.TextChanged += (_, _) => { view.Page = 0; Render(); };
        Shown += (_, _) =>
        {
            refresh.Select();
            Run(Reload);
            if (view.Groups.Warning is { } warning)
                MessageBox.Show(this, warning, "FST", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        };
        void LanguageChanged() => Run(Reload);
        L.Changed += LanguageChanged;
        // WinForms still uses the menu handle after raising Closed.
        Disposed += (_, _) => menu.Dispose();
        FormClosed += (_, _) => { L.Changed -= LanguageChanged; lifetime.Cancel(); tips.Dispose(); };
    }

    private FstButton Add(string key, int x, int y, int width, Action action)
    {
        var button = UiTheme.Button(key, new Rectangle(x, y, width, 38));
        button.Click += (_, _) => Run(action);
        Controls.Add(button);
        return button;
    }

    private void Run(Action action)
    {
        try
        {
            action();
        }
        catch (Exception e) { MessageBox.Show(this, L.T(e.Message), "FST"); }
    }

    private void Choose(Control owner, IEnumerable<string> options, Action<int> select)
    {
        ClearMenu();
        foreach (var (i, label) in options.Index())
            menu.Items.Add(label, null, (_, _) => { select(i); view.Page = 0; Render(); });
        menu.Show(owner, new Point(0, owner.Height));
    }

    private void ClearMenu()
    {
        while (menu.Items.Count > 0)
            menu.Items[0].Dispose();
    }

    private void Manage(Control owner)
    {
        ClearMenu();
        void Item(string text, Action action) => menu.Items.Add(text, null, (_, _) => Run(() => { action(); Render(); }));
        Item(L.T("New collection"), () =>
        {
            using var dialog = new FstWindow("Library", new Size(440, 210));
            var input = UiTheme.Input("", new Rectangle(20, 100, 400, 40));
            var save = UiTheme.Button("Save", new Rectangle(225, 154, 195, 38), true);
            save.DialogResult = DialogResult.OK;
            dialog.AcceptButton = save;
            dialog.Controls.AddRange([UiTheme.Label("New collection", new Rectangle(20, 65, 400, 30)), input, save]);
            if (dialog.ShowDialog(this) == DialogResult.OK)
                view.CreateCollection(input.Text);
        });
        foreach (var (label, apply) in view.MembershipActions())
            Item(label, apply);
        if (view.Collection is { } current)
            Item(L.T("Delete collection"), () =>
            {
                if (!Confirm(L.F("Delete collection “{0}”? Games will be kept.", current)))
                    return;
                view.Groups.Delete(current);
                view.Section = 0;
            });
        menu.Show(owner, new Point(0, 0), ToolStripDropDownDirection.AboveRight);
    }

    private bool Confirm(string message) => MessageBox.Show(this, message, "FST", MessageBoxButtons.YesNo,
        MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes;

    private void Reload()
    {
        view.Reload(settings.SteamRoot, settings.LuaDirectories());
        Render();
        if (!preview)
            LoadDetails();
    }

    private async void LoadDetails()
    {
        try
        {
            await view.LoadDetailsAsync(Render, lifetime.Token);
        }
        catch (Exception e) { if (!IsDisposed) status.Text = L.T(e.Message); }
    }

    private void Import()
    {
        using var picker = new OpenFileDialog { Filter = "AppID (*.txt)|*.txt", Title = L.T("Import to cart") };
        if (picker.ShowDialog(this) != DialogResult.OK)
            return;
        status.Text = L.F("Added to cart: {0}", view.Import(picker.FileName, cart, settings.LuaDirectories()));
    }

    private void Export()
    {
        using var picker = new SaveFileDialog { Filter = "AppID (*.txt)|*.txt", FileName = "fst-appids.txt" };
        var contents = view.Export();
        if (picker.ShowDialog(this) == DialogResult.OK)
            File.WriteAllText(picker.FileName, contents);
    }

    private void Remove()
    {
        var ids = view.Selected.ToArray();
        if (ids.Length == 0 || !Confirm(L.F("Remove Lua for {0} games?", ids.Length)))
            return;
        var removed = 0;
        SteamControl.Begin(SteamControl.Install);
        try
        {
            foreach (var id in ids)
            {
                try
                {
                    LuaCatalog.Remove(id, settings.LuaDirectories(), Path.Combine(Settings.DataRoot, "backups"));
                    removed++;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
        finally { SteamControl.End(); Reload(); }
        status.Text = removed == ids.Length ? L.F("Removed: {0}. Restart Steam.", removed) : L.F("Removed: {0}; failed: {1}.", removed, ids.Length - removed);
        JobService.Log("Lua scripts removed: {0}", removed);
    }

    private void Render()
    {
        view.Filter(search.Text);
        section.Text = view.Sections[view.Section];
        state.Text = L.T(LibraryView.States[view.State]);
        sort.Text = L.T(LibraryView.Sorts[view.Sort]);
        prev.Enabled = view.Page > 0;
        next.Enabled = view.Page + 1 < view.Pages;
        page.Text = $"{view.Page + 1} / {view.Pages}";
        gallery.SuspendLayout();
        tips.RemoveAll();
        search.SetSearchHint(L.T("Search by AppID or name"));
        tips.SetToolTip(search, L.T("Search by AppID or name"));
        while (gallery.Controls.Count > 0)
            gallery.Controls[0].Dispose();
        foreach (var (i, game) in view.Cards.Index())
            gallery.Controls.Add(Tile(game, i));
        if (view.Visible.Length == 0)
        {
            var empty = UiTheme.Label(view.Games.Length == 0 ? "No Lua scripts found" : "No matching games", gallery.ClientRectangle, 12, true);
            empty.TextAlign = ContentAlignment.MiddleCenter;
            gallery.Controls.Add(empty);
        }
        gallery.ResumeLayout();
        Count();
    }

    private void Count()
    {
        status.Text = view.Count;
        remove.Enabled = view.Selected.Count > 0;
        export.Enabled = all.Enabled = view.Visible.Length > 0;
        UiTheme.SetText(all, view.AllSelected ? "Clear selection" : "Select all");
    }

    private Panel Tile(LibraryGame game, int index)
    {
        var tile = UiTheme.Card(new Rectangle(index % 3 * 311, index / 3 * 216, 298, 204));
        var art = new Button
        {
            Bounds = new Rectangle(1, 1, 296, 144),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(39, 51, 65),
            BackgroundImageLayout = ImageLayout.Stretch,
            Cursor = Cursors.Hand,
            AccessibleName = L.T("Open in Steam") + " · " + game.Title
        };
        art.FlatAppearance.BorderSize = 0;
        if (game.Cover != null)
        {
            try
            {
                using var image = Image.FromFile(game.Cover);
                art.BackgroundImage = new Bitmap(image, art.Size);
                art.Disposed += (_, _) => art.BackgroundImage?.Dispose();
            }
            catch (Exception e) when (e is IOException or ArgumentException or OutOfMemoryException or UnauthorizedAccessException) { }
        }
        if (art.BackgroundImage == null)
            art.Text = game.Title;
        tips.SetToolTip(art, art.AccessibleName);
        art.Click += (_, _) => Run(() => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(game.Store) { UseShellExecute = true }));
        var check = new FstCheckBox { Bounds = new Rectangle(10, 149, 238, 27), Text = game.Title, Checked = view.Selected.Contains(game.Id) };
        tips.SetToolTip(check, game.Title + " · " + game.Added.ToLocalTime().ToString("d"));
        var details = UiTheme.Label(game.Details, new Rectangle(43, 178, 210, 22), 9, true);
        details.ForeColor = game.State switch
        {
            GameState.Installed => Color.FromArgb(134, 217, 171),
            GameState.Incomplete => Color.FromArgb(237, 190, 129),
            _ => Color.Silver
        };
        void Highlight() => tile.BackColor = check.Checked ? Color.FromArgb(37, 51, 66) : UiTheme.Surface;
        Highlight();
        check.CheckedChanged += (_, _) =>
        {
            if (check.Checked)
                view.Selected.Add(game.Id);
            else
                view.Selected.Remove(game.Id);
            Highlight();
            Count();
        };
        var favorite = view.Groups.Contains(null, game.Id);
        var star = UiTheme.Button("", new Rectangle(253, 155, 36, 38));
        star.AccessibleName = L.T(favorite ? "Remove from favorites" : "Add to favorites");
        tips.SetToolTip(star, star.AccessibleName);
        star.DrawIcon += (_, e) =>
        {
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            var points = Enumerable.Range(0, 10).Select(i =>
            {
                var angle = i * MathF.PI / 5;
                var r = i % 2 == 0 ? 10 : 4.8f;
                return new PointF(18 + r * MathF.Sin(angle), 19 - r * MathF.Cos(angle));
            }).ToArray();
            if (favorite)
                e.Graphics.FillPolygon(Brushes.Gold, points);
            else
                e.Graphics.DrawPolygon(Pens.Silver, points);
        };
        star.Click += (_, _) => Run(() => { view.ToggleFavorite(game.Id); Render(); });
        tile.Controls.AddRange([art, check, details, star]);
        return tile;
    }

    internal void SelectForPreview()
    {
        if (view.Games.FirstOrDefault() is not { } entry)
            return;
        search.Text = entry.Id;
        if (!view.Visible.Contains(entry))
            throw new InvalidOperationException("AppID search failed.");
        search.Text = entry.Id + " " + entry.Name;
        if (entry.Name.Length > 0 && (view.Visible.Length != 1 || view.Visible[0] != entry))
            throw new InvalidOperationException("Combined search failed.");
        search.Text = "__fst_no_such_game__";
        if (view.Visible.Length != 0)
            throw new InvalidOperationException("Empty search failed.");
        search.Text = "";
        if (view.Visible.Length != view.Games.Length)
            throw new InvalidOperationException("Search reset failed.");
        foreach (Control tile in gallery.Controls.Cast<Control>().Take(2))
            tile.Controls.OfType<FstCheckBox>().Single().Checked = true;
        if (view.Selected.Count != Math.Min(2, view.Games.Length))
            throw new InvalidOperationException("Multi-selection failed.");
    }
}
