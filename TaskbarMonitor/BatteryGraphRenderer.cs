using System;
using System.Collections.Generic;
using System.Drawing;

namespace TaskbarMonitor
{
    /// <summary>Shared battery plots, current-value bars and three-line labels.</summary>
    internal static class BatteryGraphRenderer
    {
        const int BarWidth = 4;
        public const int GraphGap = 10;

        public static void DrawLabels(Graphics graphics, int x, int y, int plotWidth, int height,
            GraphTheme theme, Font valueFont, Font titleFont, bool mouseOver, float? barFraction,
            string value, string status, string title)
        {
            if (barFraction.HasValue)
            {
                int barHeight = (int)Math.Round(Fraction(barFraction.Value) * height);
                using (SolidBrush bar = new SolidBrush(theme.BarColor))
                {
                    graphics.FillRectangle(bar, new Rectangle(x + plotWidth, y + height - barHeight, BarWidth, barHeight));
                }
            }

            string model = Fit(graphics, title, titleFont, plotWidth);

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
        public static float? DrawPercentHistory(Graphics graphics, int x, int y, int plotWidth, int height,
            IReadOnlyList<float?> history, float? percent, GraphTheme theme)
        {
            int count = Math.Min(history.Count, plotWidth);
            int first = history.Count - count;
            DrawColumns(graphics, theme, x, y, plotWidth, height, count, i =>
            {
                float? value = history[first + i];
                return value.HasValue ? Clamp(value.Value) / 100f : (float?)null;
            });
            return percent.HasValue ? Clamp(percent.Value) / 100f : (float?)null;
        }

        /// <summary>
        /// Fills one column per sample across the whole plot, oldest on the left, so the history fills the
        /// graph's section as the PC graphs' plots do. While there
        /// are fewer samples than pixel columns each sample is drawn wider. <paramref name="fraction"/> gives
        /// each sample's share of the height; null marks a gap, left blank.
        /// </summary>
        public static void DrawColumns(Graphics graphics, GraphTheme theme, int x, int y, int plotWidth, int height, int count, Func<int, float?> fraction)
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
