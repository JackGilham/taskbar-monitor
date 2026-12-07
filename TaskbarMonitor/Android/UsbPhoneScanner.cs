using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace TaskbarMonitor.Android
{
    /// <summary>A physical USB device that exposes an ADB or Windows Portable Devices interface.</summary>
    public sealed class UsbPhoneNode
    {
        static readonly Regex UsbDeviceId = new Regex(@"^USB\\VID_([0-9A-F]{4})&PID_([0-9A-F]{4})\\([^\\]+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public UsbPhoneNode(string instanceId)
        {
            InstanceId = instanceId;
            PortableDevicePaths = new List<string>();
            Match match = UsbDeviceId.Match(instanceId ?? "");
            if (match.Success)
            {
                VendorId = match.Groups[1].Value.ToUpperInvariant();
                ProductId = match.Groups[2].Value.ToUpperInvariant();
                string last = match.Groups[3].Value;
                // Windows generates an id containing '&' when the device has no usable serial number.
                Serial = last.IndexOf('&') >= 0 ? null : last;
            }
        }

        /// <summary>Windows device instance ID of the USB device, for example <c>USB\VID_18D1&amp;PID_4EE2\SERIAL</c>.</summary>
        public string InstanceId { get; }
        public string VendorId { get; }
        public string ProductId { get; }
        /// <summary>The USB serial number, or null when Windows generated the instance ID.</summary>
        public string Serial { get; }
        /// <summary>When Windows last saw this USB device arrive, if known.</summary>
        public DateTime? ArrivalUtc { get; set; }
        /// <summary>The product string reported by the device, for example <c>Pixel 7</c>.</summary>
        public string Description { get; set; }
        public bool HasAdbInterface { get; set; }
        /// <summary>WPD device interface paths (MTP or PTP functions) on this USB device.</summary>
        public List<string> PortableDevicePaths { get; }

        /// <summary>
        /// Identity that survives USB mode changes: the product ID changes when the phone switches
        /// between file transfer, charge-only and debugging modes, but the vendor and serial do not.
        /// </summary>
        public string PhysicalKey
        {
            get
            {
                return Serial != null && VendorId != null
                    ? "USB\\VID_" + VendorId + "\\" + Serial.ToUpperInvariant()
                    : InstanceId.ToUpperInvariant();
            }
        }

        public static bool IsUsbDeviceId(string instanceId)
        {
            return instanceId != null && UsbDeviceId.IsMatch(instanceId);
        }
    }

    public interface IUsbPhoneScanner
    {
        /// <summary>Returns the present USB devices with an ADB or WPD interface. Throws if Windows cannot be queried.</summary>
        IList<UsbPhoneNode> Scan();
    }

    /// <summary>Discovers phones through Windows device interfaces using CfgMgr32.</summary>
    public sealed class UsbPhoneScanner : IUsbPhoneScanner
    {
        /// <summary>Interface class registered by the Google USB driver and by WinUSB for adbd (ANDROID_USB_CLASS_ID).</summary>
        public static readonly Guid AdbInterfaceClass = new Guid("f72fe0d4-cbcb-407d-8814-9ed673d0dd6b");
        /// <summary>GUID_DEVINTERFACE_WPD.</summary>
        public static readonly Guid PortableDeviceInterfaceClass = new Guid("6ac27878-a6fa-4155-ba85-f98f491d4f33");

        const int CR_SUCCESS = 0;
        const int CR_BUFFER_SMALL = 0x1A;
        const uint CM_GET_DEVICE_INTERFACE_LIST_PRESENT = 0;
        const uint CM_LOCATE_DEVNODE_NORMAL = 0;
        const uint DEVPROP_TYPE_STRING = 0x12;
        const uint DEVPROP_TYPE_FILETIME = 0x10;
        const int MAX_DEVICE_ID_LEN = 200;
        const int MaximumParentDepth = 3;

        static DEVPROPKEY DEVPKEY_Device_InstanceId = new DEVPROPKEY(new Guid("78c34fc8-104a-4aca-9ea4-524d52996e57"), 256);
        static DEVPROPKEY DEVPKEY_Device_BusReportedDeviceDesc = new DEVPROPKEY(new Guid("540b947e-8b40-45bc-a8a2-6a0b894cbda2"), 4);
        static DEVPROPKEY DEVPKEY_Device_LastArrivalDate = new DEVPROPKEY(new Guid("83da6326-97a6-4088-9453-a1923f573b29"), 102);

        public IList<UsbPhoneNode> Scan()
        {
            Dictionary<string, UsbPhoneNode> nodes = new Dictionary<string, UsbPhoneNode>(StringComparer.OrdinalIgnoreCase);
            foreach (string path in GetInterfaces(AdbInterfaceClass))
            {
                UsbPhoneNode node = ResolveUsbDevice(path, nodes);
                if (node != null)
                {
                    node.HasAdbInterface = true;
                }
            }
            foreach (string path in GetInterfaces(PortableDeviceInterfaceClass))
            {
                UsbPhoneNode node = ResolveUsbDevice(path, nodes);
                if (node != null)
                {
                    node.PortableDevicePaths.Add(path);
                }
            }
            return new List<UsbPhoneNode>(nodes.Values);
        }

        /// <summary>
        /// Maps an interface to the USB device that owns it. The interface's own device must be a USB
        /// device or USB function, which excludes WPD volumes of USB mass-storage drives.
        /// </summary>
        static UsbPhoneNode ResolveUsbDevice(string interfacePath, Dictionary<string, UsbPhoneNode> nodes)
        {
            string instanceId = GetInterfaceString(interfacePath, ref DEVPKEY_Device_InstanceId);
            if (instanceId == null || !instanceId.StartsWith("USB\\", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
            uint devInst;
            if (CM_Locate_DevNodeW(out devInst, instanceId, CM_LOCATE_DEVNODE_NORMAL) != CR_SUCCESS)
            {
                return null;
            }
            for (int depth = 0; depth <= MaximumParentDepth; depth++)
            {
                string id = GetDeviceId(devInst);
                if (id == null || !id.StartsWith("USB\\", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }
                if (UsbPhoneNode.IsUsbDeviceId(id))
                {
                    UsbPhoneNode node;
                    if (!nodes.TryGetValue(id, out node))
                    {
                        node = new UsbPhoneNode(id)
                        {
                            Description = GetDevNodeString(devInst, ref DEVPKEY_Device_BusReportedDeviceDesc),
                            ArrivalUtc = GetDevNodeFileTime(devInst, ref DEVPKEY_Device_LastArrivalDate)
                        };
                        nodes.Add(id, node);
                    }
                    return node;
                }
                uint parent;
                if (CM_Get_Parent(out parent, devInst, 0) != CR_SUCCESS)
                {
                    return null;
                }
                devInst = parent;
            }
            return null;
        }

        static List<string> GetInterfaces(Guid interfaceClass)
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                uint length;
                int result = CM_Get_Device_Interface_List_SizeW(out length, ref interfaceClass, null, CM_GET_DEVICE_INTERFACE_LIST_PRESENT);
                if (result != CR_SUCCESS)
                {
                    throw new InvalidOperationException("CM_Get_Device_Interface_List_Size failed: " + result);
                }
                if (length <= 1)
                {
                    return new List<string>();
                }
                char[] buffer = new char[length];
                result = CM_Get_Device_Interface_ListW(ref interfaceClass, null, buffer, length, CM_GET_DEVICE_INTERFACE_LIST_PRESENT);
                if (result == CR_BUFFER_SMALL)
                {
                    // An interface arrived between the two calls.
                    continue;
                }
                if (result != CR_SUCCESS)
                {
                    throw new InvalidOperationException("CM_Get_Device_Interface_List failed: " + result);
                }
                List<string> paths = new List<string>();
                foreach (string path in new string(buffer).Split('\0'))
                {
                    if (path.Length > 0)
                    {
                        paths.Add(path);
                    }
                }
                return paths;
            }
            throw new InvalidOperationException("The device interface list kept changing.");
        }

        static string GetDeviceId(uint devInst)
        {
            StringBuilder buffer = new StringBuilder(MAX_DEVICE_ID_LEN + 1);
            return CM_Get_Device_IDW(devInst, buffer, buffer.Capacity, 0) == CR_SUCCESS ? buffer.ToString() : null;
        }

        static string GetInterfaceString(string interfacePath, ref DEVPROPKEY key)
        {
            uint type;
            uint size = 0;
            int result = CM_Get_Device_Interface_PropertyW(interfacePath, ref key, out type, null, ref size, 0);
            if (result != CR_BUFFER_SMALL || size == 0)
            {
                return null;
            }
            byte[] buffer = new byte[size];
            result = CM_Get_Device_Interface_PropertyW(interfacePath, ref key, out type, buffer, ref size, 0);
            return result == CR_SUCCESS && type == DEVPROP_TYPE_STRING ? DecodeString(buffer, size) : null;
        }

        static string GetDevNodeString(uint devInst, ref DEVPROPKEY key)
        {
            uint type;
            uint size = 0;
            int result = CM_Get_DevNode_PropertyW(devInst, ref key, out type, null, ref size, 0);
            if (result != CR_BUFFER_SMALL || size == 0)
            {
                return null;
            }
            byte[] buffer = new byte[size];
            result = CM_Get_DevNode_PropertyW(devInst, ref key, out type, buffer, ref size, 0);
            return result == CR_SUCCESS && type == DEVPROP_TYPE_STRING ? DecodeString(buffer, size) : null;
        }

        static DateTime? GetDevNodeFileTime(uint devInst, ref DEVPROPKEY key)
        {
            uint type;
            uint size = 8;
            byte[] buffer = new byte[8];
            int result = CM_Get_DevNode_PropertyW(devInst, ref key, out type, buffer, ref size, 0);
            if (result != CR_SUCCESS || type != DEVPROP_TYPE_FILETIME || size != 8)
            {
                return null;
            }
            long fileTime = BitConverter.ToInt64(buffer, 0);
            if (fileTime <= 0)
            {
                return null;
            }
            try
            {
                return DateTime.FromFileTimeUtc(fileTime);
            }
            catch (ArgumentOutOfRangeException)
            {
                return null;
            }
        }

        static string DecodeString(byte[] buffer, uint size)
        {
            string value = Encoding.Unicode.GetString(buffer, 0, (int)Math.Min(size, (uint)buffer.Length));
            int end = value.IndexOf('\0');
            value = end >= 0 ? value.Substring(0, end) : value;
            return value.Length == 0 ? null : value;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct DEVPROPKEY
        {
            public DEVPROPKEY(Guid fmtid, uint pid)
            {
                this.fmtid = fmtid;
                this.pid = pid;
            }

            public Guid fmtid;
            public uint pid;
        }

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        static extern int CM_Get_Device_Interface_List_SizeW(out uint pulLen, ref Guid InterfaceClassGuid, string pDeviceID, uint ulFlags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        static extern int CM_Get_Device_Interface_ListW(ref Guid InterfaceClassGuid, string pDeviceID, [Out] char[] Buffer, uint BufferLen, uint ulFlags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        static extern int CM_Get_Device_Interface_PropertyW(string pszDeviceInterface, ref DEVPROPKEY PropertyKey, out uint PropertyType, [Out] byte[] PropertyBuffer, ref uint PropertyBufferSize, uint ulFlags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        static extern int CM_Locate_DevNodeW(out uint pdnDevInst, string pDeviceID, uint ulFlags);

        [DllImport("cfgmgr32.dll")]
        static extern int CM_Get_Parent(out uint pdnDevInst, uint dnDevInst, uint ulFlags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        static extern int CM_Get_Device_IDW(uint dnDevInst, StringBuilder Buffer, int BufferLen, uint ulFlags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        static extern int CM_Get_DevNode_PropertyW(uint dnDevInst, ref DEVPROPKEY PropertyKey, out uint PropertyType, [Out] byte[] PropertyBuffer, ref uint PropertyBufferSize, uint ulFlags);
    }
}
