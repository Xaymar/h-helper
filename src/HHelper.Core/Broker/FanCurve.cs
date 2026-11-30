namespace HHelper.Core.Broker;

/// <summary>
/// One fan table (spec part 2, 2.3): read-only up-thresholds in °C, the writable speed points
/// (fan duty in percent), and the seventh point, which is shown but never written.
/// </summary>
public sealed record FanCurve(IReadOnlyList<byte> Thresholds, IReadOnlyList<byte> Speeds, byte? SpeedLast = null)
{
    public override string ToString()
        => $"T[{string.Join(",", Thresholds)}] S[{string.Join(",", Speeds)}]{(SpeedLast is byte l ? $" +{l}" : "")}";
}

/// <summary>Validation of user speed points against the factory snapshot (spec part 2, 2.3).</summary>
public static class FanCurveValidator
{
    /// <returns>Null when valid, else the reason the curve is refused.</returns>
    public static string? Validate(IReadOnlyList<byte> speeds, FanCurve factory, int marginBelowFactory)
    {
        var f = factory.Speeds;
        if (speeds.Count != f.Count)
            return $"Expected {f.Count} speed points, got {speeds.Count}.";

        var factoryMin = f.Min();
        for (var i = 0; i < speeds.Count; i++)
        {
            var s = speeds[i];
            if (s > 100) return $"Point {i + 1} ({s} %) is above 100 %.";
            if (i > 0 && s < speeds[i - 1])
                return $"Point {i + 1} ({s} %) must not be lower than point {i} ({speeds[i - 1]} %).";
            if (s < factoryMin)
                return $"Point {i + 1} ({s} %) is below the factory minimum ({factoryMin} %).";
            if (s < f[i] - marginBelowFactory)
                return $"Point {i + 1} ({s} %) is more than {marginBelowFactory} points below the factory value ({f[i]} %).";
        }

        if (speeds[^1] < f[^1])
            return $"The last point ({speeds[^1]} %) must be at least the factory value ({f[^1]} %) so full-load cooling is never weakened.";

        return null;
    }
}
