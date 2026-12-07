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
            DemodStatus st = peek && everLocked ? t.Demod.Peek() : t.Demod.ReadStatus();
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
