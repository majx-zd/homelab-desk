using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace ProxmoxDesk.Controls;

/// <summary>A tiny line chart for live metrics (CPU, memory, network).</summary>
public sealed class SparkChart : Control
{
    public static readonly StyledProperty<IReadOnlyList<double>?> ValuesProperty =
        AvaloniaProperty.Register<SparkChart, IReadOnlyList<double>?>(nameof(Values));

    /// <summary>Fixed maximum (e.g. 1.0 for percentages). 0 = auto-scale to the data.</summary>
    public static readonly StyledProperty<double> MaximumProperty =
        AvaloniaProperty.Register<SparkChart, double>(nameof(Maximum));

    public static readonly StyledProperty<IBrush?> StrokeProperty =
        AvaloniaProperty.Register<SparkChart, IBrush?>(nameof(Stroke), Brushes.Orange);

    public static readonly StyledProperty<IReadOnlyList<double>?> Values2Property =
        AvaloniaProperty.Register<SparkChart, IReadOnlyList<double>?>(nameof(Values2));

    public static readonly StyledProperty<IBrush?> Stroke2Property =
        AvaloniaProperty.Register<SparkChart, IBrush?>(nameof(Stroke2), Brushes.DeepSkyBlue);

    public static readonly StyledProperty<int> CapacityProperty =
        AvaloniaProperty.Register<SparkChart, int>(nameof(Capacity), 60);

    static SparkChart()
    {
        AffectsRender<SparkChart>(ValuesProperty, Values2Property, MaximumProperty, StrokeProperty, Stroke2Property);
    }

    public IReadOnlyList<double>? Values { get => GetValue(ValuesProperty); set => SetValue(ValuesProperty, value); }
    public IReadOnlyList<double>? Values2 { get => GetValue(Values2Property); set => SetValue(Values2Property, value); }
    public double Maximum { get => GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }
    public IBrush? Stroke { get => GetValue(StrokeProperty); set => SetValue(StrokeProperty, value); }
    public IBrush? Stroke2 { get => GetValue(Stroke2Property); set => SetValue(Stroke2Property, value); }
    public int Capacity { get => GetValue(CapacityProperty); set => SetValue(CapacityProperty, value); }

    public override void Render(DrawingContext context)
    {
        var b = new Rect(Bounds.Size);
        context.FillRectangle(new SolidColorBrush(Color.FromArgb(40, 255, 255, 255)), b, 4);

        var max = Maximum;
        if (max <= 0)
        {
            max = 0;
            if (Values is { Count: > 0 } a) max = Math.Max(max, a.Max());
            if (Values2 is { Count: > 0 } a2) max = Math.Max(max, a2.Max());
            if (max <= 0) max = 1;
            max *= 1.1;
        }

        Draw(context, Values, Stroke, max, b);
        Draw(context, Values2, Stroke2, max, b);
    }

    private void Draw(DrawingContext ctx, IReadOnlyList<double>? values, IBrush? stroke, double max, Rect b)
    {
        if (values is null || values.Count < 2 || stroke is null) return;
        var cap = Math.Max(Capacity, values.Count);
        var step = b.Width / (cap - 1);
        var offset = (cap - values.Count) * step;

        var geo = new StreamGeometry();
        using (var g = geo.Open())
        {
            for (int i = 0; i < values.Count; i++)
            {
                var p = new Point(offset + i * step, b.Height - 2 - Math.Clamp(values[i] / max, 0, 1) * (b.Height - 4));
                if (i == 0) g.BeginFigure(p, false); else g.LineTo(p);
            }
            g.EndFigure(false);
        }
        ctx.DrawGeometry(null, new Pen(stroke, 1.5), geo);
    }
}
