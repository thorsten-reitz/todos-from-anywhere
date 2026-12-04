using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using TodosFromAnywhere.Core;

int passed = 0;
void Check(bool result, string description)
{
    if (!result)
        throw new InvalidOperationException(description);
    passed++;
}

async Task Reject<T>(Func<Task> action, string description) where T : Exception
{
    try { await action(); }
    catch (T) { passed++; return; }
    throw new InvalidOperationException(description);
}

var today = new DateOnly(2026, 12, 4);
var draft = TaskDraft.FromExcerpt(AiDrafting.Sample, today);
Check(draft.Title.StartsWith("review", StringComparison.Ordinal), "Action-oriented local title");
Check(draft.DueDate == today.AddDays(1) && draft.Scope == "Team" && draft.Level == "Blocker", "Explicit local date and impact");
Check(TaskDraft.FromExcerpt("Send it soon. It is not a blocker.", today) is { DueDate: null, Scope: null, Level: null },
    "No unsupported date or impact");
Check(TaskDraft.FromExcerpt("Submit by 18 December 2026.", today).DueDate == new DateOnly(2026, 12, 18), "Explicit calendar date");

const string datedTask = "SF2027: Send the format proposal (11.12.2026)";
var december11 = new DateOnly(2026, 12, 11);
Check(TaskDraft.FromExcerpt(datedTask, today).DueDate == december11, "A trailing dotted date is day-month-year");
Check(TaskDraft.FromExcerpt("Send the draft by 4.1.2027", today).DueDate == new DateOnly(2027, 1, 4), "A dotted date after a deadline cue");
Check(TaskDraft.FromExcerpt("Follow up (31.04.2026)", today).DueDate is null, "Invalid dotted dates are ignored");
Check(TaskDraft.FromExcerpt("Send by tomorrow (11.12.2026)", today).DueDate is null, "Conflicting dates need confirmation");
Check(TaskDraft.FromExcerpt("Follow up", today).WithReviewDefaults() is { Scope: "Me", Level: "Important" },
    "New reviews have impact defaults");
Check(draft.WithReviewDefaults() is { Scope: "Team", Level: "Blocker" } &&
    TaskDraft.FromExcerpt("This is company-wide", today).Scope == "Company", "Explicit impact takes priority");

const string offsiteTask = "Send the offsite agenda to the general channel until 10.12.2026";
var december10 = new DateOnly(2026, 12, 10);
Check(TaskDraft.FromExcerpt(offsiteTask, today) is { Title: "Send offsite agenda", Details: "Post it to the general channel" } offsite &&
    offsite.DueDate == december10, "Channel task separates action, destination, and dotted deadline without AI");
Check(TaskDraft.FromExcerpt("Send the file to #general no later than 2026-12-10", today)
    is { Title: "Send file", Details: "Post it to #general" } channelTask && channelTask.DueDate == december10,
    "Channel syntax and ISO deadline");
Check(TaskDraft.FromExcerpt("Schick die Agenda bis 10.12.2026", today).DueDate == december10,
    "German dotted deadline");
Check(TaskDraft.FromExcerpt("Do not send the agenda until 10.12.2026", today).DueDate is null,
    "A do-not-start-before date does not fill the deadline");

const string longRequest = "Please reply to the thread.\r\nInclude the updated plan and flag the open questions.";
Check(TaskDraft.IncludeExcerptInDetails("", longRequest) == (longRequest, true), "An empty Details field receives the full excerpt");
string existingDetails = "Ask the team first.";
var preserved = TaskDraft.IncludeExcerptInDetails(existingDetails, longRequest);
Check(preserved == (existingDetails + Environment.NewLine + Environment.NewLine + longRequest, true),
    "The original text is appended to existing details on a new paragraph");
Check(TaskDraft.IncludeExcerptInDetails(preserved.Text, longRequest.ReplaceLineEndings("\n")) == preserved,
    "Retrying with different line endings does not duplicate the excerpt");
var bounded = TaskDraft.IncludeExcerptInDetails("", new string('a', TaskValues.DetailsLimit - 1) + "😀");
Check(bounded.Text.Length == TaskValues.DetailsLimit - 1 && !bounded.Complete,
    "An overlong fallback preserves complete UTF-16 characters and reports the limit");
string fullDetails = new('x', TaskValues.DetailsLimit);
Check(TaskDraft.IncludeExcerptInDetails(fullDetails, longRequest) == (fullDetails, false),
    "Existing details at the limit are preserved");

const string notesPath = @"C:\Notes\Format proposal (final).txt";
Check(SourceReference.EditorTitlePath("*" + notesPath + " - Notepad++", "Notepad++") == notesPath &&
    SourceReference.EditorTitlePath("Format proposal.txt - Notepad", "Notepad") is null,
    "Editor titles retain exact paths, without guessing from a filename");
Check(SourceReference.FilePath("file:///C:/Notes/Format%20proposal%20(final).txt") == notesPath &&
    SourceReference.FilePath(@"""C:\Notes\Format proposal (final).txt""") == notesPath,
    "File URIs and Explorer's quoted paths resolve to the same source");
Check(SourceReference.FilePath(@"\\server\share\notes.txt") is not null &&
    SourceReference.FilePath(@"\\.\Harddisk0") is null && SourceReference.FilePath(@"C:notes.txt") is null,
    "Only fully qualified Windows files or UNC paths are accepted");
Check(SourceReference.SlackLink("https://workspace.slack.com/archives/C123/p123456?thread_ts=123.456&cid=C123")
    is { Query: "?thread_ts=123.456&cid=C123" } reply && SourceReference.IsSlackMessage(reply),
    "Slack message validation retains thread coordinates");
Check(SourceReference.SlackLink("https://app.slack.com/client/T123/C456") is { } conversation &&
    !SourceReference.IsSlackMessage(conversation) &&
    SourceReference.SlackLink("https://slack.com.example.com/archives/C123/p123456") is null,
    "Conversation links stay distinct from message links and non-Slack hosts are rejected");

const string listUrl = "https://app.slack.com/lists/TWORK/FDEMO";
Check(InboxDestination.ListIdFromUrl(listUrl, "TWORK") == "FDEMO", "Existing list link");
await Reject<InvalidOperationException>(() => Task.Run(() => InboxDestination.ListIdFromUrl(listUrl, "TOTHER")),
    "Reject list URL from a different workspace");

string scratch = Path.Combine(Path.GetTempPath(), "todos-checks-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(scratch);
try
{
    using var cipher = Aes.Create();
    string file = Path.Combine(scratch, "state.dat");
    StateStore Load() => new(file, bytes =>
    {
        byte[] iv = RandomNumberGenerator.GetBytes(16);
        return [.. iv, .. cipher.EncryptCbc(bytes, iv)];
    }, bytes => cipher.DecryptCbc(bytes.AsSpan(16), bytes.AsSpan(0, 16)));
    var store = Load();
    var session = new SlackSession("test-user-token", "UAUTHOR", "TWORK", "Workspace");
    var inbox = new InboxDestination(session.WorkspaceId, session.UserId, "FDEMO", session.WorkspaceName, "Inbox", listUrl);
    store.Update(state => state with { Slack = session, Inbox = inbox, ClientId = "123.456" });

    bool legacyScope = true;
    bool online = false, isPrivate = true, loseResponse = false, holdResponse = false, archived = false;
    int creates = 0;
    string? remoteCapture = null;
    JsonNode? sentFields = null;
    var responseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var http = new HttpClient(new Handler(async request =>
    {
        if (!online)
            throw new HttpRequestException(HttpRequestError.NameResolutionError, "Offline");
        string path = request.RequestUri!.AbsolutePath.Split('/')[^1];
        string text = await request.Content!.ReadAsStringAsync();
        if (path == "oauth.v2.access")
        {
            Check(text.Contains("grant_type=refresh_token") && text.Contains("refresh_token=test-refresh") &&
                !text.Contains("client_secret"), "Refresh uses PKCE public client credentials");
            return JsonResponse("""{"ok":true,"access_token":"rotated","refresh_token":"test-rotated","expires_in":43200}""");
        }
        var body = JsonNode.Parse(text)!;
        Check(body["list_id"]?.GetValue<string>() == inbox.ListId, "Writes stay bound to their original list");
        if (path == "slackLists.items.list")
        {
            if (body["include_list"]?.GetValue<bool>() == true)
                return JsonResponse(InboxResponse(isPrivate, legacyScope));
            if (body["archived"]?.GetValue<bool>() != archived || remoteCapture is null)
                return JsonResponse("""{"ok":true,"items":[],"response_metadata":{"next_cursor":""}}""");
            if (body["cursor"]?.GetValue<string>() == "")
                return JsonResponse("""{"ok":true,"items":[],"response_metadata":{"next_cursor":"second-page"}}""");
            return JsonResponse($$$"""
                {"ok":true,"items":[{"id":"RecDone","list_id":"FDEMO",
                "fields":[{"column_id":"CID","text":"{{{remoteCapture}}}"}]}],"response_metadata":{"next_cursor":""}}
                """);
        }
        if (path != "slackLists.items.create")
            throw new InvalidOperationException("Unexpected Slack request.");
        creates++;
        sentFields = body["initial_fields"];
        remoteCapture = sentFields!.AsArray().Single(field => field!["column_id"]!.GetValue<string>() == "CID")!
            ["rich_text"]![0]!["elements"]![0]!["elements"]![0]!["text"]!.GetValue<string>();
        if (holdResponse)
        {
            requestStarted.SetResult();
            await responseGate.Task;
        }
        if (loseResponse)
            throw new HttpRequestException(HttpRequestError.ResponseEnded, "Response interrupted");
        return JsonResponse("""{"ok":true,"item":{"id":"RecCreated"}}""");
    }));
    var api = new SlackApi(http);
    var sync = new SlackSync(store, api);
    var values = new TaskValues("Review sample", "", null, null, null, "", "Slack · Sample");
    var first = sync.Enqueue(values);
    await sync.SyncAsync(default);
    Check(creates == 0 && store.Current.Tasks.Single().Delivery == Delivery.Waiting, "Offline tasks stay queued");
    Check(!Encoding.UTF8.GetString(File.ReadAllBytes(file)).Contains(values.Title, StringComparison.Ordinal),
        "Protected storage does not hold plaintext");
    store = Load();
    Check(store.Current.Tasks.Single().Id == first.Id && store.Current.Tasks.Single().Values == values,
        "Queued task persists across restart");

    store.Update(state => state with { Slack = session with { UserId = "UDIFFERENT" },
        Tasks = state.Tasks.Select(task => task with { RetryAfter = default }).ToArray() });
    online = true;
    sync = new SlackSync(store, api);
    await sync.SyncAsync(default);
    Check(creates == 0, "Different Slack user's credentials cannot send a queued task");
    store.Update(state => state with { Slack = session with { RefreshToken = "test-refresh", ExpiresAt = DateTimeOffset.UtcNow } });

    isPrivate = false;
    await sync.SyncAsync(default);
    Check(creates == 0 && store.Current.Slack?.RefreshToken == "test-rotated", "Refresh is saved and a public list receives no task");
    store.Update(state => state with { Tasks = state.Tasks.Select(task => task with { RetryAfter = default }).ToArray() });
    isPrivate = true;
    holdResponse = true;
    Task sending = sync.SyncAsync(default);
    await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await sync.SyncAsync(default);
    await Reject<InvalidOperationException>(() => Task.Run(() => sync.Remove(first.Id)), "Cannot remove a task during its write");
    Check(creates == 1 && Load().Current.Tasks.Single().Delivery == Delivery.Uncertain,
        "One create in flight and uncertainty is persisted before save confirmation");
    holdResponse = false;
    responseGate.SetResult();
    await sending;
    Check(store.Current.Tasks.Length == 0, "Successful write removes the queue item");
    Check(sentFields?.AsArray().Count == 4, "Optional empty fields are omitted and source context is retained");

    var interrupted = sync.Enqueue(values with { SourceUrl = "https://example.com/task", DueDate = today });
    loseResponse = true;
    await sync.SyncAsync(default);
    Check(creates == 2 && store.Current.Tasks.Single().Delivery == Delivery.Uncertain, "Interrupted write remains uncertain");
    store = Load();
    store.Update(state => state with { Tasks = state.Tasks.Select(task => task with { RetryAfter = default }).ToArray() });
    sync = new SlackSync(store, api);
    archived = true;
    await sync.SyncAsync(default);
    Check(creates == 2 && store.Current.Tasks.Length == 0 && remoteCapture == interrupted.Id,
        "Paginated archived read-back reconciles an interrupted write without creating a duplicate");

    var uncertain = sync.Enqueue(values);
    await sync.SyncAsync(default);
    remoteCapture = null;
    store.Update(state => state with { Tasks = state.Tasks.Select(task => task with { RetryAfter = default }).ToArray() });
    sync = new SlackSync(store, api);
    await sync.SyncAsync(default);
    Check(creates == 3 && store.Current.Tasks.Single() is { CheckedAbsent: true, Delivery: Delivery.Uncertain },
        "An absent capture ID does not trigger a blind retry");
    loseResponse = false;
    sync.RetryUncertain(uncertain.Id);
    await sync.SyncAsync(default);
    Check(creates == 4 && store.Current.Tasks.Length == 0 && remoteCapture == uncertain.Id,
        "An explicit retry reconciles first and retains the original capture ID");

    var lists = new SlackLists(api, session);
    var oldList = await lists.InspectAsync(inbox.ListId, default);
    var localFile = values with { SourceUrl = notesPath, Scope = "Company" };
    localFile.Validate();
    await lists.WriteTaskAsync(oldList.List, localFile, "check-old-list", default);
    var oldFields = sentFields!.AsArray();
    var sourceContext = oldFields.Single(field => field!["column_id"]!.GetValue<string>() == "CONTEXT");
    Check(!oldFields.Any(field => field!["column_id"]!.GetValue<string>() == "SOURCE") &&
        sourceContext!["rich_text"]![0]!["elements"]![0]!["elements"]![0]!["text"]!.GetValue<string>().EndsWith(notesPath),
        "Local files persist as source context instead of being submitted as Slack web links");
    Check(oldFields.Single(field => field!["column_id"]!.GetValue<string>() == "SCOPE")!["select"]![0]!.GetValue<string>() == "company-old",
        "Company maps to the existing Company-wide option");

    legacyScope = false;
    var newList = await lists.InspectAsync(inbox.ListId, default);
    var oldDraft = values with { SourceUrl = "https://workspace.slack.com/archives/C123/p123456", Scope = "Company-wide" };
    oldDraft.Validate();
    await lists.WriteTaskAsync(newList.List, oldDraft, "check-new-list", default);
    var newFields = sentFields!.AsArray();
    Check(newFields.Single(field => field!["column_id"]!.GetValue<string>() == "SCOPE")!["select"]![0]!.GetValue<string>() == "company" &&
        newFields.Single(field => field!["column_id"]!.GetValue<string>() == "SOURCE")!["link"]![0]!["original_url"]!.GetValue<string>() == oldDraft.SourceUrl,
        "Older queued tasks work with the Company option and Slack permalinks remain clickable");

}
finally
{
    Directory.Delete(scratch, recursive: true);
}

int localPrompts = 0, hostedPrompts = 0;
bool ollamaChatFails = false;
string? aiDate = "2026-12-05";
string? aiDateSource = null;
string? aiDraftOverride = null;
const string response = """{"title":"Review checklist","details":"","due_date":"2026-12-05","scope":"Team","level":"Blocker"}""";
string? sentExcerpt = null;
using var local = new HttpClient(new Handler(async request =>
{
    Check(request.RequestUri!.Host == "127.0.0.1" && request.Headers.Authorization is null, "Ollama stays on loopback without credentials");
    switch (request.RequestUri.AbsolutePath)
    {
        case "/api/tags":
            return JsonResponse("""
                {"models":[
                  {"name":"unverified:latest","size":123,"digest":"e"},
                  {"name":"gemma4:e4b","size":9608350718,"digest":"g","details":{"format":"gguf"}},
                  {"name":"local:latest","size":123,"digest":"a"},
                  {"name":"remote-alias:latest","size":123,"digest":"b"},
                  {"name":"example:cloud","size":123,"digest":"c"},
                  {"name":"embed:latest","size":123,"digest":"d"},
                  {"name":"tagged-remote:latest","size":123,"digest":"r","details":{"format":"gguf"},
                    "remote_model":"provider-model"},
                  {"name":"tagged-embedding:latest","size":123,"digest":"f","details":{"format":"gguf"},
                    "capabilities":["embedding"]},
                  {"name":"removed:latest","size":123,"digest":"h","details":{"format":"gguf"}}]}
                """);
        case "/api/show":
            var model = JsonNode.Parse(await request.Content!.ReadAsStringAsync())!["model"]!.GetValue<string>();
            if (model is "unverified:latest" or "gemma4:e4b")
                return JsonResponse("""{"error":"Could not load model metadata"}""", HttpStatusCode.InternalServerError);
            if (model == "removed:latest")
                return JsonResponse("""{"error":"Model not found"}""", HttpStatusCode.NotFound);
            Check(model is not ("tagged-remote:latest" or "tagged-embedding:latest" or "example:cloud"),
                "Ollama skips metadata checks for entries already excluded by the list");
            return JsonResponse(model switch
            {
                "local:latest" => """{"details":{"format":"gguf"},"capabilities":["completion"]}""",
                "remote-alias:latest" => """{"remote_host":"https://ollama.com","details":{"format":"gguf"},"capabilities":["completion"]}""",
                _ => """{"details":{"format":"gguf"},"capabilities":["embedding"]}"""
            });
        case "/api/chat":
            localPrompts++;
            sentExcerpt = JsonNode.Parse(await request.Content!.ReadAsStringAsync())!["messages"]![1]!["content"]!.GetValue<string>();
            if (ollamaChatFails)
                return JsonResponse("""{"error":"Model runner failed to load"}""", HttpStatusCode.InternalServerError);
            if (aiDraftOverride is not null)
                return JsonResponse(new JsonObject { ["message"] = new JsonObject { ["content"] = aiDraftOverride } }.ToJsonString());
            var answer = JsonNode.Parse(response)!;
            if (aiDate is null)
                answer.AsObject().Remove("due_date");
            else
                answer["due_date"] = aiDate;
            if (aiDateSource is not null)
                answer["date_source"] = aiDateSource;
            return JsonResponse(new JsonObject { ["message"] = new JsonObject { ["content"] = answer.ToJsonString() } }.ToJsonString());
        default:
            throw new InvalidOperationException("Unexpected Ollama request");
    }
}));
using var hosted = new HttpClient(new Handler(async request =>
{
    Check(request.Headers.Authorization?.Parameter == "test-key", "Hosted API uses the selected user's token");
    var requestBody = JsonNode.Parse(await request.Content!.ReadAsStringAsync())!;
    if (request.RequestUri!.Host == "api.openai.com")
    {
        Check(requestBody["store"]!.GetValue<bool>() == false, "Disable Responses API storage");
        sentExcerpt = requestBody["input"]?.GetValue<string>();
        hostedPrompts++;
        return JsonResponse(new JsonObject
        {
            ["status"] = "completed",
            ["output"] = new JsonArray(new JsonObject
            {
                ["content"] = new JsonArray(new JsonObject { ["type"] = "output_text", ["text"] = response })
            })
        }.ToJsonString());
    }
    Check(request.RequestUri.Host == "api.anthropic.com", "Claude request goes to Anthropic");
    sentExcerpt = requestBody["messages"]![0]!["content"]!.GetValue<string>();
    hostedPrompts++;
    return JsonResponse(new JsonObject
    {
        ["stop_reason"] = "end_turn",
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = response })
    }.ToJsonString());
}));
var ai = new AiDrafting(local, hosted);
var ollama = new AiSettings(AiProvider.Ollama, "local:latest");
var models = await ai.LoadModelsAsync(ollama, default);
Check(models.Names.SequenceEqual(["gemma4:e4b", "local:latest"]),
    "A failed metadata request preserves verified models and entries with downloaded weights");
Check(models.Warning?.Contains("Ollama POST /api/show returned HTTP 500. Could not load model metadata") == true,
    "Unverified entries report the metadata endpoint and response");
Check(localPrompts == 0 && hostedPrompts == 0, "Model discovery sends no prompt");
await Reject<AiException>(() => ai.DraftAsync(ollama with { Model = "remote-alias:latest", Automatic = true },
    AiDrafting.Sample, today, default), "Cloud-backed Ollama alias cannot receive a capture");
await Reject<AiException>(() => ai.DraftAsync(ollama with { Model = "unverified:latest", Automatic = true },
    AiDrafting.Sample, today, default), "An unverified model cannot receive a capture");
await Reject<AiException>(() => ai.DraftAsync(ollama with { Model = "tagged-remote:latest", Automatic = true },
    AiDrafting.Sample, today, default), "A remote alias in the installed list cannot use local weights as a fallback");
Check(localPrompts == 0 && hostedPrompts == 0, "Local model failure sends no excerpt");
Check((await ai.DraftAsync(ollama, AiDrafting.Sample, today, default)).Level == "Blocker" &&
    sentExcerpt == AiDrafting.Sample && localPrompts == 1, "Verified Ollama can draft locally");
var gemma = ollama with { Model = "gemma4:e4b" };
Check((await ai.DraftAsync(gemma, AiDrafting.Sample, today, default)).Title == "Review checklist" &&
    sentExcerpt == AiDrafting.Sample && localPrompts == 2, "The installed model can pass Test model despite /api/show HTTP 500");
aiDate = null;
Check((await ai.DraftAsync(ollama, datedTask, today, default)).DueDate == december11,
    "An explicit date is retained when AI omits the field");
aiDate = "11.12.2026";
Check((await ai.DraftAsync(ollama, datedTask, today, default)).DueDate == december11,
    "An explicit date is retained when AI uses a local date format");
aiDate = "2027-03-01";
aiDateSource = "until 10.12.2026";
Check(await ai.DraftAsync(ollama, offsiteTask, today, default)
    is { Title: "Send offsite agenda", Details: "Post it to the general channel", SuggestedDueDate: null } aiOffsite &&
    aiOffsite.DueDate == december10, "AI cannot replace the locally verified channel task and explicit date");
const string ambiguousTask = "Send the offsite agenda by the end of next week";
aiDate = "2026-12-11";
aiDateSource = "by the end of next week";
Check(await ai.DraftAsync(ollama, ambiguousTask, today, default)
    is { DueDate: null, SuggestedDueDate: { SourcePhrase: "by the end of next week" } suggestion } &&
    suggestion.Date == december11, "Ambiguous deadline stays separate and retains the exact source phrase");
aiDateSource = "by Friday of next week";
Check(await ai.DraftAsync(ollama, ambiguousTask, today, default) is { DueDate: null, SuggestedDueDate: null },
    "An invented date quote produces no suggestion");
aiDateSource = "offsite agenda";
Check(await ai.DraftAsync(ollama, ambiguousTask, today, default) is { DueDate: null, SuggestedDueDate: null },
    "An exact quote without a time expression produces no suggestion");
Check(TaskDraft.DateSuggestion("Discuss the dates 10.12.2026 and 11.12.2026", today, "2026-12-11", "10.12.2026") is null,
    "A proposed ISO date must agree with its parseable quoted date");
foreach (string incomplete in new[] { "", "{", """{"title":"Reply"}""" })
{
    aiDraftOverride = incomplete;
    await Reject<IncompleteDraftException>(() => ai.DraftAsync(ollama, longRequest, today, default),
        "An empty, truncated, or incomplete model result is eligible for the Details fallback");
}
aiDraftOverride = null;
ollamaChatFails = true;
try
{
    await ai.DraftAsync(gemma, AiDrafting.Sample, today, default);
    throw new InvalidOperationException("Expected a chat error");
}
catch (AiException ex)
{
    Check(ex is not IncompleteDraftException && ex.Status == HttpStatusCode.InternalServerError &&
        ex.Message.Contains("Ollama POST /api/chat returned HTTP 500. Model runner failed to load"),
        "Inference failure identifies the chat endpoint and Ollama's error");
}
var unsupported = await ai.DraftAsync(new AiSettings(AiProvider.OpenAI, "gpt-test", ApiKey: "test-key"),
    "Send it soon", today, default);
Check(unsupported is { DueDate: null, Level: null, Scope: null } && sentExcerpt == "Send it soon",
    "Hosted AI sends only selected content and rejects unsupported date and impact");
await ai.DraftAsync(new AiSettings(AiProvider.Claude, "claude-test", ApiKey: "test-key"), AiDrafting.Sample, today, default);
Check(hostedPrompts == 2 && sentExcerpt == AiDrafting.Sample, "Claude sends only the excerpt as user content");
Console.WriteLine($"Passed {passed} application checks.");

static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK) => new(status)
{
    Content = new StringContent(json, Encoding.UTF8, "application/json")
};

static string InboxResponse(bool isPrivate, bool legacyScope) => $$$$"""
{"ok":true,"items":[],"list":{"id":"FDEMO","title":"Inbox","user":"UAUTHOR","is_public":{{{{(!isPrivate).ToString().ToLowerInvariant()}}}},
"editable":true,"public_url_shared":false,"org_or_workspace_access":"none","permalink":"https://app.slack.com/lists/TWORK/FDEMO",
"list_metadata":{"schema":[
  {"id":"TITLE","key":"title","type":"text"},
  {"id":"DETAILS","key":"details","type":"rich_text"},
  {"id":"DUE","type":"todo_due_date"},
  {"id":"DONE","type":"todo_completed"},
  {"id":"SOURCE","key":"source","type":"link"},
  {"id":"CONTEXT","key":"source_label","type":"text"},
  {"id":"CID","key":"capture_id","type":"text"},
  {"id":"SCOPE","key":"impact_scope","type":"select","options":{"choices":[
    {"label":"Me","value":"me"},{"label":"Team","value":"team"},{"label":"{{{{(legacyScope ? "Company-wide" : "Company")}}}}","value":"{{{{(legacyScope ? "company-old" : "company")}}}}"}]}},
  {"id":"LEVEL","key":"impact_level","type":"select","options":{"choices":[
    {"label":"Nice to have","value":"nice"},{"label":"Important","value":"important"},{"label":"Blocker","value":"blocker"}]}}
]}}}
""";

sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handle) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        handle(request);
}
