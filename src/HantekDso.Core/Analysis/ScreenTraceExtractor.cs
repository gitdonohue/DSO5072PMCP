using HantekDso.Core.Models;
using HantekDso.Core.Settings;

namespace HantekDso.Core.Analysis;

/// <summary>
/// Extracts CH1/CH2 traces from a scope screenshot. The scope refuses waveform reads while
/// stopped, so this is an approximate fallback with the same screen density (~40 px/div,
/// 50 px/div vertical, centre row 237), accurate to roughly 0.03 division.
/// </summary>
public static class ScreenTraceExtractor
{
    private const int ScreenW = Screenshot.Width;
    private const int ScreenH = Screenshot.Height;
    private const int CenterRow = 237;
    private const double PixelsPerDivisionX = 40.0;
    private const double PixelsPerDivisionY = 50.0;
    private const double CountsPerDivision = 25.0;

    public static Dictionary<int, double[]> ExtractCounts(Screenshot image, ScopeSettings settings)
    {
        Dictionary<int, double[]> result = [];
        bool menu = settings.Get("CONTROL-DISP-MENU", 1) == 1;
        int centerX = menu ? 335 : 399;
        double halfDivisions = menu ? 8.0 : 9.6;
        int x0 = (int)Math.Round(centerX - halfDivisions * PixelsPerDivisionX, MidpointRounding.ToEven) + 1;
        int x1 = (int)Math.Round(centerX + halfDivisions * PixelsPerDivisionX, MidpointRounding.ToEven);
        int width = x1 - x0;
        if (width <= 32)
        {
            return result;
        }

        const int y0 = 30;
        const int y1 = 446;
        int rows = y1 - y0;
        bool[,] mask = new bool[rows, width];
        double[] columnRow = new double[width];
        bool[] good = new bool[width];
        int[] goodColumns = new int[width];

        for (int channel = 1; channel <= 2; channel++)
        {
            if (!settings.ChannelEnabled(channel))
            {
                continue;
            }

            Array.Clear(mask);
            for (int y = 0; y < rows; y++)
            {
                int rowOffset = (y0 + y) * ScreenW * 3;
                for (int x = 0; x < width; x++)
                {
                    int px = rowOffset + (x0 + x) * 3;
                    int r = image.Rgb[px];
                    int g = image.Rgb[px + 1];
                    int b = image.Rgb[px + 2];
                    mask[y, x] = channel == 1
                        ? r > 170 && g > 170 && b < 90          // CH1 yellow
                        : r < 90 && g > 170 && b > 170;         // CH2 cyan
                }
            }

            // Filled overlays (e.g. a measurement bar) are rows that are mostly coloured.
            int run = 0;
            for (int y = 0; y < rows; y++)
            {
                int coloured = 0;
                for (int x = 0; x < width; x++)
                {
                    if (mask[y, x]) coloured++;
                }

                bool full = coloured / (double)width > 0.6;
                if (full)
                {
                    run++;
                    if (run > 6)
                    {
                        for (int yy = y - run + 1; yy <= y; yy++)
                        {
                            for (int x = 0; x < width; x++)
                            {
                                mask[yy, x] = false;
                            }
                        }
                    }
                }
                else
                {
                    run = 0;
                }
            }

            int goodCount = 0;
            for (int x = 0; x < width; x++)
            {
                // The trigger-level arrow is drawn in the channel colour over the rightmost ~16 px.
                if (x >= width - 16)
                {
                    good[x] = false;
                    continue;
                }

                double median = MedianRow(mask, rows, x);
                if (double.IsNaN(median))
                {
                    good[x] = false;
                    continue;
                }

                columnRow[x] = median + y0;
                good[x] = true;
                goodColumns[goodCount++] = x;
            }

            if (goodCount < 10)
            {
                continue;
            }

            // Linear interpolation across gaps, extending the first/last valid value to the edges.
            double[] interpolatedRows = new double[width];
            for (int k = 0; k < goodCount; k++)
            {
                int column = goodColumns[k];
                interpolatedRows[column] = columnRow[column];
            }

            int firstGood = goodColumns[0];
            for (int x = 0; x <= firstGood; x++)
            {
                interpolatedRows[x] = columnRow[firstGood];
            }

            int lastGood = goodColumns[goodCount - 1];
            for (int x = lastGood; x < width; x++)
            {
                interpolatedRows[x] = columnRow[lastGood];
            }

            for (int k = 0; k + 1 < goodCount; k++)
            {
                int left = goodColumns[k];
                int right = goodColumns[k + 1];
                double yLeft = columnRow[left];
                double yRight = columnRow[right];
                for (int x = left + 1; x < right; x++)
                {
                    double t = (x - left) / (double)(right - left);
                    interpolatedRows[x] = yLeft + (yRight - yLeft) * t;
                }
            }

            // Resample to the USB record density (200 points per division) in screen divisions.
            int n = (int)Math.Round(2.0 * halfDivisions * 200.0, MidpointRounding.ToEven);
            double[] counts = new double[n];
            int segment = 0;
            for (int i = 0; i < n; i++)
            {
                double targetDiv = (i - n / 2.0) / 200.0;
                double targetX = targetDiv * PixelsPerDivisionX + centerX - x0; // column coordinate
                if (targetX <= 0)
                {
                    counts[i] = RowToCounts(interpolatedRows[0]);
                    continue;
                }

                if (targetX >= width - 1)
                {
                    counts[i] = RowToCounts(interpolatedRows[width - 1]);
                    continue;
                }

                int col = (int)Math.Floor(targetX);
                while (segment < col && segment < width - 2)
                {
                    segment++;
                }

                col = Math.Clamp(col, 0, width - 2);
                double t = targetX - col;
                double row = interpolatedRows[col] + (interpolatedRows[col + 1] - interpolatedRows[col]) * t;
                counts[i] = RowToCounts(row);
            }

            result[channel] = counts;
        }

        return result;
    }

    private static double RowToCounts(double row) => (CenterRow - row) / PixelsPerDivisionY * CountsPerDivision;

    private static double MedianRow(bool[,] mask, int rows, int column)
    {
        // Collect row indices with a true pixel. Callers guarantee at least one.
        int count = 0;
        for (int y = 0; y < rows; y++)
        {
            if (mask[y, column]) count++;
        }

        if (count == 0)
        {
            return double.NaN;
        }

        int middle = count / 2;
        int seen = 0;
        int lower = 0;
        int upper = 0;
        for (int y = 0; y < rows; y++)
        {
            if (!mask[y, column]) continue;
            if (seen == middle - 1) lower = y;
            if (seen == middle)
            {
                upper = y;
                return count % 2 == 1 ? upper : (lower + upper) / 2.0;
            }

            seen++;
        }

        return upper;
    }
}
