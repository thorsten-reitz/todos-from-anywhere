using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using TodosFromAnywhere.Core;

namespace TodosFromAnywhere;

public partial class PendingWindow : Window
{
    private readonly App _app;
    private bool _ready;

    internal PendingWindow(App app)
    {
        _app = app;
        InitializeComponent();
        WindowUi.Fit(this);
        _ready = true;
        RefreshTasks();
    }

    internal void RefreshTasks()
    {
        if (!_ready)
            return;
        string? selected = (Tasks.SelectedItem as PendingTask)?.Id;
        var state = _app.State;
        var rows = state.Tasks
            .Select(task => task.Inbox.Matches(state.Slack) ? task
                : task with { Status = $"Reconnect the original Slack account to sync. {task.Status}" }).ToArray();
        Tasks.ItemsSource = rows;
        Tasks.SelectedItem = rows.FirstOrDefault(task => task.Id == selected);
        ListStatus.Text = rows.Length == 0 ? "All tasks are synced." : "Tasks stay on this device until Slack confirms them.";
        UpdateActions();
    }

    private void TaskSelected(object sender, SelectionChangedEventArgs e) => UpdateActions();

    private void UpdateActions()
    {
        if (!_ready)
            return;
        var current = Tasks.SelectedItem as PendingTask;
        bool canAct = current is not null && current.Id != _app.SyncingTaskId;
        EditButton.IsEnabled = canAct && current!.Delivery != Delivery.Uncertain;
        RemoveButton.IsEnabled = canAct;
        RetryButton.Visibility = current?.Delivery == Delivery.Uncertain ? Visibility.Visible : Visibility.Collapsed;
        RetryButton.IsEnabled = canAct && current!.CheckedAbsent && !current.RetryRequested && current.Inbox.Matches(_app.State.Slack);
    }

    private void EditTask(object sender, RoutedEventArgs e)
    {
        if (Tasks.SelectedItem is PendingTask task)
        {
            var edit = new ReviewWindow(_app, null, task) { Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner };
            edit.ShowDialog();
        }
    }

    private void RemoveTask(object sender, RoutedEventArgs e)
    {
        if (Tasks.SelectedItem is not PendingTask task)
            return;
        string question = task.Delivery == Delivery.Uncertain
            ? "Stop tracking this pending task? If Slack already received it, it will still be in the list."
            : "Remove this task from the pending queue?";
        if (MessageBox.Show(this, question, "Remove pending task", MessageBoxButton.YesNo, MessageBoxImage.Question,
            MessageBoxResult.No) == MessageBoxResult.Yes)
            Run(() => _app.RemovePending(task.Id));
    }

    private void RetryTask(object sender, RoutedEventArgs e)
    {
        if (Tasks.SelectedItem is PendingTask task && MessageBox.Show(this,
            "Check Slack again for this task and resend it if the capture ID still cannot be found?",
            "Retry pending task", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
            Run(() => _app.RetryPending(task.Id));
    }

    private void Run(Action action)
    {
        try
        {
            action();
            ActionStatus.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex) when (App.IsStorageFailure(ex) || ex is InvalidOperationException)
        {
            ActionStatus.Text = App.IsStorageFailure(ex) ? "The change could not be saved on this device." : ex.Message;
            ActionStatus.Visibility = Visibility.Visible;
        }
    }

    private void ClosePending(object sender, RoutedEventArgs e) => Close();
}
