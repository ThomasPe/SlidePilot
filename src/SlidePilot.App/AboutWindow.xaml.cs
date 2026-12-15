using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Navigation;

namespace SlidePilot.App;

public partial class AboutWindow : Window
{
    public AboutWindow(string statusUrl, string dataRoot, string deviceName)
    {
        InitializeComponent();

        var asm = Assembly.GetExecutingAssembly();
        string version = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                         ?? asm.GetName().Version?.ToString(3)
                         ?? "1.0.0";
        int plus = version.IndexOf('+');
        if (plus > 0) version = version[..plus];

        VersionText.Text = Loc.Fmt("AboutVersionFmt", version);
        StatusUrlLink.NavigateUri = new Uri(statusUrl);
        StatusUrlRun.Text = statusUrl;
        EnvInfoText.Text = Loc.Fmt("AboutEnvInfoFmt", RuntimeInformation.FrameworkDescription, deviceName, dataRoot);
    }

    private void OnNavigate(object sender, RequestNavigateEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(ex.Message, Loc.Get("ErrLinkFailed"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        e.Handled = true;
    }
}
