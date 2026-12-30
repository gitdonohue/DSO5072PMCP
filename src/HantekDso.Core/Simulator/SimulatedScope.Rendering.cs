using System.Globalization;
using HantekDso.Core.Models;
using HantekDso.Core.Settings;

namespace HantekDso.Core.Simulator;

public sealed partial class SimulatedScope
{
    private static readonly (byte R, byte G, byte B) Background = (9, 15, 28);
    private static readonly (byte R, byte G, byte B) PlotBackground = (11, 20, 36);
    private static readonly (byte R, byte G, byte B) GridMinor = (26, 44, 70);
    private static readonly (byte R, byte G, byte B) GridMajor = (42, 68, 104);
    private static readonly (byte R, byte G, byte B) PanelBackground = (14, 23, 42);
    private static readonly (byte R, byte G, byte B) BorderColor = (52, 78, 112);
    private static readonly (byte R, byte G, byte B) Ch1Color = (250, 204, 21);
    private static readonly (byte R, byte G, byte B) Ch2Color = (34, 211, 238);
    private static readonly (byte R, byte G, byte B) TextColor = (226, 232, 240);
    private static readonly (byte R, byte G, byte B) DimText = (148, 163, 184);
    private static readonly (byte R, byte G, byte B) AccentColor = (56, 189, 248);
    private static readonly (byte R, byte G, byte B) GreenColor = (52, 211, 153);
    private static readonly (byte R, byte G, byte B) RedColor = (248, 113, 113);

    /// <summary>
    /// Generates one channel's complete acquisition record as signed 16-bit counts (25 per division,
    /// including vertical position). The record is centred on the trigger and spans 50 divisions
    /// (4,000 / 20,000 / 40,000 points for 4K / 20K / 40K depth).
    /// </summary>
    private short[] GenerateFullRecordSamples(int channel, long seed)
    {
        int depth = GetInt("ACQURIE-STORE-DEPTH");
        double pointsPerDiv = depth switch
        {
            2 => 400.0,
            4 => 800.0,
            _ => 200.0,
        };
        int recordPoints = depth switch
        {
            2 => 20000,
            4 => 40000,
            _ => 4000,
        };
        int tbIndex = Math.Clamp(GetInt("HORIZ-TB"), 0, ScopeTables.TimebaseSecondsPerDiv.Length - 1);
        double secondsPerDiv = ScopeTables.TimebaseSecondsPerDiv[tbIndex];
        double dt = secondsPerDiv / pointsPerDiv;

        int sourceChannel = channel == 2 ? 1 : channel;
        int vbIndex = Math.Clamp(GetInt($"VERT-CH{sourceChannel + 1}-VB"), 0, ScopeTables.VoltsPerDiv.Length - 1);
        int probeIndex = Math.Clamp(GetInt($"VERT-CH{sourceChannel + 1}-PROBE"), 0, ScopeTables.ProbeFactors.Length - 1);
        double voltsPerDiv = ScopeTables.VoltsPerDiv[vbIndex] * ScopeTables.ProbeFactors[probeIndex];
        int position = (int)Get($"VERT-CH{sourceChannel + 1}-POS");

        short[] samples = new short[recordPoints];
        for (int i = 0; i < recordPoints; i++)
        {
            double time = (i - recordPoints / 2.0) * dt;
            double volts = channel == 2
                ? (SignalVolts(0, time, seed) + SignalVolts(1, time, seed)) / 2.0
                : SignalVolts(channel, time, seed);
            double counts = volts / voltsPerDiv * ScopeTables.CountsPerDivision + position;
            samples[i] = (short)Math.Clamp((int)Math.Round(counts, MidpointRounding.AwayFromZero), short.MinValue, short.MaxValue);
        }

        return samples;
    }

    /// <summary>Simulator support: full acquisition record for a physical channel (0 = CH1, 1 = CH2) using the current (frozen if stopped) seed.</summary>
    public short[] CaptureFullRecordSamples(int sourceChannel)
    {
        lock (_sync)
        {
            long seed = _frozen ? _frozenSeed : _acquisitionSeed;
            return GenerateFullRecordSamples(sourceChannel, seed);
        }
    }

    private sbyte[] GenerateChannelSamples(int channel, long seed)
    {
        int depth = GetInt("ACQURIE-STORE-DEPTH");
        double pointsPerDiv = depth switch
        {
            2 => 400.0,
            4 => 800.0,
            _ => 200.0,
        };
        double screenDivisions = GetInt("CONTROL-DISP-MENU") == 1 ? 16.0 : 19.2;
        int windowPoints = (int)Math.Round(pointsPerDiv * screenDivisions, MidpointRounding.AwayFromZero);
        int recordPoints = depth switch
        {
            2 => 20000,
            4 => 40000,
            _ => 4000,
        };
        int tbIndex = Math.Clamp(GetInt("HORIZ-TB"), 0, ScopeTables.TimebaseSecondsPerDiv.Length - 1);
        double secondsPerDiv = ScopeTables.TimebaseSecondsPerDiv[tbIndex];
        double dt = secondsPerDiv / pointsPerDiv;
        double triggerOffset = Get("HORIZ-TRIGTIME") * 1e-12;
        int windowStart = (int)Math.Round((recordPoints - windowPoints) / 2.0 + (dt > 0 ? triggerOffset / dt : 0), MidpointRounding.AwayFromZero);
        windowStart = Math.Clamp(windowStart, 0, Math.Max(0, recordPoints - windowPoints));

        short[] full = GenerateFullRecordSamples(channel, seed);
        sbyte[] samples = new sbyte[windowPoints];
        for (int i = 0; i < windowPoints; i++)
        {
            samples[i] = (sbyte)Math.Clamp((int)full[windowStart + i], -127, 127);
        }

        return samples;
    }

    private static double SignalVolts(int channel, double time, long seed)
    {
        double jitterPhase = (((seed % 251) + 251) % 251 - 125) / 125.0 * 0.0005;
        double omega = 2.0 * Math.PI * 1000.0 * time;
        if (channel == 0)
        {
            return 3.0 * Math.Sin(omega + jitterPhase);
        }

        // 1 kHz square, 3.3 Vpp, +1 V offset; its rising edge trails CH1's by ~80 us.
        double square = Math.Sin(omega - 0.5 + jitterPhase * 0.5) >= 0 ? 1.0 : -1.0;
        return 1.0 + 1.65 * square;
    }

    private byte[] BuildScreenshotBytes()
    {
        const int width = Screenshot.Width;
        const int height = Screenshot.Height;
        byte[] rgb = new byte[width * height * 3];
        Fill(rgb, width, height, 0, 0, width, height, Background);

        bool menuVisible = GetInt("CONTROL-DISP-MENU") == 1;
        int centerX = menuVisible ? 335 : 399;
        int centerY = 237;
        double halfDivisions = menuVisible ? 8.0 : 9.6;
        int x0 = (int)Math.Round(centerX - halfDivisions * 40.0, MidpointRounding.ToEven) + 1;
        int x1 = (int)Math.Round(centerX + halfDivisions * 40.0, MidpointRounding.ToEven);
        int top = centerY - 200;
        int bottom = centerY + 200;

        Fill(rgb, width, height, x0, top, x1 - x0 + 1, bottom - top + 1, PlotBackground);

        // Graticule: 40 px horizontally and 50 px vertically per division.
        for (int k = -10; k <= 10; k++)
        {
            int x = centerX + k * 40;
            if (x < x0 || x > x1)
            {
                continue;
            }

            bool major = k == 0;
            for (int y = top + 1; y < bottom; y++)
            {
                if (major || ((y - top) % 10) < 8)
                {
                    SetPixel(rgb, width, height, x, y, major ? GridMajor : GridMinor);
                }
            }
        }

        for (int k = -4; k <= 4; k++)
        {
            int y = centerY + k * 50;
            bool major = k == 0;
            for (int x = x0 + 1; x < x1; x++)
            {
                if (major || ((x - x0) % 10) < 8)
                {
                    SetPixel(rgb, width, height, x, y, major ? GridMajor : GridMinor);
                }
            }
        }

        // Plot border.
        DrawRect(rgb, width, height, x0, top, x1 - x0 + 1, bottom - top + 1, BorderColor);

        long seed = _frozen ? _frozenSeed : _acquisitionSeed;
        sbyte[]? ch1 = Get("VERT-CH1-DISP") != 0 ? GenerateChannelSamples(0, seed) : null;
        sbyte[]? ch2 = Get("VERT-CH2-DISP") != 0 ? GenerateChannelSamples(1, seed) : null;

        if (ch1 is not null)
        {
            DrawTrace(rgb, width, height, ch1, x0, x1, centerY, top, bottom, Ch1Color);
            DrawGroundMarker(rgb, width, height, x0, centerY - (int)Get("VERT-CH1-POS") * 2, top, bottom, Ch1Color);
        }

        if (ch2 is not null)
        {
            DrawTrace(rgb, width, height, ch2, x0, x1, centerY, top, bottom, Ch2Color);
            DrawGroundMarker(rgb, width, height, x0, centerY - (int)Get("VERT-CH2-POS") * 2, top, bottom, Ch2Color);
        }

        // Trigger-level marker at the right edge of the plot.
        int triggerSource = GetInt("TRIG-SRC");
        if (triggerSource is 0 or 1)
        {
            (byte R, byte G, byte B) markerColor = triggerSource == 0 ? Ch1Color : Ch2Color;
            int markerY = centerY - (int)Get("TRIG-VPOS") * 2;
            if (markerY >= top && markerY <= bottom)
            {
                for (int dx = 0; dx < 18; dx++)
                {
                    SetPixel(rgb, width, height, x1 - dx, markerY, markerColor);
                    SetPixel(rgb, width, height, x1 - dx, markerY + 1, markerColor);
                }

                for (int dy = 0; dy <= 6; dy++)
                {
                    for (int dx = 0; dx <= 6 - dy; dx++)
                    {
                        SetPixel(rgb, width, height, x1 - 18 - dx, markerY - dy, markerColor);
                        SetPixel(rgb, width, height, x1 - 18 - dx, markerY + 1 + dy, markerColor);
                    }
                }
            }
        }

        // Channel readouts in the strip above the plot, so they never cover the traces (or pollute
        // the screenshot trace-extraction fallback, which looks for trace-coloured pixels in the plot).
        double ch1Vdiv = ScopeTables.VoltsPerDiv[Math.Clamp(GetInt("VERT-CH1-VB"), 0, ScopeTables.VoltsPerDiv.Length - 1)] * ScopeTables.ProbeFactors[Math.Clamp(GetInt("VERT-CH1-PROBE"), 0, ScopeTables.ProbeFactors.Length - 1)];
        double ch2Vdiv = ScopeTables.VoltsPerDiv[Math.Clamp(GetInt("VERT-CH2-VB"), 0, ScopeTables.VoltsPerDiv.Length - 1)] * ScopeTables.ProbeFactors[Math.Clamp(GetInt("VERT-CH2-PROBE"), 0, ScopeTables.ProbeFactors.Length - 1)];
        if (ch1 is not null)
        {
            TinyFont5x7.DrawText(rgb, width, height, x0 + 2, 9, $"CH1 {FormatVolts(ch1Vdiv)} {ScopeTables.Coupling[Math.Clamp(GetInt("VERT-CH1-COUP"), 0, 2)]}", 2, Ch1Color);
        }

        if (ch2 is not null)
        {
            TinyFont5x7.DrawText(rgb, width, height, x0 + 2, 24, $"CH2 {FormatVolts(ch2Vdiv)} {ScopeTables.Coupling[Math.Clamp(GetInt("VERT-CH2-COUP"), 0, 2)]}", 1, Ch2Color);
        }

        // Side menu (roughly 144 px wide, like the scope's menu panel).
        if (menuVisible)
        {
            int menuX = x1 + 4;
            Fill(rgb, width, height, menuX, top, width - menuX, bottom - top + 1, PanelBackground);
            DrawLine(rgb, width, height, x1 + 1, top, x1 + 1, bottom, BorderColor);
            int tx = menuX + 10;
            int ty = top + 12;
            TinyFont5x7.DrawText(rgb, width, height, tx, ty, "SIMULATED", 2, AccentColor);
            ty += 26;
            TinyFont5x7.DrawText(rgb, width, height, tx, ty, "DSO5072P", 1, TextColor);
            ty += 10;
            DrawLine(rgb, width, height, menuX + 8, ty, width - 10, ty, BorderColor);
            ty += 12;

            int tbIndex = Math.Clamp(GetInt("HORIZ-TB"), 0, ScopeTables.TimebaseSecondsPerDiv.Length - 1);
            double tb = ScopeTables.TimebaseSecondsPerDiv[tbIndex];
            double triggerLevel = 0;
            if (triggerSource is 0 or 1)
            {
                int ch = triggerSource + 1;
                double vdiv = ch == 1 ? ch1Vdiv : ch2Vdiv;
                triggerLevel = ((int)Get("TRIG-VPOS") - (int)Get($"VERT-CH{ch}-POS")) * vdiv / 25.0;
            }

            string[] lines =
            [
                ch1 is not null ? $"CH1 {FormatVolts(ch1Vdiv)}" : "CH1 OFF",
                ch2 is not null ? $"CH2 {FormatVolts(ch2Vdiv)}" : "CH2 OFF",
                $"TB  {FormatTime(tb)}",
                triggerSource is 0 or 1 ? $"TRIG {FormatVolts(triggerLevel)}" : "TRIG EXT",
                $"MODE {ScopeTables.TriggerModes[Math.Clamp(GetInt("TRIG-MODE"), 0, 1)].ToUpperInvariant()}",
                $"DEPTH {ScopeFormat.DepthName(GetInt("ACQURIE-STORE-DEPTH"))}",
                $"ACQ {ScopeTables.AcquireModes[Math.Clamp(GetInt("ACQURIE-MODE"), 0, 2)].ToUpperInvariant()}",
                $"H-POS {FormatTime(Get("HORIZ-TRIGTIME") * 1e-12)}",
            ];
            foreach (string line in lines)
            {
                TinyFont5x7.DrawText(rgb, width, height, tx, ty, line, 1, DimText);
                ty += 12;
            }

            ty += 6;
            bool stopped = GetInt("TRIG-STATE") == 0;
            TinyFont5x7.DrawText(rgb, width, height, tx, ty, stopped ? "STOPPED" : "RUNNING", 2, stopped ? RedColor : GreenColor);
        }

        // Bottom status bar.
        Fill(rgb, width, height, 0, 446, width, height - 446, PanelBackground);
        DrawLine(rgb, width, height, 0, 445, width - 1, 445, BorderColor);
        TinyFont5x7.DrawText(rgb, width, height, 12, 459, "HANTEK DSO5072P  |  SIMULATOR  |  1GSA/S  |  2CH", 1, DimText);
        bool stoppedStatus = GetInt("TRIG-STATE") == 0;
        string statusText = stoppedStatus ? "STOP" : "TRIG'D";
        TinyFont5x7.DrawText(rgb, width, height, width - 60, 455, statusText, 2, stoppedStatus ? RedColor : GreenColor);

        return EncodeRgb565(rgb);
    }

    private static string FormatVolts(double volts)
    {
        double abs = Math.Abs(volts);
        if (abs >= 1.0)
        {
            return volts.ToString("0.00", CultureInfo.InvariantCulture) + "V";
        }

        if (abs >= 1e-3)
        {
            return (volts * 1000.0).ToString("0", CultureInfo.InvariantCulture) + "MV";
        }

        return volts.ToString("0.00", CultureInfo.InvariantCulture) + "V";
    }

    private static string FormatTime(double seconds)
    {
        double abs = Math.Abs(seconds);
        if (abs >= 1.0)
        {
            return seconds.ToString("0.00", CultureInfo.InvariantCulture) + "S";
        }

        if (abs >= 1e-3)
        {
            return (seconds * 1e3).ToString("0.##", CultureInfo.InvariantCulture) + "MS";
        }

        if (abs >= 1e-6)
        {
            return (seconds * 1e6).ToString("0.##", CultureInfo.InvariantCulture) + "US";
        }

        return (seconds * 1e9).ToString("0.##", CultureInfo.InvariantCulture) + "NS";
    }

    private static byte[] EncodeRgb565(byte[] rgb)
    {
        byte[] output = new byte[Screenshot.Rgb565ByteLength];
        int pixels = Screenshot.Width * Screenshot.Height;
        for (int i = 0; i < pixels; i++)
        {
            int r = rgb[i * 3] >> 3;
            int g = rgb[i * 3 + 1] >> 2;
            int b = rgb[i * 3 + 2] >> 3;
            ushort value = (ushort)((r << 11) | (g << 5) | b);
            output[i * 2] = (byte)(value & 0xFF);
            output[i * 2 + 1] = (byte)(value >> 8);
        }

        return output;
    }

    private static void DrawTrace(byte[] rgb, int width, int height, sbyte[] samples, int x0, int x1, int centerY, int top, int bottom, (byte R, byte G, byte B) color)
    {
        int n = samples.Length;
        if (n < 2)
        {
            return;
        }

        bool havePrevious = false;
        int previousX = 0;
        int previousY = 0;
        for (int i = 0; i < n; i++)
        {
            int x = x0 + (int)Math.Round((x1 - x0) * (i / (double)(n - 1)), MidpointRounding.AwayFromZero);
            int y = centerY - samples[i] * 2;
            if (y < top + 1 || y > bottom - 1)
            {
                havePrevious = false;
                continue;
            }

            if (havePrevious)
            {
                DrawLine(rgb, width, height, previousX, previousY, x, y, color);
                DrawLine(rgb, width, height, previousX, previousY + 1, x, y + 1, color);
            }

            previousX = x;
            previousY = y;
            havePrevious = true;
        }
    }

    private static void DrawGroundMarker(byte[] rgb, int width, int height, int plotLeft, int y, int top, int bottom, (byte R, byte G, byte B) color)
    {
        if (y < top + 8 || y > bottom - 8)
        {
            return;
        }

        for (int row = 0; row <= 5; row++)
        {
            int halfWidth = row;
            for (int dx = 0; dx <= halfWidth; dx++)
            {
                SetPixel(rgb, width, height, plotLeft + 1 + dx, y - row, color);
                SetPixel(rgb, width, height, plotLeft + 1 + dx, y + row, color);
            }
        }
    }

    private static void Fill(byte[] rgb, int width, int height, int x, int y, int w, int h, (byte R, byte G, byte B) color) =>
        TinyFont5x7.FillRect(rgb, width, height, x, y, w, h, color);

    private static void SetPixel(byte[] rgb, int width, int height, int x, int y, (byte R, byte G, byte B) color)
    {
        if ((uint)x >= (uint)width || (uint)y >= (uint)height)
        {
            return;
        }

        int p = (y * width + x) * 3;
        rgb[p] = color.R;
        rgb[p + 1] = color.G;
        rgb[p + 2] = color.B;
    }

    private static void DrawRect(byte[] rgb, int width, int height, int x, int y, int w, int h, (byte R, byte G, byte B) color)
    {
        for (int xx = x; xx < x + w; xx++)
        {
            SetPixel(rgb, width, height, xx, y, color);
            SetPixel(rgb, width, height, xx, y + h - 1, color);
        }

        for (int yy = y; yy < y + h; yy++)
        {
            SetPixel(rgb, width, height, x, yy, color);
            SetPixel(rgb, width, height, x + w - 1, yy, color);
        }
    }

    private static void DrawLine(byte[] rgb, int width, int height, int x0, int y0, int x1, int y1, (byte R, byte G, byte B) color)
    {
        int dx = Math.Abs(x1 - x0);
        int dy = -Math.Abs(y1 - y0);
        int sx = x0 < x1 ? 1 : -1;
        int sy = y0 < y1 ? 1 : -1;
        int error = dx + dy;
        while (true)
        {
            SetPixel(rgb, width, height, x0, y0, color);
            if (x0 == x1 && y0 == y1)
            {
                break;
            }

            int e2 = 2 * error;
            if (e2 >= dy)
            {
                error += dy;
                x0 += sx;
            }

            if (e2 <= dx)
            {
                error += dx;
                y0 += sy;
            }
        }
    }
}
