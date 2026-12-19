using System.Globalization;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Tomlyn;
using Tomlyn.Model;

namespace Fst.Core;

/// <summary>Versioned input for FST's own module. Never writes BST's files or configuration.</summary>
public sealed record FamilyModuleControl(string Hash, uint SendRva, uint ReceiveRva, uint ImageSize, uint Timestamp, string SendSignature, string ReceiveSignature)
{
    public static readonly FamilyModuleControl Unsupported = new("", 0, 0, 0, 0, "", "");

    public sealed record ClientInfo(string Hash, uint ImageSize, uint Timestamp);

    public static ClientInfo? ReadClient(string steamRoot)
    {
        var path = Path.Combine(steamRoot, "steamclient64.dll");
        if (!File.Exists(path))
            return null;
        using var stream = File.OpenRead(path);
        var hash = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        stream.Position = 0;
        using var pe = new PEReader(stream);
        var headers = pe.PEHeaders;
        if (headers.CoffHeader.Machine != System.Reflection.PortableExecutable.Machine.Amd64 || headers.PEHeader is not { Magic: PEMagic.PE32Plus } image)
            return null;
        return new(hash, (uint)image.SizeOfImage, (uint)headers.CoffHeader.TimeDateStamp);
    }

    public static string? ReadTrackerText(string steamRoot, string hash)
    {
        var cache = Path.Combine(steamRoot, "opensteamtool", "pattern", "steamclient", hash + ".toml");
        if (File.Exists(cache) && new FileInfo(cache).Length <= 2 * 1024 * 1024)
            return ReadShared(cache);
        return LuaLoader.BundledTrackerToml("pattern", "steamclient", hash);
    }

    public static FamilyModuleControl Read(string steamRoot)
    {
        var client = ReadClient(steamRoot);
        return client == null ? Unsupported : Read(client, ReadTrackerText(steamRoot, client.Hash));
    }

    public static FamilyModuleControl Read(ClientInfo client, string? text)
    {
        if (text == null || !LuaLoader.UsableTrackerToml("pattern", text))
            return Unsupported;
        var document = TomlSerializer.Deserialize<TomlTable>(text)!;
        (uint Rva, string Signature) Entry(string name)
        {
            var matches = document.Values.OfType<TomlTable>().Where(t => t.TryGetValue("name", out var n) && n is string s && s == name).ToArray();
            if (matches.Length != 1 || !matches[0].TryGetValue("rva", out var r) || r is not string rva || !matches[0].TryGetValue("sig", out var sig) || sig is not string signature)
                return (0, "");
            if (!uint.TryParse(rva.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? rva[2..] : rva, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value) || value == 0 || value >= client.ImageSize)
                return (0, "");
            var bytes = signature.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (bytes.Length is < 5 or > 64 || bytes.Count(b => b is not "?" and not "??") < 5 || bytes.Any(b => b is not "?" and not "??" && (b.Length != 2 || !byte.TryParse(b, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _))))
                return (0, "");
            return (value, string.Join(' ', bytes.Select(b => b == "?" ? "??" : b.ToUpperInvariant())));
        }
        var send = Entry("BBuildAndAsyncSendFrame");
        var receive = Entry("RecvPkt");
        return send.Rva == 0 || receive.Rva == 0 ? Unsupported : new(client.Hash, send.Rva, receive.Rva, client.ImageSize, client.Timestamp, send.Signature, receive.Signature);
    }

    public static uint[] ReadTargets(IEnumerable<string> luaDirectories)
    {
        var ids = LuaCatalog.List(luaDirectories).Select(e => uint.Parse(e.AppId, CultureInfo.InvariantCulture)).Where(id => id is > 0 and <= 0xffffff && id != 480).Distinct().Order().ToArray();
        if (ids.Length > 10000)
            throw new InvalidDataException("Too many Lua games for the family module.");
        return ids;
    }

    public string Serialize(string session, bool enabled, IEnumerable<string> luaDirectories) => SerializeTargets(session, enabled, ReadTargets(luaDirectories));

    public string SerializeTargets(string session, bool enabled, IReadOnlyCollection<uint> ids)
    {
        if (session.Length != 32 || session.Any(c => !Uri.IsHexDigit(c)))
            throw new ArgumentException("Invalid module session.", nameof(session));
        return $"format=1\nsession={session}\nenabled={(enabled ? 1 : 0)}\nhash={Hash}\nsend={SendRva:X}\nreceive={ReceiveRva:X}\nimage={ImageSize:X}\ntimestamp={Timestamp:X}\nsend_sig={SendSignature}\nreceive_sig={ReceiveSignature}\ntargets={string.Join(',', ids)}\n";
    }

    public static void WriteAtomic(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, content, new System.Text.UTF8Encoding(false));
            RetrySharing(() => ReplaceFile(temp, path));
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    // Keep an open handle to the same snapshot if another process replaces the
    // document. Delete sharing is required for an atomic rename on Windows.
    public static string ReadShared(string path)
    {
        string? text = null;
        RetrySharing(() =>
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            text = reader.ReadToEnd();
        });
        return text!;
    }

    private static void RetrySharing(Action action)
    {
        for (var attempt = 0; ; ++attempt)
        {
            try
            {
                action();
                return;
            }
            catch (Exception e) when (OperatingSystem.IsWindows() && attempt < 4 &&
                (e is IOException or UnauthorizedAccessException) && (e.HResult & 0xffff) is 5 or 32 or 33)
            {
                Thread.Sleep(10 * (attempt + 1));
            }
        }
    }

    private static void ReplaceFile(string source, string destination)
    {
        if (OperatingSystem.IsWindows())
        {
            // Legacy MoveFileEx cannot replace an open destination even with
            // delete sharing. FileRenameInfoEx preserves the reader's snapshot.
            var error = RenameWindows(source, destination);
            if (error == 0)
                return;
            if (error is not (1 or 50 or 87))
                throw new IOException("Could not replace the family module control file.", unchecked((int)(0x80070000u | (uint)error)));
            // Older Windows / filesystems can still perform conventional atomic
            // replacement when readers close. The bounded sharing retry applies.
        }
        File.Move(source, destination, true);
    }

    private static int RenameWindows(string source, string destination)
    {
        const uint deleteAccess = 0x10000;
        const int fileRenameInfoEx = 22;
        const uint replaceWithPosixSemantics = 3;
        using var handle = CreateFileW(Path.GetFullPath(source), deleteAccess, 7, IntPtr.Zero, 3, 0x80, IntPtr.Zero);
        if (handle.IsInvalid)
            return Marshal.GetLastWin32Error();
        var filename = Encoding.Unicode.GetBytes(Path.GetFullPath(destination) + '\0');
        var lengthOffset = Marshal.OffsetOf<RenameInfo>(nameof(RenameInfo.FileNameLength)).ToInt32();
        var nameOffset = Marshal.OffsetOf<RenameInfo>(nameof(RenameInfo.FileName)).ToInt32();
        var data = new byte[Marshal.SizeOf<RenameInfo>() + filename.Length];
        BitConverter.GetBytes(replaceWithPosixSemantics).CopyTo(data, 0);
        BitConverter.GetBytes(filename.Length - sizeof(char)).CopyTo(data, lengthOffset);
        filename.CopyTo(data, nameOffset);
        return SetFileInformationByHandle(handle, fileRenameInfoEx, data, (uint)data.Length) ? 0 : Marshal.GetLastWin32Error();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RenameInfo
    {
        public uint Flags;
        public IntPtr RootDirectory;
        public uint FileNameLength;
        public char FileName;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int informationClass, byte[] information, uint length);
}
