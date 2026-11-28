using Custos.Statistics.Performance;
using Custos.Web.SocketIO.Performance;

namespace Custos.Web.SocketIO.Tests;

/// <summary>F-4（計測のばらつき）で比べる値。プロファイルの validity.variance_percentile のパーセンタイルを使う。</summary>
public sealed class VarianceValuesTests
{
    private static Measurement Measured(List<double> latencies) => new(
        1, 1, latencies.Count, 0, latencies, 0, 0, 0, 0, 1, 0, 0, 0, 0, false, MeasurementState.Valid, [], [], 0);

    [Fact]
    public void UsesTheConfiguredPercentileOfEachMeasurement()
    {
        // 100 手のうち 2 手だけが再送で遅い計測：99パーセンタイルは遅い手に乗るが、95パーセンタイルは乗らない
        var fast = Enumerable.Repeat(70.0, 98).ToList();
        var withRetransmits = fast.Concat([300.0, 310.0]).ToList();
        var values95 = PerfRunner.VarianceValues([Measured(withRetransmits), Measured(fast.Concat([71.0, 72.0]).ToList())], 0.95);
        var values99 = PerfRunner.VarianceValues([Measured(withRetransmits), Measured(fast.Concat([71.0, 72.0]).ToList())], 0.99);

        Assert.Equal(70.0, values95[0], 6);
        Assert.Equal(70.0, values95[1], 6);
        Assert.True(values99[0] > 290, $"99パーセンタイル {values99[0]}");
    }

    [Fact]
    public void MeasurementsWithoutLatenciesAreSkipped()
    {
        Assert.Single(PerfRunner.VarianceValues([Measured([]), Measured([1.0, 2.0])], 0.95));
    }
}
