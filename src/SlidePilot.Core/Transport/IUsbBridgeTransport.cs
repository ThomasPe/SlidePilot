namespace SlidePilot.Core.Transport;

public readonly record struct UsbDeviceDescriptorInfo(
    ushort VendorId,
    ushort ProductId,
    ushort BcdDevice,
    string DevicePath);

/// <summary>
/// Abstraction over the low-level USB bridge transport (Windows inbox usbscan.sys,
/// future Cypress FX3/CyUSB3, or software simulator).
/// </summary>
public interface IUsbBridgeTransport : IDisposable
{
    string DevicePath { get; }
    ushort VendorId { get; }
    ushort ProductId { get; }
    bool IsOpen { get; }

    void WriteRegister(uint offset, ReadOnlySpan<byte> data, uint index = 0);
    void ReadRegister(uint offset, Span<byte> destination, uint index = 0);

    /// <summary>
    /// Reads data from the scanner's Bulk IN pipe. Callers may pass arbitrary sizes;
    /// the bridge/transport chunks transfers to at most 0xFFF0 bytes per wValue=0x82 frame.
    /// </summary>
    int BulkReadRaw(Span<byte> destination);

    /// <summary>
    /// Writes data to the scanner's Bulk OUT pipe.
    /// </summary>
    int BulkWriteRaw(ReadOnlySpan<byte> data);
}
