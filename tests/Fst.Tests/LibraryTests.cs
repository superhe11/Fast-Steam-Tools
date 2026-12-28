using Fst.Core;

internal static class LibraryTests
{
    internal static async Task Run(string root, Action<bool, string> check)
    {
        var home = Directory.CreateDirectory(Path.Combine(root, "library")).FullName;
        var lua = Directory.CreateDirectory(Path.Combine(home, "lua")).FullName;
        var other = Path.Combine(home, "second drive");
        var apps = Directory.CreateDirectory(Path.Combine(home, "steamapps")).FullName;
        var second = Directory.CreateDirectory(Path.Combine(other, "steamapps")).FullName;
        File.WriteAllText(Path.Combine(apps, "libraryfolders.vdf"), $"\"libraryfolders\"\n{{\n\"0\"\n{{\n\"path\" \"{other.Replace("\\", "\\\\")}\"\n}}\n}}");
        foreach (var id in new[] { "440", "400", "10", "20", "30", "40", "50", "060", "abc" })
            File.WriteAllText(Path.Combine(lua, id + ".lua"), "");
        File.WriteAllText(Path.Combine(home, "440.lua"), "");
        void Manifest(string folder, string id, string name, int flags) =>
            File.WriteAllText(Path.Combine(folder, $"appmanifest_{id}.acf"), $"\"AppState\"\n{{\n\"appid\" \"{id}\"\n\"name\" \"{name}\"\n\"StateFlags\" \"{flags}\"\n\"installdir\" \"{id}\"\n}}");
        Manifest(apps, "440", "Stale", 2);
        Manifest(second, "440", "Team Fortress 2", 6);
        Directory.CreateDirectory(Path.Combine(second, "common", "440"));
        Manifest(apps, "400", "Portal", 4);
        Manifest(apps, "10", "Alpha", 2);
        Directory.CreateDirectory(Path.Combine(apps, "common", "10"));
        File.WriteAllText(Path.Combine(apps, "appmanifest_20.acf"), "broken");
        var header = Path.Combine(Directory.CreateDirectory(Path.Combine(home, "appcache", "librarycache", "440", "hash")).FullName, "library_header.jpg");
        File.WriteAllText(header, "stub");
        var view = new LibraryView(home);
        view.Reload(home, [lua, home]);
        var games = view.Games.ToDictionary(g => g.Id);
        check(games.Count == 7 && games["440"].State == GameState.Installed && games["440"].Cover == header && games["440"].Name == "Team Fortress 2",
            "library deduplicates Lua and resolves a fully installed copy on another drive and cached artwork");
        check(games["400"].State == GameState.Incomplete && games["10"].State == GameState.Incomplete &&
            games["20"].State == GameState.Unknown && games["30"].State == GameState.LuaOnly,
            "library distinguishes missing content, partial download, unreadable state and Lua only");
        check(GameLibrary.Filter([games["10"] with { Added = DateTime.MinValue }, games["400"] with { Added = DateTime.MaxValue }], "", null, false).First().Id == "400",
            "library sorts newest first");
        view.Sort = 1;
        view.Filter("");
        check(view.Visible.First().Id == "10" && view.Cards.Count() == 6 && view.Pages == 2, "library sorts titles and paginates");
        view.Page = 1;
        view.ToggleAll();
        check(view.Selected.Count == 7 && view.Cards.Count() == 1, "library select all includes subsequent pages");
        view.State = 2;
        view.Filter("44 FoRT");
        check(view.Selected.SetEquals(["440"]) && view.Page == 0 && view.Export() == "440\n", "state and combined search exclude hidden selections from export and removal");
        view.ToggleFavorite("440");
        view.Groups.Create("Team", view.Selected);
        view.Groups.Set("Team", ["400"], true);
        try
        {
            view.Groups.Create(" team ", []);
            throw new Exception("Duplicate collection accepted");
        }
        catch (InvalidDataException) { }
        view = new LibraryView(home) { Section = 1 };
        view.Reload(home, [lua]);
        view.Filter("");
        check(view.Visible.Single().Id == "440", "library favorites survive reopening");
        view.Section = 2;
        view.Filter("");
        check(view.Visible.Select(g => g.Id).ToHashSet().SetEquals(["400", "440"]), "library collections persist membership");
        view.Selected.Add("400");
        check(view.Export() == "400\n", "library exports selection before whole filtered list");
        view.MembershipActions().Last().Apply();
        view.Filter("");
        check(view.Visible.Single().Id == "440" && view.Selected.Count == 0, "removing collection membership clears hidden selection");
        view.Groups.Delete("Team");
        check(!new LibraryGroups(home).Names.Any() && File.Exists(Path.Combine(lua, "440.lua")), "deleting a collection keeps game files");
        var cart = new InstallCart(home);
        var path = Path.Combine(home, "appids.txt");
        File.WriteAllText(path, "440\r\n100,100;200");
        check(view.Import(path, cart) == 2 && view.Import(path, cart) == 0 && new InstallCart(home).Ids.SequenceEqual(["100", "200"]),
            "import queues only absent AppIDs once without installing");
        foreach (var text in new[] { "300 0", "300 ../400", "300 4294967296", string.Join(' ', Enumerable.Range(500, 200)) })
        {
            try
            {
                GameLibrary.Import(text, cart, []);
                throw new Exception("Bad import accepted");
            }
            catch (InvalidDataException) { }
        }
        check(cart.Ids.SequenceEqual(["100", "200"]), "invalid and oversized imports leave cart untouched");

        var local = Directory.CreateDirectory(Path.Combine(home, "metadata")).FullName;
        File.WriteAllText(Path.Combine(local, "123.lua"), "");
        File.WriteAllText(Path.Combine(local, "124.lua"), "");
        view = new LibraryView(home);
        view.Reload(home, [local]);
        view.Filter("");
        await view.LoadDetailsAsync(() => view.Filter("test"), CancellationToken.None, new Store());
        check(view.Visible.Single().Id == "123" && view.Visible.Single().Cover != null, "store response updates search and supplies artwork despite another request failing");
        var offline = new LibraryView(home);
        offline.Reload(home, [local]);
        check(offline.Games[0].Name == "Test" && File.Exists(offline.Games[0].Cover) && offline.Games[1].Title == "AppID 124",
            "cached names and covers work offline and failed metadata keeps AppID visible");
        offline.Selected.Add("123");
        offline.CreateCollection("Z");
        offline.CreateCollection("A");
        offline.Filter("");
        check(offline.Collection == "A" && offline.Visible.Single().Id == "123", "new collection opens at the correct sorted index");
    }

    private sealed class Store : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.Host == "cdn.steamstatic.com")
                return Task.FromResult(new HttpResponseMessage { Content = new ByteArrayContent([0xff, 0xd8, 0xff, 0xd9]) });
            if (!request.RequestUri.Query.Contains("appids=123"))
                throw new HttpRequestException("offline");
            return Task.FromResult(new HttpResponseMessage
            {
                Content = new StringContent("""{"123":{"data":{"name":"Test","header_image":"https://cdn.steamstatic.com/header.jpg"}}}""")
            });
        }
    }
}
