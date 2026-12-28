using System.Text.Json;
using L = Fst.Core.Localization;

namespace Fst.Core;

public sealed record CartEntry(string AppId, string Name, bool Failed = false)
{
    public string Label() => (Failed ? L.T("Failed") + " · " : "") + "AppID " + AppId + (Name.Length == 0 ? "" : "   " + Name);
}

// One instance per FST process. Store tabs, desktop controls and batch completion
// may modify the queue concurrently. Publish changes only after atomic replacement.
public sealed class InstallCart
{
    private readonly object sync = new();
    private readonly string path;
    private CartEntry[] entries = [];
    public string? LoadError
    {
        get;
    }

    public InstallCart(string directory)
    {
        path = Path.Combine(directory, "cart.json");
        try
        {
            var saved = JsonSerializer.Deserialize<CartEntry[]>(File.ReadAllText(path)) ?? throw new InvalidDataException();
            if (saved.Length > BatchInstaller.MaxApps || saved.Any(e => e?.AppId == null || e.Name == null)
                || saved.DistinctBy(e => e.AppId).Count() != saved.Length)
                throw new InvalidDataException();
            entries = saved.Select(e => Entry(e.AppId, e.Name) with { Failed = e.Failed }).ToArray();
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            LoadError = L.T("Could not read cart.json. Check the file and restart FST.");
        }
    }

    private static CartEntry Entry(string id, string name)
    {
        ManifestInstaller.ValidateAppId(id);
        if (id.Any(c => !char.IsAsciiDigit(c)))
            throw new InvalidDataException(L.T("Invalid AppID."));
        var title = string.Concat(name.EnumerateRunes().Where(r => !System.Text.Rune.IsControl(r)).Take(120)).Trim();
        return new(id, title);
    }

    public CartEntry[] Snapshot()
    {
        lock (sync)
            return entries.ToArray();
    }

    public int Count
    {
        get
        {
            lock (sync)
                return entries.Length;
        }
    }

    public string[] Ids
    {
        get
        {
            lock (sync)
                return entries.Select(e => e.AppId).ToArray();
        }
    }

    public string[] Add(JsonElement apps, string[] installed)
    {
        if (apps.GetArrayLength() is < 1 or > BatchInstaller.MaxApps)
            throw new InvalidDataException(L.F("The cart holds up to {0} apps.", BatchInstaller.MaxApps));
        var incoming = apps.EnumerateArray().Select(app => Entry(app.GetProperty("appid").GetString() ?? "",
            app.TryGetProperty("name", out var name) ? name.GetString() ?? "" : "")).ToArray();
        lock (sync)
        {
            Merge(incoming, installed);
            return Ids;
        }
    }

    internal int Import(string[] ids, string[] installed)
    {
        foreach (var id in ids)
            ManifestInstaller.ValidateAppId(id);
        lock (sync)
        {
            var missing = ids.Except(installed).Except(Ids).Select(id => Entry(id, "")).ToArray();
            if (missing.Length > 0)
                Merge(missing, installed);
            return missing.Length;
        }
    }

    private void Merge(CartEntry[] incoming, string[] installed)
    {
        var existing = installed.ToHashSet(StringComparer.Ordinal);
        var next = entries.Concat(incoming).DistinctBy(e => e.AppId).Where(e => !existing.Contains(e.AppId)).ToArray();
        if (next.Length > BatchInstaller.MaxApps)
            throw new InvalidDataException(L.F("The cart holds up to {0} apps.", BatchInstaller.MaxApps));
        Save(next);
    }

    public void Remove(string[] ids)
    {
        var removed = ids.ToHashSet(StringComparer.Ordinal);
        lock (sync)
            Save(entries.Where(e => !removed.Contains(e.AppId)).ToArray());
    }

    public string[] Prepare(string[] selected, string[] installed)
    {
        lock (sync)
        {
            Remove(installed);
            var ids = entries.Where(e => selected.Contains(e.AppId)).Select(e => e.AppId).ToArray();
            if (ids.Length == 0)
                throw new InvalidOperationException(L.T("No selected games left to install."));
            return ids;
        }
    }

    // A cart write failure must never turn a successful installation into a failure.
    public string? Apply(BatchItem[] items, bool fromCart)
    {
        lock (sync)
        {
            if (entries.Length == 0)
                return null;
            var results = items.ToDictionary(i => i.AppId);
            var next = entries.Where(e => results.GetValueOrDefault(e.AppId)?.Installed != true)
                .Select(e => fromCart && results.TryGetValue(e.AppId, out var item) && !item.Skipped
                    ? e with
                    {
                        Failed = true
                    } : e).ToArray();
            try
            {
                Save(next);
            }
            catch (IOException e) { return e.Message; }
            return null;
        }
    }

    private void Save(CartEntry[] next)
    {
        if (LoadError != null)
            throw new InvalidOperationException(LoadError);
        if (entries.SequenceEqual(next))
            return;
        var temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(temp, JsonSerializer.Serialize(next));
            File.Move(temp, path, true);
            entries = next;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            try
            {
                File.Delete(temp);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            throw new IOException(L.T("Could not save the cart. Check file permissions."), e);
        }
    }
}

// Selection belongs to the open window. Never silently include a new arrival
// from another tab in an existing selection.
public sealed class CartSelection(InstallCart cart)
{
    private readonly HashSet<string> selected = new(cart.Ids);
    public CartEntry[] Entries { get; private set; } = [];
    public int SelectedCount => selected.Count;
    public string[] Selected => Entries.Where(e => selected.Contains(e.AppId)).Select(e => e.AppId).ToArray();
    public bool IsSelected(string id) => selected.Contains(id);
    public void Set(string id, bool value)
    {
        if (value)
            selected.Add(id);
        else
            selected.Remove(id);
    }

    public void Select(bool failedOnly)
    {
        selected.Clear();
        foreach (var entry in Entries)
            if (!failedOnly || entry.Failed)
                selected.Add(entry.AppId);
    }

    public bool Refresh()
    {
        var next = cart.Snapshot();
        if (next.SequenceEqual(Entries))
            return false;
        Entries = next;
        selected.IntersectWith(next.Select(e => e.AppId));
        return true;
    }
}
