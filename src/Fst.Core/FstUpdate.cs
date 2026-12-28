using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using L = Fst.Core.Localization;

namespace Fst.Core;

public sealed record FstUpdate(string Tag, string Digest, long Size)
{
    public static void ReplaceAndStart(string pending, string destination, Action start)
    {
        var previous = Path.ChangeExtension(destination, ".previous");
        File.Replace(pending, destination, previous);
        try
        {
            start();
        }
        catch
        {
            File.Replace(previous, destination, null);
            throw;
        }
    }

    public static void CleanupInstallers(string folder)
    {
        try
        {
            var directory = new DirectoryInfo(folder);
            if (!directory.Exists || directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                return;
            foreach (var file in directory.EnumerateFiles("FST-Setup-*.exe"))
            {
                if (!Regex.IsMatch(file.Name, @"\AFST-Setup-[0-9a-f]{32}\.exe\z"))
                    continue;
                try
                {
                    if (!file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        file.Delete();
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private const long MaxBytes = 256L * 1024 * 1024;
    private static InvalidDataException Invalid() => new(L.T("Could not verify the FST update."));
    private static readonly HttpClient Client = new() { MaxResponseContentBufferSize = 8 * 1024 * 1024 };

    public static async Task<FstUpdate?> CheckAsync(Version current, CancellationToken ct, HttpClient? http = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, AppNews.ReleasesUrl);
        request.Headers.UserAgent.ParseAdd("FastSteamTools/Windows");
        using var response = await (http ?? Client).SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync(ct);
        var release = AppNews.ParseReleases(json) ?? throw Invalid();
        if (AppNews.ReleaseVersion(release.Tag) <= current)
            return null;
        using var document = JsonDocument.Parse(json);
        var item = document.RootElement.EnumerateArray().Single(r => r.GetProperty("tag_name").GetString() == release.Tag);
        var asset = item.GetProperty("assets").EnumerateArray().SingleOrDefault(a => a.GetProperty("name").GetString() == "FST-Setup.exe");
        if (asset.ValueKind != JsonValueKind.Object)
            throw Invalid();
        var update = new FstUpdate(release.Tag, asset.GetProperty("digest").GetString() ?? "", asset.GetProperty("size").GetInt64());
        update.VerifyMetadata();
        return update;
    }

    private void VerifyMetadata()
    {
        if (AppNews.ReleaseVersion(Tag) == null || !Regex.IsMatch(Digest, @"\Asha256:[0-9a-f]{64}\z") || Size is <= 0 or > MaxBytes)
            throw Invalid();
    }

    public async Task<string> DownloadAsync(string folder, CancellationToken ct, HttpClient? http = null)
    {
        VerifyMetadata();
        var url = $"https://github.com/{AppNews.Repository}/releases/download/{Tag}/FST-Setup.exe";
        using var response = await (http ?? Client).GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        if (response.RequestMessage?.RequestUri?.Scheme != Uri.UriSchemeHttps)
            throw Invalid();
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, $"FST-Setup-{Guid.NewGuid():N}.exe");
        using var input = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[81920];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        try
        {
            await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
            int length;
            while ((length = await input.ReadAsync(buffer, ct)) != 0)
            {
                if (output.Position + length > Size)
                    throw Invalid();
                hash.AppendData(buffer, 0, length);
                await output.WriteAsync(buffer.AsMemory(0, length), ct);
            }
            if (output.Position != Size || "sha256:" + Convert.ToHexStringLower(hash.GetHashAndReset()) != Digest)
                throw Invalid();
            return path;
        }
        catch { File.Delete(path); throw; }
    }
}
