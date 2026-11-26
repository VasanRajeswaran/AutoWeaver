using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace AutoWeaver.Services;

// Windows owns driver validation, device registration, and installation. No bundled devcon/nefcon.
internal static class DisplayDriverNative
{
    internal const string HardwareId = @"Root\MttVDD";
    private static readonly Guid DisplayClass = new("4d36e968-e325-11ce-bfc1-08002be10318");
    internal sealed record Device(string InstanceId, bool Started, uint Problem);

    internal static IReadOnlyList<Device> FindDevices()
    {
        // Include non-present and unconfigured devices, so a failed install cannot create duplicates.
        var set = SetupDiGetClassDevs(IntPtr.Zero, null, IntPtr.Zero, 4 /* ALLCLASSES */);
        if (set == new IntPtr(-1)) throw new Win32Exception();
        var devices = new List<Device>();
        try
        {
            for (uint i = 0; ; i++)
            {
                var data = NewDeviceData();
                if (!SetupDiEnumDeviceInfo(set, i, ref data))
                {
                    var error = Marshal.GetLastWin32Error();
                    if (error == 259) break;
                    throw new Win32Exception(error);
                }
                var buffer = new byte[16384];
                if (!SetupDiGetDeviceRegistryProperty(set, ref data, 1, out _, buffer, (uint)buffer.Length, out _))
                {
                    var error = Marshal.GetLastWin32Error();
                    if (error is 13 or 2) continue; // Device has no hardware IDs.
                    throw new Win32Exception(error);
                }
                var ids = Encoding.Unicode.GetString(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries);
                if (!ids.Any(id => id.Equals(HardwareId, StringComparison.OrdinalIgnoreCase) || id.Equals("MttVDD", StringComparison.OrdinalIgnoreCase))) continue;
                var instance = new StringBuilder(1024);
                if (!SetupDiGetDeviceInstanceId(set, ref data, instance, instance.Capacity, out _)) throw new Win32Exception();
                var result = CM_Get_DevNode_Status(out var status, out var problem, data.DevInst, 0);
                devices.Add(new(instance.ToString(), result == 0 && (status & 8) != 0 && problem == 0, result == 0 ? problem : uint.MaxValue));
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
        return devices;
    }

    internal static bool InstallNewDevice(string infPath, Action<string> log)
    {
        if (FindDevices().Count != 0) throw new InvalidOperationException("A Virtual Display Driver device already exists. No duplicate was created.");
        var classGuid = DisplayClass;
        var set = SetupDiCreateDeviceInfoList(ref classGuid, IntPtr.Zero);
        if (set == new IntPtr(-1)) throw new Win32Exception();
        var data = NewDeviceData();
        var registered = false;
        try
        {
            if (!SetupDiCreateDeviceInfo(set, "Display", ref classGuid, "Virtual Display Driver", IntPtr.Zero, 1, ref data)) throw new Win32Exception();
            var id = Encoding.Unicode.GetBytes(HardwareId + "\0\0");
            if (!SetupDiSetDeviceRegistryProperty(set, ref data, 1, id, (uint)id.Length)) throw new Win32Exception();
            if (!SetupDiCallClassInstaller(0x19 /* DIF_REGISTERDEVICE */, set, ref data)) throw new Win32Exception();
            registered = true;
            // No FORCE flag, no silent trust override, and no automatic restart.
            if (!UpdateDriverForPlugAndPlayDevices(IntPtr.Zero, HardwareId, infPath, 0, out var reboot)) throw new Win32Exception();
            return reboot;
        }
        catch
        {
            // Roll back only the device node created by this operation; never another installation.
            if (registered)
            {
                if (SetupDiCallClassInstaller(5 /* DIF_REMOVE */, set, ref data)) log("Removed the incomplete device created by this attempt.");
                else log($"Windows could not remove the incomplete device (error {Marshal.GetLastWin32Error()}). Inspect it in Device Manager before retrying.");
            }
            throw;
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
    }

    internal static void VerifyCatalog(string path)
    {
        var file = new TrustFile { Size = (uint)Marshal.SizeOf<TrustFile>(), Path = path };
        var memory = Marshal.AllocHGlobal(Marshal.SizeOf<TrustFile>());
        Marshal.StructureToPtr(file, memory, false);
        var trust = new TrustData { Size = (uint)Marshal.SizeOf<TrustData>(), UiChoice = 2, UnionChoice = 1, File = memory, StateAction = 1, ProviderFlags = 0x80 };
        var action = new Guid("00aac56b-cd44-11d0-8cc2-00c04fc295ee");
        try
        {
            var result = WinVerifyTrust(new IntPtr(-1), ref action, ref trust);
            if (result != 0) throw new InvalidOperationException($"Windows rejected the driver catalogue signature (0x{result:X8}). Check the system clock, certificate updates and internet connection. Driver signing requirements were not changed.");
        }
        finally
        {
            trust.StateAction = 2;
            WinVerifyTrust(new IntPtr(-1), ref action, ref trust);
            Marshal.DestroyStructure<TrustFile>(memory);
            Marshal.FreeHGlobal(memory);
        }
    }

    private static DeviceData NewDeviceData() => new() { Size = (uint)Marshal.SizeOf<DeviceData>() };
    [StructLayout(LayoutKind.Sequential)] private struct DeviceData { public uint Size; public Guid ClassGuid; public uint DevInst; public UIntPtr Reserved; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct TrustFile { public uint Size; [MarshalAs(UnmanagedType.LPWStr)] public string Path; public IntPtr File, KnownSubject; }
    [StructLayout(LayoutKind.Sequential)] private struct TrustData
    {
        public uint Size; public IntPtr Policy, Sip; public uint UiChoice, Revocation, UnionChoice; public IntPtr File;
        public uint StateAction; public IntPtr State, Url; public uint ProviderFlags, UiContext; public IntPtr SignatureSettings;
    }
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr SetupDiGetClassDevs(IntPtr classGuid, string? enumerator, IntPtr parent, uint flags);
    [DllImport("setupapi.dll", SetLastError = true)] private static extern IntPtr SetupDiCreateDeviceInfoList(ref Guid classGuid, IntPtr parent);
    [DllImport("setupapi.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetupDiEnumDeviceInfo(IntPtr set, uint index, ref DeviceData data);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetupDiGetDeviceRegistryProperty(IntPtr set, ref DeviceData data, uint property, out uint type, byte[] buffer, uint size, out uint required);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetupDiGetDeviceInstanceId(IntPtr set, ref DeviceData data, StringBuilder buffer, int size, out int required);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetupDiCreateDeviceInfo(IntPtr set, string name, ref Guid classGuid, string description, IntPtr parent, uint flags, ref DeviceData data);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetupDiSetDeviceRegistryProperty(IntPtr set, ref DeviceData data, uint property, byte[] buffer, uint size);
    [DllImport("setupapi.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetupDiCallClassInstaller(uint function, IntPtr set, ref DeviceData data);
    [DllImport("setupapi.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    [DllImport("cfgmgr32.dll")] private static extern uint CM_Get_DevNode_Status(out uint status, out uint problem, uint device, uint flags);
    [DllImport("newdev.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool UpdateDriverForPlugAndPlayDevices(IntPtr parent, string hardwareId, string infPath, uint flags, [MarshalAs(UnmanagedType.Bool)] out bool reboot);
    [DllImport("wintrust.dll", ExactSpelling = true)] private static extern int WinVerifyTrust(IntPtr window, ref Guid action, ref TrustData data);
}
