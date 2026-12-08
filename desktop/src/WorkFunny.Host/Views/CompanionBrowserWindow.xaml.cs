using System.Windows;
using Microsoft.Web.WebView2.Wpf;

namespace WorkFunny.Host.Views;

/// <summary>
/// Independent top-level window for popped-out companion browser sessions.
/// Never sets AllowsTransparency=True (incompatible with WebView2 layered HWND).
/// </summary>
public partial class CompanionBrowserWindow : Window
{
    public CompanionBrowserWindow()
    {
        InitializeComponent();
    }

    public WebView2 BrowserWebView => CompanionWebView;

    public event EventHandler? DockBackRequested;

    public void UpdateStatus(string status, string? url, string? detail)
    {
        StatusText.Text = status.StartsWith("handoff:", StringComparison.OrdinalIgnoreCase)
            ? $"需要人工接管：{detail}"
            : string.Equals(status, "blocked", StringComparison.OrdinalIgnoreCase)
                ? $"已拦截：{detail}"
                : status;
        UrlText.Text = url ?? string.Empty;
    }

    private void DockBackButton_Click(object sender, RoutedEventArgs e)
    {
        DockBackRequested?.Invoke(this, EventArgs.Empty);
    }
}
