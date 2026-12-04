using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using TodosFromAnywhere.Core;
using Forms = System.Windows.Forms;

namespace TodosFromAnywhere;

public partial class App : Application
{
    private const int FirstHotkey = 1;
    private const int SecondHotkey = 2;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(15) };
    private readonly HttpClient _slackClient = new(new HttpClientHandler { AllowAutoRedirect = false })
    { Timeout = TimeSpan.FromSeconds(20) };
    private readonly HttpClient _loopbackClient = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
    { Timeout = TimeSpan.FromMinutes(2) };
    private readonly HttpClient _hostedClient = new(new HttpClientHandler { AllowAutoRedirect = false })
    { Timeout = TimeSpan.FromSeconds(75) };

    private StateStore _store = null!;
    private SlackSync _sync = null!;
    private HwndSource? _host;
    private Forms.NotifyIcon? _tray;
    private Icon? _trayIcon;
    private Forms.ContextMenuStrip? _menu;
    private Forms.ToolStripMenuItem? _menuShortcut;
    private Forms.ToolStripMenuItem? _menuInbox;
    private Forms.ToolStripMenuItem? _menuPending;
    private Mutex? _instance;
    private ReviewWindow? _review;
    private SettingsWindow? _settings;
    private PendingWindow? _pending;
    private int _hotkeyId;
    private bool _busy;
    private bool _exitRequested;
    private bool _syncWarningShown;

    internal static string VersionedTitle { get; } =
        $"TODOs from anywhere v{typeof(App).Assembly.GetName().Version!.ToString(3)}";

    internal AppState State => _store.Current;
    internal InboxDestination? ReadyInbox => State.Inbox is { } inbox && inbox.Matches(State.Slack) ? inbox : null;
    internal AiDrafting Ai { get; private set; } = null!;
    internal string? SyncingTaskId => _sync.ActiveTaskId;
    internal string ShortcutStatus => _hotkeyId == 0
        ? $"{FormatShortcut(State.Shortcut)} is unavailable. Choose another shortcut in Settings."
        : $"{FormatShortcut(State.Shortcut)} is ready.";

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        _instance = new Mutex(true, @"Local\TODOsFromAnywhere.Desktop", out bool first);
        if (!first)
        {
            MessageBox.Show("TODOs from anywhere is already running in the system tray.");
            Shutdown();
            return;
        }

        try
        {
            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TODOsFromAnywhere", "state.dat");
            _store = new StateStore(path,
                bytes => ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser),
                bytes => ProtectedData.Unprotect(bytes, null, DataProtectionScope.CurrentUser));
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            MessageBox.Show("The app could not read its protected data. Open it as the Windows user who set it up and check that local storage is available.",
                "TODOs from anywhere", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        WindowUi.UpdateTextScale();
        Ai = new(_loopbackClient, _hostedClient);
        _sync = new SlackSync(_store, new SlackApi(_slackClient));
        _store.Changed += () => Dispatcher.BeginInvoke(UpdateWindows);
        _sync.Synced += task => Dispatcher.BeginInvoke(() => Notify($"Saved to Slack · {task.Inbox.Name}"));

        _host = new HwndSource(new HwndSourceParameters("TODOs from anywhere") { ParentWindow = new IntPtr(-3), WindowStyle = 0 });
        _host.AddHook(OnWindowMessage);
        if (Register(FirstHotkey, State.Shortcut))
            _hotkeyId = FirstHotkey;

        _menu = new Forms.ContextMenuStrip();
        _menuShortcut = new Forms.ToolStripMenuItem { Enabled = false };
        _menu.Items.Add(_menuShortcut);
        _menu.Items.Add("Capture in 3 seconds", null, (_, _) => StartCapture(delayed: true));
        _menu.Items.Add(new Forms.ToolStripSeparator());
        _menuInbox = new Forms.ToolStripMenuItem("Open my task list", null, (_, _) => OpenInbox());
        _menu.Items.Add(_menuInbox);
        _menuPending = new Forms.ToolStripMenuItem("Pending tasks", null, (_, _) => ShowPending());
        _menu.Items.Add(_menuPending);
        _menu.Items.Add("Reconnect Slack", null, (_, _) => ShowSettings(0));
        _menu.Items.Add("Settings", null, (_, _) => ShowSettings());
        _menu.Items.Add(new Forms.ToolStripSeparator());
        _menu.Items.Add("Exit", null, (_, _) => RequestExit());
        using (var icon = GetResourceStream(new Uri("Assets/App.ico", UriKind.Relative)).Stream)
            _trayIcon = new Icon(icon, Forms.SystemInformation.SmallIconSize);

        _tray = new Forms.NotifyIcon
        {
            Text = "TODOs from anywhere",
            Icon = _trayIcon,
            ContextMenuStrip = _menu,
            Visible = true
        };
        _tray.DoubleClick += (_, _) => StartCapture(delayed: true);
        _timer.Tick += (_, _) => _ = RunSyncAsync();
        _timer.Start();
        UpdateWindows();
        _ = RunSyncAsync();
        if (ReadyInbox is null)
            ShowSettings();
        else if (_hotkeyId == 0)
            ShowSettings(2);
    }

    private IntPtr OnWindowMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == 0x0312 && _hotkeyId != 0 && wParam.ToInt64() == _hotkeyId)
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
            WindowUi.BringForward(_review);
            return;
        }
        if (_busy || _host is null || _exitRequested)
            return;

        _busy = true;
        IntPtr clipboardWindow = _host.Handle;
        try
        {
            if (delayed)
                await Task.Delay(TimeSpan.FromSeconds(3));

            if (_exitRequested || Dispatcher.HasShutdownStarted)
                return;

            SourceWindow source = SourceWindow.FromForeground();
            CaptureResult result = source.Handle == IntPtr.Zero || source.ProcessId == (uint)Environment.ProcessId
                ? CaptureResult.Manual(source, null, "Return to the source app, select text, then try again.")
                : await Capture.ReadAsync(source, clipboardWindow);
            if (_exitRequested || Dispatcher.HasShutdownStarted)
                return;

            WindowUi.UpdateTextScale();
            _review = new ReviewWindow(this, result);
            _review.Closed += (_, _) => _review = null;
            _review.Show();
            _review.Activate();
        }
        catch (Exception ex) when (!Dispatcher.HasShutdownStarted)
        {
            Notify($"Capture could not finish ({ex.GetType().Name}). Try again from the source app.");
        }
        finally
        {
            _busy = false;
            if (_exitRequested && !Dispatcher.HasShutdownStarted)
                Shutdown();
        }
    }

    internal void ShowSettings(int tab = 0, Window? owner = null)
    {
        if (_settings is not null)
        {
            _settings.SelectTab(tab);
            WindowUi.BringForward(_settings);
            return;
        }

        WindowUi.UpdateTextScale();
        _settings = new SettingsWindow(this);
        if (owner is not null)
        {
            _settings.Owner = owner;
            _settings.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        _settings.SelectTab(tab);
        _settings.Closed += (_, _) => _settings = null;
        _settings.Show();
        _settings.Activate();
    }

    private void ShowPending()
    {
        if (_pending is not null)
        {
            WindowUi.BringForward(_pending);
            return;
        }

        WindowUi.UpdateTextScale();
        _pending = new PendingWindow(this);
        _pending.Closed += (_, _) => _pending = null;
        _pending.Show();
        _pending.Activate();
    }

    internal void OpenInbox()
    {
        var inbox = ReadyInbox;
        if (inbox is null)
        {
            ShowSettings();
            return;
        }

        if (inbox.Permalink is not null && TaskValues.WebLink(inbox.Permalink) is { } url && WindowUi.OpenLink(url))
            return;
        Notify($"Open {inbox.Name} in Slack.");
    }

    internal async Task<SlackSession> ConnectAsync(string clientId, Action<Uri> fallback, CancellationToken ct)
    {
        var session = await _sync.ConnectAsync(clientId, fallback, ct);
        _ = RunSyncAsync();
        return session;
    }

    internal async Task<InboxDestination> SetInboxAsync(string? url, CancellationToken ct)
    {
        var inbox = await _sync.SetInboxAsync(url, ct);
        _ = RunSyncAsync();
        return inbox;
    }

    internal void SaveAi(AiSettings settings) => _store.Update(state => state with { Ai = settings });

    internal string SetShortcut(Shortcut shortcut)
    {
        int oldId = _hotkeyId;
        if (shortcut == State.Shortcut && oldId != 0)
            return ShortcutStatus;

        int nextId = oldId == FirstHotkey ? SecondHotkey : FirstHotkey;
        if (!Register(nextId, shortcut))
            return $"{FormatShortcut(shortcut)} is unavailable. {ShortcutStatus}";

        try
        {
            _store.Update(state => state with { Shortcut = shortcut });
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            Native.UnregisterHotKey(_host!.Handle, nextId);
            return $"The shortcut could not be saved. {ShortcutStatus}";
        }

        if (oldId != 0)
            Native.UnregisterHotKey(_host!.Handle, oldId);
        _hotkeyId = nextId;
        UpdateWindows();
        return ShortcutStatus;
    }

    private bool Register(int id, Shortcut shortcut) =>
        _host is not null && Native.RegisterHotKey(_host.Handle, id, shortcut.Modifiers | 0x4000, shortcut.Key);

    private static string FormatShortcut(Shortcut shortcut)
    {
        string key = shortcut.Key is >= 0x70 and <= 0x7A ? $"F{shortcut.Key - 0x6F}" : ((char)shortcut.Key).ToString();
        string prefix = (shortcut.Modifiers & 2) != 0 ? "Ctrl+" : "";
        if ((shortcut.Modifiers & 1) != 0)
            prefix += "Alt+";
        if ((shortcut.Modifiers & 4) != 0)
            prefix += "Shift+";
        return prefix + key;
    }

    internal void SaveTask(TaskValues task)
    {
        var pending = _sync.Enqueue(task);
        _ = SyncNewTaskAsync(pending);
    }

    private async Task SyncNewTaskAsync(PendingTask pending)
    {
        var sync = RunSyncAsync();
        await Task.WhenAny(sync, Task.Delay(1300));
        if (!_exitRequested && State.Tasks.Any(task => task.Id == pending.Id))
            Notify("Queued for sync");
        await sync;
    }

    internal void EditPending(string id, TaskValues task)
    {
        _sync.Edit(id, task);
        _ = RunSyncAsync();
    }

    internal void RemovePending(string id) => _sync.Remove(id);

    internal void RetryPending(string id)
    {
        _sync.RetryUncertain(id);
        _ = RunSyncAsync();
    }

    internal async Task RunSyncAsync()
    {
        if (_exitRequested)
            return;
        try
        {
            await Task.Run(() => _sync.SyncAsync(_lifetime.Token));
            _syncWarningShown = false;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            if (!_syncWarningShown)
            {
                _syncWarningShown = true;
                Notify("Sync could not update local storage. Your queued tasks will be checked again.");
            }
        }
        finally
        {
            if (!_exitRequested)
                _pending?.RefreshTasks();
        }
    }

    private void UpdateWindows()
    {
        if (_menuShortcut is not null)
            _menuShortcut.Text = ShortcutStatus;
        if (_menuPending is not null)
            _menuPending.Text = $"Pending tasks ({State.Tasks.Length})";
        if (_menuInbox is not null)
            _menuInbox.Enabled = ReadyInbox is not null;
        _review?.UpdateContext();
        _settings?.RefreshSlack();
        _pending?.RefreshTasks();
    }

    private void Notify(string message) => _tray?.ShowBalloonTip(3500, "TODOs from anywhere", message, Forms.ToolTipIcon.Info);

    internal static bool IsStorageFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or CryptographicException or JsonException;

    private void RequestExit()
    {
        _exitRequested = true;
        _lifetime.Cancel();
        if (!_busy)
            Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _timer.Stop();
        _lifetime.Cancel();
        if (_host is not null && _hotkeyId != 0)
            Native.UnregisterHotKey(_host.Handle, _hotkeyId);
        if (_tray is not null)
        {
            _tray.Visible = false;
            _tray.Dispose();
        }
        _trayIcon?.Dispose();
        _menu?.Dispose();
        _host?.Dispose();
        _slackClient.Dispose();
        _loopbackClient.Dispose();
        _hostedClient.Dispose();
        _instance?.Dispose();
        base.OnExit(e);
    }
}
