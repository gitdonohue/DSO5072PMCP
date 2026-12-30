using System.Globalization;

namespace HantekDso.Core.Settings;

/// <summary>Menu-index tables and labels used by the DSO5000P settings block.</summary>
public static class ScopeTables
{
    public const int CountsPerDivision = 25;
    public const int VerticalDivisions = 8;
    public const int HorizontalDivisions = 16;
    public const double HiddenMenuHorizontalDivisions = 19.2;

    public static readonly double[] VoltsPerDiv =
        [0.001, 0.002, 0.005, 0.01, 0.02, 0.05, 0.1, 0.2, 0.5, 1.0, 2.0, 5.0, 10.0];

    public const int MinVoltsPerDivIndex = 1; // 1 mV/div is not offered on DSO5000P firmware

    public static readonly double[] TimebaseSecondsPerDiv = BuildTimebase();

    public static readonly int[] ProbeFactors = [1, 10, 100, 1000];
    public static readonly string[] Coupling = ["DC", "AC", "GND"];
    public static readonly string[] TriggerTypes = ["Edge", "Video", "Pulse", "Slope", "Overtime", "Alternate"];
    public static readonly string[] TriggerModes = ["Auto", "Normal"];
    public static readonly string[] TriggerSources = ["CH1", "CH2", "EXT", "EXT/5", "AC50"];
    public static readonly string[] TriggerCouplings = ["DC", "AC", "Noise reject", "HF reject", "LF reject"];
    public static readonly string[] EdgeSlopes = ["Rising", "Falling"];
    public static readonly string[] TriggerStates = ["Stop", "Ready", "Auto", "Trig'd", "Scan", "Stop", "Armed"];
    public static readonly string[] AcquireModes = ["Normal", "Peak detect", "Average"];
    public static readonly int[] Averages = [4, 8, 16, 32, 64, 128, 256];
    public static readonly string[] AcquireTypes = ["Real time", "Equivalent time"];
    public static readonly int[] StoreDepthValues = [0, 2, 4];
    public static readonly string[] StoreDepthNames = ["4K", "20K", "40K"];
    public static readonly string[] VideoPolarity = ["Normal", "Inverted"];
    public static readonly string[] VideoStandard = ["NTSC", "PAL/SECAM"];
    public static readonly string[] VideoSync = ["All lines", "Line number", "Odd field", "Even field", "All fields"];
    public static readonly string[] PulsePolarity = ["Positive", "Negative"];
    public static readonly string[] WhenLabels = ["=", "≠", ">", "<"];

    public const int TriggerMenuId = 5;
    public const int AcquireMenuId = 17;
    public const int SaveRecallMenuId = 47;
    public const int CsvMenuId = 48;

    private static double[] BuildTimebase()
    {
        List<double> values = [];
        for (int exponent = -9; exponent <= 1; exponent++)
        {
            foreach (int mantissa in new[] { 2, 4, 8 })
            {
                double value = mantissa * Math.Pow(10.0, exponent);
                if (value <= 40.0)
                {
                    values.Add(Math.Round(value, 12));
                }
            }
        }

        return [.. values];
    }

    public static string TriggerStateText(int value) =>
        value >= 0 && value < TriggerStates.Length ? TriggerStates[value] : $"state {value}";

    public static int NearestTimebaseIndex(double secondsPerDiv)
    {
        if (!(secondsPerDiv > 0) || double.IsNaN(secondsPerDiv) || double.IsInfinity(secondsPerDiv))
        {
            throw new ArgumentOutOfRangeException(nameof(secondsPerDiv), "Timebase must be a positive number of seconds per division.");
        }

        int best = 0;
        double bestDistance = double.MaxValue;
        for (int i = 0; i < TimebaseSecondsPerDiv.Length; i++)
        {
            double distance = Math.Abs(Math.Log(TimebaseSecondsPerDiv[i] / secondsPerDiv));
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = i;
            }
        }

        return best;
    }

    public static int NearestVoltsPerDivIndex(double effectiveVoltsPerDiv, int probeFactor)
    {
        if (!(effectiveVoltsPerDiv > 0) || double.IsNaN(effectiveVoltsPerDiv) || double.IsInfinity(effectiveVoltsPerDiv))
        {
            throw new ArgumentOutOfRangeException(nameof(effectiveVoltsPerDiv), "Volts/div must be positive.");
        }

        double factor = ProbeFactors[Math.Clamp(ProbeIndex(probeFactor), 0, ProbeFactors.Length - 1)];
        int best = MinVoltsPerDivIndex;
        double bestDistance = double.MaxValue;
        for (int i = MinVoltsPerDivIndex; i < VoltsPerDiv.Length; i++)
        {
            double distance = Math.Abs(Math.Log(VoltsPerDiv[i] * factor / effectiveVoltsPerDiv));
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = i;
            }
        }

        return best;
    }

    public static int ProbeIndex(int probeFactor)
    {
        int index = Array.IndexOf(ProbeFactors, probeFactor);
        return index >= 0 ? index : 1;
    }

    public static int IndexOfIgnoreCase(string[] table, string? value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"A value for {parameterName} is required. Valid values: {string.Join(", ", table)}.", parameterName);
        }

        for (int i = 0; i < table.Length; i++)
        {
            if (string.Equals(table[i], value.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        throw new ArgumentException($"Unknown {parameterName} '{value}'. Valid values: {string.Join(", ", table)}.", parameterName);
    }
}

public static class ScopeFormat
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    public static string Si(double? value, string unit)
    {
        if (value is null || double.IsNaN(value.Value))
        {
            return "—";
        }

        double v = value.Value;
        if (v == 0)
        {
            return "0 " + unit;
        }

        (double scale, string prefix)[] prefixes =
        [
            (1e9, "G"), (1e6, "M"), (1e3, "k"), (1.0, ""), (1e-3, "m"), (1e-6, "µ"), (1e-9, "n"), (1e-12, "p"),
        ];
        double abs = Math.Abs(v);
        foreach ((double scale, string prefix) in prefixes)
        {
            if (abs >= scale * 0.99995)
            {
                double scaled = v / scale;
                return scaled.ToString("0.####", Invariant) + " " + prefix + unit;
            }
        }

        return v.ToString("0.###e0", Invariant) + " " + unit;
    }

    public static string Fixed(double? value, string unit, int significantDigits = 4)
    {
        if (value is null || double.IsNaN(value.Value))
        {
            return "—";
        }

        double v = value.Value;
        if (v == 0)
        {
            return "0 " + unit;
        }

        (double scale, string prefix)[] prefixes =
        [
            (1e9, "G"), (1e6, "M"), (1e3, "k"), (1.0, ""), (1e-3, "m"), (1e-6, "µ"), (1e-9, "n"), (1e-12, "p"),
        ];
        (double chosenScale, string chosenPrefix) = prefixes[^1];
        double abs = Math.Abs(v);
        foreach ((double scale, string prefix) in prefixes)
        {
            if (abs >= scale * 0.99995)
            {
                chosenScale = scale;
                chosenPrefix = prefix;
                break;
            }
        }

        double x = v / chosenScale;
        double ax = Math.Abs(x);
        int digits = significantDigits - 1;
        if (ax >= 100)
        {
            digits = significantDigits - 3;
        }
        else if (ax >= 10)
        {
            digits = significantDigits - 2;
        }

        digits = Math.Clamp(digits, 0, 6);
        return x.ToString("F" + digits.ToString(Invariant), Invariant) + " " + chosenPrefix + unit;
    }

    public static string Timebase(int index) =>
        index >= 0 && index < ScopeTables.TimebaseSecondsPerDiv.Length
            ? Si(ScopeTables.TimebaseSecondsPerDiv[index], "s") + "/div"
            : $"TB {index}";

    public static string EffectiveVoltsPerDiv(double voltsPerDiv) =>
        Si(voltsPerDiv, "V") + "/div";

    public static string TriggerModeOrState(int modeIndex) =>
        modeIndex >= 0 && modeIndex < ScopeTables.TriggerModes.Length ? ScopeTables.TriggerModes[modeIndex] : $"mode {modeIndex}";

    public static string DepthName(int value) => value switch
    {
        0 => "4K",
        2 => "20K",
        4 => "40K",
        _ => $"depth {value}",
    };
}
