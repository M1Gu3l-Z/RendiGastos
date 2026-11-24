using RendiGastos.Scanit.Interfaces;
using RendiGastos.Scanit.Modelos;

namespace RendiGastos.Scanit.Servicios;

public sealed class LayoutReconstructor : ILayoutReconstructor
{
    public string Reconstruct(OcrResult result, int columns = 100)
    {
        try
        {
            if (result is null || columns <= 0 || result.Lines is null)
            {
                return string.Empty;
            }

            var fragments = new List<Fragment>();
            foreach (var line in result.Lines)
            {
                if (line is null)
                {
                    continue;
                }

                if (line.Words is { Count: > 0 })
                {
                    foreach (var word in line.Words)
                    {
                        AddFragment(fragments, word?.Text, word?.BoundingBox ?? default);
                    }
                }
                else
                {
                    AddFragment(fragments, line.Text, line.BoundingBox);
                }
            }

            if (fragments.Count == 0)
            {
                return string.Empty;
            }

            var minX = fragments.Min(fragment => fragment.Box.X);
            var maxRight = fragments.Max(fragment => fragment.Box.Right);
            var medianHeight = Median(fragments.Select(fragment => Math.Max(0f, fragment.Box.Height)));
            if (medianHeight <= 0)
            {
                medianHeight = 1;
            }

            var rows = new List<Row>();
            foreach (var fragment in fragments.OrderBy(fragment => fragment.CenterY))
            {
                var row = rows.FirstOrDefault(candidate =>
                    Math.Abs(fragment.CenterY - candidate.CenterY) <= 0.5 * medianHeight);

                if (row is null)
                {
                    row = new Row();
                    rows.Add(row);
                }

                row.Fragments.Add(fragment);
                row.CenterY = row.Fragments.Average(item => item.CenterY);
            }

            rows.Sort((left, right) => left.CenterY.CompareTo(right.CenterY));
            var output = new List<string>();
            var previousCenterY = double.NaN;
            foreach (var row in rows)
            {
                if (!double.IsNaN(previousCenterY) && row.CenterY - previousCenterY > 1.5 * medianHeight)
                {
                    output.Add(string.Empty);
                }

                output.Add(BuildRow(row.Fragments, minX, maxRight, columns));
                previousCenterY = row.CenterY;
            }

            return string.Join(Environment.NewLine, output);
        }
        catch
        {
            return string.Empty;
        }
    }

    private static void AddFragment(List<Fragment> fragments, string? text, OcrBoundingBox box)
    {
        if (string.IsNullOrWhiteSpace(text) || float.IsNaN(box.X) || float.IsNaN(box.Y) ||
            float.IsNaN(box.Width) || float.IsNaN(box.Height) || float.IsInfinity(box.X) ||
            float.IsInfinity(box.Y) || float.IsInfinity(box.Width) || float.IsInfinity(box.Height))
        {
            return;
        }

        fragments.Add(new Fragment(text.Trim(), box));
    }

    private static string BuildRow(IReadOnlyList<Fragment> fragments, float minX, float maxRight, int columns)
    {
        var buffer = Enumerable.Repeat(' ', columns).ToArray();
        var range = maxRight - minX;
        var nextPosition = 0;

        foreach (var fragment in fragments.OrderBy(item => item.Box.X))
        {
            var calculatedPosition = range > 0
                ? (int)((fragment.Box.X - minX) / range * columns)
                : 0;
            var position = Math.Clamp(calculatedPosition, 0, columns - 1);

            if (position < nextPosition || buffer[position] != ' ')
            {
                position = Math.Max(position, nextPosition);
                while (position < columns && buffer[position] != ' ')
                {
                    position++;
                }
            }

            if (position >= columns)
            {
                continue;
            }

            for (var i = 0; i < fragment.Text.Length && position + i < columns; i++)
            {
                if (buffer[position + i] != ' ')
                {
                    break;
                }

                buffer[position + i] = fragment.Text[i];
            }

            nextPosition = Math.Min(columns, position + fragment.Text.Length + 1);
        }

        return new string(buffer).TrimEnd();
    }

    private static double Median(IEnumerable<float> values)
    {
        var ordered = values.OrderBy(value => value).ToArray();
        if (ordered.Length == 0)
        {
            return 0;
        }

        var middle = ordered.Length / 2;
        return ordered.Length % 2 == 0
            ? (ordered[middle - 1] + ordered[middle]) / 2d
            : ordered[middle];
    }

    private sealed class Row
    {
        public List<Fragment> Fragments { get; } = [];

        public double CenterY { get; set; }
    }

    private sealed record Fragment(string Text, OcrBoundingBox Box)
    {
        public double CenterY => Box.Y + Box.Height / 2d;
    }
}
