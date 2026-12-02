using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Fst.Core;

public sealed record Announcement(string Id, DateTimeOffset StartsAt, DateTimeOffset ExpiresAt,
    string Severity, string[] Platforms, Dictionary<string, string> Title, Dictionary<string, string> Body, string? Url = null);
public sealed record AnnouncementFeed(int SchemaVersion, Announcement[] Announcements);
public sealed record AppRelease(string Tag, DateTimeOffset PublishedAt);
public sealed record NewsItem(string Id, string Title, string Body, string Severity, string? Url, bool Unread, bool IsUpdate = false);

/// <summary>Public, read-only developer messages. No Steam/Ryuu credentials or remote code are involved.</summary>
public static class AppNews
{
    public const string Repository = "superhe11/Fast-Steam-Tools";
    public const string AnnouncementsUrl = "https://raw.githubusercontent.com/" + Repository + "/main/announcements.json";
    public const string ReleasesUrl = "https://api.github.com/repos/" + Repository + "/releases?per_page=30";
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new OffsetDateConverter() } };

    private sealed class OffsetDateConverter : JsonConverter<DateTimeOffset>
    {
        public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.String || reader.GetString() is not { } text
                || !Regex.IsMatch(text, @"(Z|[+-][0-9]{2}:[0-9]{2})\z") || !reader.TryGetDateTimeOffset(out var value))
                throw new JsonException("Announcement dates require an explicit time zone.");
            return value;
        }
        public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) => writer.WriteStringValue(value);
    }

    public static Announcement[] ParseAnnouncements(string json)
    {
        try
        {
            var feed = JsonSerializer.Deserialize<AnnouncementFeed>(json, Json);
            if (feed is null || feed.SchemaVersion != 1 || feed.Announcements is null || feed.Announcements.Length > 100)
                throw new InvalidDataException("Invalid announcement feed.");
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in feed.Announcements)
            {
                if (item is null || item.Id is null || !Regex.IsMatch(item.Id, @"\A[a-zA-Z0-9][a-zA-Z0-9._-]{0,99}\z") || !ids.Add(item.Id)
                    || item.StartsAt == default || item.ExpiresAt <= item.StartsAt
                    || item.Severity is not ("info" or "warning" or "critical")
                    || item.Platforms is null || item.Platforms.Length == 0 || item.Platforms.Any(p => p is not ("linux" or "windows"))
                    || !ValidText(item.Title, 160) || !ValidText(item.Body, 8000) || (item.Url is not null && !SafeUrl(item.Url)))
                    throw new InvalidDataException("Invalid announcement.");
            }
            return feed.Announcements;
        }
        catch (JsonException e) { throw new InvalidDataException("Invalid announcement JSON.", e); }
    }

    private static bool ValidText(Dictionary<string, string>? values, int limit) => values is not null && values.Count <= 32
        && values.TryGetValue("en", out var english) && !string.IsNullOrWhiteSpace(english)
        && values.All(pair => !string.IsNullOrWhiteSpace(pair.Key) && !string.IsNullOrWhiteSpace(pair.Value) && pair.Value.Length <= limit);

    public static bool SafeUrl(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps && !string.IsNullOrEmpty(uri.Host) && string.IsNullOrEmpty(uri.UserInfo);

    // FST publishes ordinary v0.x.y tags as GitHub prereleases. Include those, but exclude alpha/beta/RC tags.
    public static Version? ReleaseVersion(string? tag) => tag is not null && Regex.IsMatch(tag, @"\Av?[0-9]+\.[0-9]+\.[0-9]+\z")
        && Version.TryParse(tag.TrimStart('v'), out var version) ? version : null;

    public static AppRelease? ParseReleases(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("Invalid release feed.");
            AppRelease? newest = null;
            foreach (var release in document.RootElement.EnumerateArray())
            {
                if (release.ValueKind != JsonValueKind.Object || !release.TryGetProperty("draft", out var draft) || draft.ValueKind != JsonValueKind.False
                    || !release.TryGetProperty("tag_name", out var tag) || tag.ValueKind != JsonValueKind.String
                    || ReleaseVersion(tag.GetString()) is not { } version
                    || !release.TryGetProperty("published_at", out var published) || published.ValueKind != JsonValueKind.String || !published.TryGetDateTimeOffset(out var date))
                    continue;
                if (newest is null || version > ReleaseVersion(newest.Tag))
                    newest = new(tag.GetString()!, date);
            }
            return newest;
        }
        catch (JsonException e) { throw new InvalidDataException("Invalid release JSON.", e); }
    }

    public static string Localized(Dictionary<string, string> text, string language) => text.GetValueOrDefault(language, text["en"]);
}

/// <summary>One instance per running app. Independent sources, bounded requests, durable cache/read state.</summary>
public sealed class AppNewsService : IDisposable
{
    private sealed record Cache(string? Announcements, string? Releases, string[] ReadIds);
    private readonly HttpClient http;
    private readonly bool ownsHttp;
    private readonly string stateFile, platform;
    private readonly Version installed;
    private readonly TimeSpan requestTimeout;
    private readonly SemaphoreSlim refresh = new(1, 1);
    private readonly object sync = new();
    private Announcement[] announcements = [];
    private AppRelease? release;
    private string? announcementsJson, releasesJson;
    private DateTimeOffset? lastChecked;
    private readonly HashSet<string> readIds = new(StringComparer.Ordinal);
    public static TimeSpan PollInterval => TimeSpan.FromMinutes(15);
    public bool AnnouncementsUnavailable
    {
        get; private set;
    }
    public bool ReleasesUnavailable
    {
        get; private set;
    }
    public bool CacheUnavailable
    {
        get; private set;
    }
    public DateTimeOffset? LastChecked
    {
        get
        {
            lock (sync)
                return lastChecked;
        }
        private set
        {
            lock (sync)
                lastChecked = value;
        }
    }

    public AppNewsService(string stateFile, string platform, Version installed, HttpClient? http = null, TimeSpan? requestTimeout = null)
    {
        this.stateFile = stateFile;
        this.platform = platform;
        this.installed = new Version(installed.Major, installed.Minor, Math.Max(0, installed.Build));
        this.http = http ?? new HttpClient(new HttpClientHandler { UseCookies = false });
        ownsHttp = http is null;
        this.requestTimeout = requestTimeout ?? TimeSpan.FromSeconds(15);
        Load();
    }

    public IReadOnlyList<NewsItem> Items(string language, DateTimeOffset? now = null)
    {
        lock (sync)
        {
            var date = now ?? DateTimeOffset.UtcNow;
            var items = announcements.Where(a => a.StartsAt <= date && date < a.ExpiresAt && a.Platforms.Contains(platform))
                .OrderByDescending(a => a.Severity == "critical" ? 2 : a.Severity == "warning" ? 1 : 0).ThenByDescending(a => a.StartsAt)
                .Select(a => new NewsItem("notice:" + a.Id, AppNews.Localized(a.Title, language), AppNews.Localized(a.Body, language), a.Severity, a.Url, !readIds.Contains("notice:" + a.Id))).ToList();
            if (release is not null && AppNews.ReleaseVersion(release.Tag) > installed)
                items.Add(new("release:" + release.Tag, Localization.F("FST {0} is available", release.Tag),
                    Localization.F("Installed version: {0}. Open the release page for downloads and installation instructions.", installed),
                    "info", "https://github.com/" + AppNews.Repository + "/releases/tag/" + release.Tag, !readIds.Contains("release:" + release.Tag), IsUpdate: true));
            return items;
        }
    }

    /// <summary>Persistent home-screen alerts. Acknowledgement never hides an active incident or update.</summary>
    public IReadOnlyList<NewsItem> HomeHighlights(string language, DateTimeOffset? now = null)
    {
        var items = Items(language, now);
        var critical = items.Where(item => item.Severity == "critical").ToArray();
        var highlights = new List<NewsItem>();
        if (critical.Length > 0)
            highlights.Add(critical.Length == 1 ? critical[0] : critical[0] with
            {
                Title = Localization.F("Critical announcements ({0})", critical.Length),
                Body = string.Join("\n", critical.Select(item => item.Title)),
                Url = null
            });
        highlights.AddRange(items.Where(item => item.IsUpdate));
        return highlights;
    }

    public void MarkRead(IEnumerable<string> ids)
    {
        lock (sync)
        {
            foreach (var id in ids)
                readIds.Add(id);
            Save();
        }
    }

    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                await RefreshAsync(ct).ConfigureAwait(false);
                await Task.Delay(PollInterval, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        // A manual check and the background poll share the same operation.
        if (!await refresh.WaitAsync(0, ct).ConfigureAwait(false))
            return;
        try
        {
            await Task.WhenAll(AnnouncementsAsync(ct), ReleasesAsync(ct)).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            lock (sync)
            {
                LastChecked = DateTimeOffset.UtcNow;
                Save();
            }
        }
        finally { refresh.Release(); }
    }

    private async Task AnnouncementsAsync(CancellationToken ct)
    {
        try
        {
            var json = await GetAsync(AppNews.AnnouncementsUrl, ct).ConfigureAwait(false);
            var parsed = AppNews.ParseAnnouncements(json);
            lock (sync)
            {
                announcements = parsed;
                announcementsJson = json;
                AnnouncementsUnavailable = false;
            }
        }
        catch (Exception e) when (FetchError(e, ct)) { AnnouncementsUnavailable = true; }
    }
    private async Task ReleasesAsync(CancellationToken ct)
    {
        try
        {
            var json = await GetAsync(AppNews.ReleasesUrl, ct).ConfigureAwait(false);
            var parsed = AppNews.ParseReleases(json);
            lock (sync)
            {
                release = parsed;
                releasesJson = json;
                ReleasesUnavailable = false;
            }
        }
        catch (Exception e) when (FetchError(e, ct)) { ReleasesUnavailable = true; }
    }
    private static bool FetchError(Exception e, CancellationToken ct) => !ct.IsCancellationRequested
        && e is HttpRequestException or IOException or InvalidDataException or OperationCanceledException;

    private async Task<string> GetAsync(string url, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(requestTimeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("Fast-Steam-Tools/" + installed);
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(1024 * 1024, budget.Token).ConfigureAwait(false);
        return await response.Content.ReadAsStringAsync(budget.Token).ConfigureAwait(false);
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(stateFile))
                return;
            if (new FileInfo(stateFile).Length > 8 * 1024 * 1024)
                throw new InvalidDataException("News cache is too large.");
            var cache = JsonSerializer.Deserialize<Cache>(File.ReadAllText(stateFile), AppNews.Json);
            if (cache is null)
                return;
            if (cache.Announcements is not null)
                announcements = AppNews.ParseAnnouncements(cache.Announcements);
            if (cache.Releases is not null)
                release = AppNews.ParseReleases(cache.Releases);
            announcementsJson = cache.Announcements;
            releasesJson = cache.Releases;
            foreach (var id in (cache.ReadIds ?? []).Where(id => id is not null).TakeLast(512))
                readIds.Add(id);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or JsonException) { CacheUnavailable = true; }
    }
    private void Save()
    {
        var temporary = stateFile + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(stateFile))!);
            var activeIds = announcements.Select(a => "notice:" + a.Id).ToHashSet(StringComparer.Ordinal);
            if (release is not null)
                activeIds.Add("release:" + release.Tag);
            readIds.IntersectWith(activeIds);
            File.WriteAllText(temporary, JsonSerializer.Serialize(new Cache(announcementsJson, releasesJson, readIds.ToArray()), AppNews.Json));
            File.Move(temporary, stateFile, overwrite: true);
            CacheUnavailable = false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { CacheUnavailable = true; }
        finally
        {
            try
            {
                File.Delete(temporary);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
    public void Dispose()
    {
        if (ownsHttp)
            http.Dispose();
    }
}
