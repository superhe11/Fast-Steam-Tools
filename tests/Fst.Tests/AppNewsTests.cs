using System.Net;
using System.Text.Json;
using Fst.Core;

internal static class AppNewsTests
{
    private static readonly JsonSerializerOptions json = new(JsonSerializerDefaults.Web);
    private const string Releases = """
        [
          {"tag_name":"v0.1.9","draft":false,"prerelease":true,"published_at":"2026-12-01T10:00:00Z"},
          {"tag_name":"v99.0.0","draft":true,"published_at":"2026-12-01T10:00:00Z"},
          {"tag_name":"v2.0.0-beta.1","draft":false,"published_at":"2026-12-01T10:00:00Z"},
          {"tag_name":"v0.1.10","draft":false,"prerelease":true,"published_at":"2026-11-30T10:00:00Z"},
          {"tag_name":"v3.0.0","draft":false,"published_at":null}
        ]
        """;

    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var date = DateTimeOffset.UtcNow;
        var active = new Announcement("ryuu-outage", date.AddHours(-1), date.AddHours(1), "critical", ["linux", "windows"],
            new()
            {
                ["en"] = "Ryuu unavailable",
                ["ru"] = "Ryuu недоступен"
            },
            new()
            {
                ["en"] = "Downloads are temporarily unavailable."
            }, "https://github.com/superhe11/Fast-Steam-Tools/issues");
        var scheduled = active with
        {
            Id = "scheduled",
            StartsAt = date.AddDays(1),
            ExpiresAt = date.AddDays(2)
        };
        var expired = active with
        {
            Id = "expired",
            StartsAt = date.AddDays(-2),
            ExpiresAt = date.AddDays(-1)
        };
        var windows = active with
        {
            Id = "windows",
            Platforms = ["windows"],
            Severity = "info"
        };
        string Feed(params Announcement[] items) => JsonSerializer.Serialize(new AnnouncementFeed(1, items), json);
        var feed = Feed(active, scheduled, expired, windows);
        AppNews.ParseAnnouncements(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "announcements.json")));
        check(true, "repository announcement feed passes production validation");
        void Reject(string text, string name)
        {
            try
            {
                AppNews.ParseAnnouncements(text);
            }
            catch (InvalidDataException) { check(true, name); return; }
            throw new Exception("Expected announcement rejection: " + name);
        }
        Reject("<html>not JSON</html>", "announcement HTML rejected");
        Reject("""{"schemaVersion":2,"announcements":[]}""", "unknown announcement schema rejected");
        Reject("""{"schemaVersion":1,"announcements":[null]}""", "null announcement rejected");
        Reject(Feed(active, active), "duplicate announcement IDs rejected");
        Reject(Feed(active with
        {
            Id = "trailing-newline\n"
        }), "announcement ID cannot contain a trailing newline");
        Reject(Feed(active with
        {
            ExpiresAt = active.StartsAt
        }), "invalid announcement lifetime rejected");
        var noZone = System.Text.Json.Nodes.JsonNode.Parse(Feed(active))!;
        noZone["announcements"]![0]!["startsAt"] = "2026-12-02T13:00:00";
        Reject(noZone.ToJsonString(), "announcement dates cannot depend on the user's local time zone");
        Reject(Feed(active with
        {
            Title = new()
            {
                ["ru"] = "Нет fallback"
            }
        }), "announcement requires English fallback");
        Reject(Feed(active with
        {
            Platforms = ["unknown"]
        }), "unknown announcement platform rejected");
        Reject(Feed(active with
        {
            Body = new()
            {
                ["en"] = new string('a', 8001)
            }
        }), "oversize announcement body rejected");
        foreach (var url in new[] { "file:///etc/passwd", "javascript:alert(1)", "http://example.org", "steam://run/1", "https://user:pass@example.org" })
            Reject(Feed(active with
            {
                Url = url
            }), "unsafe announcement action rejected: " + url.Split(':')[0]);
        check(AppNews.ParseReleases(Releases)?.Tag == "v0.1.10", "release comparison is numeric, ignores drafts and beta tags, includes ordinary pre-1.0 releases");
        check(AppNews.ParseReleases("[]") is null && AppNews.ReleaseVersion("v1.0.0-rc.1") is null && AppNews.ReleaseVersion("v1.0.0\n") is null, "empty release list and non-release tags do not advertise an update");

        var state = Path.Combine(root, "news.json");
        var failAnnouncements = false;
        var failReleases = false;
        using var http = new HttpClient(new FakeHandler(request =>
        {
            check(request.Headers.UserAgent.ToString().Contains("Fast-Steam-Tools/") && request.Headers.Authorization is null && !request.Headers.Contains("X-Auth-Key"), "news uses identified public requests without Ryuu credentials");
            var notices = request.RequestUri!.Host == "raw.githubusercontent.com";
            return new HttpResponseMessage(notices && failAnnouncements ? HttpStatusCode.ServiceUnavailable : !notices && failReleases ? HttpStatusCode.TooManyRequests : HttpStatusCode.OK)
            {
                Content = new StringContent(notices ? feed : Releases)
            };
        }));
        using (var news = new AppNewsService(state, "linux", new Version(0, 1, 6, 0), http))
        {
            await news.RefreshAsync();
            var items = news.Items("ru", date);
            check(items.Count == 2 && items[0].Title == "Ryuu недоступен" && items[0].Body == active.Body["en"], "news filters scheduled, expired and foreign-platform items and falls back per translated field");
            check(items.All(item => item.Unread) && items.Last().Url!.EndsWith("/releases/tag/v0.1.10"), "new notices and releases start unread and update links point to the project release page");
            check(news.HomeHighlights("ru", date).Count == 2 && news.HomeHighlights("ru", date)[0].Severity == "critical" && news.HomeHighlights("ru", date)[1].IsUpdate,
                "home screen highlights the active incident before the available update");
            check(news.Items("en", active.ExpiresAt).All(item => item.Id != "notice:ryuu-outage"), "cached notice expires exactly at expiry without a new network request");
            news.MarkRead(items.Select(item => item.Id));
            check(news.Items("ru", date).All(item => !item.Unread) && File.Exists(state), "acknowledgement keeps visible messages and persists read state");
            check(news.HomeHighlights("ru", date).Count == 2 && news.HomeHighlights("ru", date).All(item => !item.Unread), "reading news never hides an active home-screen incident or update");
            check(news.HomeHighlights("en", active.ExpiresAt).Count == 1 && news.HomeHighlights("en", active.ExpiresAt)[0].IsUpdate, "expired incidents leave the home screen without hiding an update");
            failAnnouncements = true;
            await news.RefreshAsync();
            check(news.AnnouncementsUnavailable && !news.ReleasesUnavailable && news.Items("en", date).Count == 2, "announcement outage preserves cache and does not block release checks");
            failAnnouncements = false;
            failReleases = true;
            feed = Feed(active with
            {
                Id = "recovered",
                Severity = "info"
            });
            await news.RefreshAsync();
            check(!news.AnnouncementsUnavailable && news.ReleasesUnavailable && news.Items("en", date).Any(item => item.Id == "notice:recovered" && item.Unread), "rate-limited release endpoint does not block a new service announcement");
            check(news.Items("en", date).All(item => item.Id != "notice:ryuu-outage"), "successful feed replacement withdraws resolved announcements");
            check(news.HomeHighlights("en", date).Count == 1 && news.HomeHighlights("en", date)[0].IsUpdate, "informational recovery notices do not remain as critical home banners");
            feed = "{}";
            await news.RefreshAsync();
            check(news.AnnouncementsUnavailable && news.Items("en", date).Any(item => item.Id == "notice:recovered"), "malformed feed preserves last valid announcements");
        }
        using (var restored = new AppNewsService(state, "linux", new Version(0, 1, 6), http))
        {
            check(restored.Items("en", date).Any(item => item.Id == "release:v0.1.10" && !item.Unread) && restored.Items("en", date).Any(item => item.Id == "notice:recovered" && item.Unread), "offline restart restores independent caches and read state");
            check(restored.Items("en", active.ExpiresAt).All(item => !item.Id.StartsWith("notice:")), "offline restart does not resurrect expired incidents");
            feed = Feed();
            failReleases = false;
            await restored.RefreshAsync();
            check(restored.Items("en", date).Count == 1, "empty published feed clears announcements");
        }
        feed = Feed(active, windows);
        using (var news = new AppNewsService(Path.Combine(root, "windows-news.json"), "windows", new Version(0, 1, 10), http))
        {
            await news.RefreshAsync();
            check(news.Items("be", date).Count == 2 && news.Items("be", date)[0].Title == active.Title["en"], "Windows targeting and unknown-language fallback work, equal release version is hidden");
            check(news.HomeHighlights("be", date).Count == 1 && !news.HomeHighlights("be", date)[0].IsUpdate, "installed version removes update banner and ordinary notices stay in the news center");
        }
        feed = Feed(active, active with
        {
            Id = "another-outage"
        }, windows);
        using (var news = new AppNewsService(Path.Combine(root, "multiple-incidents.json"), "linux", new Version(0, 1, 6), http))
        {
            await news.RefreshAsync();
            var home = news.HomeHighlights("en", date);
            check(home.Count == 2 && home[0].Body.Split('\n').Length == 2 && home[1].IsUpdate, "multiple critical incidents are grouped so the update remains visible on the home screen");
            feed = Feed(windows);
            await news.RefreshAsync();
            check(news.HomeHighlights("en", date).Count == 1 && news.HomeHighlights("en", date)[0].IsUpdate, "resolved and foreign-platform incidents leave the home banner immediately");
        }
        feed = Feed(active, windows);
        File.WriteAllText(Path.Combine(root, "corrupt-news.json"), "broken JSON");
        using (var news = new AppNewsService(Path.Combine(root, "corrupt-news.json"), "linux", new Version(0, 1, 6), http))
        {
            check(news.CacheUnavailable && news.Items("en").Count == 0, "corrupt local news cache does not block application startup");
            await news.RefreshAsync();
            check(!news.CacheUnavailable && news.Items("en").Count > 0, "successful check repairs corrupt cache");
        }
        var blockedState = Path.Combine(root, "blocked-news");
        Directory.CreateDirectory(blockedState);
        using (var news = new AppNewsService(blockedState, "linux", new Version(0, 1, 6), http))
        {
            await news.RefreshAsync();
            news.MarkRead(news.Items("en").Select(item => item.Id));
            check(news.CacheUnavailable && news.Items("en").Count > 0 && news.Items("en").All(item => !item.Unread), "cache write failure preserves fetched news and in-memory acknowledgement");
        }

        using var slowHttp = new HttpClient(new AsyncHandler(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));
        using (var news = new AppNewsService(Path.Combine(root, "slow-news.json"), "linux", new Version(0, 1, 6), slowHttp, TimeSpan.FromMilliseconds(100)))
        {
            await news.RefreshAsync().WaitAsync(TimeSpan.FromSeconds(5));
            check(news.AnnouncementsUnavailable && news.ReleasesUnavailable, "news timeout bounds stalled response headers independently of app operations");
        }
        foreach (var cancel in new[] { false, true })
        {
            var streams = new List<StallingDownloadStream>();
            using var slowBody = new HttpClient(new FakeHandler(_ =>
            {
                var stream = new StallingDownloadStream();
                streams.Add(stream);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) };
            }));
            using var ct = new CancellationTokenSource();
            using var news = new AppNewsService(Path.Combine(root, "body-news.json"), "linux", new Version(0, 1, 6), slowBody, cancel ? TimeSpan.FromSeconds(30) : TimeSpan.FromMilliseconds(100));
            var task = news.RefreshAsync(ct.Token);
            await Task.WhenAll(streams.Select(stream => stream.Waiting.Task)).WaitAsync(TimeSpan.FromSeconds(5));
            if (cancel)
                ct.Cancel();
            try
            {
                await task.WaitAsync(TimeSpan.FromSeconds(5));
                check(!cancel && news.AnnouncementsUnavailable && news.ReleasesUnavailable, "news timeout also bounds a stalled response body");
            }
            catch (OperationCanceledException) when (cancel) { check(true, "app shutdown cancels news response bodies promptly"); }
            check(streams.Count == 2 && streams.All(stream => stream.Disposed), "news disposes both stalled source response streams");
        }
        using var hugeHttp = new HttpClient(new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(new string('x', 1024 * 1024 + 1)) }));
        using (var news = new AppNewsService(Path.Combine(root, "huge-news.json"), "linux", new Version(0, 1, 6), hugeHttp))
        {
            await news.RefreshAsync();
            check(news.AnnouncementsUnavailable && news.ReleasesUnavailable && news.Items("en").Count == 0, "news rejects oversized network payloads");
        }
        var requests = 0;
        using var releaseFetch = new CancellationTokenSource();
        using var concurrentHttp = new HttpClient(new AsyncHandler(async (request, ct) =>
        {
            Interlocked.Increment(ref requests);
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));
        using (var news = new AppNewsService(Path.Combine(root, "concurrent-news.json"), "linux", new Version(0, 1, 6), concurrentHttp))
        {
            var first = news.RefreshAsync(releaseFetch.Token);
            await news.RefreshAsync().WaitAsync(TimeSpan.FromSeconds(5));
            check(requests == 2, "manual refresh cannot overlap an in-flight poll");
            releaseFetch.Cancel();
            try
            {
                await first;
            }
            catch (OperationCanceledException) { }
        }
    }
}
