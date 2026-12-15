using System.ComponentModel;
using System.Runtime.InteropServices;
using SlidePilot.Core.Models;
using Microsoft.Win32.SafeHandles;

namespace SlidePilot.Core.Transport;

/// <summary>
/// Real Windows native transport communicating directly with Microsoft's inbox usbscan.sys
/// (\\.\Usbscan0 .. \\.\Usbscan15) — requires no Zadig / WinUSB replacement or unsigned kernel drivers.
/// </summary>
public sealed class UsbscanTransport : IUsbBridgeTransport
{
    private SafeFileHandle? _handle;

    public string DevicePath { get; }
    public ushort VendorId { get; }
    public ushort ProductId { get; }
    public bool IsOpen => _handle is { IsInvalid: false, IsClosed: false };

    private UsbscanTransport(SafeFileHandle handle, UsbDeviceDescriptorInfo info)
    {
        _handle = handle;
        DevicePath = info.DevicePath;
        VendorId = info.VendorId;
        ProductId = info.ProductId;
    }

    /// <summary>
    /// Scans \\.\Usbscan0 through \\.\Usbscan15 and returns all connected USB scanners
    /// matching known PIE / Reflecta USB Vendor/Product IDs (or all usbscan devices when filterKnownOnly=false).
    /// </summary>
    public static IReadOnlyList<UsbDeviceDescriptorInfo> EnumerateDevices(bool filterKnownOnly = true, int maxDevices = 16)
    {
        var results = new List<UsbDeviceDescriptorInfo>();

        for (int i = 0; i < maxDevices; i++)
        {
            string path = $@"\\.\Usbscan{i}";
            using var handle = UsbscanNative.CreateFile(
                path,
                UsbscanNative.GENERIC_READ | UsbscanNative.GENERIC_WRITE,
                UsbscanNative.FILE_SHARE_READ | UsbscanNative.FILE_SHARE_WRITE,
                nint.Zero,
                UsbscanNative.OPEN_EXISTING,
                0,
                nint.Zero);

            if (handle.IsInvalid)
            {
                continue;
            }

            if (TryGetDeviceDescriptor(handle, out var desc))
            {
                if (!filterKnownOnly || ScannerModelRegistry.IsSupportedUsbId(desc.usVendorId, desc.usProductId))
                {
                    results.Add(new UsbDeviceDescriptorInfo(desc.usVendorId, desc.usProductId, desc.usBcdDevice, path));
                }
            }
        }

        return results;
    }

    public static UsbscanTransport Open(string devicePath)
    {
        var handle = UsbscanNative.CreateFile(
            devicePath,
            UsbscanNative.GENERIC_READ | UsbscanNative.GENERIC_WRITE,
            UsbscanNative.FILE_SHARE_READ | UsbscanNative.FILE_SHARE_WRITE,
            nint.Zero,
            UsbscanNative.OPEN_EXISTING,
            0,
            nint.Zero);

        if (handle.IsInvalid)
        {
            int err = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new Win32Exception(err, $"Failed to open USB scanner device '{devicePath}'.");
        }

        if (!TryGetDeviceDescriptor(handle, out var desc))
        {
            int err = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new Win32Exception(err, $"Opened '{devicePath}', but IOCTL_GET_DEVICE_DESCRIPTOR failed.");
        }

        return new UsbscanTransport(
            handle,
            new UsbDeviceDescriptorInfo(desc.usVendorId, desc.usProductId, desc.usBcdDevice, devicePath));
    }

    private static unsafe bool TryGetDeviceDescriptor(SafeFileHandle handle, out UsbscanNative.DEVICE_DESCRIPTOR desc)
    {
        UsbscanNative.DEVICE_DESCRIPTOR local = default;
        bool ok = UsbscanNative.DeviceIoControl(
            handle,
            UsbscanNative.IOCTL_GET_DEVICE_DESCRIPTOR,
            null,
            0,
            &local,
            (uint)sizeof(UsbscanNative.DEVICE_DESCRIPTOR),
            out _,
            nint.Zero);
        desc = local;
        return ok;
    }

    public unsafe void WriteRegister(uint offset, ReadOnlySpan<byte> data, uint index = 0)
    {
        EnsureOpen();
        fixed (byte* pData = data)
        {
            var block = new UsbscanNative.IO_BLOCK
            {
                uOffset = offset,
                uLength = (uint)data.Length,
                pbyData = (nint)pData,
                uIndex = index
            };

            bool ok = UsbscanNative.DeviceIoControl(
                _handle!,
                UsbscanNative.IOCTL_WRITE_REGISTERS,
                &block,
                (uint)sizeof(UsbscanNative.IO_BLOCK),
                null,
                0,
                out _,
                nint.Zero);

            if (!ok)
            {
                throw new Win32Exception(
                    Marshal.GetLastPInvokeError(),
                    $"IOCTL_WRITE_REGISTERS failed (offset=0x{offset:X2}, len={data.Length}, index=0x{index:X}).");
            }
        }
    }

    public unsafe void ReadRegister(uint offset, Span<byte> destination, uint index = 0)
    {
        EnsureOpen();
        fixed (byte* pData = destination)
        {
            var block = new UsbscanNative.IO_BLOCK
            {
                uOffset = offset,
                uLength = (uint)destination.Length,
                pbyData = (nint)pData,
                uIndex = index
            };

            bool ok = UsbscanNative.DeviceIoControl(
                _handle!,
                UsbscanNative.IOCTL_READ_REGISTERS,
                &block,
                (uint)sizeof(UsbscanNative.IO_BLOCK),
                pData,
                (uint)destination.Length,
                out _,
                nint.Zero);

            if (!ok)
            {
                throw new Win32Exception(
                    Marshal.GetLastPInvokeError(),
                    $"IOCTL_READ_REGISTERS failed (offset=0x{offset:X2}, len={destination.Length}, index=0x{index:X}).");
            }
        }
    }

    public unsafe int BulkReadRaw(Span<byte> destination)
    {
        EnsureOpen();
        if (destination.IsEmpty) return 0;

        fixed (byte* pBuf = destination)
        {
            bool ok = UsbscanNative.ReadFile(_handle!, pBuf, (uint)destination.Length, out uint bytesRead, nint.Zero);
            if (!ok)
            {
                throw new Win32Exception(
                    Marshal.GetLastPInvokeError(),
                    $"Bulk ReadFile failed (requested={destination.Length} bytes).");
            }
            return (int)bytesRead;
        }
    }

    public unsafe int BulkWriteRaw(ReadOnlySpan<byte> data)
    {
        EnsureOpen();
        if (data.IsEmpty) return 0;

        fixed (byte* pBuf = data)
        {
            bool ok = UsbscanNative.WriteFile(_handle!, pBuf, (uint)data.Length, out uint bytesWritten, nint.Zero);
            if (!ok)
            {
                throw new Win32Exception(
                    Marshal.GetLastPInvokeError(),
                    $"Bulk WriteFile failed (length={data.Length} bytes).");
            }
            return (int)bytesWritten;
        }
    }

    private void EnsureOpen()
    {
        if (!IsOpen)
        {
            throw new ObjectDisposedException(nameof(UsbscanTransport));
        }
    }

    public void Dispose()
    {
        _handle?.Dispose();
        _handle = null;
    }
}
