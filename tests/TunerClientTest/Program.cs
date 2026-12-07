// ShackLinkTvTuner - Copyright (C) 2026 Sorin Marghitoiu - GPL-2.0-or-later (LICENSE)
// The client library (ShackLinkTvTuner.Protocol, MIT) against the sidecar and a real tuner:
//   TunerClientTest [rf...]   probe each channel (27 by default), then stream the first that locks for 8 s
using System.Diagnostics;
using System.Globalization;
using ShackLinkTvTuner.Client;
using ShackLinkTvTuner.Usb;
using ShackLinkTvTuner.Wire;

static long Centre(int rf) => rf switch
{
    >= 2 and <= 4 => 57_000_000 + (rf - 2) * 6_000_000L,
    5 or 6 => 79_000_000 + (rf - 5) * 6_000_000L,
    >= 7 and <= 13 => 177_000_000 + (rf - 7) * 6_000_000L,
    _ => 473_000_000 + (rf - 14) * 6_000_000L,
};
static void Say(string s) => Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {s}");

int[] channels = args.Length > 0 ? args.Select(a => int.Parse(a, CultureInfo.InvariantCulture)).ToArray() : new[] { 27 };
foreach (TunerDevice d in TunerDiscovery.List(includeAbsent: true))
{
    Say($"found {d.Board.Name}: {(d.Present ? "present" : "absent")}, service {d.Service}, {(d.Usable ? "usable" : d.Why)}");
}
var clock = Stopwatch.StartNew();
using TunerSession s = TunerSession.Open();
Say($"open in {clock.ElapsedMilliseconds} ms (sidecar pid {s.ProcessId}): {s.Info.Board}; {s.Info.Tuner}; {s.Info.Demodulator}; {s.Info.Bridge}");

// LOCKTIMES=n: n tunes of the first channel from the one below it, each timed to the demodulator's lock (a probe of up to 10 s)
if (Environment.GetEnvironmentVariable("LOCKTIMES") is { Length: > 0 } lt)
{
    int rfT = channels[0];
    for (int i = 0; i < int.Parse(lt, CultureInfo.InvariantCulture); i++)
    {
        s.Probe(Centre(rfT - 1), TunerModulation.Vsb8, 100);
        clock.Restart();
        TunerStatus q = s.Probe(Centre(rfT), TunerModulation.Vsb8, 10000);
        Say($"tune {i + 1}: {q.Words()} in {clock.ElapsedMilliseconds} ms");
    }
    return 0;
}

int locked = Environment.GetEnvironmentVariable("NOPROBE") is { Length: > 0 } np ? int.Parse(np, CultureInfo.InvariantCulture) : 0;
foreach (int rf in locked != 0 ? Array.Empty<int>() : channels)
{
    clock.Restart();
    TunerStatus p = s.Probe(Centre(rf), TunerModulation.Vsb8, 1500);
    Say($"probe RF {rf}: {p.Words()} in {clock.ElapsedMilliseconds} ms");
    if (p.Lock && locked == 0)
    {
        locked = rf;
    }
}
if (locked == 0)
{
    Say("nothing locked");
    return 1;
}

long bytes = 0, frames = 0, afterRetune = -1, badSync = 0;
long retuneAt = 0;
s.Retuned += hz => { retuneAt = hz; afterRetune = 0; Say($"retuned to {hz / 1e6:0.000} MHz"); };
s.Break += why => Say("break: " + why);
s.Status += st => Say($"status: {st.Words()}, {st.Packets} packets, {st.ErrorPackets} flagged, {st.Breaks} breaks, carrier {st.CarrierOffsetHz / 1e3:+0.00;-0.00} kHz, {st.Reacquisitions} re-acquisitions");
s.Packets += (b, off, n) =>
{
    bytes += n;
    frames++;
    if (afterRetune >= 0)
    {
        afterRetune += n / 188;
    }
    for (int i = off; i < off + n; i += 188)
    {
        if (b[i] != 0x47)
        {
            badSync++;
        }
    }
};
s.Closed += why => Say("closed: " + why);
clock.Restart();
s.Tune(Centre(locked));
Say($"tune RF {locked} answered in {clock.ElapsedMilliseconds} ms");
Thread.Sleep(int.Parse(Environment.GetEnvironmentVariable("SECONDS") ?? "8", CultureInfo.InvariantCulture) * 1000);
double secs = clock.Elapsed.TotalSeconds;
Say($"{bytes / 1e6:0.00} MB in {frames} frames over {secs:0.0} s ({bytes * 8 / secs / 1e6:0.00} Mb/s), {afterRetune} packets after the retune event, {badSync} without a sync byte");
TunerStatus last = s.ReadStatus();
Say("status now: " + last.Words());
s.Stop();
Say("stopped; disposing");
return bytes > 0 && badSync == 0 ? 0 : 1;
