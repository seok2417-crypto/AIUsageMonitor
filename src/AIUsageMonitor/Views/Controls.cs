using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using AIUsageMonitor.ViewModels;

namespace AIUsageMonitor.Views;

/// <summary>사용률 막대. 채움 길이 = 사용률(0~100%를 0~1로 고정)로 숫자와 정확히 일치한다.</summary>
public sealed class UsageBar : FrameworkElement
{
    public static readonly DependencyProperty FractionProperty = DependencyProperty.Register(nameof(Fraction), typeof(double), typeof(UsageBar),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty FillProperty = DependencyProperty.Register(nameof(Fill), typeof(Brush), typeof(UsageBar),
        new FrameworkPropertyMetadata(Brushes.SeaGreen, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty TrackProperty = DependencyProperty.Register(nameof(Track), typeof(Brush), typeof(UsageBar),
        new FrameworkPropertyMetadata(Brushes.LightGray, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty HasValueProperty = DependencyProperty.Register(nameof(HasValue), typeof(bool), typeof(UsageBar),
        new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));

    public double Fraction { get => (double)GetValue(FractionProperty); set => SetValue(FractionProperty, value); }
    public Brush Fill { get => (Brush)GetValue(FillProperty); set => SetValue(FillProperty, value); }
    public Brush Track { get => (Brush)GetValue(TrackProperty); set => SetValue(TrackProperty, value); }
    public bool HasValue { get => (bool)GetValue(HasValueProperty); set => SetValue(HasValueProperty, value); }

    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsInfinity(availableSize.Width) ? 100 : availableSize.Width, double.IsNaN(Height) ? 10 : Height);

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth; var h = ActualHeight;
        if (w <= 0 || h <= 0) return;
        var r = h / 2;
        dc.DrawRoundedRectangle(Track, null, new Rect(0, 0, w, h), r, r);
        if (!HasValue) return;
        var f = Math.Clamp(double.IsNaN(Fraction) ? 0 : Fraction, 0, 1);
        if (f <= 0) return;
        var fw = Math.Max(w * f, Math.Min(h, w)); // 아주 작은 값도 점으로 보이게
        dc.DrawRoundedRectangle(Fill, null, new Rect(0, 0, fw, h), r, r);
    }
}

/// <summary>카드 루트에 지정하면 하위 요소로 상속되는 제공자 식별색.</summary>
public static class Accent
{
    public static readonly DependencyProperty BrushProperty = DependencyProperty.RegisterAttached("Brush", typeof(Brush), typeof(Accent),
        new FrameworkPropertyMetadata(Brushes.SeaGreen, FrameworkPropertyMetadataOptions.Inherits));
    public static readonly DependencyProperty StrongProperty = DependencyProperty.RegisterAttached("Strong", typeof(Brush), typeof(Accent),
        new FrameworkPropertyMetadata(Brushes.DarkGreen, FrameworkPropertyMetadataOptions.Inherits));
    public static readonly DependencyProperty TintProperty = DependencyProperty.RegisterAttached("Tint", typeof(Brush), typeof(Accent),
        new FrameworkPropertyMetadata(Brushes.Transparent, FrameworkPropertyMetadataOptions.Inherits));

    public static Brush GetBrush(DependencyObject o) => (Brush)o.GetValue(BrushProperty);
    public static void SetBrush(DependencyObject o, Brush v) => o.SetValue(BrushProperty, v);
    public static Brush GetStrong(DependencyObject o) => (Brush)o.GetValue(StrongProperty);
    public static void SetStrong(DependencyObject o, Brush v) => o.SetValue(StrongProperty, v);
    public static Brush GetTint(DependencyObject o) => (Brush)o.GetValue(TintProperty);
    public static void SetTint(DependencyObject o, Brush v) => o.SetValue(TintProperty, v);
}

public sealed class BoolToVisibility : IValueConverter
{
    public bool Invert { get; set; }
    public object Convert(object value, Type t, object p, CultureInfo c) => (value is true) ^ Invert ? Visibility.Visible : Visibility.Collapsed;
    public object ConvertBack(object value, Type t, object p, CultureInfo c) => throw new NotSupportedException();
}

public sealed class StringToVisibility : IValueConverter
{
    public object Convert(object value, Type t, object p, CultureInfo c) => string.IsNullOrEmpty(value as string) ? Visibility.Collapsed : Visibility.Visible;
    public object ConvertBack(object value, Type t, object p, CultureInfo c) => throw new NotSupportedException();
}
