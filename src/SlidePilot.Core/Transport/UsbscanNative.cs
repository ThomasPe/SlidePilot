using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SlidePilot.Core.Transport;

/// <summary>
/// Native Win32 P/Invoke definitions for Windows inbox usbscan.sys (\\.\UsbscanN).
/// Struct layout verified against both 32-bit DD6000.dll (sizeof=16) and 64-bit DD6000_x64.dll (sizeof=24).
/// </summary>
internal static partial class UsbscanNative
{
    public const uint GENERIC_READ = 0x80000000;
    public const uint GENERIC_WRITE = 0x40000000;
    public const uint FILE_SHARE_READ = 0x00000001;
    public const uint FILE_SHARE_WRITE = 0x00000002;
    public const uint OPEN_EXISTING = 3;

    // Observed IOCTLs in DD6000.dll / DD6000_x64.dll
    public const uint IOCTL_GET_VERSION = 0x80002000;
    public const uint IOCTL_READ_REGISTERS = 0x8000200C;
    public const uint IOCTL_WRITE_REGISTERS = 0x80002010;
    public const uint IOCTL_GET_DEVICE_DESCRIPTOR = 0x80002018;

    /// <summary>
    /// Matches WDK usbscan.h IO_BLOCK.
    /// x86: 16 bytes (0x10). x64: 24 bytes (0x18) with natural pointer alignment.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct IO_BLOCK
    {
        public uint uOffset;
        public uint uLength;
        public nint pbyData;
        public uint uIndex;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DEVICE_DESCRIPTOR
    {
        public ushort usVendorId;
        public ushort usProductId;
        public ushort usBcdDevice;
        public ushort usLanguageId;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial SafeFileHandle CreateFile(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        nint lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        nint hTemplateFile);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static unsafe partial bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        void* lpInBuffer,
        uint nInBufferSize,
        void* lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        nint lpOverlapped);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static unsafe partial bool ReadFile(
        SafeFileHandle hFile,
        byte* lpBuffer,
        uint nNumberOfBytesToRead,
        out uint lpNumberOfBytesRead,
        nint lpOverlapped);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static unsafe partial bool WriteFile(
        SafeFileHandle hFile,
        byte* lpBuffer,
        uint nNumberOfBytesToWrite,
        out uint lpNumberOfBytesWritten,
        nint lpOverlapped);
}
