// ShackLinkTvTuner - Copyright (C) 2026 Sorin Marghitoiu - GPL-2.0-or-later (LICENSE)
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace ShackLinkTvTuner.Usb;

/// <summary>winusb.dll, cfgmgr32.dll, setupapi.dll and kernel32.dll, as the Windows SDK declares them (winusb.h,
/// winusbio.h, cfgmgr32.h, setupapi.h). Nothing here decides anything.</summary>
internal static unsafe class WinUsbNative
{
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    internal struct SetupPacket
    {
        public byte RequestType;
        public byte Request;
        public ushort Value;
        public ushort Index;
        public ushort Length;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PipeInformation
    {
        public int PipeType;          // USBD_PIPE_TYPE: 0 control, 1 isochronous, 2 bulk, 3 interrupt
        public byte PipeId;
        public ushort MaximumPacketSize;
        public byte Interval;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    internal struct InterfaceDescriptor
    {
        public byte Length, DescriptorType, InterfaceNumber, AlternateSetting, NumEndpoints, InterfaceClass, InterfaceSubClass, InterfaceProtocol, Interface;
    }

    // winusbio.h policy types
    internal const uint ShortPacketTerminate = 0x01, AutoClearStall = 0x02, PipeTransferTimeout = 0x03, IgnoreShortPackets = 0x04,
        AllowPartialReads = 0x05, AutoFlush = 0x06, RawIo = 0x07, MaximumTransferSize = 0x08;

    [DllImport("winusb.dll", SetLastError = true)]
    internal static extern bool WinUsb_Initialize(SafeFileHandle deviceHandle, out IntPtr interfaceHandle);

    [DllImport("winusb.dll", SetLastError = true)]
    internal static extern bool WinUsb_Free(IntPtr interfaceHandle);

    [DllImport("winusb.dll", SetLastError = true)]
    internal static extern bool WinUsb_GetAssociatedInterface(IntPtr interfaceHandle, byte associatedInterfaceIndex, out IntPtr associatedInterfaceHandle);

    [DllImport("winusb.dll", SetLastError = true)]
    internal static extern bool WinUsb_ControlTransfer(IntPtr interfaceHandle, SetupPacket setupPacket, byte* buffer, uint bufferLength, out uint lengthTransferred, IntPtr overlapped);

    [DllImport("winusb.dll", SetLastError = true)]
    internal static extern bool WinUsb_GetDescriptor(IntPtr interfaceHandle, byte descriptorType, byte index, ushort languageId, byte* buffer, uint bufferLength, out uint lengthTransferred);

    [DllImport("winusb.dll", SetLastError = true)]
    internal static extern bool WinUsb_QueryInterfaceSettings(IntPtr interfaceHandle, byte alternateInterfaceNumber, out InterfaceDescriptor descriptor);

    [DllImport("winusb.dll", SetLastError = true)]
    internal static extern bool WinUsb_QueryPipe(IntPtr interfaceHandle, byte alternateInterfaceNumber, byte pipeIndex, out PipeInformation pipeInformation);

    [DllImport("winusb.dll", SetLastError = true)]
    internal static extern bool WinUsb_SetCurrentAlternateSetting(IntPtr interfaceHandle, byte settingNumber);

    [DllImport("winusb.dll", SetLastError = true)]
    internal static extern bool WinUsb_GetCurrentAlternateSetting(IntPtr interfaceHandle, out byte settingNumber);

    [DllImport("winusb.dll", SetLastError = true)]
    internal static extern bool WinUsb_SetPipePolicy(IntPtr interfaceHandle, byte pipeId, uint policyType, uint valueLength, void* value);

    [DllImport("winusb.dll", SetLastError = true)]
    internal static extern bool WinUsb_ReadPipe(IntPtr interfaceHandle, byte pipeId, byte* buffer, uint bufferLength, uint* lengthTransferred, NativeOverlapped* overlapped);

    [DllImport("winusb.dll", SetLastError = true)]
    internal static extern bool WinUsb_GetOverlappedResult(IntPtr interfaceHandle, NativeOverlapped* overlapped, out uint numberOfBytesTransferred, bool wait);

    [DllImport("winusb.dll", SetLastError = true)]
    internal static extern bool WinUsb_AbortPipe(IntPtr interfaceHandle, byte pipeId);

    [DllImport("winusb.dll", SetLastError = true)]
    internal static extern bool WinUsb_ResetPipe(IntPtr interfaceHandle, byte pipeId);

    [DllImport("winusb.dll", SetLastError = true)]
    internal static extern bool WinUsb_FlushPipe(IntPtr interfaceHandle, byte pipeId);

    // ---- kernel32

    internal const uint GenericRead = 0x80000000, GenericWrite = 0x40000000, FileShareRead = 1, FileShareWrite = 2, OpenExisting = 3,
        FileAttributeNormal = 0x80, FileFlagOverlapped = 0x40000000;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    internal static extern SafeFileHandle CreateFile(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes,
        uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern IntPtr CreateEvent(IntPtr attributes, bool manualReset, bool initialState, IntPtr name);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool ResetEvent(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    internal const int ErrorIoPending = 997, ErrorSemTimeout = 121, ErrorOperationAborted = 995, ErrorFileNotFound = 2, ErrorAccessDenied = 5,
        ErrorGenFailure = 31, ErrorBusy = 170;

    // ---- cfgmgr32: a device instance's interfaces

    internal const uint CmGetDeviceInterfaceListPresent = 0;

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    internal static extern int CM_Get_Device_Interface_List_Size(out uint length, ref Guid interfaceClassGuid, string? deviceId, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    internal static extern int CM_Get_Device_Interface_List(ref Guid interfaceClassGuid, string? deviceId, char[] buffer, uint bufferLength, uint flags);

    // ---- setupapi: every present USB device node, its service and its device key

    [StructLayout(LayoutKind.Sequential)]
    internal struct DevInfoData
    {
        public uint Size;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    internal const uint DigcfPresent = 0x2, DigcfAllClasses = 0x4;
    internal const uint SpdrpService = 0x4, SpdrpFriendlyName = 0xC, SpdrpDeviceDesc = 0x0;
    internal const uint DicsFlagGlobal = 1, DiregDev = 1, KeyRead = 0x20019;

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    internal static extern IntPtr SetupDiGetClassDevs(IntPtr classGuid, string enumerator, IntPtr parent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    internal static extern bool SetupDiEnumDeviceInfo(IntPtr set, uint index, ref DevInfoData data);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    internal static extern bool SetupDiGetDeviceInstanceId(IntPtr set, ref DevInfoData data, StringBuilder id, int size, out int required);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    internal static extern bool SetupDiGetDeviceRegistryProperty(IntPtr set, ref DevInfoData data, uint property, out uint type, byte[]? buffer, int size, out int required);

    [DllImport("setupapi.dll", SetLastError = true)]
    internal static extern IntPtr SetupDiOpenDevRegKey(IntPtr set, ref DevInfoData data, uint scope, uint profile, uint keyType, uint access);

    [DllImport("setupapi.dll", SetLastError = true)]
    internal static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

    [DllImport("cfgmgr32.dll")]
    internal static extern int CM_Get_DevNode_Status(out uint status, out uint problem, uint devInst, uint flags);
}
