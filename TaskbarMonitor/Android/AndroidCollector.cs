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
            public string TelemetryModel;
            public string AdbListModel;
            public AdbLinkState AdbState;
            public string AdbSerial;

            public string ReadingSource = NoSource;
            public DateTime? ReadingUtc;
            public float? Percent;
            public AndroidChargeStatus? ChargeStatus;
            public int? CurrentMilliamps;
            public bool Simulated;
            public readonly List<float?> History = new List<float?>();
            public DateTime NextHistoryUtc = DateTime.MinValue;

            public void ClearReadings()
            {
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
            public string Descriptor;
            public Task<ReadResult> Task;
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
        readonly HashSet<string> busyDescriptors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        readonly object busyLock = new object();
        readonly ManualResetEvent stopSignal = new ManualResetEvent(false);
        long nextOrdinal;
        DateTime nextServerStartUtc = DateTime.MinValue;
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

            ApplyScan(scanner.Scan(), nowUtc);
            UpdateAdbStates(nowUtc);

            List<PhoneEntry> visible = VisibleEntries();
            List<ReadJob> jobs = StartJobs(visible);
            WaitForJobs(jobs);
            ApplyResults(jobs, nowUtc);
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
                if (!entries.TryGetValue(pair.Key, out entry))
                {
                    entry = new PhoneEntry
                    {
                        Key = pair.Key,
                        ArrivalUtc = pair.Value.Min(n => n.ArrivalUtc ?? nowUtc),
                        Ordinal = ++nextOrdinal,
                        Classification = PhoneClass.Unknown
                    };
                    entries.Add(pair.Key, entry);
                }
                entry.Node = node;
                entry.MergedDuplicate = pair.Value.Count > 1;
                entry.SerialConflict = node.Serial != null && keysBySerial[node.Serial].Count > 1;
                entry.MissingSinceUtc = null;
                if (pair.Value.Any(n => n.HasAdbInterface))
                {
                    // Only Android exposes adbd's interface class.
                    entry.Classification = PhoneClass.Phone;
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
                    entry.ReadingSource = NoSource;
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
                transports = adb.TryListDevices();
                if (transports == null && starter != null && nowUtc >= nextServerStartUtc)
                {
                    nextServerStartUtc = nowUtc + timings.ServerStartBackoff;
                    if (starter.TryStartServer())
                    {
                        transports = adb.TryListDevices();
                    }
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
                else if (node.Serial == null || entry.MergedDuplicate || entry.SerialConflict)
                {
                    entry.AdbState = AdbLinkState.Ambiguous;
                }
                else if (transports == null)
                {
                    entry.AdbState = AdbLinkState.ServerUnavailable;
                }
                else
                {
                    // Emulator and network transports never carry a USB device's serial, so they never match.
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
                        AdbTransport match = matches[0];
                        if (!string.IsNullOrWhiteSpace(match.Model))
                        {
                            entry.AdbListModel = match.Model;
                        }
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
                string descriptor;
                JobKind kind;
                string portablePath = PortableDevicePath(entry);
                if (entry.AdbState == AdbLinkState.Online)
                {
                    descriptor = AdbPrefix + entry.AdbSerial;
                    kind = JobKind.Adb;
                }
                else if (portablePath != null)
                {
                    descriptor = PortableDevicePrefix + portablePath;
                    kind = JobKind.PortableDevice;
                }
                else
                {
                    descriptor = NoSource;
                    kind = JobKind.Adb;
                }
                if (!string.Equals(entry.ReadingSource, descriptor, StringComparison.OrdinalIgnoreCase))
                {
                    // A mode or authorization change: readings from the old source must not linger.
                    entry.ClearReadings();
                    entry.ReadingSource = descriptor;
                }
                if (descriptor != NoSource)
                {
                    AddJob(jobs, kind, entry, descriptor, entry.AdbSerial, portablePath);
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
                    AddJob(jobs, JobKind.Classify, entry, PortableDevicePrefix + path, null, path);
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

        void AddJob(List<ReadJob> jobs, JobKind kind, PhoneEntry entry, string descriptor, string serial, string portablePath)
        {
            lock (busyLock)
            {
                // A read that is still blocked from an earlier cycle is not started again.
                if (!busyDescriptors.Add(descriptor))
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
                        busyDescriptors.Remove(descriptor);
                    }
                }
            });
            jobs.Add(new ReadJob { Kind = kind, Key = entry.Key, Descriptor = descriptor, Task = task });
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
        }

        void ApplyResults(List<ReadJob> jobs, DateTime nowUtc)
        {
            foreach (ReadJob job in jobs)
            {
                if (job.Task.Status != TaskStatus.RanToCompletion)
                {
                    // Late results are never applied; a later cycle starts a fresh read.
                    continue;
                }
                ReadResult result = job.Task.Result;
                PhoneEntry entry;
                if (!entries.TryGetValue(job.Key, out entry) || entry.MissingSinceUtc.HasValue)
                {
                    continue;
                }
                if (result.Error != null)
                {
                    Debug.WriteLine("Android read failed for " + job.Key + ": " + result.Error.Message);
                    continue;
                }
                if (job.Kind == JobKind.Classify)
                {
                    if (entry.Classification != PhoneClass.Unknown)
                    {
                        continue;
                    }
                    entry.Classification = result.PortableDevice.CanBePhone ? PhoneClass.Phone : PhoneClass.NotPhone;
                    if (entry.Classification != PhoneClass.Phone)
                    {
                        continue;
                    }
                    // Fall through: the classification read is also the phone's first WPD reading.
                    if (!string.Equals(entry.ReadingSource, job.Descriptor, StringComparison.OrdinalIgnoreCase))
                    {
                        entry.ClearReadings();
                        entry.ReadingSource = job.Descriptor;
                    }
                }
                if (!string.Equals(entry.ReadingSource, job.Descriptor, StringComparison.OrdinalIgnoreCase))
                {
                    // The phone switched source while this read was running.
                    continue;
                }

                entry.ClearReadings();
                entry.ReadingUtc = nowUtc;
                if (result.Adb != null)
                {
                    entry.Percent = result.Adb.Percent;
                    entry.ChargeStatus = result.Adb.ChargeStatus;
                    entry.CurrentMilliamps = result.Adb.CurrentMilliamps;
                    entry.Simulated = result.Adb.Simulated;
                    if (!string.IsNullOrWhiteSpace(result.Adb.Model))
                    {
                        entry.TelemetryModel = result.Adb.Model;
                    }
                }
                else if (result.PortableDevice != null)
                {
                    entry.Percent = result.PortableDevice.PowerLevel;
                    if (!string.IsNullOrWhiteSpace(result.PortableDevice.Model))
                    {
                        entry.TelemetryModel = result.PortableDevice.Model;
                    }
                }
            }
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
        /// Each phone samples on its own schedule from its first cycle, so a new phone gets its first
        /// point straight away. A missing reading is stored as a gap.
        /// </summary>
        void SampleHistory(DateTime nowUtc)
        {
            foreach (PhoneEntry entry in entries.Values)
            {
                if (entry.Classification != PhoneClass.Phone || nowUtc < entry.NextHistoryUtc)
                {
                    continue;
                }
                AppendHistory(entry, entry.MissingSinceUtc.HasValue ? null : entry.Percent);
                entry.NextHistoryUtc = nowUtc + timings.HistoryInterval;
            }
        }

        void AppendHistory(PhoneEntry entry, float? value)
        {
            entry.History.Add(value);
            int excess = entry.History.Count - Math.Max(1, timings.HistoryCapacity);
            if (excess > 0)
            {
                entry.History.RemoveRange(0, excess);
            }
        }

        List<AndroidDeviceSnapshot> BuildSnapshots(List<PhoneEntry> visible)
        {
            List<AndroidDeviceSnapshot> result = new List<AndroidDeviceSnapshot>();
            foreach (PhoneEntry entry in visible)
            {
                AndroidTelemetrySource source = AndroidTelemetrySource.None;
                if (entry.ReadingUtc.HasValue)
                {
                    if (entry.ReadingSource.StartsWith(AdbPrefix, StringComparison.Ordinal))
                    {
                        source = AndroidTelemetrySource.Adb;
                    }
                    else if (entry.ReadingSource.StartsWith(PortableDevicePrefix, StringComparison.Ordinal))
                    {
                        source = AndroidTelemetrySource.PortableDevice;
                    }
                }
                string model = entry.TelemetryModel ?? entry.AdbListModel ?? entry.Node.Description;
                result.Add(new AndroidDeviceSnapshot(
                    entry.Key,
                    model,
                    source,
                    entry.AdbState,
                    entry.Percent,
                    entry.ChargeStatus,
                    entry.CurrentMilliamps,
                    entry.Simulated,
                    entry.MissingSinceUtc.HasValue,
                    entry.History));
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
