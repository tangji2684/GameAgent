using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace GameAgent.App.Controls;

/// <summary>
/// 轻量液态玻璃风格滑块（纯白底、细轨道、白色圆形滑钮）。
/// 支持鼠标/触摸拖动、方向键、Home/End、PageUp/PageDown，按 StepFrequency 吸附。
/// </summary>
public sealed partial class LiquidSlider : UserControl
{
    private const double ThumbSize = 24;
    private const double HaloSize = 30;
    private const double Pad = ThumbSize / 2;

    private bool _isLoaded;
    private bool _isDragging;

    public event EventHandler? ValueChanged;

    public LiquidSlider()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            _isLoaded = true;
            UpdateVisual();
        };
        Unloaded += (_, _) => _isLoaded = false;
    }

    public static readonly DependencyProperty MinimumProperty = DependencyProperty.Register(
        nameof(Minimum), typeof(double), typeof(LiquidSlider), new PropertyMetadata(0d, OnVisualPropertyChanged));

    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
        nameof(Maximum), typeof(double), typeof(LiquidSlider), new PropertyMetadata(100d, OnVisualPropertyChanged));

    public static readonly DependencyProperty StepFrequencyProperty = DependencyProperty.Register(
        nameof(StepFrequency), typeof(double), typeof(LiquidSlider), new PropertyMetadata(1d, OnVisualPropertyChanged));

    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(double), typeof(LiquidSlider), new PropertyMetadata(0d, OnValuePropertyChanged));

    public double Minimum
    {
        get => (double)GetValue(MinimumProperty);
        set => SetValue(MinimumProperty, value);
    }

    public double Maximum
    {
        get => (double)GetValue(MaximumProperty);
        set => SetValue(MaximumProperty, value);
    }

    public double StepFrequency
    {
        get => (double)GetValue(StepFrequencyProperty);
        set => SetValue(StepFrequencyProperty, value);
    }

    public double Value
    {
        get => (double)GetValue(ValueProperty);
        set => SetValue(ValueProperty, ClampAndSnap(value));
    }

    private static void OnVisualPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((LiquidSlider)d).UpdateVisual();
    }

    private static void OnValuePropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var slider = (LiquidSlider)d;
        slider.UpdateVisual();
        if (slider._isLoaded && e.OldValue is double oldValue && e.NewValue is double newValue && Math.Abs(oldValue - newValue) > 1e-9)
            slider.ValueChanged?.Invoke(slider, EventArgs.Empty);
    }

    private double ClampAndSnap(double raw)
    {
        var min = Minimum;
        var max = Maximum;
        if (max <= min) return min;
        var clamped = Math.Clamp(raw, min, max);
        var step = StepFrequency;
        if (step > 0)
        {
            clamped = min + Math.Round((clamped - min) / step, MidpointRounding.AwayFromZero) * step;
            clamped = Math.Clamp(clamped, min, max);
        }
        return clamped;
    }

    private void UpdateVisual()
    {
        if (RootCanvas == null || Track == null || Fill == null || Thumb == null || ThumbHalo == null) return;
        var width = RootCanvas.ActualWidth;
        if (width <= ThumbSize || double.IsNaN(width)) return;

        var min = Minimum;
        var max = Maximum;
        var ratio = max <= min ? 0 : Math.Clamp((Value - min) / (max - min), 0, 1);
        var travel = width - ThumbSize;
        var trackX = Pad;
        var trackWidth = Math.Max(0, width - 2 * Pad);

        Canvas.SetLeft(Track, trackX);
        Track.Width = trackWidth;
        Canvas.SetLeft(Fill, trackX);
        Fill.Width = Math.Max(0, trackWidth * ratio);
        var thumbLeft = ratio * travel;
        Canvas.SetLeft(Thumb, thumbLeft);
        Canvas.SetLeft(ThumbHalo, thumbLeft - (HaloSize - ThumbSize) / 2);
    }

    private void OnCanvasSizeChanged(object sender, SizeChangedEventArgs e) => UpdateVisual();

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!IsEnabled) return;
        Focus(FocusState.Pointer);
        _isDragging = true;
        RootCanvas.CapturePointer(e.Pointer);
        SetFromPointer(e.GetCurrentPoint(RootCanvas).Position.X);
        e.Handled = true;
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDragging) return;
        SetFromPointer(e.GetCurrentPoint(RootCanvas).Position.X);
        e.Handled = true;
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDragging) return;
        _isDragging = false;
        RootCanvas.ReleasePointerCapture(e.Pointer);
        e.Handled = true;
    }

    private void OnPointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        _isDragging = false;
        e.Handled = true;
    }

    private void OnPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        _isDragging = false;
    }

    private void SetFromPointer(double x)
    {
        var width = RootCanvas.ActualWidth;
        var travel = width - ThumbSize;
        if (travel <= 0) return;
        var ratio = Math.Clamp((x - Pad) / travel, 0, 1);
        Value = Minimum + ratio * (Maximum - Minimum);
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!IsEnabled) return;
        var step = Math.Max(StepFrequency, 1e-6);
        var handled = true;
        switch (e.Key)
        {
            case VirtualKey.Left:
            case VirtualKey.Down:
                Value = Value - step;
                break;
            case VirtualKey.Right:
            case VirtualKey.Up:
                Value = Value + step;
                break;
            case VirtualKey.PageDown:
                Value = Value - step * 4;
                break;
            case VirtualKey.PageUp:
                Value = Value + step * 4;
                break;
            case VirtualKey.Home:
                Value = Minimum;
                break;
            case VirtualKey.End:
                Value = Maximum;
                break;
            default:
                handled = false;
                break;
        }
        if (handled) e.Handled = true;
    }
}
