using System;
using System.Collections.Generic;

namespace IbassoDc08.Models;

/// <summary>
/// Impulse-response model parameters for one digital filter preset.
/// Values are copied from the web console (Dc08View filter definitions);
/// the preview curve is generated from them by <see cref="ImpulseResponseGenerator"/>,
/// exactly as the web FilterCard does, instead of drawing a fixed shape.
/// </summary>
public sealed record ImpulseParams(
    double Center,
    double ImpulseScale,
    double ImpulseFreq,
    double EnvelopeDecay,
    double PeakHeight,
    double PeakWidth,
    double PhaseShift,
    double PreRatio,
    double PostRatio,
    double BaselineDip);

public sealed record FilterDefinition(
    int Index,
    string Key,
    string LabelZh,
    string LabelEn,
    int RegisterValue,
    ImpulseParams Preview);

public static class Dc08Filters
{
    public const string FilterTitleZh = "数字滤波器";
    public const string GainTitleZh = "增益档位";
    public const string OutputTitleZh = "输出模式";
    public const string BalanceTitleZh = "声道平衡";
    public const string VolumeTitleZh = "音量";

    public static readonly string[] GainLabelsZh = { "低增益", "中增益", "高增益" };
    public static readonly string[] OutputLabelsZh = { "标准", "增强" };

    // Array order, Chinese labels (controls.filter.standard.0..4) and preview
    // parameters all follow Dc08View.js. RegisterValue follows Rt.FILTER_VALUES.
    public static readonly IReadOnlyList<FilterDefinition> All = new[]
    {
        new FilterDefinition(0, "fast-rolloff", "快速滚降", "Fast Roll-off", 66,
            new ImpulseParams(Center: 34.7, ImpulseScale: 11800, ImpulseFreq: 3.2, EnvelopeDecay: 5.6, PeakHeight: 55200, PeakWidth: 0.74, PhaseShift: 0, PreRatio: 0.92, PostRatio: 0.92, BaselineDip: -1500)),
        new FilterDefinition(1, "ld-slow-rolloff", "慢速滚降", "Slow Roll-off", 130,
            new ImpulseParams(Center: 34.9, ImpulseScale: 9200, ImpulseFreq: 2.54, EnvelopeDecay: 8.6, PeakHeight: 50000, PeakWidth: 0.98, PhaseShift: 0.14, PreRatio: 0.24, PostRatio: 1.0, BaselineDip: -1100)),
        new FilterDefinition(2, "ld-fast-rolloff", "低延迟快速滚降", "LD Fast Roll-off", 2,
            new ImpulseParams(Center: 34.5, ImpulseScale: 10900, ImpulseFreq: 3.42, EnvelopeDecay: 4.8, PeakHeight: 54200, PeakWidth: 0.7, PhaseShift: 0.08, PreRatio: 0.18, PostRatio: 1.0, BaselineDip: -1400)),
        new FilterDefinition(3, "slow-rolloff", "低延迟慢速滚降", "LD Slow Roll-off", 194,
            new ImpulseParams(Center: 35.0, ImpulseScale: 8400, ImpulseFreq: 2.12, EnvelopeDecay: 10.4, PeakHeight: 47200, PeakWidth: 1.18, PhaseShift: 0.12, PreRatio: 0.88, PostRatio: 0.88, BaselineDip: -900)),
        new FilterDefinition(4, "nos", "非过采样", "NOS", 34,
            new ImpulseParams(Center: 35.2, ImpulseScale: 6200, ImpulseFreq: 1.72, EnvelopeDecay: 13.8, PeakHeight: 41800, PeakWidth: 1.42, PhaseShift: 0, PreRatio: 0.72, PostRatio: 0.72, BaselineDip: -650)),
    };
}

/// <summary>
/// Generates impulse-response samples from the model, mirroring the web
/// FilterCard formula sample for sample:
///   r     = x - center
///   y     = sin(r*impulseFreq + phaseShift) * impulseScale * exp(-|r|/envelopeDecay) * (r &lt; 0 ? preRatio : postRatio)
///         + exp(-r^2/peakWidth) * peakHeight
///         + exp(-r^2/120) * baselineDip
/// over x in [0, 70] with 901 samples. The visible x-window and the
/// y-range [-12500, 62500] also follow the web chart config.
/// </summary>
public static class ImpulseResponseGenerator
{
    public const double XMax = 70.0;
    public const double YMin = -12500.0;
    public const double YMax = 62500.0;

    public static List<(double X, double Y)> Generate(ImpulseParams p, int samples = 901)
    {
        var points = new List<(double X, double Y)>(samples);
        for (int i = 0; i < samples; i++)
        {
            double x = (double)i / (samples - 1) * XMax;
            double r = x - p.Center;
            double envelope = Math.Exp(-Math.Abs(r) / p.EnvelopeDecay);
            double ratio = r < 0 ? p.PreRatio : p.PostRatio;
            double damped = Math.Sin(r * p.ImpulseFreq + p.PhaseShift) * p.ImpulseScale * envelope * ratio;
            double peak = Math.Exp(-(r * r) / p.PeakWidth) * p.PeakHeight;
            double baseline = Math.Exp(-(r * r) / 120.0) * p.BaselineDip;
            points.Add((x, damped + peak + baseline));
        }
        return points;
    }

    /// <summary>Visible x-window around the impulse centre, as in the web chart.</summary>
    public static (double Min, double Max) GetVisibleRange(ImpulseParams p)
    {
        double width = Math.Clamp(p.EnvelopeDecay * 3.4 + 10.0, 28.0, 44.0);
        width = Math.Min(width, XMax);
        double min = Math.Clamp(p.Center - width / 2.0, 0.0, XMax - width);
        return (min, min + width);
    }
}
