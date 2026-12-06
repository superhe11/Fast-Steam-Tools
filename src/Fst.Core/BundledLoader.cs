using System.Text.Json;

namespace Fst.Core;

public sealed record LoaderBundleManifest(string Version, string Commit, string ArchiveSHA256, string Configuration, bool UpdaterEnabled);

public static class BundledLoader
{
    private static readonly Lazy<LoaderBundleManifest> manifest = new(() =>
    {
        using var stream = Open("json");
        var value = JsonSerializer.Deserialize<LoaderBundleManifest>(stream) ?? throw new InvalidDataException("Missing loader bundle metadata.");
        if (value.Version != LuaLoader.Version || value.Commit != LuaLoader.SourceCommit || value.Configuration != "Release" || value.UpdaterEnabled || !System.Text.RegularExpressions.Regex.IsMatch(value.ArchiveSHA256, "^[A-Fa-f0-9]{64}$"))
            throw new InvalidDataException("Unexpected loader bundle metadata. Rebuild the Windows loader.");
        return value;
    });
    public static LoaderBundleManifest Manifest => manifest.Value;
    public static Stream OpenArchive() => Open("zip");
    public static void Verify()
    {
        using var stream = OpenArchive();
        if (!Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream)).Equals(Manifest.ArchiveSHA256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The bundled loader checksum does not match.");
    }
    private static Stream Open(string extension) => typeof(BundledLoader).Assembly.GetManifestResourceStream("Fst.Core.Loader." + extension)
        ?? throw new InvalidDataException("Missing bundled loader. Run tools/Build-Loader.ps1 before building FST.");
}
