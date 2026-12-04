using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using Devolutions.Terminal.App.Models;

namespace Devolutions.Terminal.App.Views;

/// <summary>
/// Tab header glyph for program status: animated working dots, a progress
/// pie when the program reports a percentage, or a coloured needs-attention
/// dot for blocked, failed, and finished programs.
/// </summary>
public sealed class ProgramActivityIndicator : Control
{
    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        TextElement.ForegroundProperty.AddOwner<ProgramActivityIndicator>();

    internal static readonly IBrush BlockedBrush = new ImmutableSolidColorBrush(Color.Parse("#F5A524"));
    internal static readonly IBrush ErrorBrush = new ImmutableSolidColorBrush(Color.Parse("#E5484D"));
    internal static readonly IBrush DoneBrush = new ImmutableSolidColorBrush(Color.Parse("#46A758"));

    private const double Extent = 12;
    private const int DotPhaseMilliseconds = 320;
    private DispatcherTimer? _timer;

    static ProgramActivityIndicator()
    {
        AffectsRender<ProgramActivityIndicator>(ForegroundProperty);
    }

    public ProgramActivityIndicator(ProgramActivityKind kind, int? progress, bool animate)
    {
        Kind = kind;
        Progress = progress is { } value ? Math.Clamp(value, 0, 100) : null;
        Animate = animate && kind == ProgramActivityKind.Working && Progress is null;
        Width = Extent;
        Height = Extent;
    }

    public ProgramActivityKind Kind { get; }
    public int? Progress { get; }
    public bool Animate { get; }

    public IBrush? Foreground
    {
        get => GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (Animate)
        {
            _timer = new DispatcherTimer(
                TimeSpan.FromMilliseconds(DotPhaseMilliseconds),
                DispatcherPriority.Render,
                (_, _) => InvalidateVisual());
            _timer.Start();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _timer?.Stop();
        _timer = null;
        base.OnDetachedFromVisualTree(e);
    }

    public override void Render(DrawingContext context)
    {
        var center = new Point(Extent / 2, Extent / 2);
        var foreground = Foreground ?? Brushes.Gray;
        switch (Kind)
        {
            case ProgramActivityKind.Working when Progress is { } progress:
                RenderPie(context, center, foreground, progress);
                break;
            case ProgramActivityKind.Working:
                RenderDots(context, foreground);
                break;
            case ProgramActivityKind.Blocked:
                context.DrawEllipse(BlockedBrush, null, center, 4, 4);
                break;
            case ProgramActivityKind.Error:
                context.DrawEllipse(ErrorBrush, null, center, 4, 4);
                break;
            case ProgramActivityKind.Done:
                context.DrawEllipse(DoneBrush, null, center, 4, 4);
                break;
        }
    }

    private void RenderDots(DrawingContext context, IBrush foreground)
    {
        // Derive the phase from the clock so rebuilding the tab strip does not
        // restart the animation.
        var active = Animate ? (int)(Environment.TickCount64 / DotPhaseMilliseconds % 3) : -1;
        for (var index = 0; index < 3; index++)
        {
            using (context.PushOpacity(active < 0 || index == active ? 1 : 0.35))
            {
                context.DrawEllipse(foreground, null, new Point(2 + (index * 4), Extent / 2), 1.4, 1.4);
            }
        }
    }

    private static void RenderPie(DrawingContext context, Point center, IBrush foreground, int progress)
    {
        const double radius = 5;
        context.DrawEllipse(null, new Pen(foreground, 1.2), center, radius, radius);
        if (progress <= 0) return;
        if (progress >= 100)
        {
            context.DrawEllipse(foreground, null, center, radius - 1.5, radius - 1.5);
            return;
        }

        var inner = radius - 1.5;
        var angle = progress / 100.0 * 2 * Math.PI;
        var end = new Point(center.X + (inner * Math.Sin(angle)), center.Y - (inner * Math.Cos(angle)));
        var geometry = new StreamGeometry();
        using (var stream = geometry.Open())
        {
            stream.BeginFigure(center, isFilled: true);
            stream.LineTo(new Point(center.X, center.Y - inner));
            stream.ArcTo(end, new Size(inner, inner), 0, progress > 50, SweepDirection.Clockwise);
            stream.EndFigure(isClosed: true);
        }

        context.DrawGeometry(foreground, null, geometry);
    }
}
