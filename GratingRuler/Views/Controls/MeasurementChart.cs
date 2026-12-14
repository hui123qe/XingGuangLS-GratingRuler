using System.Globalization;
using System.Windows;
using System.Windows.Media;
using GratingRuler.Execution;
using GratingRuler.ViewModels;

namespace GratingRuler.Views.Controls;

// 每段行程独立成线，保持采集顺序，换向处不连线。
public sealed class MeasurementChart : FrameworkElement
{
    public static readonly DependencyProperty PlotProperty = DependencyProperty.Register(
        nameof(Plot), typeof(MeasurementPlot), typeof(MeasurementChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public MeasurementPlot? Plot
    {
        get => (MeasurementPlot?)GetValue(PlotProperty);
        set => SetValue(PlotProperty, value);
    }

    private static readonly Typeface Font = new("Microsoft YaHei UI");
    private static readonly Pen GridLine = new(new SolidColorBrush(Color.FromRgb(225, 231, 237)), 1);
    private static readonly Pen Axis = new(Brushes.SlateGray, 1);
    private static readonly (Brush Outbound, Brush Return)[] Colors =
    [
        (Brushes.RoyalBlue, Brushes.DarkOrange),
        (Brushes.Teal, Brushes.Crimson),
        (Brushes.BlueViolet, Brushes.SaddleBrown),
        (Brushes.SteelBlue, Brushes.DarkMagenta),
        (Brushes.ForestGreen, Brushes.Chocolate)
    ];

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (ActualHeight < 70 || ActualWidth < 210) return;

        Rect area = new(56, 23, ActualWidth - 132, ActualHeight - 46);
        var plot = Plot;
        var scale = GetScale(plot, area);
        dc.DrawRectangle(Brushes.White, null, area);
        DrawAxes(dc, area, scale);

        if (plot is null || plot.Series.Count == 0)
        {
            Label(dc, "暂无测量数据", area.Left + area.Width / 2, area.Top + area.Height / 2, 0.5);
            return;
        }

        DrawLegend(dc, plot.Series);
        dc.PushClip(new RectangleGeometry(Rect.Inflate(area, 4, 4)));
        foreach (CurveSeries series in plot.Series)
        {
            var pen = SeriesPen(series);
            var path = new StreamGeometry();
            using (var context = path.Open())
            {
                context.BeginFigure(Project(series.Points[0]), false, false);
                for (int i = 1; i < series.Points.Count; i++)
                    context.LineTo(Project(series.Points[i]), true, false);
            }
            dc.DrawGeometry(null, pen, path);
            if (plot.IsStatic && series.Points.Count <= 200)
            {
                var marker = new Pen(pen.Brush, pen.Thickness);
                foreach (var point in series.Points) dc.DrawEllipse(Brushes.White, marker, Project(point), 2.7, 2.7);
            }
            dc.DrawEllipse(pen.Brush, null, Project(series.Points[^1]), 3.2, 3.2);
        }
        dc.Pop();

        Point Project(MeasurementPoint point) => new(
            area.Left + (point.ReferencePositionMm - scale.MinX) / (scale.MaxX - scale.MinX) * area.Width,
            area.Bottom - (point.DeviationUm - scale.MinY) / (scale.MaxY - scale.MinY) * area.Height);
    }

    private readonly record struct Scale(double MinX, double MaxX, double MinY, double MaxY, int YIntervals);

    private static Scale GetScale(MeasurementPlot? plot, Rect area)
    {
        double minX = Math.Min(plot?.StartMm ?? 0, plot?.EndMm ?? 1);
        double maxX = Math.Max(plot?.StartMm ?? 0, plot?.EndMm ?? 1);
        double minY = 0, maxY = 0;
        if (plot is not null)
        {
            foreach (var series in plot.Series)
            foreach (var point in series.Points)
            {
                minX = Math.Min(minX, point.ReferencePositionMm);
                maxX = Math.Max(maxX, point.ReferencePositionMm);
                minY = Math.Min(minY, point.DeviationUm);
                maxY = Math.Max(maxY, point.DeviationUm);
            }
        }
        if (minX == maxX) { minX -= 0.5; maxX += 0.5; }
        if (minY == maxY) { minY = -0.1; maxY = 0.1; }

        // Y 轴采用整齐的 1、2、5 刻度，始终保留零线。
        int intervals = Math.Clamp((int)(area.Height / 32), 2, 7);
        double step = Math.Max(0.001, (maxY - minY) / intervals);
        double unit = Math.Pow(10, Math.Floor(Math.Log10(step)));
        step = unit * (step / unit <= 1 ? 1 : step / unit <= 2 ? 2 : step / unit <= 5 ? 5 : 10);
        minY = Math.Floor(minY / step) * step;
        maxY = Math.Ceiling(maxY / step) * step;
        return new(minX, maxX, minY, maxY, (int)Math.Round((maxY - minY) / step));
    }

    private void DrawAxes(DrawingContext dc, Rect area, Scale scale)
    {
        Label(dc, "偏差 / μm", 0, 9);
        Label(dc, "位移 / mm", ActualWidth, area.Bottom, 1);
        int intervals = Math.Clamp((int)(area.Width / 90), 2, 10);
        for (int i = 0; i <= intervals; i++)
        {
            double x = area.Left + area.Width * i / intervals;
            double value = scale.MinX + (scale.MaxX - scale.MinX) * i / intervals;
            dc.DrawLine(GridLine, new(x, area.Top), new(x, area.Bottom));
            Label(dc, Tick(value, (scale.MaxX - scale.MinX) / intervals), x, area.Bottom + 13, 0.5);
        }
        for (int i = 0; i <= scale.YIntervals; i++)
        {
            double y = area.Bottom - area.Height * i / scale.YIntervals;
            double value = scale.MinY + (scale.MaxY - scale.MinY) * i / scale.YIntervals;
            dc.DrawLine(Math.Abs(value) < 1e-10 ? Axis : GridLine, new(area.Left, y), new(area.Right, y));
            Label(dc, Tick(value, (scale.MaxY - scale.MinY) / scale.YIntervals), area.Left - 7, y, 1);
        }
        dc.DrawLine(Axis, area.TopLeft, area.BottomLeft);
        dc.DrawLine(Axis, area.BottomLeft, area.BottomRight);
    }

    private static string Tick(double value, double step)
    {
        if (Math.Abs(value) < step * 1e-8) return "0";
        return value.ToString(step < 0.001 ? "0.######" : "0.###");
    }

    private static Pen SeriesPen(CurveSeries series)
    {
        var pair = Colors[(series.Cycle - 1) % Colors.Length];
        bool returning = series.Leg == ScanLeg.Return;
        return new Pen(returning ? pair.Return : pair.Outbound, 1.6)
        {
            LineJoin = PenLineJoin.Round,
            DashStyle = returning ? DashStyles.Dash : DashStyles.Solid
        };
    }

    private void DrawLegend(DrawingContext dc, IReadOnlyList<CurveSeries> series)
    {
        double x = ActualWidth;
        // 从最近一轮开始排版。空间不足时整轮省略，避免把两个方向的图例拆开。
        int i = series.Count - 1;
        while (i >= 0)
        {
            var entry = series[i--];
            bool paired = i >= 0 && series[i].Cycle == entry.Cycle;
            if (x < (paired ? 240 : 180)) { Label(dc, "…", x, 9, 1); break; }
            DrawLeg(entry);
            if (paired) DrawLeg(series[i--]);
            x -= Label(dc, $"第 {entry.Cycle} 次", x, 9, 1) + 18;
        }

        void DrawLeg(CurveSeries entry)
        {
            x -= Label(dc, entry.Leg.Label(), x, 9, 1) + 5;
            dc.DrawLine(SeriesPen(entry), new(x - 22, 9), new(x, 9));
            x -= 31;
        }
    }

    private double Label(DrawingContext dc, string text, double x, double y, double alignment = 0)
    {
        var label = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            Font, 12, Brushes.DimGray, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        dc.DrawText(label, new(x - alignment * label.Width, y - label.Height / 2));
        return label.Width;
    }
}
