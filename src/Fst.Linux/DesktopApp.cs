using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Fst.App;
using Fst.Core;
using System.Text.Json;

namespace Fst.Linux;

public sealed partial class DesktopApp : Application
{
    private Settings settings = null!;
    private RyuuSession session = null!;
    private JobService jobs = null!;
    private CdpInjector injector = null!;
    private IClassicDesktopStyleApplicationLifetime lifetime = null!;
    private Window? main, connection, batchWindow;
    private string? displayedBatchId;
    private TextBlock? batchMessage;
    private Button? batchCancel;
    private TrayIcon? tray;
    private DispatcherTimer timer = null!;
    private readonly CancellationTokenSource stopping = new();
    private bool exiting;
    private bool preview;
    private bool preferencesOpen;
    private readonly Dictionary<Window, Action> translations = new();
    private TextBlock account = null!, steam = null!, backend = null!;
    public override void Initialize() => AvaloniaXamlLoader.Load(this);
    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
            return;
        lifetime = desktop;
        lifetime.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        preview = desktop.Args?.Any(a => a is "--preview" or "--preview-en" or "--preview-notification" or "--preview-cart" or "--preview-batch" or "--preview-settings" or "--preview-news" or "--preview-window-drag") == true;
        settings = Settings.Load();
        L.Reload(Path.Combine(AppContext.BaseDirectory, "locales"), Path.Combine(Settings.DataRoot, "locales"));
        L.Language = desktop.Args?.Contains("--preview-en") == true ? "en" : settings.Language;
        foreach (var error in L.LoadErrors)
            try
            {
                JobService.Log("Could not load locale: {0}", error);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        // secret-tool may block on a locked keyring, so the saved key is loaded in the background below.
        session = new RyuuSession(loadSaved: false);
        jobs = new(settings, session, Notify, () => Dispatcher.UIThread.Post(OpenConnection));
        injector = new(jobs);
        news = new AppNewsService(Path.Combine(Settings.DataRoot, "news.json"), "linux", typeof(DesktopApp).Assembly.GetName().Version!);
        if (!preview)
        {
            _ = news.RunAsync(stopping.Token);
            _ = Task.Run(async () =>
            {
                try
                {
                    await injector.RunAsync(stopping.Token);
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested)
                {
                }
                catch (Exception e)
                {
                    JobService.Log("Store UI injection failed: {0}", e.Message);
                }
            });
        }
        main = CreateMain();
        lifetime.MainWindow = main;
        tray = new TrayIcon { Icon = Icon(), ToolTipText = "", IsVisible = true };
        tray.Clicked += (_, _) => ShowMain();
        TrayIcon.SetIcons(this, new TrayIcons { tray });
        UpdateTray();
        L.Changed += () => Dispatcher.UIThread.Post(() =>
        {
            if (exiting)
                return;
            settings.Language = L.Language;
            settings.Save();
            JobService.RefreshLogLanguage();
            RebuildMain();
            UpdateTray();
            RenderNews();
        });
        timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        timer.Tick += (_, _) =>
        {
            MonitorComponents();
            UpdateMain();
            UpdateNews();
            var activate = Path.Combine(Settings.DataRoot, "activate");
            if (File.Exists(activate))
            {
                File.Delete(activate);
                ShowMain();
            }
        };
        timer.Start();
        lifetime.Exit += (_, _) => { stopping.Cancel(); timer.Stop(); tray.Dispose(); };
        if (!preview)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await session.LoadSavedAsync(stopping.Token);
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception e)
                {
                    JobService.Log("Could not load the saved Ryuu connection: {0}", e.Message);
                }

                Dispatcher.UIThread.Post(UpdateMain);

                try
                {
                    await session.MaintainAsync(stopping.Token);
                }
                catch (OperationCanceledException) { }
                catch (Exception e)
                {
                    JobService.Log("Ryuu connection upkeep failed: {0}", e.Message);
                }
            });
        }
        JobService.Log("FST started. Source: Ryuu. Connection stored in the system keyring.");
        if (preview)
            DispatcherTimer.RunOnce(() =>
        {
            if (desktop.Args?.Contains("--preview-window-drag") == true)
            {
                main.Show();
                Console.WriteLine("WINDOW_DRAG_XID=" + main.TryGetPlatformHandle()!.Handle.ToInt64());
                return;
            }
            if (desktop.Args?.Contains("--preview-news") == true)
            {
                PreviewNews();
                return;
            }
            if (desktop.Args?.Contains("--preview-settings") == true)
            {
                PreviewSettings();
                return;
            }
            if (desktop.Args?.Contains("--preview-batch") == true)
            {
                PreviewBatch();
                return;
            }
            if (desktop.Args?.Contains("--preview-notification") == true)
            {
                PreviewNotification();
                return;
            }
            if (desktop.Args?.Contains("--preview-cart") == true)
                OpenCart();
            var target = cartWindow ?? main;
            target.UpdateLayout();
            using var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(new PixelSize((int)target.Width, (int)target.Height), new Vector(96, 96));
            bitmap.Render(target);
            bitmap.Save(Path.Combine(Settings.DataRoot, cartWindow == null ? "linux-main.png" : "linux-cart.png"));
            Console.WriteLine("PASS Linux desktop rendered");
            exiting = true;
            lifetime.Shutdown();
        }, TimeSpan.FromSeconds(2));
        base.OnFrameworkInitializationCompleted();

        // Shown only after the framework has finished initializing (PR #4 moved it here to fix the hidden main window).
        if (!preview && desktop.Args?.Contains("--background") != true)
            Dispatcher.UIThread.Post(ShowMain);
    }
    private static WindowIcon Icon()
    {
        using var stream = typeof(DesktopApp).Assembly.GetManifestResourceStream("fst.ico")!;
        return new WindowIcon(stream);
    }
    private static TextBlock Text(string value, double size = 13, bool muted = false) => LocalizedLabels.Bind(new TextBlock { FontSize = size, Foreground = Brush.Parse(muted ? "#8f8f8a" : "#e6e6de"), TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center }, value);
    internal static Button Button(string value, Action click, bool primary = false)
    {
        var button = LocalizedLabels.Bind(new Button { HorizontalAlignment = HorizontalAlignment.Stretch }, value);
        if (primary)
            button.Classes.Add("primary");
        button.Click += (_, _) => click();
        return button;
    }
    private static Border Card(Control child) => new() { Background = Brush.Parse("#171717"), BorderBrush = Brush.Parse("#3e3e3b"), BorderThickness = new Thickness(1), Padding = new Thickness(18), Child = child };
    private static StackPanel Stack(params Control[] controls)
    {
        var result = new StackPanel { Spacing = 14 };
        foreach (var control in controls)
            result.Children.Add(control);
        return result;
    }
    private static Grid Row(Control left, Control right, string columns = "*,184")
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions(columns), ColumnSpacing = 14 };
        row.Children.Add(left);
        Grid.SetColumn(right, 1);
        row.Children.Add(right);
        return row;
    }
    private Window Window(int height = 520)
    {
        var window = new Window { Title = "Fast Steam Tools", Width = 660, Height = height, CanResize = false, SystemDecorations = SystemDecorations.None, WindowStartupLocation = WindowStartupLocation.CenterScreen, Icon = Icon() };
        return window;
    }
    private Control Frame(Window window, Control body)
    {
        var heading = Text("F.  Fast Steam Tools", 16);
        var preferences = Button("⚙", OpenPreferences);
        preferences.Name = "SettingsButton";
        preferences.FontSize = 20;
        preferences.Padding = new Thickness(0);
        preferences.IsEnabled = window != main || !preferencesOpen;
        ToolTip.SetTip(preferences, L.T("Settings"));
        Avalonia.Automation.AutomationProperties.SetName(preferences, L.T("Settings"));
        var header = Row(heading, Row(preferences, Button("×", window.Close), "38,28"), "*,80");
        header.Background = Brushes.Transparent;
        var grid = new Grid { RowDefinitions = new RowDefinitions("42,*"), Margin = new Thickness(20), RowSpacing = 14 };
        grid.Children.Add(header);
        Grid.SetRow(body, 1);
        grid.Children.Add(body);
        if (translations.Remove(window, out var previous))
            L.Changed -= previous;
        else
            window.Closed += (_, _) => { if (translations.Remove(window, out var handler)) L.Changed -= handler; };
        Action translate = () => Dispatcher.UIThread.Post(() =>
        {
            ToolTip.SetTip(preferences, L.T("Settings"));
            Avalonia.Automation.AutomationProperties.SetName(preferences, L.T("Settings"));
            foreach (var control in grid.GetLogicalDescendants().OfType<Control>())
            {
                LocalizedLabels.Translate(control);
            }
        });
        translations[window] = translate;
        L.Changed += translate;
        var frame = new Border { Background = Brushes.Transparent, BorderBrush = Brush.Parse("#3e3e3b"), BorderThickness = new Thickness(1), Child = grid };
        frame.PointerPressed += (_, e) =>
        {
            if (e.GetPosition(frame).Y >= 64 || !e.GetCurrentPoint(window).Properties.IsLeftButtonPressed
                || e.Source is Visual source && source.GetSelfAndVisualAncestors().OfType<Button>().Any())
                return;
            window.BeginMoveDrag(e);
            e.Handled = true;
        };
        return frame;
    }
    private Window CreateMain()
    {
        var window = Window(634);
        window.Closing += (_, e) => { if (!exiting) { e.Cancel = true; window.Hide(); } };
        SetMainContent(window);
        return window;
    }
    private void SetMainContent(Window window)
    {
        account = Text("", 20);
        steam = Text("", 15);
        backend = Text("", 11, true);
        var first = Card(Row(account, Button("Connection", OpenConnection, true)));
        first.MinHeight = 96;
        var second = Card(Row(steam, Button("Restart", () => RunUi(async () => { using var lease = jobs.BeginMaintenance(); await SteamControl.RestartAsync(settings); }))));
        second.MinHeight = 96;
        var startup = LocalizedLabels.Bind(new CheckBox { IsChecked = Startup.Enabled }, "Start at login");
        startup.IsCheckedChanged += (_, _) => RunUi(() => { Startup.Set(startup.IsChecked == true); return Task.CompletedTask; });
        var restart = LocalizedLabels.Bind(new CheckBox { IsChecked = settings.RestartAfterInstall }, "Start Steam after adding a game");
        ToolTip.SetTip(restart, L.T("Steam will be closed before adding a game."));
        restart.IsCheckedChanged += (_, _) => { settings.RestartAfterInstall = restart.IsChecked == true; settings.Save(); };
        newsButton = Button("News and updates", OpenNews);
        cartButton = Button("Cart", OpenCart);
        var content = Stack(first, second, backend, Card(Stack(startup, restart)), Row(Button("Folders", OpenPaths), Button("Logs", OpenLogs), "*,*"), Row(Button("Added Lua", OpenLibrary), Button("Uninstall FST", OpenUninstall), "*,*"), Row(cartButton, newsButton, "*,*"));
        mainNews = new StackPanel { Name = "MainNews", Spacing = 10, IsVisible = false };
        mainNewsKey = null;
        var home = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), RowSpacing = 0 };
        home.Children.Add(mainNews);
        var homeScroll = new ScrollViewer { Name = "HomeContent", Content = content, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        Grid.SetRow(homeScroll, 1);
        home.Children.Add(homeScroll);
        window.Content = Frame(window, home);
        UpdateMain();
        UpdateNewsBadge();
    }
    private void RebuildMain()
    {
        if (main != null)
        {
            if (preferencesOpen)
                SetPreferencesContent(main);
            else
                SetMainContent(main);
        }
    }
    private void OpenPreferences()
    {
        preferencesOpen = true;
        RebuildMain();
        main!.Show();
        main.Activate();
    }
    private void SetPreferencesContent(Window window)
    {
        var languages = new ComboBox
        {
            ItemsSource = L.AvailableLanguages,
            DisplayMemberBinding = new Binding(nameof(LanguageInfo.Name)),
            SelectedItem = L.AvailableLanguages.First(locale => locale.Code == L.Language),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        languages.SelectionChanged += (_, _) => { if (languages.SelectedItem is LanguageInfo locale) L.Language = locale.Code; };
        var back = Button("Back", () => { preferencesOpen = false; RebuildMain(); });
        window.Content = Frame(window, Stack(Row(Text("Settings", 22), back, "*,120"), Card(Row(Text("Language", 15), languages, "*,260")), ComponentSettings(),
            Row(Button("Diagnostics", OpenDiagnostics), Button("Backups", OpenBackups), "*,*")));
    }
    private void UpdateMain()
    {
        RenderComponents();
        if (!preferencesOpen)
        {
            cartButton.Content = L.F("Cart ({0})", jobs.Cart.Count);
            account.Text = session.Connected ? (string.IsNullOrWhiteSpace(session.Username) ? L.T("Ryuu connected") : session.Username) : L.T("Connect Ryuu");
            steam.Text = L.T(injector.Connected ? "Steam connected" : "Waiting for Steam");
            backend.Text = !File.Exists(settings.SlsLibrary) ? L.T("Install SLSsteam and select SLSsteam.so in Folders.") : !File.Exists(settings.LumaLibrary) ? L.T("Install lumalinux and select liblumalinux.so in Folders.") : !File.Exists(LumaBackend.FindTool(settings)) ? L.T("steamidra_lite.py was not found. Update lumalinux or select the tool in Folders.") : "";
            if (health is { Message.Length: > 0 })
                backend.Text = string.IsNullOrEmpty(backend.Text) ? health.Message : backend.Text + "\n" + health.Message;
            backend.IsVisible = !string.IsNullOrEmpty(backend.Text);
            backend.Foreground = Brush.Parse("#ffac91");
        }
        UpdateBatchWindow();
    }
    private void UpdateBatchWindow() => UpdateBatchWindow(jobs.ActiveBatch);
    private void UpdateBatchWindow(BatchStatus? active)
    {
        if (active == null || active.Job.State is "complete" or "partial" or "failed" or "cancelled")
        {
            displayedBatchId = null;
            batchWindow?.Close();
            batchWindow = null;
            return;
        }
        if (batchWindow != null && displayedBatchId != active.JobId)
        {
            displayedBatchId = null;
            batchWindow.Close();
            batchWindow = null;
        }
        if (batchWindow == null)
        {
            displayedBatchId = active.JobId;
            var window = Window(330);
            batchWindow = window;
            batchMessage = Text("");
            batchCancel = Button("Cancel batch", () =>
            {
                if (displayedBatchId != null)
                    jobs.CancelBatch(displayedBatchId);
                UpdateBatchWindow();
            });
            var body = new Grid { RowDefinitions = new RowDefinitions("*,Auto"), RowSpacing = 14 };
            body.Children.Add(new ScrollViewer { Content = batchMessage });
            Grid.SetRow(batchCancel, 1);
            body.Children.Add(batchCancel);
            window.Content = Frame(window, body);
            window.Closing += (_, e) =>
            {
                if (displayedBatchId == active.JobId)
                {
                    e.Cancel = true;
                    window.Hide();
                }
            };
            window.Show();
        }
        batchMessage!.Text = active.Job.Message;
        LocalizedLabels.Set(batchCancel!, active.Job.CancellationRequested ? "Cancelling…" : "Cancel batch");
        batchCancel!.IsEnabled = active.Job.CanCancel;
    }
    private void ShowMain()
    {
        main!.Show();
        main.Activate();
        batchWindow?.Show();
        batchWindow?.Activate();
    }
    private void UpdateTray()
    {
        var menu = new NativeMenu();
        void Add(string text, Action action)
        {
            var item = new NativeMenuItem(L.T(text));
            item.Click += (_, _) => action();
            menu.Add(item);
        }
        Add("Open FST", ShowMain);
        Add("Connect Ryuu", OpenConnection);
        Add("News and updates", OpenNews);
        Add("Open logs", OpenLogs);
        menu.Add(new NativeMenuItemSeparator());
        Add("Exit", () => { if (jobs.IsBusy) { Notify(L.T("Wait for the installation to finish.")); return; } exiting = true; lifetime.Shutdown(); });
        tray!.Menu = menu;
    }
    private async void RunUi(Func<Task> action)
    {
        try
        {
            await action();
            UpdateMain();
        }
        catch (Exception e) { Notify(e is HttpRequestException or RyuuAuthException ? RyuuSession.SafeError(e) : L.T(e.Message)); }
    }
    private void Notify(string message) => Dispatcher.UIThread.Post(() => CreateNotification(message).Show());
    private Window CreateNotification(string message)
    {
        var window = Window(250);
        var body = new Grid { RowDefinitions = new RowDefinitions("*,Auto"), RowSpacing = 14 };
        var scroll = new ScrollViewer
        {
            Content = Text(message),
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
        };
        var close = Button("OK", window.Close, true);
        Grid.SetRow(close, 1);
        body.Children.Add(scroll);
        body.Children.Add(close);
        window.Content = Frame(window, body);
        return window;
    }
    private async void PreviewSettings()
    {
        var original = L.Language;
        var exitCode = 0;
        try
        {
            var window = main!;
            window.Show();
            window.UpdateLayout();
            void Check(bool condition, string message)
            {
                if (!condition)
                    throw new InvalidOperationException(message);
                Console.WriteLine("PASS " + message);
            }
            Button FindButton(string source) => window.GetLogicalDescendants().OfType<Button>().Single(button => source == "Settings" ? button.Name == "SettingsButton" : Equals(button.Content, L.T(source)));
            void Click(Button button) => button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            void Save(string name)
            {
                using var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(new PixelSize((int)window.Width, (int)window.Height), new Vector(96, 96));
                bitmap.Render(window);
                bitmap.Save(Path.Combine(Settings.DataRoot, name));
            }
            void CheckButtonAlignment()
            {
                foreach (var button in window.GetVisualDescendants().OfType<Button>().Where(button => button is not Avalonia.Controls.Primitives.ToggleButton && button.Content is string && button.IsVisible && button.Bounds.Height > 0))
                {
                    var label = button.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault() ?? throw new InvalidOperationException("Button label was not rendered");
                    // Use the measured line box: a stretched TextBlock can hide top-aligned text.
                    var center = label.TranslatePoint(new Point(label.DesiredSize.Width / 2, label.DesiredSize.Height / 2), button);
                    if (center == null || Math.Abs(center.Value.X - button.Bounds.Width / 2) > 1 || Math.Abs(center.Value.Y - button.Bounds.Height / 2) > 1)
                        throw new InvalidOperationException($"Button label is not centered: {button.Content}, center {center}, bounds {button.Bounds.Size}");
                }
                Console.WriteLine("PASS rendered button labels are centered horizontally and vertically");
            }
            Save("linux-main-initial.png");
            CheckButtonAlignment();
            Check(!window.GetLogicalDescendants().OfType<ComboBox>().Any(), "home header contains no language selector");
            Check(Equals(FindButton("Settings").Content, "⚙") && Avalonia.Automation.AutomationProperties.GetName(FindButton("Settings")) == L.T("Settings"), "header uses an accessible settings gear without a text label");
            foreach (var code in new[] { "ru", "en", "be" })
            {
                Click(FindButton("Settings"));
                window.UpdateLayout();
                Check(preferencesOpen && lifetime.MainWindow == window, "settings opens as a page in the main window");
                var picker = window.GetLogicalDescendants().OfType<ComboBox>().Single();
                Check(picker.ItemsSource!.Cast<LanguageInfo>().Select(locale => locale.Code).SequenceEqual(L.AvailableLanguages.Select(locale => locale.Code)), "settings lists all discovered languages");
                picker.SelectedItem = L.AvailableLanguages.First(locale => locale.Code == code);
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                window.UpdateLayout();
                picker = window.GetLogicalDescendants().OfType<ComboBox>().Single();
                using (var saved = JsonDocument.Parse(File.ReadAllText(Settings.FilePath)))
                    Check(preferencesOpen && L.Language == code && saved.RootElement.GetProperty("Language").GetString() == code && picker.SelectedItem is LanguageInfo selected && selected.Code == code,
                        "language selection is saved without leaving settings: " + code);
                Check(window.GetLogicalDescendants().OfType<TextBlock>().Any(text => text.Text == L.T("Language")), "settings labels follow the selected language: " + code);
                Check(updateComponents != null && Equals(updateComponents.Content, L.T("Update components")) && updateComponents.Bounds.Height > 0
                    && updateComponents.TranslatePoint(new Point(0, updateComponents.Bounds.Height), window)?.Y <= window.Height,
                    "component update control fits the settings page: " + code);
                foreach (var key in new[] { "Diagnostics", "Backups" })
                {
                    var button = FindButton(key);
                    Check(button.Bounds.Height > 0 && button.TranslatePoint(new Point(0, button.Bounds.Height), window)?.Y <= window.Height,
                        "maintenance control fits the settings page: " + key + " " + code);
                    Click(button);
                    var dialog = lifetime.Windows.Single(w => w != window && w.IsVisible &&
                        w.GetLogicalDescendants().OfType<TextBlock>().Any(label => label.Text == L.T(key)));
                    dialog.UpdateLayout();
                    dialog.Close();
                }
                CheckButtonAlignment();
                Save("linux-settings-" + code + ".png");
                Click(FindButton("Back"));
                window.UpdateLayout();
                Check(!preferencesOpen && !window.GetLogicalDescendants().OfType<ComboBox>().Any() && FindButton("Settings").IsEnabled && Equals(ToolTip.GetTip(FindButton("Settings")), L.T("Settings")), "Back returns to the translated home page: " + code);
                CheckButtonAlignment();
                Save("linux-main-" + code + ".png");
            }
            Click(FindButton("Settings"));
            Check(window.GetLogicalDescendants().OfType<ComboBox>().Single().SelectedItem is LanguageInfo reopened && reopened.Code == L.Language, "reopening settings keeps the language selection");
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("FAIL settings preview: " + e.Message);
            exitCode = 1;
        }
        finally
        {
            L.Language = original;
            settings.Language = original;
            settings.Save();
            exiting = true;
            lifetime.Shutdown(exitCode);
        }
    }
    private void PreviewBatch()
    {
        try
        {
            var job = new Job("downloading", L.F("App {0} of {1} · {2} · {3} s elapsed", 1, 5,
                L.T("waiting for Ryuu"), 40) + "\nAppID: 1609230", CanCancel: true);
            UpdateBatchWindow(new("preview", job));
            var window = batchWindow!;
            window.UpdateLayout();
            var body = (Grid)batchCancel!.Parent!;
            if (!batchCancel.IsEnabled || batchCancel.Bounds.Bottom > body.Bounds.Height || batchCancel.Bounds.Height <= 0)
                throw new InvalidOperationException("Batch cancellation button is not visible/enabled");
            using (var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(new PixelSize((int)window.Width, (int)window.Height), new Vector(96, 96)))
            {
                bitmap.Render(window);
                bitmap.Save(Path.Combine(Settings.DataRoot, "linux-batch-progress.png"));
            }
            Console.WriteLine("PASS desktop shows batch progress and an accessible cancel button");
            UpdateBatchWindow(new("preview", job with
            {
                CanCancel = false,
                CancellationRequested = true
            }));
            if (batchCancel.IsEnabled || !Equals(batchCancel.Content, L.T("Cancelling…")))
                throw new InvalidOperationException("Pending cancellation was not reflected in the desktop");
            Console.WriteLine("PASS desktop disables duplicate cancellation while the batch finishes safely");
            UpdateBatchWindow(new("next-batch", job));
            if (window.IsVisible || displayedBatchId != "next-batch" || !batchCancel!.IsEnabled)
                throw new InvalidOperationException("Desktop retained the previous batch cancellation target");
            window = batchWindow!;
            Console.WriteLine("PASS desktop switches cancellation target when batches start between UI ticks");
            UpdateBatchWindow(null);
            if (window.IsVisible)
                throw new InvalidOperationException("Batch progress window did not close");
            Console.WriteLine("PASS desktop closes the progress window when the batch finishes");
            exiting = true;
            lifetime.Shutdown();
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("FAIL batch preview: " + e.Message);
            exiting = true;
            lifetime.Shutdown(1);
        }
    }
    private void PreviewNotification()
    {
        try
        {
            var message = L.F("Bundle: installed {0} of {1}.", 0, 200) + "\n" +
                string.Join("\n", Enumerable.Range(1, 200).Select(id => $"{id}: " + L.F("Ryuu: HTTP {0}. Try again later.", 504)));
            var window = CreateNotification(message);
            window.Show();
            window.UpdateLayout();
            var scroll = window.GetLogicalDescendants().OfType<ScrollViewer>().First();
            var close = window.GetLogicalDescendants().OfType<Button>().Single(b => Equals(b.Content, "OK"));
            var body = (Grid)close.Parent!;
            void Check(bool condition, string name)
            {
                if (!condition)
                    throw new InvalidOperationException(name);
                Console.WriteLine("PASS " + name);
            }
            void Save(string name)
            {
                using var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(new PixelSize((int)window.Width, (int)window.Height), new Vector(96, 96));
                bitmap.Render(window);
                bitmap.Save(Path.Combine(Settings.DataRoot, name));
            }
            Check(scroll.Viewport.Height > 0 && scroll.Extent.Height > scroll.Viewport.Height,
                "200-line result has a bounded scrollable viewport");
            Check(close.Bounds.Height > 0 && close.Bounds.Bottom <= body.Bounds.Height && close.Bounds.Top >= scroll.Bounds.Bottom,
                "OK button stays inside the result window below the scroll area");
            Check(((TextBlock)scroll.Content!).Text == message, "long result preserves every error line");
            Save("linux-notification-top.png");
            scroll.ScrollToEnd();
            window.UpdateLayout();
            Check(scroll.Offset.Y > 0 && Math.Abs(scroll.Offset.Y + scroll.Viewport.Height - scroll.Extent.Height) < 1,
                "last error is reachable by scrolling to the end");
            Save("linux-notification-bottom.png");
            var closed = false;
            window.Closed += (_, _) => closed = true;
            close.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            Check(closed, "OK closes the long result window");
            exiting = true;
            lifetime.Shutdown();
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("FAIL notification preview: " + e.Message);
            exiting = true;
            lifetime.Shutdown(1);
        }
    }
    private void OpenLogs()
    {
        var path = Path.Combine(Settings.DataRoot, "fst.log");
        if (!File.Exists(path))
            File.WriteAllText(path, "");
        RunUi(() => { ProcessRunner.Open(path); return Task.CompletedTask; });
    }
    private void OpenConnection()
    {
        if (connection != null)
        {
            connection.Show();
            connection.Activate();
            return;
        }
        var window = Window(310);
        connection = window;
        var cts = new CancellationTokenSource();
        var title = Text("", 23);
        title.HorizontalAlignment = HorizontalAlignment.Center;
        var detail = Text("", 12, true);
        var busy = false;
        Button submit = null!, disconnect = null!;
        void Refresh()
        {
            title.Text = session.Connected ? (session.Username.Length > 0 ? session.Username : L.T("Ryuu connected")) : L.T("Connect Ryuu");
            detail.Text = session.Connected ? "" : L.T("Sign in with Discord");
            LocalizedLabels.Set(submit, session.Connected ? "Check connection" : "Connect");
            disconnect.IsEnabled = session.Connected;
        }
        async Task Login()
        {
            if (busy)
                return;
            busy = true;
            submit.IsEnabled = false;
            disconnect.IsEnabled = false;
            try
            {
                detail.Text = L.T("Looking for a saved connection…");
                if (!await session.DiscoverAsync(searchLocal: false, ct: cts.Token))
                {
                    ProcessRunner.Open("https://generator.ryuu.lol/login?next=/");
                    detail.Text = L.T("Sign in with Discord in your browser");
                    var deadline = DateTime.UtcNow.AddMinutes(3);
                    var found = false;
                    while (DateTime.UtcNow < deadline)
                    {
                        await Task.Delay(4000, cts.Token);
                        if (await session.DiscoverAsync(searchLocal: false, ct: cts.Token))
                        {
                            found = true;
                            break;
                        }
                    }
                    if (!found)
                        throw new TimeoutException();
                }
                Refresh();
                UpdateMain();
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
            catch (Exception e) { detail.Text = e is TimeoutException ? L.T("Finish signing in in your browser\nand click Connect again.") : RyuuSession.SafeError(e); }
            finally { busy = false; submit.IsEnabled = true; disconnect.IsEnabled = session.Connected; }
        }
        submit = Button("Connect", () => RunUi(Login), true);
        disconnect = Button("Disconnect", () => RunUi(async () => { if (busy) return; await session.DisconnectAsync(); Refresh(); UpdateMain(); }));
        window.Content = Frame(window, Card(Stack(title, detail, Row(submit, disconnect, "*,*"))));
        Refresh();
        Action changed = () => Dispatcher.UIThread.Post(() => { if (!busy) Refresh(); });
        L.Changed += changed;
        window.Closed += (_, _) => { cts.Cancel(); connection = null; L.Changed -= changed; };
        window.Show();
        if (!session.Connected)
            RunUi(Login);
    }
    private void OpenPaths()
    {
        var window = Window(620);
        var wrapper = LocalizedLabels.Bind(new CheckBox { IsChecked = settings.UseSteamWrapper }, "Use installed Steam wrapper");
        var root = new TextBox { Text = settings.SteamRoot };
        var sls = new TextBox { Text = settings.SlsLibrary };
        var luma = new TextBox { Text = settings.LumaLibrary };
        var tool = new TextBox { Text = LumaBackend.FindTool(settings) };
        var toolFile = Button("Choose file", () => RunUi(async () => { var result = await window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { AllowMultiple = false, Title = "steamidra_lite.py" }); if (result.Count > 0) tool.Text = result[0].Path.LocalPath; }));
        var status = Text("", 11, true);
        var browse = Button("Choose folder", () => RunUi(async () => { var result = await window.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { AllowMultiple = false, Title = L.T("STEAM") }); if (result.Count > 0) root.Text = result[0].Path.LocalPath; }));
        var library = Button("Choose file", () => RunUi(async () => { var result = await window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { AllowMultiple = false, Title = "SLSsteam.so" }); if (result.Count > 0) sls.Text = result[0].Path.LocalPath; }));
        var lumaFile = Button("Choose file", () => RunUi(async () => { var result = await window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { AllowMultiple = false, Title = "liblumalinux.so" }); if (result.Count > 0) luma.Text = result[0].Path.LocalPath; }));
        window.Content = Frame(window, Stack(Text("STEAM", 11, true), Row(root, browse), Text("SLSsteam.so", 11, true), Row(sls, library), Text("liblumalinux.so", 11, true), Row(luma, lumaFile), Text("steamidra_lite.py", 11, true), Row(tool, toolFile), wrapper, status, Button("Save", () =>
        {
            try
            {
                using var lease = jobs.BeginMaintenance();
                var canonical = Settings.CanonicalDirectory(root.Text ?? "");
                if (!File.Exists(Path.Combine(canonical, "steam.sh")))
                    throw new IOException(L.T("Select the Steam folder containing steam.sh."));
                var so = Path.GetFullPath(sls.Text ?? "");
                if (!File.Exists(so) || Path.GetFileName(so) != "SLSsteam.so")
                    throw new IOException(L.T("Select SLSsteam.so."));
                var lumaPath = Path.GetFullPath(luma.Text ?? "");
                if (!File.Exists(lumaPath) || Path.GetFileName(lumaPath) is not ("liblumalinux.so" or "liblumalinux-x86_64.so"))
                    throw new IOException(L.T("Select liblumalinux.so."));
                var toolPath = Path.GetFullPath(tool.Text ?? "");
                if (!File.Exists(toolPath))
                    throw new IOException(L.T("steamidra_lite.py was not found. Update lumalinux or select the tool in Folders."));
                settings.UseSteamWrapper = wrapper.IsChecked == true;
                settings.LumaTool = toolPath;
                settings.SteamRoot = canonical;
                settings.SlsLibrary = so;
                settings.LumaLibrary = lumaPath;
                settings.Save();
                SteamControl.EnsureDebugMarker(settings);
                UpdateMain();
                window.Close();
            }
            catch (Exception e) { status.Text = L.T(e.Message); }
        }, true)));
        window.Show();
    }
    private sealed record Game(string Id, string Name)
    {
        public override string ToString() => Name + "   ·   " + Id;
    }
    private void OpenLibrary()
    {
        var window = Window(590);
        var search = new TextBox { Watermark = L.T("Search by AppID or name") };
        var list = new ListBox { SelectionMode = SelectionMode.Multiple | SelectionMode.Toggle, MinHeight = 310, MaxHeight = 310 };
        var status = Text("", 11, true);
        var games = new List<Game>();
        void Filter()
        {
            var terms = (search.Text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            list.ItemsSource = games.Where(g => terms.All(t => g.Id.Contains(t, StringComparison.OrdinalIgnoreCase) || g.Name.Contains(t, StringComparison.OrdinalIgnoreCase))).ToArray();
            Count();
        }
        void Count() => status.Text = L.F("Added: {0} · selected: {1}", games.Count, list.SelectedItems?.Count ?? 0);
        void Load()
        {
            games = LuaCatalog.List(settings.LuaDirectories()).Select(e => new Game(e.AppId, e.AppId + ".lua")).ToList();
            Filter();
        }
        Load();
        search.TextChanged += (_, _) => Filter();
        list.SelectionChanged += (_, _) => Count();
        var remove = Button("Delete selected", () =>
        {
            if (jobs.IsBusy)
            {
                status.Text = L.T("Wait for the installation to finish.");
                return;
            }
            var ids = list.SelectedItems!.Cast<Game>().Select(g => g.Id).ToArray();
            if (ids.Length == 0)
                return;
            try
            {
                using var lease = jobs.BeginMaintenance();
                SlsBackend.Remove(ids, settings);
                Load();
                JobService.Log("Lua scripts removed: {0}", ids.Length);
                status.Text = L.F("Removed: {0}. Restart Steam.", ids.Length);
            }
            catch (Exception e) { status.Text = L.T(e.Message); }
        }, true);
        window.Content = Frame(window, Stack(Row(search, Button("Select all", list.SelectAll)), list, status, remove));
        var cts = new CancellationTokenSource();
        window.Closed += (_, _) => cts.Cancel();
        window.Show();
        RunUi(async () =>
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8), MaxResponseContentBufferSize = 4 * 1024 * 1024 };
            using var gate = new SemaphoreSlim(3);
            await Task.WhenAll(games.ToArray().Select(async game =>
            {
                try
                {
                    await gate.WaitAsync(cts.Token);
                    try
                    {
                        var json = await http.GetStringAsync("https://store.steampowered.com/api/appdetails?appids=" + game.Id + "&filters=basic&l=" + L.SteamLanguage, cts.Token);
                        using var doc = JsonDocument.Parse(json);
                        if (doc.RootElement.TryGetProperty(game.Id, out var app) && app.TryGetProperty("data", out var data) && data.TryGetProperty("name", out var name) && games.FindIndex(g => g.Id == game.Id) is var index && index >= 0)
                        {
                            games[index] = game with
                            {
                                Name = name.GetString() ?? game.Name
                            };
                            Filter();
                        }
                    }
                    finally { gate.Release(); }
                }
                catch { }
            }));
        });
    }
    internal static string? PackageRemovalCommand(string appDirectory) => Path.GetFullPath(appDirectory).TrimEnd('/') switch
    {
        "/opt/fst" => "sudo pacman -R fast-steam-tools-bin",
        "/usr/libexec/fast-steam-tools" => "sudo dnf remove fast-steam-tools",
        _ => null
    };

    private void OpenUninstall()
    {
        var window = Window(310);
        var lua = LocalizedLabels.Bind(new CheckBox { IsChecked = false }, "Also remove all added Lua scripts");
        var error = Text("", 11, true);
        if (PackageRemovalCommand(AppContext.BaseDirectory) is { } command)
        {
            window.Content = Frame(window, Stack(Text("Uninstall FST from this PC?", 19), Text(L.T("Remove the package with:") + "\n" + command), Button("OK", window.Close)));
            window.Show();
            return;
        }
        window.Content = Frame(window, Stack(Text("Uninstall FST from this PC?", 19), lua, error, Row(Button("Cancel", window.Close), Button("Uninstall FST", () => RunUi(async () =>
        {
            if (jobs.IsBusy)
            {
                error.Text = L.T("Wait for the installation to finish.");
                return;
            }
            try
            {
                using var lease = jobs.BeginMaintenance();
                if (lua.IsChecked == true)
                    SlsBackend.Remove(LuaCatalog.List(settings.LuaDirectories()).Select(e => e.AppId).ToArray(), settings);
                await session.DisconnectAsync();
                Startup.Set(false);
                var ownInstall = Path.Combine(Settings.DataRoot, "app");
                File.Delete(Path.Combine(Settings.Xdg("XDG_DATA_HOME", ".local/share"), "applications", "fst.desktop"));
                File.Delete(Path.Combine(Settings.Xdg("XDG_DATA_HOME", ".local/share"), "icons", "hicolor", "scalable", "apps", "fst.svg"));
                var launcher = Path.Combine(Settings.Home, ".local", "bin", "fst");
                if (File.Exists(launcher) && new FileInfo(launcher).LinkTarget == null && File.ReadAllText(launcher).Contains("# FastSteamTools launcher\n"))
                    File.Delete(launcher);
                if (Path.GetFullPath(AppContext.BaseDirectory).TrimEnd('/') == ownInstall && new DirectoryInfo(ownInstall).LinkTarget == null)
                    Directory.Delete(ownInstall, true);
                // Keep backups and any Lua not selected for deletion.
                File.Delete(Settings.FilePath);
                exiting = true;
                lifetime.Shutdown();
            }
            catch (Exception e) { error.Text = L.T(e.Message); }
        })), "*,*")));
        window.Show();
    }
}
