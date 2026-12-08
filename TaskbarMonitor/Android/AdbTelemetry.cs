using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace TaskbarMonitor.Android
{
    /// <summary>One line of the ADB server's <c>host:devices-l</c> reply.</summary>
    public sealed class AdbTransport
    {
        public AdbTransport(string serial, string state, string model)
        {
            Serial = serial;
            State = state;
            Model = model;
        }

        public string Serial { get; }
        /// <summary>ADB connection state, for example <c>device</c>, <c>unauthorized</c> or <c>offline</c>.</summary>
        public string State { get; }
        public string Model { get; }

        /// <summary>
        /// Whether a transport name belongs to an emulator (<c>emulator-5554</c>), a network connection
        /// (<c>host:port</c>) or wireless debugging (<c>adb-…._adb-tls-connect._tcp</c>). These can never
        /// stand for a USB phone, even if a USB serial has the same text. On Windows, <c>devices-l</c>
        /// carries no <c>usb:</c> field to confirm a USB transport directly.
        /// </summary>
        public static bool IsNonUsbName(string serial)
        {
            return string.IsNullOrEmpty(serial)
                || serial.StartsWith("emulator-", StringComparison.OrdinalIgnoreCase)
                || serial.IndexOf(':') >= 0
                || serial.IndexOf("._adb", StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }

    /// <summary>Battery readings parsed from one ADB telemetry command.</summary>
    public sealed class AdbBatteryReading
    {
        public string Model { get; internal set; }
        public float? Percent { get; internal set; }
        public AndroidChargeStatus? ChargeStatus { get; internal set; }
        /// <summary>Signed net battery current in microamps; positive while charging.</summary>
        public long? CurrentMicroamps { get; internal set; }
        /// <summary>The battery service reported <c>UPDATES STOPPED</c>, so level and status are simulated.</summary>
        public bool Simulated { get; internal set; }
        /// <summary>
        /// The kernel's random ID for the phone's current boot, lowercase, or null if unreadable. It stays the
        /// same across USB mode changes and differs between phones, so it shows whether a phone that arrives
        /// again under the same USB identity is the same one.
        /// </summary>
        public string BootId { get; internal set; }

        public int? CurrentMilliamps
        {
            get
            {
                if (!CurrentMicroamps.HasValue)
                {
                    return null;
                }
                return (int)Math.Round(CurrentMicroamps.Value / 1000.0, MidpointRounding.AwayFromZero);
            }
        }
    }

    /// <summary>Parses ADB server and device output. Pure functions so fixtures can test them.</summary>
    public static class AdbTelemetry
    {
        const string SectionModel = "@TM-MODEL";
        const string SectionBattery = "@TM-BATTERY";
        const string SectionCommandCurrent = "@TM-CMD-CURRENT";
        const string SectionSysfsCurrent = "@TM-SYSFS-CURRENT";
        const string SectionBoot = "@TM-BOOT";
        const string SectionEnd = "@TM-END";

        /// <summary>
        /// Largest charge rate shown, in mA. Graphs are sized for four digits, so larger values are
        /// treated as implausible.
        /// </summary>
        internal const int MaximumCurrentMilliamps = 9999;

        /// <summary>Largest accepted current in microamps: the largest that still rounds to <see cref="MaximumCurrentMilliamps"/>.</summary>
        internal const long MaximumCurrentMicroamps = MaximumCurrentMilliamps * 1000L + 499;

        /// <summary>
        /// One read-only shell command per poll. The sections are separated by marker lines so a
        /// truncated reply (for example after an unplug) is detected by the missing end marker.
        /// </summary>
        public const string TelemetryCommand =
            "echo " + SectionModel + ";getprop ro.product.model;" +
            "echo " + SectionBattery + ";dumpsys battery 2>/dev/null;" +
            "echo " + SectionCommandCurrent + ";cmd battery get current_now 2>/dev/null;" +
            "echo " + SectionSysfsCurrent + ";cat /sys/class/power_supply/battery/current_now 2>/dev/null;" +
            "echo " + SectionBoot + ";cat /proc/sys/kernel/random/boot_id 2>/dev/null;" +
            "echo " + SectionEnd;

        /// <summary>Parses the text of <c>host:devices-l</c>. Malformed lines are skipped.</summary>
        public static List<AdbTransport> ParseDeviceList(string text)
        {
            List<AdbTransport> devices = new List<AdbTransport>();
            if (string.IsNullOrEmpty(text))
            {
                return devices;
            }
            foreach (string rawLine in text.Split('\n'))
            {
                string line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith("List of devices", StringComparison.OrdinalIgnoreCase) || line.StartsWith("*", StringComparison.Ordinal))
                {
                    continue;
                }
                string[] tokens = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (tokens.Length < 2)
                {
                    continue;
                }
                string state = tokens[1];
                int next = 2;
                if (state == "no" && tokens.Length > 2 && tokens[2] == "permissions")
                {
                    state = "no permissions";
                    next = 3;
                }
                string model = null;
                for (int i = next; i < tokens.Length; i++)
                {
                    if (tokens[i].StartsWith("model:", StringComparison.Ordinal))
                    {
                        model = tokens[i].Substring("model:".Length).Replace('_', ' ');
                    }
                }
                devices.Add(new AdbTransport(tokens[0], state, model));
            }
            return devices;
        }

        /// <summary>
        /// Parses the reply to <see cref="TelemetryCommand"/>. Returns null when the reply is incomplete
        /// or the battery service dump is missing, so a partial read never replaces earlier readings.
        /// </summary>
        public static AdbBatteryReading ParseTelemetry(string output)
        {
            if (string.IsNullOrEmpty(output))
            {
                return null;
            }
            Dictionary<string, List<string>> sections = SplitSections(output);
            if (!sections.ContainsKey(SectionEnd) || !sections.ContainsKey(SectionBattery))
            {
                return null;
            }

            AdbBatteryReading reading = new AdbBatteryReading();
            List<string> modelLines;
            if (sections.TryGetValue(SectionModel, out modelLines))
            {
                foreach (string line in modelLines)
                {
                    if (line.Trim().Length > 0)
                    {
                        reading.Model = line.Trim();
                        break;
                    }
                }
            }

            if (!ParseBatteryDump(sections[SectionBattery], reading))
            {
                return null;
            }

            long? commandCurrent = ParseSingleInteger(sections, SectionCommandCurrent);
            long? sysfsCurrent = ParseSingleInteger(sections, SectionSysfsCurrent);
            reading.CurrentMicroamps = SelectCurrent(commandCurrent, sysfsCurrent, reading.Simulated);
            reading.BootId = ParseBootId(sections);
            return reading;
        }

        /// <summary>Accepts exactly one line holding a UUID, as the kernel prints it; anything else is null.</summary>
        static string ParseBootId(Dictionary<string, List<string>> sections)
        {
            List<string> lines;
            if (!sections.TryGetValue(SectionBoot, out lines))
            {
                return null;
            }
            List<string> values = lines.Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
            Guid parsed;
            if (values.Count != 1 || !Guid.TryParseExact(values[0], "D", out parsed))
            {
                return null;
            }
            return parsed.ToString("D");
        }

        /// <summary>
        /// Chooses the net battery current. <c>cmd battery get current_now</c> reports the health HAL value
        /// with Android's sign convention, so it is preferred. The sysfs node is the fallback.
        /// While updates are stopped, the service's value can be simulated, so only sysfs is used.
        /// </summary>
        internal static long? SelectCurrent(long? commandCurrent, long? sysfsCurrent, bool simulated)
        {
            // int.MinValue is the health HAL's "unsupported" marker; it is also outside the plausible range.
            if (!IsPlausibleCurrent(commandCurrent))
            {
                commandCurrent = null;
            }
            if (!IsPlausibleCurrent(sysfsCurrent))
            {
                sysfsCurrent = null;
            }
            if (simulated)
            {
                return sysfsCurrent;
            }
            // Some health HALs report 0 when current is unsupported; prefer a real sysfs value then.
            if (commandCurrent.HasValue && commandCurrent.Value != 0)
            {
                return commandCurrent;
            }
            if (sysfsCurrent.HasValue)
            {
                return sysfsCurrent;
            }
            return commandCurrent;
        }

        /// <summary>Range check without Math.Abs, which throws for long.MinValue.</summary>
        static bool IsPlausibleCurrent(long? microamps)
        {
            return microamps.HasValue && microamps.Value >= -MaximumCurrentMicroamps && microamps.Value <= MaximumCurrentMicroamps;
        }

        static bool ParseBatteryDump(List<string> lines, AdbBatteryReading reading)
        {
            bool header = false;
            int? level = null;
            int? scale = null;
            int? status = null;
            bool? present = null;
            foreach (string rawLine in lines)
            {
                string line = rawLine.Trim();
                if (line.StartsWith("Current Battery Service state", StringComparison.Ordinal))
                {
                    header = true;
                    continue;
                }
                if (line.StartsWith("(UPDATES STOPPED", StringComparison.Ordinal))
                {
                    reading.Simulated = true;
                    continue;
                }
                int colon = line.IndexOf(':');
                if (colon <= 0)
                {
                    continue;
                }
                string key = line.Substring(0, colon).Trim();
                string value = line.Substring(colon + 1).Trim();
                switch (key)
                {
                    case "level":
                        level = ParseInt(value);
                        break;
                    case "scale":
                        scale = ParseInt(value);
                        break;
                    case "status":
                        status = ParseInt(value);
                        break;
                    case "present":
                        bool parsedPresent;
                        if (bool.TryParse(value, out parsedPresent))
                        {
                            present = parsedPresent;
                        }
                        break;
                }
            }
            if (!header)
            {
                return false;
            }
            if (reading.Simulated || present == false)
            {
                return true;
            }
            if (level.HasValue && scale.HasValue && scale.Value > 0 && level.Value >= 0 && level.Value <= scale.Value)
            {
                reading.Percent = (float)(level.Value * 100.0 / scale.Value);
            }
            if (status.HasValue && status.Value >= (int)AndroidChargeStatus.Unknown && status.Value <= (int)AndroidChargeStatus.Full)
            {
                reading.ChargeStatus = (AndroidChargeStatus)status.Value;
            }
            return true;
        }

        static long? ParseSingleInteger(Dictionary<string, List<string>> sections, string name)
        {
            List<string> lines;
            if (!sections.TryGetValue(name, out lines))
            {
                return null;
            }
            long? found = null;
            foreach (string rawLine in lines)
            {
                string line = rawLine.Trim();
                if (line.Length == 0)
                {
                    continue;
                }
                long value;
                if (found.HasValue || !long.TryParse(line, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value))
                {
                    // Errors, usage text or more than one value mean the reading is not trustworthy.
                    return null;
                }
                found = value;
            }
            return found;
        }

        static int? ParseInt(string value)
        {
            int parsed;
            return int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out parsed) ? parsed : (int?)null;
        }

        static Dictionary<string, List<string>> SplitSections(string output)
        {
            Dictionary<string, List<string>> sections = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            List<string> current = null;
            foreach (string rawLine in output.Replace("\r", "").Split('\n'))
            {
                string trimmed = rawLine.Trim();
                if (trimmed.StartsWith("@TM-", StringComparison.Ordinal))
                {
                    if (sections.ContainsKey(trimmed))
                    {
                        // A repeated marker means the output is not ours; treat it as incomplete.
                        return new Dictionary<string, List<string>>(StringComparer.Ordinal);
                    }
                    current = new List<string>();
                    sections.Add(trimmed, current);
                    continue;
                }
                if (current != null)
                {
                    current.Add(rawLine);
                }
            }
            return sections;
        }
    }
}
