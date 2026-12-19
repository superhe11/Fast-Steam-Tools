using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Fst.App;

internal static class FamilyModuleInjector
{
    private const uint Rights = 0x0002 | 0x0008 | 0x0010 | 0x0020 | 0x0400; // thread, VM operation/read/write, query
    public static string Attach(Process process, string steamRoot, string dll, string control)
    {
        var exe = Path.GetFullPath(Path.Combine(steamRoot, "steam.exe"));
        if (!Environment.Is64BitProcess || !string.Equals(process.MainModule?.FileName, exe, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Family module target does not match the selected Steam.");
        using var handle = new Microsoft.Win32.SafeHandles.SafeProcessHandle(OpenProcess(Rights, false, process.Id), true);
        if (handle.IsInvalid)
            throw new Win32Exception();
        if (!IsWow64Process2(handle, out var machine, out var native) || machine != 0 || native != 0x8664)
            return "unsupported:steam-must-be-x64";
        ProcessModule? Find(string name)
        {
            process.Refresh();
            return process.Modules.Cast<ProcessModule>().FirstOrDefault(m => m.ModuleName.Equals(name, StringComparison.OrdinalIgnoreCase));
        }
        var existing = Find("FstFamilyFix.dll");
        if (existing != null && !string.Equals(existing.FileName, dll, StringComparison.OrdinalIgnoreCase))
            return "restart-required:module-updated";
        nint loadLibrary = 0;
        void Remote(nint function, string value)
        {
            var bytes = Encoding.Unicode.GetBytes(value + '\0');
            var memory = VirtualAllocEx(handle, 0, (nuint)bytes.Length, 0x3000, 0x04);
            if (memory == 0)
                throw new Win32Exception();
            var safeToFree = true;
            try
            {
                if (!WriteProcessMemory(handle, memory, bytes, (nuint)bytes.Length, out var written) || written != (nuint)bytes.Length)
                    throw new Win32Exception();
                using var thread = new Microsoft.Win32.SafeHandles.SafeWaitHandle(CreateRemoteThread(handle, 0, 0, function, memory, 0, out _), true);
                if (thread.IsInvalid)
                    throw new Win32Exception();
                // A timed-out thread may still read its argument. Leave that tiny allocation until process exit.
                if (WaitForSingleObject(thread, 10000) != 0)
                {
                    safeToFree = false;
                    throw new TimeoutException("Family module start timed out; restart Steam before retrying.");
                }
                if (!GetExitCodeThread(thread, out var code))
                    throw new Win32Exception();
                // LoadLibrary returns a pointer, whose low DWORD may be zero: verify using the remote module list instead.
                if (function != loadLibrary && code != 0)
                    throw new InvalidOperationException("Family module rejected startup: " + code);
            }
            finally { if (safeToFree) VirtualFreeEx(handle, memory, 0, 0x8000); }
        }
        if (existing == null)
        {
            var local = GetProcAddress(GetModuleHandle("kernel32.dll"), "LoadLibraryW");
            if (local == 0 || !GetModuleHandleEx(0x0004 | 0x0002, local, out var owner))
                throw new Win32Exception();
            var buffer = new StringBuilder(32768);
            if (GetModuleFileName(owner, buffer, buffer.Capacity) == 0)
                throw new Win32Exception();
            var ownerPath = buffer.ToString();
            var remote = Find(Path.GetFileName(ownerPath)) ?? throw new InvalidOperationException("Cannot locate Steam's system library.");
            if (!string.Equals(ownerPath, remote.FileName, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("System library mismatch.");
            loadLibrary = remote.BaseAddress + (local - owner);
            Remote(loadLibrary, dll);
            existing = Find("FstFamilyFix.dll") ?? throw new InvalidOperationException("Steam did not load the family module.");
            if (!string.Equals(existing.FileName, dll, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Unexpected family module path.");
        }
        var library = NativeLibrary.Load(dll);
        try
        {
            var entry = NativeLibrary.GetExport(library, "FstFamilyStart");
            Remote(existing.BaseAddress + (entry - library), control);
        }
        finally { NativeLibrary.Free(library); }
        return "waiting-status";
    }
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint OpenProcess(uint rights, bool inherit, int id);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool IsWow64Process2(Microsoft.Win32.SafeHandles.SafeProcessHandle process, out ushort machine, out ushort native);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint VirtualAllocEx(Microsoft.Win32.SafeHandles.SafeProcessHandle process, nint address, nuint size, uint type, uint protect);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool VirtualFreeEx(Microsoft.Win32.SafeHandles.SafeProcessHandle process, nint address, nuint size, uint type);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool WriteProcessMemory(Microsoft.Win32.SafeHandles.SafeProcessHandle process, nint address, byte[] bytes, nuint size, out nuint written);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint CreateRemoteThread(Microsoft.Win32.SafeHandles.SafeProcessHandle process, nint attributes, nuint stack, nint start, nint parameter, uint flags, out uint id);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint WaitForSingleObject(Microsoft.Win32.SafeHandles.SafeWaitHandle handle, uint timeout);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetExitCodeThread(Microsoft.Win32.SafeHandles.SafeWaitHandle thread, out uint code);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern nint GetModuleHandle(string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool GetModuleHandleEx(uint flags, nint address, out nint module);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern uint GetModuleFileName(nint module, StringBuilder path, int size);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true, SetLastError = true)] private static extern nint GetProcAddress(nint module, string name);
}
