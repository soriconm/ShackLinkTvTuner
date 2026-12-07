// ShackLinkTvTuner - Copyright (C) 2026 Sorin Marghitoiu - GPL-2.0-or-later (LICENSE)
using System.Globalization;
using System.Runtime.Versioning;
using ShackLinkTvTuner.Chips;
using ShackLinkTvTuner.Usb;

[assembly: SupportedOSPlatform("windows")]

namespace ShackLinkTvTuner;

internal static class Program
{
    private static int Main(string[] args)
    {
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        string verb = args.Length > 0 ? args[0] : "--help";
        try
        {
            switch (verb)
            {
                case "--list":
                    return List();
                case "--descriptors":
                    return Descriptors();
                case "--probe":
                    return Probe(args.Contains("--trace"));
                case "--tune":
                    return TuneCommand(args);
                case "--scan":
                    return Scan(args);
                case "--locktest":
                    return LockTest(args);
                case "--selfcheck":
                    return SelfCheck();
                case "--serve":
                    return Server.Run(args);
                default:
                    Console.WriteLine("ShackLinkTvTuner: USB TV tuners driven from user mode over WinUSB.");
                    Console.WriteLine("  --list           the supported tuners Windows lists, and whether each can be driven");
                    Console.WriteLine("  --descriptors    the first usable tuner's configuration, read through WinUSB");
                    Console.WriteLine("  --probe [--trace]   the bridge brought up, the demodulator and tuner identified");
                    Console.WriteLine("  --tune <rf>|<MHz> [--seconds n] [--out f.ts] [--qam] [--trace]");
                    Console.WriteLine("                   a channel tuned, its lock and levels a line a second, its stream counted");
                    Console.WriteLine("  --scan [from,to] every US channel (RF 2-36 by default): the RF level, and whether 8-VSB locks");
                    Console.WriteLine("  --serve --connect host:port --token t [--parent pid] [--device id]");
                    Console.WriteLine("                   one client's tuner, over ShackLinkTvTuner.Protocol: how a program drives it");
                    return verb == "--help" ? 0 : 2;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("failed: " + ex.Message);
            return 1;
        }
    }

    private static int List()
    {
        List<TunerDevice> all = TunerDiscovery.List();
        if (all.Count == 0)
        {
            Console.WriteLine("no supported tuner is plugged in");
            return 1;
        }
        foreach (TunerDevice t in all)
        {
            Console.WriteLine(t.Board.Name + " (" + t.Board.Chips + ")");
            Console.WriteLine("  " + t.InstanceId + ": \"" + t.Description + "\", service " + (t.Service.Length > 0 ? t.Service : "none") + (t.Problem != 0 ? ", problem " + t.Problem : ""));
            Console.WriteLine("  " + (t.Usable ? "usable: " + t.Path : "not usable: " + t.Why));
        }
        return all.Any(t => t.Usable) ? 0 : 1;
    }

    private static void Say(string s) => Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {s}");

    private static int Probe(bool trace)
    {
        using Tuner t = Tuner.Open(Tuner.Find());
        if (trace)
        {
            t.Bridge.Trace = Say;
        }
        t.Start(Say);
        foreach (ushort reg in new ushort[] { Cx231xx.TsModeReg, Cx231xx.Ts1CfgReg, Cx231xx.Ts1LengthReg, Cx231xx.EpModeSet, Cx231xx.GbulkBitEn, Cx231xx.PwrCtlEn })
        {
            Say($"bridge reg {reg:X2} = {t.Bridge.ReadReg(reg):X8}");
        }
        return 0;
    }

    internal static string Arg(string[] args, string name, string fallback)
    {
        int i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
    }

    private static int TuneCommand(string[] args)
    {
        if (args.Length < 2)
        {
            throw new ArgumentException("--tune needs a channel (RF 2-36) or a centre in MHz");
        }
        double n = double.Parse(args[1], CultureInfo.InvariantCulture);
        long hz = n <= 36 ? Tuner.ChannelCentre((int)n) : (long)Math.Round(n * 1e6);
        // --offset kHz: the tuner set that far from the channel, the demodulator left expecting it where it was (how the
        // carrier offset register's scale is measured); --registers: the counters and offsets Linux names but never reads
        hz += (long)Math.Round(double.Parse(Arg(args, "--offset", "0"), CultureInfo.InvariantCulture) * 1e3);
        bool registers = args.Contains("--registers");
        int seconds = int.Parse(Arg(args, "--seconds", "10"), CultureInfo.InvariantCulture);
        string? outPath = Arg(args, "--out", "") is { Length: > 0 } o ? o : null;
        bool vsb = !args.Contains("--qam");

        using Tuner t = Tuner.Open(Tuner.Find());
        if (args.Contains("--trace"))
        {
            t.Bridge.Trace = Say;
        }
        t.Start(Say);
        Say($"tuning {hz / 1e6:0.000} MHz, {(vsb ? "8-VSB" : "QAM-B")}");
        t.Tune(hz, vsb);
        Say($"tuner RF level {t.Tuner2157.Rssi()} dBm");

        var aligner = new Ts.TsAligner();
        using FileStream? file = outPath != null ? new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 20) : null;
        var pids = new Dictionary<int, long>();
        long cc = 0, tei = 0;
        var lastCc = new Dictionary<int, int>();
        aligner.Packet = (b, off) =>
        {
            file?.Write(b, off, Ts.TsAligner.PacketSize);
            int pid = (b[off + 1] & 0x1F) << 8 | b[off + 2];
            pids[pid] = pids.GetValueOrDefault(pid) + 1;
            if ((b[off + 1] & 0x80) != 0)
            {
                tei++;
                return;
            }
            if (pid != 0x1FFF && (b[off + 3] & 0x10) != 0)
            {
                int c = b[off + 3] & 0x0F;
                if (lastCc.TryGetValue(pid, out int prev) && c != ((prev + 1) & 0x0F) && c != prev)
                {
                    cc++;
                }
                lastCc[pid] = c;
            }
        };
        Exception? failure = null;
        t.StartStream((b, len) =>
        {
            lock (aligner)
            {
                aligner.Push(b, len);
            }
        }, ex => failure = ex);

        // --monitor status (the default) re-runs Linux's acquisition every second, its equaliser adapting to the channel (read-only
        // monitoring, --monitor peek, measured bursts of thousands of error-flagged packets a few seconds apart on RF 27)
        bool peek = Arg(args, "--monitor", "status") == "peek";
        bool everLocked = false;
        long lastTei = 0, lastPackets = 0;
        var tick = System.Diagnostics.Stopwatch.StartNew();
        for (int s = 1; s <= seconds && failure == null; s++)
        {
            DemodStatus st = peek && everLocked ? t.Demod.Peek() : t.Status(Say);
            everLocked |= st.Lock;
            int rssi = t.Tuner2157.Rssi();
            long wait = s * 1000L - tick.ElapsedMilliseconds;
            if (wait > 0)
            {
                Thread.Sleep((int)wait);
            }
            BulkReader r = t.Reader!;
            long packets, losses, teiNow;
            lock (aligner)
            {
                packets = aligner.Packets;
                losses = aligner.Losses;
                teiNow = tei;
            }
            Say($"{s,3}s  RF {rssi} dBm  {(st.Lock ? "LOCK" : st.Sync ? "sync" : st.Signal ? "signal" : "nothing")}  SNR {st.SnrDb:0.0} dB  " +
                $"TPerr {st.PacketErrors,3}  UCB {st.Uncorrected,3}  [{st.Lock80:X2}]  " +
                $"{r.Bytes / 1e6:0.00} MB  {packets - lastPackets} pkt/s  TEI {teiNow - lastTei,5}  sync losses {losses}  CC {cc}");
            if (registers)
            {
                Lgdt3306a d = t.Demod;
                int sam = d.Read(0x00A1) << 16 | d.Read(0x00A2) << 8 | d.Read(0x00A3);
                Say($"      CFO {st.CarrierOffsetRaw,6} ({st.CarrierOffsetHz / 1e3:+0.00;-0.00} kHz)  SAM {((sam & 0x800000) != 0 ? sam - 0x1000000 : sam),8}  CORR {st.Corrected,3}  " +
                    $"VBBER {d.Read(0x00F6) << 8 | d.Read(0x00F7),5}  VABER {d.Read(0x00F8) << 8 | d.Read(0x00F9),5}  " +
                    $"BMSE {d.Read(0x00EA) << 8 | d.Read(0x00EB),5}  MSE {d.Read(0x00EC) << 8 | d.Read(0x00ED),5}  " +
                    $"PWR {d.Read(0x00E8) << 8 | d.Read(0x00E9),5}  AGC {d.Read(0x008E) << 8 | d.Read(0x008F),5}");
            }
            lastTei = teiNow;
            lastPackets = packets;
        }
        if (failure != null)
        {
            Say("the stream failed: " + failure.Message);
        }
        t.StopStream();
        Say($"PIDs: {string.Join(", ", pids.OrderByDescending(p => p.Value).Take(12).Select(p => $"{p.Key:X4}:{p.Value}"))}");
        return failure == null && aligner.Packets > 0 ? 0 : 1;
    }

    /// <summary>
    /// --locktest 27 [--times 8] [--raw] [--verbose]: the channel tuned from the one below it, again and again, each timed to
    /// the demodulator's lock (10 s at most) through the status read every client gets, <see cref="Reacquire"/>'s resets
    /// with it; --raw reads Linux's status alone, as before it.
    /// </summary>
    private static int LockTest(string[] args)
    {
        int rf = int.Parse(args[1], CultureInfo.InvariantCulture);
        int times = int.Parse(Arg(args, "--times", "8"), CultureInfo.InvariantCulture);
        bool raw = args.Contains("--raw"), verbose = args.Contains("--verbose");
        using Tuner t = Tuner.Open(Tuner.Find());
        t.Start(_ => { });
        int locks = 0;
        var took = new List<long>();
        for (int i = 1; i <= times; i++)
        {
            t.Tune(Tuner.ChannelCentre(rf - 1));
            Thread.Sleep(100);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            t.Tune(Tuner.ChannelCentre(rf));
            long tuneMs = clock.ElapsedMilliseconds;
            long firstSync = -1;
            DemodStatus st;
            do
            {
                st = raw ? t.Demod.ReadStatus() : t.Status(verbose ? s => Say("   " + s) : null);
                if (verbose)
                {
                    Say($"   {clock.ElapsedMilliseconds,5} ms {(st.Lock ? "LOCK" : st.Sync ? "sync" : st.Signal ? "signal" : "nothing")} " +
                        $"SNR {st.SnrDb:0.0} TPerr {st.PacketErrors,3}");
                }
                if (st.Sync && firstSync < 0)
                {
                    firstSync = clock.ElapsedMilliseconds;
                }
            }
            while (!st.Lock && clock.ElapsedMilliseconds < 10000);
            locks += st.Lock ? 1 : 0;
            took.Add(st.Lock ? clock.ElapsedMilliseconds : long.MaxValue);
            Say($"tune {i}: {(st.Lock ? "LOCK" : st.Sync ? "sync" : st.Signal ? "signal" : "nothing")} in {clock.ElapsedMilliseconds} ms " +
                $"(tune {tuneMs} ms, sync at {firstSync}), {(raw ? "no watchdog" : t.Resets + " resets")}, SNR {st.SnrDb:0.0} dB, TPerr {st.PacketErrors}");
        }
        took.Sort();
        Say($"{locks} of {times} locked; median {(took[took.Count / 2] == long.MaxValue ? "none" : took[took.Count / 2] + " ms")}");
        return locks == times ? 0 : 1;
    }

    /// <summary>
    /// --selfcheck: <see cref="Reacquire"/> against a simulated chip and PC, to show it never loops: for acquisitions of 0.1
    /// to 7.9 s and status reads of 0.05 to 5 s each (a slow PC, a busy hub), a chip that acquires always locks, with a
    /// bounded number of resets; a weak channel, no signal, a stall no reset clears and a lock that comes and goes for ten
    /// minutes draw no more than the budget; a minute of held lock refills it.
    /// </summary>
    private static int SelfCheck()
    {
        int failed = 0, checks = 0;
        void That(bool ok, string what)
        {
            checks++;
            if (!ok)
            {
                failed++;
            }
            Console.WriteLine((ok ? "  ok   " : "  FAIL ") + what);
        }

        // a chip that locks acqMs after a tune or a reset unless it is stuck through the first `stuckTries` tries (never,
        // with int.MaxValue); while unlocked it reads as `sync` at `snr`; a read takes readMs and sees the state at its end
        (bool Locked, int Resets, long At) Run(long acqMs, long readMs, int stuckTries, bool signal = true, bool sync = true,
            double snr = 20.5, long forMs = 120_000)
        {
            var w = new Reacquire();
            long now = 0, since = 0;
            int tries = 0;
            w.Tuned(now);
            while (now < forMs)
            {
                now += readMs;
                bool locked = signal && tries >= stuckTries && now - since >= acqMs;
                if (w.After(signal, sync || locked, snr, locked, now))
                {
                    since = now;
                    tries++;
                    w.ResetDone(now);
                }
                if (locked)
                {
                    return (true, w.Resets, now);
                }
            }
            return (false, w.Resets, now);
        }

        foreach (long acq in new long[] { 100, 430, 1200, 1600, 3000, 5000, 7900 })
        {
            foreach (long read in new long[] { 50, 150, 1000, 2500, 5000 })
            {
                var r = Run(acq, read, 0);
                // a reset is allowed only once the waits so far add to less than the acquisition: 1.5, 3, 6, 8 s
                int allowed = acq <= Reacquire.FirstMs ? 0 : acq <= 2 * Reacquire.FirstMs ? 1 : acq <= 4 * Reacquire.FirstMs ? 2 : 3;
                That(r.Locked && r.Resets <= allowed,
                    $"acquisition {acq} ms, reads of {read} ms: locked at {r.At} ms after {r.Resets} resets (at most {allowed})");
            }
        }
        foreach (long read in new long[] { 150, 1000, 5000 })
        {
            var r = Run(430, read, 3);
            That(r.Locked && r.Resets == 3, $"stuck through three tries, reads of {read} ms: locked at {r.At} ms after {r.Resets} resets");
            var n = Run(430, read, 0, signal: false);
            That(!n.Locked && n.Resets == 0, $"no signal, reads of {read} ms: {n.Resets} resets in two minutes");
            var weak = Run(430, read, int.MaxValue, snr: 13.0);
            That(!weak.Locked && weak.Resets == 0, $"a weak channel (sync at 13 dB), reads of {read} ms: {weak.Resets} resets in two minutes");
            var nosync = Run(430, read, int.MaxValue, sync: false, snr: double.NaN, forMs: 600_000);
            That(nosync.Resets == Reacquire.Budget, $"a signal that never syncs, reads of {read} ms: {nosync.Resets} resets in ten minutes");
            var never = Run(430, read, int.MaxValue, forMs: 600_000);
            That(never.Resets == Reacquire.Budget, $"a stall no reset clears, reads of {read} ms: {never.Resets} resets in ten minutes");
        }

        // a lock that comes and goes: 5 s locked, 3 s stalled at 20.5 dB, for ten minutes, the chip relocking on its own
        foreach (long read in new long[] { 150, 1000 })
        {
            var w = new Reacquire();
            w.Tuned(0);
            int resets = 0;
            for (long t = read; t < 600_000; t += read)
            {
                bool locked = t % 8000 < 5000;
                if (w.After(true, true, locked ? 18 : 20.5, locked, t))
                {
                    resets++;
                    w.ResetDone(t);
                }
            }
            That(resets <= Reacquire.Budget, $"a lock that comes and goes for ten minutes, reads of {read} ms: {resets} resets");
        }

        // locked for a while, then lost: nothing before the first interval and two reads
        var lost = new Reacquire();
        lost.Tuned(0);
        for (long t = 1000; t <= 10_000; t += 1000)
        {
            lost.After(true, true, 18, true, t);
        }
        bool early = lost.After(true, true, 20.5, false, 11_000) || lost.After(true, true, 20.5, false, 11_150)
            || lost.After(true, true, 20.5, false, 12_400);
        That(!early && lost.Count == 1, $"a lost lock: no reset within 1.5 s of it, counted once ({lost.Count})");
        That(lost.After(true, true, 20.5, false, 12_600), "and a reset once 1.5 s and two reads have passed");

        // the budget spent, then a minute of lock refills it
        var refill = new Reacquire();
        refill.Tuned(0);
        long now = 0;
        int spent = 0;
        while (now < 120_000)
        {
            now += 500;
            if (refill.After(true, true, 20.5, false, now))
            {
                spent++;
                refill.ResetDone(now);
            }
        }
        for (long t = now + 1000; t <= now + 61_000; t += 1000)
        {
            refill.After(true, true, 18, true, t);
        }
        now += 61_000;
        int again = 0;
        for (long t = now + 500; t < now + 120_000; t += 500)
        {
            if (refill.After(true, true, 20.5, false, t))
            {
                again++;
                refill.ResetDone(t);
            }
        }
        That(spent == Reacquire.Budget && again == Reacquire.Budget, $"the budget spent ({spent}), a minute of lock, and spent again ({again})");

        Console.WriteLine($"{checks - failed} of {checks} checks passed");
        return failed == 0 ? 0 : 1;
    }

    private static int Scan(string[] args)
    {
        int from = 2, to = 36;
        if (args.Length > 1 && args[1].Contains(','))
        {
            string[] p = args[1].Split(',');
            from = int.Parse(p[0], CultureInfo.InvariantCulture);
            to = int.Parse(p[1], CultureInfo.InvariantCulture);
        }
        using Tuner t = Tuner.Open(Tuner.Find());
        t.Start(Say);
        int found = 0;
        for (int rf = from; rf <= to; rf++)
        {
            long hz = Tuner.ChannelCentre(rf);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            t.Tune(hz);
            Thread.Sleep(50);
            int rssi = t.Tuner2157.Rssi();
            DemodStatus st = t.Demod.ReadStatus();
            if (st.Lock)
            {
                found++;
            }
            Say($"RF {rf,2} {hz / 1e6,7:0.0} MHz  RF {rssi,4} dBm  {(st.Lock ? "LOCK" : st.Sync ? "sync" : st.Signal ? "signal" : "-"),-6}  SNR {st.SnrDb,5:0.0} dB  [{st.Lock80:X2}]  {clock.ElapsedMilliseconds} ms");
        }
        Say($"{found} channel(s) locked");
        return found > 0 ? 0 : 1;
    }

    private static int Descriptors()
    {
        TunerDevice t = Tuner.Find();
        using WinUsbDevice d = WinUsbDevice.Open(t.Path!);
        byte[] cfg = d.ConfigurationDescriptor();
        for (int i = 0; i < cfg.Length && cfg[i] > 0; i += cfg[i])
        {
            switch (cfg[i + 1])
            {
                case 4:
                    Console.WriteLine("interface {0} alt {1}: {2} endpoints", cfg[i + 2], cfg[i + 3], cfg[i + 4]);
                    break;
                case 5:
                    int mps = cfg[i + 4] | cfg[i + 5] << 8;
                    Console.WriteLine("  endpoint {0:X2} {1}, max packet {2} x{3}", cfg[i + 2], new[] { "control", "isoc", "bulk", "interrupt" }[cfg[i + 3] & 3], mps & 0x7FF, ((mps >> 11) & 3) + 1);
                    break;
            }
        }
        return 0;
    }
}
