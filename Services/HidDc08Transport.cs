using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using Windows.Devices.Enumeration;

namespace IbassoDc08.Services;

public interface IHidTransport
{
    bool IsConnected { get; }
    string? DeviceName { get; }
    Task<bool> TryOpenAsync();
    void Close();
    Task SendOutputReportWithResponseAsync(byte cmd, byte[] payload, int timeoutMs = 500);
    event Action<byte[]>? InputReportReceived;
}

/// <summary>
/// DC08 transport for this unpackaged WinUI 3 app.
///
/// Why not pure WinRT HidDevice?
///  1) HidDevice.GetDeviceSelector(vid, pid) does NOT exist: the 2-arg overload is
///     (usagePage, usageId). The 4-arg overload is (usagePage, usageId, vendorId, productId),
///     and 0 usage values are emitted literally into the AQS string, matching nothing.
///     So we enumerate with a hand-written AQS selector carrying only VID/PID.
///  2) Even when enumeration finds the device, HidDevice.FromIdAsync returns null in an
///     unpackaged app (no humanInterfaceDevice capability). Enumeration itself works.
/// So: enumerate with WinRT DeviceInformation, then open the device-interface path with
/// classic Win32 HID (CreateFile + hid.dll), which needs no package capability.
///
/// Observed on the real DC08 (Macaron): UsagePage=0x000C Usage=0x0001,
/// InputReportByteLength=33, OutputReportByteLength=17.
/// WebHID sendReport(0, 16 payload bytes) therefore maps to a 17-byte WriteFile buffer:
/// [reportId=0x00][16 payload bytes]. Input buffers are stripped of the report-id byte.
/// </summary>
public sealed class HidDc08Transport : IHidTransport, IDisposable
{
    private const string Selector =
        "System.Devices.InterfaceClassGuid:=\"{4D1E55B2-F16F-11CF-88CB-001111000030}\" AND " +
        "System.Devices.InterfaceEnabled:=System.StructuredQueryType.Boolean#True AND " +
        "System.DeviceInterface.Hid.VendorId:=9770 AND System.DeviceInterface.Hid.ProductId:=6667";

    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint OpenExisting = 3;
    private const uint FileFlagOverlapped = 0x40000000;

    private readonly Action<string, string> _log;
    private readonly Dictionary<byte, TaskCompletionSource<byte[]>> _pending = new();
    private readonly object _pendingLock = new();

    private FileStream? _readStream;
    private FileStream? _writeStream;
    private Task? _readTask;
    private CancellationTokenSource? _readCts;
    private int _inputReportLength = 33;
    private int _outputReportLength = 17;

    public event Action<byte[]>? InputReportReceived;

    public HidDc08Transport(Action<string, string> log)
    {
        _log = log;
    }

    public bool IsConnected => _writeStream != null;
    public string? DeviceName => _writeStream != null ? "DC08" : null;

    public async Task<bool> TryOpenAsync()
    {
        Close();
        _log("HID selector: " + Selector, "info");
        var infos = await DeviceInformation.FindAllAsync(Selector);
        _log($"HID enumerate found {infos.Count} device(s) for VID 0x262A / PID 0x1A0B.", "info");
        if (infos.Count == 0)
        {
            _log("未找到 DC08 的 HID 接口（系统枚举无结果）。请确认设备已用数据线连接并开机。", "warning");
            return false;
        }

        string path = infos[0].Id;
        _log($"HID interface: {infos[0].Name} | {path}", "info");

        var readHandle = CreateFile(path, GenericRead, FileShareRead | FileShareWrite, IntPtr.Zero, OpenExisting, FileFlagOverlapped, IntPtr.Zero);
        if (readHandle.IsInvalid)
        {
            _log($"打开 HID 读取句柄失败 (CreateFile err={Marshal.GetLastWin32Error()})。", "error");
            return false;
        }
        var writeHandle = CreateFile(path, GenericWrite, FileShareRead | FileShareWrite, IntPtr.Zero, OpenExisting, FileFlagOverlapped, IntPtr.Zero);
        if (writeHandle.IsInvalid)
        {
            _log($"打开 HID 写入句柄失败 (CreateFile err={Marshal.GetLastWin32Error()})。", "error");
            readHandle.Dispose();
            return false;
        }

        if (!VerifyAttributes(writeHandle))
        {
            _log("HID 设备属性校验失败（VID/PID 不匹配），已放弃。", "error");
            readHandle.Dispose();
            writeHandle.Dispose();
            return false;
        }

        ReadCaps(writeHandle);

        _readStream = new FileStream(readHandle, FileAccess.Read, 4096, true);
        _writeStream = new FileStream(writeHandle, FileAccess.Write, 4096, true);
        _readCts = new CancellationTokenSource();
        _readTask = Task.Run(() => ReadLoopAsync(_readCts.Token));

        _log($"已打开 DC08 HID 设备（InputReportByteLength={_inputReportLength}, OutputReportByteLength={_outputReportLength}）。", "success");
        return true;
    }

    private bool VerifyAttributes(SafeFileHandle handle)
    {
        var attrs = new HIDD_ATTRIBUTES { Size = (uint)Marshal.SizeOf<HIDD_ATTRIBUTES>() };
        if (!HidD_GetAttributes(handle, ref attrs))
        {
            _log($"HidD_GetAttributes 失败 err={Marshal.GetLastWin32Error()}", "error");
            return false;
        }
        _log($"HidD_GetAttributes: VID=0x{attrs.VendorID:X4} PID=0x{attrs.ProductID:X4} Version=0x{attrs.VersionNumber:X4}", "info");
        return attrs.VendorID == Dc08Protocol.VendorId && attrs.ProductID == Dc08Protocol.ProductId;
    }

    private void ReadCaps(SafeFileHandle handle)
    {
        if (!HidD_GetPreparsedData(handle, out IntPtr preparsed) || preparsed == IntPtr.Zero) return;
        try
        {
            IntPtr caps = Marshal.AllocHGlobal(512);
            try
            {
                for (int i = 0; i < 512; i++) Marshal.WriteByte(caps, i, 0);
                if (HidP_GetCaps(preparsed, caps))
                {
                    ushort usage = (ushort)Marshal.ReadInt16(caps, 0);
                    ushort usagePage = (ushort)Marshal.ReadInt16(caps, 2);
                    _inputReportLength = (ushort)Marshal.ReadInt16(caps, 4);
                    _outputReportLength = (ushort)Marshal.ReadInt16(caps, 6);
                    _log($"HID caps: UsagePage=0x{usagePage:X4} Usage=0x{usage:X4} In={_inputReportLength} Out={_outputReportLength} Feature={(ushort)Marshal.ReadInt16(caps, 8)}", "info");
                }
            }
            finally { Marshal.FreeHGlobal(caps); }
        }
        finally { HidD_FreePreparsedData(preparsed); }
    }

    public async Task SendOutputReportWithResponseAsync(byte cmd, byte[] payload, int timeoutMs = 500)
    {
        var stream = _writeStream;
        if (stream == null) return;

        var tcs = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_pendingLock) { _pending[cmd] = tcs; }

        int outLen = _outputReportLength > 0 ? _outputReportLength : payload.Length + 1;
        byte[] buf = new byte[outLen];
        if (outLen > payload.Length)
        {
            buf[0] = 0;
            Array.Copy(payload, 0, buf, 1, Math.Min(payload.Length, outLen - 1));
        }
        else
        {
            Array.Copy(payload, 0, buf, 0, Math.Min(payload.Length, outLen));
        }

        _log($"→ OutputReport cmd=0x{cmd:X2} ({outLen} bytes): " + string.Join(" ", buf.Select(b => $"0x{b:X2}")), "info");
        try
        {
            await stream.WriteAsync(buf, 0, buf.Length);
            await stream.FlushAsync();
        }
        catch (Exception ex)
        {
            lock (_pendingLock) { _pending.Remove(cmd); }
            _log($"HID 写入失败 (cmd=0x{cmd:X2}): {ex.Message}", "error");
            return;
        }

        var completed = await Task.WhenAny(tcs.Task, Task.Delay(timeoutMs));
        if (completed != tcs.Task)
        {
            lock (_pendingLock) { _pending.Remove(cmd); }
            _log($"等待响应超时 (cmd=0x{cmd:X2}, {timeoutMs} ms)，继续下一条。", "warning");
        }
    }

    private async Task ReadLoopAsync(CancellationToken token)
    {
        var stream = _readStream;
        if (stream == null) return;
        byte[] buffer = new byte[_inputReportLength > 0 ? _inputReportLength : 33];
        try
        {
            while (!token.IsCancellationRequested)
            {
                int n = await stream.ReadAsync(buffer, 0, buffer.Length, token);
                if (n == 0)
                {
                    _log("HID 读取返回 0 字节，设备可能已断开，停止读循环。", "warning");
                    break;
                }
                byte[] raw = buffer.Take(n).ToArray();
                _log("← InputReport raw: " + string.Join(" ", raw.Take(18).Select(b => $"0x{b:X2}")), "info");

                // data excludes the report-id byte (33-byte raw = 1 id byte + 32 data bytes).
                byte[] data = raw.Length > 1 ? raw.Skip(1).ToArray() : raw;
                if (data.Length == 0) continue;
                InputReportReceived?.Invoke(data);
                // Web logic: reportId==0 && length==32 -> key=data[6]; otherwise data[0] (with fallback to data[0]).
                byte key = data.Length == 32 ? data[6] : data[0];
                TaskCompletionSource<byte[]>? tcs = null;
                lock (_pendingLock)
                {
                    if (_pending.TryGetValue(key, out var found)) { tcs = found; _pending.Remove(key); }
                    else if (_pending.TryGetValue(data[0], out var fallback)) { tcs = fallback; _pending.Remove(data[0]); }
                }
                if (tcs != null)
                {
                    _log($"← 回复匹配 cmd=0x{key:X2}", "success");
                    tcs.TrySetResult(data);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested) _log($"HID 读循环退出: {ex.GetType().Name} {ex.Message}", "warning");
        }
    }

    public void Close()
    {
        _readCts?.Cancel();
        try { _writeStream?.Dispose(); } catch { }
        try { _readStream?.Dispose(); } catch { }
        _writeStream = null;
        _readStream = null;
        try { _readTask?.Wait(1500); } catch { }
        _readTask = null;
        _readCts?.Dispose();
        _readCts = null;
        lock (_pendingLock) { _pending.Clear(); }
    }

    public void Dispose() => Close();

    [StructLayout(LayoutKind.Sequential)]
    private struct HIDD_ATTRIBUTES
    {
        public uint Size;
        public ushort VendorID;
        public ushort ProductID;
        public ushort VersionNumber;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_GetAttributes(SafeFileHandle hidDeviceObject, ref HIDD_ATTRIBUTES attributes);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_GetPreparsedData(SafeFileHandle hidDeviceObject, out IntPtr preparsedData);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidP_GetCaps(IntPtr preparsedData, IntPtr caps);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_FreePreparsedData(IntPtr preparsedData);
}
