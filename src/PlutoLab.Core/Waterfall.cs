using System.Globalization;
using System.Text;

namespace PlutoLab.Core;

public sealed record WaterfallRow(DateTimeOffset Time, float[] Levels);

/// <summary>
/// Bounded history of displayed traces. A change of axis or acquisition settings starts a new history,
/// so rows measured differently are never drawn together.
/// </summary>
public sealed class WaterfallHistory
{
    public const int HardRowLimit = 1000;
    private readonly LinkedList<WaterfallRow> _rows = new();
    private string _key = "";

    public double[] Axis { get; private set; } = [];
    public TimeSpan Duration { get; set; } = TimeSpan.FromSeconds(30);
    public bool Paused { get; set; }
    public int Count => _rows.Count;
    /// <summary>Oldest first.</summary>
    public IEnumerable<WaterfallRow> Rows => _rows;

    /// <summary>Returns true when the row was stored.</summary>
    public bool Add(DateTimeOffset time, double[] axis, IReadOnlyList<double?> levels, string settingsKey)
    {
        if (Paused || axis.Length == 0 || levels.Count != axis.Length) return false;
        if (settingsKey != _key || axis.Length != Axis.Length || axis[0] != Axis[0])
        {
            _rows.Clear();
            (_key, Axis) = (settingsKey, axis);
        }
        if (_rows.Last is { } last && time <= last.Value.Time) return false;       // same frame polled again
        _rows.AddLast(new WaterfallRow(time, levels.Select(v => v is { } d ? (float)d : float.NaN).ToArray()));
        while (_rows.Count > HardRowLimit || time - _rows.First!.Value.Time > Duration) _rows.RemoveFirst();
        return true;
    }

    public void Clear() => _rows.Clear();

    /// <summary>Colour range from the data: median as the floor, maximum as the top.</summary>
    public (double Min, double Max) AutoRange()
    {
        var all = _rows.SelectMany(r => r.Levels).Where(float.IsFinite).Order().ToArray();
        if (all.Length == 0) return (-100, 0);
        double min = all[all.Length / 2] - 5, max = all[^1];
        return (min, Math.Max(max, min + 10));
    }

    public string ToCsv(string unit)
    {
        var inv = CultureInfo.InvariantCulture;
        var b = new StringBuilder($"# level_unit={unit}\ntime_utc");
        foreach (var f in Axis) b.Append(',').Append(f.ToString("0.###", inv));
        b.Append('\n');
        foreach (var row in _rows)
        {
            b.Append(row.Time.UtcDateTime.ToString("O", inv));
            foreach (var v in row.Levels) b.Append(',').Append(float.IsFinite(v) ? v.ToString("0.##", inv) : "");
            b.Append('\n');
        }
        return b.ToString();
    }
}
