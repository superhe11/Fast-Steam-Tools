using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Fst.App;

// Only manage recognized desktop installations. Never invoke remote installers,
// follow custom paths, or replace a distribution's files.
public static class ComponentUpdates
{
    private const string Sls = "AceSLS/SLSsteam";
    private const string Luma = "jayool/lumalinux";
    private const string Archive = "SLSsteam-x86_64-Any-release.7z";
    private const string ToolHash = "e27b5cd48eadeb327707f322582de5310b59a87c40cae06d73c765e8be2bc019";
    private const string VdfHash = "074cd5b332c6178f0af6a72e0ab17a38e52a29da1070ef2095cdfdaf37c7d3e1";
    private static readonly HttpClient Client = new() { MaxResponseContentBufferSize = 32 * 1024 * 1024 };
    private sealed record Installed(string SlsTag, string SlsHash, string LumaTag, string X64Hash, string X86Hash);
    private sealed record Release(string Tag, Dictionary<string, string> Digests);
    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static string FileHash(string path)
    {
        SlsBackend.RejectLinks(path);
        using var file = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(file));
    }
    private static Exception Unmanaged() => new InvalidOperationException(L.T("Automatic updates require an unmodified user installation. Manage system packages and custom files separately."));

    public static bool SupportedPaths(Settings settings)
    {
        var root = Settings.Xdg("XDG_DATA_HOME", ".local/share");
        return RuntimeInformation.ProcessArchitecture == Architecture.X64
            && settings.SlsLibrary == Path.Combine(root, "SLSsteam", "x86_64", "SLSsteam.so")
            && settings.LumaLibrary == Path.Combine(root, "lumalinux", "liblumalinux-x86_64.so")
            && (string.IsNullOrWhiteSpace(settings.LumaTool) || settings.LumaTool == Path.Combine(root, "lumalinux", "tools", "steamidra_lite.py"));
    }

    private static Installed Identify(string receipt, string sls, string x64, string x86)
    {
        SlsBackend.RejectLinks(receipt);
        var previous = File.Exists(receipt) ? JsonSerializer.Deserialize<Installed>(File.ReadAllText(receipt)) : null;
        // SHA-256 of upstream release payloads (including the extracted SLSsteam.so).
        var slsVersion = sls switch
        {
            "d90a22956e187bf33360a5f3a858a314d2a40b18ebbd7efd368e4f1f027b837e" => "20261112130346",
            "db67b021d8a5aa3a42a1359d1506e624955c3f3a04b38f693387ada24a75c895" => "20261220135540",
            _ when previous?.SlsHash == sls => previous.SlsTag,
            _ => throw Unmanaged()
        };
        var lumaVersion = (x64, x86) switch
        {
            ("ab484e6e7c38366e65b2f84740ef0cf77f455afb24e54fe667dc6bbfaa75c24e", "5db067375be8650b2533bf5c5c4a3abac299fb1edd377c98fcb7e0d0dc868dce") => "v0.22.8",
            ("debaae555e7d0fa72646d1b744ce82189fed4b21f6232dade7e134a1d80ce28f", "6d6dccb78b457a324c0d6402d9559e8017b917189e5d31e500a38849c6d5d96f") => "v0.22.10",
            _ when previous?.X64Hash == x64 && previous.X86Hash == x86 => previous.LumaTag,
            _ => throw Unmanaged()
        };
        return new(slsVersion, sls, lumaVersion, x64, x86);
    }

    private static async Task<byte[]> Fetch(string url, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("FastSteamTools/Linux");
        using var response = await Client.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    private static async Task<Release> Latest(string repo, CancellationToken ct)
    {
        using var json = JsonDocument.Parse(await Fetch($"https://api.github.com/repos/{repo}/releases/latest", ct));
        var release = json.RootElement;
        var tag = release.GetProperty("tag_name").GetString() ?? "";
        if (release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean()
            || !Regex.IsMatch(tag, repo == Sls ? @"^[0-9]{14}\z" : @"^v[0-9]+\.[0-9]+\.[0-9]+\z"))
            throw new InvalidDataException();
        return new(tag, release.GetProperty("assets").EnumerateArray().ToDictionary(
            a => a.GetProperty("name").GetString()!, a => a.GetProperty("digest").GetString() ?? ""));
    }

    internal static void Verify(byte[] data, string digest)
    {
        if (digest != "sha256:" + Hash(data))
            throw new InvalidDataException(L.T("Component checksum mismatch. No files were replaced."));
    }

    private static async Task<byte[]> Asset(string repo, Release release, string name, CancellationToken ct)
    {
        var digest = release.Digests[name];
        var bytes = await Fetch($"https://github.com/{repo}/releases/download/{release.Tag}/{name}", ct);
        Verify(bytes, digest);
        return bytes;
    }

    private static async Task<byte[]> ReadSls(byte[] archive, CancellationToken ct)
    {
        if (!File.Exists("/usr/bin/bsdtar"))
            throw new InvalidOperationException(L.T("Install bsdtar to update SLSsteam."));
        var dir = Directory.CreateTempSubdirectory("fst-component-");
        try
        {
            var path = Path.Combine(dir.FullName, "release.7z");
            await File.WriteAllBytesAsync(path, archive, ct);
            var result = await ProcessRunner.CaptureAsync("/usr/bin/bsdtar",
                ["-xf", path, "-C", dir.FullName, "bin/SLSsteam.so"], cancellationToken: ct);
            var library = Path.Combine(dir.FullName, "bin/SLSsteam.so");
            SlsBackend.RejectLinks(library);
            if (result.Code != 0 || new FileInfo(library).Length is < 64 or > 64 * 1024 * 1024)
                throw new InvalidDataException();
            return await File.ReadAllBytesAsync(library, ct);
        }
        finally { dir.Delete(true); }
    }

    internal static void CheckLibrary(byte[] data, bool x64)
    {
        if (data.Length < 64 || !data.AsSpan(0, 4).SequenceEqual("\u007fELF"u8)
            || data[4] != (x64 ? 2 : 1) || data[5] != 1 || data[16] != 3 || data[17] != 0
            || data[18] != (x64 ? 62 : 3) || data[19] != 0)
            throw new InvalidDataException();
    }

    public static async Task<string?> UpdateAsync(Settings settings, CancellationToken ct)
    {
        if (!SupportedPaths(settings))
            throw Unmanaged();
        SteamControl.RequireStopped();
        var sls = settings.SlsLibrary;
        var x64 = settings.LumaLibrary;
        var x86 = Path.Combine(Path.GetDirectoryName(x64)!, "liblumalinux.so");
        var cli = Path.Combine(Path.GetDirectoryName(x64)!, "tools/steamidra_lite.py");
        var helper = Path.Combine(Path.GetDirectoryName(cli)!, "vdf_inject_keys.py");
        var receipt = Path.Combine(Settings.DataRoot, "components.json");
        var original = new[] { sls, x64, x86, cli, helper }.ToDictionary(path => path, FileHash);
        if (original[cli] != ToolHash || original[helper] != VdfHash)
            throw Unmanaged();
        var current = Identify(receipt, original[sls], original[x64], original[x86]);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        var next = current;
        var changes = new Dictionary<string, byte[]?>();
        var s = await Latest(Sls, token);
        var l = await Latest(Luma, token);
        if (string.CompareOrdinal(s.Tag, current.SlsTag) > 0)
        {
            var library = await ReadSls(await Asset(Sls, s, Archive, token), token);
            CheckLibrary(library, true);
            changes.Add(sls, library);
            next = next with
            {
                SlsTag = s.Tag,
                SlsHash = Hash(library)
            };
        }
        if (Version.Parse(l.Tag[1..]) > Version.Parse(current.LumaTag[1..]))
        {
            // Refuse to mix a new library with different CLI code. A changed
            // toolchain needs a reviewed FST compatibility update.
            foreach (var path in new[] { cli, helper })
            {
                var source = await Fetch($"https://raw.githubusercontent.com/{Luma}/{l.Tag}/tools/{Path.GetFileName(path)}", token);
                if (Hash(source) != original[path])
                    throw new InvalidOperationException(L.T("This LumaLinux release needs a different CLI. Update the components together manually."));
            }
            foreach (var path in new[] { x64, x86 })
            {
                var data = await Asset(Luma, l, Path.GetFileName(path), token);
                CheckLibrary(data, path == x64);
                changes.Add(path, data);
            }
            next = next with
            {
                LumaTag = l.Tag,
                X64Hash = Hash(changes[x64]!),
                X86Hash = Hash(changes[x86]!)
            };
        }
        if (changes.Count == 0)
            return null;
        changes.Add(receipt, JsonSerializer.SerializeToUtf8Bytes(next));
        if (original.Any(pair => FileHash(pair.Key) != pair.Value))
            throw Unmanaged();
        token.ThrowIfCancellationRequested();
        SteamControl.RequireStopped();
        var backup = SlsBackend.CommitFiles(changes, beforeWrite: SteamControl.RequireStopped);
        return L.F("Components updated. SLSsteam {0}, LumaLinux {1}. Backup: {2}", next.SlsTag, next.LumaTag, backup);
    }
}
