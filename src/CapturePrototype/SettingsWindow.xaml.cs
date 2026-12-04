using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using TodosFromAnywhere.Core;

namespace TodosFromAnywhere;

public partial class SettingsWindow : Window
{
    private readonly App _app;
    private bool _ready;
    private bool _closed;
    private bool _autoDetectAttempted;
    private bool _settingAiFields;
    private AiSettings? _tested;
    private CancellationTokenSource? _slackRequest;
    private CancellationTokenSource? _aiRequest;

    private sealed record Option<T>(T Value, string Label)
    {
        public override string ToString() => Label;
    }

    internal SettingsWindow(App app)
    {
        _app = app;
        InitializeComponent();
        WindowUi.Fit(this);
        ClientId.Text = app.State.ClientId;
        ListUrl.Text = app.ReadyInbox?.Permalink ?? "";
        Provider.ItemsSource = new Option<AiProvider>[]
        {
            new(AiProvider.Ollama, "Ollama on this device"), new(AiProvider.OpenAI, "OpenAI"),
            new(AiProvider.Claude, "Anthropic Claude"), new(AiProvider.None, "No AI")
        };
        Provider.SelectedValuePath = "Value";
        Modifiers.ItemsSource = new Option<uint>[]
        {
            new(3, "Ctrl+Alt"), new(6, "Ctrl+Shift"), new(5, "Alt+Shift"),
            new(2, "Ctrl"), new(1, "Alt"), new(4, "Shift")
        };
        Modifiers.SelectedValuePath = "Value";
        CaptureKey.ItemsSource = Enumerable.Range(2, 10).Select(i => new Option<uint>((uint)(0x6F + i), $"F{i}"))
            .Concat(Enumerable.Range('A', 26).Select(i => new Option<uint>((uint)i, ((char)i).ToString()))).ToArray();
        CaptureKey.SelectedValuePath = "Value";
        Modifiers.SelectedValue = app.State.Shortcut.Modifiers;
        CaptureKey.SelectedValue = app.State.Shortcut.Key;
        ShortcutStatus.Text = app.ShortcutStatus;
        _ready = true;
        ReadSavedAi();
        RefreshSlack();
        Loaded += (_, _) => DetectOllama();
        Closed += (_, _) =>
        {
            _closed = true;
            _slackRequest?.Cancel();
            _aiRequest?.Cancel();
        };
    }

    internal void SelectTab(int index)
    {
        Sections.SelectedIndex = index;
        DetectOllama();
    }

    private void SelectSection(object sender, SelectionChangedEventArgs e)
    {
        if (ReferenceEquals(sender, e.OriginalSource))
            DetectOllama();
    }

    private async void DetectOllama()
    {
        if (!_ready || !IsLoaded || Sections.SelectedItem != AiTab || _autoDetectAttempted ||
            Provider.SelectedValue is not AiProvider.Ollama || _app.State.Ai.IsConfigured)
            return;
        _autoDetectAttempted = true;
        await RefreshModelsAsync();
    }

    internal void RefreshSlack()
    {
        if (!_ready)
            return;
        var session = _app.State.Slack;
        var inbox = _app.ReadyInbox;
        Account.Text = session is null ? "Connect Slack" : $"{session.WorkspaceName} · {session.UserName ?? session.UserId}";
        Inbox.Text = inbox is null ? "Set up your private list" : inbox.Name;
        Connect.Content = session is null ? "Connect to Slack" : "Reconnect Slack";
        Connect.IsEnabled = _slackRequest is null;
        ClientId.IsEnabled = _slackRequest is null;
        CreateList.IsEnabled = session is not null && _slackRequest is null;
        AttachList.IsEnabled = CreateList.IsEnabled;
        ListUrl.IsEnabled = CreateList.IsEnabled;
        OpenList.IsEnabled = inbox?.Permalink is { Length: > 0 };
        CancelSlack.Visibility = _slackRequest is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void ConnectSlack(object sender, RoutedEventArgs e)
    {
        BrowserFallback.Visibility = Visibility.Collapsed;
        string id = ClientId.Text.Trim();
        await RunSlackAsync("Finish signing in to Slack in your browser.", async ct =>
        {
            var session = await _app.ConnectAsync(id, url =>
            {
                BrowserFallback.Text = url.AbsoluteUri;
                BrowserFallback.Visibility = Visibility.Visible;
                SlackStatus.Text = "Copy the authorization link and open it in your browser.";
            }, ct);
            if (_closed)
                return;
            BrowserFallback.Visibility = Visibility.Collapsed;
            SlackStatus.Text = $"Connected to {session.WorkspaceName}.";
            ListUrl.Text = _app.ReadyInbox?.Permalink ?? "";
        });
    }

    private async void CreateInbox(object sender, RoutedEventArgs e)
    {
        if (_app.ReadyInbox is not null &&
            MessageBox.Show(this, "Create a new private list for future captures? Pending tasks will keep their original destination.",
                "Create private list", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        await SetInboxAsync(null);
    }

    private async void AttachInbox(object sender, RoutedEventArgs e) => await SetInboxAsync(ListUrl.Text.Trim());

    private Task SetInboxAsync(string? url) => RunSlackAsync("Checking the private list…", async ct =>
    {
        var inbox = await _app.SetInboxAsync(url, ct);
        if (_closed)
            return;
        ListUrl.Text = inbox.Permalink ?? ListUrl.Text;
        SlackStatus.Text = $"{inbox.Name} is ready to receive tasks.";
    });

    private async Task RunSlackAsync(string status, Func<CancellationToken, Task> action)
    {
        if (_slackRequest is not null)
            return;
        var request = new CancellationTokenSource();
        _slackRequest = request;
        SlackStatus.Text = status;
        RefreshSlack();
        try
        {
            await action(request.Token);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            if (!_closed)
                SlackStatus.Text = "Request cancelled. If you were creating a list, check Slack before creating another.";
        }
        catch (Exception ex) when (SlackSync.IsSlackFailure(ex) || App.IsStorageFailure(ex) || ex is InvalidOperationException)
        {
            if (!_closed)
                SlackStatus.Text = App.IsStorageFailure(ex) ? "The connection could not be saved to local storage." : SlackSync.StatusFor(ex);
        }
        finally
        {
            _slackRequest = null;
            request.Dispose();
            if (!_closed)
                RefreshSlack();
        }
    }

    private void CancelSlackRequest(object sender, RoutedEventArgs e) => _slackRequest?.Cancel();
    private void OpenInbox(object sender, RoutedEventArgs e) => _app.OpenInbox();

    private void ReadSavedAi()
    {
        var saved = _app.State.Ai;
        _settingAiFields = true;
        Provider.SelectedValue = saved.Provider;
        LoadProviderFields(saved.Provider);
        _settingAiFields = false;
        ModelStatus.Text = saved.IsConfigured ? $"Active model · {saved.Model}"
            : saved.Provider == AiProvider.None ? "AI drafting is off." : "";
        UpdateAiButtons();
    }

    private void LoadProviderFields(AiProvider provider)
    {
        var saved = _app.State.Ai;
        bool ollama = provider == AiProvider.Ollama;
        bool hosted = provider is AiProvider.OpenAI or AiProvider.Claude;
        PortFields.Visibility = ollama ? Visibility.Visible : Visibility.Collapsed;
        KeyFields.Visibility = hosted ? Visibility.Visible : Visibility.Collapsed;
        ModelFields.Visibility = provider == AiProvider.None ? Visibility.Collapsed : Visibility.Visible;
        Automatic.Visibility = ollama ? Visibility.Visible : Visibility.Collapsed;
        Port.Text = (ollama && saved.Provider == provider ? saved.Port : 11434).ToString(CultureInfo.InvariantCulture);
        ApiKey.Password = hosted && saved.Provider == provider ? saved.ApiKey : "";
        Models.ItemsSource = saved.Provider == provider && saved.IsConfigured ? new[] { saved.Model } : Array.Empty<string>();
        Models.SelectedIndex = saved.Provider == provider && saved.IsConfigured ? 0 : -1;
        Automatic.IsChecked = ollama && saved.Provider == provider && saved.Automatic;
        _tested = saved.Provider == provider && saved.IsConfigured ? saved : null;
        AiDescription.Text = provider switch
        {
            AiProvider.Ollama => "Choose a text model installed in Ollama. Inference stays on this device.",
            AiProvider.OpenAI or AiProvider.Claude => "Use an API key with model access. Each capture asks before sending the excerpt.",
            _ => "Use the built-in draft when you capture text."
        };
    }

    private void ProviderChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _settingAiFields || Provider.SelectedValue is not AiProvider provider)
            return;
        _settingAiFields = true;
        LoadProviderFields(provider);
        _settingAiFields = false;
        ModelStatus.Text = "";
        UpdateAiButtons();
        DetectOllama();
    }

    private void AiServerChanged(object sender, RoutedEventArgs e)
    {
        if (!_ready || _settingAiFields)
            return;
        _tested = null;
        Models.ItemsSource = Array.Empty<string>();
        ModelStatus.Text = "";
        UpdateAiButtons();
    }

    private void ModelChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_ready && !_settingAiFields)
            UpdateAiButtons();
    }

    private AiSettings CurrentAi()
    {
        AiProvider provider = (AiProvider)Provider.SelectedValue;
        int port = 11434;
        if (provider == AiProvider.Ollama &&
            (!int.TryParse(Port.Text, NumberStyles.None, CultureInfo.InvariantCulture, out port) || port is < 1 or > 65535))
            throw new AiException("Enter a port from 1 through 65535.");
        return new AiSettings(provider, Models.SelectedItem as string ?? "", port,
            provider == AiProvider.Ollama && Automatic.IsChecked == true,
            provider is AiProvider.OpenAI or AiProvider.Claude ? ApiKey.Password.Trim() : "");
    }

    private void UpdateAiButtons()
    {
        if (!_ready)
            return;
        Test.IsEnabled = Models.SelectedItem is string;
        Disconnect.IsEnabled = _app.State.Ai.IsConfigured;
        bool verified = false;
        try
        {
            var current = CurrentAi();
            verified = (_tested is not null && _tested with { Automatic = false } == current with { Automatic = false })
                || current.Provider == AiProvider.None;
        }
        catch (AiException) { }
        Automatic.IsEnabled = verified;
        SaveAi.IsEnabled = verified;
    }

    private async void LoadModels(object sender, RoutedEventArgs e) => await RefreshModelsAsync();

    private Task RefreshModelsAsync() => RunAiAsync("Looking for models…", async (settings, ct) =>
    {
        var discovery = await _app.Ai.LoadModelsAsync(settings, ct);
        string[] models = discovery.Names;
        if (_closed)
            return;
        _settingAiFields = true;
        Models.ItemsSource = models;
        Models.SelectedItem = models.Contains(settings.Model) ? settings.Model : models.FirstOrDefault();
        _settingAiFields = false;
        ModelStatus.Text = models.Length == 0
            ? settings.Provider == AiProvider.Ollama
                ? "No local text models found. Install a text model in Ollama, then load models again."
                : "No compatible text models were listed for this key."
            : "Choose a model and test it with the sample excerpt.";
        if (discovery.Warning is string warning)
            ModelStatus.Text = models.Length > 0 ? $"{ModelStatus.Text}{Environment.NewLine}{warning}" : warning;
    });

    private async void TestModel(object sender, RoutedEventArgs e) => await RunAiAsync("Drafting a task from the built-in sample…",
        async (settings, ct) =>
        {
            var draft = await _app.Ai.DraftAsync(settings, AiDrafting.Sample, DateOnly.FromDateTime(DateTime.Now), ct);
            if (_closed)
                return;
            _tested = settings;
            ModelStatus.Text = "Test passed" + Environment.NewLine + string.Join(Environment.NewLine,
                new[] { draft.Title, draft.Details, draft.DueDate?.ToString("D"), draft.Scope, draft.Level }
                    .Where(value => !string.IsNullOrWhiteSpace(value)));
        });

    private async Task RunAiAsync(string status, Func<AiSettings, CancellationToken, Task> action)
    {
        if (_aiRequest is not null)
            return;
        var request = new CancellationTokenSource();
        _aiRequest = request;
        AiFields.IsEnabled = false;
        CancelAi.Visibility = Visibility.Visible;
        ModelStatus.Text = status;
        try
        {
            await action(CurrentAi(), request.Token);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            if (!_closed)
                ModelStatus.Text = "Request cancelled.";
        }
        catch (Exception ex) when (ex is AiException or SlackPilotException)
        {
            if (!_closed)
                ModelStatus.Text = ex.Message;
        }
        finally
        {
            _aiRequest = null;
            request.Dispose();
            if (!_closed)
            {
                AiFields.IsEnabled = true;
                CancelAi.Visibility = Visibility.Collapsed;
                UpdateAiButtons();
            }
        }
    }

    private void CancelAiRequest(object sender, RoutedEventArgs e) => _aiRequest?.Cancel();

    private void SaveAiSettings(object sender, RoutedEventArgs e)
    {
        var settings = CurrentAi();
        if (settings.Provider != AiProvider.None && (_tested is null || _tested with { Automatic = false } != settings with { Automatic = false }))
            return;
        PersistAi(settings);
    }

    private void DisconnectAi(object sender, RoutedEventArgs e)
    {
        PersistAi(new AiSettings(AiProvider.None));
        ReadSavedAi();
    }

    private void PersistAi(AiSettings settings)
    {
        try
        {
            _app.SaveAi(settings);
            UpdateAiButtons();
            ModelStatus.Text = settings.IsConfigured ? $"Saved · {settings.Name} · {settings.Model}" : "AI drafting is off.";
        }
        catch (Exception ex) when (App.IsStorageFailure(ex))
        {
            ModelStatus.Text = "The AI settings could not be saved on this device.";
        }
    }

    private void ApplyShortcut(object sender, RoutedEventArgs e)
    {
        if (Modifiers.SelectedValue is uint modifiers && CaptureKey.SelectedValue is uint key)
            ShortcutStatus.Text = _app.SetShortcut(new Shortcut(modifiers, key));
    }

    private void CloseSettings(object sender, RoutedEventArgs e) => Close();
}
