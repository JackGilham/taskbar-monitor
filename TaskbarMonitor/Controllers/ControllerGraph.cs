using System;
using System.Drawing;

namespace TaskbarMonitor.Controllers
{
    internal static class ControllerGraph
    {
        const string Title = "8BitDo";
        static readonly string[] Labels = { "~100%", "On battery", "Charging", "Waiting", "Full" };

        public static int MeasureWidth(Graphics graphics, Font valueFont, Font titleFont, int historySize)
        {
            float width = graphics.MeasureString(Title, titleFont).Width;
            foreach (string text in Labels)
            {
                width = Math.Max(width, graphics.MeasureString(text, valueFont).Width);
            }
            return Math.Max(historySize, (int)Math.Ceiling(width) + 2) + BatteryGraphRenderer.GraphGap;
        }

        public static int FittingWidth(int width, int occupied, int available)
        {
            return available < 0 || width <= available - occupied ? width : 0;
        }

        public static void Draw(Graphics graphics, int width, int height, ControllerSnapshot snapshot,
            GraphTheme theme, Font valueFont, Font titleFont, bool mouseOver)
        {
            int plot = width - BatteryGraphRenderer.GraphGap;
            float? bar = BatteryGraphRenderer.DrawPercentHistory(graphics, 0, 0, plot, height,
                snapshot.History, snapshot.Percent, theme);
            BatteryGraphRenderer.DrawLabels(graphics, 0, 0, plot, height, theme, valueFont, titleFont,
                mouseOver, bar, snapshot.Value, snapshot.Status, Title);
        }
    }
}
