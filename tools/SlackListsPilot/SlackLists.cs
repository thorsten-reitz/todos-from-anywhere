using System.Globalization;
using System.Text.Json;

namespace SlackListsPilot;

internal sealed class SlackLists(SlackApi api, SlackSession session)
{
    private static readonly Choice[] Scopes =
        [new("me", "Me", "gray"), new("team", "Team", "blue"), new("company", "Company-wide", "purple")];
    private static readonly Choice[] Levels =
        [new("nice_to_have", "Nice to have", "gray"), new("important", "Important", "yellow"), new("blocker", "Blocker", "red")];

    internal async Task<PilotList> CreateAsync(string name, CancellationToken ct)
    {
        var response = await api.ListMethodAsync("slackLists.create", new
        {
            name,
            todo_mode = true,
            schema = new object[]
            {
                new { key = "title", name = "Task", type = "text", is_primary_column = true },
                new { key = "details", name = "Details", type = "rich_text" },
                SelectColumn("impact_scope", "Impact scope", Scopes),
                SelectColumn("impact_level", "Impact level", Levels),
                new { key = "source", name = "Source", type = "link" },
                new { key = "capture_id", name = "Capture ID", type = "text" }
            }
        }, session, ct);
        return new PilotList(response.Required("list_id"), response.Property("list_metadata"));
    }

    internal async Task<string> CreateTaskAsync(PilotList list, PilotTask task, CancellationToken ct)
    {
        TaskColumns columns = Columns(list);
        string scope = Option(columns.Scope, task.Scope);
        string level = Option(columns.Level, task.Level);
        var response = await api.ListMethodAsync("slackLists.items.create", new
        {
            list_id = list.Id,
            initial_fields = new object[]
            {
                TextField(columns.Title, task.Title),
                TextField(columns.Details, task.Details),
                new { column_id = Id(columns.DueDate), date = new[] { task.DueDate } },
                new { column_id = Id(columns.Scope), select = new[] { scope } },
                new { column_id = Id(columns.Level), select = new[] { level } },
                new { column_id = Id(columns.Source), link = new[] { new { original_url = task.Source, display_as_url = true } } },
                TextField(columns.CaptureId, task.CaptureId),
                new { column_id = Id(columns.Completed), checkbox = false }
            }
        }, session, ct);

        return response.Object("item").Required("id");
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
        AssertField(SingleString(Field(columns.Scope), "select") == Option(columns.Scope, task.Scope), "Impact scope");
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
        JsonElement Column(string property, string expected)
        {
            var matches = schema.Where(x => x.String(property) == expected).ToArray();
            return matches.Length == 1 ? matches[0] :
                throw new SlackPilotException($"The created list did not return a unique {expected} column.");
        }

        return new TaskColumns(Column("key", "title"), Column("key", "details"), Column("type", "todo_due_date"),
            Column("key", "impact_scope"), Column("key", "impact_level"), Column("key", "source"),
            Column("key", "capture_id"), Column("type", "todo_completed"));
    }

    private static string Id(JsonElement column) => column.Required("id");

    private static string Option(JsonElement column, string label) =>
        column.Object("options").Array("choices").FirstOrDefault(x => x.String("label") == label).String("value")
        ?? throw new SlackPilotException($"The list did not return the {label} choice.");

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
        JsonElement Level, JsonElement Source, JsonElement CaptureId, JsonElement Completed);
}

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
