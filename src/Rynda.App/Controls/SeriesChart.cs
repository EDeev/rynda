using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using LiveChartsCore;
using LiveChartsCore.Defaults;
using LiveChartsCore.Drawing;
using LiveChartsCore.Kernel.Sketches;
using LiveChartsCore.Measure;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Avalonia;
using LiveChartsCore.SkiaSharpView.Painting;
using LiveChartsCore.SkiaSharpView.Painting.Effects;
using Rynda.App.ViewModels;
using SkiaSharp;

namespace Rynda.App.Controls;

/* График показателя (.chart макета): линия цветом ряда, лёгкая заливка под ней, две пунктирные линии сетки, подписи оси
   слева и времени снизу; по наведению и касанию — вертикальная черта, точка и подсказка (значение и время).
   Рисует LiveCharts2, подсказку и подписи — Avalonia: так подсказка в стиле макета, а масштаб точно известен.
     <c:SeriesChart Model="{Binding}" />   — Model: ChartModel (ряд, границы оси, подписи) */
public class SeriesChart : Border
{
    public static readonly StyledProperty<ChartModel?> ModelProperty = AvaloniaProperty.Register<SeriesChart, ChartModel?>(nameof(Model));

    const double PlotHeight = 118;

    readonly CartesianChart chart = new()
    {
        IsHitTestVisible = false,
        TooltipPosition = TooltipPosition.Hidden,
        LegendPosition = LegendPosition.Hidden,
        DrawMargin = new LiveChartsCore.Measure.Margin(0),
        ZoomMode = ZoomAndPanMode.None,
    };
    readonly Panel plot = new() { Height = PlotHeight, Background = Brushes.Transparent, Cursor = new Cursor(StandardCursorType.Cross) };
    readonly TextBlock empty = new()
    {
        Text = Tr("За это время данных нет"), FontSize = 12.5, FontWeight = FontWeight.SemiBold, Opacity = 0.6, IsVisible = false,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
    };
    readonly Canvas overlay = new() { IsHitTestVisible = false, ClipToBounds = false };
    readonly Line cross = new() { StrokeDashArray = [4, 3], StrokeThickness = 2, IsVisible = false };
    readonly Ellipse dot = new() { Width = 14, Height = 14, StrokeThickness = 3, IsVisible = false };
    readonly Border tip = new() { CornerRadius = new CornerRadius(12), Padding = new Thickness(10, 5), IsVisible = false, IsHitTestVisible = false };
    readonly TextBlock tipValue = new() { FontSize = 12, FontWeight = FontWeight.Bold };
    readonly TextBlock tipTime = new() { FontSize = 10.5, Opacity = 0.7 };
    readonly TextBlock yMax = new() { FontSize = 10.5, FontWeight = FontWeight.SemiBold, TextAlignment = TextAlignment.Right };
    readonly TextBlock yMin = new() { FontSize = 10.5, FontWeight = FontWeight.SemiBold, TextAlignment = TextAlignment.Right };
    readonly Grid times = new();
    int hover = -1;

    public SeriesChart()
    {
        var yAxis = new Grid { Width = 28, Height = PlotHeight, Margin = new Thickness(0, 0, 8, 0) };
        yMax.VerticalAlignment = VerticalAlignment.Top;
        yMin.VerticalAlignment = VerticalAlignment.Bottom;
        yAxis.Children.Add(yMax);
        yAxis.Children.Add(yMin);

        overlay.Children.Add(cross);
        overlay.Children.Add(dot);
        var tipBox = new StackPanel { Spacing = 0 };
        tipBox.Children.Add(tipValue);
        tipBox.Children.Add(tipTime);
        tip.Child = tipBox;
        overlay.Children.Add(tip);
        plot.Children.Add(chart);
        plot.Children.Add(overlay);
        plot.Children.Add(empty);

        var grid = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("Auto,*"), RowDefinitions = RowDefinitions.Parse("Auto,Auto") };
        Grid.SetColumn(plot, 1);
        Grid.SetColumn(times, 1);
        Grid.SetRow(times, 1);
        times.Margin = new Thickness(0, 6, 0, 0);
        grid.Children.Add(yAxis);
        grid.Children.Add(plot);
        grid.Children.Add(times);
        Child = grid;

        plot.PointerMoved += (_, e) => Hover(e);
        plot.PointerPressed += (_, e) => Hover(e);
        plot.PointerExited += (_, _) => Hide();
        // Палец убрали — подсказка остаётся ещё чуть-чуть, как в макете
        plot.PointerReleased += (_, e) =>
        {
            if (e.Pointer.Type == PointerType.Touch) Avalonia.Threading.DispatcherTimer.RunOnce(Hide, TimeSpan.FromMilliseconds(1200));
        };
        plot.SizeChanged += (_, _) => { Hide(); };
        ActualThemeVariantChanged += (_, _) => Rebuild();
    }

    public ChartModel? Model { get => GetValue(ModelProperty); set => SetValue(ModelProperty, value); }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != ModelProperty) return;
        if (change.OldValue is ChartModel old) old.PropertyChanged -= OnModel;
        if (change.NewValue is ChartModel now) now.PropertyChanged += OnModel;
        Rebuild();
    }

    void OnModel(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ChartModel.Revision)) Rebuild();
    }

    IBrush Brush(string key) => this.TryFindResource(key, ActualThemeVariant, out var v) && v is IBrush b ? b : Brushes.Magenta;

    static SKColor Sk(IBrush brush, byte? alpha = null) =>
        brush is ISolidColorBrush s ? new SKColor(s.Color.R, s.Color.G, s.Color.B, alpha ?? s.Color.A) : SKColors.Magenta;

    void Rebuild()
    {
        Hide();
        if (Model is not { } m) return;
        var accent = Brush(m.Accent);
        var color = Sk(accent);
        yMax.Text = m.YMax;
        yMin.Text = m.YMin;
        yMax.Foreground = yMin.Foreground = Brush("Mute");
        cross.Stroke = accent;
        dot.Stroke = accent;
        dot.Fill = Brush("Bg");
        tip.Background = Brush("Text");
        tipValue.Foreground = tipTime.Foreground = Brush("Bg");

        times.Children.Clear();
        times.ColumnDefinitions.Clear();
        for (var i = 0; i < m.TimeLabels.Count; i++)
        {
            times.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            var label = new TextBlock
            {
                Text = m.TimeLabels[i], FontSize = 10.5, FontWeight = FontWeight.SemiBold, Foreground = Brush("Mute"),
                HorizontalAlignment = i == 0 ? HorizontalAlignment.Left : i == m.TimeLabels.Count - 1 ? HorizontalAlignment.Right : HorizontalAlignment.Center,
            };
            Grid.SetColumn(label, i);
            times.Children.Add(label);
        }

        var n = m.Points.Count;
        /* Без ряда LiveCharts нарисовал бы свои оси от 0 до 10: вместо графика - слова */
        chart.IsVisible = m.HasData;
        empty.IsVisible = !m.HasData;
        if (!m.HasData)
        {
            chart.Series = [];
            return;
        }
        var line = Sk(Brush("Line"));
        chart.AnimationsSpeed = Motion.Reduced ? TimeSpan.Zero : TimeSpan.FromMilliseconds(700);
        chart.Series =
        [
            new LineSeries<ObservablePoint>
            {
                Values = m.Points.Select((p, i) => new ObservablePoint(i, p.Value)).ToArray(),
                GeometrySize = 0,
                GeometryStroke = null,
                GeometryFill = null,
                LineSmoothness = 0.6,
                Stroke = new SolidColorPaint(color, 2f) { StrokeCap = SKStrokeCap.Round },
                Fill = new LinearGradientPaint(color.WithAlpha(97), color.WithAlpha(0), new SKPoint(0.5f, 0), new SKPoint(0.5f, 1)),
                AnimationsSpeed = Motion.Reduced ? TimeSpan.Zero : null,
            },
        ];
        chart.XAxes = [new Axis { IsVisible = false, MinLimit = 0, MaxLimit = n - 1 }];
        var step = (m.High - m.Low) / 2;
        chart.YAxes =
        [
            new Axis
            {
                MinLimit = m.Low, MaxLimit = m.High, MinStep = step, ForceStepToMin = true,
                LabelsPaint = null, TicksPaint = null, SubticksPaint = null, NamePaint = null,
                Padding = new LiveChartsCore.Drawing.Padding(0),
                SeparatorsPaint = new SolidColorPaint(line, 1f) { PathEffect = new DashEffect([3f, 4f]) },
            },
        ];
    }

    void Hover(PointerEventArgs e)
    {
        if (Model is not { HasData: true } m || plot.Bounds.Width <= 0) return;
        var x = Math.Clamp(e.GetPosition(plot).X / plot.Bounds.Width, 0, 1);
        var i = (int)Math.Round(x * (m.Points.Count - 1));
        if (i == hover) return;
        hover = i;
        var p = m.Points[i];
        var w = plot.Bounds.Width;
        var px = i / (double)(m.Points.Count - 1) * w;
        var py = (1 - (p.Value - m.Low) / Math.Max(m.High - m.Low, 1e-9)) * PlotHeight;
        cross.StartPoint = new Point(px, 0);
        cross.EndPoint = new Point(px, PlotHeight);
        Canvas.SetLeft(dot, px - 7);
        Canvas.SetTop(dot, py - 7);
        tipValue.Text = m.Format(p.Value) + (m.Unit.Length > 0 ? " " + m.Unit : "");
        tipTime.Text = $"{ServerText.Day(p.At)}, {ServerText.Time(p.At)}";
        tip.Measure(Size.Infinity);
        var half = tip.DesiredSize.Width / 2;
        Canvas.SetLeft(tip, Math.Clamp(px, half, Math.Max(half, w - half)) - half);
        Canvas.SetTop(tip, -8 - tip.DesiredSize.Height);
        cross.IsVisible = dot.IsVisible = tip.IsVisible = true;
    }

    void Hide()
    {
        hover = -1;
        cross.IsVisible = dot.IsVisible = tip.IsVisible = false;
    }
}
