using System.Globalization;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using Tomlyn;
using Tomlyn.Model;

namespace Fst.Core;

/// <summary>Versioned input for FST's own module. Never writes BST's files or configuration.</summary>
public sealed record FamilyModuleControl(string Hash, uint SendRva, uint ReceiveRva, uint ImageSize, uint Timestamp, string SendSignature, string ReceiveSignature)
{
    public static readonly FamilyModuleControl Unsupported = new("", 0, 0, 0, 0, "", "");

    public static FamilyModuleControl Read(string steamRoot)
    {
        var path = Path.Combine(steamRoot, "steamclient64.dll");
        if (!File.Exists(path))
            return Unsupported;
        using var stream = File.OpenRead(path);
        var hash = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        stream.Position = 0;
        using var pe = new PEReader(stream);
        var headers = pe.PEHeaders;
        if (headers.CoffHeader.Machine != System.Reflection.PortableExecutable.Machine.Amd64 || headers.PEHeader is not { Magic: PEMagic.PE32Plus } image)
            return Unsupported;
        var cache = Path.Combine(steamRoot, "opensteamtool", "pattern", "steamclient", hash + ".toml");
        var text = File.Exists(cache) && new FileInfo(cache).Length <= 2 * 1024 * 1024 ? File.ReadAllText(cache) : LuaLoader.BundledTrackerToml("pattern", "steamclient", hash);
        if (text == null || !LuaLoader.UsableTrackerToml("pattern", text))
            return Unsupported;
        var document = TomlSerializer.Deserialize<TomlTable>(text)!;
        (uint Rva, string Signature) Entry(string name)
        {
            var matches = document.Values.OfType<TomlTable>().Where(t => t.TryGetValue("name", out var n) && n is string s && s == name).ToArray();
            if (matches.Length != 1 || !matches[0].TryGetValue("rva", out var r) || r is not string rva || !matches[0].TryGetValue("sig", out var sig) || sig is not string signature)
                return (0, "");
            if (!uint.TryParse(rva.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? rva[2..] : rva, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value) || value == 0 || value >= image.SizeOfImage)
                return (0, "");
            var bytes = signature.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (bytes.Length is < 5 or > 64 || bytes.Count(b => b is not "?" and not "??") < 5 || bytes.Any(b => b is not "?" and not "??" && (b.Length != 2 || !byte.TryParse(b, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _))))
                return (0, "");
            return (value, string.Join(' ', bytes));
        }
        var send = Entry("BBuildAndAsyncSendFrame");
        var receive = Entry("RecvPkt");
        return send.Rva == 0 || receive.Rva == 0 ? Unsupported : new(hash, send.Rva, receive.Rva, (uint)image.SizeOfImage, (uint)headers.CoffHeader.TimeDateStamp, send.Signature, receive.Signature);
    }

    public string Serialize(string session, bool enabled, IEnumerable<string> luaDirectories)
    {
        if (session.Length != 32 || session.Any(c => !Uri.IsHexDigit(c)))
            throw new ArgumentException("Invalid module session.", nameof(session));
        var ids = LuaCatalog.List(luaDirectories).Select(e => uint.Parse(e.AppId, CultureInfo.InvariantCulture)).Where(id => id is > 0 and <= 0xffffff && id != 480).Distinct().Order().ToArray();
        if (ids.Length > 10000)
            throw new InvalidDataException("Too many Lua games for the family module.");
        return $"format=1\nsession={session}\nenabled={(enabled ? 1 : 0)}\nhash={Hash}\nsend={SendRva:X}\nreceive={ReceiveRva:X}\nimage={ImageSize:X}\ntimestamp={Timestamp:X}\nsend_sig={SendSignature}\nreceive_sig={ReceiveSignature}\ntargets={string.Join(',', ids)}\n";
    }

    public static void WriteAtomic(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, content, new System.Text.UTF8Encoding(false));
            File.Move(temp, path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
