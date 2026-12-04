using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TodosFromAnywhere.Core;

internal enum Delivery { Waiting, Uncertain, NeedsAttention }

internal sealed record PendingTask(string Id, InboxDestination Inbox, TaskValues Values, DateTimeOffset Created,
    Delivery Delivery = Delivery.Waiting, DateTimeOffset RetryAfter = default, string Status = "Queued for sync",
    bool CheckedAbsent = false, bool RetryRequested = false)
{
    [JsonIgnore] public string Title => Values.Title;
    [JsonIgnore] public string Destination => $"{Inbox.WorkspaceName} · {Inbox.Name}";
    [JsonIgnore] public string State => Status;
}

internal sealed record Shortcut(uint Modifiers = 3, uint Key = 0x79);

internal sealed record AppState
{
    public string ClientId { get; init; } = "";
    public SlackSession? Slack { get; init; }
    public InboxDestination? Inbox { get; init; }
    public AiSettings Ai { get; init; } = new();
    public Shortcut Shortcut { get; init; } = new();
    public PendingTask[] Tasks { get; init; } = [];
}

internal sealed class StateStore
{
    private readonly string _path;
    private readonly Func<byte[], byte[]> _protect;
    private readonly object _gate = new();
    private AppState _state;

    internal StateStore(string path, Func<byte[], byte[]> protect, Func<byte[], byte[]> unprotect)
    {
        _path = path;
        _protect = protect;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (!File.Exists(path))
        {
            _state = new();
            return;
        }

        byte[] decoded = unprotect(File.ReadAllBytes(path));
        try
        {
            _state = JsonSerializer.Deserialize<AppState>(decoded)
                ?? throw new InvalidDataException("The local app data is empty.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(decoded);
        }
    }

    internal event Action? Changed;

    internal AppState Current
    {
        get { lock (_gate) return _state; }
    }

    internal void Update(Func<AppState, AppState> update)
    {
        lock (_gate)
        {
            AppState next = update(_state);
            if (ReferenceEquals(next, _state))
                return;

            byte[] data = JsonSerializer.SerializeToUtf8Bytes(next);
            string temporary = _path + ".tmp";
            try
            {
                byte[] protectedData = _protect(data);
                using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    stream.Write(protectedData);
                    stream.Flush(flushToDisk: true);
                }
                File.Move(temporary, _path, overwrite: true);
                _state = next;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(data);
            }
        }
        Changed?.Invoke();
    }
}
