using System.Windows;
using System.Windows.Controls;
using SlidePilot.Engine;
using WinForms = System.Windows.Forms;

namespace SlidePilot.App;

public partial class SettingsWindow : Window
{
    private readonly AppSettingsStore _store;
    private readonly INotifier _notifier;

    public SettingsWindow(AppSettingsStore store, INotifier notifier)
    {
        InitializeComponent();
        _store = store;
        _notifier = notifier;
        LoadValues();
    }

    private void LoadValues()
    {
        var s = _store.Current;
        var e = s.Engine;
        NtfyBox.Text = e.NtfyUrl ?? "";
        WebhookBox.Text = e.WebhookUrl ?? "";
        ReminderBox.Text = e.ReminderMinutes.ToString();
        DesktopAlertsBox.IsChecked = e.DesktopAlerts;
        DesktopSoundBox.IsChecked = e.DesktopSound;

        VerifyPositionBox.IsChecked = e.VerifyPosition;
        RecalBox.Text = e.RecalibrateAfterPauseMinutes.ToString();
        ConsecEmptyBox.Text = e.StopAfterConsecutiveEmpty.ToString();
        JpegQualityDefaultBox.Text = Math.Clamp(s.Defaults.JpegQuality, 1, 100).ToString();
        foreach (ComboBoxItem item in SubsamplingDefaultCombo.Items)
        {
            if (string.Equals(item.Tag?.ToString(), s.Defaults.JpegSubsampling.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                SubsamplingDefaultCombo.SelectedItem = item;
                break;
            }
        }
        MinFreeGbBox.Text = Math.Max(1, e.MinFreeBytes / (1L << 30)).ToString();

        DataRootBox.Text = s.DataRoot;
        BatchGroupBox.Text = s.DefaultBatchGroup;
        PortBox.Text = s.Port.ToString();
        LanBox.IsChecked = s.StatusboardInLan;
        SimBox.IsChecked = s.UseSimulator;
    }

    private void OnBrowseDataRoot(object sender, RoutedEventArgs e)
    {
        using var dlg = new WinForms.FolderBrowserDialog
        {
            Description = "Datenordner für SlidePilot wählen",
            SelectedPath = DataRootBox.Text
        };
        if (dlg.ShowDialog() == WinForms.DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
        {
            DataRootBox.Text = dlg.SelectedPath;
        }
    }

    private async void OnTestAlert(object sender, RoutedEventArgs e)
    {
        ApplyAlertFieldsOnly();
        TestAlertBtn.IsEnabled = false;
        TestAlertStatus.Text = "Sende Test-Alarm…";
        try
        {
            await _notifier.NotifyAsync(new EngineNotification(
                "pausiert",
                "Test-Alarm von SlidePilot – Benachrichtigung funktioniert.",
                null,
                "Test",
                1,
                DateTimeOffset.Now), CancellationToken.None);
            TestAlertStatus.Text = "Gesendet.";
        }
        catch (Exception ex)
        {
            TestAlertStatus.Text = $"Fehler: {ex.Message}";
        }
        finally
        {
            TestAlertBtn.IsEnabled = true;
        }
    }

    private void ApplyAlertFieldsOnly()
    {
        var e = _store.Current.Engine;
        e.NtfyUrl = string.IsNullOrWhiteSpace(NtfyBox.Text) ? null : NtfyBox.Text.Trim();
        e.WebhookUrl = string.IsNullOrWhiteSpace(WebhookBox.Text) ? null : WebhookBox.Text.Trim();
        e.DesktopAlerts = DesktopAlertsBox.IsChecked == true;
        e.DesktopSound = DesktopSoundBox.IsChecked == true;
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        var s = _store.Current;
        var eng = s.Engine;

        ApplyAlertFieldsOnly();
        if (int.TryParse(ReminderBox.Text, out int rem) && rem >= 1) eng.ReminderMinutes = rem;
        eng.VerifyPosition = VerifyPositionBox.IsChecked == true;
        if (int.TryParse(RecalBox.Text, out int rec) && rec >= 1) eng.RecalibrateAfterPauseMinutes = rec;
        if (int.TryParse(ConsecEmptyBox.Text, out int ce) && ce >= 0) eng.StopAfterConsecutiveEmpty = ce;
        if (int.TryParse(JpegQualityDefaultBox.Text, out int jq) && jq is >= 1 and <= 100) s.Defaults.JpegQuality = jq;
        if (SubsamplingDefaultCombo.SelectedItem is ComboBoxItem subItem && Enum.TryParse<JpegSubsampling>(subItem.Tag?.ToString(), out var sub))
            s.Defaults.JpegSubsampling = sub;
        if (long.TryParse(MinFreeGbBox.Text, out long gb) && gb >= 1) eng.MinFreeBytes = gb << 30;

        if (!string.IsNullOrWhiteSpace(DataRootBox.Text)) s.DataRoot = DataRootBox.Text.Trim();
        if (!string.IsNullOrWhiteSpace(BatchGroupBox.Text)) s.DefaultBatchGroup = BatchGroupBox.Text.Trim();
        if (int.TryParse(PortBox.Text, out int port) && port is >= 1024 and <= 65535) s.Port = port;
        s.StatusboardInLan = LanBox.IsChecked == true;
        s.UseSimulator = SimBox.IsChecked == true;

        _store.Save();
        DialogResult = true;
        Close();
    }
}
