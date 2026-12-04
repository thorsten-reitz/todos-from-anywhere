using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Markup;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace TodosFromAnywhere;

internal static class WindowUi
{
    internal static void UpdateTextScale()
    {
        object? value = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Accessibility", "TextScaleFactor", 100);
        double scale = value is int percent ? Math.Clamp(percent, 100, 225) / 100.0 : 1;
        var resources = Application.Current.Resources;
        resources["SmallSize"] = 14 * scale;
        resources["BodySize"] = 16 * scale;
        resources["HeadingSize"] = 28 * scale;
    }

    internal static void Fit(Window window, double? heightFraction = null)
    {
        window.Language = XmlLanguage.GetLanguage(CultureInfo.CurrentCulture.IetfLanguageTag);
        double minimumHeight = window.MinHeight;
        void FitWorkArea()
        {
            var handle = new WindowInteropHelper(window).Handle;
            if (handle == IntPtr.Zero)
                return;

            var screen = Forms.Screen.FromHandle(handle);
            DpiScale dpi = VisualTreeHelper.GetDpi(window);
            double workHeight = screen.WorkingArea.Height / dpi.DpiScaleY;
            if (heightFraction is double fraction)
            {
                double cap = Math.Floor(Math.Min(workHeight, screen.Bounds.Height * fraction / dpi.DpiScaleY));
                window.MinHeight = Math.Min(minimumHeight, cap);
                window.MaxHeight = cap;
            }
            else
            {
                window.MaxHeight = Math.Max(minimumHeight, workHeight - 20);
            }
            window.MaxWidth = Math.Max(window.MinWidth, screen.WorkingArea.Width / dpi.DpiScaleX - 20);
        }

        window.SourceInitialized += (_, _) => FitWorkArea();
        window.Loaded += (_, _) => FitWorkArea();
        window.DpiChanged += (_, _) => FitWorkArea();
        if (heightFraction is not null)
            window.LocationChanged += (_, _) => FitWorkArea();
    }

    internal static void BringForward(Window window)
    {
        if (window.WindowState == WindowState.Minimized)
            window.WindowState = WindowState.Normal;
        window.Activate();
    }

    internal static bool RevealFile(string path)
    {
        if (SHParseDisplayName(path, IntPtr.Zero, out IntPtr item, 0, IntPtr.Zero) < 0 || item == IntPtr.Zero)
            return false;
        try
        {
            return SHOpenFolderAndSelectItems(item, 0, IntPtr.Zero, 0) >= 0;
        }
        finally
        {
            Marshal.FreeCoTaskMem(item);
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHParseDisplayName(string name, IntPtr bindContext, out IntPtr item, uint attributes, IntPtr resultAttributes);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHOpenFolderAndSelectItems(IntPtr item, uint count, IntPtr children, uint flags);

    internal static bool OpenLink(Uri url)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true });
            return true;
        }
        catch (Win32Exception) { return false; }
        catch (InvalidOperationException) { return false; }
    }
}
