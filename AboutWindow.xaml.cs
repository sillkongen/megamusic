using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;

namespace MegaMusic;

public partial class AboutWindow : Window
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    public AboutWindow()
    {
        InitializeComponent();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        bool dark = IsDarkMode();
        int v = dark ? 1 : 0;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (DwmSetWindowAttribute(hwnd, 20, ref v, 4) != 0)
            DwmSetWindowAttribute(hwnd, 19, ref v, 4);
    }

    private static bool IsDarkMode()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return (int)(key?.GetValue("AppsUseLightTheme") ?? 1) == 0;
        }
        catch { return false; }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
