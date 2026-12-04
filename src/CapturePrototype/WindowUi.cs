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

    internal static void Fit(Window window, IntPtr preferredScreen = default)
    {
        window.Language = XmlLanguage.GetLanguage(CultureInfo.CurrentCulture.IetfLanguageTag);
        void FitWorkArea(IntPtr monitor)
        {
            var screen = Forms.Screen.FromHandle(monitor != IntPtr.Zero ? monitor : new WindowInteropHelper(window).Handle);
            DpiScale dpi = VisualTreeHelper.GetDpi(window);
            window.MaxHeight = Math.Max(window.MinHeight, screen.WorkingArea.Height / dpi.DpiScaleY - 20);
            window.MaxWidth = Math.Max(window.MinWidth, screen.WorkingArea.Width / dpi.DpiScaleX - 20);
        }

        window.Loaded += (_, _) => FitWorkArea(preferredScreen);
        window.DpiChanged += (_, _) => FitWorkArea(IntPtr.Zero);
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
