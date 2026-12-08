using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;

namespace TaskbarMonitor.Android
{
    /// <summary>Android BatteryManager.BATTERY_STATUS_* values reported by <c>dumpsys battery</c>.</summary>
    public enum AndroidChargeStatus
    {
        Unknown = 1,
        Charging = 2,
        Discharging = 3,
        NotCharging = 4,
        Full = 5
    }

    /// <summary>What a phone's graph plots. Saved in the settings as a number, so values must not change.</summary>
    public enum AndroidGraphMode
    {
        /// <summary>Battery percentage, 0-100.</summary>
        BatteryPercentage = 0,
        /// <summary>
        /// Charge or discharge rate, depending on the phone's current regime. Full height is the largest
        /// rate of that kind in view.
        /// </summary>
        ChargeRate = 1
    }

    /// <summary>Where the readings in a snapshot came from.</summary>
    public enum AndroidTelemetrySource
    {
        /// <summary>No current source. A recent percentage may still be shown until it expires.</summary>
        None,
        /// <summary>Authorized USB ADB: percentage, charge status and net battery current.</summary>
        Adb,
        /// <summary>Windows Portable Devices in the phone's current USB mode: percentage and model.</summary>
        PortableDevice
    }

    /// <summary>Why full ADB readings are, or are not, available for a phone.</summary>
    public enum AdbLinkState
    {
        /// <summary>The USB device has no ADB interface, so USB debugging is off.</summary>
        NoInterface,
        /// <summary>An ADB interface is present but no ADB server could be reached.</summary>
        ServerUnavailable,
        /// <summary>The ADB server is running but has not listed this phone yet.</summary>
        NotListed,
        /// <summary>The phone has not authorized this PC for USB debugging.</summary>
        Unauthorized,
        /// <summary>ADB reports the phone offline, authorizing, connecting or in another non-device state.</summary>
        Offline,
        /// <summary>The phone's USB serial is missing or shared, so ADB results cannot be attributed to it.</summary>
        Ambiguous,
        /// <summary>The phone is online over USB ADB.</summary>
        Online
    }

    /// <summary>
    /// Immutable view of one phone published by <see cref="AndroidCollector"/> and painted by every
    /// taskbar control.
    /// </summary>
    public sealed class AndroidDeviceSnapshot
    {
        const string Unavailable = "—";

        public AndroidDeviceSnapshot(
            string key,
            string model,
            AndroidTelemetrySource source,
            AdbLinkState adbState,
            float? percent,
            AndroidChargeStatus? chargeStatus,
            int? currentMilliamps,
            bool simulated,
            bool reconnecting,
            IList<float?> history)
            : this(key, model, source, adbState, percent, chargeStatus, currentMilliamps, simulated, reconnecting, history, null)
        {
        }

        public AndroidDeviceSnapshot(
            string key,
            string model,
            AndroidTelemetrySource source,
            AdbLinkState adbState,
            float? percent,
            AndroidChargeStatus? chargeStatus,
            int? currentMilliamps,
            bool simulated,
            bool reconnecting,
            IList<float?> history,
            IList<int?> rateHistory)
        {
            Key = key;
            Model = string.IsNullOrWhiteSpace(model) ? "Android device" : model.Trim();
            Source = source;
            AdbState = adbState;
            Percent = percent;
            ChargeStatus = chargeStatus;
            CurrentMilliamps = currentMilliamps;
            Simulated = simulated;
            Reconnecting = reconnecting;
            History = new ReadOnlyCollection<float?>(new List<float?>(history ?? new float?[0]));
            RateHistory = new ReadOnlyCollection<int?>(new List<int?>(rateHistory ?? new int?[0]));
        }

        /// <summary>Stable physical identity of the phone (USB vendor and serial, or the USB instance ID).</summary>
        public string Key { get; }
        public string Model { get; }
        public AndroidTelemetrySource Source { get; }
        public AdbLinkState AdbState { get; }
        /// <summary>Battery percentage, 0-100.</summary>
        public float? Percent { get; }
        public AndroidChargeStatus? ChargeStatus { get; }
        /// <summary>Signed net battery current; positive while current flows into the battery.</summary>
        public int? CurrentMilliamps { get; }
        /// <summary>ADB reported a simulated battery state (<c>dumpsys battery set</c>).</summary>
        public bool Simulated { get; }
        /// <summary>
        /// The phone disappeared from USB and may be re-enumerating after a mode change, or has arrived again
        /// and is not yet shown to be the same phone.
        /// </summary>
        public bool Reconnecting { get; }
        /// <summary>Battery percentage samples, oldest first. Null marks a gap.</summary>
        public IReadOnlyList<float?> History { get; }
        /// <summary>
        /// Signed charge rate samples in mA, oldest first, taken with <see cref="History"/>. Null marks a gap,
        /// including readings without a rate.
        /// </summary>
        public IReadOnlyList<int?> RateHistory { get; }

        public string PercentText
        {
            get
            {
                return Percent.HasValue
                    ? Math.Round(Percent.Value).ToString("0", CultureInfo.InvariantCulture) + "%"
                    : Unavailable + "%";
            }
        }

        public string RateText
        {
            get
            {
                if (!CurrentMilliamps.HasValue)
                {
                    return Unavailable + " mA";
                }
                int value = CurrentMilliamps.Value;
                string sign = value > 0 ? "+" : value < 0 ? "−" : "";
                return sign + Math.Abs((long)value).ToString(CultureInfo.InvariantCulture) + " mA";
            }
        }

        /// <summary>Percentage and charge rate on one line.</summary>
        public string ValueText
        {
            get { return PercentText + "  " + RateText; }
        }

        public string StatusText
        {
            get
            {
                if (Reconnecting)
                {
                    return "Reconnecting";
                }
                if (Source == AndroidTelemetrySource.Adb)
                {
                    if (Simulated)
                    {
                        return "Simulated";
                    }
                    return ChargeStatusText(ChargeStatus);
                }
                // Without ADB there is no charge status, so say why full readings are missing.
                switch (AdbState)
                {
                    case AdbLinkState.Unauthorized:
                        return "Unauthorized";
                    case AdbLinkState.Offline:
                        return "ADB offline";
                    case AdbLinkState.ServerUnavailable:
                        return "No ADB";
                    case AdbLinkState.NoInterface:
                        return "USB debug off";
                    case AdbLinkState.Ambiguous:
                        return "Ambiguous ID";
                    case AdbLinkState.Online:
                        // Listed by ADB, but the last read failed or timed out.
                        return "ADB error";
                }
                return Source == AndroidTelemetrySource.None ? "No data" : Unavailable;
            }
        }

        public static string ChargeStatusText(AndroidChargeStatus? status)
        {
            if (!status.HasValue)
            {
                return Unavailable;
            }
            switch (status.Value)
            {
                case AndroidChargeStatus.Charging:
                    return "Charging";
                case AndroidChargeStatus.Discharging:
                    return "Discharging";
                case AndroidChargeStatus.NotCharging:
                    return "Not charging";
                case AndroidChargeStatus.Full:
                    return "Full";
                default:
                    return Unavailable;
            }
        }

        /// <summary>Largest current magnitude the parser accepts, in mA.</summary>
        static readonly string LargestRate = AdbTelemetry.MaximumCurrentMilliamps.ToString(CultureInfo.InvariantCulture);

        /// <summary>The widest strings the graph must fit, used to size graphs without jitter.</summary>
        public static readonly string[] WidestTexts =
        {
            "100%  −" + LargestRate + " mA",
            "100%  +" + LargestRate + " mA",
            "USB debug off",
            "Not charging",
            "Unauthorized",
            "Reconnecting",
            "Discharging",
            "Ambiguous ID"
        };
    }
}
