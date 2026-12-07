// ShackLinkTvTuner - Copyright (C) 2026 Sorin Marghitoiu - GPL-2.0-or-later (LICENSE)
using ShackLinkTvTuner.Chips;
using ShackLinkTvTuner.Usb;
using ShackLinkTvTuner.Wire;

namespace ShackLinkTvTuner;

/// <summary>The HVR-955Q as one thing: its bridge brought up, its demodulator and tuner found and started, a channel
/// tuned, and its transport stream started and stopped.</summary>
internal sealed class Tuner : IDisposable
{
    private readonly WinUsbDevice _usb;
    private BulkReader? _reader;

    internal Cx231xx Bridge { get; }
    internal Lgdt3306a Demod { get; }
    internal Si2157 Tuner2157 { get; }
    internal TunerDevice Device { get; }
    internal string BridgeWords { get; private set; } = "CX23102";

    private Tuner(TunerDevice device, WinUsbDevice usb)
    {
        Device = device;
        _usb = usb;
        Bridge = new Cx231xx(usb);
        Demod = new Lgdt3306a(Bridge);
        Tuner2157 = new Si2157(Bridge);
    }

    internal static Tuner Open(TunerDevice device) => new Tuner(device, WinUsbDevice.Open(device.Path!));

    /// <summary>The first usable supported tuner, or the one whose instance id is <paramref name="instanceId"/>.</summary>
    internal static TunerDevice Find(string? instanceId = null)
    {
        List<TunerDevice> all = TunerDiscovery.List();
        TunerDevice? t = instanceId != null
            ? all.FirstOrDefault(x => x.InstanceId.Equals(instanceId, StringComparison.OrdinalIgnoreCase))
            : all.FirstOrDefault(x => x.Usable);
        if (t == null)
        {
            throw new InvalidOperationException(instanceId != null ? "the tuner " + instanceId + " is not plugged in"
                : all.Count == 0 ? "no supported tuner is plugged in" : "the tuner cannot be driven: " + all[0].Why);
        }
        if (!t.Usable)
        {
            throw new InvalidOperationException("the tuner cannot be driven: " + t.Why);
        }
        return t;
    }

    /// <summary>The bridge up, the demodulator identified and initialised, the tuner powered and read.</summary>
    internal void Start(Action<string> say)
    {
        Bridge.BringUp(s =>
        {
            if (s.StartsWith("board config", StringComparison.Ordinal))
            {
                int colon = s.IndexOf(':');
                BridgeWords = "CX23102," + s.Substring(colon + 1);
            }
            say(s);
        });
        var id = Demod.Identify();
        say($"demodulator at 0x59: 0x0000={id.R0:X2} 0x0001={id.R1:X2} 0x0002={id.R2:X2} {(id.Ok ? "(an LGDT3306A)" : "(NOT an LGDT3306A)")}");
        if (!id.Ok)
        {
            throw new InvalidOperationException("the demodulator did not identify itself as an LGDT3306A");
        }
        Demod.Init();
        if (!Tuner2157.Present())
        {
            throw new InvalidOperationException("the tuner at 0x60 does not answer");
        }
        Tuner2157.Init(say);
    }

    internal TunerInfo Info() => new TunerInfo
    {
        Board = Device.Board.Name,
        InstanceId = Device.InstanceId,
        Tuner = Tuner2157.Part + (Tuner2157.Firmware.Length > 0 ? ", firmware " + Tuner2157.Firmware : ""),
        Demodulator = "LGDT3306A",
        Bridge = BridgeWords,
        MinHz = Device.Board.MinHz,
        MaxHz = Device.Board.MaxHz,
    };

    private long _currentHz = -1;
    private bool _currentVsb;

    /// <summary>
    /// A channel tuned: 8-VSB (or QAM-B) at its centre. The channel already tuned is left alone, as Linux's set_parameters
    /// leaves it (lgdt3306a.c:983-987; only sleep forgets it): tuned again on top of its own lock, RF 27 streamed bursts of
    /// thousands of error-flagged packets for seconds after (measured 2026-12-06, a probe then a tune to the same channel,
    /// three runs of three), and clean without the second tune.
    /// </summary>
    internal void Tune(long centreHz, bool vsb = true)
    {
        if (centreHz != _currentHz || vsb != _currentVsb)
        {
            _currentHz = -1;
            Demod.Tune(vsb, () => Tuner2157.Tune(centreHz, vsb));
            _currentHz = centreHz;
            _currentVsb = vsb;
        }
        _reacquire.Tuned(_clock.ElapsedMilliseconds);
    }

    private readonly Reacquire _reacquire = new Reacquire();
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();

    /// <summary>Times since the tune the demodulator acquired again: its lock lost, or a soft reset (<see cref="Reacquire"/>).</summary>
    internal long Reacquisitions => _reacquire.Count;

    /// <summary>Soft resets <see cref="Reacquire"/> made since the tune.</summary>
    internal int Resets => _reacquire.Resets;

    /// <summary>Linux's read_status, then the demodulator soft-reset when <see cref="Reacquire"/> says so: every status read
    /// a client sees goes through here. <paramref name="say"/> hears each reset.</summary>
    internal DemodStatus Status(Action<string>? say = null)
    {
        DemodStatus d = Demod.ReadStatus();
        if (_reacquire.After(d, _clock.ElapsedMilliseconds))
        {
            Demod.SoftReset();
            _reacquire.ResetDone(_clock.ElapsedMilliseconds);
            say?.Invoke($"no lock with a signal (sync {(d.Sync ? "yes" : "no")}, SNR {d.SnrDb:0.0} dB, TP errors {d.PacketErrors}): " +
                $"the demodulator soft-reset, the {_reacquire.Resets} since the tune");
        }
        return d;
    }

    /// <summary>The transport stream started: bulk reads posted on 0x81, then the bridge's TS1 capture on.</summary>
    internal void StartStream(Action<byte[], int> data, Action<Exception> failed)
    {
        StopStream();
        Bridge.StartBulkTs();
        _reader = _usb.ReadBulk(0, 0x81, 64 * 512, 8, data, failed);
        Bridge.EnableTs();
    }

    internal BulkReader? Reader => _reader;

    internal void StopStream()
    {
        if (_reader == null)
        {
            return;
        }
        try
        {
            Bridge.StopTs();
        }
        catch (Exception)
        {
            // the device may be gone: the reader still has to stop
        }
        _reader.Dispose();
        _reader = null;
    }

    /// <summary>Both chips asleep, the stream off.</summary>
    internal void Sleep()
    {
        _currentHz = -1;
        StopStream();
        try
        {
            Demod.Sleep();
            Tuner2157.Sleep();
        }
        catch (Exception)
        {
            // unplugged: nothing to put to sleep
        }
    }

    public void Dispose()
    {
        Sleep();
        _usb.Dispose();
    }

    /// <summary>The centre of US broadcast channel <paramref name="rf"/> (2-36), in hertz.</summary>
    internal static long ChannelCentre(int rf) => rf switch
    {
        >= 2 and <= 4 => 57_000_000 + (rf - 2) * 6_000_000L,
        5 or 6 => 79_000_000 + (rf - 5) * 6_000_000L,
        >= 7 and <= 13 => 177_000_000 + (rf - 7) * 6_000_000L,
        >= 14 and <= 36 => 473_000_000 + (rf - 14) * 6_000_000L,
        _ => throw new ArgumentOutOfRangeException(nameof(rf), "a US broadcast channel is RF 2 to 36"),
    };
}
