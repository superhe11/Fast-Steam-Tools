using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Fst.App;
using Fst.Core;

namespace Fst.Linux;

public sealed partial class DesktopApp
{
    private Window? libraryWindow;

    private void OpenLibrary()
    {
        if (libraryWindow != null)
        {
            libraryWindow.Activate();
            return;
        }

        var view = new LibraryView(Settings.DataRoot);
        var window = Window(716);
        window.Width = 960;
        var lifetime = new CancellationTokenSource();
        var covers = new List<Bitmap>();
        var status = Text("", 13, true);
        var search = new TextBox();
        var gallery = new Grid { ColumnDefinitions = new("*,*,*"), RowDefinitions = new("*,*"), ColumnSpacing = 12, RowSpacing = 12 };
        var section = new ComboBox();
        var state = new ComboBox();
        var sort = new ComboBox();
        var changing = false;
        var all = Button("Select all");
        var remove = Button("Delete selected");
        var manage = Button("Collections");
        var export = Button("Export", () => RunUi(Export));
        var prev = Button("‹");
        var next = Button("›");
        var page = Text("");
        page.HorizontalAlignment = HorizontalAlignment.Center;
        all.Click += (_, _) => { view.ToggleAll(); Render(); };
        remove.Click += (_, _) => RunUi(Remove);
        prev.Click += (_, _) => { view.Page--; Render(); };
        next.Click += (_, _) => { view.Page++; Render(); };

        void Count()
        {
            status.Text = view.Count;
            remove.IsEnabled = view.Selected.Count > 0;
            all.IsEnabled = export.IsEnabled = view.Visible.Length > 0;
            all.Content = L.T(view.AllSelected ? "Clear selection" : "Select all");
        }

        void Clear()
        {
            gallery.Children.Clear();
            foreach (var cover in covers)
                cover.Dispose();
            covers.Clear();
        }

        Control Tile(LibraryGame game)
        {
            var art = new Button
            {
                Content = game.Title,
                Padding = new Thickness(0),
                BorderThickness = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                Background = Brush.Parse("#273341"),
                ClipToBounds = true
            };
            ToolTip.SetTip(art, L.T("Open in Steam") + " · " + game.Title);
            art.Click += (_, _) => RunUi(() => { ProcessRunner.Open(game.Store); return Task.CompletedTask; });
            if (game.Cover != null)
            {
                try
                {
                    using var file = File.OpenRead(game.Cover);
                    var bitmap = Bitmap.DecodeToWidth(file, 460);
                    covers.Add(bitmap);
                    art.Content = null;
                    art.Background = new ImageBrush(bitmap) { Stretch = Stretch.UniformToFill };
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException) { }
            }
            var name = new TextBlock { Text = game.Title, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 14, FontWeight = FontWeight.SemiBold };
            var details = Text(game.Details, 12, true);
            details.Foreground = Brush.Parse(game.State switch
            {
                GameState.Installed => "#86d9ab",
                GameState.Incomplete => "#edbe81",
                _ => "#b1b5bc"
            });
            var caption = Stack(name, details);
            caption.Spacing = 4;
            var check = new CheckBox { Content = caption, IsChecked = view.Selected.Contains(game.Id), HorizontalAlignment = HorizontalAlignment.Stretch };
            ToolTip.SetTip(check, game.Title + " · " + game.Added.ToLocalTime().ToString("d"));
            var favorite = view.Groups.Contains(null, game.Id);
            var star = Button(favorite ? "★" : "☆", () => RunUi(() => { view.ToggleFavorite(game.Id); Render(); return Task.CompletedTask; }));
            star.FontSize = 19;
            star.Padding = new Thickness(0);
            star.Foreground = Brush.Parse(favorite ? "#ffcc66" : "#aaaaaa");
            ToolTip.SetTip(star, L.T(favorite ? "Remove from favorites" : "Add to favorites"));
            var info = Row(check, star, "*,36");
            info.Margin = new Thickness(10, 0);
            var grid = new Grid { RowDefinitions = new("*,58") };
            grid.Children.Add(art);
            Grid.SetRow(info, 1);
            grid.Children.Add(info);
            var tile = new Border { Background = Brush.Parse("#191919"), BorderThickness = new Thickness(1), Child = grid };
            void Highlight() => tile.BorderBrush = Brush.Parse(check.IsChecked == true ? "#b3d6ff" : "#383838");
            Highlight();
            check.IsCheckedChanged += (_, _) =>
            {
                if (check.IsChecked == true)
                    view.Selected.Add(game.Id);
                else
                    view.Selected.Remove(game.Id);
                Highlight();
                Count();
            };
            return tile;
        }

        void Render()
        {
            view.Filter(search.Text ?? "");
            Clear();
            var i = 0;
            foreach (var game in view.Cards)
            {
                var tile = Tile(game);
                Grid.SetRow(tile, i / 3);
                Grid.SetColumn(tile, i++ % 3);
                gallery.Children.Add(tile);
            }
            if (i == 0)
            {
                var empty = Text(view.Games.Length == 0 ? "No Lua scripts found" : "No matching games", 16, true);
                empty.HorizontalAlignment = HorizontalAlignment.Center;
                Grid.SetColumnSpan(empty, 3);
                Grid.SetRowSpan(empty, 2);
                gallery.Children.Add(empty);
            }
            page.Text = $"{view.Page + 1} / {view.Pages}";
            prev.IsEnabled = view.Page > 0;
            next.IsEnabled = view.Page + 1 < view.Pages;
            Count();
        }

        void Labels()
        {
            changing = true;
            search.Watermark = L.T("Search by AppID or name");
            section.ItemsSource = view.Sections;
            state.ItemsSource = LibraryView.States.Select(key => L.T(key)).ToArray();
            sort.ItemsSource = LibraryView.Sorts.Select(key => L.T(key)).ToArray();
            section.SelectedIndex = view.Section;
            state.SelectedIndex = view.State;
            sort.SelectedIndex = view.Sort;
            changing = false;
            Render();
        }

        void Filter()
        {
            if (changing || section.SelectedIndex < 0 || state.SelectedIndex < 0 || sort.SelectedIndex < 0)
                return;
            (view.Section, view.State, view.Sort) = (section.SelectedIndex, state.SelectedIndex, sort.SelectedIndex);
            view.Page = 0;
            Render();
        }

        async Task Reload()
        {
            view.Reload(settings.SteamRoot, settings.LuaDirectories());
            Render();
            if (!preview)
                await view.LoadDetailsAsync(Render, lifetime.Token);
        }

        async Task Import()
        {
            var files = await window.StorageProvider.OpenFilePickerAsync(new()
            {
                Title = L.T("Import to cart"),
                FileTypeFilter = [FilePickerFileTypes.TextPlain]
            });
            if (files.FirstOrDefault()?.TryGetLocalPath() is not { } path)
                return;
            status.Text = L.F("Added to cart: {0}", view.Import(path, jobs.Cart, settings.LuaDirectories()));
        }

        async Task Export()
        {
            var text = view.Export();
            var file = await window.StorageProvider.SaveFilePickerAsync(new()
            {
                SuggestedFileName = "fst-appids.txt",
                DefaultExtension = "txt",
                FileTypeChoices = [FilePickerFileTypes.TextPlain]
            });
            if (file?.TryGetLocalPath() is { } path)
                File.WriteAllText(path, text);
        }

        async Task<bool> Confirm(string question, TextBox? input = null)
        {
            var dialog = Window(252);
            dialog.Width = 480;
            var body = Stack(Text(question, 16));
            if (input != null)
                body.Children.Add(input);
            body.Children.Add(Row(Button("Cancel", dialog.Close), Button(input == null ? "Delete" : "Save", () => dialog.Close(true), true), "*,*"));
            dialog.Content = Frame(dialog, body);
            return await dialog.ShowDialog<bool>(window);
        }

        async Task Remove()
        {
            var ids = view.Selected.ToArray();
            var root = settings.SteamRoot;
            if (ids.Length == 0 || !await Confirm(L.F("Remove Lua for {0} games?", ids.Length)) || root != settings.SteamRoot)
                return;
            using var lease = jobs.BeginMaintenance();
            try
            {
                SlsBackend.Remove(ids, settings);
            }
            finally { RunUi(Reload); }
            status.Text = L.F("Removed: {0}. Restart Steam.", ids.Length);
            JobService.Log("Lua scripts removed: {0}", ids.Length);
        }

        manage.Click += (_, _) =>
        {
            var menu = new ContextMenu();
            void Add(string label, Func<Task> action)
            {
                var item = new MenuItem { Header = label };
                item.Click += (_, _) => RunUi(action);
                menu.Items.Add(item);
            }
            Add(L.T("New collection"), async () =>
            {
                var input = new TextBox { MaxLength = 40 };
                if (!await Confirm(L.T("New collection"), input))
                    return;
                view.CreateCollection(input.Text ?? "");
                Labels();
            });
            foreach (var (label, apply) in view.MembershipActions())
                Add(label, () => { apply(); Render(); return Task.CompletedTask; });
            if (view.Collection is { } current)
                Add(L.T("Delete collection"), async () =>
                {
                    if (!await Confirm(L.F("Delete collection “{0}”? Games will be kept.", current)))
                        return;
                    view.Groups.Delete(current);
                    view.Section = 0;
                    Labels();
                });
            menu.Open(manage);
        };
        search.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) Filter(); };
        foreach (var box in new[] { section, state, sort })
        {
            box.HorizontalAlignment = HorizontalAlignment.Stretch;
            box.Height = 40;
            box.SelectionChanged += (_, _) => Filter();
        }
        var header = Row(Text("Library", 21), Row(Button("Refresh", () => RunUi(Reload)), Row(Button("Import to cart", () => RunUi(Import)), export, "*,130"), "138,*"), "*,488");
        var filters = Row(search, Row(section, Row(state, sort, "*,*"), "210,*"), "*,610");
        var actions = Row(Row(all, manage, "*,*"), Row(Row(prev, Row(page, next, "*,40"), "40,*"), remove, "*,205"), "*,420");
        window.Content = Frame(window, Stack(header, filters, gallery, status, actions));
        gallery.Height = 418;
        Labels();
        void LanguageChanged()
        {
            Labels();
            RunUi(Reload);
        }
        L.Changed += LanguageChanged;
        window.Closed += (_, _) => { L.Changed -= LanguageChanged; lifetime.Cancel(); Clear(); libraryWindow = null; };
        libraryWindow = window;
        window.Show();
        if (view.Groups.Warning is { } warning)
            Notify(warning);
        RunUi(Reload);
        if (preview && view.Games.Length > 0)
        {
            search.Text = "__fst_no_such_game__";
            if (view.Visible.Length != 0)
                throw new InvalidOperationException("Library filter failed.");
            search.Text = "";
            if (view.Visible.Length != view.Games.Length)
                throw new InvalidOperationException("Library reset failed.");
            var checks = gallery.GetLogicalDescendants().OfType<CheckBox>().ToArray();
            foreach (var check in checks.Take(2))
                check.IsChecked = true;
            if (view.Selected.Count != Math.Min(2, view.Games.Length))
                throw new InvalidOperationException("Multi-selection failed.");
        }
    }
}
