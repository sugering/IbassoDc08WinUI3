using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using IbassoDc08.Models;
using IbassoDc08.Services;
using IbassoDc08.ViewModels;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.Graphics;
using Windows.UI;

namespace IbassoDc08;

public sealed partial class MainWindow : Window
{
    private readonly Dc08ViewModel _viewModel;
    private readonly Button[] _filterTabs;
    private readonly Rectangle[] _filterIndicators;
    private readonly Button[] _gainButtons;
    private readonly Button[] _outputButtons;
    private bool _syncingUi;
    private bool _uiReady;
    private CancellationTokenSource? _balanceDebounce;
    private bool _peakDragging;
    private uint _peakPointerId;
    private double _peakGrabOffsetX;
    private int? _peakDragVolume;
    private const double SpectrumInset = 82;
    private DispatcherTimer? _spectrumTimer;
    private Polyline? _spectrumLine1;
    private Polyline? _spectrumLine2;
    private Polyline? _spectrumLine3;
    private double _spectrumPhase;
    private Line? _spectrumBaseline;
    private Line? _spectrumMarker;
    private TextBlock? _spectrumValueLabel;
    private Polygon? _spectrumFill;
    private readonly List<TextBlock> _spectrumTickLabels = new();
    private readonly List<Line> _spectrumTickLines = new();
    private readonly List<int> _spectrumTickPcts = new();
    private Brush? _spectrumAccent;
    private Brush? _spectrumSecondary;
    private Brush? _spectrumCritical;

    public MainWindow()
    {
        InitializeComponent();

        _viewModel = new Dc08ViewModel(DispatcherQueue.GetForCurrentThread());
        _viewModel.PropertyChanged += (_, _) => RefreshFromViewModel();
        LogsListView.ItemsSource = _viewModel.Logs;
        _viewModel.ConfirmHighVolumeAsync = ConfirmHighVolumeAsync;
        _spectrumTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _spectrumTimer.Tick += (_, _) => DrawSpectrumFrame();
        Closed += (_, _) => _spectrumTimer.Stop();

        _filterTabs = new[] { FilterTab0, FilterTab1, FilterTab2, FilterTab3, FilterTab4 };
        _filterIndicators = new[] { FilterIndicator0, FilterIndicator1, FilterIndicator2, FilterIndicator3, FilterIndicator4 };
        _gainButtons = new[] { GainBtn0, GainBtn1, GainBtn2 };
        _outputButtons = new[] { OutputBtn0, OutputBtn1 };

        LoadProductImage();
        AppWindow.Resize(new SizeInt32(1320, 900));
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = 1020;
            presenter.PreferredMinimumHeight = 720;
        }

        RootGrid.ActualThemeChanged += (_, _) => { DrawSpectrumTicks(); RefreshFromViewModel(); DrawImpulse(); };
        RootGrid.Loaded += MainWindow_Loaded;
        RefreshFromViewModel();
    }

    private void LoadProductImage()
    {
        string path = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "product.png");
        if (!System.IO.File.Exists(path)) return;
        try
        {
            ProductImage.Source = new BitmapImage(new Uri("file:///" + path.Replace('\\', '/')));
        }
        catch (Exception ex)
        {
            _viewModel.AddLog($"产品图片加载失败：{ex.Message}", "warning");
        }
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        _uiReady = true;
        _spectrumTimer?.Start();
        DrawSpectrumTicks();
        DrawImpulse();
        try { await _viewModel.ConnectAsync(); }
        catch (Exception ex) { _viewModel.AddLog($"自动连接失败：{ex.Message}", "error"); }
        RefreshFromViewModel();
    }

    private async void ConnectButton_Click(object sender, RoutedEventArgs e)
    {
        try { await _viewModel.ConnectAsync(); }
        catch (Exception ex) { _viewModel.AddLog($"连接失败：{ex.Message}", "error"); }
        RefreshFromViewModel();
    }

    private void DisconnectButton_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.Disconnect();
        RefreshFromViewModel();
    }

    private async Task<bool> ConfirmHighVolumeAsync(int target)
    {
        var dialog = new ContentDialog
        {
            Title = $"音量将升至 {target}%",
            Content = "这高于 50%，继续后硬件音量会逐步（小步渐进）提高，声音可能明显变大。确实要继续吗？取消将保持当前音量不写入。",
            PrimaryButtonText = "确定提高",
            SecondaryButtonText = "取消",
            DefaultButton = ContentDialogButton.Secondary,
            XamlRoot = Content.XamlRoot,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private async void BalanceSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_syncingUi) return;
        if (!_uiReady) return;
        int value = (int)e.NewValue;
        UpdateBalanceLabels(value);
        _balanceDebounce?.Cancel();
        _balanceDebounce?.Dispose();
        var cts = new CancellationTokenSource();
        _balanceDebounce = cts;
        try
        {
            await Task.Delay(100, cts.Token);
            await _viewModel.SetBalanceAsync(value);
        }
        catch (TaskCanceledException) { }
        catch (Exception ex) { _viewModel.AddLog($"平衡下发失败：{ex.Message}", "error"); }
    }

    private async void FilterTab_Click(object sender, RoutedEventArgs e)
    {
        int index = int.Parse(((Button)sender).Tag.ToString()!);
        try { await _viewModel.SetFilterAsync(index); }
        catch (Exception ex) { _viewModel.AddLog($"滤波器下发失败：{ex.Message}", "error"); }
        RefreshFilterButtons();
        DrawImpulse();
    }

    private async void GainButton_Click(object sender, RoutedEventArgs e)
    {
        int index = int.Parse(((Button)sender).Tag.ToString()!);
        try { await _viewModel.SetGainAsync(index); }
        catch (Exception ex) { _viewModel.AddLog($"增益下发失败：{ex.Message}", "error"); }
        RefreshSegmentedButtons();
    }

    private async void OutputButton_Click(object sender, RoutedEventArgs e)
    {
        int index = int.Parse(((Button)sender).Tag.ToString()!);
        try { await _viewModel.SetOutputModeAsync(index); }
        catch (Exception ex) { _viewModel.AddLog($"输出模式下发失败：{ex.Message}", "error"); }
        RefreshSegmentedButtons();
    }

    private void ImpulseCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => DrawImpulse();

    private void RefreshFromViewModel()
    {
        if (DispatcherQueue != null && !DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(RefreshFromViewModel);
            return;
        }

        StatusTextBlock.Text = _viewModel.StatusText;
        ConnectButton.IsEnabled = !_viewModel.IsConnected;
        DisconnectButton.IsEnabled = _viewModel.IsConnected;
        DeviceStatusTextBlock.Text = _viewModel.IsConnected
            ? _viewModel.StatusText + "。调整任意控件将立即通过 HID 下发到设备。"
            : "未检测到设备，当前为预览模式：控件可操作但不会向硬件下发命令。插入 DC08 后点连接设备。";

        _syncingUi = true;
        try
        {
            if ((int)BalanceSlider.Value != _viewModel.Balance) BalanceSlider.Value = _viewModel.Balance;
        }
        finally { _syncingUi = false; }

        // Unknown volume: spectrum shows no peak (see DrawSpectrumFrame).
        DrawSpectrumFrame();
        UpdateBalanceLabels(_viewModel.Balance);
        RefreshFilterButtons();
        RefreshSegmentedButtons();
    }

    private void UpdateBalanceLabels(int value)
    {
        BalanceValueTextBlock.Text = Dc08ViewModel.FormatBalance(value);
        BalanceSideTextBlock.Text = value == 10 ? "居中" : value < 10 ? "偏左" : "偏右";
    }

    private void RefreshFilterButtons()
    {
        var accent = GetThemeBrush("AccentFillColorDefaultBrush", Colors.DodgerBlue);
        var def = Dc08Filters.All[_viewModel.FilterIndex];
        FilterValueTextBlock.Text = def.LabelZh + " · " + def.LabelEn;
        for (int i = 0; i < _filterTabs.Length; i++)
        {
            bool selected = i == _viewModel.FilterIndex;
            _filterIndicators[i].Fill = selected ? accent : new SolidColorBrush(Colors.Transparent);
            _filterTabs[i].Foreground = GetThemeBrush(selected ? "TextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush", Colors.Gray);
        }
    }

    private void RefreshSegmentedButtons()
    {
        for (int i = 0; i < _gainButtons.Length; i++) SetSelected(_gainButtons[i], i == _viewModel.Gain);
        for (int i = 0; i < _outputButtons.Length; i++) SetSelected(_outputButtons[i], i == _viewModel.OutputMode);
    }

    private void SetSelected(Button button, bool selected)
    {
        if (selected)
        {
            button.Background = GetThemeBrush("AccentFillColorDefaultBrush", Colors.DodgerBlue);
            button.Foreground = GetThemeBrush("TextOnAccentFillColorDefaultBrush", Colors.White);
        }
        else
        {
            button.Background = GetThemeBrush("ControlFillColorSecondaryBrush", Colors.Gray);
            button.Foreground = GetThemeBrush("TextFillColorPrimaryBrush", Colors.Black);
        }
    }

    private static Brush GetThemeBrush(string key, Color fallback)
    {
        if (Application.Current.Resources.TryGetValue(key, out object? value) && value is Brush brush) return brush;
        return new SolidColorBrush(fallback);
    }

    private static Brush VolumeColor(int v)
    {
        if (v >= 75) return new SolidColorBrush(Color.FromArgb(255, 209, 52, 56));
        if (v >= 50) return new SolidColorBrush(Color.FromArgb(255, 230, 124, 0));
        if (v >= 30) return new SolidColorBrush(Color.FromArgb(255, 199, 138, 0));
        return new SolidColorBrush(Color.FromArgb(255, 46, 158, 79));
    }

    private void SpectrumCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        DrawSpectrumTicks();
        DrawSpectrumFrame();
    }

    private int SpectrumVolumePercent()
    {
        // While the peak itself is being dragged, the peak previews the target
        // position; the hardware write only happens on release (handlers below).
        if (_peakDragVolume.HasValue) return _peakDragVolume.Value;
        if (_viewModel.IsConnected && !_viewModel.VolumeIsKnown) return 0;
        return _viewModel.IsConnected ? _viewModel.HardwareVolume : _viewModel.Volume;
    }

    // Theoretical peak SPL at full-scale reference for the common chain:
    // DC08 balanced 4.4 (2.6 Vrms into ~32 ohm at 0 dB) into the 22 ohm /
    // 112 dB-per-mW IEM gives ~136.9 dB SPL; each UI volume step subtracts
    // 0.5 dB per CS43131 PCM_VOLUME code (datasheet 7.5.3: 0x00 = 0 dB,
    // 0xFF = digital mute, which is exactly VolumeTable[0]).
    private static double TheoreticalPeakSpl(int vol)
    {
        if (vol <= 0) return 0;
        int code = Dc08Protocol.VolumeTable[Math.Clamp(vol, 0, 100)];
        return 136.9 - 0.5 * code;
    }

    // Sea level (the spectrum's zero line): loudness indication mapped from the
    // theoretical peak SPL range of 1%..100% onto the canvas. Mute/unknown rests on the floor.
    private double SeaLevelY(int vol)
    {
        if (vol <= 0) return 78;
        double t = Math.Clamp((TheoreticalPeakSpl(vol) - 59.4) / (136.9 - 59.4), 0, 1);
        return 78 - 30 * t;
    }

    // Dynamic-range indication window: strings separate fully only while the theoretical
    // peak SPL sits in the clean listening window; below it quiet detail sinks under the
    // hearing threshold, above it this stands in for distortion/compression.
    private static double DynamicAudibility(double splPeak)
    {
        if (splPeak <= 50) return 0.10;
        if (splPeak < 75) return 0.10 + 0.90 * (splPeak - 50) / 25;
        if (splPeak <= 115) return 1.0;
        if (splPeak < 132) return 1.0 - 0.65 * (splPeak - 115) / 17;
        return 0.35;
    }

    private double SpectrumXFromPercent(int pct)
    {
        double w = SpectrumCanvas.ActualWidth;
        double plotW = Math.Max(1, w - 2 * SpectrumInset);
        return SpectrumInset + plotW * Math.Clamp(pct, 0, 100) / 100.0;
    }

    private int? SpectrumPercentFromX(double x)
    {
        double w = SpectrumCanvas.ActualWidth;
        if (w < 50) return null;
        double plotW = w - 2 * SpectrumInset;
        if (plotW <= 0) return null;
        double pct = (x - SpectrumInset) / plotW * 100.0;
        return (int)Math.Round(Math.Clamp(pct, 0, 100));
    }

    // The peak is the volume handle (there is no separate slider anymore): grab
    // the peak (or its dashed drop-line) and pull it sideways. Dragging only
    // previews the target position; releasing commits through the safety path
    // (50% warning + segmented slew), so nothing is ever written mid-drag.
    // While the hardware volume is unknown no peak is drawn, so pressing
    // anywhere on the scale establishes the volume on release instead.
    private void SpectrumCanvas_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!_uiReady || _peakDragging) return;
        var point = e.GetCurrentPoint(SpectrumCanvas).Position;
        if (point.Y < 0 || point.Y > SeaLevelY(SpectrumVolumePercent()) + 16) return;
        bool unknown = _viewModel.IsConnected && !_viewModel.VolumeIsKnown;
        if (unknown)
        {
            int? pct = SpectrumPercentFromX(point.X);
            if (pct == null) return;
            _peakDragging = true;
            _peakPointerId = e.Pointer.PointerId;
            _peakGrabOffsetX = 0;
            _peakDragVolume = pct.Value;
        }
        else
        {
            double centerX = SpectrumXFromPercent(SpectrumVolumePercent());
            if (Math.Abs(point.X - centerX) > 34) return;
            _peakDragging = true;
            _peakPointerId = e.Pointer.PointerId;
            _peakGrabOffsetX = point.X - centerX;
            _peakDragVolume = SpectrumVolumePercent();
        }
        SpectrumCanvas.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void SpectrumCanvas_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_peakDragging || e.Pointer.PointerId != _peakPointerId) return;
        var point = e.GetCurrentPoint(SpectrumCanvas).Position;
        int? pct = SpectrumPercentFromX(point.X - _peakGrabOffsetX);
        if (pct == null) return;
        _peakDragVolume = pct.Value;
        DrawSpectrumFrame();
        e.Handled = true;
    }

    private void SpectrumCanvas_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_peakDragging || e.Pointer.PointerId != _peakPointerId) return;
        _peakDragging = false;
        SpectrumCanvas.ReleasePointerCapture(e.Pointer);
        int target = _peakDragVolume ?? _viewModel.Volume;
        _peakDragVolume = null;
        e.Handled = true;
        _ = CommitPeakDragVolumeAsync(target);
    }

    private void SpectrumCanvas_PointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (!_peakDragging || e.Pointer.PointerId != _peakPointerId) return;
        _peakDragging = false;
        _peakDragVolume = null;
        RefreshFromViewModel();
        e.Handled = true;
    }

    private async Task CommitPeakDragVolumeAsync(int target)
    {
        try { await _viewModel.SetVolumeAsync(target); }
        catch (Exception ex) { _viewModel.AddLog("音量下发失败：" + ex.Message, "error"); }
        finally { if (!_peakDragging) _peakDragVolume = null; DrawSpectrumFrame(); }
    }

    private static LinearGradientBrush MakeFadeBrush(Color color, double maxAlpha, double w, double inset)
    {
        var brush = new LinearGradientBrush { MappingMode = BrushMappingMode.Absolute, StartPoint = new Point(0, 0), EndPoint = new Point(w, 0) };
        double edge = Math.Clamp(inset / Math.Max(1, w), 0, 0.5);
        byte a = (byte)(255 * Math.Clamp(maxAlpha, 0, 1));
        brush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0, color.R, color.G, color.B), Offset = 0 });
        brush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(a, color.R, color.G, color.B), Offset = edge });
        brush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(a, color.R, color.G, color.B), Offset = 1 - edge });
        brush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0, color.R, color.G, color.B), Offset = 1 });
        return brush;
    }


    private void DrawSpectrumTicks()
    {
        SpectrumCanvas.Children.Clear();
        _spectrumLine1 = null;
        _spectrumLine2 = null;
        _spectrumLine3 = null;
        _spectrumMarker = null;
        _spectrumBaseline = null;
        _spectrumValueLabel = null;
        _spectrumFill = null;
        _spectrumTickLabels.Clear();
        _spectrumTickLines.Clear();
        _spectrumTickPcts.Clear();
        double w = SpectrumCanvas.ActualWidth;
        if (w < 50) return;
        double baseY = SeaLevelY(SpectrumVolumePercent());
        const double inset = 82;
        _spectrumSecondary = GetThemeBrush("TextFillColorSecondaryBrush", Colors.Gray);
        _spectrumCritical = GetThemeBrush("TextFillColorCriticalBrush", Colors.Red);
        _spectrumAccent = GetThemeBrush("AccentFillColorDefaultBrush", Colors.DodgerBlue);
        var baseline = new Line { X1 = inset, X2 = w - inset, Y1 = baseY, Y2 = baseY, Stroke = GetThemeBrush("DividerStrokeColorDefaultBrush", Colors.Gray), StrokeThickness = 1, Opacity = 0.55 };
        _spectrumBaseline = baseline;
        SpectrumCanvas.Children.Add(baseline);
        foreach (int pct in new[] { 0, 25, 50, 75, 100 })
        {
            double x = inset + (w - 2 * inset) * pct / 100.0;
            bool danger = pct >= 50;
            var tick = new Line { X1 = x, X2 = x, Y1 = baseY, Y2 = baseY + 6, Stroke = danger ? _spectrumCritical : _spectrumSecondary, StrokeThickness = danger ? 1.6 : 1, Opacity = 0.6 };
            SpectrumCanvas.Children.Add(tick);
            _spectrumTickLines.Add(tick);
            var label = new TextBlock { Text = pct.ToString(), FontSize = 9, Opacity = danger ? 0.75 : 0.55, Foreground = danger ? _spectrumCritical : _spectrumSecondary };
            Canvas.SetLeft(label, x - 6);
            Canvas.SetTop(label, baseY + 8);
            SpectrumCanvas.Children.Add(label);
            _spectrumTickLabels.Add(label);
            _spectrumTickPcts.Add(pct);
        }
        var accentColor = (_spectrumAccent as SolidColorBrush)?.Color ?? Colors.DodgerBlue;
        _spectrumFill = new Polygon { Fill = MakeFadeBrush(accentColor, 0.16, w, inset) };
        SpectrumCanvas.Children.Add(_spectrumFill);
        _spectrumLine1 = new Polyline { Stroke = MakeFadeBrush(accentColor, 1.0, w, inset), StrokeThickness = 2.2, StrokeLineJoin = PenLineJoin.Round };
        _spectrumLine2 = new Polyline { Stroke = MakeFadeBrush(accentColor, 0.55, w, inset), StrokeThickness = 1.4, StrokeLineJoin = PenLineJoin.Round };
        _spectrumLine3 = new Polyline { Stroke = MakeFadeBrush(accentColor, 0.35, w, inset), StrokeThickness = 1.2, StrokeLineJoin = PenLineJoin.Round };
        SpectrumCanvas.Children.Add(_spectrumLine1);
        SpectrumCanvas.Children.Add(_spectrumLine2);
        SpectrumCanvas.Children.Add(_spectrumLine3);
        _spectrumMarker = new Line { Y1 = 10, Y2 = 66, Stroke = _spectrumAccent, StrokeThickness = 1.2, Opacity = 0.65, StrokeDashArray = new DoubleCollection { 3, 3 } };
        SpectrumCanvas.Children.Add(_spectrumMarker);
        _spectrumValueLabel = new TextBlock { FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Text = "--" };
        Canvas.SetTop(_spectrumValueLabel, 68);
        SpectrumCanvas.Children.Add(_spectrumValueLabel);
    }

    private void DrawSpectrumFrame()
    {
        if (_spectrumLine1 == null || _spectrumLine2 == null || _spectrumLine3 == null || _spectrumMarker == null || _spectrumValueLabel == null || _spectrumFill == null || _viewModel == null) return;
        double w = SpectrumCanvas.ActualWidth;
        if (w < 50) return;
        const double inset = 82;
        int vol = SpectrumVolumePercent();
        bool unknown = _viewModel.IsConnected && !_viewModel.VolumeIsKnown && !_peakDragVolume.HasValue;
        double baseY = SeaLevelY(vol);
        double frac = Math.Clamp(vol / 100.0, 0, 1);
        double phase = _spectrumPhase;
        _spectrumPhase += 0.07 + frac * 0.04;
        double plotW = w - 2 * inset;
        double centerX = inset + plotW * frac;
        double hillHeight = unknown ? 0 : 16 + 26 * frac;
        double apexY = Math.Max(8, baseY - hillHeight);
        _spectrumMarker.X1 = centerX;
        _spectrumMarker.X2 = centerX;
        _spectrumMarker.Y1 = apexY;
        _spectrumMarker.Y2 = baseY;
        _spectrumMarker.Opacity = unknown ? 0 : 0.65;
        if (_spectrumBaseline != null) { _spectrumBaseline.Y1 = baseY; _spectrumBaseline.Y2 = baseY; }
        // String separation = simulated program dynamics (slow swell) x the SPL window.
        double swell = Math.Clamp(0.62 + 0.26 * Math.Sin(phase * 0.16) + 0.17 * Math.Sin(phase * 0.045 + 1.7), 0.25, 1.0);
        double separation = unknown ? 0 : DynamicAudibility(TheoreticalPeakSpl(vol)) * swell;
        double ampScale = unknown ? 0.15 : 0.15 + 0.85 * separation;
        double lag = separation * 1.5;
        double bottomY = baseY + 22;
        // If the current-value marker overlaps a static tick, hide that tick (label + mark)
        // so the scale does not duplicate the current value.
        for (int i = 0; i < _spectrumTickPcts.Count; i++)
        {
            double tickX = inset + plotW * _spectrumTickPcts[i] / 100.0;
            bool overlap = Math.Abs(tickX - centerX) < 16;
            if (i < _spectrumTickLabels.Count) { _spectrumTickLabels[i].Opacity = overlap ? 0 : (_spectrumTickPcts[i] >= 50 ? 0.75 : 0.55); Canvas.SetTop(_spectrumTickLabels[i], baseY + 8); }
            if (i < _spectrumTickLines.Count) { _spectrumTickLines[i].Opacity = overlap ? 0 : 0.6; _spectrumTickLines[i].Y1 = baseY; _spectrumTickLines[i].Y2 = baseY + 6; }
        }
        _spectrumValueLabel.Text = unknown ? "--" : vol.ToString();
        _spectrumValueLabel.Foreground = unknown ? _spectrumSecondary : VolumeColor(vol);
        Canvas.SetLeft(_spectrumValueLabel, Math.Clamp(centerX - 8, 2, w - 26));
        Canvas.SetTop(_spectrumValueLabel, baseY + 24);
        var p1 = new PointCollection();
        var p2 = new PointCollection();
        var p3 = new PointCollection();
        for (double x = 0; x <= w; x += 4)
        {
            double u = (x - inset) / Math.Max(1, plotW);
            double du = u - frac;
            double gaussSharp = Math.Exp(-(du * du) / (2 * 0.03 * 0.03));
            double gaussWide = Math.Exp(-(du * du) / (2 * 0.18 * 0.18));
            double hill = hillHeight * gaussSharp;
            double rippleAmp = ampScale * (2 + 9 * frac) * (0.35 + 0.65 * gaussWide);
            double ampB = ampScale * (2 + 10 * frac) * (0.4 + 0.6 * gaussWide);
            double ampC = ampScale * (1.6 + 8 * frac) * (0.35 + 0.65 * gaussWide);
            double y1 = baseY - hill + rippleAmp * Math.Sin(u * Math.PI * 2 * 3 + phase + lag) + rippleAmp * 0.4 * Math.Sin(u * Math.PI * 2 * 7 - phase * 1.6);
            double y2 = baseY - hill * 0.55 + ampB * Math.Sin(u * Math.PI * 2 * 2.2 + phase + 1.7) + ampB * 0.45 * Math.Sin(u * Math.PI * 2 * 5.3 - phase * 1.3);
            double y3 = baseY - hill * 0.35 + ampC * Math.Sin(u * Math.PI * 2 * 3.1 - phase * 0.9 + 0.6 - lag) + ampC * 0.5 * Math.Sin(u * Math.PI * 2 * 7.7 + phase * 1.1);
            p1.Add(new Point(x, Math.Clamp(y1, 6, bottomY)));
            p2.Add(new Point(x, Math.Clamp(y2, 6, bottomY)));
            p3.Add(new Point(x, Math.Clamp(y3, 6, bottomY)));
        }
        var fillPoints = new PointCollection();
        foreach (var pt in p1) fillPoints.Add(pt);
        fillPoints.Add(new Point(w, baseY));
        fillPoints.Add(new Point(0, baseY));
        _spectrumFill.Points = fillPoints;
        _spectrumLine1.Points = p1;
        _spectrumLine2.Points = p2;
        _spectrumLine3.Points = p3;
    }

    private void DrawImpulse()
    {
        if (_viewModel == null) return;
        var def = Dc08Filters.All[_viewModel.FilterIndex];
        var range = ImpulseResponseGenerator.GetVisibleRange(def.Preview);
        ImpulseRangeTextBlock.Text = "x " + range.Min.ToString("0") + " – " + range.Max.ToString("0");

        double width = ImpulseCanvas.ActualWidth > 60 ? ImpulseCanvas.ActualWidth : 640;
        double height = ImpulseCanvas.ActualHeight > 60 ? ImpulseCanvas.ActualHeight : 200;
        const double left = 54, right = 12, top = 10, bottom = 24;
        double plotW = width - left - right;
        double plotH = height - top - bottom;
        if (plotW <= 0 || plotH <= 0) return;

        double MapX(double x) => left + (x - range.Min) / (range.Max - range.Min) * plotW;
        double MapY(double y) => top + plotH - (y - ImpulseResponseGenerator.YMin) / (ImpulseResponseGenerator.YMax - ImpulseResponseGenerator.YMin) * plotH;

        ImpulseCanvas.Children.Clear();
        var gridBrush = GetThemeBrush("DividerStrokeColorDefaultBrush", Colors.Gray);
        var labelBrush = GetThemeBrush("TextFillColorSecondaryBrush", Colors.Gray);
        var accent = GetThemeBrush("AccentFillColorDefaultBrush", Colors.DodgerBlue);

        foreach (double yt in new[] { -12500.0, 0.0, 12500.0, 25000.0, 37500.0, 50000.0, 62500.0 })
        {
            double y = MapY(yt);
            var line = new Line { X1 = left, X2 = left + plotW, Y1 = y, Y2 = y, Stroke = gridBrush, StrokeThickness = yt == 0 ? 1.2 : 0.7 };
            ImpulseCanvas.Children.Add(line);
            string labelText = yt == 0 ? "0" : (yt < 0 ? "-" : "") + (Math.Abs(yt) / 1000.0).ToString("0.#") + "k";
            var label = new TextBlock { Text = labelText, FontSize = 10, Foreground = labelBrush };
            Canvas.SetLeft(label, 2);
            Canvas.SetTop(label, y - 7);
            ImpulseCanvas.Children.Add(label);
        }

        var samples = ImpulseResponseGenerator.Generate(def.Preview);
        var points = new PointCollection();
        foreach (var sample in samples)
        {
            if (sample.X < range.Min || sample.X > range.Max) continue;
            points.Add(new Point(MapX(sample.X), MapY(sample.Y)));
        }
        if (points.Count < 2) return;

        double baseY = MapY(0);
        var fillPoints = new PointCollection();
        foreach (var pt in points) fillPoints.Add(pt);
        fillPoints.Add(new Point(points[points.Count - 1].X, baseY));
        fillPoints.Add(new Point(points[0].X, baseY));
        var polygon = new Polygon { Points = fillPoints, Fill = accent, Opacity = 0.14 };
        ImpulseCanvas.Children.Add(polygon);

        var curve = new Polyline { Points = points, Stroke = accent, StrokeThickness = 2, StrokeLineJoin = PenLineJoin.Round };
        ImpulseCanvas.Children.Add(curve);

        for (int i = 0; i < 7; i++)
        {
            double tickValue = range.Min + (range.Max - range.Min) * i / 6.0;
            double x = MapX(tickValue);
            var tick = new Line { X1 = x, X2 = x, Y1 = top + plotH, Y2 = top + plotH + 4, Stroke = gridBrush, StrokeThickness = 1 };
            ImpulseCanvas.Children.Add(tick);
            var label = new TextBlock { Text = Math.Round(tickValue).ToString("0"), FontSize = 10, Foreground = labelBrush };
            Canvas.SetLeft(label, x - 6);
            Canvas.SetTop(label, top + plotH + 6);
            ImpulseCanvas.Children.Add(label);
        }
    }
}
