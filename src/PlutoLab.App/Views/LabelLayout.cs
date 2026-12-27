namespace PlutoLab.App.Views;

/// <summary>Places fixed-size labels beside their points so they stay on the plot and do not cover each other.</summary>
public static class LabelLayout
{
    public readonly record struct Box(double X, double Y, double Width, double Height)
    {
        public bool Overlaps(Box o) => X < o.X + o.Width && o.X < X + Width && Y < o.Y + o.Height && o.Y < Y + Height;
    }

    /// <summary>Anchors and results are pixels from the top-left of the plot area, in the order given.</summary>
    public static Box[] Place(IReadOnlyList<(double X, double Y, double Width, double Height)> labels, double plotWidth, double plotHeight)
    {
        const double gap = 9;
        var placed = new List<Box>();
        var points = labels.Select(l => new Box(l.X - 6, l.Y - 6, 12, 12)).ToArray();
        foreach (var (x, y, w, h) in labels)
        {
            Box Fit(double bx, double by) => new(Math.Clamp(bx, 0, Math.Max(0, plotWidth - w)), Math.Clamp(by, 0, Math.Max(0, plotHeight - h)), w, h);
            IEnumerable<Box> Candidates()
            {
                for (int level = 0; level < 12; level++)
                {
                    double up = y - gap - h - level * (h + 2), down = y + gap + level * (h + 2);
                    foreach (var top in new[] { up, down })
                    {
                        yield return Fit(x - w / 2, top);
                        yield return Fit(x + gap, top);
                        yield return Fit(x - gap - w, top);
                    }
                }
            }
            var box = Candidates().FirstOrDefault(c => !placed.Any(c.Overlaps) && !points.Any(c.Overlaps), Fit(x + gap, y - gap - h));
            placed.Add(box);
        }
        return [.. placed];
    }
}
