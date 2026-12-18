namespace DiskVibe.Core;

/// <summary>
/// Live folder throughput of a running scan. Each rate is the change in the folder count divided by the time that actually
/// passed between two samples, so late timer ticks and bursty progress reports do not skew it.
/// </summary>
public sealed class ScanThroughput
{
    /// <summary>Progress arrives in bursts, so a shorter interval is extended instead of measured.</summary>
    private static readonly TimeSpan MinimumInterval = TimeSpan.FromMilliseconds(500);

    private string? _phase;
    private long _phaseStart, _intervalStart, _latest;
    private TimeSpan _intervalStartTime, _latestTime;
    private bool _reported;

    /// <summary>Folders per second over the latest measured interval, or null when there is no current rate.</summary>
    public double? FoldersPerSecond { get; private set; }

    /// <summary>The rate as displayed, for example "130k folders/second"; empty when there is none.</summary>
    public string Text => FoldersPerSecond is { } rate ? $"{CompactNumber.Format(rate)} folders/second" : "";

    /// <summary>Forgets every measurement, for example when a scan starts or stops.</summary>
    public void Reset()
    {
        _phase = null;
        FoldersPerSecond = null;
    }

    /// <summary>Records a progress report and the time it was received.</summary>
    public void Report(ScanProgress progress, TimeSpan receivedAt)
    {
        // Each phase counts different work, so a new phase, or a count that went backwards, is measured afresh.
        if (progress.Phase != _phase || progress.Folders < _latest)
        {
            _phase = progress.Phase;
            _phaseStart = _intervalStart = progress.Folders;
            _intervalStartTime = receivedAt;
            FoldersPerSecond = null;
        }
        (_latest, _latestTime, _reported) = (progress.Folders, receivedAt, true);
    }

    /// <summary>Measures the rate since the previous update. Call it about once per second.</summary>
    public void Update(TimeSpan now)
    {
        if (_phase is null) return;
        // Pair the count with the time it was reported. Without a newer report, the count is unchanged until now.
        var end = _reported && _latestTime - _intervalStartTime >= MinimumInterval ? _latestTime : now;
        var interval = end - _intervalStartTime;
        if (interval < MinimumInterval) return;
        // A phase whose folder count has not changed counts other work (such as resolving MFT paths), so it has no folder rate.
        FoldersPerSecond = _latest == _phaseStart ? null : (_latest - _intervalStart) / interval.TotalSeconds;
        (_intervalStart, _intervalStartTime, _reported) = (_latest, end, false);
    }
}

public static class CompactNumber
{
    private static readonly string[] Suffixes = ["", "k", "M", "G", "T"];

    /// <summary>
    /// Rounds to two significant digits and abbreviates thousands: 132 → "130", 1,049 → "1.0k", 132,000 → "130k".
    /// Rounding happens before the suffix is chosen, so 999,600 becomes "1.0M" rather than "1000k".
    /// </summary>
    public static string Format(double value, IFormatProvider? provider = null)
    {
        if (!double.IsFinite(value) || value < 0)
            throw new ArgumentOutOfRangeException(nameof(value), value, "Expected a finite, non-negative number.");
        if (value == 0) return "0";
        // value ≈ digits × 10^(magnitude - 1), with two digits from 10 to 99.
        int magnitude = (int)Math.Floor(Math.Log10(value));
        double digits = Math.Round(Scale(value, 1 - magnitude), MidpointRounding.AwayFromZero);
        if (digits >= 100) { digits /= 10; magnitude++; }
        int group = magnitude < 3 ? 0 : Math.Min(magnitude / 3, Suffixes.Length - 1);
        int integerDigits = magnitude - 3 * group + 1;
        return Scale(digits, integerDigits - 2).ToString("F" + Math.Max(0, 2 - integerDigits), provider) + Suffixes[group];
    }

    // Powers of ten up to 10^22 are exact doubles, so multiplying or dividing by them never adds rounding error.
    private static double Scale(double value, int power) => power >= 0 ? value * Math.Pow(10, power) : value / Math.Pow(10, -power);
}
