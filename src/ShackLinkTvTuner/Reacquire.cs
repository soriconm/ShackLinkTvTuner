// ShackLinkTvTuner - Copyright (C) 2026 Sorin Marghitoiu - GPL-2.0-or-later (LICENSE)
using ShackLinkTvTuner.Chips;

namespace ShackLinkTvTuner;

/// <summary>
/// When the demodulator has a signal good enough to lock and no lock, it is soft-reset to acquire again, on a clock a slow
/// PC can only lengthen and within a budget nothing can refill quickly. Linux never does this (its read_status only reads);
/// its applications retune after a timeout of their own.
/// <para>
/// MEASURED on the HVR-955Q, 2026-12-06, RF 27 at -73 dBm on an indoor antenna (<c>--locktest 27</c>): a tune is 311 ms
/// of I2C, and a good acquisition is reported 0.43 s after it, the first status read included. A bad one sits for 10 s and
/// more, in spells of a minute or two (5 of 6 tunes stalled in one spell, 0 of 10 in the next), mostly with field sync, an
/// SNR of 20.5 dB and the packet error count pinned at 255, now and then with no field sync for 9 s; the equaliser's flags
/// the same as when it locks, the carrier offset the same. Without this, 2 of 12 tunes in alternating runs stayed unlocked
/// past 10 s; with it, 16 of 16 locked, none later than 3.1 s, every stall cleared by its first reset.
/// </para>
/// <para>
/// It cannot loop, on any PC or any signal:
/// the clock starts when the tune or the last reset FINISHED, so the tune's own I2C is never counted, and a reset needs
/// <see cref="FirstMs"/> (3.5 times the 0.43 s measured) AND <see cref="MinReads"/> complete status reads since, each of
/// which saw a stall, so a slower PC (slower reads) only gives the chip longer; each reset doubles the next wait up to
/// <see cref="MaxMs"/>, so an acquisition that takes up to 8 s always completes; at most <see cref="Budget"/> resets are
/// made (1.5 + 3 + 6 + 8 s of trying), and the budget is refilled only by <see cref="RefillMs"/> of lock held without a
/// break, so a signal that comes and goes cannot draw resets from it faster than four a minute and more; no signal never
/// resets; and a channel that syncs below Linux's 15 dB, which streams packets with errors and never locks, is a weak
/// channel and not a stall, and is never reset at all. <c>--selfcheck</c> runs it against a simulated chip and PC.
/// </para>
/// </summary>
internal sealed class Reacquire
{
    internal const long FirstMs = 1500;
    internal const long MaxMs = 8000;
    internal const int MinReads = 2;
    internal const int Budget = 4;
    internal const long RefillMs = 60_000;
    internal const double LockSnrDb = 15.0; // Linux's lock threshold (lgdt3306a_vsb_lock_poll)

    private long _since;
    private long _interval = FirstMs;
    private int _reads;
    private bool _wasLocked;
    private long _lockedSince = -1;
    private int _left = Budget;

    /// <summary>Times since the tune the demodulator acquired again: its lock lost, or a soft reset this made.</summary>
    internal long Count { get; private set; }

    /// <summary>Soft resets made since the tune.</summary>
    internal int Resets { get; private set; }

    /// <summary>A tune finished at <paramref name="nowMs"/>: everything starts again, the budget full.</summary>
    internal void Tuned(long nowMs)
    {
        _since = nowMs;
        _interval = FirstMs;
        _reads = 0;
        _wasLocked = false;
        _lockedSince = -1;
        _left = Budget;
        Count = 0;
        Resets = 0;
    }

    /// <summary>A reset finished at <paramref name="nowMs"/>: the next wait starts from there.</summary>
    internal void ResetDone(long nowMs) => _since = nowMs;

    /// <summary>After a complete status read ending at <paramref name="nowMs"/>: whether to soft-reset the demodulator now.</summary>
    internal bool After(bool signal, bool sync, double snrDb, bool locked, long nowMs)
    {
        if (locked)
        {
            if (!_wasLocked)
            {
                _lockedSince = nowMs;
            }
            else if (nowMs - _lockedSince >= RefillMs)
            {
                _left = Budget;
            }
            _wasLocked = true;
            _since = nowMs;
            _interval = FirstMs;
            _reads = 0;
            return false;
        }
        if (_wasLocked)
        {
            // the lock lost: one acquisition again, and the full wait before any reset
            _wasLocked = false;
            Count++;
            _since = nowMs;
            _reads = 0;
            return false;
        }
        bool stalled = signal && (!sync || snrDb >= LockSnrDb);
        if (!stalled)
        {
            // nothing to acquire, or a weak channel streaming with errors: the clock waits
            _since = nowMs;
            _reads = 0;
            return false;
        }
        _reads++;
        if (_left == 0 || _reads < MinReads || nowMs - _since < _interval)
        {
            return false;
        }
        _reads = 0;
        _interval = Math.Min(_interval * 2, MaxMs);
        _left--;
        Count++;
        Resets++;
        return true;
    }

    internal bool After(DemodStatus st, long nowMs) => After(st.Signal, st.Sync, st.SnrDb, st.Lock, nowMs);
}
