using Fst.App;
using Fst.Core;

internal static class LibraryUiTests
{
    internal static void Run(string root, Action<bool, string> check)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var directory = Directory.CreateDirectory(Path.Combine(root, "ui-library")).FullName;
                var lua = Directory.CreateDirectory(Path.Combine(directory, "lua")).FullName;
                foreach (var id in Enumerable.Range(100, 8))
                    File.WriteAllText(Path.Combine(lua, id + ".lua"), "");
                var settings = new Settings { SteamRoot = directory, LuaDirectory = lua };
                using var form = new LibraryForm(settings, new InstallCart(directory), preview: true, directory: directory);
                form.Show();
                Application.DoEvents();
                form.SelectForPreview();
                var gallery = form.Controls["LibraryGallery"]!;
                var checks = gallery.Controls.Cast<Control>().SelectMany(t => t.Controls.OfType<FstCheckBox>()).ToArray();
                check(checks.Length == 6 && checks.Count(c => c.Checked) == 2, "Windows library search, pagination and multi-selection");
                var favoriteId = checks[0].Text.Split(' ').Last();
                gallery.Controls[0].Controls.OfType<FstButton>().Single().PerformClick();
                check(new LibraryGroups(directory).Contains(null, favoriteId), "Windows star saves favorite");
                form.Controls.OfType<Button>().Single(b => b.Text == Localization.T("Select all")).PerformClick();
                form.Controls.OfType<Button>().Single(b => b.Text == "›").PerformClick();
                check(gallery.Controls.Count == 2 && gallery.Controls.Cast<Control>().All(t => t.Controls.OfType<FstCheckBox>().Single().Checked),
                    "Windows library keeps selection across pages");
                ContextMenuStrip OpenMenu(string label)
                {
                    form.Controls.OfType<Button>().Single(b => b.Text == Localization.T(label)).PerformClick();
                    return ToolStripManager.FindToolStrip("LibraryMenu") as ContextMenuStrip
                        ?? throw new Exception("Library menu did not open.");
                }
                foreach (var label in new[] { "All games", "All states", "Recently added", "Collections" })
                {
                    var menu = OpenMenu(label);
                    menu.Close();
                    Application.DoEvents();
                    check(form.Visible && !menu.Visible, "Windows library stays open after dismissing " + label);
                }
                var sort = OpenMenu("Recently added");
                sort.Items[1].PerformClick();
                sort.Close();
                Application.DoEvents();
                check(form.Controls.OfType<Button>().Any(b => b.Text == Localization.T("By name")), "reopened library menu applies the selected sort");
                form.Close();
                check(sort.IsDisposed, "closing the library releases its menu");
            }
            catch (Exception e) { failure = e; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure != null)
            throw new InvalidOperationException("Windows library UI regression failed.", failure);
    }
}
