using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Fst.Core;

namespace Fst.Linux;

public sealed partial class DesktopApp
{
    private Button cartButton = null!;
    private Window? cartWindow;

    private void OpenCart()
    {
        if (cartWindow != null)
        {
            cartWindow.Activate();
            return;
        }
        var window = cartWindow = Window(580);
        var selection = new CartSelection(jobs.Cart);
        var list = new StackPanel { Spacing = 6 };
        var status = Text("", 12, true);
        var selecting = false;
        string? error = null;
        Button all = null!, failed = null!, remove = null!, install = null!;
        all = Button("Select all", () => Select(false));
        failed = Button("Select failed", () => Select(true));
        remove = Button("Remove from cart", () => Run(() => jobs.Cart.Remove(selection.Selected)));
        install = Button("", () => Run(() =>
        {
            if (!session.Connected)
            {
                OpenConnection();
                return;
            }
            jobs.InstallSelected(selection.Selected);
            window.Close();
            UpdateBatchWindow();
        }), true);
        void Run(Action action)
        {
            try
            {
                error = null;
                action();
            }
            catch (Exception e) { error = L.T(e.Message); }
            Refresh();
        }
        void Select(bool onlyFailed)
        {
            selection.Select(onlyFailed);
            selecting = true;
            foreach (var box in list.Children.OfType<CheckBox>())
                box.IsChecked = selection.IsSelected(((CartEntry)box.Tag!).AppId);
            selecting = false;
            Update();
        }
        void Update()
        {
            var count = selection.SelectedCount;
            all.IsEnabled = selection.Entries.Length > 0;
            failed.IsEnabled = selection.Entries.Any(e => e.Failed);
            install.IsEnabled = remove.IsEnabled = count > 0 && !jobs.IsBusy;
            install.Content = session.Connected ? L.F("Install ({0})", count) : L.T("Connect Ryuu");
            status.Text = error ?? jobs.Cart.LoadError ?? L.T(selection.Entries.Length == 0
                ? "Add games from the Steam store to your FST cart."
                : "Steam will be closed before adding a game.");
        }
        void Refresh()
        {
            if (selection.Refresh())
            {
                list.Children.Clear();
                foreach (var entry in selection.Entries)
                {
                    var box = new CheckBox
                    {
                        Tag = entry,
                        IsChecked = selection.IsSelected(entry.AppId),
                        Content = new TextBlock { Text = entry.Label(), TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 500 }
                    };
                    box.IsCheckedChanged += (_, _) =>
                    {
                        if (selecting)
                            return;
                        selection.Set(entry.AppId, box.IsChecked == true);
                        Update();
                    };
                    list.Children.Add(box);
                }
            }
            Update();
        }
        var scroll = new ScrollViewer { Content = list, Height = 278, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        window.Content = Frame(window, Stack(Row(Text("Cart", 20), Row(all, failed, "*,*"), "*,394"),
            Card(scroll), status, Row(remove, install, "*,*")));
        timer.Tick += Tick;
        void Tick(object? sender, EventArgs e) => Refresh();
        window.Closed += (_, _) => { timer.Tick -= Tick; cartWindow = null; };
        Refresh();
        window.Show();
    }
}
