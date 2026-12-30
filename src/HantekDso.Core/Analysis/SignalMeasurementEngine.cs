using HantekDso.Core.Models;

namespace HantekDso.Core.Analysis;

/// <summary>
/// Automatic measurements computed on the PC from calibrated waveform data.
/// The crossing/hysteresis logic mirrors the reference host-side analysis for the DSO5000P:
/// 10% hysteresis, first full cycle width/duty and 10–90% rise time.
/// </summary>
public static class SignalMeasurementEngine
{
    public static SignalMeasurements? Measure(ReadOnlySpan<double> time, ReadOnlySpan<double> volts)
    {
        int n = Math.Min(time.Length, volts.Length);
        if (n < 4)
        {
            return null;
        }

        double vmax = double.NegativeInfinity;
        double vmin = double.PositiveInfinity;
        double sum = 0;
        double sumSquares = 0;
        for (int i = 0; i < n; i++)
        {
            double v = volts[i];
            if (v > vmax) vmax = v;
            if (v < vmin) vmin = v;
            sum += v;
            sumSquares += v * v;
        }

        double vpp = vmax - vmin;
        double mean = sum / n;
        double rms = Math.Sqrt(sumSquares / n);
        if (vpp <= 0)
        {
            return new SignalMeasurements(vpp, vmax, vmin, mean, rms, null, null, null, null, null);
        }

        double mid = (vmax + vmin) / 2.0;
        double hyst = vpp * 0.1;
        bool? state = null; // true = above, false = below
        List<int> rises = [];
        List<int> falls = [];
        for (int i = 0; i < n; i++)
        {
            bool above = volts[i] > mid + hyst;
            bool below = volts[i] < mid - hyst;
            if (above && state != true)
            {
                if (state == false)
                {
                    rises.Add(i);
                }

                state = true;
            }
            else if (below && state != false)
            {
                if (state == true)
                {
                    falls.Add(i);
                }

                state = false;
            }
        }

        double? period = null;
        double? frequency = null;
        double? width = null;
        double? duty = null;
        if (rises.Count >= 2)
        {
            double candidate = (time[rises[^1]] - time[rises[0]]) / (rises.Count - 1);
            if (candidate > 0)
            {
                period = candidate;
                frequency = 1.0 / candidate;
                int firstRise = rises[0];
                int firstFallAfter = -1;
                foreach (int fall in falls)
                {
                    if (fall > firstRise)
                    {
                        firstFallAfter = fall;
                        break;
                    }
                }

                if (firstFallAfter >= 0)
                {
                    double candidateWidth = time[firstFallAfter] - time[firstRise];
                    if (candidateWidth > 0 && candidateWidth < candidate)
                    {
                        width = candidateWidth;
                        duty = 100.0 * candidateWidth / candidate;
                    }
                }
            }
        }

        double? rise = null;
        double low = vmin + 0.1 * vpp;
        double high = vmin + 0.9 * vpp;
        if (rises.Count > 0)
        {
            int j0 = rises[0];
            while (j0 > 0 && volts[j0] > low)
            {
                j0--;
            }

            int j1 = j0;
            while (j1 < n - 1 && volts[j1] < high)
            {
                j1++;
            }

            double candidateRise = time[j1] - time[j0];
            if (j1 > j0 && (period is null || candidateRise < period.Value / 2.0))
            {
                rise = candidateRise;
            }
        }

        return new SignalMeasurements(vpp, vmax, vmin, mean, rms, frequency, period, width, duty, rise);
    }
}
