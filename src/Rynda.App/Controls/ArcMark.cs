using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Rynda.App.Controls;

/* Знак Rynda «Дуга» (docs/design/logo): шесть сегментов — шесть серверов — и язык колокола под ними.
   Анимация как в макете: бирюзовый огонёк бежит по сегментам (опрос по очереди), язык раскачивается.
   Остановка мягкая: каждый элемент доигрывает свой цикл и замирает на его границе, где кадр совпадает со статичным
   знаком, — поэтому в конце обновления нет рывка. Рисуется в координатах 100×100 и масштабируется под размер. */
public sealed class ArcMark : Control
{
    public static readonly StyledProperty<bool> IsPlayingProperty =
        AvaloniaProperty.Register<ArcMark, bool>(nameof(IsPlaying));

    /* Однотонный знак цветом Foreground (например белый на тёмной плашке) */
    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        AvaloniaProperty.Register<ArcMark, IBrush?>(nameof(Foreground));

    public bool IsPlaying { get => GetValue(IsPlayingProperty); set => SetValue(IsPlayingProperty, value); }
    public IBrush? Foreground { get => GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }

    const double Cycle = 1.5;       // длительность прохода, с (как в макете)
    const double Step = 0.12;       // задержка между соседними сегментами, с
    const int Segments = 6;
    static readonly Color[] Palette =
        [Color.Parse("#8C3A0C"), Color.Parse("#A8480F"), Color.Parse("#BF5A1A"), Color.Parse("#CC6320"), Color.Parse("#E07A3A"), Color.Parse("#6DD8CA")];
    static readonly Color Clapper = Color.Parse("#A8480F");
    static readonly Color Teal = Color.Parse("#6DD8CA");

    readonly System.Diagnostics.Stopwatch clock = new();
    readonly double[] stopAt = new double[Segments + 1];   // когда элемент встанет (сегменты, затем язык); NaN — играет
    bool running, stopping;
    double minUntil;                                       // «Пнуть» — сыграть хотя бы один полный проход

    static ArcMark()
    {
        AffectsRender<ArcMark>(ForegroundProperty);
        IsPlayingProperty.Changed.AddClassHandler<ArcMark>((m, _) => m.Wake());
    }

    public ArcMark() { Width = 40; Height = 40; }

    /* Один полный проход (нажатие, R/F5), даже если обновление закончилось мгновенно */
    public void Kick()
    {
        if (Motion.Reduced) return;
        Wake();
        minUntil = Elapsed + Cycle + Step * (Segments - 1);
    }

    double Elapsed => clock.Elapsed.TotalSeconds;
    bool Wanted => IsPlaying || Elapsed < minUntil;

    void Wake()
    {
        if (Motion.Reduced || TopLevel.GetTopLevel(this) is not { } top) return;
        if (!running)
        {
            running = true;
            stopping = false;
            minUntil = 0;
            clock.Restart();
            top.RequestAnimationFrame(Frame);
        }
    }

    void Frame(TimeSpan _)
    {
        if (!running) return;
        var t = Elapsed;
        if (Wanted) stopping = false;
        else if (!stopping)
        {
            // Просим остановку: каждый элемент встанет в конце своего текущего прохода (или сразу, если ещё не начал)
            stopping = true;
            for (var i = 0; i <= Segments; i++)
            {
                var delay = Delay(i);
                var local = t - delay;
                stopAt[i] = local <= 0 ? t : delay + Math.Ceiling(local / Cycle) * Cycle;
            }
        }
        if (stopping && stopAt.All(s => t >= s))
        {
            running = false;
            stopping = false;
            clock.Reset();
        }
        InvalidateVisual();
        if (running) TopLevel.GetTopLevel(this)?.RequestAnimationFrame(Frame);
    }

    static double Delay(int i) => i < Segments ? i * Step : 0;

    /* Доля прохода элемента в [0;1) или null, если элемент в покое */
    double? Phase(int i)
    {
        if (!running) return null;
        var t = Elapsed;
        if (stopping && t >= stopAt[i]) return null;
        var local = t - Delay(i);
        if (local < 0) return null;
        return local % Cycle / Cycle;
    }

    static double Ease(double x) => (1 - Math.Cos(Math.PI * x)) / 2;   // ease-in-out

    public override void Render(DrawingContext context)
    {
        var size = Math.Min(Bounds.Width, Bounds.Height);
        if (size <= 0) return;
        var k = size / 100;
        var origin = Matrix.CreateTranslation((Bounds.Width - size) / 2, (Bounds.Height - size) / 2);
        var mono = Foreground;

        for (var i = 0; i < Segments; i++)
        {
            var angle = 195 + i * 30;
            var rad = angle * Math.PI / 180;
            var cx = 50 + 31 * Math.Cos(rad);
            var cy = 62 + 31 * Math.Sin(rad);
            // огонёк: 0–22 % прохода загорается, 22–44 % гаснет, дальше покой (кадр совпадает со статичным)
            var glow = Phase(i) switch
            {
                double p when p < 0.22 => Ease(p / 0.22),
                double p when p < 0.44 => Ease(1 - (p - 0.22) / 0.22),
                _ => 0,
            };
            var scale = 1 + 0.18 * glow;
            var fill = mono ?? new SolidColorBrush(Mix(Palette[i], Teal, glow));
            var m = Matrix.CreateScale(scale, scale) * Matrix.CreateRotation((angle + 90) * Math.PI / 180)
                    * Matrix.CreateTranslation(cx, cy) * Matrix.CreateScale(k, k) * origin;
            using (context.PushTransform(m))
                context.DrawRectangle(fill, null, new RoundedRect(new Rect(-6, -11, 12, 22), 6));
        }

        // язык качается вокруг точки над собой: 0 → 14° → 0 → −14° → 0 (каждая четверть — ease-in-out)
        var swing = Phase(Segments) is double q ? Swing(q) : 0;
        var c = Matrix.CreateTranslation(-50, -40) * Matrix.CreateRotation(swing * Math.PI / 180) * Matrix.CreateTranslation(50, 40)
                * Matrix.CreateScale(k, k) * origin;
        using (context.PushTransform(c))
            context.DrawEllipse(mono ?? new SolidColorBrush(Clapper), null, new Point(50, 66), 8, 8);
    }

    static double Swing(double p)
    {
        var quarter = (int)(p * 4);
        var f = Ease(p * 4 - quarter);
        return quarter switch { 0 => 14 * f, 1 => 14 * (1 - f), 2 => -14 * f, _ => -14 * (1 - f) };
    }

    static Color Mix(Color a, Color b, double t) => Color.FromRgb(
        (byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));
}
