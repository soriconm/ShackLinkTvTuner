// ShackLinkTvTuner - Copyright (C) 2026 Sorin Marghitoiu - GPL-2.0-or-later (LICENSE)
//
// The LG LGDT3306A ATSC 8-VSB / QAM-B demodulator, as the Linux kernel's lgdt3306a driver drives it (v6.12,
// drivers/media/dvb-frontends/lgdt3306a.c). Copyright of that driver: Fred Richter <frichter@hauppauge.com>, Michael
// Ira Krufky and the driver's other contributors; GPL-2.0-or-later. Every register and sequence below is that driver's;
// line numbers cite it.
namespace ShackLinkTvTuner.Chips;

/// <summary>What the demodulator reports, read the way Linux's read_status reads it, with the registers it reads only
/// in a dump decoded as well.</summary>
internal sealed record DemodStatus(
    bool Signal,       // NEVERLOCK reached LOCK (0x0080 bits 1:0 == 2)
    bool Sync,         // SYNCLOCK (0x00A6 bit 7)
    bool Lock,         // Linux's lock: sync, SNR >= 15.00 dB and the TP error count under 0xFF
    double SnrDb,      // 10 log10(CONSTPWR / MSE), exact (Linux's integer table agrees within 0.03 dB)
    int PacketErrors,  // TPERRCNT (0x00FA): Linux's lock test
    int Uncorrected,   // TPIFTPERRCNT (0x00F4): Linux's UCB, 8 bits, never cleared
    int Corrected,     // TPCORREC (0x00F5)
    bool Mpeg,         // MPEGLOCK (0x30AA)
    int CarrierOffsetRaw, // CARRFREQOFFSET (0x009C/0x009D), signed: Linux gives no scale (measured: Lgdt3306a.CarrierHzPerCount)
    byte Lock80)       // 0x0080 itself: AGCLOCK DAGCLOCK SYSLOCK ... NEVERLOCK
{
    /// <summary>The carrier's offset from where the tuner put it, in hertz (positive above), from
    /// <see cref="CarrierOffsetRaw"/> at the measured scale; NaN without a signal or where the register folds.</summary>
    internal double CarrierOffsetHz => Signal ? Lgdt3306a.CarrierHz(CarrierOffsetRaw) : double.NaN;
}

/// <summary>The LGDT3306A at 0x59 on the bridge's master 1, port 3.</summary>
internal sealed class Lgdt3306a
{
    internal const byte Address = 0x59;

    /// <summary>
    /// CARRFREQOFFSET's scale, which Linux does not give, MEASURED on the HVR-955Q (2026-12-06, RF 27 at -73 dBm, `--tune 27
    /// --offset k --registers`): the Si2157 set k kHz off the channel for k = -50, -20, 0, +20, +50, the demodulator left
    /// expecting it where it was, every point locked. The register fell 16.412 counts a kHz the tuner rose, a straight line
    /// to half a count: 60.93 Hz a count, the carrier above where the tuner put it positive. At k = 0 it read +132 (+8.07 kHz):
    /// the station's offset and the stick's crystal together, which nothing here can part.
    /// </summary>
    internal const double CarrierHzPerCount = 60.93;

    /// <summary>
    /// Where the register stops being the offset: at k = -100 and +100 kHz it read -3357 and +3623, each 5131 counts (312.6
    /// kHz) from the straight line, the chip's acquisition having stepped and the register keeping only the remainder. Between
    /// +-58 kHz it was the line; beyond 60 kHz it is not stated.
    /// </summary>
    internal const double CarrierFoldHz = 60e3;

    internal static double CarrierHz(int raw)
    {
        double hz = raw * CarrierHzPerCount;
        return Math.Abs(hz) <= CarrierFoldHz ? hz : double.NaN;
    }

    private readonly Cx231xx _bridge;
    private bool _vsb = true;

    internal Lgdt3306a(Cx231xx bridge)
    {
        _bridge = bridge;
    }

    // ---- registers (123-171): a 16-bit address, high byte first, 8-bit data

    internal byte Read(ushort reg)
    {
        _bridge.SelectPort(3);
        Span<byte> b = stackalloc byte[1];
        _bridge.I2cRead(1, Address, 2, reg, b);
        return b[0];
    }

    internal void Write(ushort reg, byte v)
    {
        _bridge.SelectPort(3);
        _bridge.I2cWrite(1, Address, stackalloc byte[] { (byte)(reg >> 8), (byte)reg, v });
    }

    /// <summary>Read, keep <paramref name="keep"/>, OR in <paramref name="set"/>, write.</summary>
    internal void Modify(ushort reg, byte keep, byte set = 0) => Write(reg, (byte)((Read(reg) & keep) | set));

    /// <summary>The attach check (1819-1849): 0x0000 &amp; 0x74 == 0x74, 0x0001 &amp; 0xF6 == 0xC6, 0x0002 &amp; 0x73 == 0x03.
    /// Linux fails only on the first.</summary>
    internal (bool Ok, byte R0, byte R1, byte R2) Identify()
    {
        byte r0 = Read(0x0000), r1 = Read(0x0001), r2 = Read(0x0002);
        return ((r0 & 0x74) == 0x74, r0, r1, r2);
    }

    // ---- init (813-973), 25 MHz crystal

    internal void Init()
    {
        Modify(0x0001, 0xFE, 0x01);   // SIMFASTENB: normal operation
        Modify(0x0002, 0xF7);         // SPECINVAUTO off
        Modify(0x0002, 0xFB, 0x04);   // SPECINV on
        Modify(0x0004, 0x7F, 0x80);   // ADCSEL1V: 1 Vpp
        Modify(0x0004, 0xFB);         // ADC capture in phase with its clock
        Modify(0x0004, 0xF7);         // ADCCLKPLLSEL: the external clock
        Modify(0x0005, 0xBF);         // PLLSETAUTO off
        Modify(0x0005, 0xC0, 0x25);   // 25 MHz
        Write(0x0006, 0x64);
        Modify(0x000D, 0xC0, 0x19);   // 0x190000 for 25 MHz sampling
        Write(0x0010, 0x34);          // IF 3.25 MHz
        Write(0x0011, 0x00);
        Write(0x0014, 0x00);          // gain error 0
        Modify(0x103C, 0x0F, 0x20);
        Modify(0x103D, 0xFC, 0x03);
        Modify(0x1036, 0xF0, 0x0C);
        Modify(0x211F, 0xEF);
        Modify(0x2849, 0xEF);         // NOUSENOSIGDET
        SetVsb();
        MpegSerial();
        Tristate(true);
        Sleep();
    }

    /// <summary>set_vsb (381-539).</summary>
    private void SetVsb()
    {
        Modify(0x0002, 0xF7, 0x04);
        Write(0x0008, 0x80);
        Modify(0x0009, 0xE3, 0x0C);
        Modify(0x0009, 0xFC);
        Modify(0x000D, 0xBF);
        Write(0x0024, 0x5A);
        Write(0x002E, 0x5A); Write(0x002F, 0x00); Write(0x0030, 0x00);
        Write(0x002B, 0x36); Write(0x002C, 0x00); Write(0x002D, 0x00);
        Write(0x0028, 0x2A); Write(0x0029, 0x00); Write(0x002A, 0x00);
        Write(0x0025, 0x06); Write(0x0026, 0x00); Write(0x0027, 0x00);
        Modify(0x001E, 0x0F, 0xA0);
        Write(0x0022, 0x08);
        Write(0x0023, 0xFF);
        Modify(0x211F, 0xEF);
        Write(0x2173, 0x01);
        Modify(0x1061, 0xF8, 0x04);
        Modify(0x103D, 0xCF);
        Write(0x2122, 0x40);
        Modify(0x2141, 0x3F);
        Modify(0x2135, 0x0F, 0x70);
        Modify(0x0003, 0xF7);
        Modify(0x001C, 0x7F);
        Modify(0x2179, 0xF8);
        Modify(0x217A, 0xF8);
        SoftReset();
        _vsb = true;
    }

    /// <summary>set_qam (541-638): QAM-B 64 or 256 found by the chip.</summary>
    private void SetQam()
    {
        Write(0x0008, 0x08);
        Modify(0x0002, 0xFB, 0x08);
        Modify(0x0009, 0xE3);
        Modify(0x0009, 0xFC, 0x02);
        Modify(0x101A, 0xF8, 0x04);
        Modify(0x000D, 0xBF, 0x40);
        Modify(0x0024, 0x00);
        Modify(0x000A, 0xFD, 0x02);
        Modify(0x2849, 0xDF);
        Modify(0x302B, 0x7F);
        SoftReset();
        _vsb = false;
    }

    internal void SoftReset()
    {
        Modify(0x0000, 0x7F);
        Thread.Sleep(20);
        Modify(0x0000, 0x7F, 0x80);
    }

    private void MpegSerial()
    {
        Modify(0x0071, 0x7F);         // TPSENB 0: serial
        Modify(0x0071, 0xBF);         // a one-byte start of packet
        Write(0x0070, (byte)(Read(0x0070) | 0x10));
    }

    /// <summary>mpeg_mode_polarity(RISING, HIGH) (260-285).</summary>
    private void MpegPolarity()
    {
        byte v = Read(0x0070);
        v = (byte)((v & ~0x06) | 0x04 | 0x02);
        Write(0x0070, v);
    }

    /// <summary>tristate (295-327): the TS bus and the IF AGC pin off (true) or on (false).</summary>
    internal void Tristate(bool off)
    {
        if (off)
        {
            Write(0x0070, (byte)(Read(0x0070) & ~0xA8));
            Modify(0x0003, 0xBF, 0x40);
        }
        else
        {
            Modify(0x0003, 0xBF);
            Write(0x0070, (byte)(Read(0x0070) | 0xA8));
        }
    }

    private void Power(bool on)
    {
        if (on)
        {
            Modify(0x0000, 0x7F, 0x80);
            Modify(0x0000, 0xFE, 0x01);
        }
        else
        {
            Modify(0x0000, 0x7F);
            Modify(0x0000, 0xFE);
        }
    }

    internal void Sleep()
    {
        Tristate(true);
        Power(false);
    }

    /// <summary>
    /// set_parameters (975-1044) around the tuner: power on, <paramref name="tune"/> (the tuner's set_params), the
    /// modulation, the IF, the serial MPEG bus, its polarity, the bus on, a soft reset.
    /// </summary>
    internal void Tune(bool vsb, Action tune)
    {
        Power(true);
        tune();
        if (vsb)
        {
            SetVsb();
        }
        else
        {
            SetQam();
        }
        // set_if: 3250 kHz for VSB, 4000 kHz for QAM-B (the 955Q's config)
        Write(0x0010, vsb ? (byte)0x34 : (byte)0x40);
        Write(0x0011, 0x00);
        MpegSerial();
        MpegPolarity();
        Tristate(false);
        SoftReset();
    }

    // ---- status (1277-1620)

    /// <summary>10 log10(CONSTPWR / MSE) (1486-1504); NaN when MSE reads 0.</summary>
    internal double Snr()
    {
        int mse = Read(0x00EC) << 8 | Read(0x00ED);
        int pwr = Read(0x00E8) << 8 | Read(0x00E9);
        return mse == 0 || pwr == 0 ? double.NaN : 10 * Math.Log10((double)pwr / mse);
    }

    /// <summary>
    /// read_status's acquisition (1564-1620): NEVERLOCK polled to LOCK, then for VSB the sync polled, the equaliser set
    /// for a strong or a weak main path (pre_monitoring), the TP error count and the SNR, up to ten times until SNR &gt;= 15
    /// dB with fewer than 255 errors; on lock monitor_vsb's settings. QAM polls the FEC lock instead.
    /// </summary>
    internal DemodStatus ReadStatus()
    {
        byte nl = 0;
        for (int i = 0; i < 5; i++)
        {
            Thread.Sleep(30);
            nl = Read(0x0080);
            if ((nl & 0x03) == 2)
            {
                break;
            }
        }
        if ((nl & 0x03) != 2)
        {
            return Snapshot(false, false, false, nl);
        }
        bool sync = false, locked = false;
        for (int i = 0; i < 10 && !locked; i++)
        {
            sync = false;
            for (int k = 0; k < 2 && !sync; k++)
            {
                Thread.Sleep(30);
                sync = _vsb ? (Read(0x00A6) & 0x80) != 0 : FecLock();
            }
            if (!sync)
            {
                break;
            }
            Thread.Sleep(20);
            if (_vsb)
            {
                PreMonitoring();
            }
            int pe = Read(0x00FA);
            double snr = Snr();
            locked = snr >= 15.0 && pe < 0xFF;
        }
        if (locked && _vsb)
        {
            MonitorVsb();
        }
        return Snapshot(true, sync, locked, nl);
    }

    private bool FecLock()
    {
        byte mode = Read(0x0081);
        return (mode & 0x08) != 0 && (Read(0x0080) & 0x10) != 0;
    }

    /// <summary>Reads what the chip states without driving its acquisition: for a client polling between
    /// <see cref="ReadStatus"/> calls.</summary>
    internal DemodStatus Peek()
    {
        byte nl = Read(0x0080);
        bool sync = _vsb ? (Read(0x00A6) & 0x80) != 0 : FecLock();
        DemodStatus s = Snapshot((nl & 0x03) == 2, sync, false, nl);
        return s with { Lock = sync && s.SnrDb >= 15.0 && s.PacketErrors < 0xFF };
    }

    private DemodStatus Snapshot(bool signal, bool sync, bool locked, byte nl)
    {
        double snr = signal ? Snr() : double.NaN;
        int pe = Read(0x00FA);
        int ucb = Read(0x00F4);
        int corr = Read(0x00F5);
        bool mpeg = Read(0x30AA) != 0;
        int cfo = (short)(Read(0x009C) << 8 | Read(0x009D));
        return new DemodStatus(signal, sync, locked, snr, pe, ucb, corr, mpeg, cfo, nl);
    }

    /// <summary>pre_monitoring (1277-1358): the equaliser for a strong main path or not.</summary>
    private void PreMonitoring()
    {
        bool mainStrong = (Read(0x2199) & 0x40) != 0;
        if (!mainStrong)
        {
            Modify(0x2135, 0x0F, 0xA0);
            Modify(0x2141, 0x3F, 0x80);
            Write(0x2122, 0x70);
        }
        else
        {
            Modify(0x2135, 0x0F, 0x70);
            Modify(0x2141, 0x3F, 0x40);
            Write(0x2122, 0x40);
        }
    }

    /// <summary>monitor_vsb (1069-1141).</summary>
    private void MonitorVsb()
    {
        int snrRef = Read(0x21A1) & 0x3F;
        int maxPowerMan = Read(0x2185);
        int nCombDet = Read(0x2191) >> 7;
        int fb = (Read(0x2180) & 3) << 8 | Read(0x2181);
        bool clean = snrRef > 18 && maxPowerMan > 0x68 && nCombDet == 1 && (fb == 0x3FF || fb < 0x6C);
        Modify(0x1061, 0xF8, clean ? (byte)0x00 : (byte)0x04);
        Modify(0x0024, 0x0F, nCombDet == 0 ? (byte)0x50 : (byte)0x00);
        Modify(0x103D, 0xCF, 0x20);
    }
}
