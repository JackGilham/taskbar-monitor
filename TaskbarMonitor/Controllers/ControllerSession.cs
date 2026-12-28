using System;
using System.Collections.Generic;
using System.Globalization;

namespace TaskbarMonitor.Controllers
{
    /// <summary>One Bluetooth connection. All times are monotonic milliseconds.</summary>
    internal sealed class ControllerSession
    {
        const int QuietPeriod = 10000;
        public const int MaximumReportGap = 250;
        const int SampleInterval = 60000;
        const int ReadingLifetime = 120000;
        const int HistoryCapacity = 240;

        readonly List<float?> history = new List<float?>();
        long? quietSince;
        long lastNeutral;
        long nextQuery;
        long nextSample;
        long? lastReading;
        int percent;
        bool charging;
        ControllerSnapshot snapshot;

        public event Action Interrupted;

        public void Interrupt()
        {
            if (quietSince.HasValue)
            {
                quietSince = null;
                Interrupted?.Invoke();
            }
        }

        public void Observe(byte[] data, int offset, int count, long now)
        {
            if (count >= 12 && data[offset] == 0x3f && IsNeutral(data, offset))
            {
                if (!quietSince.HasValue || now - lastNeutral >= MaximumReportGap)
                {
                    Interrupt();
                    quietSince = now;
                }
                lastNeutral = now;
                return;
            }

            Interrupt();
            if (count < 13)
            {
                return;
            }
            byte id = data[offset];
            // 0x3f has buttons at this offset. Only full reports and successful Switch
            // command replies carry battery and connection flags in their third byte.
            if (id != 0x30 && id != 0x31 &&
                !(id == 0x21 && count >= 15 && (data[offset + 13] & 0x80) != 0))
            {
                return;
            }
            int level = data[offset + 2] >> 5;
            if (level > 4)
            {
                return;
            }
            percent = level * 25;
            charging = (data[offset + 2] & 0x10) != 0;
            lastReading = now;
            nextQuery = now + SampleInterval;
        }

        static bool IsNeutral(byte[] report, int offset)
        {
            if (report[offset + 1] != 0 || report[offset + 2] != 0 || report[offset + 3] != 8)
            {
                return false;
            }
            // The 2C centres its four 16-bit axes at 0x8000 or 0x7ff0.
            for (int i = 4; i < 12; i += 2)
            {
                if (Math.Abs(BitConverter.ToUInt16(report, offset + i) - 32768) > 256)
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>Returns the deadline based on the last actual report, even if the UI fell behind.</summary>
        public long? TryReserveQuery(long now, bool passiveOnly)
        {
            if (passiveOnly || !quietSince.HasValue || now - quietSince.Value < QuietPeriod ||
                now - lastNeutral >= MaximumReportGap || now < nextQuery)
            {
                return null;
            }
            nextQuery = now + SampleInterval;
            return lastNeutral + MaximumReportGap;
        }

        public ControllerSnapshot Sample(long now)
        {
            bool fresh = lastReading.HasValue && now - lastReading.Value < ReadingLifetime;
            int? current = fresh ? percent : (int?)null;
            bool added = false;
            if (lastReading.HasValue && now >= nextSample)
            {
                // Do not fill suspended or missed minutes with the newest value.
                int skipped = history.Count == 0 ? 0 : (int)Math.Min(HistoryCapacity - 1, (now - nextSample) / SampleInterval);
                if (history.Count + skipped >= HistoryCapacity)
                {
                    history.RemoveRange(0, history.Count + skipped + 1 - HistoryCapacity);
                }
                for (int i = 0; i < skipped; i++)
                {
                    history.Add(null);
                }
                history.Add(current);
                nextSample = now + SampleInterval;
                added = true;
            }
            string status = !fresh ? "Waiting" : charging ? (percent == 100 ? "Full" : "Charging") : "On battery";
            if (!added && snapshot != null && snapshot.Percent == current && snapshot.Status == status)
            {
                return snapshot;
            }
            snapshot = new ControllerSnapshot(current, status, history);
            return snapshot;
        }
    }

    internal sealed class ControllerSnapshot
    {
        public ControllerSnapshot(int? percent, string status, List<float?> history)
        {
            Percent = percent;
            Status = status;
            Value = percent.HasValue ? "~" + percent.Value.ToString(CultureInfo.InvariantCulture) + "%" : "—";
            History = Array.AsReadOnly(history.ToArray());
        }

        public int? Percent { get; }
        public string Status { get; }
        public string Value { get; }
        public IReadOnlyList<float?> History { get; }
    }
}
