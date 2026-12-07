// ShackLinkTvTuner - Copyright (C) 2026 Sorin Marghitoiu - GPL-2.0-or-later (LICENSE)
//
// The Conexant CX23102 USB bridge, as the Linux kernel's cx231xx driver drives it (v6.12: cx231xx-core.c,
// cx231xx-avcore.c, cx231xx-i2c.c, cx231xx-cards.c, cx231xx-dvb.c). Copyright of that driver: Srinivasa Deevi
// <srinivasa.deevi@conexant.com> and Conexant Systems, Inc., Mauro Carvalho Chehab, and its other contributors;
// GPL-2.0-or-later. Every request and sequence below is that driver's, ported to user mode over WinUSB; line numbers
// cite those files.
using System.Buffers.Binary;
using ShackLinkTvTuner.Usb;

namespace ShackLinkTvTuner.Chips;

/// <summary>An I2C transfer the bridge refused: the chip did not answer, or the bridge stalled the request.</summary>
internal sealed class I2cException : Exception
{
    internal I2cException(string what, Exception inner) : base(what + ": " + inner.Message, inner)
    {
    }
}

/// <summary>
/// The CX23102: its registers over vendor requests 0x0C/0x0D, its GPIO over 0x08, and its three I2C masters over
/// requests 0-2 (write) and 4-6 (read), each I2C transfer one control transfer. Master 0 reaches the bridge's own blocks
/// (the AFE, the video block, the I2S block); master 1 reaches the board's chips through a mux whose port is bit 0 of
/// PWR_CTL_EN (1 = port 3, the HVR-955Q's demodulator and tuner).
/// </summary>
internal sealed class Cx231xx
{
    // vendor requests (cx231xx.h)
    private const byte VrtSetRegister = 0x0C, VrtGetRegister = 0x0D, VrtSetGpio = 0x08;

    // bridge registers (cx231xx-conf-reg.h:13-31)
    internal const ushort BoardCfgStat = 0x00, TsModeReg = 0x04, Ts1CfgReg = 0x08, Ts1LengthReg = 0x0C, EpModeSet = 0x18,
        GbulkBitEn = 0x68, PwrCtlEn = 0x74;

    // PWR_CTL_EN bits (cx231xx-conf-reg.h:42-49)
    internal const uint I2cDemodEn = 0x01, PwrDemodEn = 0x02, PwrTunerEn = 0x04, PwrAvEn = 0x08, AvModeAnalogTv = 0x20,
        PwrIsoEn = 0x40, PwrResetOutEn = 0x100;

    // the bridge's own blocks on master 0 (cx231xx.h:38-40), as 7-bit addresses
    private const byte AfeAddress = 0x60 >> 1, I2sAddress = 0x98 >> 1, VidAddress = 0x88 >> 1;

    private const int I2cPeriod100k = 2;
    private const int MaxControl = 80; // URB_MAX_CTRL_SIZE

    private readonly WinUsbDevice _usb;
    private readonly object _bus = new();
    private uint _gpioDir, _gpioVal;
    private int _muxPort = -1;

    internal Cx231xx(WinUsbDevice usb)
    {
        _usb = usb;
    }

    /// <summary>A line for each request, when set: the bring-up's trace.</summary>
    internal Action<string>? Trace;

    // ---- registers (core.c:278-315, 396-448)

    internal uint ReadReg(ushort reg)
    {
        Span<byte> b = stackalloc byte[4];
        _usb.ControlIn(WinUsbDevice.TypeVendor, VrtGetRegister, 0x000F, reg, b);
        uint v = BinaryPrimitives.ReadUInt32LittleEndian(b);
        Trace?.Invoke($"R reg {reg:X2} = {v:X8}");
        return v;
    }

    internal void WriteReg(ushort reg, uint value)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, value);
        _usb.ControlOut(WinUsbDevice.TypeVendor, VrtSetRegister, 0x000F, reg, b);
        Trace?.Invoke($"W reg {reg:X2} = {value:X8}");
    }

    /// <summary>Read, OR in <paramref name="set"/>, clear <paramref name="clear"/>, write (cx231xx_mode_register).</summary>
    internal uint ModifyReg(ushort reg, uint set, uint clear = 0)
    {
        uint v = (ReadReg(reg) & ~clear) | set;
        WriteReg(reg, v);
        return v;
    }

    // ---- GPIO (core.c:1471-1521; avcore.c:2681-2748)

    private void WriteGpio()
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, _gpioVal);
        _usb.ControlOut(WinUsbDevice.TypeVendor, VrtSetGpio, (ushort)(_gpioDir >> 16), (ushort)_gpioDir, b);
        Trace?.Invoke($"W gpio dir {_gpioDir:X8} val {_gpioVal:X8}");
    }

    internal void GpioOutput(int bit)
    {
        _gpioDir |= 1u << bit;
        WriteGpio();
    }

    internal void GpioSet(int bit, bool high)
    {
        _gpioVal = high ? _gpioVal | 1u << bit : _gpioVal & ~(1u << bit);
        WriteGpio();
    }

    // ---- I2C (core.c:140-212, 317-390; i2c.c)

    private static ushort Value(byte addr7, int saddrLen, bool nostop = false, bool reserve = false) =>
        (ushort)(addr7 << 9 | I2cPeriod100k << 4 | saddrLen << 2 | (nostop ? 2 : 0) | 1 | (reserve ? 0x40 : 0));

    /// <summary>One I2C write on <paramref name="master"/>: no sub-address, the bytes as they are.</summary>
    internal void I2cWrite(int master, byte addr7, ReadOnlySpan<byte> data)
    {
        if (data.Length > MaxControl)
        {
            throw new ArgumentException("an I2C write of more than 80 bytes");
        }
        lock (_bus)
        {
            try
            {
                if (master == 2 && data.Length > 4)
                {
                    throw new NotSupportedException("master 2 writes over 4 bytes");
                }
                _usb.ControlOut(WinUsbDevice.TypeVendor, (byte)master, Value(addr7, 0), 0, data);
            }
            catch (UsbException e)
            {
                throw new I2cException($"I2C write to {addr7:X2} on master {master}", e);
            }
        }
    }

    /// <summary>One I2C read on <paramref name="master"/>, after a sub-address of <paramref name="saddrLen"/> bytes (0, 1
    /// or 2) carried in wIndex; reads over 4 bytes are chopped into 4-byte requests as the bridge needs.</summary>
    internal void I2cRead(int master, byte addr7, int saddrLen, ushort saddr, Span<byte> data)
    {
        if (data.Length > MaxControl)
        {
            throw new ArgumentException("an I2C read of more than 80 bytes");
        }
        byte req = (byte)(master + 4);
        ushort index = saddrLen == 0 ? (ushort)0 : saddrLen == 1 ? (ushort)(saddr & 0xFF) : saddr;
        lock (_bus)
        {
            try
            {
                if (data.Length <= 4)
                {
                    _usb.ControlIn(WinUsbDevice.TypeVendor, req, Value(addr7, saddrLen), index, data);
                    return;
                }
                // core.c:338-381: the first chunk drops bit 2 of the sub-address length and holds the bus (nostop); the
                // middle ones hold it and continue (reserve); the last continues and releases
                ushort v = Value(addr7, saddrLen);
                v = (ushort)((v & 0xFFFB & 0xFFBD) | 0x02);
                _usb.ControlIn(WinUsbDevice.TypeVendor, req, v, index, data.Slice(0, 4));
                int at = 4;
                v = (ushort)((v & 0xFFBD) | 0x42);
                while (data.Length - at > 4)
                {
                    _usb.ControlIn(WinUsbDevice.TypeVendor, req, v, index, data.Slice(at, 4));
                    at += 4;
                }
                v = (ushort)((v & 0xFFBD) | 0x40);
                _usb.ControlIn(WinUsbDevice.TypeVendor, req, v, index, data.Slice(at));
            }
            catch (UsbException e)
            {
                throw new I2cException($"I2C read from {addr7:X2} on master {master}", e);
            }
        }
    }

    /// <summary>Puts master 1's mux on <paramref name="port"/> (1 or 3) if it is not there already
    /// (cx231xx_enable_i2c_port_3, avcore.c:1284-1322).</summary>
    internal void SelectPort(int port)
    {
        lock (_bus)
        {
            if (_muxPort == port)
            {
                return;
            }
            uint v = ReadReg(PwrCtlEn);
            uint want = port == 3 ? v | I2cDemodEn : v & ~I2cDemodEn;
            if (want != v)
            {
                WriteReg(PwrCtlEn, want);
            }
            _muxPort = port;
        }
    }

    /// <summary>A write of PWR_CTL_EN by anyone else must keep the mux bit: forget what we know so the next transfer
    /// checks it.</summary>
    private void ForgetPort() => _muxPort = -1;

    // ---- the bridge's own blocks on master 0

    private byte AfeRead(ushort reg)
    {
        Span<byte> b = stackalloc byte[1];
        I2cRead(0, AfeAddress, 2, reg, b);
        return b[0];
    }

    private void AfeWrite(ushort reg, byte v) => InternalWrite(AfeAddress, 2, reg, v, 1);

    private uint VidRead(ushort reg)
    {
        Span<byte> b = stackalloc byte[4];
        I2cRead(0, VidAddress, 2, reg, b);
        return BinaryPrimitives.ReadUInt32LittleEndian(b);
    }

    private void VidWrite(ushort reg, uint v) => InternalWrite(VidAddress, 2, reg, v, 4);

    private byte I2sRead(byte reg)
    {
        Span<byte> b = stackalloc byte[1];
        I2cRead(0, I2sAddress, 1, reg, b);
        return b[0];
    }

    private void I2sWrite(byte reg, byte v) => InternalWrite(I2sAddress, 1, reg, v, 1);

    /// <summary>cx231xx_write_i2c_data: a write on master 0 with the sub-address in wIndex, the value little-endian.</summary>
    private void InternalWrite(byte addr7, int saddrLen, ushort reg, uint value, int len)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, value);
        ushort index = saddrLen == 1 ? (ushort)(reg & 0xFF) : reg;
        lock (_bus)
        {
            try
            {
                _usb.ControlOut(WinUsbDevice.TypeVendor, 0, Value(addr7, saddrLen), index, b.Slice(0, len));
            }
            catch (UsbException e)
            {
                throw new I2cException($"internal write to {addr7:X2} reg {reg:X3}", e);
            }
        }
    }

    // ---- bring-up, in Linux's order

    /// <summary>
    /// What Linux does between probe and the demodulator's first transfer, on the HVR-955Q: the pre-card GPIOs
    /// (cards.c:1145-1166), the analog TV power mode (avcore.c:2247-2461), the AFE super block and channels
    /// (avcore.c:115-233), the DIF in baseband (avcore.c:1745-2132), the I2S block (avcore.c:2184-2200), the control pins
    /// (avcore.c:1251-1261), interface 2 at alternate setting 0, and the demodulator's reset (core.c:629-665). The AFE,
    /// DIF and I2S steps are the analog front end's; they are kept because Linux never streams without them.
    /// </summary>
    internal void BringUp(Action<string> say)
    {
        uint cfg = ReadReg(BoardCfgStat);
        say($"board config {cfg:X8}: {((cfg & 1) != 0 ? "high" : "full")} speed, {((cfg & 0x40) != 0 ? "bus" : "self")} powered");

        // cx231xx_pre_card_setup: GPIO 3 (the reference design's tuner reset) an output and high, GPIO 5 an output
        GpioOutput(3);
        GpioSet(3, true);
        GpioOutput(5);

        // set_power_mode(POLARIS_AVMODE_ANALOGT_TV)
        uint tmp = ReadReg(PwrCtlEn);
        say($"PWR_CTL_EN at power-on {tmp:X8}");
        tmp |= PwrDemodEn;
        WriteReg(PwrCtlEn, tmp);
        Thread.Sleep(10);
        foreach (uint bit in new[] { PwrTunerEn, PwrAvEn, PwrIsoEn, AvModeAnalogTv })
        {
            if ((tmp & bit) == 0)
            {
                tmp |= bit;
                WriteReg(PwrCtlEn, tmp);
                Thread.Sleep(10);
            }
        }
        ForgetPort();
        Thread.Sleep(10);
        // cx231xx_afe_update_power_control, the default branch (avcore.c:408-425): Linux loops without a limit
        for (int i = 0; ; i++)
        {
            AfeWrite(0x08, 0x18);
            if (AfeRead(0x08) == 0x18)
            {
                break;
            }
            if (i == 20)
            {
                throw new InvalidOperationException("the bridge's AFE would not power up");
            }
        }
        AfeWrite(0x23, 0x40);
        AfeWrite(0x43, 0x40);
        AfeWrite(0x63, 0x00);
        I2sWrite(0x0F, (byte)(I2sRead(0x0F) | 0xFE));
        ReadReg(PwrCtlEn);

        // cx231xx_afe_init_super_block(dev, 0x23C)
        AfeWrite(0x01, 0x3C);
        AfeRead(0x01);
        AfeWrite(0x00, 0x42);
        AfeWrite(0x05, 0x0F);
        bool ready = false;
        for (int i = 0; i < 10 && !ready; i++)
        {
            AfeWrite(0x08, 0x18);
            ready = AfeRead(0x08) == 0x18;
        }
        if (!ready)
        {
            throw new InvalidOperationException("the bridge's AFE super block would not start");
        }
        AfeWrite(0x02, 0x40);
        Thread.Sleep(5);
        AfeWrite(0x02, 0x00);

        // cx231xx_afe_init_channels
        foreach (ushort r in new ushort[] { 0x23, 0x43, 0x63 })
        {
            AfeWrite(r, 0x00);
        }
        AfeWrite(0x0B, 0x02);
        foreach (ushort r in new ushort[] { 0x27, 0x47, 0x67 })
        {
            AfeWrite(r, 0x17);
        }
        foreach (ushort r in new ushort[] { 0x22, 0x42, 0x62 })
        {
            AfeWrite(r, 0x10);
        }
        Thread.Sleep(5);
        foreach (ushort r in new ushort[] { 0x27, 0x47, 0x67 })
        {
            AfeWrite(r, 0x07);
        }
        foreach (ushort r in new ushort[] { 0x29, 0x49, 0x69 })
        {
            AfeWrite(r, 0xF0);
        }
        foreach (ushort r in new ushort[] { 0x2A, 0x4A, 0x6A })
        {
            AfeWrite(r, (byte)(AfeRead(r) & ~0xF8));
        }
        foreach (ushort r in new ushort[] { 0x26, 0x46, 0x66 })
        {
            AfeWrite(r, 0x03);
        }

        // cx231xx_dif_set_standard(DIF_USE_BASEBAND): DIF_MISC_CTRL 0x33C, DIF_SRC_PHASE_INC 0x340
        uint misc = VidRead(0x33C);
        VidWrite(0x340, 0x0DF7DF83);
        misc = VidRead(0x33C) | 0x80000000;
        VidWrite(0x33C, misc);
        VidWrite(0x33C, misc & ~0x00080000u);

        // cx231xx_i2s_blk_initialize: CH_PWR_CTRL1 0x0E, CH_PWR_CTRL2 0x0F
        I2sWrite(0x0E, (byte)(I2sRead(0x0E) | 0x80));
        I2sWrite(0x0F, 0x00);

        // cx231xx_init_ctrl_pin_status: PIN_CTRL 0x120 |= ~ctl_pin_status_mask (0xFFFFFFC4)
        VidWrite(0x120, VidRead(0x120) | 0x0000003B);

        // interface 2 (TS1) at alternate setting 0, as dev_init leaves it
        _usb.SetAlternate(0, 0);

        ResetDemod();
        say($"bridge up: PWR_CTL_EN {ReadReg(PwrCtlEn):X8}");
    }

    /// <summary>cx231xx_demod_reset (core.c:629-665): byte 1 of PWR_CTL_EN 0x03, 0x00, 0x03, 10 ms apart.</summary>
    internal void ResetDemod()
    {
        uint v = ReadReg(PwrCtlEn);
        foreach (uint b1 in new uint[] { 0x03, 0x00, 0x03 })
        {
            v = (v & ~0xFF00u) | b1 << 8;
            WriteReg(PwrCtlEn, v);
            Thread.Sleep(10);
        }
        ForgetPort();
        ReadReg(PwrCtlEn);
    }

    // ---- the transport stream (dvb.c:262-305; core.c:1118-1244; avcore.c:2490-2675)

    /// <summary>Starts TS1 in the bulk mode: interface 2 at alternate 0, the endpoint's halt cleared, then the bridge's
    /// serial TS1 capture (TS_MODE_REG |= 0x101, TS1_CFG_REG |= 0x10, EP_MODE_SET |= 0x01).</summary>
    internal void StartBulkTs()
    {
        _usb.SetAlternate(0, 0);
        ModifyReg(EpModeSet, 0, 0x01);
        _usb.ClearHalt(0, 0x81);
    }

    /// <summary>The bridge's half of a stream start, after the reads are posted (initialize_stream_xfer, BDA branch, then
    /// start_stream).</summary>
    internal void EnableTs()
    {
        ModifyReg(TsModeReg, 0x00000101);
        ModifyReg(Ts1CfgReg, 0x00000010);
        ModifyReg(EpModeSet, 0x01);
    }

    internal void StopTs() => ModifyReg(EpModeSet, 0, 0x01);
}
