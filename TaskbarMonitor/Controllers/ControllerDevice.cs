using Microsoft.Win32.SafeHandles;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace TaskbarMonitor.Controllers
{
    internal static class ControllerDevice
    {
        // Many manufacturers share the Switch Pro VID/PID. Check the Bluetooth HID
        // parent for the 8BitDo address prefix before accepting a gamepad.
        const string BluetoothHid = "{00001124-0000-1000-8000-00805f9b34fb}_VID&0002057E_PID&2009";
        static readonly Regex Parent = new Regex(
            @"^BTHENUM\\" + Regex.Escape(BluetoothHid) + @"\\[^\\]+&E417D8[0-9A-F]{6}_C[0-9A-F]+$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public static bool Matches(string parentId)
        {
            return parentId != null && Parent.IsMatch(parentId);
        }

        public static string FindPath(IntPtr device, out bool retry)
        {
            retry = true;
            const uint DeviceName = 0x20000007;
            uint size = 512;
            StringBuilder name = new StringBuilder((int)size);
            if (GetRawInputDeviceInfoW(device, DeviceName, name, ref size) == uint.MaxValue)
            {
                return null;
            }
            string path = name.ToString();
            if (!path.StartsWith(@"\\?\HID#" + BluetoothHid + "#", StringComparison.OrdinalIgnoreCase))
            {
                retry = false;
                return null;
            }

            // Resolve the device instance using DEVPKEY_Device_InstanceId.
            PropertyKey key = new PropertyKey { Format = new Guid("78c34fc8-104a-4aca-9ea4-524d52996e57"), Id = 256 };
            uint type;
            uint node;
            uint parent;
            size = 512;
            byte[] buffer = new byte[size];
            if (CM_Get_Device_Interface_PropertyW(path, ref key, out type, buffer, ref size, 0) != 0 || type != 0x12 ||
                CM_Locate_DevNodeW(out node, Encoding.Unicode.GetString(buffer, 0, (int)size).TrimEnd('\0'), 0) != 0 ||
                CM_Get_Parent(out parent, node, 0) != 0 ||
                CM_Get_Device_IDW(parent, name, name.Capacity, 0) != 0)
            {
                return null;
            }
            retry = false;
            return Matches(name.ToString()) ? path : null;
        }

        public static byte[] DeviceInfoRequest(byte sequence)
        {
            // Switch subcommand 0x02, with both motors neutral. Never change the
            // input report mode, player lights, IMU or vibration configuration.
            byte[] report = new byte[49];
            report[0] = 0x01;
            report[1] = (byte)(sequence & 0x0f);
            report[3] = report[7] = 0x01;
            report[4] = report[5] = report[8] = report[9] = 0x40;
            report[10] = 0x02;
            return report;
        }

        public static async Task RequestAsync(string path, byte sequence, Stopwatch clock, long deadline, CancellationToken token)
        {
            if (token.IsCancellationRequested || clock.ElapsedMilliseconds >= deadline)
            {
                return;
            }
            const uint GenericWrite = 0x40000000;
            const uint Overlapped = 0x40000000;
            using (SafeFileHandle handle = CreateFileW(path, GenericWrite, FileShare.ReadWrite,
                IntPtr.Zero, FileMode.Open, Overlapped, IntPtr.Zero))
            {
                if (handle.IsInvalid)
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }
                using (FileStream stream = new FileStream(handle, FileAccess.Write, 1, true))
                {
                    byte[] report = DeviceInfoRequest(sequence);
                    if (clock.ElapsedMilliseconds < deadline && !token.IsCancellationRequested)
                    {
                        await stream.WriteAsync(report, 0, report.Length, token).ConfigureAwait(false);
                    }
                }
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        struct PropertyKey
        {
            public Guid Format;
            public uint Id;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern uint GetRawInputDeviceInfoW(IntPtr device, uint command, StringBuilder data, ref uint size);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        static extern int CM_Get_Device_Interface_PropertyW(string path, ref PropertyKey key, out uint type, [Out] byte[] buffer, ref uint size, uint flags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        static extern int CM_Locate_DevNodeW(out uint node, string id, uint flags);

        [DllImport("cfgmgr32.dll")]
        static extern int CM_Get_Parent(out uint parent, uint node, uint flags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        static extern int CM_Get_Device_IDW(uint node, StringBuilder id, int length, uint flags);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr security,
            FileMode mode, uint flags, IntPtr template);
    }
}
