using TodosFromAnywhere.Core;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

if (args is not [var clientId] || !Regex.IsMatch(clientId, @"\A[0-9]+\.[0-9]+\z"))
{
    Console.Error.WriteLine("Usage: dotnet run --project tools/SlackListsPilot -- <Slack Client ID>");
    return 2;
}

using var cancel = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cancel.Cancel();
};
using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
{
    Timeout = TimeSpan.FromSeconds(25)
};
var slack = new SlackApi(http);
string? createdListId = null;

try
{
    var session = await DesktopOAuth.AuthorizeAsync(slack, clientId, cancel.Token);
    Console.WriteLine($"Connected to {session.WorkspaceName} ({session.WorkspaceId}) as {session.UserId}.");
    Console.Write("Create a private pilot list and one synthetic task in this workspace? [y/N] ");
    if (!string.Equals(Console.ReadLine()?.Trim(), "y", StringComparison.OrdinalIgnoreCase))
    {
        Console.WriteLine("Connection verified. List creation skipped.");
        return 0;
    }

    var lists = new SlackLists(slack, session);
    string name = "TODOs from anywhere pilot " + DateTime.UtcNow.ToString("yyyy-MM-dd HHmmss 'UTC'", CultureInfo.InvariantCulture);
    var created = await lists.CreateAsync(name, cancel.Token);
    createdListId = created.Id;
    Console.WriteLine($"Created pilot list {name} ({createdListId}).");

    var sample = PilotTask.ForDate(DateOnly.FromDateTime(DateTime.Now).AddDays(1));
    string itemId = await lists.CreateTaskAsync(created, sample, cancel.Token);
    Console.WriteLine($"Created synthetic task {itemId}.");
    var readBack = await lists.ReadTaskAsync(created, itemId, cancel.Token);
    if (readBack.ListLink is string listLink)
        Console.WriteLine(listLink);
    SlackLists.VerifyTask(created, sample, readBack);
    Console.WriteLine("Verified private list visibility, title, details, due date, impact, source link, capture ID, and open status in Slack.");
    Console.WriteLine("The pilot list is available for inspection in Slack.");
    return 0;
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine(cancel.IsCancellationRequested ? "Pilot cancelled." : "The Slack request timed out.");
}
catch (SlackPilotException ex)
{
    Console.Error.WriteLine(ex.Message);
}
catch (HttpRequestException)
{
    Console.Error.WriteLine("The pilot could not reach Slack. Check the connection and the workspace before retrying.");
}
catch (JsonException)
{
    Console.Error.WriteLine("Slack returned data the pilot could not read.");
}

if (createdListId is not null)
    Console.Error.WriteLine($"Inspect pilot list {createdListId} in Slack before running the check again.");
return 1;
