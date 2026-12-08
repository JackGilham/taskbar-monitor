// Compiled by test-android.ps1 with Windows PowerShell 5.1 Add-Type, which supports C# 5 only.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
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
        public bool Fail;
        // Runs at the start of each scan with the running call count, for example to fail one scan.
        public Action<int> OnScan;

        public IList<UsbPhoneNode> Scan()
        {
            Calls++;
            Action<int> hook = OnScan;
            if (hook != null)
            {
                hook(Calls);
            }
            if (Fail)
            {
                throw new InvalidOperationException("CM_Get_Device_Interface_List failed");
            }
            return new List<UsbPhoneNode>(Nodes);
        }
    }

    public class FakeAdb : IAdbServer
    {
        // Null means no device list; UnavailableState says why.
        public List<AdbTransport> Transports = new List<AdbTransport>();
        public AdbServerState UnavailableState = AdbServerState.NotRunning;
        public Dictionary<string, string> Outputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, int> DelayMs = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, int> ExecCalls = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        public int ListCalls;
        readonly object sync = new object();

        public AdbDeviceList ListDevices()
        {
            ListCalls++;
            List<AdbTransport> current = Transports;
            return current == null
                ? new AdbDeviceList(UnavailableState, null)
                : new AdbDeviceList(AdbServerState.Listed, new List<AdbTransport>(current));
        }

        // Runs at the start of Exec on the read's worker thread, for example to swap the USB devices.
        public Action<string> OnExec;

        public string Exec(string serial, string command, TimeSpan timeout)
        {
            lock (sync)
            {
                int count;
                ExecCalls.TryGetValue(serial, out count);
                ExecCalls[serial] = count + 1;
            }
            Action<string> hook = OnExec;
            if (hook != null)
            {
                hook(serial);
            }
            int delay;
            if (DelayMs.TryGetValue(serial, out delay))
            {
                Thread.Sleep(delay);
            }
            ManualResetEvent gate;
            if (Gates.TryGetValue(serial, out gate))
            {
                gate.WaitOne(5000);
            }
            string output;
            if (!Outputs.TryGetValue(serial, out output))
            {
                throw new IOException("device '" + serial + "' not found");
            }
            lock (sync)
            {
                int count;
                completed.TryGetValue(serial, out count);
                completed[serial] = count + 1;
            }
            return output;
        }

        // A read for a gated serial blocks until the test sets the gate.
        public Dictionary<string, ManualResetEvent> Gates = new Dictionary<string, ManualResetEvent>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, int> completed = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        public bool WaitForCompleted(string serial, int count)
        {
            Stopwatch watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < 3000)
            {
                lock (sync)
                {
                    int done;
                    completed.TryGetValue(serial, out done);
                    if (done >= count)
                    {
                        return true;
                    }
                }
                Thread.Sleep(10);
            }
            return false;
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
        int calls;
        public FakeAdb Adb;
        public List<AdbTransport> TransportsAfterStart;

        public int Calls
        {
            get { return Thread.VolatileRead(ref calls); }
        }

        // Called on a background task by the collector.
        public bool TryStartServer()
        {
            bool started = false;
            if (TransportsAfterStart != null)
            {
                Adb.Transports = TransportsAfterStart;
                started = true;
            }
            Interlocked.Increment(ref calls);
            return started;
        }

        public bool WaitForCalls(int count)
        {
            Stopwatch watch = Stopwatch.StartNew();
            while (Calls < count && watch.ElapsedMilliseconds < 3000)
            {
                Thread.Sleep(10);
            }
            return Calls >= count;
        }
    }

    /// <summary>A loopback server speaking enough of the ADB smart-socket protocol for the client.</summary>
    public class FakeAdbSocketServer : IDisposable
    {
        readonly TcpListener listener;
        readonly Thread thread;
        volatile bool stopping;
        public volatile string DeviceList = "";
        public volatile bool FailList;
        public Dictionary<string, string> Outputs = new Dictionary<string, string>(StringComparer.Ordinal);

        public FakeAdbSocketServer(int port)
        {
            listener = new TcpListener(IPAddress.Loopback, port);
            listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            listener.Start();
            thread = new Thread(Serve);
            thread.IsBackground = true;
            thread.Start();
        }

        public int Port
        {
            get { return ((IPEndPoint)listener.LocalEndpoint).Port; }
        }

        void Serve()
        {
            while (!stopping)
            {
                Socket client;
                try
                {
                    client = listener.AcceptSocket();
                }
                catch (SocketException)
                {
                    return;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch (InvalidOperationException)
                {
                    return;
                }
                using (client)
                {
                    try
                    {
                        Handle(client);
                    }
                    catch (SocketException)
                    {
                    }
                    catch (IOException)
                    {
                    }
                }
            }
        }

        void Handle(Socket client)
        {
            string request = ReadRequest(client);
            if (request == "host:devices-l")
            {
                Send(client, FailList ? "FAIL" + Framed("server busy") : "OKAY" + Framed(DeviceList));
                return;
            }
            if (request.StartsWith("host:transport:", StringComparison.Ordinal))
            {
                string serial = request.Substring("host:transport:".Length);
                string output;
                lock (Outputs)
                {
                    Outputs.TryGetValue(serial, out output);
                }
                if (output == null)
                {
                    Send(client, "FAIL" + Framed("device '" + serial + "' not found"));
                    return;
                }
                Send(client, "OKAY");
                if (!ReadRequest(client).StartsWith("exec:", StringComparison.Ordinal))
                {
                    Send(client, "FAIL" + Framed("unsupported"));
                    return;
                }
                // Closing the connection ends the command's output.
                Send(client, "OKAY" + output);
                client.Shutdown(SocketShutdown.Send);
                return;
            }
            Send(client, "FAIL" + Framed("unknown host service"));
        }

        static string Framed(string payload)
        {
            return System.Text.Encoding.UTF8.GetByteCount(payload).ToString("x4") + payload;
        }

        static string ReadRequest(Socket socket)
        {
            int length = Convert.ToInt32(System.Text.Encoding.ASCII.GetString(ReadExactly(socket, 4)), 16);
            return System.Text.Encoding.UTF8.GetString(ReadExactly(socket, length));
        }

        static byte[] ReadExactly(Socket socket, int count)
        {
            byte[] buffer = new byte[count];
            int read = 0;
            while (read < count)
            {
                int received = socket.Receive(buffer, read, count - read, SocketFlags.None);
                if (received == 0)
                {
                    throw new IOException("client closed");
                }
                read += received;
            }
            return buffer;
        }

        static void Send(Socket socket, string text)
        {
            socket.Send(System.Text.Encoding.UTF8.GetBytes(text));
        }

        public static int FreePort()
        {
            TcpListener probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            return port;
        }

        public void Dispose()
        {
            stopping = true;
            listener.Stop();
            thread.Join(2000);
        }
    }

    public class FakePortableDevices : IPortableDeviceProbe
    {
        public Dictionary<string, PortableDeviceInfo> Infos = new Dictionary<string, PortableDeviceInfo>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, int> Calls = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        readonly object sync = new object();

        // Runs at the start of Read on the read's worker thread, for example to reconnect the USB device.
        public Action<string> OnRead;

        public PortableDeviceInfo Read(string devicePath)
        {
            lock (sync)
            {
                int count;
                Calls.TryGetValue(devicePath, out count);
                Calls[devicePath] = count + 1;
            }
            Action<string> hook = OnRead;
            if (hook != null)
            {
                hook(devicePath);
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

        // Each model stands for one phone in these tests, so each model gets a boot ID of its own.
        public static string Telemetry(string model, int level, int status, long currentMicroamps)
        {
            return Telemetry(model, level, status, currentMicroamps, BootIdFor(model));
        }

        public static string Telemetry(string model, int level, int status, long currentMicroamps, string bootId)
        {
            return "@TM-MODEL\n" + model + "\n@TM-BATTERY\nCurrent Battery Service state:\n  AC powered: false\n  USB powered: true\n" +
                "  status: " + status + "\n  present: true\n  level: " + level + "\n  scale: 100\n" +
                "@TM-CMD-CURRENT\n" + currentMicroamps + "\n@TM-SYSFS-CURRENT\n@TM-BOOT\n" + bootId + "\n@TM-END\n";
        }

        public static string BootIdFor(string model)
        {
            byte[] bytes = new byte[16];
            byte[] text = System.Text.Encoding.UTF8.GetBytes(model);
            for (int i = 0; i < text.Length; i++)
            {
                bytes[i % 16] ^= (byte)(text[i] + i);
            }
            return new Guid(bytes).ToString("D");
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
            AdbProtocol();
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

            r = AdbTelemetry.ParseTelemetry(Fixtures.Telemetry("Pixel 7", 64, 2, long.MinValue)
                .Replace("@TM-SYSFS-CURRENT\n", "@TM-SYSFS-CURRENT\n" + long.MinValue + "\n"));
            Check("current at the 64-bit minimum: rejected without losing the reading", r != null && r.Percent == 64f && r.ChargeStatus == AndroidChargeStatus.Charging && !r.CurrentMicroamps.HasValue);

            r = AdbTelemetry.ParseTelemetry(Fixtures.Telemetry("Pixel 7", 64, 2, 9999499));
            Check("rate: the largest four-digit charge rate is accepted", r != null && r.CurrentMilliamps == 9999);
            r = AdbTelemetry.ParseTelemetry(Fixtures.Telemetry("Pixel 7", 64, 3, -9999499));
            Check("rate: the largest four-digit discharge rate is accepted", r != null && r.CurrentMilliamps == -9999);
            r = AdbTelemetry.ParseTelemetry(Fixtures.Telemetry("Pixel 7", 64, 2, 9999500));
            Check("rate: a rate that rounds to five digits is rejected without losing the reading", r != null && !r.CurrentMicroamps.HasValue && r.Percent == 64f && r.ChargeStatus == AndroidChargeStatus.Charging);
            r = AdbTelemetry.ParseTelemetry(Fixtures.Telemetry("Pixel 7", 64, 3, -12000000));
            Check("rate: a five-digit discharge rate is rejected", r != null && !r.CurrentMicroamps.HasValue);

            r = AdbTelemetry.ParseTelemetry(Fixtures.Telemetry("Pixel 7", 64, 2, 1000, "0F1E2D3C-4B5A-6978-8796-A5B4C3D2E1F0"));
            Check("boot ID: read and normalised", r != null && r.BootId == "0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0");
            r = AdbTelemetry.ParseTelemetry(Fixtures.Read("charging.txt"));
            Check("boot ID: absent from older output without losing the reading", r != null && r.BootId == null && r.Percent == 64f);
            r = AdbTelemetry.ParseTelemetry(Fixtures.Telemetry("Pixel 7", 64, 2, 1000, "cat: /proc/sys/kernel/random/boot_id: Permission denied"));
            Check("boot ID: error text is not an ID", r != null && r.BootId == null && r.Percent == 64f);
            Check("telemetry command reads the boot ID", AdbTelemetry.TelemetryCommand.Contains("cat /proc/sys/kernel/random/boot_id"));

            Check("transport names: emulator, network and wireless are never USB",
                AdbTransport.IsNonUsbName("emulator-5554") && AdbTransport.IsNonUsbName("192.168.1.20:5555")
                && AdbTransport.IsNonUsbName("adb-SERIAL-AbCdEf._adb-tls-connect._tcp") && !AdbTransport.IsNonUsbName("2A111FDH200ABC"));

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
            s = new AndroidDeviceSnapshot("k", "P", AndroidTelemetrySource.None, AdbLinkState.NotListed, null, null, null, false, false, null);
            Check("text: no reading yet", s.StatusText == "No data");
            s = new AndroidDeviceSnapshot("k", "P", AndroidTelemetrySource.None, AdbLinkState.Online, null, null, null, false, false, null);
            Check("text: listed by ADB but the read failed", s.StatusText == "ADB error");
            s = new AndroidDeviceSnapshot("k", "P", AndroidTelemetrySource.PortableDevice, AdbLinkState.Online, 70f, null, null, false, false, null);
            Check("text: WPD fallback while ADB reads fail", s.StatusText == "ADB error" && s.PercentText == "70%" && !s.CurrentMilliamps.HasValue);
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

            // A USB serial spelled like an emulator transport must not pick up the emulator's battery.
            h = new Harness();
            UsbPhoneNode lookalike = new UsbPhoneNode("USB\\VID_18D1&PID_4EE7\\emulator-5554");
            lookalike.HasAdbInterface = true;
            lookalike.Description = "Pixel 7";
            h.Scanner.Nodes.Add(lookalike);
            h.Adb.Transports.Add(new AdbTransport("emulator-5554", "device", "sdk_gphone64"));
            h.Adb.Outputs["emulator-5554"] = Fixtures.Read("charging.txt");
            list = h.Cycle(0);
            Check("USB serial named like an emulator: no emulator readings attributed", list.Count == 1 && list[0].AdbState == AdbLinkState.Ambiguous && list[0].Source == AndroidTelemetrySource.None && h.Adb.ExecCalls.Count == 0);

            // A phone back after the grace period is a new connection, even if no scan saw it missing at the deadline.
            h = new Harness();
            h.Timings.HistoryInterval = TimeSpan.FromSeconds(1);
            h.AdbPhone("OLD", "4EE7", -20, "Phone A", 40, 2, 500000);
            h.AdbPhone("MID", "4EE7", -10, "Phone B", 50, 2, 500000);
            h.Cycle(0);
            h.Unplug("OLD");
            h.Cycle(1);
            h.AdbPhone("OLD", "4EE7", 13, "Phone A", 41, 2, 500000);
            list = h.Cycle(13);
            Check("replug after the grace period: newest, with a fresh history", Keys(list) == "Phone B,Phone A" && list[1].History.Count == 1 && list[1].Percent == 41f);
        }

        static void Sources()
        {
            Harness h = new Harness();
            h.AdbPhone("PIXEL7", "4EE7", -5, "Pixel 7", 64, 2, 1113750);
            IReadOnlyList<AndroidDeviceSnapshot> list = h.Cycle(0);
            Check("ADB: all four readings", list.Count == 1 && list[0].Model == "Pixel 7" && list[0].Percent == 64f && list[0].StatusText == "Charging" && list[0].RateText == "+1114 mA" && list[0].Source == AndroidTelemetrySource.Adb);

            // USB debugging turned off: the phone re-enumerates with a new product ID and no ADB interface, so
            // nothing can show that it is the same phone. It keeps its place, then starts a fresh history.
            h.AdbPhone("LATER", "4EE7", 0, "Phone L", 50, 2, 500000);
            h.Unplug("PIXEL7");
            list = h.Cycle(2);
            Check("mode change: readings clear while re-enumerating", list.Count == 2 && list[0].Reconnecting && !list[0].Percent.HasValue && !list[0].CurrentMilliamps.HasValue);
            h.WpdPhone("PIXEL7", "4EE1", 0, "Pixel 7", 63, PortableDeviceInfo.TypeGeneric);
            list = h.Cycle(2);
            Check("debugging off: nothing attributed until the phone is confirmed", Keys(list) == "Pixel 7,Phone L" && list[0].Reconnecting && !list[0].Percent.HasValue && h.Wpd.Calls.Count == 0);
            list = h.Cycle(15);
            Check("debugging off: unconfirmed, so same place, basic readings and a fresh history", Keys(list) == "Pixel 7,Phone L" && !list[0].Reconnecting && list[0].Source == AndroidTelemetrySource.PortableDevice && list[0].Percent == 63f && list[0].StatusText == "USB debug off" && !list[0].CurrentMilliamps.HasValue && !list[0].ChargeStatus.HasValue && !list[0].History.Any(v => v == 64f));

            // USB mode change with debugging on: the same boot ID shows it is the same phone, so the graph keeps
            // its place and its history. ADB may list the phone a poll after Windows does.
            h = new Harness();
            h.Timings.HistoryInterval = TimeSpan.FromSeconds(1);
            UsbPhoneNode chargeOnly = h.AdbPhone("MODES", "4EE7", -10, "Pixel 7", 30, 2, 500000);
            h.AdbPhone("LATER", "4EE7", -5, "Phone L", 50, 2, 500000);
            h.Cycle(0);
            h.Scanner.Nodes.Remove(chargeOnly);
            h.Adb.Transports.RemoveAll(t => t.Serial == "MODES");
            h.Cycle(2);
            UsbPhoneNode fileTransfer = new UsbPhoneNode("USB\\VID_18D1&PID_4EE2\\MODES");
            fileTransfer.HasAdbInterface = true;
            fileTransfer.Description = "Pixel 7";
            fileTransfer.ArrivalUtc = h.Now;
            h.Scanner.Nodes.Add(fileTransfer);
            h.Adb.Outputs["MODES"] = Fixtures.Telemetry("Pixel 7", 31, 2, 500000);
            list = h.Cycle(2);
            Check("mode change with ADB: reconnecting, with the history hidden, until ADB confirms the phone", Keys(list) == "Pixel 7,Phone L" && list[0].Reconnecting && !list[0].Percent.HasValue && list[0].History.Count == 0);
            h.Adb.Transports.Add(new AdbTransport("MODES", "device", "Pixel_7"));
            list = h.Cycle(2);
            Check("mode change with ADB: the same boot ID keeps the place and the history", Keys(list) == "Pixel 7,Phone L" && !list[0].Reconnecting && list[0].Percent == 31f && list[0].History.First() == 30f && list[0].History.Last() == 31f);

            // The ADB device list's model is not confirmed to come from this USB device, so it is never shown.
            h = new Harness();
            UsbPhoneNode listed = new UsbPhoneNode("USB\\VID_18D1&PID_4EE7\\LISTED");
            listed.HasAdbInterface = true;
            listed.Description = "Phone A";
            listed.ArrivalUtc = h.Now;
            h.Scanner.Nodes.Add(listed);
            h.Adb.Transports.Add(new AdbTransport("LISTED", "device", "Phone_Z"));
            list = h.Cycle(0);
            Check("ADB device list model: not shown without a confirmed read", list.Count == 1 && list[0].Model == "Phone A" && list[0].StatusText == "ADB error");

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
            bool firstStart = h.Starter.WaitForCalls(1);
            h.Cycle(5);
            Thread.Sleep(50);
            Check("missing ADB: server start attempts back off", firstStart && h.Starter.Calls == 1);
            h.Starter.TransportsAfterStart = new List<AdbTransport> { new AdbTransport("PIXEL9", "device", "Pixel_9") };
            h.Adb.Outputs["PIXEL9"] = Fixtures.Telemetry("Pixel 9", 78, 3, -200000);
            h.Cycle(60);
            bool secondStart = h.Starter.WaitForCalls(2);
            list = h.Cycle(5);
            Check("missing ADB: a server started in the background gives full readings", secondStart && h.Starter.Calls == 2 && list[0].Source == AndroidTelemetrySource.Adb && list[0].StatusText == "Discharging");

            // A server that listens but fails is never restarted.
            h = new Harness();
            node = h.WpdPhone("PIXEL9", "4EE2", -5, "Pixel 9", 77, PortableDeviceInfo.TypeGeneric);
            node.HasAdbInterface = true;
            h.Adb.Transports = null;
            h.Adb.UnavailableState = AdbServerState.Unresponsive;
            h.Cycle(0);
            list = h.Cycle(61);
            Thread.Sleep(100);
            Check("unresponsive ADB server: not restarted, basic readings kept", h.Starter.Calls == 0 && list[0].StatusText == "No ADB" && list[0].Percent == 77f);

            // ADB lists the phone but its reads fail: WPD readings meanwhile, with ADB retried every cycle.
            h = new Harness();
            node = h.WpdPhone("FLAKY", "4EE2", -5, "Pixel 7", 70, PortableDeviceInfo.TypePhone);
            node.HasAdbInterface = true;
            h.Adb.Transports.Add(new AdbTransport("FLAKY", "device", "Pixel_7"));
            list = h.Cycle(0);
            Check("ADB reads failing: reported as an ADB error", list.Count == 1 && list[0].StatusText == "ADB error" && !list[0].Percent.HasValue);
            list = h.Cycle(5);
            Check("ADB reads failing: WPD percentage shown meanwhile", list[0].Source == AndroidTelemetrySource.PortableDevice && list[0].Percent == 70f && list[0].StatusText == "ADB error" && !list[0].CurrentMilliamps.HasValue);
            list = h.Cycle(5);
            Check("ADB reads failing: ADB still tried every cycle", h.Adb.Calls("FLAKY") == 3 && list[0].Percent == 70f);
            h.Adb.Outputs["FLAKY"] = Fixtures.Telemetry("Pixel 7", 71, 2, 900000);
            list = h.Cycle(5);
            Check("ADB recovered: full readings replace the fallback", list[0].Source == AndroidTelemetrySource.Adb && list[0].ValueText == "71%  +900 mA" && list[0].StatusText == "Charging");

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

            // A device that reports no type is retried a few times, then left out.
            h = new Harness();
            UsbPhoneNode untyped = h.WpdPhone("UNTYPED", "0002", -5, "Gadget", 50, PortableDeviceInfo.TypeGeneric);
            string untypedPath = untyped.PortableDevicePaths[0];
            h.Wpd.Infos[untypedPath].DeviceType = null;
            list = h.Cycle(0);
            Check("WPD type missing: not shown while unknown", list.Count == 0);
            for (int i = 0; i < 8; i++)
            {
                list = h.Cycle(5);
            }
            Check("WPD type missing: left out after bounded retries", list.Count == 0 && h.Wpd.Calls[untypedPath] == 6);

            // A phone rejected after failed WPD reads is checked again when it reconnects, even in the same mode.
            h = new Harness();
            UsbPhoneNode wpdFlaky = h.WpdPhone("WPDFLAKY", "4EE1", -5, "Pixel 7a", 45, PortableDeviceInfo.TypePhone);
            string wpdFlakyPath = wpdFlaky.PortableDevicePaths[0];
            PortableDeviceInfo wpdFlakyInfo = h.Wpd.Infos[wpdFlakyPath];
            h.Wpd.Infos.Remove(wpdFlakyPath);
            for (int i = 0; i < 7; i++)
            {
                list = h.Cycle(5);
            }
            Check("WPD reads failing: not shown", list.Count == 0 && h.Wpd.Calls[wpdFlakyPath] == 6);
            h.Scanner.Nodes.Remove(wpdFlaky);
            h.Cycle(2);
            h.Scanner.Nodes.Add(wpdFlaky);
            h.Wpd.Infos[wpdFlakyPath] = wpdFlakyInfo;
            list = h.Cycle(2);
            Check("same-mode reconnect: a phone rejected after failed reads is checked again", list.Count == 1 && list[0].Percent == 45f);

            // Photo transfer (PTP): Android reports the camera type.
            h = new Harness();
            h.WpdPhone("PTPPHONE", "4EE6", -5, "Pixel 7", 60, PortableDeviceInfo.TypeCamera);
            list = h.Cycle(0);
            Check("PTP first: a phone reporting the camera type is not shown", list.Count == 0);
            h.Unplug("PTPPHONE");
            h.Cycle(2);
            h.WpdPhone("PTPPHONE", "4EE1", 0, "Pixel 7", 60, PortableDeviceInfo.TypePhone);
            list = h.Cycle(2);
            Check("PTP to MTP: classified again after the mode change and shown", Keys(list) == "Pixel 7" && list[0].Percent == 60f);
            h.Unplug("PTPPHONE");
            h.Cycle(2);
            h.WpdPhone("PTPPHONE", "4EE6", 0, "Pixel 7", 61, PortableDeviceInfo.TypeCamera);
            list = h.Cycle(2);
            Check("MTP to PTP: a known phone keeps its graph with basic readings", list.Count == 1 && list[0].Percent == 61f);
            Check("WPD-only mode change: nothing shows it is the same phone, so the history starts again", list[0].History.Count == 1 && list[0].History[0] == 61f);
            h.Unplug("PTPPHONE");
            h.Cycle(2);
            h.Cycle(15);
            h.WpdPhone("PTPPHONE", "4EE6", 0, "Pixel 7", 62, PortableDeviceInfo.TypeCamera);
            list = h.Cycle(2);
            Check("PTP replug: a phone seen earlier in the session is still shown", list.Count == 1 && list[0].Percent == 62f);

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

            // Results follow serials, not the order of the device list.
            h = new Harness();
            h.AdbPhone("AAA", "4EE7", -10, "Phone A", 11, 2, 1000);
            h.AdbPhone("BBB", "4EE7", -5, "Phone B", 22, 2, 1000);
            h.Cycle(0);
            h.Adb.Transports.Reverse();
            list = h.Cycle(5);
            Check("device list order: readings stay with their phones", list[0].Model == "Phone A" && list[0].Percent == 11f && list[1].Percent == 22f);

            // A truncated reply (unplug mid-read) keeps the last percentage rather than a partial one, but
            // not a charge status or current the failed poll could not confirm.
            h.Adb.Outputs["AAA"] = Fixtures.Read("truncated.txt");
            list = h.Cycle(5);
            Check("truncated reply: last percentage kept", list[0].Percent == 11f);
            Check("failed ADB poll: status and current withdrawn, error shown", list[0].StatusText == "ADB error" && !list[0].ChargeStatus.HasValue && !list[0].CurrentMilliamps.HasValue && list[0].Source == AndroidTelemetrySource.None);

            // A device error during a read is contained.
            h.Adb.Outputs.Remove("BBB");
            list = h.Cycle(5);
            Check("read error: contained, graph kept", list.Count == 2 && list[1].Percent == 22f);

            // A phone swapped during a read for another vendor's device with the same serial: ADB routes by
            // serial, so the reply belongs to the new device and must not reach the old phone's graph.
            h = new Harness();
            UsbPhoneNode original = h.AdbPhone("SHARED1", "4EE7", -5, "Phone A", 40, 2, 500000);
            h.Cycle(0);
            h.Adb.Outputs["SHARED1"] = Fixtures.Telemetry("Phone Z", 99, 3, -100000);
            Harness swapping = h;
            h.Adb.OnExec = serial =>
            {
                UsbPhoneNode replacement = new UsbPhoneNode("USB\\VID_2717&PID_FF48\\SHARED1");
                replacement.HasAdbInterface = true;
                replacement.Description = "Phone Z";
                replacement.ArrivalUtc = swapping.Now;
                swapping.Scanner.Nodes.Remove(original);
                swapping.Scanner.Nodes.Add(replacement);
                swapping.Adb.OnExec = null;
            };
            list = h.Cycle(5);
            Check("phone swapped during a read: the other device's reading is dropped", h.Adb.Calls("SHARED1") == 2 && list[0].Model == "Phone A" && list[0].Percent == 40f);

            // The phone disconnects and the same USB device ID reconnects during the read (A, then B, then A
            // again): the instance ID matches, but the arrival time shows a new connection, so the reply is dropped.
            h = new Harness();
            UsbPhoneNode firstConnection = h.AdbPhone("ABA", "4EE7", -5, "Phone A", 40, 2, 500000);
            h.Cycle(0);
            h.Adb.Outputs["ABA"] = Fixtures.Telemetry("Phone Z", 99, 3, -100000);
            Harness reconnecting = h;
            h.Adb.OnExec = serial =>
            {
                UsbPhoneNode secondConnection = new UsbPhoneNode(firstConnection.InstanceId);
                secondConnection.HasAdbInterface = true;
                secondConnection.Description = "Phone A";
                secondConnection.ArrivalUtc = reconnecting.Now.AddSeconds(3);
                reconnecting.Scanner.Nodes.Remove(firstConnection);
                reconnecting.Scanner.Nodes.Add(secondConnection);
                reconnecting.Adb.OnExec = null;
            };
            list = h.Cycle(5);
            Check("reconnected during a read: the reply is not attributed", list[0].Model == "Phone A" && list[0].Percent == 40f && list[0].StatusText == "ADB error");

            // Two devices share an identity (same vendor and serial), then one leaves: the survivor starts a
            // fresh graph with none of the earlier device's history or model.
            h = new Harness();
            h.Timings.HistoryInterval = TimeSpan.FromSeconds(1);
            UsbPhoneNode dupA = h.AdbPhone("DUPSERIAL", "4EE7", -10, "Phone A", 30, 2, 500000);
            h.Cycle(0);
            h.Cycle(2);
            UsbPhoneNode dupB = new UsbPhoneNode("USB\\VID_18D1&PID_4EE1\\DUPSERIAL");
            dupB.HasAdbInterface = true;
            dupB.Description = "Phone B";
            dupB.ArrivalUtc = h.Now;
            h.Scanner.Nodes.Add(dupB);
            list = h.Cycle(2);
            Check("shared identity: one graph without the earlier device's history", list.Count == 1 && !list[0].Percent.HasValue && !list[0].History.Any(v => v == 30f) && list[0].Model != "Phone A");
            h.Scanner.Nodes.Remove(dupA);
            h.Adb.Outputs["DUPSERIAL"] = Fixtures.Telemetry("Phone B", 80, 2, 500000);
            list = h.Cycle(2);
            Check("shared identity resolved: the survivor's graph starts fresh", list.Count == 1 && list[0].Percent == 80f && list[0].Model == "Phone B" && !list[0].History.Any(v => v == 30f));

            // Another device with the same vendor and serial replaces the phone, between two scans or within the
            // grace period: a new arrival, then a different boot ID, so a fresh graph in its own arrival position.
            foreach (bool seenMissing in new[] { false, true })
            {
                h = new Harness();
                h.Timings.HistoryInterval = TimeSpan.FromSeconds(1);
                UsbPhoneNode replaced = h.AdbPhone("SWAPSERIAL", "4EE7", -20, "Phone A", 30, 2, 500000);
                h.AdbPhone("MIDDLE", "4EE7", -10, "Phone M", 60, 2, 500000);
                h.Cycle(0);
                h.Cycle(2);
                h.Scanner.Nodes.Remove(replaced);
                if (seenMissing)
                {
                    h.Cycle(2);
                }
                UsbPhoneNode successor = new UsbPhoneNode(replaced.InstanceId);
                successor.HasAdbInterface = true;
                successor.Description = "Phone B";
                successor.ArrivalUtc = h.Now.AddSeconds(1);
                h.Scanner.Nodes.Add(successor);
                h.Adb.Outputs["SWAPSERIAL"] = Fixtures.Telemetry("Phone B", 80, 2, 500000);
                list = h.Cycle(2);
                string variant = seenMissing ? "within the grace period" : "between scans";
                Check("replaced " + variant + ": a fresh graph in its own position", Keys(list) == "Phone M,Phone B" && list[1].Percent == 80f && !list[1].History.Any(v => v == 30f));
            }

            // A replacement without USB debugging cannot answer the check. Meanwhile, the earlier phone's model
            // and history are not shown; after the timeout, the replacement gets a fresh graph.
            h = new Harness();
            h.Timings.HistoryInterval = TimeSpan.FromSeconds(1);
            h.AdbPhone("NODEBUG", "4EE7", -10, "Phone A", 30, 2, 500000);
            h.Cycle(0);
            h.Cycle(2);
            h.Unplug("NODEBUG");
            h.WpdPhone("NODEBUG", "4EE1", 0, "Phone B", 80, PortableDeviceInfo.TypePhone);
            list = h.Cycle(2);
            Check("replacement awaiting confirmation: the earlier phone's model and history are not shown", list.Count == 1 && list[0].Reconnecting && list[0].Model == "Phone B" && list[0].History.Count == 0 && !list[0].Percent.HasValue);
            list = h.Cycle(15);
            Check("replacement unconfirmed: a fresh graph with its own readings", list.Count == 1 && list[0].Model == "Phone B" && list[0].Percent == 80f && !list[0].History.Any(v => v == 30f));

            // A reading with another boot ID on the same connection is another device's data, too.
            h = new Harness();
            h.Timings.HistoryInterval = TimeSpan.FromSeconds(1);
            h.AdbPhone("SAMECONN", "4EE7", -10, "Phone A", 30, 2, 500000);
            h.Cycle(0);
            h.Adb.Outputs["SAMECONN"] = Fixtures.Telemetry("Phone B", 80, 2, 500000);
            list = h.Cycle(2);
            Check("different boot ID on one connection: the earlier history is dropped", list[0].Percent == 80f && list[0].Model == "Phone B" && !list[0].History.Any(v => v == 30f));

            // A WPD read is routed by interface path. If the phone reconnects during the read, the reply belongs
            // to the new connection and is not attributed to the old one.
            h = new Harness();
            h.Timings.HistoryInterval = TimeSpan.FromSeconds(1);
            UsbPhoneNode wpdFirst = h.WpdPhone("WPDSWAP", "4EE1", -5, "Phone A", 45, PortableDeviceInfo.TypePhone);
            h.Cycle(0);
            Harness wpdSwapping = h;
            h.Wpd.OnRead = path =>
            {
                UsbPhoneNode wpdSecond = new UsbPhoneNode(wpdFirst.InstanceId);
                wpdSecond.Description = "Phone B";
                wpdSecond.ArrivalUtc = wpdSwapping.Now.AddSeconds(1);
                wpdSecond.PortableDevicePaths.Add(path);
                wpdSwapping.Scanner.Nodes.Remove(wpdFirst);
                wpdSwapping.Scanner.Nodes.Add(wpdSecond);
                PortableDeviceInfo other = new PortableDeviceInfo();
                other.Model = "Phone B";
                other.PowerLevel = 99;
                other.DeviceType = PortableDeviceInfo.TypePhone;
                wpdSwapping.Wpd.Infos[path] = other;
                wpdSwapping.Wpd.OnRead = null;
            };
            list = h.Cycle(2);
            Check("WPD read across a reconnect: the reply is not attributed", list[0].Model == "Phone A" && list[0].Percent == 45f);
            list = h.Cycle(2);
            Check("WPD reconnect: the new connection starts a fresh history", list[0].Model == "Phone B" && list[0].Percent == 99f && !list[0].History.Any(v => v == 45f));

            // A read that finishes after the wait has ended is never applied, even if it finishes before
            // results are applied and so could bypass the identity confirmation.
            h = new Harness();
            h.Timings.ReadTimeout = TimeSpan.FromMilliseconds(300);
            h.AdbPhone("ONTIME", "4EE7", -10, "On-time phone", 90, 3, -100000);
            h.AdbPhone("LATE", "4EE7", -5, "Late phone", 55, 2, 100000);
            ManualResetEvent lateGate = new ManualResetEvent(false);
            h.Adb.Gates["LATE"] = lateGate;
            int lateScanBase = h.Scanner.Calls;
            Harness lateHarness = h;
            h.Scanner.OnScan = count =>
            {
                // The confirmation scan, after the wait has ended: let the late read finish now.
                if (count == lateScanBase + 2)
                {
                    lateGate.Set();
                    lateHarness.Adb.WaitForCompleted("LATE", 1);
                    Thread.Sleep(100);
                }
            };
            list = h.Cycle(0);
            h.Scanner.OnScan = null;
            Check("read finishing after the wait: not applied", list.Count == 2 && list[0].Percent == 90f && !list[1].Percent.HasValue && list[1].StatusText == "ADB error");

            // A failed confirmation scan counts as a failed read, so stale status goes and nothing unconfirmed is used.
            h = new Harness();
            UsbPhoneNode confirmNode = h.WpdPhone("CONFIRM", "4EE2", -5, "Pixel 7", 70, PortableDeviceInfo.TypePhone);
            confirmNode.HasAdbInterface = true;
            h.Adb.Transports.Add(new AdbTransport("CONFIRM", "device", "Pixel_7"));
            h.Adb.Outputs["CONFIRM"] = Fixtures.Telemetry("Pixel 7", 64, 2, 900000);
            list = h.Cycle(0);
            Check("confirmed ADB read: full readings", list[0].Source == AndroidTelemetrySource.Adb && list[0].Percent == 64f && list[0].StatusText == "Charging");
            int confirmBase = h.Scanner.Calls;
            h.Scanner.OnScan = count =>
            {
                // Discovery scans succeed; every confirmation scan fails.
                if ((count - confirmBase) % 2 == 0)
                {
                    throw new InvalidOperationException("CM_Get_Device_Interface_List failed");
                }
            };
            list = h.Cycle(5);
            Check("failed confirmation scan: treated as a failed read", list[0].StatusText == "ADB error" && !list[0].ChargeStatus.HasValue && !list[0].CurrentMilliamps.HasValue && list[0].Percent == 64f);
            list = h.Cycle(5);
            Check("failed confirmation scan: an unconfirmed WPD reading is not used either", list[0].Source == AndroidTelemetrySource.None && list[0].Percent == 64f && list[0].StatusText == "ADB error" && h.Wpd.Calls.Values.Sum() == 1);
            h.Scanner.OnScan = null;
            list = h.Cycle(5);
            Check("confirmation scan recovered: full readings again", list[0].Source == AndroidTelemetrySource.Adb && list[0].Percent == 64f && list[0].StatusText == "Charging");

            // Discovery failures keep phones in place, but their readings still expire.
            h = new Harness();
            h.AdbPhone("AAA", "4EE7", -10, "Phone A", 11, 2, 1000);
            h.Cycle(0);
            h.Scanner.Fail = true;
            int events = h.UpdatedEvents;
            list = h.Cycle(10);
            Check("discovery failure: phone and recent reading kept, snapshot still published", list.Count == 1 && list[0].Percent == 11f && h.UpdatedEvents == events + 1);
            list = h.Cycle(15);
            Check("discovery failure: readings still expire", list.Count == 1 && !list[0].Percent.HasValue);
            h.Scanner.Fail = false;
            list = h.Cycle(5);
            Check("discovery failure: readings resume when discovery recovers", list.Count == 1 && list[0].Percent == 11f);

            Harness disabled = new Harness();
            disabled.AdbPhone("AAA", "4EE7", -10, "Phone A", 11, 2, 1000);
            disabled.Cycle(0);
            disabled.Options.AndroidGraphsEnabled = false;
            int scans = disabled.Scanner.Calls;
            list = disabled.Cycle(5);
            Check("disabled: graphs removed and nothing polled", list.Count == 0 && disabled.Scanner.Calls == scans);
        }

        static void AdbProtocol()
        {
            Check("adb client: nothing listening is reported as not running", new AdbServerClient(FakeAdbSocketServer.FreePort()).ListDevices().State == AdbServerState.NotRunning);

            TimeSpan timeout = TimeSpan.FromSeconds(3);
            int port;
            using (FakeAdbSocketServer server = new FakeAdbSocketServer(0))
            {
                port = server.Port;
                server.DeviceList = "AAA\tdevice product:a model:Phone_A device:a transport_id:1\nBBB\tdevice product:b model:Phone_B device:b transport_id:2\n";
                server.Outputs["AAA"] = Fixtures.Telemetry("Phone A", 11, 2, 1000);
                server.Outputs["BBB"] = Fixtures.Telemetry("Phone B", 22, 3, -1000);
                AdbServerClient client = new AdbServerClient(port);
                AdbDeviceList list = client.ListDevices();
                Check("adb client: lists transports", list.State == AdbServerState.Listed && list.Transports.Count == 2 && list.Transports[1].Model == "Phone B");
                AdbBatteryReading reading = AdbTelemetry.ParseTelemetry(client.Exec("BBB", AdbTelemetry.TelemetryCommand, timeout));
                Check("adb client: exec reaches the phone with that serial", reading != null && reading.Model == "Phone B" && reading.Percent == 22f);
                server.FailList = true;
                Check("adb client: a listening server that fails is unresponsive, not absent", client.ListDevices().State == AdbServerState.Unresponsive);
            }

            // Restart on the same port with new transport ids, a different order and one phone gone.
            using (FakeAdbSocketServer restarted = new FakeAdbSocketServer(port))
            {
                restarted.DeviceList = "BBB\tdevice product:b model:Phone_B device:b transport_id:1\n";
                restarted.Outputs["BBB"] = Fixtures.Telemetry("Phone B", 23, 3, -1000);
                AdbServerClient client = new AdbServerClient(port);
                AdbBatteryReading reading = AdbTelemetry.ParseTelemetry(client.Exec("BBB", AdbTelemetry.TelemetryCommand, timeout));
                Check("server restart: a serial still reaches its own phone", reading != null && reading.Model == "Phone B" && reading.Percent == 23f);
                bool failed = false;
                try
                {
                    client.Exec("AAA", AdbTelemetry.TelemetryCommand, timeout);
                }
                catch (AdbProtocolException)
                {
                    failed = true;
                }
                Check("server restart: a phone gone after the restart fails rather than reading another", failed);
            }
        }

        static void HistoryAndExpiry()
        {
            Harness h = new Harness();
            h.AdbPhone("AAA", "4EE7", -10, "Phone A", 50, 2, 1000);
            IReadOnlyList<AndroidDeviceSnapshot> list = h.Cycle(0);
            Check("history: first point straight away", list[0].History.Count == 1 && list[0].History[0] == 50f);
            Check("rate history: sampled with the percentage", list[0].RateHistory.Count == 1 && list[0].RateHistory[0] == 1);
            for (int i = 0; i < 12; i++)
            {
                list = h.Cycle(5);
            }
            Check("history: one point per interval", list[0].History.Count == 3);

            h.Adb.Outputs.Remove("AAA");
            list = h.Cycle(10);
            Check("expiry: recent reading still shown", list[0].Percent == 50f);
            list = h.Cycle(15);
            Check("expiry: stale reading cleared", !list[0].Percent.HasValue && list[0].StatusText == "ADB error");
            list = h.Cycle(30);
            Check("history: a gap is recorded while unavailable", list[0].History.Any(v => !v.HasValue));

            h = new Harness();
            h.AdbPhone("AAA", "4EE7", -10, "Phone A", 50, 2, 1000);
            h.Adb.Outputs.Remove("AAA");
            list = h.Cycle(0);
            Check("history: no leading gap before the first reading", list.Count == 1 && !list[0].Percent.HasValue && list[0].History.Count == 0);
            list = h.Cycle(5);
            Check("history: still empty while there is no reading", list[0].History.Count == 0);
            h.Adb.Outputs["AAA"] = Fixtures.Telemetry("Phone A", 50, 2, 1000);
            list = h.Cycle(5);
            Check("history: starts at the first reading without waiting for the interval", list[0].History.Count == 1 && list[0].History[0] == 50f);
            h.Adb.Outputs.Remove("AAA");
            list = h.Cycle(30);
            list = h.Cycle(30);
            Check("history: gaps after the first reading are still recorded", list[0].History.Count == 3 && list[0].History[0] == 50f && !list[0].History[2].HasValue);
            Check("rate history: lines up with the percentage, gaps included", list[0].RateHistory.Count == 3 && list[0].RateHistory[0] == 1 && !list[0].RateHistory[2].HasValue);

            h = new Harness();
            h.WpdPhone("WPD1", "4EE1", -10, "Phone W", 60, PortableDeviceInfo.TypePhone);
            list = h.Cycle(0);
            list = h.Cycle(5);
            Check("rate history: basic readings record a percentage without a rate", list.Count == 1 && list[0].History.Count == 1 && list[0].History[0] == 60f && list[0].RateHistory.Count == 1 && !list[0].RateHistory[0].HasValue);

            h = new Harness();
            h.Timings.HistoryCapacity = 4;
            h.AdbPhone("AAA", "4EE7", -10, "Phone A", 50, 2, 1000);
            for (int i = 0; i < 10; i++)
            {
                list = h.Cycle(30);
            }
            Check("history: capacity is bounded", list[0].History.Count == 4 && list[0].RateHistory.Count == 4);
            Check("snapshots: updated event raised per cycle", h.UpdatedEvents == 10);
        }

        static void Rendering()
        {
            Check("fit: five-phone cap when width unknown", AndroidGraphRenderer.FittingCount(6, 70, null) == 5);
            Check("fit: oldest graphs that fit", AndroidGraphRenderer.FittingCount(3, 70, 160) == 2);
            Check("fit: none when no room", AndroidGraphRenderer.FittingCount(3, 70, 0) == 0);
            Check("slots: oldest phone sits next to the PC graphs", AndroidGraphRenderer.SlotLeft(0, 3, 70) == 2 * AndroidGraphRenderer.SlotWidth(70));
            Check("slots: newer phones stack to the left", AndroidGraphRenderer.SlotLeft(1, 3, 70) == AndroidGraphRenderer.SlotWidth(70) && AndroidGraphRenderer.SlotLeft(2, 3, 70) == 0);
            Check("slots: a single phone starts at the control's left edge", AndroidGraphRenderer.SlotLeft(0, 1, 70) == 0);
            Check("measure: sized for a four-digit rate", AndroidDeviceSnapshot.WidestTexts[0] == "100%  −9999 mA" && AndroidDeviceSnapshot.WidestTexts[1] == "100%  +9999 mA");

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
                    new AndroidDeviceSnapshot("a", "Galaxy Z Fold6 Special Edition", AndroidTelemetrySource.Adb, AdbLinkState.Online, 100f, AndroidChargeStatus.Full, -9999, false, false, history),
                    new AndroidDeviceSnapshot("d", "Pixel", AndroidTelemetrySource.Adb, AdbLinkState.Online, 100f, AndroidChargeStatus.NotCharging, 9999, false, false, history),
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
                    string huge = AndroidGraphRenderer.Fit(graphics, new string('W', 5000), title, plot);
                    Check("draw: a very long model is shortened to fit", huge.EndsWith("\u2026") && huge.Length <= 65 && graphics.MeasureString(huge, title).Width <= plot);
                    Check("draw: a short model is unchanged", AndroidGraphRenderer.Fit(graphics, "Pixel 7", title, plot) == "Pixel 7");

                    // Columns 0 and plot - 1 are clear of the centred text, and the bar is drawn at plot.
                    int last = plot - 1;
                    DrawPlot(graphics, plot, theme, value, title, new float?[] { 50f });
                    Check("plot: a single sample fills its section", Inked(bitmap, 0, 45) && Inked(bitmap, last, 45) && !Inked(bitmap, 0, 10) && !Inked(bitmap, last, 10));
                    DrawPlot(graphics, plot, theme, value, title, new float?[] { 100f, null });
                    Check("plot: samples share the section, gaps left blank", Inked(bitmap, 0, 1) && !Inked(bitmap, last, 45));
                    List<float?> full = new List<float?>();
                    for (int i = 0; i < plot + 5; i++)
                    {
                        full.Add(i < 5 || i == plot + 4 ? 100f : 10f);
                    }
                    DrawPlot(graphics, plot, theme, value, title, full);
                    Check("plot: once full, one column per sample and the oldest scroll off", !Inked(bitmap, 0, 1) && Inked(bitmap, 0, 45) && Inked(bitmap, last, 1) && !Inked(bitmap, last - 1, 1));

                    // Rate mode. The bar is drawn in the gap at column plot.
                    DrawRate(graphics, plot, theme, value, title, 500, new int?[] { 1000, 500 });
                    Check("rate: charging scales to the largest charging rate in view", Inked(bitmap, 0, 1) && Inked(bitmap, last, 45) && !Inked(bitmap, last, 10));
                    Check("rate: the bar shows the current rate on the same scale", Inked(bitmap, plot, 45) && !Inked(bitmap, plot, 10));
                    // The middle sample sits under the centred text, so it is probed on rows between the text lines.
                    DrawRate(graphics, plot, theme, value, title, -600, new int?[] { 2000, -300, -600 });
                    Check("rate: discharging scales to the largest discharging rate, charging samples drawn empty", !Inked(bitmap, 0, 45) && Inked(bitmap, last, 1) && Inked(bitmap, plot / 2, 33) && !Inked(bitmap, plot / 2, 15));
                    DrawRate(graphics, plot, theme, value, title, null, new int?[] { -400, null });
                    Check("rate: without a current rate, the newest rate in view sets the regime", Inked(bitmap, 0, 1) && !Inked(bitmap, last, 45) && !Inked(bitmap, plot, 45));
                    DrawRate(graphics, plot, theme, value, title, null, new int?[] { null, null });
                    Check("rate: nothing is drawn without rate readings", !Inked(bitmap, 0, 45) && !Inked(bitmap, last, 45) && !Inked(bitmap, plot, 45));
                    DrawRate(graphics, plot, theme, value, title, 0, new int?[] { 0, 0 });
                    Check("rate: nothing is drawn while every rate is zero", !Inked(bitmap, 0, 45) && !Inked(bitmap, last, 45) && !Inked(bitmap, plot, 45));
                    graphics.Clear(Color.Transparent);
                    AndroidDeviceSnapshot both = new AndroidDeviceSnapshot("p", "Pixel", AndroidTelemetrySource.Adb, AdbLinkState.Online, null, null, -600, false, false, new float?[] { 100f }, new int?[] { -300 });
                    AndroidGraphRenderer.Draw(graphics, 0, 0, plot, 46, both, theme, value, title, false, AndroidGraphMode.BatteryPercentage);
                    Check("rate: percentage mode still plots the percentage", Inked(bitmap, 0, 1) && Inked(bitmap, last, 1));
                }
            }

            MethodInfo available = typeof(TaskbarManager).GetMethod("AvailableControlWidth", BindingFlags.NonPublic | BindingFlags.Static);
            Check("taskbar width: right-aligned control keeps to its half beside the tray", (int)available.Invoke(null, new object[] { new Rectangle(0, 0, 2560, 48), new Rectangle(0, 0, 300, 48), MonitorOptions.DisplayPosition.RIGHT }) == 980);
            Check("taskbar width: left-aligned control keeps to its half", (int)available.Invoke(null, new object[] { new Rectangle(0, 0, 1920, 48), new Rectangle(0, 0, 300, 48), MonitorOptions.DisplayPosition.LEFT }) == 960);
            Check("taskbar width: unknown taskbar size is unbounded", (int)available.Invoke(null, new object[] { Rectangle.Empty, Rectangle.Empty, MonitorOptions.DisplayPosition.RIGHT }) < 0);
        }

        static void DrawPlot(Graphics graphics, int plot, GraphTheme theme, Font value, Font title, IList<float?> history)
        {
            graphics.Clear(Color.Transparent);
            AndroidDeviceSnapshot snapshot = new AndroidDeviceSnapshot("p", "Pixel", AndroidTelemetrySource.Adb, AdbLinkState.Online, null, null, null, false, false, history);
            AndroidGraphRenderer.Draw(graphics, 0, 0, plot, 46, snapshot, theme, value, title, false);
        }

        static void DrawRate(Graphics graphics, int plot, GraphTheme theme, Font value, Font title, int? current, IList<int?> rates)
        {
            graphics.Clear(Color.Transparent);
            AndroidDeviceSnapshot snapshot = new AndroidDeviceSnapshot("p", "Pixel", AndroidTelemetrySource.Adb, AdbLinkState.Online, null, null, current, false, false, null, rates);
            AndroidGraphRenderer.Draw(graphics, 0, 0, plot, 46, snapshot, theme, value, title, false, AndroidGraphMode.ChargeRate);
        }

        static bool Inked(Bitmap bitmap, int x, int y)
        {
            return bitmap.GetPixel(x, y).A != 0;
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
            Check("options: graphs show battery percentage by default", defaults.AndroidGraphMode == AndroidGraphMode.BatteryPercentage);
            Options legacy = Newtonsoft.Json.JsonConvert.DeserializeObject<Options>("{\"OptionsVersion\":6,\"HistorySize\":40}");
            Check("options: settings without the new fields get safe defaults", legacy.AndroidGraphsEnabled && legacy.AdbPath == "" && legacy.AndroidGraphMode == AndroidGraphMode.BatteryPercentage);
            Options saved = Newtonsoft.Json.JsonConvert.DeserializeObject<Options>(Newtonsoft.Json.JsonConvert.SerializeObject(new Options { AndroidGraphMode = AndroidGraphMode.ChargeRate }));
            Check("options: the charge rate choice survives saving", saved.AndroidGraphMode == AndroidGraphMode.ChargeRate);
            Check("options: graph mode values are stable in saved settings", (int)AndroidGraphMode.BatteryPercentage == 0 && (int)AndroidGraphMode.ChargeRate == 1);
            Options source = new Options();
            source.CounterOptions = new Dictionary<string, CounterOptions>();
            source.AndroidGraphsEnabled = false;
            source.AdbPath = "C:\\sdk\\platform-tools\\adb.exe";
            source.AndroidGraphMode = AndroidGraphMode.ChargeRate;
            Options copy = new Options();
            source.CopyTo(copy);
            Check("options: settings dialog copy keeps the Android fields", !copy.AndroidGraphsEnabled && copy.AdbPath == source.AdbPath && copy.AndroidGraphMode == AndroidGraphMode.ChargeRate);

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

                // Paths that depend on the current directory or drive are rejected even when the file exists.
                string previous = Environment.CurrentDirectory;
                try
                {
                    Environment.CurrentDirectory = temp;
                    string drive = temp.Substring(0, 2);
                    Check("adb path: a drive-relative path is rejected", File.Exists(drive + "adb.exe") && AdbExecutableStarter.Resolve(drive + "adb.exe") == null);
                    string rootRelative = temp.Substring(2) + "\\adb.exe";
                    Check("adb path: a path relative to the current drive's root is rejected", File.Exists(rootRelative) && AdbExecutableStarter.Resolve(rootRelative) == null);
                }
                finally
                {
                    Environment.CurrentDirectory = previous;
                }
            }
            finally
            {
                System.IO.Directory.Delete(temp, true);
            }
        }
    }
}
