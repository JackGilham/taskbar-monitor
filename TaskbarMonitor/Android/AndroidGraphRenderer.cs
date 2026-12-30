using System;
using System.Collections.Generic;
using System.Drawing;

namespace TaskbarMonitor.Android
{
    /// <summary>
    /// Sizes and paints one Android battery graph. Sizing and painting share these methods so the
    /// rectangles reserved by the control are exactly the ones painted.
    /// </summary>
    public static class AndroidGraphRenderer
    {
        /// <summary>Gap after each graph, matching the stock graphs' HistorySize + 10 spacing.</summary>
        public const int GraphGap = BatteryGraphRenderer.GraphGap;

        /// <summary>
        /// Plot width that fits every possible value and status line at the current fonts and DPI,
        /// so the strip does not change width as readings change.
        /// </summary>
        public static int MeasurePlotWidth(Graphics graphics, Font valueFont, int historySize)
        {
            float widest = 0;
            foreach (string text in AndroidDeviceSnapshot.WidestTexts)
            {
                widest = Math.Max(widest, graphics.MeasureString(text, valueFont).Width);
            }
            // Text drives the width so labels are never clipped at high DPI or with larger theme fonts.
            return Math.Max((int)Math.Ceiling(widest) + 2, Math.Max(1, historySize));
        }

        public static int SlotWidth(int plotWidth)
        {
            return plotWidth + GraphGap;
        }

        /// <summary>
        /// Left edge of a phone's slot within the <paramref name="slots"/> reserved to the left of the PC
        /// graphs. Index 0, the oldest phone, sits next to the PC graphs, and newer phones stack to its left.
        /// </summary>
        public static int SlotLeft(int index, int slots, int plotWidth)
        {
            return (slots - 1 - index) * SlotWidth(plotWidth);
        }

        /// <summary>
        /// How many graphs, oldest first, fit in <paramref name="availableWidth"/> pixels. Null means the
        /// available width is unknown, so only the five-phone cap applies.
        /// </summary>
        public static int FittingCount(int phoneCount, int plotWidth, int? availableWidth)
        {
            int count = Math.Max(0, Math.Min(phoneCount, AndroidCollector.MaximumVisiblePhones));
            if (!availableWidth.HasValue || count == 0)
            {
                return count;
            }
            return Math.Min(count, Math.Max(0, availableWidth.Value) / SlotWidth(plotWidth));
        }

        public static void Draw(
            Graphics graphics,
            int x,
            int y,
            int plotWidth,
            int height,
            AndroidDeviceSnapshot snapshot,
            GraphTheme theme,
            Font valueFont,
            Font titleFont,
            bool mouseOver)
        {
            Draw(graphics, x, y, plotWidth, height, snapshot, theme, valueFont, titleFont, mouseOver, AndroidGraphMode.BatteryPercentage);
        }

        public static void Draw(
            Graphics graphics,
            int x,
            int y,
            int plotWidth,
            int height,
            AndroidDeviceSnapshot snapshot,
            GraphTheme theme,
            Font valueFont,
            Font titleFont,
            bool mouseOver,
            AndroidGraphMode mode)
        {
            // The current value's share of the plot height, drawn as a bar in the gap like the PC graphs.
            float? barFraction = mode == AndroidGraphMode.ChargeRate
                ? DrawRateHistory(graphics, x, y, plotWidth, height, snapshot, theme)
                : BatteryGraphRenderer.DrawPercentHistory(graphics, x, y, plotWidth, height, snapshot.History, snapshot.Percent, theme);
            BatteryGraphRenderer.DrawLabels(graphics, x, y, plotWidth, height, theme, valueFont, titleFont,
                mouseOver, barFraction, snapshot.ValueText, snapshot.StatusText, snapshot.Model);
        }

        public static string Fit(Graphics graphics, string text, Font font, int width)
        {
            return BatteryGraphRenderer.Fit(graphics, text, font, width);
        }

        /// <summary>
        /// Plots the charge rate for the phone's current regime: charging if the current rate is positive,
        /// discharging if it is negative. Without a current non-zero rate, the newest non-zero rate in view
        /// decides. Full height is the largest rate of that regime in view, including the current one, and
        /// samples from the other regime are drawn empty. Returns the current rate's share of the height.
        /// </summary>
        static float? DrawRateHistory(Graphics graphics, int x, int y, int plotWidth, int height, AndroidDeviceSnapshot snapshot, GraphTheme theme)
        {
            IReadOnlyList<int?> rates = snapshot.RateHistory;
            int count = Math.Min(rates.Count, plotWidth);
            int first = rates.Count - count;
            int regime = RateRegime(snapshot.CurrentMilliamps, rates, first);
            if (regime == 0)
            {
                return null;
            }
            long scale = InRegime(snapshot.CurrentMilliamps, regime);
            for (int i = first; i < rates.Count; i++)
            {
                scale = Math.Max(scale, InRegime(rates[i], regime));
            }
            if (scale == 0)
            {
                return null;
            }
            BatteryGraphRenderer.DrawColumns(graphics, theme, x, y, plotWidth, height, count, i =>
            {
                int? rate = rates[first + i];
                return rate.HasValue ? InRegime(rate, regime) / (float)scale : (float?)null;
            });
            return snapshot.CurrentMilliamps.HasValue ? InRegime(snapshot.CurrentMilliamps, regime) / (float)scale : (float?)null;
        }

        /// <summary>1 while charging, -1 while discharging, 0 if no non-zero rate is known.</summary>
        static int RateRegime(int? current, IReadOnlyList<int?> rates, int first)
        {
            if (current.HasValue && current.Value != 0)
            {
                return Math.Sign(current.Value);
            }
            for (int i = rates.Count - 1; i >= first; i--)
            {
                if (rates[i].HasValue && rates[i].Value != 0)
                {
                    return Math.Sign(rates[i].Value);
                }
            }
            return 0;
        }

        /// <summary>The rate's magnitude if it belongs to the regime, otherwise 0.</summary>
        static long InRegime(int? rate, int regime)
        {
            if (!rate.HasValue || Math.Sign(rate.Value) != regime)
            {
                return 0;
            }
            return Math.Abs((long)rate.Value);
        }
    }
}
