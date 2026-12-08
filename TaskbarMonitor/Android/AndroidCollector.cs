using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace TaskbarMonitor.Android
{
    /// <summary>Intervals and limits used by <see cref="AndroidCollector"/>. Tests shorten them.</summary>
    public sealed class AndroidCollectorTimings
    {
        /// <summary>Time between discovery and telemetry cycles.</summary>
        public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(5);
        /// <summary>How long a cycle waits for its device reads before moving on.</summary>
        public TimeSpan ReadTimeout { get; set; } = TimeSpan.FromSeconds(8);
        /// <summary>Deadline for one ADB telemetry command, inside <see cref="ReadTimeout"/>.</summary>
        public TimeSpan AdbCommandTimeout { get; set; } = TimeSpan.FromSeconds(6);
        /// <summary>How long a vanished phone keeps its slot while it re-enumerates after a USB mode change.</summary>
        public TimeSpan ReconnectGrace { get; set; } = TimeSpan.FromSeconds(10);
        /// <summary>How long a phone that arrives again may take to show over ADB that it is the same phone.</summary>
        public TimeSpan ArrivalCheckTimeout { get; set; } = TimeSpan.FromSeconds(15);
        /// <summary>Readings older than this are cleared rather than shown.</summary>
        public TimeSpan ReadingLifetime { get; set; } = TimeSpan.FromSeconds(20);
        /// <summary>Spacing of the battery-percentage history samples.</summary>
        public TimeSpan HistoryInterval { get; set; } = TimeSpan.FromSeconds(30);
        /// <summary>Minimum time between attempts to start an ADB server.</summary>
        public TimeSpan ServerStartBackoff { get; set; } = TimeSpan.FromSeconds(60);
        /// <summary>History samples kept per phone; graphs show the newest that fit.</summary>
        public int HistoryCapacity { get; set; } = 240;
    }

    /// <summary>
    /// Process-level background collector for USB-connected Android phones. It discovers phones through
    /// Windows device interfaces, reads full telemetry over authorized USB ADB, falls back to Windows
    /// Portable Devices in the phone's current USB mode, and publishes immutable snapshots of the oldest
    /// five phones for every taskbar control to paint.
    /// </summary>
    public sealed class AndroidCollector : IDisposable
    {
        public const int MaximumVisiblePhones = 5;

        const string NoSource = "none";
        const string AdbPrefix = "adb:";
        const string PortableDevicePrefix = "wpd:";
        /// <summary>WPD reads allowed to establish a device type before the device is treated as not a phone.</summary>
        const int MaximumClassifyAttempts = 6;

        enum PhoneClass
        {
            Unknown,
            Phone,
            NotPhone
        }

        enum JobKind
        {
            Adb,
            PortableDevice,
            Classify
        }

        sealed class PhoneEntry
        {
            public string Key;
            public DateTime ArrivalUtc;
            public long Ordinal;
            public UsbPhoneNode Node;
            /// <summary>More than one present USB device has this physical key, so their interfaces cannot be told apart.</summary>
            public bool MergedDuplicate;
            /// <summary>Another present USB device reports the same serial, so ADB results cannot be attributed.</summary>
            public bool SerialConflict;
            public DateTime? MissingSinceUtc;
            public PhoneClass Classification;
            /// <summary>WPD classification reads that gave no device type since the last USB change.</summary>
            public int ClassifyAttempts;
            public string TelemetryModel;
            /// <summary>The boot ID from the phone's last ADB reading: evidence of continuity after a new USB arrival.</summary>
            public string BootId;
            /// <summary>
            /// Set when the USB identity arrives again and the earlier connection had a boot ID. Until an ADB
            /// reading shows the same boot ID, nothing from the new connection is applied.
            /// </summary>
            public DateTime? ArrivalCheckSinceUtc;
            public AdbLinkState AdbState;
            public string AdbSerial;
            /// <summary>The last ADB read failed or did not finish in time.</summary>
            public bool AdbFailing;

            /// <summary>The phone's current route, <c>adb:serial</c>, <c>wpd:path</c> or none. A change clears the readings.</summary>
            public string SourceKey = NoSource;
            /// <summary>The reader that produced the current readings.</summary>
            public AndroidTelemetrySource ReadingKind;
            public DateTime? ReadingUtc;
            public float? Percent;
            public AndroidChargeStatus? ChargeStatus;
            public int? CurrentMilliamps;
            public bool Simulated;
            public readonly List<float?> History = new List<float?>();
            /// <summary>Charge rate samples in mA, taken with <see cref="History"/> so the two line up.</summary>
            public readonly List<int?> RateHistory = new List<int?>();
            public DateTime NextHistoryUtc = DateTime.MinValue;

            public void ClearReadings()
            {
                ReadingKind = AndroidTelemetrySource.None;
                ReadingUtc = null;
                Percent = null;
                ChargeStatus = null;
                CurrentMilliamps = null;
                Simulated = false;
            }
        }

        sealed class ReadJob
        {
            public JobKind Kind;
            public string Key;
            /// <summary>The phone's <see cref="PhoneEntry.SourceKey"/> when the read started.</summary>
            public string SourceKey;
            /// <summary>For ADB reads: the USB serial used to route the read.</summary>
            public string Serial;
            /// <summary>The USB device the read was meant for.</summary>
            public string InstanceId;
            /// <summary>Windows' last arrival time of that USB device, its connection generation.</summary>
            public DateTime? ArrivalUtc;
            /// <summary>For WPD reads: the interface path used to route the read.</summary>
            public string PortablePath;
            public Task<ReadResult> Task;
            /// <summary>
            /// The successful result, captured once when the wait ends. Null if the read failed, was late,
            /// or could not be confirmed. A read that finishes after capture is never applied.
            /// </summary>
            public ReadResult Outcome;
        }

        sealed class ReadResult
        {
            public AdbBatteryReading Adb;
            public PortableDeviceInfo PortableDevice;
            public Exception Error;
        }

        readonly Func<Options> options;
        readonly IUsbPhoneScanner scanner;
        readonly IAdbServer adb;
        readonly IAdbServerStarter starter;
        readonly IPortableDeviceProbe portableDevices;
        readonly AndroidCollectorTimings timings;

        readonly Dictionary<string, PhoneEntry> entries = new Dictionary<string, PhoneEntry>(StringComparer.OrdinalIgnoreCase);
        /// <summary>Physical keys identified as phones this session, so a phone replugged in Photo transfer mode is still shown.</summary>
        readonly HashSet<string> knownPhones = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        readonly HashSet<string> busyDescriptors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        readonly object busyLock = new object();
        readonly ManualResetEvent stopSignal = new ManualResetEvent(false);
        long nextOrdinal;
        DateTime nextServerStartUtc = DateTime.MinValue;
        Task serverStart;
        Thread worker;
        bool disposed;
        volatile IReadOnlyList<AndroidDeviceSnapshot> snapshots = new ReadOnlyCollection<AndroidDeviceSnapshot>(new List<AndroidDeviceSnapshot>());

        /// <summary>Raised on the collector thread after each cycle publishes new snapshots.</summary>
        public event EventHandler Updated;

        public AndroidCollector(
            Func<Options> options,
            IUsbPhoneScanner scanner,
            IAdbServer adb,
            IAdbServerStarter starter,
            IPortableDeviceProbe portableDevices,
            AndroidCollectorTimings timings)
        {
            this.options = options ?? throw new ArgumentNullException(nameof(options));
            this.scanner = scanner ?? throw new ArgumentNullException(nameof(scanner));
            this.adb = adb ?? throw new ArgumentNullException(nameof(adb));
            this.starter = starter;
            this.portableDevices = portableDevices ?? throw new ArgumentNullException(nameof(portableDevices));
            this.timings = timings ?? new AndroidCollectorTimings();
        }

        /// <summary>Creates a collector using Windows, the local ADB server and WPD.</summary>
        public static AndroidCollector CreateDefault(Func<Options> options)
        {
            return new AndroidCollector(
                options,
                new UsbPhoneScanner(),
                new AdbServerClient(),
                new AdbExecutableStarter(() => { Options current = options(); return current == null ? null : current.AdbPath; }),
                new PortableDeviceProbe(),
                new AndroidCollectorTimings());
        }

        /// <summary>The oldest connected phones, at most <see cref="MaximumVisiblePhones"/>, oldest first.</summary>
        public IReadOnlyList<AndroidDeviceSnapshot> Snapshots
        {
            get { return snapshots; }
        }

        public void Start()
        {
            if (disposed)
            {
                throw new ObjectDisposedException(nameof(AndroidCollector));
            }
            if (worker != null)
            {
                return;
            }
            worker = new Thread(Run) { IsBackground = true, Name = "Android telemetry" };
            // WPD objects are created on this thread and on thread-pool threads, which are MTA too.
            worker.SetApartmentState(ApartmentState.MTA);
            worker.Start();
        }

        void Run()
        {
            TimeSpan wait = TimeSpan.Zero;
            while (!stopSignal.WaitOne(wait))
            {
                try
                {
                    RunCycle(DateTime.UtcNow);
                }
                catch (Exception ex)
                {
                    // Keep collecting: one bad cycle must not end Android graphs for the session.
                    Debug.WriteLine("Android telemetry cycle failed: " + ex);
                }
                wait = timings.PollInterval;
            }
        }

        /// <summary>Runs one discovery and telemetry cycle. Not thread-safe; the worker thread is the only caller in the app.</summary>
        public void RunCycle(DateTime nowUtc)
        {
            Options current = options();
            if (current != null && !current.AndroidGraphsEnabled)
            {
                if (entries.Count > 0 || snapshots.Count > 0)
                {
                    entries.Clear();
                    Publish(new List<AndroidDeviceSnapshot>());
                }
                return;
            }

            IList<UsbPhoneNode> nodes = null;
            try
            {
                nodes = scanner.Scan();
            }
            catch (Exception ex)
            {
                // Keep the known phones in place; their readings still expire below.
                Debug.WriteLine("USB phone discovery failed: " + ex.Message);
            }
            if (nodes != null)
            {
                ApplyScan(nodes, nowUtc);
                UpdateAdbStates(nowUtc);
                EndOverdueArrivalChecks(nowUtc);
                List<ReadJob> jobs = StartJobs(VisibleEntries());
                WaitForJobs(jobs);
                ConfirmResults(jobs);
                ApplyResults(jobs, nowUtc);
            }
            ExpireReadings(nowUtc);
            SampleHistory(nowUtc);
            Publish(BuildSnapshots(VisibleEntries()));
        }

        void ApplyScan(IList<UsbPhoneNode> nodes, DateTime nowUtc)
        {
            Dictionary<string, List<UsbPhoneNode>> groups = new Dictionary<string, List<UsbPhoneNode>>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, HashSet<string>> keysBySerial = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (UsbPhoneNode node in nodes ?? new List<UsbPhoneNode>())
            {
                List<UsbPhoneNode> group;
                if (!groups.TryGetValue(node.PhysicalKey, out group))
                {
                    group = new List<UsbPhoneNode>();
                    groups.Add(node.PhysicalKey, group);
                }
                group.Add(node);
                if (node.Serial != null)
                {
                    HashSet<string> keys;
                    if (!keysBySerial.TryGetValue(node.Serial, out keys))
                    {
                        keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        keysBySerial.Add(node.Serial, keys);
                    }
                    keys.Add(node.PhysicalKey);
                }
            }

            // New arrivals in the same scan are ordered by Windows' arrival time, then instance ID.
            foreach (KeyValuePair<string, List<UsbPhoneNode>> pair in groups
                .OrderBy(g => g.Value.Min(n => n.ArrivalUtc ?? nowUtc))
                .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
            {
                UsbPhoneNode node = pair.Value
                    .OrderByDescending(n => n.HasAdbInterface)
                    .ThenByDescending(n => n.ArrivalUtc ?? DateTime.MinValue)
                    .ThenBy(n => n.InstanceId, StringComparer.OrdinalIgnoreCase)
                    .First();
                PhoneEntry entry;
                if (entries.TryGetValue(pair.Key, out entry)
                    && entry.MissingSinceUtc.HasValue
                    && nowUtc - entry.MissingSinceUtc.Value >= timings.ReconnectGrace)
                {
                    // Gone for longer than the grace period: a new connection, even if no scan saw the gap end.
                    entries.Remove(pair.Key);
                    entry = null;
                }
                if (entry != null && entry.MergedDuplicate != pair.Value.Count > 1)
                {
                    // A second device with this identity arrived, or one of two has left. Nothing recorded so
                    // far (history, model, readings) can be attributed to the device or devices now present.
                    entries.Remove(pair.Key);
                    entry = null;
                }
                if (entry == null)
                {
                    entry = new PhoneEntry
                    {
                        Key = pair.Key,
                        ArrivalUtc = pair.Value.Min(n => n.ArrivalUtc ?? nowUtc),
                        Ordinal = ++nextOrdinal,
                        Classification = knownPhones.Contains(pair.Key) ? PhoneClass.Phone : PhoneClass.Unknown
                    };
                    entries.Add(pair.Key, entry);
                }
                // A USB mode change, a reconnect within the grace period, or another device with this identity.
                bool newArrival = entry.Node != null
                    && (entry.MissingSinceUtc.HasValue
                        || !string.Equals(entry.Node.InstanceId, node.InstanceId, StringComparison.OrdinalIgnoreCase)
                        || entry.Node.ArrivalUtc != node.ArrivalUtc);
                if (newArrival && entry.Classification != PhoneClass.Phone)
                {
                    // A reconnect or a USB mode change (for example Photo to File transfer) can reveal a
                    // phone that earlier reads rejected, so it is checked again with a fresh budget.
                    entry.Classification = PhoneClass.Unknown;
                    entry.ClassifyAttempts = 0;
                }
                entry.Node = node;
                if (newArrival)
                {
                    BeginArrivalCheck(entry, nowUtc);
                }
                entry.MergedDuplicate = pair.Value.Count > 1;
                entry.SerialConflict = node.Serial != null && keysBySerial[node.Serial].Count > 1;
                entry.MissingSinceUtc = null;
                if (pair.Value.Any(n => n.HasAdbInterface))
                {
                    // Only Android exposes adbd's interface class.
                    MarkPhone(entry);
                }
            }

            foreach (PhoneEntry entry in entries.Values.ToList())
            {
                if (groups.ContainsKey(entry.Key))
                {
                    continue;
                }
                if (!entry.MissingSinceUtc.HasValue)
                {
                    entry.MissingSinceUtc = nowUtc;
                    entry.ClearReadings();
                    entry.SourceKey = NoSource;
                    entry.AdbFailing = false;
                }
                else if (nowUtc - entry.MissingSinceUtc.Value >= timings.ReconnectGrace)
                {
                    entries.Remove(entry.Key);
                }
            }
        }

        void UpdateAdbStates(DateTime nowUtc)
        {
            bool needsAdb = entries.Values.Any(e => !e.MissingSinceUtc.HasValue && e.Node.HasAdbInterface);
            IList<AdbTransport> transports = null;
            if (needsAdb)
            {
                AdbDeviceList list = adb.ListDevices() ?? new AdbDeviceList(AdbServerState.Unresponsive, null);
                transports = list.Transports;
                if (list.State == AdbServerState.NotRunning)
                {
                    // Only when nothing listens: a server that is slow or failing is left alone.
                    StartServerInBackground(nowUtc);
                }
            }

            foreach (PhoneEntry entry in entries.Values)
            {
                entry.AdbSerial = null;
                if (entry.MissingSinceUtc.HasValue)
                {
                    continue;
                }
                UsbPhoneNode node = entry.Node;
                if (!node.HasAdbInterface)
                {
                    entry.AdbState = AdbLinkState.NoInterface;
                }
                else if (node.Serial == null || entry.MergedDuplicate || entry.SerialConflict || AdbTransport.IsNonUsbName(node.Serial))
                {
                    // A USB serial spelled like an emulator or network transport could match one of those.
                    entry.AdbState = AdbLinkState.Ambiguous;
                }
                else if (transports == null)
                {
                    entry.AdbState = AdbLinkState.ServerUnavailable;
                }
                else
                {
                    // The serial is not an emulator, network or wireless name, so only a USB transport can match.
                    List<AdbTransport> matches = transports
                        .Where(t => string.Equals(t.Serial, node.Serial, StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    if (matches.Count == 0)
                    {
                        entry.AdbState = AdbLinkState.NotListed;
                    }
                    else if (matches.Count > 1)
                    {
                        entry.AdbState = AdbLinkState.Ambiguous;
                    }
                    else
                    {
                        // The list's model is not used: it is not confirmed to come from this USB device.
                        AdbTransport match = matches[0];
                        switch (match.State)
                        {
                            case "device":
                                entry.AdbState = AdbLinkState.Online;
                                entry.AdbSerial = match.Serial;
                                break;
                            case "unauthorized":
                                entry.AdbState = AdbLinkState.Unauthorized;
                                break;
                            default:
                                entry.AdbState = AdbLinkState.Offline;
                                break;
                        }
                    }
                }
            }
        }

        /// <summary>
        /// The phone keeps its slot, because the order must survive a USB mode change, but what was recorded
        /// belongs to the earlier connection: Windows cannot tell a mode change from another device with the
        /// same vendor and serial. It is kept only if the next ADB reading shows the same boot ID.
        /// </summary>
        void BeginArrivalCheck(PhoneEntry entry, DateTime nowUtc)
        {
            entry.ClearReadings();
            entry.SourceKey = NoSource;
            entry.AdbFailing = false;
            if (entry.BootId == null)
            {
                // Nothing could show continuity, so the history starts again.
                StartFresh(entry, false, nowUtc);
            }
            else if (!entry.ArrivalCheckSinceUtc.HasValue)
            {
                entry.ArrivalCheckSinceUtc = nowUtc;
            }
        }

        /// <summary>No ADB reading confirmed the phone in time (for example, USB debugging was turned off).</summary>
        void EndOverdueArrivalChecks(DateTime nowUtc)
        {
            foreach (PhoneEntry entry in entries.Values)
            {
                if (entry.ArrivalCheckSinceUtc.HasValue && nowUtc - entry.ArrivalCheckSinceUtc.Value >= timings.ArrivalCheckTimeout)
                {
                    StartFresh(entry, false, nowUtc);
                }
            }
        }

        /// <summary>
        /// Drops everything recorded for the earlier connection. A device shown to be different by its boot
        /// ID is a new connection, so it also moves to its own arrival position.
        /// </summary>
        void StartFresh(PhoneEntry entry, bool newConnection, DateTime nowUtc)
        {
            entry.ClearReadings();
            entry.History.Clear();
            entry.RateHistory.Clear();
            entry.NextHistoryUtc = DateTime.MinValue;
            entry.TelemetryModel = null;
            entry.BootId = null;
            entry.ArrivalCheckSinceUtc = null;
            if (newConnection)
            {
                entry.ArrivalUtc = entry.Node.ArrivalUtc ?? nowUtc;
                entry.Ordinal = ++nextOrdinal;
            }
        }

        List<PhoneEntry> VisibleEntries()
        {
            return entries.Values
                .Where(e => e.Classification == PhoneClass.Phone)
                .OrderBy(e => e.ArrivalUtc)
                .ThenBy(e => e.Ordinal)
                .Take(MaximumVisiblePhones)
                .ToList();
        }

        List<ReadJob> StartJobs(List<PhoneEntry> visible)
        {
            List<ReadJob> jobs = new List<ReadJob>();
            foreach (PhoneEntry entry in visible)
            {
                if (entry.MissingSinceUtc.HasValue)
                {
                    continue;
                }
                string portablePath = PortableDevicePath(entry);
                string portableKey = portablePath == null ? null : PortableDevicePrefix + portablePath;
                string sourceKey = entry.AdbState == AdbLinkState.Online ? AdbPrefix + entry.AdbSerial : portableKey ?? NoSource;
                if (!string.Equals(entry.SourceKey, sourceKey, StringComparison.OrdinalIgnoreCase))
                {
                    // A mode or authorization change: readings from the old source must not linger.
                    entry.ClearReadings();
                    entry.SourceKey = sourceKey;
                    entry.AdbFailing = false;
                }
                if (entry.ArrivalCheckSinceUtc.HasValue)
                {
                    // Only an ADB reading can show that this is the same phone; nothing else is applied meanwhile.
                    if (entry.AdbState == AdbLinkState.Online)
                    {
                        AddJob(jobs, JobKind.Adb, entry, sourceKey, sourceKey, entry.AdbSerial, null);
                    }
                }
                else if (entry.AdbState == AdbLinkState.Online)
                {
                    AddJob(jobs, JobKind.Adb, entry, sourceKey, sourceKey, entry.AdbSerial, null);
                    if (entry.AdbFailing && portableKey != null)
                    {
                        // ADB lists the phone but its reads fail: show basic readings from the USB mode
                        // meanwhile, while ADB is still tried every cycle.
                        AddJob(jobs, JobKind.PortableDevice, entry, portableKey, sourceKey, null, portablePath);
                    }
                }
                else if (portableKey != null)
                {
                    AddJob(jobs, JobKind.PortableDevice, entry, portableKey, sourceKey, null, portablePath);
                }
            }

            // Phones known only through WPD are classified before they can take a slot.
            foreach (PhoneEntry entry in entries.Values)
            {
                if (entry.Classification != PhoneClass.Unknown || entry.MissingSinceUtc.HasValue)
                {
                    continue;
                }
                string path = PortableDevicePath(entry);
                if (path != null)
                {
                    AddJob(jobs, JobKind.Classify, entry, PortableDevicePrefix + path, PortableDevicePrefix + path, null, path);
                }
            }
            return jobs;
        }

        static string PortableDevicePath(PhoneEntry entry)
        {
            if (entry.MergedDuplicate || entry.Node.PortableDevicePaths.Count == 0)
            {
                return null;
            }
            return entry.Node.PortableDevicePaths.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).First();
        }

        /// <param name="busyKey">The device route; a read still blocked on it from an earlier cycle is not started again.</param>
        /// <param name="sourceKey">The phone's source when the read starts; the result is dropped if it has changed.</param>
        void AddJob(List<ReadJob> jobs, JobKind kind, PhoneEntry entry, string busyKey, string sourceKey, string serial, string portablePath)
        {
            lock (busyLock)
            {
                if (!busyDescriptors.Add(busyKey))
                {
                    return;
                }
            }
            Func<ReadResult> read;
            if (kind == JobKind.Adb)
            {
                read = () => new ReadResult { Adb = ReadAdb(serial) };
            }
            else
            {
                read = () => new ReadResult { PortableDevice = portableDevices.Read(portablePath) };
            }
            Task<ReadResult> task = Task.Run(() =>
            {
                try
                {
                    return read();
                }
                catch (Exception ex)
                {
                    return new ReadResult { Error = ex };
                }
                finally
                {
                    lock (busyLock)
                    {
                        busyDescriptors.Remove(busyKey);
                    }
                }
            });
            jobs.Add(new ReadJob
            {
                Kind = kind,
                Key = entry.Key,
                SourceKey = sourceKey,
                Serial = serial,
                InstanceId = entry.Node.InstanceId,
                ArrivalUtc = entry.Node.ArrivalUtc,
                PortablePath = portablePath,
                Task = task
            });
        }

        /// <summary>
        /// A read is routed by serial (ADB) or by interface path (WPD), not by USB connection. If the phone is
        /// replaced by another device with the same serial or path, or reconnects, between discovery and the
        /// read, the result belongs to the new connection. A fresh scan after the wait keeps a captured result
        /// only if exactly the same USB connection is still there. Otherwise, including when the scan fails,
        /// the read counts as failed.
        /// </summary>
        void ConfirmResults(List<ReadJob> jobs)
        {
            List<ReadJob> succeeded = jobs.Where(j => j.Outcome != null).ToList();
            if (succeeded.Count == 0)
            {
                return;
            }
            IList<UsbPhoneNode> after = null;
            try
            {
                after = scanner.Scan();
            }
            catch (Exception ex)
            {
                Debug.WriteLine("USB phone discovery failed after reads: " + ex.Message);
            }
            foreach (ReadJob job in succeeded)
            {
                bool confirmed = job.Kind == JobKind.Adb ? IsSameAdbDevice(after, job) : IsSamePortableDevice(after, job);
                if (!confirmed)
                {
                    Debug.WriteLine("Android result for " + job.Key + " dropped: its USB device could not be confirmed.");
                    job.Outcome = null;
                }
            }
        }

        static bool IsSamePortableDevice(IList<UsbPhoneNode> nodes, ReadJob job)
        {
            if (nodes == null)
            {
                return false;
            }
            List<UsbPhoneNode> owners = nodes
                .Where(n => n.PortableDevicePaths.Contains(job.PortablePath, StringComparer.OrdinalIgnoreCase))
                .ToList();
            return owners.Count == 1 && IsSameConnection(owners[0], job);
        }

        /// <summary>
        /// The same device, connected throughout: a disconnect and reconnect during the read gives it a new
        /// arrival time, even with the same instance ID. Without an arrival time, continuity cannot be shown.
        /// </summary>
        static bool IsSameConnection(UsbPhoneNode node, ReadJob job)
        {
            return string.Equals(node.InstanceId, job.InstanceId, StringComparison.OrdinalIgnoreCase)
                && job.ArrivalUtc.HasValue
                && node.ArrivalUtc == job.ArrivalUtc;
        }

        static bool IsSameAdbDevice(IList<UsbPhoneNode> nodes, ReadJob job)
        {
            if (nodes == null)
            {
                return false;
            }
            List<UsbPhoneNode> sameSerial = nodes
                .Where(n => string.Equals(n.Serial, job.Serial, StringComparison.OrdinalIgnoreCase))
                .ToList();
            // A second device with the serial present at the same time is refused by the ADB server ("more
            // than one device"), so a swap must disconnect the original phone, and the arrival time shows that.
            return sameSerial.Count == 1
                && sameSerial[0].HasAdbInterface
                && IsSameConnection(sameSerial[0], job);
        }

        AdbBatteryReading ReadAdb(string serial)
        {
            string output = adb.Exec(serial, AdbTelemetry.TelemetryCommand, timings.AdbCommandTimeout);
            AdbBatteryReading reading = AdbTelemetry.ParseTelemetry(output);
            if (reading == null)
            {
                throw new AdbProtocolException("Incomplete battery telemetry.");
            }
            return reading;
        }

        void WaitForJobs(List<ReadJob> jobs)
        {
            if (jobs.Count == 0)
            {
                return;
            }
            // Jobs never fault (errors are returned), so WaitAll only reports whether all finished in time.
            Task.WaitAll(jobs.Select(j => (Task)j.Task).ToArray(), timings.ReadTimeout);
            foreach (ReadJob job in jobs)
            {
                // Captured once: a read that finishes after this point is never applied or confirmed.
                ReadResult result = job.Task.Status == TaskStatus.RanToCompletion ? job.Task.Result : null;
                if (result != null && result.Error != null)
                {
                    Debug.WriteLine("Android read failed for " + job.Key + ": " + result.Error.Message);
                    result = null;
                }
                job.Outcome = result;
            }
        }

        void ApplyResults(List<ReadJob> jobs, DateTime nowUtc)
        {
            // A phone's ADB job is queued before its WPD fallback, so a full reading wins over a basic one.
            HashSet<string> fullReadings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ReadJob job in jobs)
            {
                PhoneEntry entry;
                if (!entries.TryGetValue(job.Key, out entry) || entry.MissingSinceUtc.HasValue)
                {
                    continue;
                }
                ReadResult result = job.Outcome;
                bool sameSource = string.Equals(entry.SourceKey, job.SourceKey, StringComparison.OrdinalIgnoreCase);

                switch (job.Kind)
                {
                    case JobKind.Adb:
                        if (!sameSource)
                        {
                            // The phone switched source while this read was running.
                            break;
                        }
                        entry.AdbFailing = result == null;
                        if (result != null)
                        {
                            CheckContinuity(entry, result.Adb.BootId, nowUtc);
                            ApplyAdbReading(entry, result.Adb, nowUtc);
                            fullReadings.Add(entry.Key);
                        }
                        else if (entry.ReadingKind == AndroidTelemetrySource.Adb)
                        {
                            // Keep the last percentage until it expires, but not a status or current that
                            // this poll could not confirm. The graph then reports the ADB error.
                            entry.ChargeStatus = null;
                            entry.CurrentMilliamps = null;
                            entry.Simulated = false;
                            entry.ReadingKind = AndroidTelemetrySource.None;
                        }
                        break;

                    case JobKind.Classify:
                        if (entry.Classification != PhoneClass.Unknown)
                        {
                            break;
                        }
                        if (result == null || result.PortableDevice == null || !result.PortableDevice.DeviceType.HasValue)
                        {
                            // The device may still be opening its session; give up after a few cycles.
                            entry.ClassifyAttempts++;
                            if (entry.ClassifyAttempts >= MaximumClassifyAttempts)
                            {
                                entry.Classification = PhoneClass.NotPhone;
                            }
                            break;
                        }
                        if (!result.PortableDevice.CanBePhone)
                        {
                            entry.Classification = PhoneClass.NotPhone;
                            break;
                        }
                        MarkPhone(entry);
                        // The classification read is also the phone's first WPD reading.
                        entry.SourceKey = job.SourceKey;
                        ApplyPortableReading(entry, result.PortableDevice, nowUtc);
                        break;

                    default:
                        if (result != null && result.PortableDevice != null && sameSource && !fullReadings.Contains(entry.Key))
                        {
                            ApplyPortableReading(entry, result.PortableDevice, nowUtc);
                        }
                        break;
                }
            }
        }

        /// <summary>
        /// A confirmed ADB reading carries the phone's boot ID. The same ID ends an arrival check. A different
        /// one means another device (or a restart), so nothing recorded before is kept. While checking, a
        /// reading without an ID cannot show continuity either.
        /// </summary>
        void CheckContinuity(PhoneEntry entry, string bootId, DateTime nowUtc)
        {
            bool checking = entry.ArrivalCheckSinceUtc.HasValue;
            if (bootId != null && string.Equals(bootId, entry.BootId, StringComparison.OrdinalIgnoreCase))
            {
                entry.ArrivalCheckSinceUtc = null;
            }
            else if (checking || (bootId != null && entry.BootId != null))
            {
                StartFresh(entry, bootId != null, nowUtc);
            }
        }

        void MarkPhone(PhoneEntry entry)
        {
            entry.Classification = PhoneClass.Phone;
            knownPhones.Add(entry.Key);
        }

        static void ApplyAdbReading(PhoneEntry entry, AdbBatteryReading reading, DateTime nowUtc)
        {
            entry.ClearReadings();
            entry.ReadingKind = AndroidTelemetrySource.Adb;
            entry.ReadingUtc = nowUtc;
            entry.Percent = reading.Percent;
            entry.ChargeStatus = reading.ChargeStatus;
            entry.CurrentMilliamps = reading.CurrentMilliamps;
            entry.Simulated = reading.Simulated;
            if (!string.IsNullOrWhiteSpace(reading.Model))
            {
                entry.TelemetryModel = reading.Model;
            }
            if (reading.BootId != null)
            {
                entry.BootId = reading.BootId;
            }
        }

        /// <summary>Basic readings replace every field, so no ADB-only value survives a fallback.</summary>
        static void ApplyPortableReading(PhoneEntry entry, PortableDeviceInfo info, DateTime nowUtc)
        {
            entry.ClearReadings();
            entry.ReadingKind = AndroidTelemetrySource.PortableDevice;
            entry.ReadingUtc = nowUtc;
            entry.Percent = info.PowerLevel;
            if (!string.IsNullOrWhiteSpace(info.Model))
            {
                entry.TelemetryModel = info.Model;
            }
        }

        void StartServerInBackground(DateTime nowUtc)
        {
            if (starter == null || nowUtc < nextServerStartUtc || (serverStart != null && !serverStart.IsCompleted))
            {
                return;
            }
            nextServerStartUtc = nowUtc + timings.ServerStartBackoff;
            // adb start-server can take seconds; WPD phones keep updating and a later cycle finds the server.
            serverStart = Task.Run(() =>
            {
                try
                {
                    starter.TryStartServer();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("adb start-server failed: " + ex.Message);
                }
            });
        }

        void ExpireReadings(DateTime nowUtc)
        {
            foreach (PhoneEntry entry in entries.Values)
            {
                if (entry.ReadingUtc.HasValue && nowUtc - entry.ReadingUtc.Value > timings.ReadingLifetime)
                {
                    entry.ClearReadings();
                }
            }
        }

        /// <summary>
        /// Each phone samples on its own schedule from its first reading, so a new phone gets its first
        /// point as soon as it has a percentage or charge rate. After that, a missing reading is stored as
        /// a gap. The percentage and rate histories are sampled together, so they always line up.
        /// </summary>
        void SampleHistory(DateTime nowUtc)
        {
            foreach (PhoneEntry entry in entries.Values)
            {
                if (entry.Classification != PhoneClass.Phone || nowUtc < entry.NextHistoryUtc)
                {
                    continue;
                }
                bool missing = entry.MissingSinceUtc.HasValue;
                float? percent = missing ? null : entry.Percent;
                int? rate = missing ? null : entry.CurrentMilliamps;
                // ADB often lists a new phone a poll or two after it appears on USB. A history that opened
                // with that gap would show it across a wide share of the graph while samples are few.
                if (!percent.HasValue && !rate.HasValue && entry.History.Count == 0)
                {
                    continue;
                }
                AppendHistory(entry, percent, rate);
                entry.NextHistoryUtc = nowUtc + timings.HistoryInterval;
            }
        }

        void AppendHistory(PhoneEntry entry, float? percent, int? rate)
        {
            entry.History.Add(percent);
            entry.RateHistory.Add(rate);
            int excess = entry.History.Count - Math.Max(1, timings.HistoryCapacity);
            if (excess > 0)
            {
                entry.History.RemoveRange(0, excess);
                entry.RateHistory.RemoveRange(0, excess);
            }
        }

        List<AndroidDeviceSnapshot> BuildSnapshots(List<PhoneEntry> visible)
        {
            List<AndroidDeviceSnapshot> result = new List<AndroidDeviceSnapshot>();
            foreach (PhoneEntry entry in visible)
            {
                AndroidTelemetrySource source = entry.ReadingUtc.HasValue ? entry.ReadingKind : AndroidTelemetrySource.None;
                // Until a new arrival is shown to be the same phone, what was recorded for the earlier connection
                // stays hidden; it is shown again if the boot ID matches.
                bool checking = entry.ArrivalCheckSinceUtc.HasValue;
                string model = checking ? entry.Node.Description : entry.TelemetryModel ?? entry.Node.Description;
                IList<float?> history = checking ? new List<float?>() : entry.History;
                IList<int?> rateHistory = checking ? new List<int?>() : entry.RateHistory;
                result.Add(new AndroidDeviceSnapshot(
                    entry.Key,
                    model,
                    source,
                    entry.AdbState,
                    entry.Percent,
                    entry.ChargeStatus,
                    entry.CurrentMilliamps,
                    entry.Simulated,
                    entry.MissingSinceUtc.HasValue || checking,
                    history,
                    rateHistory));
            }
            return result;
        }

        void Publish(List<AndroidDeviceSnapshot> list)
        {
            snapshots = new ReadOnlyCollection<AndroidDeviceSnapshot>(list);
            EventHandler handler = Updated;
            if (handler == null)
            {
                return;
            }
            foreach (EventHandler single in handler.GetInvocationList())
            {
                try
                {
                    single(this, EventArgs.Empty);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("Android snapshot subscriber failed: " + ex.Message);
                }
            }
        }

        public void Dispose()
        {
            if (disposed)
            {
                return;
            }
            disposed = true;
            Updated = null;
            stopSignal.Set();
            Thread thread = worker;
            // A blocked device read is abandoned rather than delaying shutdown; the thread is a background thread.
            if (thread == null || thread.Join(TimeSpan.FromSeconds(3)))
            {
                stopSignal.Dispose();
            }
        }
    }
}
