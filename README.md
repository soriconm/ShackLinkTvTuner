# ShackLinkTvTuner

USB TV tuners driven from user mode over WinUSB, with no vendor driver: a program of its own that DitDots SDR TV (and,
through the same client, ShackLink and RF Bench Analyser) starts and talks to over loopback. GPL-2.0-or-later
(`LICENSE`): its chip drivers are ports of the Linux kernel's.

## What it drives

| Board | USB | Chips | Driven |
|---|---|---|---|
| Hauppauge WinTV-HVR-955Q, also sold as the Digital TV Tuner for Xbox One | `2040:B123` (run); `2040:B124` (Linux's same board, never seen) | Conexant CX23102 bridge, LG LGDT3306A demodulator (I2C 0x59), Silicon Labs Si2157 tuner (0x60, behind the bridge's I2C master 1, mux port 3) | ATSC 8-VSB, US channels 2 to 36; the transport stream on interface 2's bulk endpoint 0x81 |

Not driven: its QAM (cable), its analog front end, and ATSC 3.0, which the LGDT3306A cannot decode.

## Where the code comes from

Every request, register and sequence is the Linux kernel's (v6.12), ported to user mode; the line numbers in each file
cite it:

- `Chips/Cx231xx.cs`: `drivers/media/usb/cx231xx` (cx231xx-core.c, -avcore.c, -i2c.c, -cards.c, -dvb.c). Copyright
  Srinivasa Deevi and Conexant Systems, Inc., Mauro Carvalho Chehab and its other contributors; GPL-2.0-or-later.
- `Chips/Lgdt3306a.cs`: `drivers/media/dvb-frontends/lgdt3306a.c`. Copyright Fred Richter, Michael Ira Krufky and its
  other contributors; GPL-2.0-or-later.
- `Chips/Si2157.cs`: `drivers/media/tuners/si2157.c`. Copyright Antti Palosaari and its other contributors;
  GPL-2.0-or-later.

`Usb/` is WinUSB through P/Invoke; `Ts/TsAligner.cs` cuts the endpoint's reads into 188-byte packets; `Tuner.cs` is the
board brought up, tuned and watched (with Linux's once-a-second status read, without which the equalizer's lock decays);
`Reacquire.cs` decides when a stalled acquisition is reset (below); `Server.cs` is the protocol's server.

## Setting a tuner up

Windows binds Hauppauge's driver, or none, to the stick. Bind WinUSB to its TV function with
[Zadig](https://zadig.akeo.ie/):

1. Plug the tuner in and start Zadig.
2. If it is not in the list, **Options, List All Devices**.
3. Choose **Hauppauge Device (Interface 1)**. Leave **Hauppauge Device (Interface 0)** alone: it is the remote
   control's infrared receiver.
4. Choose **WinUSB** as the driver and press **Replace Driver** (or **Install Driver**).

WinUSB is Windows' own signed driver, so Memory integrity (Core isolation) can stay on; Hauppauge's driver is refused
under it on some PCs, which is why this program exists. To go back, uninstall the device in Device Manager with its
driver deleted and plug it in again.

## Running it

```sh
dotnet build src/ShackLinkTvTuner -c Release        # needs ..\ShackLink (ShackLinkTvTuner.Protocol, MIT) beside it
ShackLinkTvTuner --list                             # the supported tuners Windows lists, and whether each can be driven
ShackLinkTvTuner --probe [--trace]                  # the bridge brought up, the demodulator and tuner identified
ShackLinkTvTuner --tune 27 --seconds 10 [--out x.ts]   # a channel: its lock and levels a line a second, its stream counted
ShackLinkTvTuner --tune 27 --offset -20 --registers # ... the tuner 20 kHz off the channel, and a second line a second of
                                                    #     the demodulator's registers Linux names but never reads
ShackLinkTvTuner --scan [2,36]                      # every channel: the RF level, and whether 8-VSB locks
ShackLinkTvTuner --locktest 27 [--times 8] [--raw] [--verbose]   # the channel tuned from the one below it again and
                                                    #     again, each timed to lock; --raw without the reset below
ShackLinkTvTuner --selfcheck                        # the reset's rules against a simulated chip and PC, no tuner
ShackLinkTvTuner --serve --connect 127.0.0.1:<port> --token <t> [--parent <pid>] [--device <instance id>]
                                                    # one client's tuner: how a program drives it, never typed
dotnet run --project tests/TunerClientTest -- 27    # the client library against this program and a real tuner
```

A client (`ShackLinkTvTuner.Protocol`'s `TunerSession`) listens on a loopback port and starts the program with
`--serve`, which connects back, proves the token and serves one session: `open`, `tune`, `probe`, `status` and `stop`
as requests; the stream as `Ts` frames; `status` a second, `retune`, `break` and `closing` as events. It exits when the
connection or its parent process goes. It logs to `%TEMP%\ShackLinkTvTuner.log`.

## What the status says, and what was measured to say it

Each `status` carries the Si2157's RF level, and from the LGDT3306A its lock stages, its SNR after the equalizer, its
packet error count and the carrier's offset. It also carries the re-acquisitions since the tune (the lock lost, as the
status reads see it, or a reset made for a stall, below), and the packet, error-flagged packet and break counts off the
stream.

**The carrier offset's scale is measured, not Linux's**, which reads the register only in a dump and gives no scale. It
was measured on the HVR-955Q, 2026-12-06, on RF 27 at -73 dBm, with `--tune 27 --offset k --registers`. The tuner was
set k kHz off the channel for k = -50, -20, 0, +20 and +50, and every point locked. The register fell 16.412 counts per
kHz the tuner rose, in a straight line to within half a count: **60.93 Hz a count**, positive when the carrier is above
where the tuner put it. At k = 0 it read +8.07 kHz, which is the station's offset and the stick's crystal together; only
RF 27 locks here, so a second channel could not part them. At k = -100 and +100 kHz it read 5131 counts (312.6 kHz) off
the line: the chip's acquisition stepped and the register kept only the remainder. So beyond 60 kHz it is not stated.

**Read and found useless** (the same runs, so they stay unread): `TPCORREC` (0x00F5) stayed 0 while thousands of
packets a second came out error-flagged. `CONSTI`/`CONSTQ` (0x00EE/0x00EF), read 3000 times as pairs, gave one smooth
hump on each axis, not 8-VSB's eight levels, at 6 ms a pair over I2C. `SAMFREQOFFSET` (0x00A1-0x00A3) never moved. The
`VBBER`, `VABER` and `BMSE` values moved, but nothing here says over what window or to what scale.

## A stalled acquisition, and the reset that clears it

**The LGDT3306A sometimes stalls after a tune**, and Linux's driver never resets it (its `read_status` only reads; a
Linux application retunes after a timeout of its own). Measured on the HVR-955Q, 2026-12-06, RF 27 at -73 dBm on an
indoor antenna, with `--locktest 27`. A tune is 311 ms of I2C, and a good acquisition is reported 0.43 s after it. A
stalled one sits for 10 s and more, mostly with field sync, an SNR of 20.5 dB (higher than the 18 dB it locks at) and the
packet error count pinned at 255, now and then with no field sync for 9 s. Stalls come in spells of a minute or two: 5 of
6 tunes stalled in one, 0 of 10 in the next. The equaliser's flags (Linux's `pre_monitoring`) and the carrier offset read
the same stalled as locked, and the tune sequence is Linux's step for step, so nothing here explains it.

**A soft reset clears it**, which `Reacquire.cs` makes from the status read every client gets: once the chip has a
signal good enough to lock (field sync at 15 dB or more, Linux's own threshold, or a signal with no field sync) and has
not locked for 1.5 s and two complete reads since the tune or the last reset finished. Each reset doubles the next wait,
up to 8 s. In alternating runs, 2 of 12 tunes without it stayed unlocked past 10 s; with it 16 of 16 locked, none later
than 3.1 s, each stall cleared by its first reset; then 10 of 10 (6.4 s the slowest, two resets) and 8 of 8 through the
server (3.1 s).

**It cannot loop, on any PC or any signal.** The clock starts when the tune or reset FINISHED and also needs two complete
reads, so a slower PC only gives the chip longer. At most four resets are made (1.5, 3, 6 and 8 s of trying), and only a
minute of lock held without a break refills them, so a signal that comes and goes draws no more. A channel that syncs
below 15 dB streams packets with errors and never locks: it is weak, not stalled, and is never reset, so its stream gets
no breaks it did not have. No signal never resets. `--selfcheck` shows each of these against a simulated chip, with reads
of 0.05 to 5 s.

## Licence

GPL-2.0-or-later, `LICENSE`. The client library, `ShackLinkTvTuner.Protocol`, is ShackLink's and MIT: a program that
uses this one talks to it as a separate program and is not a work based on it.
