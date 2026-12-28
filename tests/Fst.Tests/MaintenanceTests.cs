using Fst.Core;
using System.Security.Cryptography;
using System.Text.Json;

internal static class MaintenanceTests
{
    internal static async Task Run(string root, Action<bool, string> check)
    {
        var backups = Path.Combine(root, "history");
        var dir = Directory.CreateDirectory(Path.Combine(root, "history-lua")).FullName;
        var a = Path.Combine(dir, "10.lua");
        var b = Path.Combine(dir, "20.lua");
        File.WriteAllText(a, "old");
        LuaCatalog.Remove("10", [dir], backups);
        var catalog = new BackupCatalog(backups, [dir], [], [], () => { });
        var removal = catalog.List().Single();
        var trailing = new BackupCatalog(backups, [dir + Path.DirectorySeparatorChar], [], [], () => { });
        check(trailing.List().Single().DirectoryPath == removal.DirectoryPath, "trailing separator in configured Lua folder preserves backup eligibility");
        check(!File.Exists(a) && removal.Preview.Contains(a), "preview a real Lua deletion backup");
        var saved = catalog.Restore(removal);
        check(File.ReadAllText(a) == "old", "restore removed files");
        File.SetLastWriteTimeUtc(Path.Combine(removal.DirectoryPath, "restore.json"), DateTime.UtcNow.AddHours(1));
        var (points, selectedIndex, _) = catalog.ListForDisplay(saved);
        check(points[0].DirectoryPath == removal.DirectoryPath && selectedIndex > 0 && points[selectedIndex].DirectoryPath == saved,
            "select the exact undo point even when the original backup is dated in the future");
        catalog.Restore(points[selectedIndex]);
        check(!File.Exists(a), "undo a restoration including files previously absent");
        File.Delete(Path.Combine(saved, "restore.json"));
        var missing = catalog.ListForDisplay(saved);
        check(missing.SelectedIndex == -1 && missing.Status.Contains(saved), "missing undo point never selects another backup");

        var folder = Directory.CreateDirectory(Path.Combine(backups, "multi")).FullName;
        var copy = Path.Combine(folder, "0.bak");
        var plan = Path.Combine(folder, "restore.json");
        File.WriteAllText(copy, "previous");
        File.WriteAllText(a, "current");
        File.WriteAllText(b, "new");
        void Plan(string first, string source) => File.WriteAllText(plan, JsonSerializer.Serialize(new object[]
        {
            new { target = first, backup = source }, new { target = b, backup = (string?)null }
        }));
        Plan(a, copy);
        var point = catalog.List().Single(p => p.DirectoryPath == folder);
        var calls = 0;
        var interrupted = new BackupCatalog(backups, [dir], [], [], () =>
        {
            if (++calls == 3)
                throw new IOException("Steam started");
        });
        try
        {
            interrupted.Restore(point);
            throw new Exception("ignored running Steam");
        }
        catch (IOException e) when (e.Message == "Steam started") { }
        check(File.ReadAllText(a) == "current" && File.ReadAllText(b) == "new", "mid-restore failure rolls changes back");
        Plan(Path.Combine(root, "outside.lua"), copy);
        check(!catalog.List().Any(p => p.DirectoryPath == folder), "backup cannot target an unrelated folder");
        Plan(a, b);
        check(!catalog.List().Any(p => p.DirectoryPath == folder), "backup cannot read another directory");
        Plan(a, copy);
        File.WriteAllText(plan, JsonSerializer.Serialize(new[] { new { target = a } }));
        check(!catalog.List().Any(p => p.DirectoryPath == folder), "missing backup property cannot become a deletion");
        Plan(b, copy);
        try
        {
            catalog.Restore(point);
            throw new Exception("changed plan accepted");
        }
        catch (InvalidDataException) { }
        check(File.ReadAllText(a) == "current" && File.ReadAllText(b) == "new", "recheck backup plan after preview");

        var data = "fixture"u8.ToArray();
        var digest = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(data));
        var feed = JsonSerializer.Serialize(new[] { new { tag_name = "v0.1.10", draft = false, prerelease = true,
            published_at = DateTimeOffset.UtcNow, assets = new[] { new { name = "FST-Setup.exe", digest, size = data.Length } } } });
        using var http = new HttpClient(new FakeHandler(request =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (url == AppNews.ReleasesUrl)
                return new()
                {
                    Content = new StringContent(feed)
                };
            if (url != $"https://github.com/{AppNews.Repository}/releases/download/v0.1.10/FST-Setup.exe")
                throw new Exception("unexpected download");
            return new()
            {
                RequestMessage = request,
                Content = new ByteArrayContent(data)
            };
        }));
        check(await FstUpdate.CheckAsync(new(0, 1, 10, 0), default, http) == null, "never install equal or older FST versions");
        var update = await FstUpdate.CheckAsync(new(0, 1, 9, 0), default, http) ?? throw new Exception("update missing");
        var staging = Path.Combine(root, "updates");
        var path = await update.DownloadAsync(staging, default, http);
        check(File.ReadAllBytes(path).SequenceEqual(data), "verified FST download uses the expected release and installer");
        var keep = Path.Combine(staging, "FST-Setup-manual.exe");
        File.WriteAllText(keep, "manual");
        FstUpdate.CleanupInstallers(staging);
        check(!File.Exists(path) && File.Exists(keep), "startup removes only generated installers");
        File.Delete(keep);
        foreach (var bad in new[] { update with { Size = 2 }, update with { Digest = "sha256:" + new string('0', 64) }, update with { Tag = "../bad" } })
        {
            try
            {
                await bad.DownloadAsync(staging, default, http);
                throw new Exception("invalid update accepted");
            }
            catch (InvalidDataException) { }
        }
        check(!Directory.EnumerateFiles(staging).Any(), "bad metadata, size or digest leave no installer");
        var destination = Path.Combine(staging, "FST.exe");
        var pending = Path.Combine(staging, "pending.tmp");
        File.WriteAllText(destination, "old");
        File.WriteAllText(pending, "new");
        try
        {
            FstUpdate.ReplaceAndStart(pending, destination, () => throw new IOException("launch failed"));
            throw new Exception("startup failure ignored");
        }
        catch (IOException e) when (e.Message == "launch failed") { }
        check(File.ReadAllText(destination) == "old", "restore previous executable on immediate launch failure");
        File.WriteAllText(pending, "new");
        FstUpdate.ReplaceAndStart(pending, destination, () => check(File.ReadAllText(destination) == "new", "launch the replaced executable"));
        check(File.ReadAllText(Path.ChangeExtension(destination, ".previous")) == "old", "retain the previous executable");
    }
}
