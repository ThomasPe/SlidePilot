using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Navigation;
using System.Windows.Threading;
using SlidePilot.Engine;

namespace SlidePilot.App;

public partial class MainWindow : Window
{
    private readonly AppSettingsStore _settingsStore;
    private readonly RunInfo _runInfo;
    private readonly OrderStore _store;
    private readonly ScanEngine _engine;
    private readonly EngineLog _log;
    private readonly INotifier _notifier;
    private readonly Action _requestExit;
    private readonly DispatcherTimer _uiTimer;

    private bool _allowClose;
    private bool _loadingSettings;
    private readonly string _localIp = GetLocalIp();
    private string? _lastLiveImageKey;
    private string? _selectedOrderId;
    private int? _selectedMagNumber;
    private int? _selectedSlidePos;
    private int? _lastSyncedPos;
    private bool _refreshQueued;

    public MainWindow(
        AppSettingsStore settingsStore,
        RunInfo runInfo,
        OrderStore store,
        ScanEngine engine,
        EngineLog log,
        INotifier notifier,
        Action requestExit)
    {
        _loadingSettings = true;
        InitializeComponent();
        _settingsStore = settingsStore;
        _runInfo = runInfo;
        _store = store;
        _engine = engine;
        _log = log;
        _notifier = notifier;
        _requestExit = requestExit;

        ApplyDefaultsToQuickStart();
        SuggestNextName();

        _engine.Changed += OnEngineChanged;
        _engine.HardwareButtonPressed += OnHardwareButtonPressed;

        // Gentle 1-second timer for live countdown / RAM-friendly status refresh.
        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _uiTimer.Tick += (_, _) => RefreshLiveStatus();
        _uiTimer.Start();

        RefreshAll();
    }

    public void AllowClose() => _allowClose = true;

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
            _requestExit();
            return;
        }
        _uiTimer.Stop();
        _engine.Changed -= OnEngineChanged;
        _engine.HardwareButtonPressed -= OnHardwareButtonPressed;
        base.OnClosing(e);
    }

    private void OnHardwareButtonPressed(int buttonCode)
    {
        Dispatcher.BeginInvoke(() =>
        {
            var s = _engine.GetStatus();
            if (s.State == EngineState.Idle)
            {
                OnStartBatch(this, new RoutedEventArgs());
            }
            else if (s.State == EngineState.Paused)
            {
                SafeRun(() => _engine.Resume(s.PauseReason is PauseReason.Transport or PauseReason.DeviceLost ? ResumeMode.ScanInPlace : ResumeMode.RetryCurrent));
            }
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
        });
    }

    private void OnEngineChanged()
    {
        if (_refreshQueued) return;
        _refreshQueued = true;
        Dispatcher.BeginInvoke(() =>
        {
            _refreshQueued = false;
            RefreshAll();
        });
    }

    private void ApplyDefaultsToQuickStart()
    {
        _loadingSettings = true;
        try
        {
            var d = _settingsStore.Current.Defaults;
            CapacityBox.Text = Math.Clamp(_settingsStore.Current.DefaultCapacity, 1, 200).ToString();
            SelectComboByTag(DpiCombo, d.Dpi.ToString());
            SelectComboByTag(DustCombo, d.Dust.ToString());
            SelectComboByTag(SubsamplingCombo, d.JpegSubsampling.ToString());
            JpegQualityBox.Text = Math.Clamp(d.JpegQuality, 1, 100).ToString();
            ChkAutoExp.IsChecked = d.AutoExposure;
            ChkAutoContrast.IsChecked = d.AutoContrast;
            ChkAutoBalance.IsChecked = d.AutoBalance;
            ChkAutoCrop.IsChecked = d.AutoCrop;
            ChkKeepRaw.IsChecked = d.KeepRaw;
            ChkHideDone.IsChecked = _settingsStore.Current.HideDoneMagazines;
        }
        finally
        {
            _loadingSettings = false;
        }
    }

    private void OnQuickStartSettingChanged(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings || !IsLoaded) return;
        if (DpiCombo.SelectedItem is not ComboBoxItem dpiItem || DustCombo.SelectedItem is not ComboBoxItem dustItem || SubsamplingCombo.SelectedItem is not ComboBoxItem subItem) return;
        if (!int.TryParse(dpiItem.Tag?.ToString(), out int dpi)) return;
        if (!Enum.TryParse<DustLevel>(dustItem.Tag?.ToString(), out var dust)) return;
        if (!Enum.TryParse<JpegSubsampling>(subItem.Tag?.ToString(), out var subsampling)) return;

        var d = _settingsStore.Current.Defaults;
        d.Dpi = dpi;
        d.Dust = dust;
        d.JpegSubsampling = subsampling;
        d.AutoExposure = ChkAutoExp.IsChecked == true;
        d.AutoContrast = ChkAutoContrast.IsChecked == true;
        d.AutoBalance = ChkAutoBalance.IsChecked == true;
        d.AutoCrop = ChkAutoCrop.IsChecked == true;
        d.KeepRaw = ChkKeepRaw.IsChecked == true;

        if (int.TryParse(JpegQualityBox.Text, out int q) && q is >= 1 and <= 100)
            d.JpegQuality = q;
        if (int.TryParse(CapacityBox.Text, out int cap) && cap is >= 1 and <= 200)
            _settingsStore.Current.DefaultCapacity = cap;

        try { _settingsStore.Save(); }
        catch (IOException) { }
        RefreshLiveStatus();
    }

    private void SuggestNextName()
    {
        MagNameBox.Text = _store.SuggestNextMagazineName(_settingsStore.Current.DefaultBatchGroup);
    }

    private void RefreshAll()
    {
        RefreshLiveStatus();
        RefreshMagazineList();
        if (MainTabs.SelectedIndex == 2) RefreshLog();
    }

    private void RefreshLiveStatus()
    {
        var s = _engine.GetStatus();
        bool busy = s.State == EngineState.Scanning;
        bool paused = s.State == EngineState.Paused;

        // Device pill & buttons
        DeviceStatusText.Text = s.DeviceConnected ? Loc.Fmt("StatusConnectedFmt", s.DeviceName) : Loc.Get("StatusDisconnected");
        DevicePill.Background = new SolidColorBrush(s.DeviceConnected
            ? (paused ? System.Windows.Media.Color.FromRgb(180, 110, 15) : System.Windows.Media.Color.FromRgb(28, 128, 72))
            : System.Windows.Media.Color.FromRgb(75, 85, 99));
        BtnConnect.Visibility = s.DeviceConnected ? Visibility.Collapsed : Visibility.Visible;

        int? displayPos = s.State != EngineState.Idle ? s.Position : (s.DeviceConnected ? s.ScannerPosition : null);
        if (displayPos is { } dp && dp != _lastSyncedPos && !PosSpinnerBorder.IsKeyboardFocusWithin)
        {
            GotoPosBox.Text = dp.ToString();
            _lastSyncedPos = dp;
        }

        BtnPrev.IsEnabled = !busy;
        BtnNext.IsEnabled = !busy;
        PosSpinnerBorder.IsEnabled = !busy;
        BtnGoto.IsEnabled = !busy;
        BtnSetPos.IsEnabled = !busy;
        BtnReload.IsEnabled = !busy;
        BtnStartBatch.IsEnabled = s.State == EngineState.Idle;
        BtnScanCurrent.IsEnabled = s.State == EngineState.Idle && s.DeviceConnected && _selectedOrderId is not null && _selectedMagNumber is not null;
        UpdateScanCurrentTooltip(s);
        BtnPause.IsEnabled = busy;
        BtnStop.IsEnabled = s.State != EngineState.Idle;

        string? pendingCal = ResolvePendingCalibrationReason(s);
        if (s.IsCalibrating)
        {
            BtnCalibrate.Content = Loc.Get("BtnCalibrating");
            BtnCalibrate.IsEnabled = false;
            CalibBanner.Visibility = Visibility.Visible;
            CalibBanner.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(27, 58, 92));
            CalibBanner.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(59, 130, 246));
            CalibBannerText.Text = Loc.Get("CalibRunningBanner");
        }
        else if (pendingCal is not null)
        {
            BtnCalibrate.Content = pendingCal == "Manuell angefordert" ? Loc.Get("BtnCalibrationQueued") : Loc.Get("BtnCalibrate");
            BtnCalibrate.IsEnabled = true;
            CalibBanner.Visibility = Visibility.Visible;
            CalibBanner.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(56, 44, 16));
            CalibBanner.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(180, 130, 30));
            CalibBannerText.Text = Loc.Fmt("CalibPendingBannerFmt", Loc.CalibrationReason(pendingCal));
        }
        else
        {
            BtnCalibrate.Content = Loc.Get("BtnCalibrate");
            BtnCalibrate.IsEnabled = true;
            CalibBanner.Visibility = Visibility.Collapsed;
        }

        // Alert banner
        if (paused)
        {
            AlertBanner.Visibility = Visibility.Visible;
            AlertBannerText.Text = string.IsNullOrWhiteSpace(s.Message) ? Loc.Fmt("PausedAtSlotFmt", s.Position) : s.Message;
            bool preferInPlace = s.PauseReason is PauseReason.Transport or PauseReason.DeviceLost;
            BtnResumeInPlace.Visibility = s.PauseReason is PauseReason.Transport or PauseReason.DeviceLost or PauseReason.User ? Visibility.Visible : Visibility.Collapsed;
            BtnResumeInPlace.FontWeight = preferInPlace ? FontWeights.Bold : FontWeights.Normal;
            BtnResumeRetry.FontWeight = preferInPlace ? FontWeights.Normal : FontWeights.Bold;
            BtnResumeRetry.Content = preferInPlace ? Loc.Get("BtnResumeRetryTransport") : Loc.Get("BtnResumeRetry");
        }
        else
        {
            AlertBanner.Visibility = Visibility.Collapsed;
        }

        // Giant live header
        LiveProgressBar.IsIndeterminate = s.IsCalibrating;
        if (s.State != EngineState.Idle)
        {
            string runStatus = s.IsCalibrating ? Loc.Get("LiveMagStatusCalibrating")
                : paused ? Loc.Get("LiveMagStatusPaused")
                : Loc.Get("LiveMagStatusRunning");
            LiveMagTitle.Text = $"{s.MagazineName} ({runStatus})";
            LivePosBig.Text = Loc.Fmt("LiveSlotBigFmt", s.Position);
            LiveCapBig.Text = Loc.Fmt("LiveOfCapacityFmt", s.Capacity);
            int handled = s.Scanned + s.Empty;
            double pct = s.Capacity > 0 ? Math.Clamp(100.0 * (handled + s.SlideProgress) / s.Capacity, 0, 100) : 0;
            LiveProgressBar.Value = pct;
            LiveCountsText.Text = Loc.Fmt("LiveCountsFmt", s.Scanned, s.Empty)
                + (s.SecondsPerSlide is { } sp ? Loc.Fmt("LiveAvgSecFmt", sp) : "");
            LiveSlideProgressText.Text = s.IsCalibrating ? Loc.Get("LiveCalibrating")
                : busy ? Loc.Fmt("LiveSlidePctFmt", s.SlideProgress * 100)
                : Loc.Get("LivePaused");

            if (s.FinishAt is { } fin)
            {
                LiveFinishBig.Text = fin.ToLocalTime().ToString("HH:mm");
                int mins = (int)Math.Ceiling(Math.Max(0, (fin - DateTimeOffset.Now).TotalMinutes));
                LiveRemainingText.Text = Loc.Fmt("LiveRemainingFmt", mins);
            }
            else
            {
                LiveFinishBig.Text = "–";
                LiveRemainingText.Text = paused ? Loc.Get("LiveEstimatePaused") : Loc.Get("LiveMeasuring");
            }
        }
        else
        {
            LiveMagTitle.Text = string.IsNullOrWhiteSpace(s.Message) ? Loc.Get("LiveIdleTitle") : s.Message;
            LivePosBig.Text = Loc.Get("LiveReadyBig");
            LiveCapBig.Text = "";
            LiveFinishBig.Text = "–";
            LiveRemainingText.Text = "";
            LiveProgressBar.Value = 0;
            LiveCountsText.Text = s.DeviceConnected ? Loc.Get("LiveScannerReady") : Loc.Get("LiveTurnOnScanner");
            LiveSlideProgressText.Text = "";
        }

        // Live preview image + filmstrip (reload only when last scanned slide changes!)
        string? imgKey = s.OrderId is not null && s.MagazineNumber is not null && s.LastScannedPosition is not null
            ? $"{s.OrderId}/{s.MagazineNumber}/{s.LastScannedPosition}"
            : null;
        if (imgKey is not null && imgKey != _lastLiveImageKey)
        {
            _lastLiveImageKey = imgKey;
            var order = _store.Find(s.OrderId!);
            var mag = order?.Magazine(s.MagazineNumber!.Value);
            if (order is not null && mag is not null)
            {
                string previewPath = _store.PreviewPath(order, mag, s.LastScannedPosition!.Value);
                var bmp = LoadBitmapSafe(previewPath, decodeWidth: 1000);
                if (bmp is not null)
                {
                    LivePreviewImage.Source = bmp;
                    LivePreviewPlaceholder.Visibility = Visibility.Collapsed;
                    LivePreviewCaption.Text = Loc.Fmt("LivePreviewCaptionFmt", mag.Name, s.LastScannedPosition.Value);
                    LivePreviewCaptionBorder.Visibility = Visibility.Visible;
                }
                RefreshFilmstrip(order, mag);
                if (_selectedOrderId == order.Id && _selectedMagNumber == mag.Number && MainTabs.SelectedIndex == 1)
                {
                    RefreshReviewGrid();
                }
            }
        }

        UpdateFooter(s);
    }

    private void RefreshFilmstrip(Order order, Magazine mag)
    {
        var recent = mag.Slides
            .Where(x => x.State == SlideState.Scanned)
            .OrderByDescending(x => x.Position)
            .Take(6)
            .Reverse()
            .Select(x => new FilmstripItem(
                $"#{x.Position:D3}",
                LoadBitmapSafe(_store.ThumbPath(order, mag, x.Position), decodeWidth: 160)))
            .ToList();
        FilmstripList.ItemsSource = recent;
    }

    private void RefreshMagazineList()
    {
        bool hideDone = ChkHideDone.IsChecked == true;
        var items = _store.Orders
            .SelectMany(o => o.Magazines
                .Where(m => !hideDone || m.State != MagazineState.Done)
                .OrderByDescending(m => m.Number)
                .Select(m => new MagazineListItem(
                    o.Id, m.Number,
                    m.Name,
                    Loc.Fmt("MagSubtitleFmt", m.ScannedCount, m.EffectiveCount, m.EmptyCount, o.Settings.Dpi),
                    FormatState(m.State),
                    StateBrush(m.State),
                    m.State is MagazineState.Open or MagazineState.Interrupted or MagazineState.Paused)))
            .ToList();

        string? keepOrder = _selectedOrderId;
        int? keepMag = _selectedMagNumber;
        MagazineList.ItemsSource = items;

        if (keepOrder is not null && keepMag is not null)
        {
            var match = items.FirstOrDefault(x => x.OrderId == keepOrder && x.Number == keepMag);
            if (match is not null)
            {
                MagazineList.SelectedItem = match;
                return;
            }
        }
        if (items.Count > 0)
        {
            MagazineList.SelectedIndex = 0;
        }
        else
        {
            _selectedOrderId = null;
            _selectedMagNumber = null;
            _selectedSlidePos = null;
            BtnContinueMag.IsEnabled = false;
            BtnOpenMagFolder.IsEnabled = false;
            BtnRemoveMag.IsEnabled = false;
            ClearReviewTab();
        }
    }

    private void ClearReviewTab()
    {
        ReviewHeaderTitle.Text = Loc.Get("ReviewSelectHint");
        ReviewHeaderStats.Text = "";
        BtnUndoAutoRotAll.Visibility = Visibility.Collapsed;
        BtnRenameMag.Visibility = Visibility.Collapsed;
        BtnPurgeRaw.Visibility = Visibility.Collapsed;
        BtnMarkReviewed.IsEnabled = false;
        SlideGrid.ItemsSource = null;
        InspectPreviewImage.Source = null;
        InspectInfoText.Text = Loc.Get("InspectHint");
        BtnRotLeft.IsEnabled = BtnRot180.IsEnabled = BtnRotRight.IsEnabled = false;
        BtnUndoAutoRotSlide.Visibility = Visibility.Collapsed;
        BtnRescan.IsEnabled = BtnMarkEmpty.IsEnabled = false;
    }

    private void RefreshReviewGrid()
    {
        if (_selectedOrderId is null || _selectedMagNumber is null) { ClearReviewTab(); return; }
        var order = _store.Find(_selectedOrderId);
        var mag = order?.Magazine(_selectedMagNumber.Value);
        if (order is null || mag is null) { ClearReviewTab(); return; }

        int? keepSlidePos = _selectedSlidePos;
        string dustLabel = order.Settings.Dust switch
        {
            DustLevel.Off => Loc.Get("DustOff"),
            DustLevel.Strong => Loc.Get("DustStrong"),
            _ => Loc.Get("DustNormal")
        };
        ReviewHeaderTitle.Text = Loc.Fmt("ReviewHeaderTitleFmt", mag.Name, order.Settings.Dpi, dustLabel);
        string autoStat = mag.AutoRotatedCount > 0 ? Loc.Fmt("ReviewAutoRotatedStatFmt", mag.AutoRotatedCount) : "";
        ReviewHeaderStats.Text = Loc.Fmt("ReviewHeaderStatsFmt", mag.ScannedCount, mag.EmptyCount, mag.FailedCount, FormatState(mag.State)) + autoStat;
        BtnUndoAutoRotAll.Visibility = mag.AutoRotatedCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (mag.AutoRotatedCount > 0)
            BtnUndoAutoRotAll.Content = Loc.Fmt("BtnUndoAutoRotateAllFmt", mag.AutoRotatedCount);
        bool isActiveMag = mag.State is MagazineState.Running or MagazineState.Paused;
        BtnRenameMag.Visibility = !isActiveMag ? Visibility.Visible : Visibility.Collapsed;
        bool canPurge = !isActiveMag
                        && _store.MeasureRawAndPreview(order, mag, includePreviews: true).Files > 0;
        BtnPurgeRaw.Visibility = canPurge ? Visibility.Visible : Visibility.Collapsed;
        BtnMarkReviewed.IsEnabled = mag.State is MagazineState.NeedsReview or MagazineState.Done;
        BtnMarkReviewed.Content = mag.State == MagazineState.Done ? Loc.Get("BtnUnmarkReviewed") : Loc.Get("BtnMarkReviewed");

        var tiles = new List<SlideTileItem>(mag.EffectiveCount);
        for (int p = 1; p <= mag.EffectiveCount; p++)
        {
            var rec = mag.Slide(p);
            BitmapSource? thumb = rec.State == SlideState.Scanned
                ? LoadBitmapSafe(_store.ThumbPath(order, mag, p), decodeWidth: 160)
                : null;
            string center = rec.State switch
            {
                SlideState.Empty => Loc.Get("SlideEmpty"),
                SlideState.Failed => Loc.Get("SlideFailed"),
                SlideState.Pending => Loc.Get("SlidePending"),
                _ => ""
            };
            string flag = (rec.AutoRotated, rec.Flags.Count > 0) switch
            {
                (true, true) => "↻ auto ⚠",
                (true, false) => "↻ auto",
                (false, true) => "⚠",
                _ => ""
            };
            var border = rec.State switch
            {
                SlideState.Failed => new SolidColorBrush(System.Windows.Media.Color.FromRgb(220, 68, 55)),
                SlideState.Empty => new SolidColorBrush(System.Windows.Media.Color.FromRgb(75, 85, 99)),
                _ when rec.AutoRotated => new SolidColorBrush(System.Windows.Media.Color.FromRgb(56, 189, 248)),
                _ when rec.Flags.Count > 0 => new SolidColorBrush(System.Windows.Media.Color.FromRgb(234, 179, 8)),
                _ => new SolidColorBrush(System.Windows.Media.Color.FromRgb(45, 55, 72))
            };
            border.Freeze();
            tiles.Add(new SlideTileItem(p, $"#{p:D3}", center, flag, thumb, border));
        }
        SlideGrid.ItemsSource = tiles;
        if (keepSlidePos is { } sp && sp >= 1 && sp <= tiles.Count)
        {
            SlideGrid.SelectedIndex = sp - 1;
        }
    }

    private void RefreshLog()
    {
        LogTextBox.Text = string.Join(Environment.NewLine, _log.Tail(200));
        LogTextBox.ScrollToEnd();
    }

    private string GetStatusboardUrl()
    {
        var s = _settingsStore.Current;
        return s.StatusboardInLan ? $"http://{_localIp}:{s.Port}/status" : $"{_runInfo.Url}/status";
    }

    private void UpdateFooter(EngineStatus? status = null)
    {
        var s = _settingsStore.Current;
        var st = status ?? _engine.GetStatus();
        string statusUrl = GetStatusboardUrl();
        string alertHint = !string.IsNullOrWhiteSpace(s.Engine.NtfyUrl) ? Loc.Get("FooterNtfyActive") : "";
        FooterApiRun.Text = $"API: {_runInfo.Url}";
        if (FooterStatusUrlRun.Text != statusUrl)
        {
            FooterStatusUrlRun.Text = statusUrl;
            FooterStatusLink.NavigateUri = new Uri(statusUrl);
        }
        FooterAlertRun.Text = alertHint;
        FooterLeftText.ToolTip = Loc.Fmt("FooterTooltipFmt", _runInfo.Url, statusUrl, alertHint);
        string? pendingCal = ResolvePendingCalibrationReason(st);
        string calText = st.IsCalibrating
            ? Loc.Get("FooterCalRunning")
            : st.LastCalibratedAt is { } cal
                ? (pendingCal is not null ? Loc.Fmt("FooterCalTimeNextFmt", cal.ToLocalTime().ToString("HH:mm")) : Loc.Fmt("FooterCalTimeFmt", cal.ToLocalTime().ToString("HH:mm")))
                : (pendingCal is not null ? Loc.Get("FooterCalBeforeNext") : Loc.Get("FooterCalPending"));
        long mb = Process.GetCurrentProcess().WorkingSet64 / (1024 * 1024);
        FooterRightText.Text = Loc.Fmt("FooterDataFmt", _runInfo.Simulator ? "SIMULATOR · " : "", calText, mb, _runInfo.DataRoot);
    }

    private string? ResolvePendingCalibrationReason(EngineStatus s)
    {
        if (s.IsCalibrating) return null;
        if (s.PendingCalibrationReason is not null) return s.PendingCalibrationReason;
        if (s.DeviceConnected && s.CalibratedKey is not null && s.State == EngineState.Idle)
        {
            if (DpiCombo.SelectedItem is ComboBoxItem dpiItem && DustCombo.SelectedItem is ComboBoxItem dustItem
                && int.TryParse(dpiItem.Tag?.ToString(), out int dpi)
                && Enum.TryParse<DustLevel>(dustItem.Tag?.ToString(), out var dust))
            {
                string key = $"dpi={dpi};ir={(dust != DustLevel.Off ? 1 : 0)}";
                if (key != s.CalibratedKey) return "Auflösung/IR geändert";
            }
        }
        return null;
    }

    // ---------------------------------------------------------------- actions

    private void OnCapPreset(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button b && b.Content is string text) CapacityBox.Text = text;
    }

    private void OnStartBatch(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!int.TryParse(CapacityBox.Text, out int cap) || cap is < 1 or > 200)
                throw new ArgumentException(Loc.Get("ErrCapacityRange"));

            var scanSettings = ReadQuickStartSettings();
            _settingsStore.Current.Defaults = scanSettings.Clone();
            _settingsStore.Current.DefaultCapacity = cap;
            _settingsStore.Save();

            string group = _settingsStore.Current.DefaultBatchGroup;
            var order = _store.GetOrCreateBatchGroup(group, scanSettings);
            order.Settings = scanSettings;
            _store.Save(order);

            string name = string.IsNullOrWhiteSpace(MagNameBox.Text) ? _store.SuggestNextMagazineName(group) : MagNameBox.Text.Trim();
            var mag = _store.AddMagazine(order, name, cap);

            _selectedOrderId = order.Id;
            _selectedMagNumber = mag.Number;
            _lastLiveImageKey = null;

            _engine.StartMagazine(order.Id, mag.Number);
            SuggestNextName();
            MainTabs.SelectedIndex = 0;
            RefreshAll();
        }
        catch (Exception ex)
        {
            ShowError(Loc.Get("ErrStartFailed"), ex.Message);
        }
    }

    private async void OnScanCurrentSlide(object sender, RoutedEventArgs e)
    {
        if (_selectedOrderId is null || _selectedMagNumber is null)
        {
            ShowError(Loc.Get("ErrNoMagTitle"), Loc.Get("ErrNoMagMsg"));
            return;
        }
        var order = _store.Find(_selectedOrderId);
        var mag = order?.Magazine(_selectedMagNumber.Value);
        if (order is null || mag is null) return;

        var status = _engine.GetStatus();
        int targetPos = ResolveSingleScanSlot(mag, status.ScannerPosition);
        if (mag.Slide(targetPos).State == SlideState.Scanned)
        {
            var answer = System.Windows.MessageBox.Show(
                Loc.Fmt("ConfirmOverwriteMsgFmt", targetPos, mag.Name),
                Loc.Get("ConfirmOverwriteTitle"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes) return;
        }

        try
        {
            var scanSettings = ReadQuickStartSettings();
            _lastLiveImageKey = null;
            MainTabs.SelectedIndex = 0;
            await _engine.ScanCurrentSlideAsync(order.Id, mag.Number, targetPos, scanSettings, keepIfEmpty: true);
            RefreshAll();
            RefreshReviewGrid();
        }
        catch (Exception ex)
        {
            ShowError(Loc.Get("ErrSingleScanFailed"), ex.Message);
        }
    }

    private void UpdateScanCurrentTooltip(EngineStatus s)
    {
        if (_selectedOrderId is null || _selectedMagNumber is null)
        {
            BtnScanCurrent.ToolTip = Loc.Get("TipScanCurrentNone");
            return;
        }
        var mag = _store.Find(_selectedOrderId)?.Magazine(_selectedMagNumber.Value);
        if (mag is null) return;
        int targetPos = ResolveSingleScanSlot(mag, s.ScannerPosition);
        BtnScanCurrent.ToolTip = Loc.Fmt("TipScanCurrentFmt", targetPos, mag.Name);
    }

    private static int ResolveSingleScanSlot(Magazine mag, int? scannerPos)
    {
        if (scannerPos is { } sp && sp >= 1 && sp <= mag.Capacity)
        {
            // If firmware counter saturated at 100 on a >100 tray and slot 100 is already scanned, pick the next open slot.
            if (sp >= 100 && mag.Slide(sp).State == SlideState.Scanned && mag.FirstOpenPosition() is { } open && open > sp)
                return open;
            return sp;
        }
        return mag.FirstOpenPosition() ?? 1;
    }

    private void OnContinueSelectedMagazine(object sender, RoutedEventArgs e)
    {
        if (_selectedOrderId is null || _selectedMagNumber is null) return;
        try
        {
            _engine.StartMagazine(_selectedOrderId, _selectedMagNumber.Value);
            MainTabs.SelectedIndex = 0;
            RefreshAll();
        }
        catch (Exception ex)
        {
            ShowError(Loc.Get("ErrContinueFailed"), ex.Message);
        }
    }

    private void OnPause(object sender, RoutedEventArgs e) => _engine.RequestPause();
    private void OnStop(object sender, RoutedEventArgs e) => _engine.Stop();
    private void OnResumeInPlace(object sender, RoutedEventArgs e) => SafeRun(() => _engine.Resume(ResumeMode.ScanInPlace));
    private void OnResumeRetry(object sender, RoutedEventArgs e) => SafeRun(() => _engine.Resume(ResumeMode.RetryCurrent));
    private void OnResumeSkip(object sender, RoutedEventArgs e) => SafeRun(() => _engine.Resume(ResumeMode.SkipCurrent));

    private async void OnConnect(object sender, RoutedEventArgs e)
    {
        BtnConnect.IsEnabled = false;
        try
        {
            if (await _engine.ConnectAsync() is { } err) ShowError(Loc.Get("ErrConnectFailed"), err);
        }
        finally
        {
            BtnConnect.IsEnabled = true;
            RefreshLiveStatus();
        }
    }

    private async void OnPrevSlide(object sender, RoutedEventArgs e) => await RunDeviceCommand((d, ct) => d.PreviousSlideAsync(ct));
    private async void OnNextSlide(object sender, RoutedEventArgs e) => await RunDeviceCommand((d, ct) => d.NextSlideAsync(ct));
    private async void OnReloadMagazine(object sender, RoutedEventArgs e) => await RunDeviceCommand((d, ct) => d.ReloadMagazineAsync(ct));

    private void OnPosStepUp(object sender, RoutedEventArgs e) => AdjustGotoPos(+1);
    private void OnPosStepDown(object sender, RoutedEventArgs e) => AdjustGotoPos(-1);

    private void OnGotoPosKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Up) { AdjustGotoPos(+1); e.Handled = true; }
        else if (e.Key == Key.Down) { AdjustGotoPos(-1); e.Handled = true; }
    }

    private void OnGotoPosWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta == 0) return;
        AdjustGotoPos(e.Delta > 0 ? +1 : -1);
        e.Handled = true;
    }

    private void AdjustGotoPos(int delta)
    {
        int cur = int.TryParse(GotoPosBox.Text, out int v) ? v : (_lastSyncedPos ?? 1);
        int next = Math.Clamp(cur + delta, 1, 200);
        GotoPosBox.Text = next.ToString();
    }

    private async void OnGotoSlide(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(GotoPosBox.Text, out int pos) || pos < 1) { ShowError(Loc.Get("ErrInvalidSlotTitle"), Loc.Get("ErrInvalidSlotMin1")); return; }
        _lastSyncedPos = null;
        await RunDeviceCommand((d, ct) => d.GoToSlideAsync(pos, ct));
    }

    private async void OnSetPositionCounter(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(GotoPosBox.Text, out int pos) || pos is < 1 or > 200)
        {
            ShowError(Loc.Get("ErrInvalidSlotTitle"), Loc.Get("ErrInvalidSlotRange"));
            return;
        }
        _lastSyncedPos = null;
        await RunDeviceCommand((d, ct) => d.SetPositionCounterAsync(pos, ct));
    }

    private void OnCalibrate(object sender, RoutedEventArgs e)
    {
        _engine.RequestCalibration();
        _log.Add("Calibration queued for next slide.");
        if (MainTabs.SelectedIndex == 2) RefreshLog();
    }

    private async Task RunDeviceCommand(Func<IScannerDevice, CancellationToken, Task> cmd)
    {
        try
        {
            await _engine.DeviceCommandAsync(cmd);
        }
        catch (Exception ex)
        {
            ShowError(Loc.Get("ErrDeviceCmdFailed"), ex.Message);
        }
    }

    private void OnMagazineSelected(object sender, SelectionChangedEventArgs e)
    {
        if (MagazineList.SelectedItem is not MagazineListItem item) return;
        if (_selectedOrderId != item.OrderId || _selectedMagNumber != item.Number)
            _selectedSlidePos = null;
        _selectedOrderId = item.OrderId;
        _selectedMagNumber = item.Number;
        var s = _engine.GetStatus();
        BtnContinueMag.IsEnabled = item.CanContinue && s.State == EngineState.Idle;
        BtnOpenMagFolder.IsEnabled = true;
        BtnRemoveMag.IsEnabled = !(s.State != EngineState.Idle && s.OrderId == item.OrderId && s.MagazineNumber == item.Number);
        BtnScanCurrent.IsEnabled = s.State == EngineState.Idle && s.DeviceConnected;
        UpdateScanCurrentTooltip(s);
        RefreshReviewGrid();
    }

    private void OnHideDoneChanged(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings || !IsLoaded) return;
        _settingsStore.Current.HideDoneMagazines = ChkHideDone.IsChecked == true;
        try { _settingsStore.Save(); }
        catch (IOException) { }
        RefreshMagazineList();
    }

    private void OnRenameMagazine(object sender, RoutedEventArgs e)
    {
        if (_selectedOrderId is null || _selectedMagNumber is null) return;
        var order = _store.Find(_selectedOrderId);
        var mag = order?.Magazine(_selectedMagNumber.Value);
        if (order is null || mag is null) return;

        string? next = PromptRenameDialog(mag.Name);
        if (string.IsNullOrWhiteSpace(next) || string.Equals(next.Trim(), mag.Name, StringComparison.Ordinal)) return;

        try
        {
            _engine.RenameMagazine(order.Id, mag.Number, next.Trim());
            RefreshAll();
            RefreshReviewGrid();
            SuggestNextName();
        }
        catch (Exception ex) { ShowError(Loc.Get("ErrRenameMagFailed"), ex.Message); }
    }

    private string? PromptRenameDialog(string currentName)
    {
        var dlg = new Window
        {
            Title = Loc.Get("RenameDialogTitle"),
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            SizeToContent = SizeToContent.Height,
            Width = 420
        };
        var input = new System.Windows.Controls.TextBox { Text = currentName, Margin = new Thickness(0, 8, 0, 14) };
        var btnOk = new System.Windows.Controls.Button { Content = Loc.Get("BtnSave"), IsDefault = true, Padding = new Thickness(16, 6, 16, 6) };
        var btnCancel = new System.Windows.Controls.Button { Content = Loc.Get("BtnCancel"), IsCancel = true, Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 0) };
        btnOk.Click += (_, _) => { dlg.DialogResult = true; };

        var btnRow = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right };
        btnRow.Children.Add(btnCancel);
        btnRow.Children.Add(btnOk);

        var body = new StackPanel { Margin = new Thickness(16) };
        body.Children.Add(new TextBlock { Text = Loc.Get("RenameDialogPrompt"), TextWrapping = TextWrapping.Wrap });
        body.Children.Add(input);
        body.Children.Add(btnRow);
        dlg.Content = body;
        dlg.Loaded += (_, _) => { input.Focus(); input.SelectAll(); };

        return dlg.ShowDialog() == true ? input.Text : null;
    }

    private void OnRemoveMagazineFromList(object sender, RoutedEventArgs e)
    {
        if (_selectedOrderId is null || _selectedMagNumber is null) return;
        var order = _store.Find(_selectedOrderId);
        var mag = order?.Magazine(_selectedMagNumber.Value);
        if (order is null || mag is null) return;

        var answer = System.Windows.MessageBox.Show(
            Loc.Fmt("ConfirmRemoveMagMsgFmt", mag.Name),
            Loc.Get("ConfirmRemoveMagTitle"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;

        try
        {
            _engine.RemoveMagazineFromList(order.Id, mag.Number);
            _selectedOrderId = null;
            _selectedMagNumber = null;
            _selectedSlidePos = null;
            RefreshAll();
            SuggestNextName();
        }
        catch (Exception ex) { ShowError(Loc.Get("ErrRemoveMagFailed"), ex.Message); }
    }

    private void OnPurgeRawFiles(object sender, RoutedEventArgs e)
    {
        if (_selectedOrderId is null || _selectedMagNumber is null) return;
        var order = _store.Find(_selectedOrderId);
        var mag = order?.Magazine(_selectedMagNumber.Value);
        if (order is null || mag is null) return;

        var (files, bytes) = _store.MeasureRawAndPreview(order, mag, includePreviews: true);
        if (files == 0)
        {
            System.Windows.MessageBox.Show(Loc.Get("PurgeNothingMsg"), Loc.Get("BtnPurgeRaw"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        string sizeText = bytes >= 1024L * 1024 * 1024
            ? $"{bytes / (1024.0 * 1024 * 1024):0.00} GB"
            : $"{bytes / (1024.0 * 1024):0.1} MB";

        var answer = System.Windows.MessageBox.Show(
            Loc.Fmt("ConfirmPurgeRawMsgFmt", mag.Name, files, sizeText),
            Loc.Get("ConfirmPurgeRawTitle"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;

        try
        {
            _engine.PurgeRawFiles(order.Id, mag.Number, includePreviews: true);
            RefreshAll();
            RefreshReviewGrid();
        }
        catch (Exception ex) { ShowError(Loc.Get("ErrPurgeRawFailed"), ex.Message); }
    }

    private void OnSlideSelected(object sender, SelectionChangedEventArgs e)
    {
        if (SlideGrid.SelectedItem is not SlideTileItem tile || _selectedOrderId is null || _selectedMagNumber is null) return;
        _selectedSlidePos = tile.Position;
        var order = _store.Find(_selectedOrderId);
        var mag = order?.Magazine(_selectedMagNumber.Value);
        if (order is null || mag is null) return;
        var rec = mag.Slide(tile.Position);

        InspectPreviewImage.Source = rec.State == SlideState.Scanned
            ? (LoadBitmapSafe(_store.PreviewPath(order, mag, tile.Position), decodeWidth: 600)
               ?? LoadBitmapSafe(_store.JpegPath(order, mag, tile.Position), decodeWidth: 600))
            : null;
        string flags = rec.Flags.Count > 0 ? Loc.Fmt("InspectFlagsFmt", string.Join(", ", rec.Flags)) : "";
        string autoNote = rec.AutoRotated ? Loc.Fmt("InspectAutoRotatedFmt", rec.AutoRotatedFrom ?? 0) : "";
        string err = !string.IsNullOrWhiteSpace(rec.Error) ? Loc.Fmt("InspectErrorFmt", rec.Error) : "";
        string slideState = rec.State switch
        {
            SlideState.Empty => Loc.Get("SlideEmpty"),
            SlideState.Failed => Loc.Get("SlideFailed"),
            SlideState.Pending => Loc.Get("SlidePending"),
            _ => rec.State.ToString()
        };
        InspectInfoText.Text = Loc.Fmt("InspectInfoFmt", tile.Position, slideState, rec.Rotation) + autoNote + flags + err;

        bool idle = _engine.GetStatus().State == EngineState.Idle;
        bool hasImage = rec.State == SlideState.Scanned;
        BtnRotLeft.IsEnabled = hasImage;
        BtnRot180.IsEnabled = hasImage;
        BtnRotRight.IsEnabled = hasImage;
        BtnUndoAutoRotSlide.Visibility = hasImage && rec.AutoRotated ? Visibility.Visible : Visibility.Collapsed;
        BtnRescan.IsEnabled = idle;
        BtnMarkEmpty.IsEnabled = idle;
    }

    private async void OnSlideGridKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.None || _selectedSlidePos is null) return;
        switch (e.Key)
        {
            case Key.L:
                if (BtnRotLeft.IsEnabled) { e.Handled = true; await RotateSelected(-90); }
                break;
            case Key.R:
                if (BtnRotRight.IsEnabled) { e.Handled = true; await RotateSelected(90); }
                break;
            case Key.F:
            case Key.U:
                if (BtnRot180.IsEnabled) { e.Handled = true; await RotateSelected(180); }
                break;
            case Key.Z:
                if (BtnUndoAutoRotSlide.Visibility == Visibility.Visible) { e.Handled = true; await UndoAutoRotateAsync(_selectedSlidePos); }
                break;
            case Key.Delete:
                if (BtnMarkEmpty.IsEnabled) { e.Handled = true; OnMarkEmptySlide(this, new RoutedEventArgs()); }
                break;
        }
    }

    private async void OnRotateLeft(object sender, RoutedEventArgs e) => await RotateSelected(-90);
    private async void OnRotate180(object sender, RoutedEventArgs e) => await RotateSelected(180);
    private async void OnRotateRight(object sender, RoutedEventArgs e) => await RotateSelected(90);
    private async void OnUndoAutoRotateSlide(object sender, RoutedEventArgs e) => await UndoAutoRotateAsync(_selectedSlidePos);
    private async void OnUndoAutoRotateAll(object sender, RoutedEventArgs e) => await UndoAutoRotateAsync(null);

    private async Task RotateSelected(int delta)
    {
        if (_selectedOrderId is null || _selectedMagNumber is null || _selectedSlidePos is null) return;
        try
        {
            await _engine.RotateSlideAsync(_selectedOrderId, _selectedMagNumber.Value, _selectedSlidePos.Value, delta);
            RefreshReviewGrid();
        }
        catch (Exception ex) { ShowError(Loc.Get("ErrRotateFailed"), ex.Message); }
    }

    private async Task UndoAutoRotateAsync(int? position)
    {
        if (_selectedOrderId is null || _selectedMagNumber is null) return;
        try
        {
            await _engine.UndoAutoRotationAsync(_selectedOrderId, _selectedMagNumber.Value, position);
            RefreshReviewGrid();
        }
        catch (Exception ex) { ShowError(Loc.Get("ErrRotateFailed"), ex.Message); }
    }

    private async void OnRescanSlide(object sender, RoutedEventArgs e)
    {
        if (_selectedOrderId is null || _selectedMagNumber is null || _selectedSlidePos is null) return;
        try
        {
            await _engine.RescanAsync(_selectedOrderId, _selectedMagNumber.Value, _selectedSlidePos.Value, keepIfEmpty: false);
            RefreshReviewGrid();
        }
        catch (Exception ex) { ShowError(Loc.Get("ErrRescanFailed"), ex.Message); }
    }

    private void OnMarkEmptySlide(object sender, RoutedEventArgs e)
    {
        if (_selectedOrderId is null || _selectedMagNumber is null || _selectedSlidePos is null) return;
        SafeRun(() =>
        {
            _engine.MarkEmpty(_selectedOrderId, _selectedMagNumber.Value, _selectedSlidePos.Value);
            RefreshReviewGrid();
        });
    }

    private void OnMarkReviewed(object sender, RoutedEventArgs e)
    {
        if (_selectedOrderId is null || _selectedMagNumber is null) return;
        SafeRun(() =>
        {
            var mag = _store.Find(_selectedOrderId)?.Magazine(_selectedMagNumber.Value);
            if (mag is null) return;
            _engine.SetReviewed(_selectedOrderId, _selectedMagNumber.Value, mag.State != MagazineState.Done);
            RefreshAll();
            RefreshReviewGrid();
        });
    }

    private void OnRefreshReview(object sender, RoutedEventArgs e) => RefreshReviewGrid();
    private void OnRefreshLog(object sender, RoutedEventArgs e) => RefreshLog();

    private void OnOpenSettings(object sender, RoutedEventArgs e)
    {
        var win = new SettingsWindow(_settingsStore, _notifier) { Owner = this };
        if (win.ShowDialog() == true)
        {
            ApplyDefaultsToQuickStart();
            UpdateFooter();
            SuggestNextName();
        }
    }

    private void OnOpenAbout(object sender, RoutedEventArgs e)
    {
        var st = _engine.GetStatus();
        var win = new AboutWindow(GetStatusboardUrl(), _runInfo.DataRoot, st.DeviceName) { Owner = this };
        win.ShowDialog();
    }

    private void OnOpenExternalLink(object sender, RequestNavigateEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowError(Loc.Get("ErrLinkFailed"), ex.Message);
        }
        e.Handled = true;
    }

    private void OnOpenDataFolder(object sender, RoutedEventArgs e) => OpenFolder(_store.OrdersRoot);
    private void OnOpenLogFolder(object sender, RoutedEventArgs e) => OpenFolder(Path.Combine(_runInfo.DataRoot, "protokoll"));

    private void OnOpenSelectedMagazineFolder(object sender, RoutedEventArgs e)
    {
        if (_selectedOrderId is null || _selectedMagNumber is null) return;
        var order = _store.Find(_selectedOrderId);
        var mag = order?.Magazine(_selectedMagNumber.Value);
        if (order is not null && mag is not null) OpenFolder(_store.MagazineDir(order, mag));
    }

    // ---------------------------------------------------------------- helpers

    private ScanSettings ReadQuickStartSettings()
    {
        int dpi = int.Parse(((ComboBoxItem)DpiCombo.SelectedItem).Tag.ToString()!);
        var dust = Enum.Parse<DustLevel>(((ComboBoxItem)DustCombo.SelectedItem).Tag.ToString()!);
        var subsampling = Enum.Parse<JpegSubsampling>(((ComboBoxItem)SubsamplingCombo.SelectedItem).Tag.ToString()!);
        if (!int.TryParse(JpegQualityBox.Text, out int q) || q is < 1 or > 100)
            throw new ArgumentException(Loc.Get("ErrJpegQualityRange"));
        return new ScanSettings
        {
            Dpi = dpi,
            Dust = dust,
            AutoExposure = ChkAutoExp.IsChecked == true,
            AutoContrast = ChkAutoContrast.IsChecked == true,
            AutoBalance = ChkAutoBalance.IsChecked == true,
            AutoCrop = ChkAutoCrop.IsChecked == true,
            KeepRaw = ChkKeepRaw.IsChecked == true,
            JpegQuality = q,
            JpegSubsampling = subsampling
        };
    }

    private static void SelectComboByTag(System.Windows.Controls.ComboBox combo, string tag)
    {
        foreach (ComboBoxItem item in combo.Items)
        {
            if (string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = item;
                return;
            }
        }
    }

    private static BitmapSource? LoadBitmapSafe(string path, int decodeWidth)
    {
        if (!File.Exists(path)) return null;
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
            bmp.DecodePixelWidth = decodeWidth;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static void OpenFolder(string path)
    {
        Directory.CreateDirectory(path);
        Process.Start(new ProcessStartInfo("explorer.exe", path) { UseShellExecute = true });
    }

    private static void SafeRun(Action action)
    {
        try { action(); }
        catch (Exception ex) { ShowError(Loc.Get("ErrTitle"), ex.Message); }
    }

    private static void ShowError(string title, string message) =>
        System.Windows.MessageBox.Show(message, title, MessageBoxButton.OK, MessageBoxImage.Warning);

    private static string FormatState(MagazineState state) => state switch
    {
        MagazineState.Open => Loc.Get("StateOpen"),
        MagazineState.Running => Loc.Get("StateRunning"),
        MagazineState.Paused => Loc.Get("StatePaused"),
        MagazineState.Interrupted => Loc.Get("StateInterrupted"),
        MagazineState.NeedsReview => Loc.Get("StateNeedsReview"),
        MagazineState.Done => Loc.Get("StateDone"),
        _ => state.ToString()
    };

    private static SolidColorBrush StateBrush(MagazineState state)
    {
        var c = state switch
        {
            MagazineState.Running => System.Windows.Media.Color.FromRgb(28, 128, 72),
            MagazineState.Paused => System.Windows.Media.Color.FromRgb(210, 130, 15),
            MagazineState.Interrupted => System.Windows.Media.Color.FromRgb(185, 65, 50),
            MagazineState.NeedsReview => System.Windows.Media.Color.FromRgb(37, 99, 235),
            MagazineState.Done => System.Windows.Media.Color.FromRgb(64, 74, 88),
            _ => System.Windows.Media.Color.FromRgb(90, 98, 110)
        };
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static string GetLocalIp()
    {
        try
        {
            using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, 0);
            s.Connect("8.8.8.8", 65530);
            return ((IPEndPoint)s.LocalEndPoint!).Address.ToString();
        }
        catch { return "localhost"; }
    }

    private sealed record MagazineListItem(
        string OrderId, int Number, string Title, string Subtitle, string StateLabel, SolidColorBrush BadgeColor, bool CanContinue);

    private sealed record FilmstripItem(string Label, BitmapSource? Thumbnail);

    private sealed record SlideTileItem(
        int Position, string PosLabel, string CenterTag, string FlagLabel, BitmapSource? Thumbnail, SolidColorBrush BorderColor);
}
