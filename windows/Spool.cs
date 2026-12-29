using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace TagMySpool;

/// Bobina vista di fronte, con il filamento del colore indicato
public sealed class Spool : Control
{
    public static readonly StyledProperty<Color> ColorProperty = AvaloniaProperty.Register<Spool, Color>(nameof(Color));

    static Spool() => AffectsRender<Spool>(ColorProperty);

    public Color Color
    {
        get => GetValue(ColorProperty);
        set => SetValue(ColorProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        var side = Math.Min(Bounds.Width, Bounds.Height);
        var center = new Point(Bounds.Width / 2, Bounds.Height / 2);
        void Disc(Point at, double diameter, IBrush? fill, IPen? pen = null) =>
            context.DrawEllipse(fill, pen, at, diameter / 2, diameter / 2);
        static IBrush Gray(byte v) => new SolidColorBrush(Color.FromRgb(v, v, v));

        Disc(center, side, Gray(61));
        Disc(center, side * 0.86, new SolidColorBrush(Color));
        var groove = new Pen(new SolidColorBrush(Colors.Black, 0.10));
        for (var ring = 0; ring < 6; ring++) Disc(center, side * (0.80 - 0.066 * ring), null, groove);
        Disc(center, side * 0.86, new ConicGradientBrush
        {
            Angle = 90,
            GradientStops =
            {
                new GradientStop(Color.FromArgb(56, 255, 255, 255), 0),
                new GradientStop(Color.FromArgb(0, 255, 255, 255), 0.25),
                new GradientStop(Color.FromArgb(46, 0, 0, 0), 0.5),
                new GradientStop(Color.FromArgb(0, 0, 0, 0), 0.75),
                new GradientStop(Color.FromArgb(56, 255, 255, 255), 1),
            },
        });
        Disc(center, side * 0.34, Gray(224));
        for (var hole = 0; hole < 3; hole++)
        {
            var angle = (hole * 120 - 90) * Math.PI / 180;
            Disc(center + new Point(Math.Cos(angle), Math.Sin(angle)) * (side * 0.115), side * 0.05, Gray(140));
        }
        Disc(center, side * 0.12, Gray(31));
    }
}
