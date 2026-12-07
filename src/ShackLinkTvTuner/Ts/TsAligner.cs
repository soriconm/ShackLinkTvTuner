// ShackLinkTvTuner - Copyright (C) 2026 Sorin Marghitoiu - GPL-2.0-or-later (LICENSE)
namespace ShackLinkTvTuner.Ts;

/// <summary>
/// A byte stream cut into whole 188-byte MPEG transport packets, whatever the USB transfers' sizes: in sync once three
/// sync bytes (0x47) stand 188 bytes apart, out of sync (and a loss said) when one is missing where a packet should start.
/// Each transfer is appended to what the last one left and every whole packet is handed on; the remainder waits.
/// Not thread-safe: one reader thread feeds it.
/// </summary>
internal sealed class TsAligner
{
    internal const int PacketSize = 188;
    private const byte Sync = 0x47;
    private const int Confirm = 3;

    private byte[] _buf = new byte[256 * 1024];
    private int _len;
    private bool _locked;

    /// <summary>Whole packets, in order: (buffer, offset of the packet). The buffer is valid only during the call.</summary>
    internal Action<byte[], int>? Packet;

    /// <summary>The stream lost its packet alignment here (bytes were dropped or arrived damaged).</summary>
    internal Action? Lost;

    internal long Packets, Skipped, Losses;

    internal bool Locked => _locked;

    /// <summary>Forget what is held (a retune: the bytes before it are another channel's).</summary>
    internal void Reset()
    {
        _len = 0;
        _locked = false;
    }

    internal void Push(byte[] data, int count)
    {
        if (_len + count > _buf.Length)
        {
            Array.Resize(ref _buf, Math.Max(_buf.Length * 2, _len + count));
        }
        Buffer.BlockCopy(data, 0, _buf, _len, count);
        _len += count;
        int used = Drain();
        if (used > 0)
        {
            Buffer.BlockCopy(_buf, used, _buf, 0, _len - used);
            _len -= used;
        }
    }

    /// <summary>Emits every whole packet it can judge; returns how many bytes it is done with.</summary>
    private int Drain()
    {
        int i = 0;
        while (_len - i >= PacketSize)
        {
            if (_locked)
            {
                if (_buf[i] == Sync)
                {
                    Packets++;
                    Packet?.Invoke(_buf, i);
                    i += PacketSize;
                    continue;
                }
                _locked = false;
                Losses++;
                Lost?.Invoke();
            }
            // hunting: a sync byte with Confirm-1 more after it, 188 apart
            if (_len - i < PacketSize * Confirm)
            {
                break;
            }
            bool ok = true;
            for (int k = 0; k < Confirm && ok; k++)
            {
                ok = _buf[i + k * PacketSize] == Sync;
            }
            if (ok)
            {
                _locked = true;
                continue;
            }
            i++;
            Skipped++;
        }
        return i;
    }
}
