// ShackLinkTvTuner - Copyright (C) 2026 Sorin Marghitoiu - GPL-2.0-or-later (LICENSE)
//
// The Silicon Labs Si2157 silicon tuner, as the Linux kernel's si2157 driver drives it (v6.12,
// drivers/media/tuners/si2157.c). Copyright of that driver: Antti Palosaari <crope@iki.fi> and its other contributors;
// GPL-2.0-or-later. Every command and sequence below is that driver's; line numbers cite it. The chip's command names
// (POWER_UP, PART_INFO, TUNER_TUNE_FREQ, TUNER_STATUS) are Silicon Labs' and appear in no source here; the bytes are
// the driver's.
using System.Diagnostics;

namespace ShackLinkTvTuner.Chips;

/// <summary>The Si2157 at 0x60 on the bridge's master 1, port 3: no repeater, the same bus as the demodulator.</summary>
internal sealed class Si2157
{
    internal const byte Address = 0x60;
    private readonly Cx231xx _bridge;
    private int _ifHz;

    internal Si2157(Cx231xx bridge)
    {
        _bridge = bridge;
    }

    /// <summary>"Si2157-A30 ROM 0x50" once <see cref="Init"/> has read it.</summary>
    internal string Part { get; private set; } = "";

    /// <summary>Its firmware version, "3.0.5" or the like.</summary>
    internal string Firmware { get; private set; } = "";

    /// <summary>si2157_cmd_execute (17-77): the command written, then the reply read until its CTS bit (0x80) is set,
    /// within 80 ms; the error bit (0x40) is a failure.</summary>
    private byte[] Execute(ReadOnlySpan<byte> command, int replyLength)
    {
        _bridge.SelectPort(3);
        if (command.Length > 0)
        {
            _bridge.I2cWrite(1, Address, command);
        }
        var reply = new byte[Math.Max(replyLength, 1)];
        if (replyLength == 0)
        {
            return reply;
        }
        var clock = Stopwatch.StartNew();
        do
        {
            _bridge.I2cRead(1, Address, 0, 0, reply);
            if ((reply[0] & 0x80) != 0)
            {
                if ((reply[0] & 0x40) != 0)
                {
                    throw new InvalidOperationException($"the tuner refused command {(command.Length > 0 ? command[0] : 0):X2} (status {reply[0]:X2})");
                }
                return reply;
            }
        }
        while (clock.ElapsedMilliseconds < 80);
        throw new TimeoutException($"the tuner did not answer command {(command.Length > 0 ? command[0] : 0):X2} within 80 ms (status {reply[0]:X2})");
    }

    /// <summary>The probe's presence check (904-909): a status read with no command.</summary>
    internal bool Present()
    {
        try
        {
            Execute(ReadOnlySpan<byte>.Empty, 1);
            return true;
        }
        catch (InvalidOperationException)
        {
            return true; // the error bit is an answer
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// si2157_init (216-325): if the crystal trim property reads back under 16 the tuner is still running and is left;
    /// otherwise power up, PART_INFO, the ROM's own firmware (no file is loaded: the Si2157 needs none, 79-90), the reboot,
    /// the version, and the status flags.
    /// </summary>
    internal void Init(Action<string> say)
    {
        try
        {
            byte[] trim = Execute(stackalloc byte[] { 0x15, 0x00, 0x02, 0x04 }, 4);
            int xtalTrim = trim[2] | trim[3] << 8;
            if (xtalTrim < 16)
            {
                say($"tuner warm (crystal trim {xtalTrim})");
                ReadPart();
                return;
            }
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or I2cException)
        {
            // cold: power it up
        }
        _ifHz = 0;
        Execute(stackalloc byte[] { 0xC0, 0x00, 0x0C, 0x00, 0x00, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x02, 0x00, 0x00, 0x01 }, 1);
        ReadPart();
        Execute(stackalloc byte[] { 0x01, 0x01 }, 1);
        byte[] v = Execute(stackalloc byte[] { 0x11 }, 10);
        Firmware = $"{(char)v[6]}.{(char)v[7]}.{v[8]}";
        Execute(stackalloc byte[] { 0x14, 0x00, 0x01, 0x05, 0x01, 0x00 }, 1);
        Execute(stackalloc byte[] { 0x14, 0x00, 0x01, 0x06, 0x01, 0x00 }, 1);
        Execute(stackalloc byte[] { 0x14, 0x00, 0x01, 0x07, 0x01, 0x00 }, 1);
        say($"tuner {Part}, firmware {Firmware} (its ROM)");
    }

    /// <summary>PART_INFO (140-214): "Si21&lt;r2&gt;-&lt;r1&gt;&lt;r3&gt;&lt;r4&gt; ROM 0x&lt;r12&gt;".</summary>
    private void ReadPart()
    {
        byte[] r = Execute(stackalloc byte[] { 0x02 }, 13);
        Part = $"Si21{r[2]}-{(char)r[1]}{(char)r[3]}{(char)r[4]} ROM 0x{r[12]:X2}";
        if (r[2] == 48 && r[12] is 0x32 or 0x33)
        {
            throw new NotSupportedException(Part + " needs a firmware file, which this program does not carry");
        }
    }

    /// <summary>
    /// set_params for a digital channel (442-567): the delivery system and a 6 MHz bandwidth with inversion (property
    /// 0x0703), IF port 1 (0x0702), the IF (0x0706: 3.25 MHz for ATSC, 4 MHz for QAM-B), then TUNER_TUNE_FREQ in hertz,
    /// and tune_wait (355-440): status read until tuned (0x81) for up to 40 ms.
    /// </summary>
    internal void Tune(long centreHz, bool atsc)
    {
        byte system = atsc ? (byte)0x00 : (byte)0x10;
        const byte bw6 = 6;
        Execute(stackalloc byte[] { 0x14, 0x00, 0x03, 0x07, (byte)(system | bw6), 0x01 }, 4);
        Execute(stackalloc byte[] { 0x14, 0x00, 0x02, 0x07, 0x01, 0x00 }, 4);
        int ifHz = atsc ? 3_250_000 : 4_000_000;
        if (ifHz != _ifHz)
        {
            int khz = ifHz / 1000;
            Execute(stackalloc byte[] { 0x14, 0x00, 0x06, 0x07, (byte)khz, (byte)(khz >> 8) }, 4);
            _ifHz = ifHz;
        }
        uint f = (uint)centreHz;
        Execute(stackalloc byte[] { 0x41, 0x00, 0x00, 0x00, (byte)f, (byte)(f >> 8), (byte)(f >> 16), (byte)(f >> 24) }, 1);
        var clock = Stopwatch.StartNew();
        Span<byte> s = stackalloc byte[1];
        do
        {
            _bridge.I2cRead(1, Address, 0, 0, s);
            if ((s[0] & 0x81) == 0x81)
            {
                break;
            }
            Thread.Sleep(5);
        }
        while (clock.ElapsedMilliseconds < 40);
    }

    /// <summary>TUNER_STATUS (796-830): the RF level in dB, as the chip states it (Linux files it as dB; the DVB API's
    /// strength convention makes it dBm).</summary>
    internal int Rssi()
    {
        byte[] r = Execute(stackalloc byte[] { 0x42, 0x00 }, 12);
        return (sbyte)r[3];
    }

    /// <summary>STANDBY (327-353).</summary>
    internal void Sleep() => Execute(stackalloc byte[] { 0x16, 0x00 }, 1);
}
