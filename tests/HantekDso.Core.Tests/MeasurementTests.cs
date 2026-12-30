using HantekDso.Core.Analysis;

namespace HantekDso.Core.Tests;

public class MeasurementTests
{
    private static (double[] Time, double[] Volts) Sample(Func<double, double> signal, int count = 6400, double secondsPerSample = 1e-6)
    {
        double[] time = new double[count];
        double[] volts = new double[count];
        for (int i = 0; i < count; i++)
        {
            time[i] = i * secondsPerSample;
            volts[i] = signal(time[i]);
        }

        return (time, volts);
    }

    [Fact]
    public void Sine_Measurements()
    {
        var (time, volts) = Sample(t => 3.0 * Math.Sin(2 * Math.PI * 1000 * t), count: 6000);
        var m = SignalMeasurementEngine.Measure(time, volts);

        Assert.NotNull(m);
        Assert.InRange(m!.Vpp, 5.99, 6.01);
        Assert.InRange(m.Vmax, 2.99, 3.01);
        Assert.InRange(m.Vmin, -3.01, -2.99);
        Assert.InRange(m.Mean, -0.01, 0.01);
        Assert.InRange(m.Rms, 2.11, 2.13);
        Assert.InRange(m.FrequencyHz!.Value, 998, 1002);
        Assert.InRange(m.PeriodSeconds!.Value, 0.000998, 0.001002);
        Assert.InRange(m.DutyCyclePercent!.Value, 48, 52);
        Assert.InRange(m.RiseTimeSeconds!.Value, 0.00028, 0.00032);
    }

    [Fact]
    public void Square_Measurements()
    {
        var (time, volts) = Sample(t => (t % 0.001) < 0.0005 ? 2.5 : -2.5, 10000, 1e-6);
        var m = SignalMeasurementEngine.Measure(time, volts);

        Assert.NotNull(m);
        Assert.InRange(m!.Vpp, 4.99, 5.01);
        Assert.InRange(m.FrequencyHz!.Value, 998, 1002);
        Assert.InRange(m.DutyCyclePercent!.Value, 49, 51);
        Assert.InRange(m.PositiveWidthSeconds!.Value, 0.000495, 0.000505);
        Assert.True(m.RiseTimeSeconds is < 5e-6);
    }

    [Fact]
    public void DcSignal_ReportsVoltageButNoTiming()
    {
        var (time, volts) = Sample(_ => 1.25, 100);
        var m = SignalMeasurementEngine.Measure(time, volts);

        Assert.NotNull(m);
        Assert.Equal(0, m!.Vpp, 9);
        Assert.Equal(1.25, m.Mean, 9);
        Assert.Equal(1.25, m.Rms, 9);
        Assert.Null(m.FrequencyHz);
        Assert.Null(m.DutyCyclePercent);
        Assert.Null(m.RiseTimeSeconds);
    }

    [Fact]
    public void TooFewSamples_ReturnsNull()
    {
        Assert.Null(SignalMeasurementEngine.Measure([0, 1, 2], [0, 1, 0]));
        Assert.Null(SignalMeasurementEngine.Measure([], []));
    }
}
