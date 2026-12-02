using System.Text.Json;
using Fst.Core;

namespace Fst.App;

public sealed class RyuuSession
{
    private readonly SemaphoreSlim gate = new(1, 1);
    // Written by LoadSavedAsync on a background thread and read by the UI through Connected.
    private volatile string key;
    private string? rejectedKey;
    public bool Connected => !string.IsNullOrWhiteSpace(key) && key != rejectedKey;
    public string Username { get; private set; } = "";
    private string status = "Ryuu disconnected";
    public string Status
    {
        get => L.T(status); private set => status = value;
    }
    public RyuuSession(bool loadSaved = true) => key = loadSaved ? SecretStore.Read() : "";
    /// <summary>Loads the saved key off the UI thread for sessions created with loadSaved: false; a key set meanwhile wins.</summary>
    public async Task LoadSavedAsync(CancellationToken ct = default)
    {
        await gate.WaitAsync(ct);
        try
        {
            if (!string.IsNullOrWhiteSpace(key))
                return;
            key = await SecretStore.ReadAsync(ct);
            rejectedKey = null;
        }
        finally { gate.Release(); }
    }
    public string RequireKey() => Connected ? key : throw new RyuuAuthException();
    public void Reject(string usedKey)
    {
        // A failed old download must not invalidate a newer login.
        if (key != usedKey)
            return;
        rejectedKey = usedKey;
        Status = "Ryuu: reconnect required";
    }
    public async Task ConnectAsync(string code, CancellationToken ct = default)
    {
        await gate.WaitAsync(ct);
        try
        {
            using var client = new RyuuClient();
            var login = await client.LoginAsync(code, ct);
            SecretStore.Write(login.AuthKey);
            key = login.AuthKey;
            rejectedKey = null;
            Username = login.Identity.Username;
            Status = "Ryuu: " + Username + (login.Identity.Premium ? " · Premium" : "");
            JobService.Log("Ryuu connected successfully.");
        }
        finally { gate.Release(); }
    }
    public async Task<bool> TryImportAsync(string path, CancellationToken ct = default)
    {
        if (Connected || !File.Exists(path))
            return Connected;
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(path, ct));
        if (!json.RootElement.TryGetProperty("auth_key", out var token) || string.IsNullOrWhiteSpace(token.GetString()))
            return false;
        await ConnectAsync(token.GetString()!, ct);
        return true;
    }
    public async Task<bool> DiscoverAsync(bool searchLocal = true, CancellationToken ct = default)
    {
        if (Connected)
        {
            await VerifyAsync(ct);
            if (Connected)
                return true;
        }
        if (searchLocal)
        {
            var paths = new[] { Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "RyuuManifestTool", "config.json")), Path.Combine(AppContext.BaseDirectory, "RyuuManifestTool", "config.json") };
            foreach (var path in paths)
            {
                try
                {
                    if (await TryImportAsync(path, ct))
                        return true;
                }
                catch (Exception e) when (e is RyuuAuthException or JsonException or IOException) { }
            }
        }
        using var client = new RyuuClient();
        var foundKey = await client.FindSessionKeyAsync(ct);
        if (foundKey == null)
            return false;
        await ConnectAsync(foundKey, ct);
        return true;
    }
    public async Task VerifyAsync(CancellationToken ct = default)
    {
        await gate.WaitAsync(ct);
        try
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                Status = "Ryuu disconnected";
                return;
            }
            var used = key;
            using var client = new RyuuClient();
            try
            {
                var identity = await client.VerifyAsync(used, ct);
                rejectedKey = null;
                Username = identity.Username;
                Status = "Ryuu: " + Username + (identity.Premium ? " · Premium" : "");
            }
            catch (RyuuAuthException) { Reject(used); }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or RyuuLimitException or InvalidDataException)
            {
                // Temporary failures keep credentials; only an authentication refusal rejects them.
                Status = Connected ? "Ryuu: connection saved, server temporarily unavailable" : "Ryuu: reconnect required";
            }
        }
        finally { gate.Release(); }
    }
    public async Task MaintainAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await VerifyAsync(ct);
            await Task.Delay(TimeSpan.FromMinutes(20), ct);
        }
    }
    public async Task DisconnectAsync()
    {
        await gate.WaitAsync();
        try
        {
            SecretStore.Delete();
            key = "";
            rejectedKey = null;
            Username = "";
            Status = "Ryuu disconnected";
        }
        finally { gate.Release(); }
    }
    public static string SafeError(Exception e) => L.T(e switch
    {
        CredentialStorageException => e.Message,
        RyuuAuthException => "Ryuu rejected the connection. Sign in again.",
        RyuuLimitException => e.Message,
        HttpRequestException { StatusCode: { } code } => L.F("Ryuu: HTTP {0}. Try again later.", (int)code),
        HttpRequestException { InnerException: System.Net.Sockets.SocketException socket } => L.F("Could not reach Ryuu: {0}. Check your connection.", socket.SocketErrorCode),
        HttpRequestException => "Could not reach Ryuu. Check your connection and try again.",
        OperationCanceledException => "Ryuu timed out. Try again.",
        _ => "Could not connect to Ryuu. Try signing in again."
    });
}
