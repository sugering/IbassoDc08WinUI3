using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Threading.Tasks;
using IbassoDc08.Services;
using Microsoft.UI.Dispatching;

namespace IbassoDc08.ViewModels;

public sealed record LogEntry(string Time, string Message, string Type);

/// <summary>
/// State mirrors the web store defaults set by Rt.initialize():
/// volume 50, balance 10, gain 0, filter 0, outputMode 0 — with no device read-back.
/// When no device is connected the app runs in preview mode: controls stay
/// usable and state updates locally, but nothing is written to HID.
/// </summary>
public sealed class Dc08ViewModel : INotifyPropertyChanged
{
    private readonly DispatcherQueue? _dispatcher;
    private readonly HidDc08Transport _transport;
    private readonly Dc08Protocol _protocol;

    private int _volume = 0; // placeholder while hardware volume is unknown; synced from device reports
    private int _hardwareVolume;
    private int _balance = 10;
    private int _gain;
    private int _filterIndex;
    private int _outputMode;
    private bool _isConnected;
    private string _statusText = "未连接 · 预览模式";
    private int _activeVolumeWrites;
    private int _volumeRequestId;
    private int _hardwareSyncVersion;
    private bool _volumeKnownFromHardware;

    /// <summary>Set by the UI layer; asked before raising volume to 50% or above from below.</summary>
    public Func<int, Task<bool>>? ConfirmHighVolumeAsync { get; set; }

    public Dc08ViewModel(DispatcherQueue? dispatcher)
    {
        _dispatcher = dispatcher;
        _transport = new HidDc08Transport(AddLog);
        _protocol = new Dc08Protocol(_transport, AddLog);
        _transport.InputReportReceived += OnInputReport;
        var saved = AppSettingsStore.Load();
        _filterIndex = saved.FilterIndex;
        _gain = saved.Gain;
        _outputMode = saved.OutputMode;
        _balance = saved.Balance;
        AddLog($"DC08 控制台已启动（WinUI 3 移植版）。已加载保存设置：滤波 {Models.Dc08Filters.All[_filterIndex].LabelZh} / 增益 {Models.Dc08Filters.GainLabelsZh[_gain]} / 输出 {Models.Dc08Filters.OutputLabelsZh[_outputMode]} / 平衡 {FormatBalance(_balance)}。音量以硬件同步为准。", "info");
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<LogEntry> Logs { get; } = new();

    // Mirror every log line to %TEMP%\IbassoDc08.log so connection problems can be diagnosed offline.
    private static readonly object LogFileLock = new();
    private static readonly string LogFilePath = Path.Combine(Path.GetTempPath(), "IbassoDc08.log");

    public int Volume { get => _volume; private set => SetField(ref _volume, value); }
    public int HardwareVolume { get => _hardwareVolume; private set => SetField(ref _hardwareVolume, value); }
    public int Balance { get => _balance; private set => SetField(ref _balance, value); }
    public int Gain { get => _gain; private set => SetField(ref _gain, value); }
    public int FilterIndex { get => _filterIndex; private set => SetField(ref _filterIndex, value); }
    public int OutputMode { get => _outputMode; private set => SetField(ref _outputMode, value); }
    public bool IsConnected { get => _isConnected; private set => SetField(ref _isConnected, value); }
    public string StatusText { get => _statusText; private set => SetField(ref _statusText, value); }
    public bool VolumeIsKnown => _volumeKnownFromHardware;

    private void SetVolumeKnown()
    {
        if (_volumeKnownFromHardware) return;
        _volumeKnownFromHardware = true;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(VolumeIsKnown)));
    }

    public void AddLog(string message, string type = "info")
    {
        var entry = new LogEntry(DateTime.Now.ToString("HH:mm:ss"), message, type);
        void Add()
        {
            Logs.Add(entry);
            while (Logs.Count > 500) Logs.RemoveAt(0);
            try
            {
                lock (LogFileLock) File.AppendAllText(LogFilePath, $"{entry.Time} [{entry.Type}] {entry.Message}\n");
            }
            catch { }
        }
        if (_dispatcher != null && !_dispatcher.HasThreadAccess) _dispatcher.TryEnqueue(Add);
        else Add();
    }

    public async Task ConnectAsync()
    {
        StatusText = "正在查找设备…";
        AddLog("正在查找 DC08（VID 0x262A / PID 0x1A0B）…", "info");
        bool opened = await _transport.TryOpenAsync();
        if (opened)
        {
            IsConnected = true;
            StatusText = $"已连接 · {_transport.DeviceName ?? "DC08"}";
            AddLog("连接成功。网页版连接后不回读参数，控件保持默认值；实际设备状态以设备为准。", "success");
            // Startup sync probe: the protocol has no volume read command and the device
            // stays silent until a write or knob turn. Re-writing the current UI filter
            // (fast roll-off by default) elicits a reply frame carrying the true hardware
            // volume bytes, which OnInputReport then syncs into the UI (hardware wins).
            try
            {
                AddLog("发送已保存滤波档位的探测写入以同步硬件音量（音量不变）。", "info");
                await _protocol.SetFilterAsync(FilterIndex);
            }
            catch (Exception ex)
            {
                AddLog($"启动同步探测失败：{ex.Message}（界面音量仍为未知，转动设备旋钮后会自动同步）", "warning");
            }
            // Silently apply saved non-volume settings. Volume itself is never forced;
            // balance is written with the synced hardware volume so it cannot move volume.
            try
            {
                await _protocol.SetOutputModeAsync(OutputMode);
                await _protocol.SetGainAsync(Gain);
                if (VolumeIsKnown)
                {
                    await _protocol.SetBalanceAsync(Volume, Balance);
                    AddLog($"已静默下发保存设置：输出 {Models.Dc08Filters.OutputLabelsZh[OutputMode]} / 增益 {Models.Dc08Filters.GainLabelsZh[Gain]} / 平衡 {FormatBalance(Balance)}。", "info");
                }
                else AddLog("音量尚未同步，跳过平衡下发（转动旋钮或操作后自动同步）。", "warning");
            }
            catch (Exception ex) { AddLog($"下发保存设置失败：{ex.Message}", "warning"); }
        }
        else
        {
            IsConnected = false;
            StatusText = "未连接 · 预览模式";
        }
    }

    public void Disconnect()
    {
        _transport.Close();
        IsConnected = false;
        StatusText = "未连接 · 预览模式";
        AddLog("已断开连接。", "warning");
    }

    public async Task SetVolumeAsync(int value)
    {
        int target = Math.Clamp(value, 0, 100);
        int previous = Volume;
        int requestId = ++_volumeRequestId;
        Volume = target;
        if (!IsConnected) { HardwareVolume = target; return; }

        // Ear safety: if the true hardware volume is not known yet, assume it could be
        // very low, so the confirming/ramping baseline is 0 rather than the UI default 50.
        int knownPrevious = _volumeKnownFromHardware ? previous : 0;

        if (target >= 50 && knownPrevious < 50 && ConfirmHighVolumeAsync != null)
        {
            bool confirmed = await ConfirmHighVolumeAsync(target);
            if (!confirmed || requestId != _volumeRequestId)
            {
                if (requestId == _volumeRequestId) Volume = previous;
                AddLog($"已取消升至 {target}%（50% 警告未确认），音量保持 {previous}% 以内未写入。", "warning");
                return;
            }
            AddLog($"已确认将音量提高到 {target}%，开始渐进写入。", "warning");
        }

        if (_volumeKnownFromHardware && target == knownPrevious) return; // deadband: already there, write nothing

        int syncVersion = _hardwareSyncVersion;
        _activeVolumeWrites++;
        try
        {
            // Segmented damping (user-approved): step 1 at a time upward, +1/70ms at or below 50,
            // then +1/140ms above 50 (double damping in the danger zone). Downward stays smooth/fast (-5/70ms).
            // A newer request or a hardware (knob) sync supersedes/aborts the in-flight slew.
            int direction = Math.Sign(target - knownPrevious);
            int current = knownPrevious;
            while (current != target)
            {
                if (requestId != _volumeRequestId || syncVersion != _hardwareSyncVersion) break;
                current = direction > 0 ? Math.Min(target, current + 1) : Math.Max(target, current - 5);
                await _protocol.SetVolumeAsync(current, Balance);
                HardwareVolume = current;
                if (current != target && requestId == _volumeRequestId)
                    await Task.Delay(direction > 0 ? (current >= 50 ? 140 : 70) : 70);
            }
            if (requestId == _volumeRequestId) SetVolumeKnown();
        }
        finally { _activeVolumeWrites--; }
    }

    private void OnInputReport(byte[] data)
    {
        // data excludes the report-id byte. Layout (32 bytes):
        // [4]=0xFE marks a spontaneous device report (knob/wheel), [6]=cmd for replies,
        // [8]/[9] are the current hardware left/right volume bytes.
        if (data.Length < 10) return;
        bool spontaneous = data[4] == 0xFE;
        if (!spontaneous && _activeVolumeWrites > 0) return; // replies to our own ramp: do not fight it
        if (!spontaneous)
        {
            int hl = data[8], hr = data[9];
            // Reply frames sometimes carry 0xFF/0xFF (or 0x00/0x00) instead of the real volume
            // (observed after a restart: every reply read FF while hardware was at 3%, and a
            // filter click then falsely synced the UI to 0%). Treat those as no-data sentinels:
            // never sync a non-FF volume from them. A genuine 0% from the knob arrives as an
            // FE-spontaneous frame and still syncs below.
            if ((hl == 0xFF && hr == 0xFF) || (hl == 0 && hr == 0)) return;
            if (Array.IndexOf(Dc08Protocol.VolumeTable, Math.Max(hl, hr)) < 0) return;
        }
        SyncVolumeFromHardware(data[8], data[9], spontaneous);
    }

    private void SyncVolumeFromHardware(int hwLeft, int hwRight, bool spontaneous)
    {
        int baseHw = Math.Max(hwLeft, hwRight);
        int uiVolume = Array.IndexOf(Dc08Protocol.VolumeTable, baseHw);
        if (uiVolume < 0)
        {
            int best = 0;
            int bestDiff = int.MaxValue;
            for (int i = 0; i < Dc08Protocol.VolumeTable.Length; i++)
            {
                int d = Math.Abs(Dc08Protocol.VolumeTable[i] - baseHw);
                if (d < bestDiff) { bestDiff = d; best = i; }
            }
            uiVolume = best;
        }
        int balance = Math.Clamp(10 + Math.Clamp(hwLeft - hwRight, -10, 10), 0, 20);
        SetVolumeKnown();
        HardwareVolume = uiVolume;
        if (uiVolume == Volume && balance == Balance) return;
        Volume = uiVolume;
        Balance = balance;
        _hardwareSyncVersion++;
        AddLog($"硬件音量同步: {uiVolume}% / 平衡 {FormatBalance(balance)} (L=0x{hwLeft:X2} R=0x{hwRight:X2}{(spontaneous ? "，设备主动上报" : "，回复帧")})", "info");
    }

    public async Task SetBalanceAsync(int value)
    {
        Balance = Math.Clamp(value, 0, 20);
        SaveSettings();
        if (IsConnected) await _protocol.SetBalanceAsync(Volume, Balance);
        else AddLog($"预览模式：平衡 {FormatBalance(Balance)}（未连接设备，不下发 HID）", "info");
    }

    public async Task SetGainAsync(int index)
    {
        Gain = Math.Clamp(index, 0, 2);
        SaveSettings();
        if (IsConnected) await _protocol.SetGainAsync(Gain);
        else AddLog($"预览模式：增益切换为{Models.Dc08Filters.GainLabelsZh[Gain]}（未连接设备，不下发 HID）", "info");
    }

    public async Task SetFilterAsync(int index)
    {
        FilterIndex = Math.Clamp(index, 0, Models.Dc08Filters.All.Count - 1);
        SaveSettings();
        if (IsConnected) await _protocol.SetFilterAsync(FilterIndex);
        else AddLog($"预览模式：滤波器切换为{Models.Dc08Filters.All[FilterIndex].LabelZh}（未连接设备，不下发 HID）", "info");
    }

    public async Task SetOutputModeAsync(int index)
    {
        OutputMode = Math.Clamp(index, 0, 1);
        SaveSettings();
        if (IsConnected) await _protocol.SetOutputModeAsync(OutputMode);
        else AddLog($"预览模式：输出模式切换为{Models.Dc08Filters.OutputLabelsZh[OutputMode]}（未连接设备，不下发 HID）", "info");
    }

    public static string FormatBalance(int value)
    {
        if (value == 10) return "0-0";
        return value < 10 ? $"L{10 - value}" : $"R{value - 10}";
    }

    private void SaveSettings()
    {
        try { AppSettingsStore.Save(new AppSettings(FilterIndex, Gain, OutputMode, Balance)); } catch { }
    }

    private void SetField(ref int field, int value, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        if (field == value) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    private void SetField(ref bool field, bool value, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        if (field == value) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    private void SetField(ref string field, string value, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        if (field == value) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
