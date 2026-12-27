using System.Text.Json;
using Fst.App;
using Fst.Core;

internal static class NewsUiTests
{
    public static void Run(string root, Action<bool, string> check)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                RunOnUiThread(root, check);
            }
            catch (Exception e) { failure = e; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
            throw new InvalidOperationException("Windows news UI regression failed.", failure);
    }

    private static void RunOnUiThread(string root, Action<bool, string> check)
    {
        var locales = Path.Combine(root, "long-tray-locale");
        Directory.CreateDirectory(locales);
        var template = new string('a', 126) + "😀 {0} unread messages";
        File.WriteAllText(Path.Combine(locales, "zz.json"), JsonSerializer.Serialize(new
        {
            code = "zz",
            name = "Long tray",
            steamLanguage = "english",
            messages = new Dictionary<string, string> { ["FST: {0} unread messages"] = template }
        }));
        var previousLanguage = Localization.Language;
        try
        {
            Localization.Reload(locales);
            Localization.Language = "zz";
            var tooltip = TrayContext.NewsTrayText(1);
            using var icon = new NotifyIcon();
            icon.Text = tooltip;
            check(tooltip.Length == 126 && !char.IsHighSurrogate(tooltip[^1]) && icon.Text == tooltip,
                "long external translation fits Windows tray limit without splitting a surrogate pair");
            check(TrayContext.NewsTrayText(0) == "Fast Steam Tools", "empty news uses the normal tray tooltip");
        }
        finally
        {
            Localization.Reload(Path.Combine(AppContext.BaseDirectory, "locales"));
            Localization.Language = previousLanguage;
        }
        using var http = new HttpClient(new NewsHandler());
        using var news = new AppNewsService(Path.Combine(root, "news.json"), "windows", new Version(0, 1, 6), http);
        news.RefreshAsync().GetAwaiter().GetResult();
        var original = Localization.Language;
        try
        {
            foreach (var language in new[] { "en", "ru", "be" })
            {
                Localization.Language = language;
                var settings = new Settings { SteamRoot = root, LuaDirectory = Path.Combine(root, "lua"), DepotDirectory = Path.Combine(root, "depotcache") };
                var session = new RyuuSession(loadSaved: false);
                var jobs = new JobService(settings, session, _ => { }, () => { });
                var injector = new CdpInjector(jobs);
                var openedNews = false;
                using (var home = new SettingsForm(settings, injector, session, jobs, () => { }, news, () => openedNews = true))
                {
                    home.Show();
                    home.PerformLayout();
                    var highlights = home.Controls.OfType<Panel>().Single(control => control.Name == "MainNews");
                    var content = home.Controls.OfType<Panel>().Single(control => control.Name == "HomeContent");
                    check(highlights.Visible && highlights.Controls.Count == 2 && highlights.Controls[0].Name == "CriticalBanner" && highlights.Controls[1].Name == "UpdateBanner",
                        "Windows home shows the active incident and new version without opening news: " + language);
                    check(highlights.Bottom < content.Top && content.Bottom <= home.ClientSize.Height && content.AutoScroll && content.Height > 0,
                        "Windows home alerts remain fixed above scrollable controls: " + language);
                    var cartButton = content.Controls.OfType<Button>().Single(b => b.Text == Localization.F("Cart ({0})", jobs.Cart.Ids.Length));
                    cartButton.PerformClick();
                    cartButton.PerformClick();
                    var cart = home.OwnedForms.OfType<CartForm>().Single();
                    check(cart.Visible && cart.Controls.OfType<Button>().Any(b => b.Text == Localization.T("Remove from cart")),
                        "Windows home opens the localized cart: " + language);
                    cart.Close();
                    var service = home.Controls.OfType<Button>().Single(b => b.Name == "Maintenance");
                    service.PerformClick();
                    service.PerformClick();
                    var maintenance = home.OwnedForms.OfType<MaintenanceForm>().Single();
                    check(maintenance.Visible && maintenance.Controls.OfType<Panel>().SelectMany(p => p.Controls.OfType<Label>()).Count(l => l.Text.Length > 0) >= 10
                        && maintenance.Controls.OfType<Button>().Any(b => b.Text == Localization.T("Backups"))
                        && maintenance.Controls.OfType<Button>().Any(b => b.Text == Localization.T("Update FST"))
                        && maintenance.Controls.OfType<Panel>().SelectMany(p => p.Controls.OfType<Button>()).Any(b => b.Text == Localization.T("Reinstall")),
                        "Windows home opens localized maintenance, components and backup controls: " + language);
                    if (Environment.GetEnvironmentVariable("FST_MAINTENANCE_PREVIEW") is { } preview)
                    {
                        using var bitmap = new Bitmap(maintenance.Width, maintenance.Height);
                        maintenance.DrawToBitmap(bitmap, maintenance.ClientRectangle);
                        bitmap.Save(Path.Combine(preview, language + ".png"));
                    }
                    maintenance.Close();
                    highlights.Controls[0].Controls.OfType<Button>().Single().PerformClick();
                    check(openedNews, "Windows home incident opens full details: " + language);
                    home.Close();
                }
                using var form = new NewsForm(news, CancellationToken.None);
                form.Show();
                form.PerformLayout();
                var cards = form.Controls.OfType<FlowLayoutPanel>().Single();
                check(cards.Controls.Count == 2 && cards.VerticalScroll.Visible, "Windows news scrolls long announcements: " + language);
                foreach (var card in cards.Controls.OfType<Panel>())
                {
                    var labels = card.Controls.OfType<Label>().OrderBy(label => label.Top).ToArray();
                    check(labels.Length == 2 && labels[0].Bottom <= labels[1].Top && labels[1].Bottom <= card.Height,
                        "Windows news titles and bodies fit without overlap: " + language);
                    check(labels.All(label => label.PreferredSize.Height <= label.Height), "Windows news labels fit their complete text: " + language);
                }
                var read = form.Controls.OfType<Button>().Single(button => button.Text == Localization.T("Mark all as read"));
                check(read.Bottom <= form.ClientSize.Height && read.Top >= cards.Bottom, "Windows news acknowledgement remains below the scroll area: " + language);
                form.Close();
            }
            using var acknowledgement = new NewsForm(news, CancellationToken.None);
            acknowledgement.Show();
            var button = acknowledgement.Controls.OfType<Button>().Single(control => control.Text == Localization.T("Mark all as read"));
            check(button.Enabled && news.Items(Localization.Language).All(item => item.Unread), "Windows news starts with an enabled acknowledgement action");
            button.PerformClick();
            check(!button.Enabled && news.Items(Localization.Language).Count == 2 && news.Items(Localization.Language).All(item => !item.Unread), "Windows acknowledgement button marks notices and releases read without removing them");
            check(news.HomeHighlights(Localization.Language).Count == 2, "Windows home alerts remain after marking news read");
            acknowledgement.Close();
        }
        finally { Localization.Language = original; }
    }

    private sealed class NewsHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var json = request.RequestUri!.Host == "api.github.com"
                ? """[{"tag_name":"v0.1.7","draft":false,"prerelease":true,"published_at":"2026-12-01T10:00:00Z"}]"""
                : JsonSerializer.Serialize(new AnnouncementFeed(1,
                    [new("long-news", DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1), "critical", ["windows"],
                        new() { ["en"] = "A long developer announcement title that must wrap across several lines without overlapping the body text" },
                        new() { ["en"] = string.Join("\n", Enumerable.Repeat("Long service announcements must remain completely readable.", 40)) })]),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web));
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }
}
