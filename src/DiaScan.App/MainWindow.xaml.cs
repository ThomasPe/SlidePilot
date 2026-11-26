using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using DiaScan.Core.Imaging;
using DiaScan.Core.Models;
using DiaScan.Core.Protocol;
using DiaScan.Core.Transport;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace DiaScan.App;

public sealed partial class MainWindow : Window
{
    private PieScannerDevice? _scanner;
    private ScannedSlideImage? _lastImage;
    private CancellationTokenSource? _opCts;
    private readonly StringBuilder _logBuilder = new();

    public MainWindow()
    {
        InitializeComponent();
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1320, 880));

        string defaultDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            "DiaScan");
        OutputFolderBox.Text = defaultDir;

        AppendLog("DiaScan ready. Native Windows usbscan.sys transport loaded (portable offline build).");
    }

    private void AppendLog(string message)
    {
        string line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        DispatcherQueue.TryEnqueue(() =>
        {
            _logBuilder.AppendLine(line);
            LogText.Text = _logBuilder.ToString();
            LogScrollViewer.ChangeView(null, LogScrollViewer.ScrollableHeight, null);
        });
    }

    private async void ConnectHardwareBtn_Click(object sender, RoutedEventArgs e)
    {
        SetBusy(true, "Probing \\\\.\\Usbscan0..15...");
        try
        {
            var devices = await Task.Run(() => UsbscanTransport.EnumerateDevices(filterKnownOnly: true));
            if (devices.Count == 0)
            {
                AppendLog("No PIE/Reflecta scanner detected on \\\\.\\Usbscan0..15. Ensure scanner is powered on and bound to usbscan.sys.");
                StatusBarText.Text = "No USB scanner found.";
                return;
            }

            var target = devices[0];
            AppendLog($"Found {target.DevicePath} (VID=0x{target.VendorId:X4} PID=0x{target.ProductId:X4}). Initializing bridge...");
            var dev = await Task.Run(() => PieScannerDevice.ConnectUsbscan(target.DevicePath, AppendLog));
            await AttachScannerAsync(dev);
        }
        catch (Exception ex)
        {
            AppendLog($"Connection error: {ex.Message}");
            StatusBarText.Text = $"Error: {ex.Message}";
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void ConnectMockBtn_Click(object sender, RoutedEventArgs e)
    {
        SetBusy(true, "Connecting to DigitDia 6000 simulator...");
        try
        {
            var dev = await Task.Run(() => PieScannerDevice.ConnectMock(pieModelId: 0x003A, log: AppendLog));
            await AttachScannerAsync(dev);
        }
        catch (Exception ex)
        {
            AppendLog($"Simulator error: {ex.Message}");
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task AttachScannerAsync(PieScannerDevice device)
    {
        _scanner?.Dispose();
        _scanner = device;

        ScannerTitleText.Text = device.IsMock
            ? $"{device.Profile.DisplayName} (Simulator)"
            : device.Profile.DisplayName;

        ScannerMetaText.Text =
            $"{device.DevicePath}  |  FW {device.Inquiry.FirmwareVersion}  |  Model 0x{device.Inquiry.PieModelId:X4}  |  " +
            $"{(device.IsUsb2HighSpeed ? "USB 2.0" : "USB 1.1")}  |  Max {device.Profile.MaxOpticalDpi} DPI";

        DpiCombo.Items.Clear();
        foreach (ushort dpi in device.Profile.SupportedDpis)
        {
            DpiCombo.Items.Add(new ComboBoxItem { Content = $"{dpi} DPI", Tag = dpi });
        }
        // Default to 1000 or 500 DPI for quick testing, user can pick 2500/5000 DPI for archival batch
        DpiCombo.SelectedIndex = Math.Min(1, DpiCombo.Items.Count - 1);

        var st = await device.GetStatusAsync();
        UpdateSlideStatus(st);
        UpdateConnectedUi(connected: true);
        StatusBarText.Text = $"Connected to {device.Profile.DisplayName}";
    }

    private void DisconnectBtn_Click(object sender, RoutedEventArgs e)
    {
        _opCts?.Cancel();
        _scanner?.Dispose();
        _scanner = null;

        ScannerTitleText.Text = "No Scanner Connected";
        ScannerMetaText.Text = "Connect a Reflecta DigitDia 6000 (USB 0x05E3:0x0142) or use Simulator mode.";
        SlideIndexBadge.Text = "Slide —";
        UpdateConnectedUi(connected: false);
        AppendLog("Disconnected scanner.");
        StatusBarText.Text = "Disconnected";
    }

    private async void BrowseFolderBtn_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FolderPicker
        {
            SuggestedStartLocation = PickerLocationId.PicturesLibrary
        };
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));

        var folder = await picker.PickSingleFolderAsync();
        if (folder is not null)
        {
            OutputFolderBox.Text = folder.Path;
        }
    }

    private void Preset36_Click(object sender, RoutedEventArgs e) { StartSlideBox.Value = 1; EndSlideBox.Value = 36; }
    private void Preset50_Click(object sender, RoutedEventArgs e) { StartSlideBox.Value = 1; EndSlideBox.Value = 50; }
    private void Preset100_Click(object sender, RoutedEventArgs e) { StartSlideBox.Value = 1; EndSlideBox.Value = 100; }

    private async void StartBatchBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_scanner is null) return;

        int start = Math.Clamp((int)StartSlideBox.Value, 1, 100);
        int end = Math.Clamp((int)EndSlideBox.Value, start, 100);
        string outDir = string.IsNullOrWhiteSpace(OutputFolderBox.Text)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "DiaScan")
            : OutputFolderBox.Text.Trim();
        string prefix = string.IsNullOrWhiteSpace(FilePrefixBox.Text) ? "Slide" : FilePrefixBox.Text.Trim();

        var slideReq = BuildScanRequest(isPreview: false);
        var batchReq = new BatchScanRequest(
            StartSlide: start,
            EndSlide: end,
            OutputDirectory: outDir,
            FilePrefix: prefix,
            SlideSettings: slideReq,
            StopOnLastFrame: StopOnLastFrameCheck.IsChecked == true,
            MoveToStartSlideFirst: MoveToStartCheck.IsChecked == true);

        FilmstripPanel.Children.Clear();
        BatchProgressBar.Value = 0;
        ScanProgressBar.Value = 0;
        BatchSummaryText.Text = $"Batch Queue: Starting slides {start}–{end} -> {outDir}";
        BatchEtaText.Text = "";

        var batchTimer = Stopwatch.StartNew();
        _opCts = new CancellationTokenSource();
        SetBusy(true, $"Starting batch scan ({start}–{end})...");

        var progress = new Progress<BatchSlideEvent>(ev =>
        {
            StatusBarText.Text = ev.Message;
            SlideIndexBadge.Text = $"Slide #{ev.SlideIndex}";

            if (ev.State == BatchSlideState.Scanning)
            {
                ScanProgressBar.Value = ev.SlideProgressFraction * 100.0;
            }
            else if (ev.State == BatchSlideState.Saved)
            {
                double pct = ev.TotalCount > 0 ? (double)ev.CompletedCount / ev.TotalCount * 100.0 : 100.0;
                BatchProgressBar.Value = pct;
                ScanProgressBar.Value = 100;
                BatchSummaryText.Text = $"Batch Progress: {ev.CompletedCount} / {ev.TotalCount} saved";

                if (ev.CompletedCount > 0)
                {
                    double secPerSlide = batchTimer.Elapsed.TotalSeconds / ev.CompletedCount;
                    var eta = TimeSpan.FromSeconds(secPerSlide * Math.Max(0, ev.TotalCount - ev.CompletedCount));
                    BatchEtaText.Text = $"Elapsed {batchTimer.Elapsed:mm\\:ss} | ETA ~{eta:mm\\:ss}";
                }

                if (ev.PreviewImage is not null)
                {
                    ShowScannedImage(ev.PreviewImage);
                    AddFilmstripTile(ev.SlideIndex, ev.PreviewImage, ev.RgbTiffPath);
                }
            }
            else if (ev.State == BatchSlideState.Failed)
            {
                AddFilmstripErrorTile(ev.SlideIndex, ev.Message);
            }
            else if (ev.State == BatchSlideState.EndOfMagazineReached)
            {
                BatchSummaryText.Text = ev.Message;
            }
        });

        try
        {
            var summary = await _scanner.BatchScanMagazineAsync(batchReq, progress, _opCts.Token);
            string suffix = summary.WasCancelled ? " (Cancelled)" : summary.StoppedAtEndOfMagazine ? " (End of Magazine)" : "";
            BatchSummaryText.Text = $"Batch Finished{suffix}: {summary.SlidesSaved} saved, {summary.SlidesFailed} failed in {summary.Elapsed:mm\\:ss}";
            StatusBarText.Text = BatchSummaryText.Text;
            AppendLog($"Batch finished: {summary.SlidesSaved} slides saved to '{outDir}' ({summary.SavedFiles.Count} TIFF files).");
        }
        catch (Exception ex)
        {
            AppendLog($"Batch error: {ex.Message}");
            StatusBarText.Text = $"Batch error: {ex.Message}";
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void AddFilmstripTile(int slideIndex, ScannedSlideImage image, string? rgbPath)
    {
        // Keep a lightweight button tile; clicking reloads the saved TIFF preview or displays current
        var captured = image;
        var btn = new Button
        {
            Content = $"#{slideIndex:D2} OK",
            Padding = new Thickness(10, 4, 10, 4),
            FontSize = 11
        };
        ToolTipService.SetToolTip(btn, rgbPath ?? $"Slide #{slideIndex}");
        btn.Click += (_, _) => ShowScannedImage(captured);

        // Cap retained full images in UI buttons at 12 so 100-slide batches stay low-memory
        if (FilmstripPanel.Children.Count >= 12)
        {
            FilmstripPanel.Children.RemoveAt(0);
        }
        FilmstripPanel.Children.Add(btn);
    }

    private void AddFilmstripErrorTile(int slideIndex, string err)
    {
        var btn = new Button
        {
            Content = $"#{slideIndex:D2} ERR",
            Padding = new Thickness(10, 4, 10, 4),
            FontSize = 11
        };
        ToolTipService.SetToolTip(btn, err);
        FilmstripPanel.Children.Add(btn);
    }

    private async void PrevSlideBtn_Click(object sender, RoutedEventArgs e) =>
        await RunTransportOpAsync("Moving magazine backward...", ct => _scanner!.PreviousSlideAsync(1, ct));

    private async void NextSlideBtn_Click(object sender, RoutedEventArgs e) =>
        await RunTransportOpAsync("Moving magazine forward...", ct => _scanner!.NextSlideAsync(1, ct));

    private async void GoToSlideBtn_Click(object sender, RoutedEventArgs e)
    {
        ushort target = (ushort)Math.Clamp((int)GoToSlideBox.Value, 1, 100);
        await RunTransportOpAsync($"Moving to slide #{target}...", ct => _scanner!.GoToSlideAsync(target, ct));
    }

    private async void EjectLeftBtn_Click(object sender, RoutedEventArgs e) =>
        await RunTransportOpAsync("Ejecting slide to magazine...", ct => _scanner!.EjectSlideLeftAsync(ct));

    private async void ReloadMagBtn_Click(object sender, RoutedEventArgs e) =>
        await RunTransportOpAsync("Reloading magazine / homing transport arm...", ct => _scanner!.ReloadMagazineAsync(ct));

    private async Task RunTransportOpAsync(string label, Func<CancellationToken, Task<ScannerStatus>> action)
    {
        if (_scanner is null) return;
        _opCts = new CancellationTokenSource();
        SetBusy(true, label);
        try
        {
            var st = await action(_opCts.Token);
            UpdateSlideStatus(st);
            StatusBarText.Text = $"Ready — Slide #{st.CurrentSlideIndex}";
        }
        catch (OperationCanceledException)
        {
            AppendLog("Transport operation cancelled.");
            StatusBarText.Text = "Cancelled";
        }
        catch (Exception ex)
        {
            AppendLog($"Transport error: {ex.Message}");
            StatusBarText.Text = $"Error: {ex.Message}";
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void PreviewBtn_Click(object sender, RoutedEventArgs e) => await StartSingleScanAsync(isPreview: true);
    private async void ScanBtn_Click(object sender, RoutedEventArgs e) => await StartSingleScanAsync(isPreview: false);

    private ScanRequest BuildScanRequest(bool isPreview)
    {
        ushort dpi = isPreview
            ? _scanner!.Profile.SupportedDpis[0]
            : ((DpiCombo.SelectedItem as ComboBoxItem)?.Tag is ushort d ? d : _scanner!.Profile.SupportedDpis[0]);

        var bitDepth = (BitDepthCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() == "8"
            ? ScanBitDepth.Bits8
            : ScanBitDepth.Bits16;

        var colorMode = InfraredToggle.IsOn && _scanner!.Profile.HasInfraredChannel
            ? ScanColorMode.RgbInfrared
            : ScanColorMode.Rgb;

        var calMode = (CalibrationCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() switch
        {
            "OncePerBatch" => CalibrationMode.CalibrateOncePerBatch,
            "EverySlide" => CalibrationMode.CalibrateEverySlide,
            _ => CalibrationMode.FirmwareExposureOnly
        };

        return new ScanRequest(
            Dpi: dpi,
            BitDepth: isPreview ? ScanBitDepth.Bits8 : bitDepth,
            ColorMode: colorMode,
            Quality: isPreview ? ScanQuality.Preview : ScanQuality.Normal,
            AreaInches: ScanRectInches.Full35mmSlide,
            EnableShadingCorrection: calMode != CalibrationMode.FirmwareExposureOnly,
            FocusPosition: (ushort)Math.Clamp((int)FocusBox.Value, 0, 1024),
            Calibration: isPreview ? CalibrationMode.FirmwareExposureOnly : calMode);
    }

    private async Task StartSingleScanAsync(bool isPreview)
    {
        if (_scanner is null) return;

        var req = BuildScanRequest(isPreview);
        _opCts = new CancellationTokenSource();
        SetBusy(true, isPreview ? $"Previewing at {req.Dpi} DPI..." : $"Scanning at {req.Dpi} DPI...");
        ScanProgressBar.Value = 0;

        var progress = new Progress<ScanProgress>(p =>
        {
            StatusBarText.Text = p.Stage;
            ScanProgressBar.Value = p.Fraction * 100.0;
        });

        try
        {
            var img = await _scanner.ScanSlideAsync(req, progress, _opCts.Token);
            ShowScannedImage(img);
            AppendLog($"Single scan complete: {img.Width}x{img.Height}, {img.BitsPerChannel}-bit, IR={img.HasInfrared}");
        }
        catch (OperationCanceledException)
        {
            AppendLog("Scan cancelled by user.");
            StatusBarText.Text = "Scan cancelled";
        }
        catch (Exception ex)
        {
            AppendLog($"Scan failed: {ex.Message}");
            StatusBarText.Text = $"Scan error: {ex.Message}";
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void ShowScannedImage(ScannedSlideImage img)
    {
        _lastImage = img;
        EmptyCanvasHint.Visibility = Visibility.Collapsed;
        ShowIrToggle.IsEnabled = img.HasInfrared;
        if (!img.HasInfrared) ShowIrToggle.IsChecked = false;
        SaveTiffBtn.IsEnabled = true;

        RenderPreview();
        ImageInfoText.Text = $"Slide #{img.SlideIndex}  |  {img.Width} × {img.Height} px  |  {img.Dpi} DPI  |  {img.BitsPerChannel}-bit {(img.HasInfrared ? "RGB+IR" : "RGB")}";
    }

    private void RenderPreview()
    {
        if (_lastImage is null) return;
        bool showIr = ShowIrToggle.IsChecked == true && _lastImage.HasInfrared;
        byte[] bgra = _lastImage.ToBgra8Preview(showInfrared: showIr);

        var bmp = new WriteableBitmap(_lastImage.Width, _lastImage.Height);
        using (var stream = bmp.PixelBuffer.AsStream())
        {
            stream.Write(bgra, 0, bgra.Length);
        }
        PreviewImage.Source = bmp;
    }

    private void ShowIrToggle_Changed(object sender, RoutedEventArgs e) => RenderPreview();

    private void CancelBtn_Click(object sender, RoutedEventArgs e) => _opCts?.Cancel();

    private async void SaveTiffBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_lastImage is null) return;

        var picker = new FileSavePicker
        {
            SuggestedStartLocation = PickerLocationId.PicturesLibrary,
            SuggestedFileName = $"Slide_{_lastImage.SlideIndex:D3}_{_lastImage.Dpi}dpi"
        };
        picker.FileTypeChoices.Add("TIFF Image (Lossless 16-bit/8-bit)", [".tif", ".tiff"]);
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));

        var file = await picker.PickSaveFileAsync();
        if (file is null) return;

        try
        {
            string rgbPath = file.Path;
            TiffWriter.SaveRgbTiff(rgbPath, _lastImage);
            AppendLog($"Saved RGB TIFF: {rgbPath}");

            if (_lastImage.HasInfrared)
            {
                string irPath = Path.Combine(
                    Path.GetDirectoryName(rgbPath) ?? ".",
                    $"{Path.GetFileNameWithoutExtension(rgbPath)}_ir.tif");
                TiffWriter.SaveInfraredTiff(irPath, _lastImage);
                AppendLog($"Saved IR TIFF:  {irPath}");
            }

            StatusBarText.Text = $"Saved {Path.GetFileName(rgbPath)}";
        }
        catch (Exception ex)
        {
            AppendLog($"Save failed: {ex.Message}");
            StatusBarText.Text = $"Save error: {ex.Message}";
        }
    }

    private void UpdateSlideStatus(ScannerStatus st)
    {
        SlideIndexBadge.Text = st.IsLastFrame ? $"Slide #{st.CurrentSlideIndex} (End)" : $"Slide #{st.CurrentSlideIndex}";
        GoToSlideBox.Value = Math.Max(1, (int)st.CurrentSlideIndex);
    }

    private void UpdateConnectedUi(bool connected)
    {
        bool hasMag = connected && _scanner?.Profile.HasSlideMagazine == true;
        DisconnectBtn.IsEnabled = connected;
        StartBatchBtn.IsEnabled = connected;
        PrevSlideBtn.IsEnabled = hasMag;
        NextSlideBtn.IsEnabled = hasMag;
        GoToSlideBtn.IsEnabled = hasMag;
        EjectLeftBtn.IsEnabled = hasMag;
        ReloadMagBtn.IsEnabled = hasMag;
        PreviewBtn.IsEnabled = connected;
        ScanBtn.IsEnabled = connected;
    }

    private void SetBusy(bool busy, string? statusText = null)
    {
        if (statusText is not null) StatusBarText.Text = statusText;
        ConnectHardwareBtn.IsEnabled = !busy;
        ConnectMockBtn.IsEnabled = !busy;
        CancelBtn.IsEnabled = busy;
        if (_scanner is not null)
        {
            UpdateConnectedUi(!busy);
        }
    }
}
