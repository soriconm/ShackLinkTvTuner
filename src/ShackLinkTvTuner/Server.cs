// ShackLinkTvTuner - Copyright (C) 2026 Sorin Marghitoiu - GPL-2.0-or-later (LICENSE)
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using ShackLinkTvTuner.Chips;
using ShackLinkTvTuner.Ts;
using ShackLinkTvTuner.Usb;
using ShackLinkTvTuner.Wire;

namespace ShackLinkTvTuner;

/// <summary>
/// <c>--serve</c>: one client, one tuner. The sidecar connects back to the client that started it, proves itself with the
/// token it was given, and serves requests until the connection closes or the client's process ends; then the chips go to
/// sleep and the process ends. Every frame out goes through one writer queue, so a retune event lands before the first
/// packet of the new channel; a client that falls 16 MB behind loses the queue whole and is told so, and the USB reads
/// never wait on it.
/// </summary>
internal sealed class Server : IDisposable
{
    private const int QueueLimit = 16 << 20;

    private readonly NetworkStream _net;
    private readonly TcpClient _client;
    private readonly BlockingCollection<byte[]> _out = new(new ConcurrentQueue<byte[]>());
    private readonly object _chips = new();
    private readonly TsAligner _aligner = new();
    private readonly Action<string> _log;
    private long _queued;
    private Tuner? _tuner;
    private volatile bool _streaming;
    private volatile bool _ending;
    private long _freq;
    private TunerModulation _mod;
    private bool _tuned;
    private long _packets, _tei, _breaks;
    private byte[] _batch = new byte[64 * 1024];
    private int _batchLen;

    private Server(TcpClient client, Action<string> log)
    {
        _client = client;
        _net = client.GetStream();
        _log = log;
        _aligner.Packet = (b, off) =>
        {
            if ((b[off + 1] & 0x80) != 0)
            {
                _tei++;
            }
            _packets++;
            if (_batchLen + TsAligner.PacketSize > _batch.Length)
            {
                Array.Resize(ref _batch, _batch.Length * 2);
            }
            Buffer.BlockCopy(b, off, _batch, _batchLen, TsAligner.PacketSize);
            _batchLen += TsAligner.PacketSize;
        };
        _aligner.Lost = () =>
        {
            _breaks++;
            Event(new Fields().Set("kind", Protocol.EventBreak).Set("why", "the stream lost its packet alignment"));
        };
    }

    internal static int Run(string[] args)
    {
        string connect = Program.Arg(args, "--connect", "");
        string token = Program.Arg(args, "--token", "");
        int parent = int.Parse(Program.Arg(args, "--parent", "0"), System.Globalization.CultureInfo.InvariantCulture);
        string? device = Program.Arg(args, "--device", "") is { Length: > 0 } d ? d : null;
        int colon = connect.LastIndexOf(':');
        if (colon < 0 || token.Length == 0)
        {
            Console.Error.WriteLine("--serve needs --connect host:port and --token");
            return 2;
        }
        string logPath = Path.Combine(Path.GetTempPath(), "ShackLinkTvTuner.log");
        using var log = new StreamWriter(new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.Read)) { AutoFlush = true };
        void Log(string s)
        {
            lock (log)
            {
                log.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {s}");
            }
        }
        var client = new TcpClient { NoDelay = true, SendBufferSize = 1 << 20 };
        client.Connect(connect.Substring(0, colon), int.Parse(connect.Substring(colon + 1), System.Globalization.CultureInfo.InvariantCulture));
        using var server = new Server(client, Log);
        return server.Serve(token, parent, device);
    }

    private int Serve(string token, int parent, string? device)
    {
        var writer = new Thread(Write) { IsBackground = true, Name = "tuner writer" };
        writer.Start();
        Send(FrameType.Hello, 0, new Fields().Set("token", token).Set("version", Protocol.Version).Set("pid", Environment.ProcessId));
        if (parent > 0)
        {
            new Thread(() => WatchParent(parent)) { IsBackground = true, Name = "parent watch" }.Start();
        }
        new Thread(StatusLoop) { IsBackground = true, Name = "tuner status" }.Start();
        string why = "the client closed the connection";
        try
        {
            while (!_ending)
            {
                Frame? f = FrameIo.Read(_net);
                if (f == null)
                {
                    break;
                }
                if (f.Type != FrameType.Request)
                {
                    throw new ProtocolException("a " + f.Type + " frame from the client");
                }
                Handle(f.Tag, f.Fields, device);
            }
        }
        catch (Exception ex) when (ex is IOException or ProtocolException or ObjectDisposedException or SocketException)
        {
            why = ex.Message;
        }
        _ending = true;
        _log("ending: " + why);
        lock (_chips)
        {
            _tuner?.Dispose();
            _tuner = null;
        }
        _out.CompleteAdding();
        writer.Join(2000);
        return 0;
    }

    private void Handle(uint tag, Fields req, string? device)
    {
        string op = req.Get("op", "");
        _log("request " + req);
        try
        {
            Fields reply;
            lock (_chips)
            {
                reply = op switch
                {
                    Protocol.OpOpen => Open(device),
                    Protocol.OpTune => TuneAndStream(req),
                    Protocol.OpProbe => Probe(req),
                    Protocol.OpStatus => StatusNow().ToFields(new Fields()),
                    Protocol.OpStop => Stop(),
                    _ => throw new InvalidOperationException("no such request: " + op),
                };
            }
            Send(FrameType.Reply, tag, reply);
        }
        catch (Exception ex) when (ex is not ProtocolException)
        {
            _log("refused " + op + ": " + ex.Message);
            Send(FrameType.Error, tag, new Fields().Set("why", ex.Message));
            if (ex is UsbException or I2cException && _tuner != null && TunerGone())
            {
                Event(new Fields().Set("kind", "closing").Set("why", "the tuner was unplugged"));
                _ending = true;
                _client.Close();
            }
        }
    }

    private bool TunerGone() => !ShackLinkTvTuner.Usb.TunerDiscovery.List().Any(d => d.InstanceId == _tuner!.Device.InstanceId && d.Usable);

    private Fields Open(string? device)
    {
        if (_tuner == null)
        {
            var t = Tuner.Open(Tuner.Find(device));
            try
            {
                t.Start(_log);
            }
            catch
            {
                t.Dispose();
                throw;
            }
            _tuner = t;
        }
        return _tuner.Info().ToFields(new Fields());
    }

    private Tuner Need() => _tuner ?? throw new InvalidOperationException("the tuner is not open");

    private (long Hz, TunerModulation Mod) Channel(Fields req)
    {
        long hz = req.GetLong("freq");
        Tuner t = Need();
        if (hz < t.Device.Board.MinHz || hz > t.Device.Board.MaxHz)
        {
            throw new InvalidOperationException($"{hz / 1e6:0.###} MHz is outside the tuner's {t.Device.Board.MinHz / 1e6:0} to {t.Device.Board.MaxHz / 1e6:0} MHz");
        }
        return (hz, req.Get("mod") == Protocol.QamB ? TunerModulation.QamB : TunerModulation.Vsb8);
    }

    private Fields TuneAndStream(Fields req)
    {
        Tuner t = Need();
        (long hz, TunerModulation mod) = Channel(req);
        _streaming = false;
        t.StopStream();
        t.Tune(hz, mod == TunerModulation.Vsb8);
        _freq = hz;
        _mod = mod;
        _tuned = true;
        _packets = _tei = _breaks = 0;
        _aligner.Reset();
        _batchLen = 0;
        Event(new Fields().Set("kind", Protocol.EventRetune).Set("freq", hz).Set("mod", mod == TunerModulation.QamB ? Protocol.QamB : Protocol.Vsb8));
        t.StartStream(OnUsb, ex =>
        {
            _breaks++;
            Event(new Fields().Set("kind", Protocol.EventBreak).Set("why", "the stream failed: " + ex.Message));
        });
        _streaming = true;
        return new Fields().Set("freq", hz);
    }

    private Fields Probe(Fields req)
    {
        Tuner t = Need();
        (long hz, TunerModulation mod) = Channel(req);
        int ms = Math.Clamp(req.GetInt("ms", 1500), 100, 10000);
        _streaming = false;
        t.StopStream();
        t.Tune(hz, mod == TunerModulation.Vsb8);
        _freq = hz;
        _mod = mod;
        _tuned = true;
        var clock = Stopwatch.StartNew();
        TunerStatus s;
        do
        {
            s = StatusNow();
        }
        while (!s.Lock && clock.ElapsedMilliseconds < ms);
        return s.ToFields(new Fields());
    }

    private Fields Stop()
    {
        _streaming = false;
        _tuned = false;
        _tuner?.Sleep();
        return new Fields();
    }

    /// <summary>Linux's read_status (its equaliser adapting: measured necessary on RF 27) and the tuner's RF level.</summary>
    private TunerStatus StatusNow()
    {
        var s = new TunerStatus { FrequencyHz = _freq, Modulation = _mod, Tuned = _tuned, RfDbm = double.NaN, SnrDb = double.NaN };
        if (_tuner == null || !_tuned)
        {
            return s;
        }
        DemodStatus d = _tuner.Status(_log);
        s.RfDbm = _tuner.Tuner2157.Rssi();
        s.Signal = d.Signal;
        s.Sync = d.Sync;
        s.Lock = d.Lock;
        s.SnrDb = d.SnrDb;
        s.CarrierOffsetHz = d.CarrierOffsetHz;
        s.Reacquisitions = _tuner.Reacquisitions;
        s.PacketErrors = d.PacketErrors;
        s.Packets = Interlocked.Read(ref _packets);
        s.ErrorPackets = Interlocked.Read(ref _tei);
        s.Breaks = Interlocked.Read(ref _breaks);
        s.UsbBytes = _tuner.Reader?.Bytes ?? 0;
        return s;
    }

    private void StatusLoop()
    {
        var clock = Stopwatch.StartNew();
        long next = 1000;
        while (!_ending)
        {
            Thread.Sleep(50);
            if (!_streaming || clock.ElapsedMilliseconds < next)
            {
                continue;
            }
            next = clock.ElapsedMilliseconds + 1000;
            try
            {
                TunerStatus s;
                lock (_chips)
                {
                    if (!_streaming)
                    {
                        continue;
                    }
                    s = StatusNow();
                }
                Event(s.ToFields(new Fields().Set("kind", Protocol.EventStatus)));
            }
            catch (Exception ex)
            {
                _log("status failed: " + ex.Message);
            }
        }
    }

    /// <summary>One USB read: whole packets out of it, as one frame.</summary>
    private void OnUsb(byte[] data, int count)
    {
        if (!_streaming)
        {
            return;
        }
        _batchLen = 0;
        _aligner.Push(data, count);
        if (_batchLen > 0)
        {
            Send(FrameType.Ts, 0, _batch, _batchLen);
        }
    }

    private void Event(Fields f) => Send(FrameType.Event, 0, f);

    private void Send(FrameType type, uint tag, Fields f)
    {
        byte[] p = f.ToBytes();
        Send(type, tag, p, p.Length);
    }

    private void Send(FrameType type, uint tag, byte[] payload, int count)
    {
        if (_out.IsAddingCompleted)
        {
            return;
        }
        if (type == FrameType.Ts && Interlocked.Read(ref _queued) + count > QueueLimit)
        {
            // the client is not keeping up: drop what is queued, never wait on it
            int dropped = 0;
            while (_out.TryTake(out byte[]? old))
            {
                Interlocked.Add(ref _queued, -old.Length);
                dropped++;
            }
            _breaks++;
            Event(new Fields().Set("kind", Protocol.EventBreak).Set("why", "the client fell 16 MB behind; " + dropped + " frames dropped"));
        }
        var frame = new byte[FrameHeader.Size + count];
        new FrameHeader(type, count, tag).Write(frame, 0);
        Buffer.BlockCopy(payload, 0, frame, FrameHeader.Size, count);
        Interlocked.Add(ref _queued, frame.Length);
        try
        {
            _out.Add(frame);
        }
        catch (InvalidOperationException)
        {
            // completed while ending
        }
    }

    private void Write()
    {
        try
        {
            foreach (byte[] frame in _out.GetConsumingEnumerable())
            {
                Interlocked.Add(ref _queued, -frame.Length);
                _net.Write(frame, 0, frame.Length);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException)
        {
            _ending = true;
        }
    }

    private void WatchParent(int pid)
    {
        while (!_ending)
        {
            Thread.Sleep(500);
            bool alive;
            try
            {
                using Process p = Process.GetProcessById(pid);
                alive = !p.HasExited;
            }
            catch (ArgumentException)
            {
                alive = false;
            }
            if (!alive)
            {
                _log("the client's process ended");
                _ending = true;
                try
                {
                    _client.Close();
                }
                catch (Exception)
                {
                }
            }
        }
    }

    public void Dispose()
    {
        _client.Dispose();
        _out.Dispose();
    }
}
