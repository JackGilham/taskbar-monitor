// Compiled by test-android.ps1 with Windows PowerShell 5.1 Add-Type, which supports C# 5 only.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using TaskbarMonitor;
using TaskbarMonitor.Android;

namespace AndroidTests
{
    public class FakeScanner : IUsbPhoneScanner
    {
        public List<UsbPhoneNode> Nodes = new List<UsbPhoneNode>();
        public int Calls;

        public IList<UsbPhoneNode> Scan()
        {
            Calls++;
            return new List<UsbPhoneNode>(Nodes);
        }
    }

    public class FakeAdb : IAdbServer
    {
        // Null means no server answers.
        public List<AdbTransport> Transports = new List<AdbTransport>();
        public Dictionary<string, string> Outputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, int> DelayMs = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, int> ExecCalls = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        public int ListCalls;
        readonly object sync = new object();

        public IList<AdbTransport> TryListDevices()
        {
            ListCalls++;
            return Transports == null ? null : new List<AdbTransport>(Transports);
        }

        public string Exec(string serial, string command, TimeSpan timeout)
        {
            lock (sync)
            {
                int count;
                ExecCalls.TryGetValue(serial, out count);
                ExecCalls[serial] = count + 1;
            }
            int delay;
            if (DelayMs.TryGetValue(serial, out delay))
            {
                Thread.Sleep(delay);
            }
            string output;
            if (!Outputs.TryGetValue(serial, out output))
            {
                throw new IOException("device '" + serial + "' not found");
            }
            return output;
        }

        public int Calls(string serial)
        {
            lock (sync)
            {
                int count;
                ExecCalls.TryGetValue(serial, out count);
                return count;
            }
        }
    }

    public class FakeStarter : IAdbServerStarter
    {
        public int Calls;
        public FakeAdb Adb;
        public List<AdbTransport> TransportsAfterStart;

        public bool TryStartServer()
        {
            Calls++;
            if (TransportsAfterStart == null)
            {
                return false;
            }
            Adb.Transports = TransportsAfterStart;
            return true;
        }
    }

    public class FakePortableDevices : IPortableDeviceProbe
    {
        public Dictionary<string, PortableDeviceInfo> Infos = new Dictionary<string, PortableDeviceInfo>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, int> Calls = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        readonly object sync = new object();

        public PortableDeviceInfo Read(string devicePath)
        {
            lock (sync)
            {
                int count;
                Calls.TryGetValue(devicePath, out count);
                Calls[devicePath] = count + 1;
            }
            PortableDeviceInfo info;
            if (!Infos.TryGetValue(devicePath, out info))
            {
                throw new IOException("WPD device not found");
            }
            return info;
        }
    }

    public class Harness
    {
        public FakeScanner Scanner = new FakeScanner();
        public FakeAdb Adb = new FakeAdb();
        public FakeStarter Starter = new FakeStarter();
        public FakePortableDevices Wpd = new FakePortableDevices();
        public Options Options = new Options();
        public AndroidCollectorTimings Timings = new AndroidCollectorTimings();
        public AndroidCollector Collector;
        public DateTime Now = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
        public int UpdatedEvents;

        public Harness()
        {
            Starter.Adb = Adb;
            Timings.ReadTimeout = TimeSpan.FromMilliseconds(1500);
            Timings.AdbCommandTimeout = TimeSpan.FromMilliseconds(1000);
            Options.CounterOptions = new Dictionary<string, CounterOptions>();
            Collector = new AndroidCollector(() => Options, Scanner, Adb, Starter, Wpd, Timings);
            Collector.Updated += (s, e) => UpdatedEvents++;
        }

        public IReadOnlyList<AndroidDeviceSnapshot> Cycle(double advanceSeconds)
        {
            Now = Now.AddSeconds(advanceSeconds);
            Collector.RunCycle(Now);
            return Collector.Snapshots;
        }

        public UsbPhoneNode AdbPhone(string serial, string pid, double arrivalOffsetSeconds, string model, int level, int status, long currentMicroamps)
        {
            UsbPhoneNode node = new UsbPhoneNode("USB\\VID_18D1&PID_" + pid + "\\" + serial);
            node.HasAdbInterface = true;
            node.Description = model;
            node.ArrivalUtc = Now.AddSeconds(arrivalOffsetSeconds);
            Scanner.Nodes.Add(node);
            Adb.Transports.Add(new AdbTransport(serial, "device", model.Replace(' ', '_')));
            Adb.Outputs[serial] = Fixtures.Telemetry(model, level, status, currentMicroamps);
            return node;
        }

        public UsbPhoneNode WpdPhone(string serial, string pid, double arrivalOffsetSeconds, string model, int level, uint deviceType)
        {
            UsbPhoneNode node = new UsbPhoneNode("USB\\VID_18D1&PID_" + pid + "\\" + serial);
            node.Description = model;
            node.ArrivalUtc = Now.AddSeconds(arrivalOffsetSeconds);
            string path = "\\\\?\\usb#vid_18d1&pid_" + pid.ToLowerInvariant() + "#" + serial.ToLowerInvariant() + "#{6ac27878-a6fa-4155-ba85-f98f491d4f33}";
            node.PortableDevicePaths.Add(path);
            Scanner.Nodes.Add(node);
            PortableDeviceInfo info = new PortableDeviceInfo();
            info.Model = model;
            info.PowerLevel = level;
            info.DeviceType = deviceType;
            Wpd.Infos[path] = info;
            return node;
        }

        public void Unplug(string serial)
        {
            Scanner.Nodes.RemoveAll(n => string.Equals(n.Serial, serial, StringComparison.OrdinalIgnoreCase));
            Adb.Transports.RemoveAll(t => string.Equals(t.Serial, serial, StringComparison.OrdinalIgnoreCase));
        }
    }

    public static class Fixtures
    {
        public static string Directory;

        public static string Read(string name)
        {
            return File.ReadAllText(Path.Combine(Directory, name));
        }

        public static string Telemetry(string model, int level, int status, long currentMicroamps)
        {
            return "@TM-MODEL\n" + model + "\n@TM-BATTERY\nCurrent Battery Service state:\n  AC powered: false\n  USB powered: true\n" +
                "  status: " + status + "\n  present: true\n  level: " + level + "\n  scale: 100\n" +
                "@TM-CMD-CURRENT\n" + currentMicroamps + "\n@TM-SYSFS-CURRENT\n@TM-END\n";
        }
    }

    public static class Runner
    {
        static List<string> results;
        static int failures;

        static void Check(string name, bool condition)
        {
            if (condition)
            {
                results.Add("PASS " + name);
            }
            else
            {
                failures++;
                results.Add("FAIL " + name);
            }
        }

        static string Keys(IReadOnlyList<AndroidDeviceSnapshot> list)
        {
            return string.Join(",", list.Select(s => s.Model).ToArray());
        }

        public static List<string> Run(string fixtureDirectory, out int failureCount)
        {
            results = new List<string>();
            failures = 0;
            Fixtures.Directory = fixtureDirectory;
            Parsers();
            SnapshotText();
            Ordering();
            Sources();
            Robustness();
            HistoryAndExpiry();
            Rendering();
            OptionsAndResolution();
            failureCount = failures;
            return results;
        }

        static void Parsers()
        {
            AdbBatteryReading r = AdbTelemetry.ParseTelemetry(Fixtures.Read("charging.txt"));
            Check("charging: percent", r != null && r.Percent == 64f);
            Check("charging: status", r != null && r.ChargeStatus == AndroidChargeStatus.Charging);
            Check("charging: cmd battery current preferred over sysfs", r != null && r.CurrentMicroamps == 1113750 && r.CurrentMilliamps == 1114);
            Check("charging: model", r != null && r.Model == "Pixel 7");

            r = AdbTelemetry.ParseTelemetry(Fixtures.Read("discharging.txt"));
            Check("discharging: negative current and status", r != null && r.ChargeStatus == AndroidChargeStatus.Discharging && r.CurrentMilliamps == -352);

            r = AdbTelemetry.ParseTelemetry(Fixtures.Read("plugged-not-charging.txt"));
            Check("plugged but not charging: status 4 independent of USB powered", r != null && r.ChargeStatus == AndroidChargeStatus.NotCharging && r.Percent == 80f);
            Check("plugged but not charging: zero HAL current falls back to sysfs", r != null && r.CurrentMilliamps == -12);

            r = AdbTelemetry.ParseTelemetry(Fixtures.Read("full.txt"));
            Check("full: status and level", r != null && r.ChargeStatus == AndroidChargeStatus.Full && r.Percent == 100f);

            r = AdbTelemetry.ParseTelemetry(Fixtures.Read("simulated.txt"));
            Check("simulated dump: flagged", r != null && r.Simulated);
            Check("simulated dump: level and status withheld", r != null && !r.Percent.HasValue && !r.ChargeStatus.HasValue);
            Check("simulated dump: only sysfs current is trusted", r != null && r.CurrentMilliamps == 812);

            r = AdbTelemetry.ParseTelemetry(Fixtures.Read("unsupported-current.txt"));
            Check("unsupported current: rate unavailable", r != null && !r.CurrentMicroamps.HasValue && r.Percent == 70f);

            r = AdbTelemetry.ParseTelemetry(Fixtures.Read("unknown-get-option.txt"));
            Check("older cmd battery: error text ignored, sysfs used", r != null && r.CurrentMicroamps == 640000);

            Check("truncated reply is rejected", AdbTelemetry.ParseTelemetry(Fixtures.Read("truncated.txt")) == null);
            Check("missing battery service is rejected", AdbTelemetry.ParseTelemetry(Fixtures.Read("no-battery-service.txt")) == null);
            Check("empty reply is rejected", AdbTelemetry.ParseTelemetry("") == null);

            r = AdbTelemetry.ParseTelemetry(Fixtures.Read("malformed.txt"));
            Check("malformed level: percent unavailable", r != null && !r.Percent.HasValue);
            Check("malformed current: MIN_VALUE and error text rejected", r != null && !r.CurrentMicroamps.HasValue);

            r = AdbTelemetry.ParseTelemetry(Fixtures.Read("missing-level.txt"));
            Check("missing level: percent unavailable, status kept", r != null && !r.Percent.HasValue && r.ChargeStatus == AndroidChargeStatus.Charging);

            r = AdbTelemetry.ParseTelemetry(Fixtures.Read("unknown-status.txt"));
            Check("unknown status code: status unavailable", r != null && !r.ChargeStatus.HasValue && r.Percent == 64f);

            r = AdbTelemetry.ParseTelemetry(Fixtures.Read("not-present.txt"));
            Check("battery not present: percent unavailable", r != null && !r.Percent.HasValue);

            r = AdbTelemetry.ParseTelemetry(Fixtures.Read("charging.txt").Replace("\n", "\r\n"));
            Check("CRLF output parses", r != null && r.Percent == 64f);

            List<AdbTransport> devices = AdbTelemetry.ParseDeviceList(Fixtures.Read("devices-l.txt"));
            Check("devices-l: all lines parsed", devices.Count == 7);
            Check("devices-l: state and model", devices[0].State == "device" && devices[0].Model == "Pixel 7");
            Check("devices-l: unauthorized", devices[1].State == "unauthorized");
            Check("devices-l: offline", devices[2].State == "offline");
            Check("devices-l: emulator and network transports keep their serials", devices[3].Serial == "emulator-5554" && devices[4].Serial == "192.168.1.20:5555");
            Check("devices-l: no permissions", devices[6].State == "no permissions");
        }

        static void SnapshotText()
        {
            AndroidDeviceSnapshot s = new AndroidDeviceSnapshot("k", "Pixel 8 Pro", AndroidTelemetrySource.Adb, AdbLinkState.Online, 76f, AndroidChargeStatus.Charging, 940, false, false, null);
            Check("text: illustrative label", s.ValueText == "76%  +940 mA" && s.StatusText == "Charging" && s.Model == "Pixel 8 Pro");
            s = new AndroidDeviceSnapshot("k", null, AndroidTelemetrySource.Adb, AdbLinkState.Online, 41f, AndroidChargeStatus.Discharging, -352, false, false, null);
            Check("text: discharging uses a minus sign", s.RateText == "\u2212352 mA" && s.Model == "Android device");
            s = new AndroidDeviceSnapshot("k", "P", AndroidTelemetrySource.PortableDevice, AdbLinkState.NoInterface, 55f, null, null, false, false, null);
            Check("text: basic readings mark the rate unavailable and explain why", s.ValueText == "55%  \u2014 mA" && s.StatusText == "USB debug off");
            s = new AndroidDeviceSnapshot("k", "P", AndroidTelemetrySource.PortableDevice, AdbLinkState.Unauthorized, 55f, null, null, false, false, null);
            Check("text: unauthorized is distinguished from battery state", s.StatusText == "Unauthorized");
            s = new AndroidDeviceSnapshot("k", "P", AndroidTelemetrySource.None, AdbLinkState.Offline, null, null, null, false, false, null);
            Check("text: offline", s.StatusText == "ADB offline" && s.PercentText == "\u2014%");
            s = new AndroidDeviceSnapshot("k", "P", AndroidTelemetrySource.None, AdbLinkState.Online, null, null, null, false, false, null);
            Check("text: no reading yet", s.StatusText == "No data");
            s = new AndroidDeviceSnapshot("k", "P", AndroidTelemetrySource.Adb, AdbLinkState.Online, null, null, 812, true, false, null);
            Check("text: simulated", s.StatusText == "Simulated");
            s = new AndroidDeviceSnapshot("k", "P", AndroidTelemetrySource.None, AdbLinkState.Online, null, null, null, false, true, null);
            Check("text: reconnecting", s.StatusText == "Reconnecting");
            s = new AndroidDeviceSnapshot("k", "P", AndroidTelemetrySource.None, AdbLinkState.ServerUnavailable, null, null, null, false, false, null);
            Check("text: no ADB server", s.StatusText == "No ADB");
            s = new AndroidDeviceSnapshot("k", "P", AndroidTelemetrySource.None, AdbLinkState.NoInterface, null, null, null, false, false, null);
            Check("text: identity only with debugging off says so", s.StatusText == "USB debug off");
            s = new AndroidDeviceSnapshot("k", "P", AndroidTelemetrySource.PortableDevice, AdbLinkState.Ambiguous, 60f, null, null, false, false, null);
            Check("text: ambiguous ID explains missing ADB readings", s.StatusText == "Ambiguous ID" && s.PercentText == "60%");
            s = new AndroidDeviceSnapshot("k", "P", AndroidTelemetrySource.PortableDevice, AdbLinkState.NotListed, 60f, null, null, false, false, null);
            Check("text: basic readings while ADB is not yet listed", s.StatusText == AndroidDeviceSnapshot.ChargeStatusText(null));
            s = new AndroidDeviceSnapshot("k", "P", AndroidTelemetrySource.Adb, AdbLinkState.Online, 50f, AndroidChargeStatus.Unknown, 0, false, false, null);
            Check("text: unknown status and zero rate", s.StatusText == "\u2014" && s.RateText == "0 mA");
        }

        static void Ordering()
        {
            Harness h = new Harness();
            Check("zero phones: no graphs", h.Cycle(0).Count == 0);
            Check("zero phones: ADB server not contacted", h.Adb.ListCalls == 0);

            h = new Harness();
            // Scan order differs from arrival order; startup must follow Windows' arrival times.
            h.AdbPhone("SERIAL3", "4EE7", -30, "Phone C", 30, 2, 500000);
            h.AdbPhone("SERIAL1", "4EE7", -50, "Phone A", 10, 2, 500000);
            h.AdbPhone("SERIAL6", "4EE7", 0, "Phone F", 60, 2, 500000);
            h.AdbPhone("SERIAL2", "4EE7", -40, "Phone B", 20, 2, 500000);
            h.AdbPhone("SERIAL5", "4EE7", -10, "Phone E", 50, 2, 500000);
            h.AdbPhone("SERIAL4", "4EE7", -20, "Phone D", 40, 2, 500000);
            IReadOnlyList<AndroidDeviceSnapshot> list = h.Cycle(0);
            Check("six phones: oldest five, oldest first", Keys(list) == "Phone A,Phone B,Phone C,Phone D,Phone E");
            Check("six phones: each graph has its own reading", list[0].Percent == 10f && list[4].Percent == 50f);
            Check("six phones: the hidden sixth phone is not polled", h.Adb.Calls("SERIAL6") == 0 && h.Adb.Calls("SERIAL1") == 1);

            h.Unplug("SERIAL2");
            list = h.Cycle(5);
            Check("unplug: slot kept while reconnecting", Keys(list) == "Phone A,Phone B,Phone C,Phone D,Phone E" && list[1].Reconnecting && !list[1].Percent.HasValue);
            list = h.Cycle(10);
            Check("unplug: oldest hidden phone promoted after the grace period", Keys(list) == "Phone A,Phone C,Phone D,Phone E,Phone F");

            h.AdbPhone("SERIAL2", "4EE7", 0, "Phone B", 22, 2, 500000);
            list = h.Cycle(5);
            Check("replug: enters as newest, beyond the cap", Keys(list) == "Phone A,Phone C,Phone D,Phone E,Phone F");
            h.Unplug("SERIAL1");
            h.Cycle(5);
            list = h.Cycle(10);
            Check("replug: shown last once a slot frees", Keys(list) == "Phone C,Phone D,Phone E,Phone F,Phone B");

            // Emulator and network transports never produce graphs.
            h = new Harness();
            h.Adb.Transports.Add(new AdbTransport("emulator-5554", "device", "sdk_gphone64"));
            h.Adb.Transports.Add(new AdbTransport("192.168.1.20:5555", "device", "Pixel_8_Pro"));
            h.Adb.Outputs["emulator-5554"] = Fixtures.Read("charging.txt");
            Check("emulator/network only: no graphs", h.Cycle(0).Count == 0 && h.Adb.Calls("emulator-5554") == 0);
            UsbPhoneNode usb = new UsbPhoneNode("USB\\VID_18D1&PID_4EE7\\USBSERIAL");
            usb.HasAdbInterface = true;
            usb.Description = "Pixel 7";
            h.Scanner.Nodes.Add(usb);
            h.Adb.Transports.Add(new AdbTransport("adb-USBSERIAL-AbCdEf._adb-tls-connect._tcp", "device", "Pixel_7"));
            list = h.Cycle(5);
            Check("wireless transport does not stand in for the USB phone", list.Count == 1 && list[0].AdbState == AdbLinkState.NotListed && list[0].Source == AndroidTelemetrySource.None);
            Check("wireless transport is never queried", h.Adb.ExecCalls.Count == 0);
        }

        static void Sources()
        {
            Harness h = new Harness();
            h.AdbPhone("PIXEL7", "4EE7", -5, "Pixel 7", 64, 2, 1113750);
            IReadOnlyList<AndroidDeviceSnapshot> list = h.Cycle(0);
            Check("ADB: all four readings", list.Count == 1 && list[0].Model == "Pixel 7" && list[0].Percent == 64f && list[0].StatusText == "Charging" && list[0].RateText == "+1114 mA" && list[0].Source == AndroidTelemetrySource.Adb);

            // USB mode change: the phone re-enumerates with a new product ID and no ADB interface.
            h.Unplug("PIXEL7");
            list = h.Cycle(2);
            Check("mode change: readings clear while re-enumerating", list.Count == 1 && list[0].Reconnecting && !list[0].Percent.HasValue && !list[0].CurrentMilliamps.HasValue);
            h.WpdPhone("PIXEL7", "4EE1", 0, "Pixel 7", 63, PortableDeviceInfo.TypeGeneric);
            list = h.Cycle(2);
            Check("mode change: same graph, basic readings, no duplicate", list.Count == 1 && list[0].Source == AndroidTelemetrySource.PortableDevice && list[0].Percent == 63f && list[0].StatusText == "USB debug off" && !list[0].CurrentMilliamps.HasValue && !list[0].ChargeStatus.HasValue);

            // Authorization delay with MTP available, then authorized.
            h = new Harness();
            UsbPhoneNode node = h.WpdPhone("PIXEL8", "4EE2", -5, "Pixel 8 Pro", 41, PortableDeviceInfo.TypePhone);
            node.HasAdbInterface = true;
            h.Adb.Transports.Add(new AdbTransport("PIXEL8", "unauthorized", null));
            list = h.Cycle(0);
            Check("unauthorized: WPD fallback with status", list.Count == 1 && list[0].Percent == 41f && list[0].StatusText == "Unauthorized" && list[0].RateText == "\u2014 mA");
            h.Adb.Transports[0] = new AdbTransport("PIXEL8", "device", "Pixel_8_Pro");
            h.Adb.Outputs["PIXEL8"] = Fixtures.Telemetry("Pixel 8 Pro", 42, 2, 940000);
            list = h.Cycle(5);
            Check("authorized: switches to full readings in place", list.Count == 1 && list[0].Source == AndroidTelemetrySource.Adb && list[0].ValueText == "42%  +940 mA");

            // Missing ADB: no server and no adb.exe.
            h = new Harness();
            node = h.WpdPhone("PIXEL9", "4EE2", -5, "Pixel 9", 77, PortableDeviceInfo.TypeGeneric);
            node.HasAdbInterface = true;
            h.Adb.Transports = null;
            list = h.Cycle(0);
            Check("missing ADB: basic readings", list.Count == 1 && list[0].AdbState == AdbLinkState.ServerUnavailable && list[0].Percent == 77f && list[0].StatusText == "No ADB");
            h.Cycle(5);
            Check("missing ADB: server start attempts back off", h.Starter.Calls == 1);
            h.Starter.TransportsAfterStart = new List<AdbTransport> { new AdbTransport("PIXEL9", "device", "Pixel_9") };
            h.Adb.Outputs["PIXEL9"] = Fixtures.Telemetry("Pixel 9", 78, 3, -200000);
            list = h.Cycle(60);
            Check("missing ADB: a started server gives full readings", h.Starter.Calls == 2 && list[0].Source == AndroidTelemetrySource.Adb && list[0].StatusText == "Discharging");

            // Identity only: ADB interface but no server and no WPD.
            h = new Harness();
            UsbPhoneNode bare = new UsbPhoneNode("USB\\VID_18D1&PID_4EE7\\BARE1");
            bare.HasAdbInterface = true;
            bare.Description = "Pixel 6a";
            h.Scanner.Nodes.Add(bare);
            h.Adb.Transports = null;
            list = h.Cycle(0);
            Check("identity only: model from USB, readings unavailable", list.Count == 1 && list[0].Model == "Pixel 6a" && list[0].StatusText == "No ADB" && list[0].ValueText == "\u2014%  \u2014 mA");

            // WPD-only devices must look like phones before they take a slot.
            h = new Harness();
            h.WpdPhone("CAMERA1", "0001", -10, "EOS R6", 90, PortableDeviceInfo.TypeCamera);
            h.WpdPhone("PHONE1", "4EE1", -5, "Pixel 7a", 33, PortableDeviceInfo.TypeGeneric);
            list = h.Cycle(0);
            Check("WPD-only: camera excluded, phone shown in its first cycle", Keys(list) == "Pixel 7a" && list[0].Percent == 33f);
            h.Cycle(5);
            Check("WPD-only: camera is not read again once classified", h.Wpd.Calls.Values.Min() == 1);

            // Serial conflicts.
            h = new Harness();
            UsbPhoneNode a = new UsbPhoneNode("USB\\VID_18D1&PID_4EE7\\0123456789ABCDEF");
            a.HasAdbInterface = true;
            UsbPhoneNode b = new UsbPhoneNode("USB\\VID_2717&PID_FF48\\0123456789ABCDEF");
            b.HasAdbInterface = true;
            h.Scanner.Nodes.Add(a);
            h.Scanner.Nodes.Add(b);
            h.Adb.Transports.Add(new AdbTransport("0123456789ABCDEF", "device", "X"));
            h.Adb.Outputs["0123456789ABCDEF"] = Fixtures.Read("charging.txt");
            list = h.Cycle(0);
            Check("shared serial: two graphs, ADB withheld from both", list.Count == 2 && list.All(s => s.AdbState == AdbLinkState.Ambiguous && s.StatusText == "Ambiguous ID") && h.Adb.ExecCalls.Count == 0);

            h = new Harness();
            UsbPhoneNode m1 = h.WpdPhone("SAMESERIAL", "4EE1", -5, "Pixel 7", 50, PortableDeviceInfo.TypeGeneric);
            m1.HasAdbInterface = true;
            UsbPhoneNode m2 = h.WpdPhone("SAMESERIAL", "4EE2", -1, "Pixel 7", 51, PortableDeviceInfo.TypeGeneric);
            m2.HasAdbInterface = true;
            list = h.Cycle(0);
            Check("same vendor and serial twice: one graph, no readings attributed", list.Count == 1 && list[0].Source == AndroidTelemetrySource.None && h.Wpd.Calls.Count == 0);

            UsbPhoneNode noSerial = new UsbPhoneNode("USB\\VID_18D1&PID_4EE7\\5&1A2B3C4D&0&2");
            Check("Windows-generated instance id has no serial", noSerial.Serial == null && noSerial.PhysicalKey == "USB\\VID_18D1&PID_4EE7\\5&1A2B3C4D&0&2");
            Check("physical key ignores the product id", new UsbPhoneNode("USB\\VID_18D1&PID_4EE1\\abc123").PhysicalKey == new UsbPhoneNode("USB\\VID_18D1&PID_4EE7\\ABC123").PhysicalKey);
        }

        static void Robustness()
        {
            // One blocked read must not delay the cycle or another phone, and must not be restarted while blocked.
            Harness h = new Harness();
            h.Timings.ReadTimeout = TimeSpan.FromMilliseconds(300);
            h.AdbPhone("SLOW", "4EE7", -10, "Slow phone", 10, 2, 100000);
            h.AdbPhone("FAST", "4EE7", -5, "Fast phone", 90, 3, -100000);
            h.Adb.DelayMs["SLOW"] = 2500;
            Stopwatch watch = Stopwatch.StartNew();
            IReadOnlyList<AndroidDeviceSnapshot> list = h.Cycle(0);
            long elapsed = watch.ElapsedMilliseconds;
            Check("blocked read: cycle bounded by the read timeout", elapsed < 1500);
            Check("blocked read: other phone still updated", list[1].Percent == 90f && !list[0].Percent.HasValue);
            h.Cycle(5);
            Check("blocked read: not started again while blocked", h.Adb.Calls("SLOW") == 1 && h.Adb.Calls("FAST") == 2);

            // A late ADB result must not appear after the phone has switched source.
            h.Adb.Transports.RemoveAll(t => t.Serial == "SLOW");
            h.Adb.Transports.Add(new AdbTransport("SLOW", "unauthorized", null));
            Thread.Sleep(2700);
            list = h.Cycle(5);
            Check("late result after source change is discarded", !list[0].Percent.HasValue && !list[0].ChargeStatus.HasValue && list[0].StatusText == "Unauthorized");

            // Results follow serials, not list order or transport ids, across a server restart.
            h = new Harness();
            h.AdbPhone("AAA", "4EE7", -10, "Phone A", 11, 2, 1000);
            h.AdbPhone("BBB", "4EE7", -5, "Phone B", 22, 2, 1000);
            h.Cycle(0);
            h.Adb.Transports.Reverse();
            list = h.Cycle(5);
            Check("server restart: readings stay with their phones", list[0].Model == "Phone A" && list[0].Percent == 11f && list[1].Percent == 22f);

            // A truncated reply (unplug mid-read) keeps the last good reading rather than a partial one.
            h.Adb.Outputs["AAA"] = Fixtures.Read("truncated.txt");
            list = h.Cycle(5);
            Check("truncated reply: last complete reading kept", list[0].Percent == 11f);

            // A device error during a read is contained.
            h.Adb.Outputs.Remove("BBB");
            list = h.Cycle(5);
            Check("read error: contained, graph kept", list.Count == 2 && list[1].Percent == 22f);

            // Scanner failure is surfaced to the worker loop, which logs and continues.
            Harness disabled = new Harness();
            disabled.AdbPhone("AAA", "4EE7", -10, "Phone A", 11, 2, 1000);
            disabled.Cycle(0);
            disabled.Options.AndroidGraphsEnabled = false;
            int scans = disabled.Scanner.Calls;
            list = disabled.Cycle(5);
            Check("disabled: graphs removed and nothing polled", list.Count == 0 && disabled.Scanner.Calls == scans);
        }

        static void HistoryAndExpiry()
        {
            Harness h = new Harness();
            h.AdbPhone("AAA", "4EE7", -10, "Phone A", 50, 2, 1000);
            IReadOnlyList<AndroidDeviceSnapshot> list = h.Cycle(0);
            Check("history: first point straight away", list[0].History.Count == 1 && list[0].History[0] == 50f);
            for (int i = 0; i < 12; i++)
            {
                list = h.Cycle(5);
            }
            Check("history: one point per interval", list[0].History.Count == 3);

            h.Adb.Outputs.Remove("AAA");
            list = h.Cycle(10);
            Check("expiry: recent reading still shown", list[0].Percent == 50f);
            list = h.Cycle(15);
            Check("expiry: stale reading cleared", !list[0].Percent.HasValue && list[0].StatusText == "No data");
            list = h.Cycle(30);
            Check("history: a gap is recorded while unavailable", list[0].History.Any(v => !v.HasValue));

            h = new Harness();
            h.Timings.HistoryCapacity = 4;
            h.AdbPhone("AAA", "4EE7", -10, "Phone A", 50, 2, 1000);
            for (int i = 0; i < 10; i++)
            {
                list = h.Cycle(30);
            }
            Check("history: capacity is bounded", list[0].History.Count == 4);
            Check("snapshots: updated event raised per cycle", h.UpdatedEvents == 10);
        }

        static void Rendering()
        {
            Check("fit: five-phone cap when width unknown", AndroidGraphRenderer.FittingCount(6, 70, null) == 5);
            Check("fit: oldest graphs that fit", AndroidGraphRenderer.FittingCount(3, 70, 160) == 2);
            Check("fit: none when no room", AndroidGraphRenderer.FittingCount(3, 70, 0) == 0);

            GraphTheme theme = GraphTheme.DefaultDarkTheme();
            using (Font value = new Font(theme.CurrentValueFont, theme.CurrentValueSize, theme.CurrentValueFontStyle))
            using (Font title = new Font(theme.TitleFont, theme.TitleSize, theme.TitleFontStyle))
            {
                int normal = Measure(96, value, 40);
                int high = Measure(144, value, 40);
                Check("measure: fits the widest label and at least HistorySize", normal >= 40);
                Check("measure: scales with DPI", high > normal);
                Check("measure: every label fits at 96 and 144 DPI", WidestLabel(96, value) <= normal && WidestLabel(144, value) <= high);
                Check("measure: a large theme font is not clipped", WidestLabel(96, new Font(value.FontFamily, value.Size * 2, value.Style)) <= Measure(96, new Font(value.FontFamily, value.Size * 2, value.Style), 40));

                List<float?> history = new List<float?>();
                for (int i = 0; i < 200; i++)
                {
                    history.Add(i % 37 == 0 ? (float?)null : 20f + i % 60);
                }
                AndroidDeviceSnapshot[] cases =
                {
                    new AndroidDeviceSnapshot("a", "Galaxy Z Fold6 Special Edition", AndroidTelemetrySource.Adb, AdbLinkState.Online, 100f, AndroidChargeStatus.Full, -8888, false, false, history),
                    new AndroidDeviceSnapshot("b", "Pixel", AndroidTelemetrySource.None, AdbLinkState.Offline, null, null, null, false, false, null),
                    new AndroidDeviceSnapshot("c", "Pixel", AndroidTelemetrySource.PortableDevice, AdbLinkState.NoInterface, 5f, null, null, false, false, new float?[] { 5f })
                };
                using (Bitmap bitmap = new Bitmap(400, 46))
                using (Graphics graphics = Graphics.FromImage(bitmap))
                {
                    graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.SingleBitPerPixelGridFit;
                    int plot = AndroidGraphRenderer.MeasurePlotWidth(graphics, value, 40);
                    bool ok = true;
                    try
                    {
                        foreach (AndroidDeviceSnapshot snapshot in cases)
                        {
                            AndroidGraphRenderer.Draw(graphics, 0, 0, plot, 46, snapshot, theme, value, title, false);
                            AndroidGraphRenderer.Draw(graphics, 0, 0, plot, 46, snapshot, theme, value, title, true);
                        }
                    }
                    catch (Exception)
                    {
                        ok = false;
                    }
                    Check("draw: gaps, single samples and missing readings render", ok);
                    bool outside = false;
                    for (int x = AndroidGraphRenderer.SlotWidth(plot); x < 400; x++)
                    {
                        for (int y = 0; y < 46; y++)
                        {
                            if (bitmap.GetPixel(x, y).A != 0)
                            {
                                outside = true;
                            }
                        }
                    }
                    Check("draw: stays within its slot", !outside);
                    string fitted = AndroidGraphRenderer.Fit(graphics, "Galaxy Z Fold6 Special Edition", title, plot);
                    Check("draw: long model shortened with an ellipsis", fitted.EndsWith("\u2026") && graphics.MeasureString(fitted, title).Width <= plot);
                }
            }

            MethodInfo available = typeof(TaskbarManager).GetMethod("AvailableControlWidth", BindingFlags.NonPublic | BindingFlags.Static);
            Check("taskbar width: right-aligned control keeps to its half beside the tray", (int)available.Invoke(null, new object[] { new Rectangle(0, 0, 2560, 48), new Rectangle(0, 0, 300, 48), MonitorOptions.DisplayPosition.RIGHT }) == 980);
            Check("taskbar width: left-aligned control keeps to its half", (int)available.Invoke(null, new object[] { new Rectangle(0, 0, 1920, 48), new Rectangle(0, 0, 300, 48), MonitorOptions.DisplayPosition.LEFT }) == 960);
            Check("taskbar width: unknown taskbar size is unbounded", (int)available.Invoke(null, new object[] { Rectangle.Empty, Rectangle.Empty, MonitorOptions.DisplayPosition.RIGHT }) < 0);
        }

        static float WidestLabel(float dpi, Font font)
        {
            using (Bitmap bitmap = new Bitmap(10, 10))
            {
                bitmap.SetResolution(dpi, dpi);
                using (Graphics graphics = Graphics.FromImage(bitmap))
                {
                    graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.SingleBitPerPixelGridFit;
                    float widest = 0;
                    foreach (string text in AndroidDeviceSnapshot.WidestTexts)
                    {
                        widest = Math.Max(widest, graphics.MeasureString(text, font).Width);
                    }
                    return widest;
                }
            }
        }

        static int Measure(float dpi, Font font, int historySize)
        {
            using (Bitmap bitmap = new Bitmap(10, 10))
            {
                bitmap.SetResolution(dpi, dpi);
                using (Graphics graphics = Graphics.FromImage(bitmap))
                {
                    graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.SingleBitPerPixelGridFit;
                    return AndroidGraphRenderer.MeasurePlotWidth(graphics, font, historySize);
                }
            }
        }

        static void OptionsAndResolution()
        {
            Options defaults = new Options();
            Check("options: enabled by default with automatic adb discovery", defaults.AndroidGraphsEnabled && defaults.AdbPath == "");
            Options legacy = Newtonsoft.Json.JsonConvert.DeserializeObject<Options>("{\"OptionsVersion\":6,\"HistorySize\":40}");
            Check("options: settings without the new fields get safe defaults", legacy.AndroidGraphsEnabled && legacy.AdbPath == "");
            Options source = new Options();
            source.CounterOptions = new Dictionary<string, CounterOptions>();
            source.AndroidGraphsEnabled = false;
            source.AdbPath = "C:\\sdk\\platform-tools\\adb.exe";
            Options copy = new Options();
            source.CopyTo(copy);
            Check("options: settings dialog copy keeps the Android fields", !copy.AndroidGraphsEnabled && copy.AdbPath == source.AdbPath);

            Check("adb path: a configured path that does not exist is not replaced by another adb", AdbExecutableStarter.Resolve("C:\\definitely-missing\\adb.exe") == null);
            Check("adb path: a configured relative path is rejected", AdbExecutableStarter.Resolve("adb.exe") == null);
            string temp = Path.Combine(Path.GetTempPath(), "tm-android-test-" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(temp);
            try
            {
                string notAdb = Path.Combine(temp, "fastboot.exe");
                File.WriteAllText(notAdb, "");
                Check("adb path: only a file named adb.exe is accepted", AdbExecutableStarter.Resolve(notAdb) == null);
                string fakeAdb = Path.Combine(temp, "adb.exe");
                File.WriteAllText(fakeAdb, "");
                Check("adb path: configured adb.exe is used", string.Equals(AdbExecutableStarter.Resolve(fakeAdb), fakeAdb, StringComparison.OrdinalIgnoreCase));
            }
            finally
            {
                System.IO.Directory.Delete(temp, true);
            }
        }
    }
}
