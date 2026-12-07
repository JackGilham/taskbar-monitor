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
            DrawHistory(graphics, x, y, plotWidth, height, snapshot.History, theme);

            if (snapshot.Percent.HasValue)
            {
                int barHeight = (int)Math.Round(Clamp(snapshot.Percent.Value) * height / 100f);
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

        /// <summary>Draws the newest samples right-aligned, one pixel per sample, with gaps left blank.</summary>
        static void DrawHistory(Graphics graphics, int x, int y, int plotWidth, int height, IReadOnlyList<float?> history, GraphTheme theme)
        {
            int count = Math.Min(history.Count, plotWidth);
            int first = history.Count - count;
            int start = x + plotWidth - count;
            using (SolidBrush fill = new SolidBrush(theme.getNthColor(2, 0)))
            {
                int runStart = -1;
                for (int i = 0; i <= count; i++)
                {
                    bool hasValue = i < count && history[first + i].HasValue;
                    if (hasValue && runStart < 0)
                    {
                        runStart = i;
                    }
                    else if (!hasValue && runStart >= 0)
                    {
                        FillRun(graphics, fill, history, first, runStart, i, start, y, height);
                        runStart = -1;
                    }
                }
            }
        }

        static void FillRun(Graphics graphics, Brush fill, IReadOnlyList<float?> history, int first, int from, int to, int start, int y, int height)
        {
            // A single sample still gets a one-pixel-wide column.
            List<Point> points = new List<Point>();
            for (int i = from; i < to; i++)
            {
                int top = y + height - (int)Math.Round(Clamp(history[first + i].Value) * height / 100f);
                points.Add(new Point(start + i, top));
                if (to - from == 1)
                {
                    points.Add(new Point(start + i + 1, top));
                }
            }
            int right = to - from == 1 ? start + from + 1 : start + to - 1;
            points.Add(new Point(right, y + height));
            points.Add(new Point(start + from, y + height));
            graphics.FillPolygon(fill, points.ToArray());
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
