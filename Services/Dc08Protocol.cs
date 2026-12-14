using System;
using System.Threading;
using System.Threading.Tasks;
using IbassoDc08.Models;

namespace IbassoDc08.Services;

/// <summary>
/// DC08 (Macaron) register protocol, ported from the web console
/// (class Rt, the base of the DC08 controller Us, in index-*.js).
///
/// Two 16-byte output-report framings exist:
///   buildReg : [cmd, 17, 136, b3, 0, 0, 5, b7, b8, b9, b10, value, 0, 0, 0, 0]
///   buildReg2: [cmd, 17, 160, b3, b4, b5, 1, value, 0, 0, 0, 0, 0, 0, 0, 0]
/// Every write waits up to 500 ms for a response whose first byte is the cmd.
/// </summary>
public sealed class Dc08Protocol
{
    public const ushort VendorId = 9770;   // 0x262A
    public const ushort ProductId = 6667;  // 0x1A0B

    // Rt.VOLUME_TABLE: hardware value for UI volume 0..100 (index = UI volume).
    public static readonly int[] VolumeTable =
    {
        255, 155, 150, 145, 140, 135, 130, 125, 120, 115,
        110, 109, 108, 107, 106, 105, 104, 103, 102, 101,
        100, 99, 98, 97, 96, 95, 94, 93, 92, 91,
        90, 88, 86, 84, 82, 80, 78, 76, 74, 72,
        70, 68, 66, 64, 62, 60, 58, 56, 54, 52,
        50, 49, 48, 47, 46, 45, 44, 43, 42, 41,
        40, 39, 38, 37, 36, 35, 34, 33, 32, 31,
        30, 29, 28, 27, 26, 25, 24, 23, 22, 21,
        20, 19, 18, 17, 16, 15, 14, 13, 12, 11,
        10, 9, 8, 7, 6, 5, 4, 3, 2, 1, 0,
    };

    public static readonly int[] GainValues = { 0, 32, 49 };       // Rt.GAIN_VALUES
    public static readonly int[] OutputValues = { 28, 30 };        // Rt.OUTPUT_VALUES
    // Filter register values live on Dc08Filters.All[i].RegisterValue (Rt.FILTER_VALUES = 66,130,2,194,34).

    private readonly IHidTransport _transport;
    private readonly Action<string, string> _log;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public Dc08Protocol(IHidTransport transport, Action<string, string> log)
    {
        _transport = transport;
        _log = log;
    }

    public static byte[] BuildReg(byte cmd, byte b3, byte b7, byte b8, byte b9, byte b10, int value)
    {
        var d = new byte[16];
        d[0] = cmd;
        d[1] = 17;
        d[2] = 136;
        d[3] = b3;
        d[6] = 5;
        d[7] = b7;
        d[8] = b8;
        d[9] = b9;
        d[10] = b10;
        d[11] = (byte)(value & 0xFF);
        return d;
    }

    public static byte[] BuildReg2(byte cmd, byte b3, byte b4, byte b5, int value)
    {
        var d = new byte[16];
        d[0] = cmd;
        d[1] = 17;
        d[2] = 160;
        d[3] = b3;
        d[4] = b4;
        d[5] = b5;
        d[6] = 1;
        d[7] = (byte)(value & 0xFF);
        return d;
    }

    /// <summary>Web: offset = balance - 10; balance &gt; 10 attenuates right, &lt; 10 attenuates left.</summary>
    public static (int LeftHw, int RightHw) ComputeChannelHw(int volume, int balance)
    {
        int vol = Math.Clamp(volume, 0, 100);
        int hw = VolumeTable[vol];
        int offset = balance - 10;
        int left = hw, right = hw;
        if (offset > 0) right = Math.Max(0, hw - offset);
        else if (offset < 0) left = Math.Max(0, hw + offset);
        return (left, right);
    }

    private async Task WriteRegAsync(byte cmd, byte b3, byte b7, byte b8, byte b9, byte b10, int value)
    {
        await _transport.SendOutputReportWithResponseAsync(cmd, BuildReg(cmd, b3, b7, b8, b9, b10, value));
    }

    private async Task WriteReg2Async(byte cmd, byte b3, byte b4, byte b5, int value)
    {
        await _transport.SendOutputReportWithResponseAsync(cmd, BuildReg2(cmd, b3, b4, b5, value));
    }

    private async Task WriteChannelVolumesAsync(int leftHw, int rightHw)
    {
        await WriteRegAsync(1, 96, 9, 0, 1, 0, leftHw);
        await WriteRegAsync(2, 96, 9, 0, 2, 0, leftHw);
        await WriteRegAsync(9, 96, 7, 0, 0, 0, leftHw);
        await WriteRegAsync(10, 96, 7, 0, 1, 0, leftHw);
        await WriteReg2Async(19, 162, 0, 16, leftHw);
        await WriteRegAsync(3, 98, 9, 0, 1, 0, rightHw);
        await WriteRegAsync(4, 98, 9, 0, 2, 0, rightHw);
        await WriteRegAsync(11, 98, 7, 0, 0, 0, rightHw);
        await WriteRegAsync(12, 98, 7, 0, 1, 0, rightHw);
        await WriteReg2Async(20, 162, 0, 17, rightHw);
    }

    public async Task SetVolumeAsync(int volume, int balance)
    {
        await _gate.WaitAsync();
        try
        {
            var (leftHw, rightHw) = ComputeChannelHw(volume, balance);
            await WriteChannelVolumesAsync(leftHw, rightHw);
        }
        finally { _gate.Release(); }
    }

    public async Task SetBalanceAsync(int volume, int balance)
    {
        await _gate.WaitAsync();
        try
        {
            var (leftHw, rightHw) = ComputeChannelHw(volume, balance);
            await WriteChannelVolumesAsync(leftHw, rightHw);
        }
        finally { _gate.Release(); }
    }

    public async Task SetGainAsync(int gainIndex)
    {
        int value = GainValues[Math.Clamp(gainIndex, 0, GainValues.Length - 1)];
        await _gate.WaitAsync();
        try
        {
            await WriteRegAsync(21, 96, 8, 0, 0, 0, value);
            await WriteRegAsync(22, 98, 8, 0, 0, 0, value);
        }
        finally { _gate.Release(); }
    }

    public async Task SetFilterAsync(int filterIndex)
    {
        int idx = Math.Clamp(filterIndex, 0, Dc08Filters.All.Count - 1);
        int value = Dc08Filters.All[idx].RegisterValue;
        await _gate.WaitAsync();
        try
        {
            await WriteRegAsync(17, 96, 9, 0, 0, 0, value);
            await WriteRegAsync(18, 98, 9, 0, 0, 0, value);
        }
        finally { _gate.Release(); }
    }

    public async Task SetOutputModeAsync(int outputIndex)
    {
        int value = OutputValues[Math.Clamp(outputIndex, 0, OutputValues.Length - 1)];
        await _gate.WaitAsync();
        try
        {
            await WriteRegAsync(23, 96, 11, 0, 0, 0, value);
            await WriteRegAsync(24, 98, 11, 0, 0, 0, value);
        }
        finally { _gate.Release(); }
    }
}
