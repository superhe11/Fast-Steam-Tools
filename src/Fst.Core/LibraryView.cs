using System.Text.Json;
using L = Fst.Core.Localization;

namespace Fst.Core;

// Selection spans pages but is always confined to the current filter.
public sealed class LibraryView(string directory)
{
    public const int PageSize = 6;
    public static readonly string[] States = ["All states", "Lua only", "Installed", "Incomplete", "Unknown"];
    public static readonly string[] Sorts = ["Recently added", "By name"];
    public LibraryGroups Groups { get; } = new(directory);
    public HashSet<string> Selected { get; } = [];
    public LibraryGame[] Games { get; private set; } = [];
    public LibraryGame[] Visible { get; private set; } = [];
    public string[] Sections => [L.T("All games"), L.T("Favorites"), .. Groups.Names.Select(n => "• " + n)];
    public int Page
    {
        get; set;
    }
    public int Pages => Math.Max(1, (Visible.Length + PageSize - 1) / PageSize);
    public IEnumerable<LibraryGame> Cards => Visible.Skip(Page * PageSize).Take(PageSize);
    public string Count => L.F("Added: {0} · selected: {1}", Visible.Length, Selected.Count);
    public bool AllSelected => Visible.Length > 0 && Selected.Count == Visible.Length;
    public string? Collection
    {
        get; private set;
    }
    public int Section
    {
        get; set;
    }
    public int State
    {
        get; set;
    }
    public int Sort
    {
        get; set;
    }

    public IEnumerable<(string Label, Action Apply)> MembershipActions()
    {
        if (Selected.Count == 0)
            yield break;
        yield return (L.T("Add to favorites"), () => Groups.Set(null, Selected, true));
        yield return (L.T("Remove from favorites"), () => Groups.Set(null, Selected, false));
        foreach (var name in Groups.Names)
            yield return (L.F("Add to {0}", name), () => Groups.Set(name, Selected, true));
        if (Collection is { } current)
            yield return (L.F("Remove from {0}", current), () => Groups.Set(current, Selected, false));
    }

    private string currentQuery = "";
    public void Filter(string query)
    {
        currentQuery = query;
        Collection = Section > 1 ? Groups.Names.ElementAt(Section - 2) : null;
        var source = Section == 0 ? Games : Games.Where(g => Groups.Contains(Collection, g.Id));
        Visible = GameLibrary.Filter(source, query, State > 0 ? (GameState)(State - 1) : null, Sort == 1);
        Selected.IntersectWith(Visible.Select(g => g.Id));
        Page = Math.Clamp(Page, 0, Pages - 1);
    }

    public void ToggleAll()
    {
        if (AllSelected)
            Selected.Clear();
        else
            Selected.UnionWith(Visible.Select(g => g.Id));
    }

    public void CreateCollection(string name)
    {
        Groups.Create(name, Selected);
        Section = Array.IndexOf(Groups.Names.ToArray(), name.Trim()) + 2;
        Page = 0;
    }

    public void ToggleFavorite(string id) => Groups.Set(null, [id], !Groups.Contains(null, id));
    public string Export() => GameLibrary.Export(Visible.Where(g => Selected.Count == 0 || Selected.Contains(g.Id)));
    public int Import(string path, InstallCart cart, IEnumerable<string> luaDirectories)
    {
        if (new FileInfo(path).Length > 1024 * 1024)
            throw new InvalidDataException(L.T("AppID list exceeds 1 MB."));
        // Recheck installed IDs without replacing the snapshot used by pending cover requests.
        var installed = LuaCatalog.List(luaDirectories).Select(entry => entry.AppId).ToArray();
        return GameLibrary.Import(File.ReadAllText(path), cart, installed);
    }

    private readonly string cache = Path.Combine(directory, "library-cache");
    private string language = L.SteamLanguage;
    public void Reload(string root, IEnumerable<string> directories)
    {
        language = L.SteamLanguage;
        Games = GameLibrary.Read(root, directories).Select(game =>
        {
            var name = game.Name;
            var cover = FindHeader(root, game.Id);
            try
            {
                var file = Path.Combine(cache, game.Id + "." + language + ".txt");
                if (name.Length == 0 && File.Exists(file))
                    name = File.ReadAllText(file);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            return game with
            {
                Name = name,
                Cover = cover
            };
        }).ToArray();
    }

    private string? FindHeader(string root, string id)
    {
        var folder = Path.Combine(root, "appcache", "librarycache");
        var app = Path.Combine(folder, id);
        try
        {
            if (Path.IsPathFullyQualified(root))
            {
                foreach (var path in new[] { Path.Combine(app, "header.jpg"), Path.Combine(folder, id + "_header.jpg") })
                    if (File.Exists(path))
                        return path;
                if (Directory.Exists(app))
                    foreach (var sub in Directory.EnumerateDirectories(app).Prepend(app))
                        foreach (var file in new[] { "library_header.jpg", "header.jpg" })
                            if (File.Exists(Path.Combine(sub, file)))
                                return Path.Combine(sub, file);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        var cached = Path.Combine(cache, id + ".jpg");
        return File.Exists(cached) ? cached : null;
    }

    // Work in small batches on the caller's UI context. A reload invalidates old results.
    public async Task LoadDetailsAsync(Action changed, CancellationToken token, HttpMessageHandler? handler = null)
    {
        var snapshot = Games;
        var snapshotLanguage = language;
        var first = Cards.Select(g => g.Id).ToHashSet();
        using var http = new HttpClient(handler ?? new HttpClientHandler()) { Timeout = TimeSpan.FromSeconds(8), MaxResponseContentBufferSize = 4 * 1024 * 1024 };
        foreach (var batch in Enumerable.Range(0, snapshot.Length).Where(i => snapshot[i].Name.Length == 0 || snapshot[i].Cover == null)
            .OrderByDescending(i => first.Contains(snapshot[i].Id)).Chunk(3))
        {
            if (token.IsCancellationRequested || Games != snapshot)
                return;
            var results = await Task.WhenAll(batch.Select(i => FetchAsync(http, snapshot[i], snapshotLanguage, token)));
            if (token.IsCancellationRequested || Games != snapshot)
                return;
            var updated = false;
            for (int i = 0; i < batch.Length; ++i)
            {
                updated |= snapshot[batch[i]] != results[i];
                snapshot[batch[i]] = results[i];
            }
            if (!updated)
                continue;
            var previous = Cards.ToArray();
            var count = Visible.Length;
            Filter(currentQuery);
            if (count != Visible.Length || !Cards.SequenceEqual(previous))
                changed();
        }
    }

    private async Task<LibraryGame> FetchAsync(HttpClient http, LibraryGame game, string steamLanguage, CancellationToken token)
    {
        async Task<string> CacheAsync(string extension, byte[] bytes)
        {
            Directory.CreateDirectory(cache);
            var path = Path.Combine(cache, game.Id + extension);
            var temp = path + "." + Guid.NewGuid().ToString("N");
            try
            {
                await File.WriteAllBytesAsync(temp, bytes, token);
                File.Move(temp, path, true);
                return path;
            }
            finally { File.Delete(temp); }
        }
        try
        {
            var url = $"https://store.steampowered.com/api/appdetails?appids={game.Id}&filters=basic&l={steamLanguage}";
            using var json = JsonDocument.Parse(await http.GetByteArrayAsync(url, token));
            if (!json.RootElement.TryGetProperty(game.Id, out var item) || !item.TryGetProperty("data", out var data))
                return game;
            if (game.Name.Length == 0 && data.TryGetProperty("name", out var title) && title.GetString() is { Length: > 0 } name)
            {
                game = game with
                {
                    Name = name
                };
                await CacheAsync("." + steamLanguage + ".txt", System.Text.Encoding.UTF8.GetBytes(name));
            }
            if (game.Cover == null && data.TryGetProperty("header_image", out var image)
                && Uri.TryCreate(image.GetString(), UriKind.Absolute, out var uri) && uri.Scheme == "https"
                && uri.Host.EndsWith(".steamstatic.com", StringComparison.OrdinalIgnoreCase))
            {
                var bytes = await http.GetByteArrayAsync(uri, token);
                if (bytes is [0xff, 0xd8, ..])
                    game = game with
                    {
                        Cover = await CacheAsync(".jpg", bytes)
                    };
            }
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { }
        return game;
    }
}
