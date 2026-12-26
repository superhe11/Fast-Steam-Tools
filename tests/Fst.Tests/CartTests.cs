using Fst.Core;
using System.Text.Json;

internal static class CartTests
{
    internal static async Task Run(string root, Action<bool, string> check)
    {
        static JsonElement Apps(params string[] ids) => JsonSerializer.SerializeToElement(ids.Select(appid => new { appid, name = "Test\n" + appid }));
        var directory = Path.Combine(root, "cart");
        var cart = new InstallCart(directory);
        cart.Add(Apps("440", "10", "20", "10", "30"), ["440"]);
        cart = new InstallCart(directory);
        check(cart.Ids.SequenceEqual(["10", "20", "30"]) && cart.Snapshot()[0].Name == "Test10", "cart persists unique uninstalled games and single-line names");
        foreach (var invalid in new[] { Apps("60", "../"), Apps(Enumerable.Range(1, 200).Select(i => (i + 100).ToString()).ToArray()) })
        {
            try
            {
                cart.Add(invalid, []);
                throw new Exception("Invalid cart accepted");
            }
            catch (InvalidDataException) { }
        }
        check(cart.Ids.SequenceEqual(["10", "20", "30"]), "invalid and over-capacity additions do not partially change the cart");
        var view = new CartSelection(cart);
        view.Refresh();
        view.Set("20", false);
        cart.Add(Apps("40", "50"), []);
        view.Refresh();
        check(view.Selected.SequenceEqual(["10", "30"]), "open cart preserves choices and does not auto-select new arrivals");
        view.Set("40", true);
        view.Set("50", true);
        var ids = cart.Prepare(view.Selected, ["50"]);
        check(ids.SequenceEqual(["10", "30", "40"]), "checkout rechecks installed games and respects selection");
        using var cancel = new CancellationTokenSource();
        var starts = 0;
        var stops = 0;
        var result = await BatchInstaller.RunAsync(ids,
            (id, _) => id == "30" ? throw new IOException("missing") : Task.FromResult(id),
            () => { stops++; return Task.CompletedTask; }, (_, _) => cancel.Cancel(), () => starts++, true, (_, _) => { }, e => e.Message, cancel.Token);
        cart.Apply(result.Items, true);
        cart = new InstallCart(directory);
        check(starts == 1 && stops == 1 && result.Cancelled && cart.Ids.SequenceEqual(["20", "30", "40"])
            && cart.Snapshot().Where(e => e.Failed).Select(e => e.AppId).SequenceEqual(["30"]),
            "one Steam cycle, successful games removed, failures distinguished from skipped and unselected games on reload");
        var retry = new CartSelection(cart);
        retry.Refresh();
        retry.Select(failedOnly: true);
        check(cart.Prepare(retry.Selected, []).SequenceEqual(["30"]), "retry targets only failures, leaving skipped and unselected games alone");
        var skipped = await BatchInstaller.RunAsync(retry.Selected,
            (_, _) => throw new Exception("cancelled retry started"), () => Task.CompletedTask,
            (_, _) => { }, () => { }, true, (_, _) => { }, e => e.Message, cancel.Token);
        cart.Apply(skipped.Items, true);
        cart = new InstallCart(directory);
        retry = new CartSelection(cart);
        retry.Refresh();
        retry.Select(failedOnly: true);
        check(skipped.Cancelled && skipped.Items.Single().Skipped && retry.Selected.SequenceEqual(["30"]),
            "cancelling a retry preserves the previous failure after reload");
        cart.Apply([new("30", true)], false);
        cart.Remove(["20"]);
        check(new InstallCart(directory).Ids.SequenceEqual(["40"]), "direct install and manual removal also update saved cart");
        var file = Path.Combine(directory, "cart.json");
        File.Delete(file);
        Directory.CreateDirectory(file);
        check(cart.Apply([new("40", true)], true) != null && cart.Ids.SequenceEqual(["40"]), "cart save failure reports warning without publishing an unsaved change");
        Directory.Delete(file);
        File.WriteAllText(file, "[null]");
        var broken = new InstallCart(directory);
        check(broken.LoadError != null && broken.Ids.Length == 0 && File.ReadAllText(file) == "[null]", "damaged cart cannot break store status or be silently overwritten");
    }
}
