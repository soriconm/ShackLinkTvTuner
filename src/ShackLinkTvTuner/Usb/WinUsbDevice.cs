// ShackLinkTvTuner - Copyright (C) 2026 Sorin Marghitoiu - GPL-2.0-or-later (LICENSE)
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using static ShackLinkTvTuner.Usb.WinUsbNative;

namespace ShackLinkTvTuner.Usb;

/// <summary>A USB transfer that failed, with the Win32 error WinUSB gave and what was being done.</summary>
internal sealed class UsbException : Exception
{
    internal UsbException(string what, int error) : base(what + ": " + new Win32Exception(error).Message + " (" + error + ")")
    {
        Error = error;
    }

    internal int Error { get; }
}

/// <summary>
/// One WinUSB-bound function, opened: its first interface (the one WinUSB was bound to; with an interface association,
/// the association's first) and the others by their index after it, control transfers on endpoint 0, and a bulk reader.
/// Control transfers are serialised here: the chip drivers above call from more than one thread.
/// </summary>
internal sealed unsafe class WinUsbDevice : IDisposable
{
    internal const byte RecipientDevice = 0, RecipientInterface = 1;
    internal const byte TypeStandard = 0x00, TypeVendor = 0x40;
    internal const byte DirIn = 0x80, DirOut = 0x00;

    private readonly SafeFileHandle _file;
    private readonly IntPtr _first;
    private readonly Dictionary<int, IntPtr> _associated = new();
    private readonly object _control = new();
    private bool _disposed;

    private WinUsbDevice(SafeFileHandle file, IntPtr first)
    {
        _file = file;
        _first = first;
    }

    internal string Path { get; private init; } = "";

    internal static WinUsbDevice Open(string path)
    {
        SafeFileHandle f = CreateFile(path, GenericRead | GenericWrite, FileShareRead | FileShareWrite, IntPtr.Zero, OpenExisting,
            FileAttributeNormal | FileFlagOverlapped, IntPtr.Zero);
        if (f.IsInvalid)
        {
            int e = Marshal.GetLastWin32Error();
            throw new UsbException(e == ErrorAccessDenied ? "the tuner is open in another program" : "the tuner could not be opened", e);
        }
        if (!WinUsb_Initialize(f, out IntPtr h))
        {
            int e = Marshal.GetLastWin32Error();
            f.Dispose();
            throw new UsbException("WinUSB would not take the tuner", e);
        }
        var d = new WinUsbDevice(f, h) { Path = path };
        uint timeout = 1000;
        WinUsb_SetPipePolicy(h, 0, PipeTransferTimeout, 4, &timeout);
        return d;
    }

    /// <summary>The interface <paramref name="index"/> places after the first (0 = the second interface of the
    /// function), or the first for -1.</summary>
    internal IntPtr Interface(int index)
    {
        if (index < 0)
        {
            return _first;
        }
        lock (_associated)
        {
            if (_associated.TryGetValue(index, out IntPtr h))
            {
                return h;
            }
            if (!WinUsb_GetAssociatedInterface(_first, (byte)index, out h))
            {
                throw new UsbException("interface " + (index + 1) + " after the first could not be opened", Marshal.GetLastWin32Error());
            }
            _associated[index] = h;
            return h;
        }
    }

    /// <summary>A control transfer from the device: the bytes read.</summary>
    internal int ControlIn(byte type, byte request, ushort value, ushort index, Span<byte> data)
    {
        lock (_control)
        {
            var setup = new SetupPacket { RequestType = (byte)(DirIn | type), Request = request, Value = value, Index = index, Length = (ushort)data.Length };
            fixed (byte* p = data)
            {
                if (!WinUsb_ControlTransfer(_first, setup, p, (uint)data.Length, out uint got, IntPtr.Zero))
                {
                    throw new UsbException(string.Format("control in {0:X2}/{1:X2} value {2:X4} index {3:X4}", setup.RequestType, request, value, index), Marshal.GetLastWin32Error());
                }
                return (int)got;
            }
        }
    }

    /// <summary>A control transfer to the device.</summary>
    internal void ControlOut(byte type, byte request, ushort value, ushort index, ReadOnlySpan<byte> data)
    {
        lock (_control)
        {
            var setup = new SetupPacket { RequestType = (byte)(DirOut | type), Request = request, Value = value, Index = index, Length = (ushort)data.Length };
            fixed (byte* p = data)
            {
                if (!WinUsb_ControlTransfer(_first, setup, p, (uint)data.Length, out _, IntPtr.Zero))
                {
                    throw new UsbException(string.Format("control out {0:X2}/{1:X2} value {2:X4} index {3:X4}", setup.RequestType, request, value, index), Marshal.GetLastWin32Error());
                }
            }
        }
    }

    /// <summary>The configuration descriptor, whole.</summary>
    internal byte[] ConfigurationDescriptor()
    {
        byte* head = stackalloc byte[9];
        if (!WinUsb_GetDescriptor(_first, 2, 0, 0, head, 9, out uint got) || got < 4)
        {
            throw new UsbException("the configuration descriptor could not be read", Marshal.GetLastWin32Error());
        }
        int total = head[2] | head[3] << 8;
        var all = new byte[total];
        fixed (byte* p = all)
        {
            if (!WinUsb_GetDescriptor(_first, 2, 0, 0, p, (uint)total, out got))
            {
                throw new UsbException("the configuration descriptor could not be read", Marshal.GetLastWin32Error());
            }
        }
        return all;
    }

    /// <summary>Selects alternate setting <paramref name="alt"/> on the interface <paramref name="index"/> places after the
    /// first (-1 the first).</summary>
    internal void SetAlternate(int index, byte alt)
    {
        if (!WinUsb_SetCurrentAlternateSetting(Interface(index), alt))
        {
            throw new UsbException("alternate setting " + alt + " could not be selected", Marshal.GetLastWin32Error());
        }
    }

    /// <summary>Clears a halt on pipe <paramref name="pipe"/> of the interface <paramref name="index"/> places after the
    /// first, and its data toggle (CLEAR_FEATURE ENDPOINT_HALT, as usb_clear_halt).</summary>
    internal void ClearHalt(int index, byte pipe)
    {
        if (!WinUsb_ResetPipe(Interface(index), pipe))
        {
            throw new UsbException("the halt on pipe " + pipe.ToString("X2") + " could not be cleared", Marshal.GetLastWin32Error());
        }
    }

    /// <summary>Starts reading bulk pipe <paramref name="pipe"/> of the interface <paramref name="index"/> places after the
    /// first: <paramref name="inFlight"/> requests of <paramref name="size"/> bytes always outstanding, each completed one handed
    /// to <paramref name="data"/> on the reader's thread, in order.</summary>
    internal BulkReader ReadBulk(int index, byte pipe, int size, int inFlight, Action<byte[], int> data, Action<Exception> failed) =>
        new BulkReader(Interface(index), pipe, size, inFlight, data, failed);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        lock (_associated)
        {
            foreach (IntPtr h in _associated.Values)
            {
                WinUsb_Free(h);
            }
            _associated.Clear();
        }
        WinUsb_Free(_first);
        _file.Dispose();
    }
}

/// <summary>A bulk IN pipe kept busy: a ring of overlapped reads, each re-issued as soon as its data is handed on.</summary>
internal sealed unsafe class BulkReader : IDisposable
{
    private readonly IntPtr _iface;
    private readonly byte _pipe;
    private readonly int _size;
    private readonly byte*[] _buffers;
    private readonly NativeOverlapped*[] _ov;
    private readonly bool[] _pending;
    private readonly Thread _thread;
    private readonly Action<byte[], int> _data;
    private readonly Action<Exception> _failed;
    private volatile bool _stop;

    internal long Bytes, Reads, ZeroReads;

    internal BulkReader(IntPtr iface, byte pipe, int size, int inFlight, Action<byte[], int> data, Action<Exception> failed)
    {
        _iface = iface;
        _pipe = pipe;
        _size = size;
        _data = data;
        _failed = failed;
        _buffers = new byte*[inFlight];
        _ov = new NativeOverlapped*[inFlight];
        _pending = new bool[inFlight];
        uint timeout = 0;
        WinUsb_SetPipePolicy(iface, pipe, PipeTransferTimeout, 4, &timeout);
        byte raw = 1;
        WinUsb_SetPipePolicy(iface, pipe, RawIo, 1, &raw);
        for (int i = 0; i < inFlight; i++)
        {
            _buffers[i] = (byte*)NativeMemory.AlignedAlloc((nuint)size, 4096);
            _ov[i] = (NativeOverlapped*)NativeMemory.AllocZeroed((nuint)sizeof(NativeOverlapped));
            _ov[i]->EventHandle = CreateEvent(IntPtr.Zero, true, false, IntPtr.Zero);
        }
        _thread = new Thread(Run) { IsBackground = true, Name = "tuner bulk " + pipe.ToString("X2"), Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    private void Issue(int i)
    {
        NativeOverlapped* o = _ov[i];
        IntPtr ev = o->EventHandle;
        ResetEvent(ev);
        *o = default;
        o->EventHandle = ev;
        _pending[i] = true;
        if (!WinUsb_ReadPipe(_iface, _pipe, _buffers[i], (uint)_size, null, o))
        {
            int e = Marshal.GetLastWin32Error();
            if (e != ErrorIoPending)
            {
                _pending[i] = false;
                throw new UsbException("a bulk read could not be started on pipe " + _pipe.ToString("X2"), e);
            }
        }
    }

    private void Run()
    {
        try
        {
            for (int i = 0; i < _ov.Length; i++)
            {
                Issue(i);
            }
            for (int i = 0; !_stop; i = (i + 1) % _ov.Length)
            {
                bool ok = WinUsb_GetOverlappedResult(_iface, _ov[i], out uint got, true);
                _pending[i] = false;
                if (!ok)
                {
                    int e = Marshal.GetLastWin32Error();
                    if (_stop || e == ErrorOperationAborted)
                    {
                        break;
                    }
                    throw new UsbException("a bulk read failed on pipe " + _pipe.ToString("X2"), e);
                }
                Reads++;
                if (got == 0)
                {
                    ZeroReads++;
                }
                else
                {
                    Bytes += got;
                    var copy = new byte[got];
                    new ReadOnlySpan<byte>(_buffers[i], (int)got).CopyTo(copy);
                    _data(copy, (int)got);
                }
                if (!_stop)
                {
                    Issue(i);
                }
            }
        }
        catch (Exception ex)
        {
            if (!_stop)
            {
                _failed(ex);
            }
        }
    }

    public void Dispose()
    {
        _stop = true;
        WinUsb_AbortPipe(_iface, _pipe);
        _thread.Join(3000);
        for (int i = 0; i < _ov.Length; i++)
        {
            // wait out any read the abort is still cancelling before its buffer goes
            if (_pending[i])
            {
                WinUsb_GetOverlappedResult(_iface, _ov[i], out _, true);
            }
            CloseHandle(_ov[i]->EventHandle);
            NativeMemory.Free(_ov[i]);
            NativeMemory.AlignedFree(_buffers[i]);
        }
    }
}
