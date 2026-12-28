using L = Fst.Core.Localization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Fst.Core;

public enum GameState
{
    LuaOnly, Installed, Incomplete, Unknown
}
public sealed record LibraryGame(string Id, string Name, DateTime Added, GameState State, string? Cover = null)
{
    public string Title => string.IsNullOrWhiteSpace(Name) ? "AppID " + Id : Name;
    public string Store => "https://store.steampowered.com/app/" + Id + "/";
    public string Details => Id + " · " + L.T(LibraryView.States[(int)State + 1]);
}

public static class GameLibrary
{
    private static readonly Regex Fields = new(@"""(path|appid|name|StateFlags|installdir)""\s*""((?:\\.|[^""\\])*)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static IEnumerable<KeyValuePair<string, string>> ReadFields(string file)
    {
        foreach (Match match in Fields.Matches(File.ReadAllText(file)))
            yield return new(match.Groups[1].Value, match.Groups[2].Value.Replace("\\\"", "\"").Replace("\\\\", "\\"));
    }

    public static LibraryGame[] Read(string steamRoot, IEnumerable<string> luaDirectories)
    {
        var roots = new HashSet<string>(StringComparer.Ordinal);
        if (Path.IsPathFullyQualified(steamRoot))
            roots.Add(steamRoot);
        foreach (var dir in new[] { "steamapps", "config" })
        {
            if (roots.Count == 0)
                break;
            var file = Path.Combine(steamRoot, dir, "libraryfolders.vdf");
            if (!File.Exists(file))
                continue;
            try
            {
                foreach (var (key, value) in ReadFields(file))
                    if (key.Equals("path", StringComparison.OrdinalIgnoreCase) && Path.IsPathFullyQualified(value))
                        roots.Add(value);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or RegexMatchTimeoutException) { }
        }
        var entries = LuaCatalog.List(luaDirectories.Where(d => !string.IsNullOrWhiteSpace(d)));
        return entries.Where(e => e.AppId.All(char.IsAsciiDigit) && !e.AppId.StartsWith('0'))
            .Select(e => Describe(e, roots)).ToArray();
    }

    private static LibraryGame Describe(LuaEntry entry, IEnumerable<string> roots)
    {
        var name = "";
        var state = GameState.LuaOnly;
        foreach (var root in roots)
        {
            var apps = Path.Combine(root, "steamapps");
            var file = Path.Combine(apps, $"appmanifest_{entry.AppId}.acf");
            if (!File.Exists(file))
                continue;
            try
            {
                var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var pair in ReadFields(file))
                    fields.TryAdd(pair.Key, pair.Value);
                if (fields.GetValueOrDefault("appid") != entry.AppId || !uint.TryParse(fields.GetValueOrDefault("StateFlags"), out var flags))
                {
                    if (state == GameState.LuaOnly)
                        state = GameState.Unknown;
                    continue;
                }
                name = fields.GetValueOrDefault("name", name);
                // Steam's FullyInstalled flag can coexist with a pending update.
                var dir = fields.GetValueOrDefault("installdir", "");
                if ((flags & 4) != 0 && dir is not ("" or "." or "..") && Path.GetFileName(dir) == dir
                    && Directory.Exists(Path.Combine(apps, "common", dir)))
                {
                    state = GameState.Installed;
                    break;
                }
                state = GameState.Incomplete;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or RegexMatchTimeoutException)
            {
                if (state == GameState.LuaOnly)
                    state = GameState.Unknown;
            }
        }
        return new(entry.AppId, name, entry.Paths.Min(File.GetCreationTimeUtc), state);
    }

    public static LibraryGame[] Filter(IEnumerable<LibraryGame> games, string query, GameState? state, bool byName)
    {
        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var filtered = games.Where(g => (state == null || state == g.State) &&
            words.All(w => g.Id.Contains(w) || g.Name.Contains(w, StringComparison.OrdinalIgnoreCase)));
        return (byName ? filtered.OrderBy(g => g.Name.Length == 0).ThenBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase)
            : filtered.OrderByDescending(g => g.Added)).ThenBy(g => g.Id, StringComparer.Ordinal).ToArray();
    }

    public static string Export(IEnumerable<LibraryGame> games) => string.Join("\n", games.Select(g => g.Id).Distinct()) + "\n";

    public static int Import(string text, InstallCart cart, string[] existing)
    {
        var ids = text.Split([' ', '\n', '\r', '\t', ',', ';'], StringSplitOptions.RemoveEmptyEntries).Distinct().ToArray();
        if (ids.Length == 0)
            throw new InvalidDataException(L.T("Invalid AppID."));
        return cart.Import(ids, existing);
    }
}

// Store only organizational preferences. Steam and the Lua catalog remain authoritative.
public sealed class LibraryGroups
{
    private readonly string path;
    private sealed record Data(HashSet<string> Favorites, Dictionary<string, HashSet<string>> Collections);
    private Data data;
    public string? Warning
    {
        get;
    }
    private readonly bool readOnly;

    public LibraryGroups(string directory)
    {
        path = Path.Combine(directory, "library.json");
        data = new([], []);
        if (!File.Exists(path))
            return;
        try
        {
            var saved = JsonSerializer.Deserialize<Data>(File.ReadAllText(path));
            if (saved?.Favorites == null || saved.Collections == null || saved.Collections.Values.Any(v => v == null))
                throw new JsonException();
            data = saved;
        }
        catch (JsonException)
        {
            var backup = Path.Combine(directory, $"library.corrupt-{Guid.NewGuid():N}.json");
            try
            {
                File.Move(path, backup);
                Warning = L.F("Could not read favorites and collections. Original saved to {0}.", backup);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                readOnly = true;
                Warning = L.T("Could not back up library.json. Favorites and collections are read-only.");
            }
        }
    }

    public IEnumerable<string> Names => data.Collections.Keys.Order(StringComparer.CurrentCultureIgnoreCase);
    public bool Contains(string? group, string id) => (group == null ? data.Favorites : data.Collections[group]).Contains(id);

    public void Create(string name, IEnumerable<string> ids)
    {
        name = name.Trim();
        if (name.Length is 0 or > 40 || name.Any(char.IsControl) || Names.Contains(name, StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException(L.T("Enter a unique collection name (1–40 characters)."));
        var groups = new Dictionary<string, HashSet<string>>(data.Collections) { [name] = new(ids) };
        Save(data with
        {
            Collections = groups
        });
    }

    public void Delete(string group)
    {
        var groups = new Dictionary<string, HashSet<string>>(data.Collections);
        groups.Remove(group);
        Save(data with
        {
            Collections = groups
        });
    }

    public void Set(string? group, IEnumerable<string> ids, bool include)
    {
        var members = new HashSet<string>(group == null ? data.Favorites : data.Collections[group]);
        if (include)
            members.UnionWith(ids);
        else
            members.ExceptWith(ids);
        Save(group == null ? data with
        {
            Favorites = members
        } :
            data with
            {
                Collections = new(data.Collections)
                {
                    [group] = members
                }
            });
    }

    private void Save(Data next)
    {
        if (readOnly)
            throw new InvalidOperationException(Warning);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(next));
            File.Move(tmp, path, true);
            data = next;
        }
        finally { File.Delete(tmp); }
    }
}
