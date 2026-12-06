using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

namespace GamerX.App;

public partial class EditorDialogWindow : Window
{
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwcpRound = 2;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int attrValue, int attrSize);

    public EditorDialogWindow(string title, UIElement body, double width, double height, bool resizable = true)
    {
        InitializeComponent();
        Title = title;
        DialogTitleText.Text = title;
        Width = width;
        Height = height;
        ResizeMode = resizable ? ResizeMode.CanResize : ResizeMode.NoResize;
        BodyHost.Content = body;

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != nint.Zero)
            {
                int round = DwmwcpRound;
                try { DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref round, sizeof(int)); } catch { }
            }
        };
    }

    public void DetachBody()
    {
        BodyHost.Content = null;
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
    }
}
