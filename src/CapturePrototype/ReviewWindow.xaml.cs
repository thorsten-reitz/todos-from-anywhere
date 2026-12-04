using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using TodosFromAnywhere.Core;

namespace TodosFromAnywhere;

public partial class ReviewWindow : Window
{
    private readonly App _app;
    private readonly PendingTask? _pending;
    private readonly DateOnly _today = DateOnly.FromDateTime(DateTime.Now);
    private readonly HashSet<string> _edited = [];
    private string _excerpt = "";
    private bool _applying;
    private bool _ready;
    private bool _closed;
    private TaskDraft? _suggestion;
    private DueDateSuggestion? _dateSuggestion;
    private int _excerptVersion;
    private bool _invalidDueDate;
    private CancellationTokenSource? _request;

    internal ReviewWindow(App app, CaptureResult? capture, PendingTask? pending = null)
    {
        _app = app;
        _pending = pending;
        InitializeComponent();
        Title = App.VersionedTitle;
        WindowUi.Fit(this, heightFraction: 0.95);
        TaskTitle.MaxLength = TaskValues.TitleLimit;
        Details.MaxLength = TaskValues.DetailsLimit;
        SourceUrl.MaxLength = TaskValues.SourceUrlLimit;
        SourceLabel.MaxLength = TaskValues.SourceLabelLimit;
        ManualExcerpt.MaxLength = Capture.TextLimit;
        Due.DateValidationError += (_, args) =>
        {
            args.ThrowException = false;
            _invalidDueDate = true;
            ShowError("Enter a valid due date or clear the field.");
        };
        Due.PreviewTextInput += (_, _) => _invalidDueDate = false;
        Due.PreviewKeyDown += (_, args) =>
        {
            if (args.Key is Key.Back or Key.Delete)
                _invalidDueDate = false;
        };
        Due.CalendarOpened += (_, _) => _invalidDueDate = false;
        Due.Loaded += (_, _) =>
        {
            if (Due.Template.FindName("PART_Button", Due) is Button calendar)
            {
                calendar.Width = 44;
                calendar.Height = 44;
            }
        };

        if (pending is not null)
        {
            Heading.Text = "Edit pending task";
            AiControls.Visibility = Visibility.Collapsed;
            var values = pending.Values;
            Apply(new TaskDraft(values.Title, values.Details, values.DueDate, TaskValues.NormalizeScope(values.Scope), values.Level), overwrite: true);
            SourceLabel.Text = values.SourceLabel;
            SourceUrl.Text = values.SourceUrl;
            ShowExcerpt.Visibility = Visibility.Collapsed;
        }
        else if (capture is not null)
        {
            _excerpt = capture.Text ?? "";
            Excerpt.Text = _excerpt;
            CaptureStatus.Text = capture.Status + (capture.Url is null ? "" : " " + capture.Url.Origin);
            SourceLabel.Text = TaskDraft.TrimTo(string.Join(" · ", new[] { capture.Source.AppName, capture.Source.Title }
                .Where(value => !string.IsNullOrWhiteSpace(value))), TaskValues.SourceLabelLimit);
            SourceUrl.Text = capture.Url?.Address ?? "";
            if (_excerpt.Length == 0)
            {
                PastePanel.Visibility = Visibility.Visible;
                ManualExcerpt.ToolTip = CaptureStatus.Text;
                ShowExcerpt.Visibility = Visibility.Collapsed;
            }
            Apply(TaskDraft.FromExcerpt(_excerpt, _today).WithReviewDefaults(), overwrite: true);
        }

        TaskTitle.TextChanged += (_, _) => MarkEdited("title");
        Details.TextChanged += (_, _) => MarkEdited("details");
        Due.SelectedDateChanged += (_, _) => MarkEdited("due date");
        Due.AddHandler(TextBox.TextChangedEvent, new TextChangedEventHandler((_, _) => MarkEdited("due date")));
        foreach (var tile in ScopeTiles())
            tile.Checked += (_, _) => MarkEdited("scope");
        foreach (var tile in LevelTiles())
            tile.Checked += (_, _) => MarkEdited("level");

        _ready = true;
        UpdateSource();
        UpdateContext();
        Loaded += async (_, _) =>
        {
            ArrangeLayout();
            Keyboard.Focus(PastePanel.Visibility == Visibility.Visible ? ManualExcerpt : TaskTitle);
            if (_pending is null && _app.State.Ai is { Provider: AiProvider.Ollama, Automatic: true, IsConfigured: true } ai &&
                _excerpt.Length > 0)
                await MakeDraftAsync(ai, automatic: true);
        };
        Closed += (_, _) =>
        {
            _closed = true;
            _request?.Cancel();
        };
    }

    internal void UpdateContext()
    {
        if (!_ready)
            return;
        var settings = _app.State.Ai;
        var inbox = _pending?.Inbox ?? _app.ReadyInbox;
        Destination.Text = inbox is null ? "Connect Slack to save" : inbox.Name;
        Destination.ToolTip = inbox is null ? null : $"{inbox.WorkspaceName} · {inbox.Name}";
        if (_request is not null)
            return;

        AiButton.Content = $"Draft with {settings.Name}";
        AiButton.Visibility = _pending is null && settings.IsConfigured ? Visibility.Visible : Visibility.Collapsed;
        AiButton.IsEnabled = _excerpt.Trim().Length > 0;
        AiMode.Text = _pending is not null || !settings.IsConfigured ? "" : settings.IsHosted
            ? $"{settings.Model} · Sends this excerpt to {settings.Name} when you choose Draft."
            : $"{settings.Model} · Ollama on this device";
        AiMode.Visibility = AiMode.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void MarkEdited(string field)
    {
        if (!_applying)
            _edited.Add(field);
    }

    private async void DraftWithAi(object sender, RoutedEventArgs e)
    {
        if (_request is not null)
        {
            _request.Cancel();
            return;
        }
        await MakeDraftAsync(_app.State.Ai, automatic: false);
    }

    private async Task MakeDraftAsync(AiSettings settings, bool automatic)
    {
        if (_request is not null || !settings.IsConfigured || automatic && settings.IsHosted || string.IsNullOrWhiteSpace(_excerpt))
            return;

        var request = new CancellationTokenSource();
        _request = request;
        string excerpt = _excerpt;
        AiButton.IsEnabled = true;
        AiButton.Content = "Cancel drafting";
        AiStatus.Text = $"Drafting with {settings.Model}…";
        AiPreview.Visibility = Visibility.Collapsed;
        _suggestion = null;
        ShowDateSuggestion(null);
        try
        {
            TaskDraft draft = await _app.Ai.DraftAsync(settings, excerpt, _today, request.Token);
            if (_closed || request.IsCancellationRequested || _excerpt != excerpt)
                return;

            bool conflict = automatic && Apply(draft, overwrite: false);
            ShowDateSuggestion(draft.SuggestedDueDate);
            if (!automatic || conflict)
            {
                _suggestion = draft;
                SuggestionText.Text = string.Join(Environment.NewLine,
                    new[] { draft.Title, draft.Details, draft.DueDate?.ToString("D"), draft.Scope, draft.Level }
                        .Where(value => !string.IsNullOrWhiteSpace(value)));
                AiPreview.Visibility = Visibility.Visible;
            }
            AiStatus.Text = automatic && !conflict ? "Local AI draft applied." : "";
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            if (!_closed)
                AiStatus.Text = "Drafting cancelled.";
        }
        catch (AiException ex)
        {
            if (_closed || request.IsCancellationRequested || _excerpt != excerpt)
                return;

            AiStatus.Text = ex is IncompleteDraftException ? RecoverDetails(excerpt, ex.Message) : ex.Message;
        }
        finally
        {
            _request = null;
            request.Dispose();
            if (!_closed)
                UpdateContext();
        }
    }

    private string RecoverDetails(string excerpt, string message)
    {
        var (text, complete) = TaskDraft.IncludeExcerptInDetails(Details.Text, excerpt);
        if (text != Details.Text)
        {
            _applying = true;
            try { Details.Text = text; }
            finally { _applying = false; }
        }
        return complete ? $"{message} The original text is in Details."
            : $"{message} Details reached its length limit. The full captured text is in the excerpt.";
    }

    private bool Apply(TaskDraft draft, bool overwrite)
    {
        _applying = true;
        try
        {
            bool conflict = false;
            void Set<T>(string key, T current, T value, Action<T> update)
            {
                if (EqualityComparer<T>.Default.Equals(value, current))
                    return;
                if (overwrite || !_edited.Contains(key))
                    update(value);
                else
                    conflict = true;
            }

            Set("title", TaskTitle.Text, draft.Title, value => TaskTitle.Text = value);
            if (draft.Details.Length > 0)
                Set("details", Details.Text, draft.Details, value => Details.Text = value);
            if (draft.DueDate is DateOnly date)
                Set("due date", Due.SelectedDate, date.ToDateTime(TimeOnly.MinValue), value =>
                {
                    _invalidDueDate = false;
                    Due.SelectedDate = value;
                });
            if (draft.Scope is not null)
                Set("scope", Selected(ScopeTiles(), TaskValues.Scopes), draft.Scope, value => Select(ScopeTiles(), TaskValues.Scopes, value));
            if (draft.Level is not null)
                Set("level", Selected(LevelTiles(), TaskValues.Levels), draft.Level, value => Select(LevelTiles(), TaskValues.Levels, value));
            return conflict;
        }
        finally
        {
            _applying = false;
        }
    }

    private void ApplySuggestion(object sender, RoutedEventArgs e)
    {
        if (_suggestion is null)
            return;
        Apply(_suggestion, overwrite: true);
        _suggestion = null;
        AiPreview.Visibility = Visibility.Collapsed;
        AiStatus.Text = "Suggestion applied.";
    }

    private void ShowDateSuggestion(DueDateSuggestion? suggestion)
    {
        _dateSuggestion = suggestion;
        AiDatePreview.Visibility = suggestion is null ? Visibility.Collapsed : Visibility.Visible;
        if (suggestion is null)
            return;
        AiDateHeading.Text = $"AI due-date suggestion · {suggestion.Date:D}";
        AiDateQuote.Text = $"“{suggestion.SourcePhrase}”";
    }

    private void UseSuggestedDate(object sender, RoutedEventArgs e)
    {
        if (_dateSuggestion is not { } suggestion)
            return;
        _invalidDueDate = false;
        Due.SelectedDate = suggestion.Date.ToDateTime(TimeOnly.MinValue);
        MarkEdited("due date");
        ShowDateSuggestion(null);
    }

    private async void ManualExcerptChanged(object sender, TextChangedEventArgs e)
    {
        if (!_ready)
            return;
        _request?.Cancel();
        _suggestion = null;
        AiPreview.Visibility = Visibility.Collapsed;
        ShowDateSuggestion(null);
        AiStatus.Text = "";
        _excerpt = ManualExcerpt.Text;
        var draft = TaskDraft.FromExcerpt(_excerpt, _today).WithReviewDefaults();
        _applying = true;
        if (!_edited.Contains("due date"))
            Due.SelectedDate = null;
        _applying = false;
        Apply(draft, overwrite: false);
        UpdateContext();

        int version = ++_excerptVersion;
        if (string.IsNullOrWhiteSpace(_excerpt))
            return;
        await Task.Delay(400);
        if (!_closed && version == _excerptVersion && _request is null &&
            _app.State.Ai is { Provider: AiProvider.Ollama, Automatic: true, IsConfigured: true } ai)
            await MakeDraftAsync(ai, automatic: true);
    }

    private void ClearScope(object sender, RoutedEventArgs e)
    {
        MarkEdited("scope");
        Select(ScopeTiles(), TaskValues.Scopes, null);
    }

    private void ClearLevel(object sender, RoutedEventArgs e)
    {
        MarkEdited("level");
        Select(LevelTiles(), TaskValues.Levels, null);
    }

    private RadioButton[] ScopeTiles() => [ScopeMe, ScopeTeam, ScopeCompany];
    private RadioButton[] LevelTiles() => [LevelNice, LevelImportant, LevelBlocker];

    private static string? Selected(RadioButton[] tiles, string[] labels)
    {
        int index = Array.FindIndex(tiles, tile => tile.IsChecked == true);
        return index >= 0 ? labels[index] : null;
    }

    private static void Select(RadioButton[] tiles, string[] labels, string? selected)
    {
        for (int i = 0; i < tiles.Length; i++)
            tiles[i].IsChecked = labels[i] == selected;
    }

    private void SourceChanged(object sender, TextChangedEventArgs e)
    {
        if (_ready)
            UpdateSource();
    }

    private void UpdateSource()
    {
        SourceSummary.Text = !string.IsNullOrWhiteSpace(SourceLabel.Text) ? SourceLabel.Text.Trim()
            : string.IsNullOrWhiteSpace(SourceUrl.Text) ? "Add a source link or context" : SourceUrl.Text.Trim();
        string text = SourceUrl.Text.Trim();
        string? path = SourceReference.FilePath(text);
        SourceAddress.Text = path ?? text;
        SourceAddress.ToolTip = SourceAddress.Text;
        SourceAddress.Visibility = text.Length > 0 && SourceAddress.Text != SourceSummary.Text
            ? Visibility.Visible : Visibility.Collapsed;
        OpenSource.Content = path is null ? "Open source" : "Show file";
        OpenSource.Visibility = path is not null || TaskValues.WebLink(text) is not null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OpenSourceLink(object sender, RoutedEventArgs e)
    {
        string text = SourceUrl.Text.Trim();
        if (SourceReference.FilePath(text) is string path)
        {
            if (!WindowUi.RevealFile(path))
                ShowError("Windows could not find the source file.");
        }
        else if (TaskValues.WebLink(text) is { } url && !WindowUi.OpenLink(url))
            ShowError("Windows could not open the source link.");
    }

    private void ToggleSource(object sender, RoutedEventArgs e)
    {
        bool show = SourceFields.Visibility == Visibility.Collapsed;
        SourceFields.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        EditSource.Content = show ? "Hide source fields" : "Edit source";
        if (show)
            SourceUrl.Focus();
    }

    private void ToggleExcerpt(object sender, RoutedEventArgs e)
    {
        bool show = ExcerptPanel.Visibility == Visibility.Collapsed;
        ExcerptPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        ShowExcerpt.Content = show ? "Hide excerpt" : "Show excerpt";
        if (show)
            ExcerptPanel.BringIntoView();
    }

    private void ReviewSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_ready && e.WidthChanged)
            ArrangeLayout();
    }

    private void ArrangeLayout()
    {
        double scale = FontSize / 16;
        bool compactHeading = ActualWidth < 590 * scale;
        HeadingSecondColumn.Width = compactHeading ? new GridLength(0) : GridLength.Auto;
        Grid.SetColumn(AiControls, compactHeading ? 0 : 1);
        Grid.SetRow(AiControls, compactHeading ? 1 : 0);

        bool compactImpact = ActualWidth < 710 * scale;
        ImpactSecondColumn.Width = compactImpact ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        Grid.SetColumn(LevelGroup, compactImpact ? 0 : 1);
        Grid.SetRow(LevelGroup, compactImpact ? 1 : 0);
        LevelGroup.Margin = compactImpact ? new Thickness(0, 9, 0, 0) : default;
        ScopeGroup.Margin = compactImpact ? default : new Thickness(0, 0, 10, 0);

        bool compactFooter = ActualWidth < 660 * scale;
        FooterSecondColumn.Width = compactFooter ? new GridLength(0) : GridLength.Auto;
        Grid.SetColumn(SaveActions, compactFooter ? 0 : 1);
        Grid.SetRow(SaveActions, compactFooter ? 1 : 0);
        SaveActions.Margin = compactFooter ? new Thickness(0, 5, 0, 0) : default;
        CancelButton.Content = compactFooter ? "Cancel" : "Cancel  ·  Esc";
        SaveButton.Content = compactFooter ? "Save task" : "Save task  ·  Ctrl+Enter";
    }

    private void OpenSettings(object sender, RoutedEventArgs e) => _app.ShowSettings(owner: this);

    private void HandleShortcut(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
        else if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            Save();
        }
    }

    private void CancelReview(object sender, RoutedEventArgs e) => Close();
    private void SaveReview(object sender, RoutedEventArgs e) => Save();

    private void Save()
    {
        if (_invalidDueDate)
        {
            ShowError("Enter a valid due date or clear the field.");
            Due.Focus();
            return;
        }

        DateOnly? date = null;
        if (!string.IsNullOrWhiteSpace(Due.Text))
        {
            if (!DateOnly.TryParse(Due.Text, CultureInfo.CurrentCulture, DateTimeStyles.None, out var parsed))
            {
                ShowError("Enter a valid due date or clear the field.");
                Due.Focus();
                return;
            }
            date = parsed;
        }

        var values = new TaskValues(TaskTitle.Text.Trim(), Details.Text.Trim(), date,
            Selected(ScopeTiles(), TaskValues.Scopes), Selected(LevelTiles(), TaskValues.Levels),
            SourceUrl.Text.Trim(), SourceLabel.Text.Trim());
        try
        {
            values.Validate();
            if (_pending is not null)
                _app.EditPending(_pending.Id, values);
            else
                _app.SaveTask(values);
            Close();
        }
        catch (Exception ex) when (App.IsStorageFailure(ex) || ex is InvalidOperationException)
        {
            ShowError(App.IsStorageFailure(ex) ? "The task could not be saved on this device. Check available storage and try again." : ex.Message);
        }
    }

    private void ShowError(string message)
    {
        Validation.Text = message;
        Validation.Visibility = Visibility.Visible;
    }
}
