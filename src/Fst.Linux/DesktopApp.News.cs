using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;
using Fst.App;
using Fst.Core;

namespace Fst.Linux;

public sealed partial class DesktopApp
{
    private AppNewsService news = null!;
    private Window? newsWindow;
    private Button? newsButton;
    private readonly HashSet<string> notifiedNews = new(StringComparer.Ordinal);
    private string? newsViewKey;
    private bool checkingNews;
    private StackPanel? mainNews;
    private string? mainNewsKey;

    private void UpdateNewsBadge()
    {
        RenderMainNews();
        var unread = news.Items(L.Language).Count(item => item.Unread);
        if (newsButton is not null)
        {
            newsButton.Content = unread > 0 ? L.F("News and updates ({0})", unread) : L.T("News and updates");
            newsButton.Classes.Set("primary", unread > 0);
        }
        if (tray is not null)
            tray.ToolTipText = unread > 0 ? L.F("FST: {0} unread messages", unread) : "Fast Steam Tools";
    }

    private void RenderMainNews()
    {
        if (mainNews is null || preferencesOpen)
            return;
        var items = news.HomeHighlights(L.Language);
        var key = System.Text.Json.JsonSerializer.Serialize(new
        {
            Language = L.Language,
            items
        });
        if (mainNewsKey == key)
            return;
        mainNewsKey = key;
        mainNews.Children.Clear();
        mainNews.IsVisible = items.Count > 0;
        mainNews.Margin = items.Count > 0 ? new Thickness(0, 0, 0, 14) : default;
        foreach (var item in items)
        {
            var title = Text(item.Title, 14);
            title.MaxLines = 1;
            title.TextTrimming = TextTrimming.CharacterEllipsis;
            title.Foreground = Brush.Parse(item.IsUpdate ? "#9ecbff" : "#ff8b8b");
            var description = Text(item.IsUpdate ? "A new version is available. Open the release page to download it." : item.Body, 11);
            description.MaxLines = 2;
            description.TextTrimming = TextTrimming.CharacterEllipsis;
            var labels = new StackPanel { Spacing = 6, Children = { title, description } };
            var action = Button(item.IsUpdate ? "Download" : "Details", () =>
            {
                if (item.IsUpdate && item.Url is not null)
                    RunUi(() => { ProcessRunner.Open(item.Url); return Task.CompletedTask; });
                else
                    OpenNews();
            });
            var card = new Border
            {
                Name = item.IsUpdate ? "UpdateBanner" : "CriticalBanner",
                Padding = new Thickness(12),
                BorderThickness = new Thickness(1),
                Background = Brush.Parse(item.IsUpdate ? "#182536" : "#30191c"),
                BorderBrush = Brush.Parse(item.IsUpdate ? "#426086" : "#87434a"),
                Child = Row(labels, action, "*,140")
            };
            mainNews.Children.Add(card);
        }
    }

    private void UpdateNews()
    {
        UpdateNewsBadge();
        var fresh = news.Items(L.Language).Where(item => item.Unread && notifiedNews.Add(item.Id)).ToArray();
        if (!preview && fresh.Length > 0)
            Notify(L.F("New FST messages: {0}. Open News and updates to read them.", fresh.Length));
        RenderNews();
    }

    private void OpenNews()
    {
        if (newsWindow is null)
        {
            newsWindow = Window(620);
            newsWindow.Closed += (_, _) => { newsWindow = null; newsViewKey = null; };
        }
        RenderNews();
        newsWindow.Show();
        newsWindow.Activate();
    }

    private void RenderNews()
    {
        if (newsWindow is null)
            return;
        var items = news.Items(L.Language);
        // Keep scroll position when the ordinary status timer has no news changes to show.
        var key = System.Text.Json.JsonSerializer.Serialize(new
        {
            Language = L.Language,
            items,
            checkingNews,
            news.LastChecked,
            news.AnnouncementsUnavailable,
            news.ReleasesUnavailable,
            news.CacheUnavailable
        });
        if (newsViewKey == key)
            return;
        newsViewKey = key;
        var cards = new StackPanel { Spacing = 14 };
        foreach (var item in items)
        {
            var title = Text((item.Unread ? "● " : "") + item.Title, 16);
            title.Foreground = Brush.Parse(item.Severity == "critical" ? "#ff8b8b" : item.Severity == "warning" ? "#edc576" : "#e6e6de");
            var card = Stack(title, Text(item.Body));
            if (item.Url is not null)
                card.Children.Add(Button("Details", () => RunUi(() => { ProcessRunner.Open(item.Url); return Task.CompletedTask; })));
            cards.Children.Add(Card(card));
        }
        if (items.Count == 0)
            cards.Children.Add(Text("No news or updates right now."));
        if (news.AnnouncementsUnavailable || news.ReleasesUnavailable)
            cards.Children.Add(Text("Some sources could not be checked. Previously received messages may be shown until they expire.", 11, true));
        if (news.CacheUnavailable)
            cards.Children.Add(Text("Could not save news locally. Read messages may appear again after restarting FST.", 11, true));
        var check = Button(checkingNews ? "Checking…" : "Check now", async () =>
        {
            checkingNews = true;
            RenderNews();
            try
            {
                await news.RefreshAsync(stopping.Token);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
            finally { checkingNews = false; UpdateNews(); }
        });
        check.IsEnabled = !checkingNews;
        var read = Button("Mark all as read", () => { news.MarkRead(items.Select(item => item.Id)); UpdateNews(); });
        read.IsEnabled = items.Any(item => item.Unread);
        var footer = Stack(Text(news.LastChecked is { } time ? L.F("Last checked: {0}", time.ToLocalTime().ToString("g")) : L.T("Checking for news…"), 11, true), Row(check, read, "*,*"));
        var body = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), RowSpacing = 14 };
        body.Children.Add(Text("News and updates", 22));
        var scroll = new ScrollViewer { Content = cards, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        Grid.SetRow(scroll, 1);
        body.Children.Add(scroll);
        Grid.SetRow(footer, 2);
        body.Children.Add(footer);
        newsWindow.Content = Frame(newsWindow, body);
    }

    private async void PreviewNews()
    {
        try
        {
            var handler = new PreviewNewsHandler();
            using var http = new HttpClient(handler);
            File.Delete(Path.Combine(Settings.DataRoot, "preview-news.json"));
            news.Dispose();
            news = new AppNewsService(Path.Combine(Settings.DataRoot, "preview-news.json"), "linux", new Version(0, 1, 6), http);
            await news.RefreshAsync();
            var items = news.Items(L.Language);
            if (items.Count != 3 || items.Any(item => !item.Unread) || !items.Any(item => item.Severity == "critical") || !items.Any(item => item.Id.StartsWith("release:")))
                throw new InvalidOperationException("News preview must include notices and a newer release.");
            foreach (var code in new[] { "ru", "en", "be" })
            {
                L.Language = code;
                SetMainContent(main!);
                main!.Show();
                main.UpdateLayout();
                var banners = main.GetLogicalDescendants().OfType<Border>().Where(control => control.Name is "CriticalBanner" or "UpdateBanner").ToArray();
                if (banners.Length != 2 || banners[0].Name != "CriticalBanner" || banners[1].Name != "UpdateBanner")
                    throw new InvalidOperationException("Home must show both the incident and the update without opening news.");
                var homeScroll = main.GetLogicalDescendants().OfType<ScrollViewer>().Single(control => control.Name == "HomeContent");
                var before = banners.Select(banner => banner.TranslatePoint(new Point(), main)!.Value).ToArray();
                if (before[0].Y < 64 || before[1].Y + banners[1].Bounds.Height > homeScroll.TranslatePoint(new Point(), main)!.Value.Y
                    || homeScroll.Viewport.Height <= 0 || homeScroll.Extent.Height <= homeScroll.Viewport.Height)
                    throw new InvalidOperationException("Home banners must remain above a bounded scroll area.");
                using (var image = new Avalonia.Media.Imaging.RenderTargetBitmap(new PixelSize((int)main.Width, (int)main.Height), new Vector(96, 96)))
                {
                    image.Render(main);
                    image.Save(Path.Combine(Settings.DataRoot, "linux-home-news-" + code + ".png"));
                }
                homeScroll.Offset = new Vector(0, homeScroll.Extent.Height);
                main.UpdateLayout();
                if (banners.Where((banner, index) => banner.TranslatePoint(new Point(), main)!.Value != before[index]).Any())
                    throw new InvalidOperationException("Scrolling home controls must not hide critical/update banners.");
                Console.WriteLine("PASS persistent critical and update banners on home: " + code);
                OpenNews();
                newsWindow!.UpdateLayout();
                var scroll = newsWindow.GetLogicalDescendants().OfType<ScrollViewer>().First();
                if (scroll.Extent.Height <= scroll.Viewport.Height)
                    throw new InvalidOperationException("Long news must scroll.");
                void Save(string suffix)
                {
                    using var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(new PixelSize((int)newsWindow.Width, (int)newsWindow.Height), new Vector(96, 96));
                    bitmap.Render(newsWindow);
                    bitmap.Save(Path.Combine(Settings.DataRoot, "linux-news-" + code + suffix + ".png"));
                }
                Save("");
                scroll.Offset = new Vector(0, scroll.Extent.Height);
                newsWindow.UpdateLayout();
                var details = scroll.GetLogicalDescendants().OfType<Button>().Single(button => Equals(button.Content, L.T("Details")));
                var position = details.TranslatePoint(new Point(), scroll);
                var readButton = newsWindow.GetLogicalDescendants().OfType<Button>().Single(button => Equals(button.Content, L.T("Mark all as read")));
                var readPosition = readButton.TranslatePoint(new Point(), newsWindow);
                if (position is null || position.Value.Y < 0 || position.Value.Y + details.Bounds.Height > scroll.Bounds.Height
                    || readPosition is null || readPosition.Value.Y + readButton.Bounds.Height > newsWindow.Height)
                    throw new InvalidOperationException("Release link and acknowledgement must be reachable.");
                Save("-bottom");
                Console.WriteLine("PASS scrollable news and fixed action buttons: " + code);
            }
            var read = newsWindow!.GetLogicalDescendants().OfType<Button>().Single(button => Equals(button.Content, L.T("Mark all as read")));
            read.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            if (news.Items(L.Language).Any(item => item.Unread))
                throw new InvalidOperationException("News acknowledgement failed.");
            Console.WriteLine("PASS news acknowledgement button marks messages read without removing them");
            UpdateNewsBadge();
            if (mainNews!.Children.Count != 2 || !mainNews.IsVisible)
                throw new InvalidOperationException("Acknowledging news must not hide home alerts.");
            handler.Resolved = true;
            await news.RefreshAsync();
            UpdateNewsBadge();
            main!.UpdateLayout();
            if (mainNews.IsVisible || mainNews.Children.Count != 0)
                throw new InvalidOperationException("Resolved incidents and installed updates must disappear from home.");
            Console.WriteLine("PASS home banners survive acknowledgement and clear when no longer applicable");
        }
        catch (Exception e) { Console.Error.WriteLine(e); Environment.ExitCode = 1; }
        finally { exiting = true; lifetime.Shutdown(Environment.ExitCode); }
    }

    private sealed class PreviewNewsHandler : HttpMessageHandler
    {
        public bool Resolved
        {
            get; set;
        }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Resolved)
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(request.RequestUri!.Host == "api.github.com" ? """[{"tag_name":"v0.1.6","draft":false,"published_at":"2026-12-01T10:00:00Z"}]""" : """{"schemaVersion":1,"announcements":[]}""") });
            var json = request.RequestUri!.Host == "api.github.com"
                ? """[{"tag_name":"v0.1.7","draft":false,"prerelease":true,"published_at":"2026-12-01T10:00:00Z"}]"""
                : System.Text.Json.JsonSerializer.Serialize(new AnnouncementFeed(1,
                [
                    new("preview-ryuu", DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1), "critical", ["linux", "windows"],
                        new() { ["en"] = "Ryuu is temporarily unavailable", ["ru"] = "Ryuu временно недоступен", ["be"] = "Ryuu часова недаступны" },
                        new() { ["en"] = "Game downloads are unavailable. We will publish another message when the service recovers.", ["ru"] = "Скачивание игр недоступно. Когда сервис восстановится, мы опубликуем новое сообщение.", ["be"] = "Спампоўванне гульняў недаступнае. Калі сэрвіс адновіцца, мы апублікуем новае паведамленне." }),
                    new("preview-long", DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1), "info", ["linux"],
                        new() { ["en"] = "Long announcement" }, new() { ["en"] = string.Join("\n", Enumerable.Repeat("Detailed service information remains readable by scrolling.", 24)) })
                ]), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }
}
