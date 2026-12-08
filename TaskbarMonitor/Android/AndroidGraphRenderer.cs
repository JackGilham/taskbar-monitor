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
        public const int GraphGap = 10;
        /// <summary>Width of the current-value bar drawn in the gap, as for the stock graphs.</summary>
        const int BarWidth = 4;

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
                : DrawPercentHistory(graphics, x, y, plotWidth, height, snapshot, theme);
            if (barFraction.HasValue)
            {
                int barHeight = (int)Math.Round(Fraction(barFraction.Value) * height);
                using (SolidBrush bar = new SolidBrush(theme.BarColor))
                {
                    graphics.FillRectangle(bar, new Rectangle(x + plotWidth, y + height - barHeight, BarWidth, barHeight));
                }
            }

            string value = snapshot.ValueText;
            string status = snapshot.StatusText;
            string model = Fit(graphics, snapshot.Model, titleFont, plotWidth);

            SizeF valueSize = graphics.MeasureString(value, valueFont);
            SizeF statusSize = graphics.MeasureString(status, valueFont);
            SizeF modelSize = graphics.MeasureString(model, titleFont);

            float top = y;
            float middle = y + height / 2f - statusSize.Height / 2f + 1;
            float bottom = y + height - modelSize.Height + 1;

            DrawCentered(graphics, value, valueFont, theme.TextColor, theme.TextShadowColor, x, plotWidth, top, valueSize, mouseOver);
            DrawCentered(graphics, status, valueFont, theme.TextColor, theme.TextShadowColor, x, plotWidth, middle, statusSize, mouseOver);
            DrawCentered(graphics, model, titleFont, theme.TitleColor, theme.TitleShadowColor, x, plotWidth, bottom, modelSize, mouseOver);
        }

        /// <summary>Plots the percentage history and returns the current percentage's share of the height.</summary>
        static float? DrawPercentHistory(Graphics graphics, int x, int y, int plotWidth, int height, AndroidDeviceSnapshot snapshot, GraphTheme theme)
        {
            IReadOnlyList<float?> history = snapshot.History;
            int count = Math.Min(history.Count, plotWidth);
            int first = history.Count - count;
            DrawColumns(graphics, theme, x, y, plotWidth, height, count, i =>
            {
                float? value = history[first + i];
                return value.HasValue ? Clamp(value.Value) / 100f : (float?)null;
            });
            return snapshot.Percent.HasValue ? Clamp(snapshot.Percent.Value) / 100f : (float?)null;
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
            DrawColumns(graphics, theme, x, y, plotWidth, height, count, i =>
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

        /// <summary>
        /// Fills one column per sample across the whole plot, oldest on the left, so the history fills the
        /// graph's section as the PC graphs' plots do. Samples arrive only every 30 seconds, so while there
        /// are fewer samples than pixel columns each sample is drawn wider. <paramref name="fraction"/> gives
        /// each sample's share of the height; null marks a gap, left blank.
        /// </summary>
        static void DrawColumns(Graphics graphics, GraphTheme theme, int x, int y, int plotWidth, int height, int count, Func<int, float?> fraction)
        {
            if (count <= 0)
            {
                return;
            }
            using (SolidBrush fill = new SolidBrush(theme.getNthColor(2, 0)))
            {
                for (int i = 0; i < count; i++)
                {
                    float? value = fraction(i);
                    if (!value.HasValue)
                    {
                        continue;
                    }
                    int left = x + i * plotWidth / count;
                    int right = x + (i + 1) * plotWidth / count;
                    int filled = (int)Math.Round(Fraction(value.Value) * height);
                    if (filled > 0)
                    {
                        graphics.FillRectangle(fill, new Rectangle(left, y + height - filled, right - left, filled));
                    }
                }
            }
        }

        static float Fraction(float value)
        {
            return Math.Max(0f, Math.Min(1f, value));
        }

        static void DrawCentered(Graphics graphics, string text, Font font, Color color, Color shadow, int x, int plotWidth, float top, SizeF size, bool mouseOver)
        {
            float left = x + plotWidth / 2f - size.Width / 2f;
            if (mouseOver)
            {
                using (SolidBrush shadowBrush = new SolidBrush(shadow))
                {
                    graphics.DrawString(text, font, shadowBrush, new RectangleF(left + 1, top + 1, size.Width, size.Height));
                }
            }
            using (SolidBrush brush = new SolidBrush(color))
            {
                graphics.DrawString(text, font, brush, new RectangleF(left, top, size.Width, size.Height));
            }
        }

        /// <summary>Longest model text measured; anything longer could never fit a graph.</summary>
        const int MaximumFitLength = 64;

        /// <summary>
        /// Shortens text with an ellipsis to fit the plot width. A binary search keeps the number of
        /// measurements logarithmic, since this runs on every paint.
        /// </summary>
        public static string Fit(Graphics graphics, string text, Font font, int width)
        {
            if (string.IsNullOrEmpty(text))
            {
                return "";
            }
            if (text.Length <= MaximumFitLength && graphics.MeasureString(text, font).Width <= width)
            {
                return text;
            }
            string best = "…";
            int low = 1;
            int high = Math.Min(text.Length - 1, MaximumFitLength);
            while (low <= high)
            {
                int length = (low + high) / 2;
                string candidate = text.Substring(0, length).TrimEnd() + "…";
                if (graphics.MeasureString(candidate, font).Width <= width)
                {
                    best = candidate;
                    low = length + 1;
                }
                else
                {
                    high = length - 1;
                }
            }
            return best;
        }

        static float Clamp(float percent)
        {
            return Math.Max(0f, Math.Min(100f, percent));
        }
    }
}
