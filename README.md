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
`Server.cs` is the protocol's server.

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
ShackLinkTvTuner --scan [2,36]                      # every channel: the RF level, and whether 8-VSB locks
ShackLinkTvTuner --serve --connect 127.0.0.1:<port> --token <t> [--parent <pid>] [--device <instance id>]
                                                    # one client's tuner: how a program drives it, never typed
dotnet run --project tests/TunerClientTest -- 27    # the client library against this program and a real tuner
```

A client (`ShackLinkTvTuner.Protocol`'s `TunerSession`) listens on a loopback port and starts the program with
`--serve`, which connects back, proves the token and serves one session: `open`, `tune`, `probe`, `status` and `stop`
as requests; the stream as `Ts` frames; `status` a second, `retune`, `break` and `closing` as events. It exits when the
connection or its parent process goes. It logs to `%TEMP%\ShackLinkTvTuner.log`.

## Licence

GPL-2.0-or-later, `LICENSE`. The client library, `ShackLinkTvTuner.Protocol`, is ShackLink's and MIT: a program that
uses this one talks to it as a separate program and is not a work based on it.
