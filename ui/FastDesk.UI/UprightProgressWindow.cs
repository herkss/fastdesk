using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using FastDesk.UI.Services;

namespace FastDesk.UI;

/// <summary>
/// Shown while pages are being turned upright: a spinning ring, a little page that keeps turning
/// itself upright, and what is happening. The owner window is locked meanwhile so nothing on the
/// desk changes under the job; the window cannot be closed by the user.
/// </summary>
public sealed class UprightProgressWindow : Window
{
    private readonly TextBlock _text;
    private bool _done;

    public UprightProgressWindow(Window owner)
    {
        Owner = owner;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Closing += (_, e) => e.Cancel = !_done;

        var card = new Border { CornerRadius = new CornerRadius(14), Padding = new Thickness(28, 22, 28, 20), BorderThickness = new Thickness(1) };
        card.SetResourceReference(Border.BackgroundProperty, "Surface");
        card.SetResourceReference(Border.BorderBrushProperty, "Hairline");
        card.Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 24, ShadowDepth = 4, Opacity = 0.35 };

        var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        var stage = new Grid { Width = 120, Height = 120, HorizontalAlignment = HorizontalAlignment.Center };

        // spinning ring: a faint full circle and a bright arc going round
        var track = new Ellipse { StrokeThickness = 6, Opacity = 0.25 };
        track.SetResourceReference(Shape.StrokeProperty, "Accent");
        var arc = new Ellipse
        {
            StrokeThickness = 6,
            StrokeDashArray = new DoubleCollection { 9, 20 },
            StrokeDashCap = PenLineCap.Round,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new RotateTransform(),
        };
        arc.SetResourceReference(Shape.StrokeProperty, "Accent");
        stage.Children.Add(track);
        stage.Children.Add(arc);

        // the page: lies sideways, turns upright, rests, and again
        var page = new Grid { Width = 40, Height = 54, RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new RotateTransform(-90) };
        page.Children.Add(new Border
        {
            Background = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xC8, 0xC8, 0xC8)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(2),
        });
        var lines = new StackPanel { Margin = new Thickness(6, 7, 6, 0) };
        lines.Children.Add(new Rectangle { Height = 4, Width = 18, HorizontalAlignment = HorizontalAlignment.Left, Fill = new SolidColorBrush(Color.FromRgb(0x44, 0x44, 0x44)), Margin = new Thickness(0, 0, 0, 4) });
        foreach (var w in new[] { 28.0, 24, 28, 20, 26 })
            lines.Children.Add(new Rectangle { Height = 2.5, Width = w, HorizontalAlignment = HorizontalAlignment.Left, Fill = new SolidColorBrush(Color.FromRgb(0x9A, 0x9A, 0x9A)), Margin = new Thickness(0, 0, 0, 4) });
        page.Children.Add(lines);
        stage.Children.Add(page);
        stack.Children.Add(stage);

        var title = new TextBlock { Text = L.T("바로 세우는 중…"), FontSize = 15, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 14, 0, 4) };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
        stack.Children.Add(title);
        _text = new TextBlock { FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center, MaxWidth = 300, TextWrapping = TextWrapping.Wrap };
        _text.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        stack.Children.Add(_text);
        var note = new TextBlock { Text = L.T("끝날 때까지 잠시 기다려 주세요."), FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 8, 0, 0), Opacity = 0.7 };
        note.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        stack.Children.Add(note);
        card.Child = stack;
        Content = card;

        Loaded += (_, _) =>
        {
            ((RotateTransform)arc.RenderTransform).BeginAnimation(RotateTransform.AngleProperty,
                new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1.1)) { RepeatBehavior = RepeatBehavior.Forever });
            var turn = new DoubleAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever, Duration = TimeSpan.FromSeconds(2.4) };
            turn.KeyFrames.Add(new DiscreteDoubleKeyFrame(-90, KeyTime.FromPercent(0)));
            turn.KeyFrames.Add(new DiscreteDoubleKeyFrame(-90, KeyTime.FromPercent(0.25)));
            turn.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromPercent(0.6), new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.4 }));
            turn.KeyFrames.Add(new DiscreteDoubleKeyFrame(0, KeyTime.FromPercent(1)));
            ((RotateTransform)page.RenderTransform).BeginAnimation(RotateTransform.AngleProperty, turn);
        };
    }

    public string Message { set => _text.Text = value; }

    /// <summary>Show it and lock the owner until <see cref="Finish"/>.</summary>
    public void Start()
    {
        if (Owner is { } o) o.IsEnabled = false;
        Show();
    }

    public void Finish()
    {
        _done = true;
        if (Owner is { } o) { o.IsEnabled = true; o.Activate(); }
        Close();
    }
}
