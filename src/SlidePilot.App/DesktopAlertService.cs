using System.Drawing;
using System.Media;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using SlidePilot.Engine;
using WinForms = System.Windows.Forms;

namespace SlidePilot.App;

/// <summary>
/// Minimizes scan downtime at the scan PC: manages the Windows tray icon, desktop toast/balloon alerts,
/// audible alarm chimes, and taskbar flashing whenever manual intervention is required or a batch finishes.
/// </summary>
public sealed partial class DesktopAlertService : INotifier, IDisposable
{
    private readonly EngineOptions _options;
    private readonly WinForms.NotifyIcon _tray;
    private readonly Icon _iconIdle;
    private readonly Icon _iconScan;
    private readonly Icon _iconAlert;
    private Window? _mainWindow;
    private EngineState _lastIconState = EngineState.Idle;

    public DesktopAlertService(EngineOptions options, Action onOpenWindow, Action onExit)
    {
        _options = options;
        _iconIdle = CreateSlideIcon(Color.FromArgb(42, 128, 224));
        _iconScan = CreateSlideIcon(Color.FromArgb(34, 168, 92));
        _iconAlert = CreateSlideIcon(Color.FromArgb(230, 145, 25));

        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("SlidePilot öffnen", null, (_, _) => onOpenWindow());
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Beenden", null, (_, _) => onExit());

        _tray = new WinForms.NotifyIcon
        {
            Icon = _iconIdle,
            Text = "SlidePilot – bereit",
            Visible = true,
            ContextMenuStrip = menu
        };
        _tray.DoubleClick += (_, _) => onOpenWindow();
        _tray.BalloonTipClicked += (_, _) => onOpenWindow();
    }

    public void AttachWindow(Window window) => _mainWindow = window;

    public void UpdateStatus(EngineStatus status)
    {
        if (status.State != _lastIconState)
        {
            _lastIconState = status.State;
            _tray.Icon = status.State switch
            {
                EngineState.Scanning => _iconScan,
                EngineState.Paused => _iconAlert,
                _ => _iconIdle
            };
        }

        string tip = status.State switch
        {
            EngineState.Scanning => $"SlidePilot – {status.MagazineName}: Fach {status.Position}/{status.Capacity}"
                + (status.FinishAt is { } f ? $" (~{f.ToLocalTime():HH:mm})" : ""),
            EngineState.Paused => $"SlidePilot PAUSIERT – Fach {status.Position}/{status.Capacity}",
            _ => $"SlidePilot – bereit ({status.DeviceName})"
        };
        // NotifyIcon.Text limit is 63 chars on Windows.
        _tray.Text = tip.Length > 63 ? tip[..63] : tip;
    }

    public Task NotifyAsync(EngineNotification notification, CancellationToken ct)
    {
        bool urgent = notification.Event is "pausiert" or "pausiert_erinnerung" or "fehler";
        string title = notification.Event switch
        {
            "magazin_fertig" => $"Magazin fertig: {notification.Magazine ?? "SlidePilot"}",
            "pausiert_erinnerung" => $"Eingriff nötig ({notification.Magazine ?? "SlidePilot"})",
            "pausiert" => $"Scan pausiert – Eingriff nötig ({notification.Magazine ?? "SlidePilot"})",
            _ => $"SlidePilot Fehler"
        };

        if (_options.DesktopAlerts)
        {
            _tray.ShowBalloonTip(
                urgent ? 15000 : 8000,
                title,
                notification.Message,
                urgent ? WinForms.ToolTipIcon.Warning : WinForms.ToolTipIcon.Info);
        }

        if (_options.DesktopSound)
        {
            _ = Task.Run(async () =>
            {
                if (urgent)
                {
                    SystemSounds.Exclamation.Play();
                    await Task.Delay(350);
                    SystemSounds.Exclamation.Play();
                }
                else
                {
                    SystemSounds.Asterisk.Play();
                }
            });
        }

        if (urgent && _mainWindow is { } win)
        {
            win.Dispatcher.BeginInvoke(() => FlashWindow(win));
        }

        return Task.CompletedTask;
    }

    private static Icon CreateSlideIcon(Color accent)
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.Transparent);
        using var outer = new SolidBrush(accent);
        using var inner = new SolidBrush(Color.FromArgb(24, 28, 34));
        using var film = new SolidBrush(Color.FromArgb(235, 240, 248));
        g.FillRectangle(outer, 2, 2, 28, 28);
        g.FillRectangle(inner, 6, 8, 20, 16);
        g.FillRectangle(film, 8, 10, 16, 12);
        nint hIcon = bmp.GetHicon();
        try
        {
            using var tmp = Icon.FromHandle(hIcon);
            return (Icon)tmp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    private static void FlashWindow(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == nint.Zero) return;
        var info = new FlashWInfo
        {
            CbSize = (uint)Marshal.SizeOf<FlashWInfo>(),
            Hwnd = handle,
            DwFlags = 0x00000003 | 0x0000000C, // FLASHW_ALL | FLASHW_TIMERNOFG
            UCount = 6,
            DwTimeout = 0
        };
        FlashWindowEx(ref info);
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyIcon(nint hIcon);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlashWindowEx(ref FlashWInfo pwfi);

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashWInfo
    {
        public uint CbSize;
        public nint Hwnd;
        public uint DwFlags;
        public uint UCount;
        public uint DwTimeout;
    }

    public void Dispose()
    {
        _tray.Visible = false;
        _tray.Dispose();
        _iconIdle.Dispose();
        _iconScan.Dispose();
        _iconAlert.Dispose();
    }
}
