using System.Runtime.InteropServices;

namespace SlidePilot.App;

/// <summary>
/// Prevents Windows from entering sleep/standby while a magazine scan is actively running,
/// and restores normal power policy as soon as the scan pauses or finishes.
/// </summary>
public sealed partial class SleepGuard : IDisposable
{
    private const uint EsContinuous = 0x80000000;
    private const uint EsSystemRequired = 0x00000001;

    private bool _active;

    [LibraryImport("kernel32.dll", SetLastError = false)]
    private static partial uint SetThreadExecutionState(uint esFlags);

    public void SetActive(bool scanning)
    {
        if (scanning == _active) return;
        _active = scanning;
        SetThreadExecutionState(scanning ? EsContinuous | EsSystemRequired : EsContinuous);
    }

    public void Dispose() => SetActive(false);
}
