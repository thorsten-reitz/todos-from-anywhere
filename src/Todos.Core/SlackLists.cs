using System.Globalization;
using System.Text.Json;

namespace TodosFromAnywhere.Core;

internal sealed class SlackLists(SlackApi api, SlackSession session)
{
    private static readonly Choice[] Scopes =
        [new("me", "Me", "gray"), new("team", "Team", "blue"), new("company", "Company", "purple")];
    private static readonly Choice[] Levels =
        [new("nice_to_have", "Nice to have", "gray"), new("important", "Important", "yellow"), new("blocker", "Blocker", "red")];

    internal async Task<PilotList> CreateAsync(string name, CancellationToken ct, bool includeSourceLabel = false)
    {
        List<object> schema =
        [
            new { key = "title", name = "Task", type = "text", is_primary_column = true },
            new { key = "details", name = "Details", type = "rich_text" },
            SelectColumn("impact_scope", "Impact scope", Scopes),
            SelectColumn("impact_level", "Impact level", Levels),
            new { key = "source", name = "Source", type = "link" },
            new { key = "capture_id", name = "Capture ID", type = "text" }
        ];
        if (includeSourceLabel)
            schema.Insert(5, new { key = "source_label", name = "Source context", type = "text" });

        var response = await api.ListMethodAsync("slackLists.create", new { name, todo_mode = true, schema }, session, ct);
        return new PilotList(response.Required("list_id"), response.Property("list_metadata"));
    }

    internal async Task<string> CreateTaskAsync(PilotList list, PilotTask task, CancellationToken ct)
    {
        return await WriteTaskAsync(list, new TaskValues(task.Title, task.Details,
            DateOnly.ParseExact(task.DueDate, "yyyy-MM-dd", CultureInfo.InvariantCulture), task.Scope, task.Level,
            task.Source, ""), task.CaptureId, ct);
    }

    internal async Task<string> WriteTaskAsync(PilotList list, TaskValues task, string captureId, CancellationToken ct)
    {
        TaskColumns columns = Columns(list);
        List<object> fields =
        [
            TextField(columns.Title, task.Title),
            TextField(columns.CaptureId, captureId),
            new { column_id = Id(columns.Completed), checkbox = false }
        ];

        if (task.Details.Length > 0)
            fields.Add(TextField(columns.Details, task.Details));
        if (task.DueDate is DateOnly due)
            fields.Add(new { column_id = Id(columns.DueDate), date = new[] { due.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) } });
        if (task.Scope is string scope)
            fields.Add(new { column_id = Id(columns.Scope), select = new[] { ScopeOption(columns.Scope, scope) } });
        if (task.Level is string level)
            fields.Add(new { column_id = Id(columns.Level), select = new[] { Option(columns.Level, level) } });
        if (TaskValues.WebLink(task.SourceUrl) is not null)
            fields.Add(new { column_id = Id(columns.Source), link = new[] { new { original_url = task.SourceUrl, display_as_url = true } } });
        string context = task.SourceLabel;
        if (SourceReference.FilePath(task.SourceUrl) is string path)
            context = context.Length == 0 ? path : $"{context}\n{path}";
        if (context.Length > 0)
            fields.Add(TextField(columns.SourceLabel, context));

        var response = await api.ListMethodAsync("slackLists.items.create", new
        {
            list_id = list.Id,
            initial_fields = fields
        }, session, ct);

        return response.Object("item").Required("id");
    }

    internal async Task<SlackInbox> InspectAsync(string listId, CancellationToken ct)
    {
        var response = await api.ListMethodAsync("slackLists.items.list",
            new { list_id = listId, limit = 1, include_list = true }, session, ct);
        var remoteList = response.Object("list");
        if (remoteList.Required("id") != listId || remoteList.String("user") != session.UserId ||
            remoteList.Property("editable").ValueKind == JsonValueKind.False ||
            remoteList.Property("is_public").ValueKind != JsonValueKind.False ||
            remoteList.Property("public_url_shared").ValueKind == JsonValueKind.True ||
            remoteList.String("org_or_workspace_access") is string access && access != "none")
            throw new SlackPilotException("Choose a private, editable Slack list owned by your connected account.", "inbox_visibility");

        var list = new PilotList(listId, remoteList.Object("list_metadata"));
        TaskColumns columns = Columns(list);
        if (columns.SourceLabel.ValueKind != JsonValueKind.Object)
            throw new SlackPilotException("This list is missing the Source context column. Choose a list created by the tray app.", "inbox_schema");
        foreach (Choice choice in Scopes)
            _ = ScopeOption(columns.Scope, choice.Label);
        foreach (Choice choice in Levels)
            _ = Option(columns.Level, choice.Label);

        var destination = new InboxDestination(session.WorkspaceId, session.UserId, listId, session.WorkspaceName,
            remoteList.String("title") ?? "TODOs from anywhere", remoteList.String("permalink"));
        return new SlackInbox(destination, list);
    }

    internal async Task<bool> ContainsCaptureAsync(PilotList list, string captureId, CancellationToken ct)
    {
        string columnId = Id(Columns(list).CaptureId);
        foreach (bool archived in new[] { false, true })
        {
            string cursor = "";
            var seen = new HashSet<string>(StringComparer.Ordinal);
            do
            {
                if (!seen.Add(cursor))
                    throw new SlackPilotException("Slack repeated a list page. The task is still awaiting confirmation.");

                var page = await api.ListMethodAsync("slackLists.items.list",
                    new { list_id = list.Id, archived, cursor, limit = 500 }, session, ct);
                if (page.Property("items").ValueKind != JsonValueKind.Array)
                    throw new SlackPilotException("Slack did not return the requested list items.");

                foreach (var item in page.Array("items"))
                {
                    if (item.Required("list_id") != list.Id)
                        throw new SlackPilotException("Slack returned a task from a different list.");
                    if (item.Array("fields").Any(field => field.String("column_id") == columnId &&
                        (field.String("text") == captureId || field.String("value") == captureId || Text(field) == captureId)))
                        return true;
                }

                cursor = page.Object("response_metadata").String("next_cursor") ?? "";
            } while (cursor.Length > 0);
        }
        return false;
    }

    internal async Task<PilotReadBack> ReadTaskAsync(PilotList list, string itemId, CancellationToken ct)
    {
        var response = await api.ListMethodAsync("slackLists.items.info", new { list_id = list.Id, id = itemId }, session, ct);
        var remoteList = response.Object("list");
        var record = response.Object("record");
        if (remoteList.Required("id") != list.Id || record.Required("id") != itemId || record.Required("list_id") != list.Id)
            throw new SlackPilotException("Slack returned a different list or task during read-back.");
        if (remoteList.Property("is_public").ValueKind != JsonValueKind.False ||
            remoteList.Property("public_url_shared").ValueKind == JsonValueKind.True ||
            remoteList.String("org_or_workspace_access") is string access && access != "none")
            throw new SlackPilotException("Slack did not report private visibility for the pilot list.");

        return new PilotReadBack(record, remoteList.String("permalink"));
    }

    internal static void VerifyTask(PilotList list, PilotTask task, PilotReadBack readBack)
    {
        TaskColumns columns = Columns(list);
        var fields = readBack.Record.Array("fields").ToDictionary(x => x.Required("column_id"));
        JsonElement Field(JsonElement column)
        {
            if (fields.TryGetValue(Id(column), out var field))
                return field;
            throw new SlackPilotException($"Slack did not return the {column.Required("name")} field.");
        }

        AssertField(Text(Field(columns.Title)) == task.Title, "Task title");
        AssertField(Text(Field(columns.Details)) == task.Details, "Details");
        AssertField(SingleString(Field(columns.DueDate), "date") == task.DueDate, "Due date");
        AssertField(SingleString(Field(columns.Scope), "select") == ScopeOption(columns.Scope, task.Scope), "Impact scope");
        AssertField(SingleString(Field(columns.Level), "select") == Option(columns.Level, task.Level), "Impact level");
        AssertField(Field(columns.Source).Array("link").Any(link =>
            (link.String("originalUrl") ?? link.String("original_url")) == task.Source), "Source");
        AssertField(Text(Field(columns.CaptureId)) == task.CaptureId, "Capture ID");
        AssertField(Field(columns.Completed).Property("checkbox").ValueKind == JsonValueKind.False, "Open status");
    }

    private static void AssertField(bool verified, string name)
    {
        if (!verified)
            throw new SlackPilotException($"The {name} field did not match after reading the task back from Slack.");
    }

    private static string? SingleString(JsonElement field, string property)
    {
        var values = field.Array(property).ToArray();
        return values is [{ ValueKind: JsonValueKind.String } value] ? value.GetString() : null;
    }

    private static string Text(JsonElement field) => string.Concat(
        field.Array("rich_text")
            .SelectMany(x => x.Array("elements"))
            .SelectMany(x => x.Array("elements"))
            .Select(x => x.String("text")));

    private static TaskColumns Columns(PilotList list)
    {
        var schema = list.Metadata.Array("schema").ToArray();
        JsonElement Column(string property, string expected, string type, bool optional = false)
        {
            var matches = schema.Where(x => x.String(property) == expected && x.String("type") == type).ToArray();
            if (matches.Length == 1)
                return matches[0];
            if (optional && matches.Length == 0)
                return default;
            throw new SlackPilotException($"The list did not return a unique {expected} column of type {type}.", "inbox_schema");
        }

        return new TaskColumns(Column("key", "title", "text"), Column("key", "details", "rich_text"),
            Column("type", "todo_due_date", "todo_due_date"), Column("key", "impact_scope", "select"),
            Column("key", "impact_level", "select"), Column("key", "source", "link"), Column("key", "capture_id", "text"),
            Column("type", "todo_completed", "todo_completed"), Column("key", "source_label", "text", optional: true));
    }

    private static string Id(JsonElement column) => column.Required("id");

    private static string ScopeOption(JsonElement column, string scope)
    {
        string label = TaskValues.NormalizeScope(scope)!;
        if (label == "Company")
            return FindOption(column, label) ?? Option(column, "Company-wide");
        return Option(column, label);
    }

    private static string Option(JsonElement column, string label) =>
        FindOption(column, label) ?? throw new SlackPilotException($"The list did not return the {label} choice.");

    private static string? FindOption(JsonElement column, string label) =>
        column.Object("options").Array("choices").FirstOrDefault(x => x.String("label") == label).String("value");

    private static object SelectColumn(string key, string name, Choice[] choices) => new
    {
        key,
        name,
        type = "select",
        options = new
        {
            format = "single_select",
            choices = choices.Select(x => new { value = x.Value, label = x.Label, color = x.Color })
        }
    };

    private static object TextField(JsonElement column, string text) => new
    {
        column_id = Id(column),
        rich_text = new[] { new
        {
            type = "rich_text",
            elements = new[] { new { type = "rich_text_section", elements = new[] { new { type = "text", text } } } }
        } }
    };

    private sealed record Choice(string Value, string Label, string Color);
    private sealed record TaskColumns(JsonElement Title, JsonElement Details, JsonElement DueDate, JsonElement Scope,
        JsonElement Level, JsonElement Source, JsonElement CaptureId, JsonElement Completed, JsonElement SourceLabel);
}

internal sealed record SlackInbox(InboxDestination Destination, PilotList List);

internal sealed record PilotList(string Id, JsonElement Metadata);

internal sealed record PilotReadBack(JsonElement Record, string? ListLink);

internal sealed record PilotTask(string Title, string Details, string DueDate, string Scope, string Level, string Source, string CaptureId)
{
    internal static PilotTask ForDate(DateOnly date) => new(
        "Verify Slack Lists task creation",
        "Synthetic integration check from TODOs from anywhere.",
        date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        "Team",
        "Important",
        "https://example.com/todos-pilot",
        Guid.NewGuid().ToString("N"));
}
