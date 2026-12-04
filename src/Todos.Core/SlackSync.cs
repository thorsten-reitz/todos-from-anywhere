using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TodosFromAnywhere.Core;

internal sealed class SlackSync(StateStore store, SlackApi api)
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan RecheckDelay = TimeSpan.FromMinutes(2);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTimeOffset _nextSend;

    internal string? ActiveTaskId { get; private set; }
    internal event Action<PendingTask>? Synced;

    internal async Task<SlackSession> ConnectAsync(string clientId, Action<Uri> browserFallback, CancellationToken ct)
    {
        if (!Regex.IsMatch(clientId, @"\A[0-9]+\.[0-9]+\z"))
            throw new InvalidOperationException("Enter the Client ID from your Slack app’s Basic Information page.");
        await _gate.WaitAsync(ct);
        try
        {
            var access = await DesktopOAuth.AuthorizeAsync(api, clientId, ct, browserFallback);
            var session = await api.IdentifyAsync(access, ct);
            store.Update(state => state with
            {
                ClientId = clientId, Slack = session,
                Tasks = state.Tasks.Select(task => task.Inbox.Matches(session) ? task with { RetryAfter = default } : task).ToArray()
            });
            _nextSend = default;
            return session;
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async Task<InboxDestination> SetInboxAsync(string? url, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            SlackSession session = await GetSessionAsync(ct);
            var lists = new SlackLists(api, session);
            string listId;
            if (url is null)
                listId = (await lists.CreateAsync("TODOs from anywhere", ct, includeSourceLabel: true)).Id;
            else
                listId = InboxDestination.ListIdFromUrl(url, session.WorkspaceId);

            SlackInbox inbox;
            try
            {
                inbox = await lists.InspectAsync(listId, ct);
            }
            catch (Exception ex) when (url is null && IsSlackFailure(ex) && !ct.IsCancellationRequested)
            {
                throw new SlackPilotException($"Slack created list {listId}. Open it in Slack, copy its link, and choose Use existing list. " +
                    StatusFor(ex));
            }
            var destination = inbox.Destination with { Permalink = inbox.Destination.Permalink ?? url };
            store.Update(state => state with
            {
                Inbox = destination,
                Tasks = state.Tasks.Select(task => task.Inbox.Matches(session) && task.Inbox.ListId == listId
                    ? task with { RetryAfter = default }
                    : task).ToArray()
            });
            return destination;
        }
        finally
        {
            _gate.Release();
        }
    }

    internal PendingTask Enqueue(TaskValues values)
    {
        values.Validate();
        PendingTask? queued = null;
        store.Update(state =>
        {
            var inbox = state.Inbox;
            if (inbox is null || !inbox.Matches(state.Slack))
                throw new InvalidOperationException("Connect your private Slack list in Settings before saving.");
            queued = new PendingTask(Guid.NewGuid().ToString("N"), inbox, values, DateTimeOffset.UtcNow);
            return state with { Tasks = [.. state.Tasks, queued] };
        });
        return queued!;
    }

    internal void Edit(string id, TaskValues values)
    {
        values.Validate();
        ChangePending(id, task => task.Delivery == Delivery.Uncertain
            ? throw new InvalidOperationException("Wait for Slack to confirm this task before editing.")
            : task with { Values = values, RetryAfter = default, Delivery = Delivery.Waiting, Status = "Queued for sync" });
    }

    internal void Remove(string id) => ChangePending(id, _ => null);

    internal void RetryUncertain(string id) => ChangePending(id, task =>
        task is { Delivery: Delivery.Uncertain, CheckedAbsent: true }
            ? task with { RetryRequested = true, RetryAfter = default, Status = "Queued for another Slack check before retry" }
            : throw new InvalidOperationException("Slack must finish checking for this task first."));

    private void ChangePending(string id, Func<PendingTask, PendingTask?> change)
    {
        if (!_gate.Wait(0))
            throw new InvalidOperationException("Slack is syncing. Try again in a moment.");
        try
        {
            store.Update(state =>
            {
                var task = state.Tasks.SingleOrDefault(item => item.Id == id)
                    ?? throw new InvalidOperationException("This task is no longer pending.");
                var replacement = change(task);
                return state with { Tasks = state.Tasks.Select(item => item.Id == id ? replacement : item).OfType<PendingTask>().ToArray() };
            });
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async Task SyncAsync(CancellationToken ct)
    {
        if (!await _gate.WaitAsync(0, ct))
            return;
        try
        {
            if (DateTimeOffset.UtcNow < _nextSend)
                return;
            var state = store.Current;
            var tasks = state.Tasks.Where(task => task.Delivery != Delivery.NeedsAttention &&
                task.RetryAfter <= DateTimeOffset.UtcNow && task.Inbox.Matches(state.Slack)).ToArray();
            if (tasks.Length == 0)
                return;

            SlackSession session;
            try
            {
                session = await GetSessionAsync(ct);
            }
            catch (Exception ex) when (IsSlackFailure(ex) && !ct.IsCancellationRequested)
            {
                DelayAll(tasks, StatusFor(ex), ex);
                return;
            }
            var lists = new SlackLists(api, session);
            var checkedLists = new Dictionary<string, SlackInbox>(StringComparer.Ordinal);
            foreach (var task in tasks)
            {
                ct.ThrowIfCancellationRequested();
                ActiveTaskId = task.Id;
                bool requestMayHaveBeenSent = task.Delivery == Delivery.Uncertain;
                try
                {
                    if (!checkedLists.TryGetValue(task.Inbox.ListId, out var inbox))
                    {
                        inbox = await lists.InspectAsync(task.Inbox.ListId, ct);
                        checkedLists.Add(task.Inbox.ListId, inbox);
                    }

                    if (task.Delivery == Delivery.Uncertain)
                    {
                        if (await lists.ContainsCaptureAsync(inbox.List, task.Id, ct))
                        {
                            Complete(task);
                            continue;
                        }
                        if (!task.RetryRequested)
                        {
                            Set(task with
                            {
                                CheckedAbsent = true, RetryAfter = DateTimeOffset.UtcNow + RecheckDelay,
                                Status = "Slack did not show the task. Checking again automatically."
                            });
                            continue;
                        }
                    }

                    // Commit the uncertainty before the first non-idempotent request leaves this process.
                    Set(task with
                    {
                        Delivery = Delivery.Uncertain, CheckedAbsent = false, RetryRequested = false,
                        Status = "Confirming the task in Slack", RetryAfter = default
                    });
                    requestMayHaveBeenSent = true;
                    _ = await lists.WriteTaskAsync(inbox.List, task.Values, task.Id, ct);
                    Complete(task);
                }
                catch (Exception ex) when (IsSlackFailure(ex) && !ct.IsCancellationRequested)
                {
                    string status = StatusFor(ex);
                    if (requestMayHaveBeenSent && !DefinitelyRejected(ex))
                    {
                        Set(task with
                        {
                            Delivery = Delivery.Uncertain, RetryAfter = DateTimeOffset.UtcNow + DelayFor(ex),
                            CheckedAbsent = false, RetryRequested = false, Status = "Checking Slack for the task. " + status
                        });
                    }
                    else if (task.Delivery == Delivery.Uncertain)
                    {
                        // A rejected read or retry cannot settle the prior write.
                        Set(task with
                        {
                            RetryAfter = DateTimeOffset.UtcNow + DelayFor(ex), CheckedAbsent = false,
                            RetryRequested = false, Status = status
                        });
                    }
                    else
                    {
                        bool invalidFields = ex is SlackPilotException { Code: "invalid_arguments" or "invalid_schema" };
                        Set(task with
                        {
                            Delivery = invalidFields ? Delivery.NeedsAttention : Delivery.Waiting,
                            RetryAfter = DateTimeOffset.UtcNow + DelayFor(ex), Status = status
                        });
                    }

                    if (ex is HttpRequestException or OperationCanceledException ||
                        ex is SlackPilotException { Code: "ratelimited" or "invalid_auth" or "token_expired" or "token_revoked" or "not_authed" })
                    {
                        _nextSend = DateTimeOffset.UtcNow + DelayFor(ex);
                        break;
                    }
                }
            }
        }
        finally
        {
            ActiveTaskId = null;
            _gate.Release();
        }
    }

    private void Complete(PendingTask task)
    {
        store.Update(state => state with { Tasks = state.Tasks.Where(item => item.Id != task.Id).ToArray() });
        Synced?.Invoke(task);
    }

    private void Set(PendingTask task) =>
        store.Update(state => state with { Tasks = state.Tasks.Select(item => item.Id == task.Id ? task : item).ToArray() });

    private void DelayAll(PendingTask[] tasks, string status, Exception ex)
    {
        var ids = tasks.Select(task => task.Id).ToHashSet(StringComparer.Ordinal);
        _nextSend = DateTimeOffset.UtcNow + DelayFor(ex);
        store.Update(state => state with { Tasks = state.Tasks.Select(task => ids.Contains(task.Id)
            ? task with { RetryAfter = _nextSend, Status = status }
            : task).ToArray() });
    }

    private async Task<SlackSession> GetSessionAsync(CancellationToken ct)
    {
        var state = store.Current;
        var session = state.Slack ?? throw new InvalidOperationException("Connect to Slack in Settings.");
        if (session.ExpiresAt is DateTimeOffset expiry && expiry <= DateTimeOffset.UtcNow.AddMinutes(2))
        {
            session = await api.RefreshAsync(state.ClientId, session, ct);
            store.Update(current => current with { Slack = session });
        }
        return session;
    }

    private static bool DefinitelyRejected(Exception ex) =>
        ex is SlackPilotException { Code: "invalid_arguments" or "invalid_schema" or "invalid_auth" or "missing_scope"
            or "not_authed" or "token_expired" or "token_revoked" or "ratelimited" or "list_not_found" or "access_denied"
            or "inbox_schema" or "inbox_visibility" } ||
        ex is HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError } ||
        ex is HttpRequestException { InnerException: SocketException { SocketErrorCode: SocketError.ConnectionRefused } };

    private static TimeSpan DelayFor(Exception ex) => ex is SlackPilotException { RetryAfter: TimeSpan delay } && delay > RetryDelay
        ? delay : RetryDelay;

    internal static bool IsSlackFailure(Exception ex) => ex is SlackPilotException or HttpRequestException or OperationCanceledException or JsonException;

    internal static string StatusFor(Exception ex) => ex switch
    {
        SlackPilotException { Code: "invalid_auth" or "token_expired" or "token_revoked" or "not_authed" or "invalid_refresh_token" }
            => "Reconnect Slack in Settings to resume sync.",
        SlackPilotException { Code: "missing_scope" } => "The Slack app needs Lists read and write access. Reconnect in Settings.",
        SlackPilotException { Code: "list_not_found" or "access_denied" } => "The original Slack list is unavailable. Restore its access to continue.",
        SlackPilotException { Code: "ratelimited" } => "Slack asked the app to slow down. Sync will retry.",
        SlackPilotException slack => slack.Message,
        HttpRequestException => "Slack is unreachable. Sync will retry.",
        OperationCanceledException => "Slack took too long to respond. Sync will retry.",
        JsonException => "Slack returned data the app could not read. Sync will retry.",
        _ => ex.Message
    };
}
