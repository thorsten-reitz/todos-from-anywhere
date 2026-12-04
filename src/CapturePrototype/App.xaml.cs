using System;
using System.Drawing;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using Forms = System.Windows.Forms;

namespace CapturePrototype;

public partial class App : Application
{
    private const int HotkeyId = 1;
    private HwndSource? _host;
    private Forms.NotifyIcon? _tray;
    private Forms.ContextMenuStrip? _menu;
    private Mutex? _instance;
    private ReviewWindow? _review;
    private bool _registered;
    private bool _busy;
    private bool _exitRequested;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        _instance = new Mutex(true, @"Local\TODOsFromAnywhere.CapturePilot", out bool first);
        if (!first)
        {
            MessageBox.Show("The capture prototype is already running in the system tray.");
            Shutdown();
            return;
        }

        _host = new HwndSource(new HwndSourceParameters("TODOs Capture")
        {
            ParentWindow = new IntPtr(-3), // HWND_MESSAGE
            WindowStyle = 0
        });
        _host.AddHook(OnWindowMessage);
        _registered = Native.RegisterHotKey(_host.Handle, HotkeyId, 0x4003, 0x79); // No-repeat, Ctrl+Alt, F10.
        string shortcut = _registered ? "Ctrl+Alt+F10 is ready" : "Ctrl+Alt+F10 is unavailable";
        _menu = new Forms.ContextMenuStrip();
        _menu.Items.Add(new Forms.ToolStripMenuItem(shortcut) { Enabled = false });
        _menu.Items.Add("Capture in 3 seconds", null, (_, _) => StartCapture(delayed: true));
        _menu.Items.Add("Exit", null, (_, _) => RequestExit());
        _tray = new Forms.NotifyIcon
        {
            Text = "TODOs from anywhere · Capture v2",
            Icon = SystemIcons.Application,
            ContextMenuStrip = _menu,
            Visible = true
        };
        _tray.DoubleClick += (_, _) => StartCapture(delayed: true);
        _tray.ShowBalloonTip(3500, "TODOs from anywhere",
            _registered ? "Select text and press Ctrl+Alt+F10." : "Use “Capture in 3 seconds” from the tray menu.",
            Forms.ToolTipIcon.Info);
    }

    private IntPtr OnWindowMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == 0x0312 && wParam.ToInt64() == HotkeyId) // WM_HOTKEY
        {
            handled = true;
            StartCapture(delayed: false);
        }
        return IntPtr.Zero;
    }

    private async void StartCapture(bool delayed)
    {
        if (_review is { IsVisible: true })
        {
            if (_review.WindowState == WindowState.Minimized)
                _review.WindowState = WindowState.Normal;

            _review.Activate();
            return;
        }
        if (_busy || _host is null)
            return;

        _busy = true;
        IntPtr clipboardWindow = _host.Handle;
        try
        {
            if (delayed)
                await Task.Delay(TimeSpan.FromSeconds(3));

            if (Dispatcher.HasShutdownStarted || _exitRequested)
                return;

            SourceWindow source = SourceWindow.FromForeground();
            CaptureResult result = source.Handle == IntPtr.Zero || source.ProcessId == (uint)Environment.ProcessId
                ? CaptureResult.Manual(source, null, "Return to the source app, select text, then try again.")
                : await Capture.ReadAsync(source, clipboardWindow);

            if (Dispatcher.HasShutdownStarted || _exitRequested)
                return;

            _review = new ReviewWindow(result);
            _review.Closed += (_, _) => _review = null;
            _review.Show();
            _review.Activate();
        }
        catch (Exception ex)
        {
            if (!Dispatcher.HasShutdownStarted)
                MessageBox.Show($"Capture could not finish ({ex.GetType().Name}). Try again from the source app.",
                    "TODOs from anywhere", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        finally
        {
            _busy = false;
            if (_exitRequested && !Dispatcher.HasShutdownStarted)
                Shutdown();
        }
    }

    private void RequestExit()
    {
        if (_busy)
            _exitRequested = true;
        else
            Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_registered && _host is not null)
            Native.UnregisterHotKey(_host.Handle, HotkeyId);
        if (_tray is not null)
        {
            _tray.Visible = false;
            _tray.Dispose();
        }
        _menu?.Dispose();
        _host?.Dispose();
        _instance?.Dispose();
        base.OnExit(e);
    }
}
