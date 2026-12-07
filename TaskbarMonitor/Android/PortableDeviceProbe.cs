using System;
using System.Runtime.InteropServices;

namespace TaskbarMonitor.Android
{
    /// <summary>Basic readings from a phone's WPD device object in its current USB mode.</summary>
    public sealed class PortableDeviceInfo
    {
        public string Model { get; set; }
        /// <summary>WPD_DEVICE_POWER_LEVEL, a validated 0-100 percentage.</summary>
        public int? PowerLevel { get; set; }
        /// <summary>WPD_DEVICE_TYPE, if the device reports one.</summary>
        public uint? DeviceType { get; set; }

        public const uint TypeGeneric = 0;
        public const uint TypeCamera = 1;
        public const uint TypeMediaPlayer = 2;
        public const uint TypePhone = 3;
        public const uint TypeVideo = 4;
        public const uint TypePersonalInformationManager = 5;
        public const uint TypeAudioRecorder = 6;

        /// <summary>
        /// Android's MTP server reports a generic or phone device type (sys.usb.mtp.device_type).
        /// Cameras, media players, recorders and devices that report no type are not treated as phones.
        /// In Photo transfer (PTP) mode Android reports the camera type.
        /// </summary>
        public bool CanBePhone
        {
            get
            {
                return DeviceType.HasValue && (DeviceType.Value == TypeGeneric
                    || DeviceType.Value == TypePhone
                    || DeviceType.Value == TypePersonalInformationManager);
            }
        }
    }

    public interface IPortableDeviceProbe
    {
        /// <summary>Reads the device object of a WPD interface. Throws when the device cannot be read.</summary>
        PortableDeviceInfo Read(string devicePath);
    }

    /// <summary>
    /// Opens a WPD device read-only, reads the device object's model and power properties, and closes it.
    /// Call from an MTA thread. Interface layouts follow PortableDeviceApi.idl and PortableDeviceTypes.idl.
    /// </summary>
    public sealed class PortableDeviceProbe : IPortableDeviceProbe
    {
        const string DeviceObjectId = "DEVICE";
        const uint GENERIC_READ = 0x80000000;
        const uint FILE_SHARE_READ_WRITE = 0x00000003;
        const uint SECURITY_IMPERSONATION = 0x00020000;
        const int S_OK = 0;

        static readonly Guid CLSID_PortableDeviceFTM = new Guid("f7c0039a-4762-488a-b4b3-760ef9a1ba9b");
        static readonly Guid CLSID_PortableDeviceValues = new Guid("0c15d503-d017-47ce-9016-7b3f978721cc");
        static readonly Guid CLSID_PortableDeviceKeyCollection = new Guid("de2d022d-2480-43be-97f0-d1fa2cf98f4f");

        static readonly Guid ClientInformation = new Guid("204d9f0c-2292-4080-9f42-40664e70f859");
        static readonly Guid DeviceProperties = new Guid("26d4979a-e643-4626-9e2b-736dc0c92fdc");

        public PortableDeviceInfo Read(string devicePath)
        {
            IPortableDevice device = null;
            IPortableDeviceValues clientInfo = null;
            IPortableDeviceContent content = null;
            IPortableDeviceProperties properties = null;
            IPortableDeviceKeyCollection keys = null;
            IPortableDeviceValues values = null;
            bool opened = false;
            try
            {
                clientInfo = (IPortableDeviceValues)Create(CLSID_PortableDeviceValues);
                PropertyKey key = Client(2); // WPD_CLIENT_NAME
                Check(clientInfo.SetStringValue(ref key, "taskbar-monitor"));
                key = Client(3); // WPD_CLIENT_MAJOR_VERSION
                Check(clientInfo.SetUnsignedIntegerValue(ref key, 1));
                key = Client(9); // WPD_CLIENT_DESIRED_ACCESS
                Check(clientInfo.SetUnsignedIntegerValue(ref key, GENERIC_READ));
                key = Client(10); // WPD_CLIENT_SHARE_MODE
                Check(clientInfo.SetUnsignedIntegerValue(ref key, FILE_SHARE_READ_WRITE));
                key = Client(8); // WPD_CLIENT_SECURITY_QUALITY_OF_SERVICE
                Check(clientInfo.SetUnsignedIntegerValue(ref key, SECURITY_IMPERSONATION));

                device = (IPortableDevice)Create(CLSID_PortableDeviceFTM);
                Check(device.Open(devicePath, clientInfo));
                opened = true;
                Check(device.Content(out content));
                Check(content.Properties(out properties));

                keys = (IPortableDeviceKeyCollection)Create(CLSID_PortableDeviceKeyCollection);
                // WPD_DEVICE_POWER_SOURCE is not read: Android's MTP responder has no such property and a
                // Pixel 7 reports "battery" while charging from the same USB port.
                foreach (uint pid in new uint[] { 4, 8, 12, 15 })
                {
                    key = Device(pid);
                    Check(keys.Add(ref key));
                }
                Check(properties.GetValues(DeviceObjectId, keys, out values));

                PortableDeviceInfo info = new PortableDeviceInfo();
                info.Model = ReadString(values, Device(8)) ?? ReadString(values, Device(12)); // MODEL, FRIENDLY_NAME
                uint? level = ReadUInt(values, Device(4)); // POWER_LEVEL
                if (level.HasValue && level.Value <= 100)
                {
                    info.PowerLevel = (int)level.Value;
                }
                info.DeviceType = ReadUInt(values, Device(15)); // TYPE
                return info;
            }
            finally
            {
                if (opened)
                {
                    try { device.Close(); } catch (COMException) { }
                }
                Release(values);
                Release(keys);
                Release(properties);
                Release(content);
                Release(device);
                Release(clientInfo);
            }
        }

        static PropertyKey Client(uint pid)
        {
            return new PropertyKey { fmtid = ClientInformation, pid = pid };
        }

        static PropertyKey Device(uint pid)
        {
            return new PropertyKey { fmtid = DeviceProperties, pid = pid };
        }

        static string ReadString(IPortableDeviceValues values, PropertyKey key)
        {
            IntPtr pointer = IntPtr.Zero;
            int result = values.GetStringValue(ref key, out pointer);
            // Only a successful call transfers ownership of a string the caller must free.
            if (result != S_OK || pointer == IntPtr.Zero)
            {
                return null;
            }
            try
            {
                string value = Marshal.PtrToStringUni(pointer);
                return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            }
            finally
            {
                Marshal.FreeCoTaskMem(pointer);
            }
        }

        static uint? ReadUInt(IPortableDeviceValues values, PropertyKey key)
        {
            uint value;
            return values.GetUnsignedIntegerValue(ref key, out value) == S_OK ? value : (uint?)null;
        }

        static object Create(Guid clsid)
        {
            return Activator.CreateInstance(Type.GetTypeFromCLSID(clsid, true));
        }

        static void Check(int hresult)
        {
            if (hresult < 0)
            {
                Marshal.ThrowExceptionForHR(hresult);
            }
        }

        static void Release(object comObject)
        {
            if (comObject != null && Marshal.IsComObject(comObject))
            {
                Marshal.FinalReleaseComObject(comObject);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        struct PropertyKey
        {
            public Guid fmtid;
            public uint pid;
        }

        // Only the leading methods that are called are declared; vtable order must match the IDL.

        [ComImport, Guid("625e2df8-6392-4cf0-9ad1-3cfa5f17775c"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IPortableDevice
        {
            [PreserveSig] int Open([MarshalAs(UnmanagedType.LPWStr)] string pszPnPDeviceID, IPortableDeviceValues pClientInfo);
            [PreserveSig] int SendCommand(uint dwFlags, IntPtr pParameters, out IntPtr ppResults);
            [PreserveSig] int Content(out IPortableDeviceContent ppContent);
            [PreserveSig] int Capabilities(out IntPtr ppCapabilities);
            [PreserveSig] int Cancel();
            [PreserveSig] int Close();
        }

        [ComImport, Guid("6a96ed84-7c73-4480-9938-bf5af477d426"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IPortableDeviceContent
        {
            [PreserveSig] int EnumObjects(uint dwFlags, [MarshalAs(UnmanagedType.LPWStr)] string pszParentObjectID, IntPtr pFilter, out IntPtr ppEnum);
            [PreserveSig] int Properties(out IPortableDeviceProperties ppProperties);
        }

        [ComImport, Guid("7f6d695c-03df-4439-a809-59266beee3a6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IPortableDeviceProperties
        {
            [PreserveSig] int GetSupportedProperties([MarshalAs(UnmanagedType.LPWStr)] string pszObjectID, out IntPtr ppKeys);
            [PreserveSig] int GetPropertyAttributes([MarshalAs(UnmanagedType.LPWStr)] string pszObjectID, ref PropertyKey Key, out IntPtr ppAttributes);
            [PreserveSig] int GetValues([MarshalAs(UnmanagedType.LPWStr)] string pszObjectID, IPortableDeviceKeyCollection pKeys, out IPortableDeviceValues ppValues);
        }

        [ComImport, Guid("6848f6f2-3155-4f86-b6f5-263eeeab3143"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IPortableDeviceValues
        {
            [PreserveSig] int GetCount(out uint pcelt);
            [PreserveSig] int GetAt(uint index, IntPtr pKey, IntPtr pValue);
            [PreserveSig] int SetValue(ref PropertyKey key, IntPtr pValue);
            [PreserveSig] int GetValue(ref PropertyKey key, IntPtr pValue);
            [PreserveSig] int SetStringValue(ref PropertyKey key, [MarshalAs(UnmanagedType.LPWStr)] string Value);
            [PreserveSig] int GetStringValue(ref PropertyKey key, out IntPtr pValue);
            [PreserveSig] int SetUnsignedIntegerValue(ref PropertyKey key, uint Value);
            [PreserveSig] int GetUnsignedIntegerValue(ref PropertyKey key, out uint pValue);
        }

        [ComImport, Guid("dada2357-e0ad-492e-98db-dd61c53ba353"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IPortableDeviceKeyCollection
        {
            [PreserveSig] int GetCount(out uint pcElems);
            [PreserveSig] int GetAt(uint dwIndex, ref PropertyKey pKey);
            [PreserveSig] int Add(ref PropertyKey Key);
        }
    }
}
