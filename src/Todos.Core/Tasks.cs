using System.Globalization;
using System.Text.RegularExpressions;

namespace TodosFromAnywhere.Core;

internal sealed record TaskValues(string Title, string Details, DateOnly? DueDate, string? Scope, string? Level,
    string SourceUrl, string SourceLabel)
{
    internal const int TitleLimit = 200;
    internal const int DetailsLimit = 12_000;
    internal const int SourceLabelLimit = 500;
    internal const int SourceUrlLimit = 2_000;

    internal const string DefaultScope = "Me";
    internal const string DefaultLevel = "Important";

    internal static readonly string[] Scopes = [DefaultScope, "Team", "Company"];
    internal static readonly string[] Levels = ["Nice to have", "Important", "Blocker"];

    internal static Uri? WebLink(string text) =>
        Uri.TryCreate(text, UriKind.Absolute, out var url) && url.Scheme is "https" or "http" &&
        url.Host.Length > 0 && url.UserInfo.Length == 0 ? url : null;

    internal static string? NormalizeScope(string? scope) => scope == "Company-wide" ? "Company" : scope;

    internal void Validate()
    {
        if (string.IsNullOrWhiteSpace(Title) || Title.Length > TitleLimit)
            throw new InvalidOperationException($"Enter a task title of 1–{TitleLimit} characters.");
        if (Details.Length > DetailsLimit || SourceLabel.Length > SourceLabelLimit)
            throw new InvalidOperationException("Shorten the task details or source context.");
        if (Scope is not null && !Scopes.Contains(NormalizeScope(Scope)) || Level is not null && !Levels.Contains(Level))
            throw new InvalidOperationException("Choose a supported impact scope and level.");
        if (SourceUrl.Length > SourceUrlLimit || SourceUrl.Length > 0 && WebLink(SourceUrl) is null && SourceReference.FilePath(SourceUrl) is null)
            throw new InvalidOperationException("Enter an HTTP or HTTPS link, a full Windows file path, or leave the source blank.");
    }
}

internal sealed record TaskDraft(string Title, string Details = "", DateOnly? DueDate = null, string? Scope = null, string? Level = null)
{
    private static readonly Regex Action = new(
        @"^(?:(?:please|could you|can you|would you|we need to|I need to)\s+)?(?:send|review|check|update|fix|write|ask|confirm|share|schedule|add|remove|create|prepare|finish|follow up|reply|investigate|test|verify|resolve|submit|call|book)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static TaskDraft FromExcerpt(string excerpt, DateOnly today)
    {
        var lines = excerpt.Split(['\r', '\n', '!', '?'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.TrimStart(' ', '-', '•', '*'))
            .Where(line => line.Length > 0).ToArray();
        string first = lines.FirstOrDefault(Action.IsMatch) ?? lines.FirstOrDefault() ?? "";
        first = Regex.Replace(first, @"^(?:please|could you|can you|would you|we need to|I need to)\s+", "", RegexOptions.IgnoreCase);
        first = Regex.Replace(first, @"\s+", " ").TrimEnd('.');
        return new TaskDraft(TrimTo(first, TaskValues.TitleLimit), DueDate: FindDate(excerpt, today),
            Scope: FindImpact(excerpt, (@"\b(?:company[- ]wide|whole company|entire company)\b", "Company"),
                (@"\b(?:for (?:the|our) team|blocks? (?:the|our) (?:\w+ ){0,3}team)\b", "Team"),
                (@"\b(?:only for me|just for me|only affects me)\b", "Me")),
            Level: FindImpact(excerpt, (@"\b(?:blocker|blocks? (?:the|our|my)|blocked by this)\b", "Blocker"),
                (@"\bimportant\b", "Important"), (@"\bnice[- ]to[- ]have\b", "Nice to have")));
    }

    internal TaskDraft WithReviewDefaults() => this with
    {
        Scope = Scope ?? TaskValues.DefaultScope,
        Level = Level ?? TaskValues.DefaultLevel
    };

    private static DateOnly? FindDate(string excerpt, DateOnly today)
    {
        const string month = @"(?:Jan(?:uary)?|Feb(?:ruary)?|Mar(?:ch)?|Apr(?:il)?|May|Jun(?:e)?|Jul(?:y)?|Aug(?:ust)?|Sep(?:tember)?|Oct(?:ober)?|Nov(?:ember)?|Dec(?:ember)?)";
        const string weekday = @"(?:Monday|Tuesday|Wednesday|Thursday|Friday|Saturday|Sunday)";
        const string dottedDate = @"\d{1,2}\.\d{1,2}\.\d{4}";
        string explicitDate = $@"{dottedDate}|\d{{4}}-\d{{2}}-\d{{2}}|\d{{1,2}}\s+{month}\s+\d{{4}}|{month}\s+\d{{1,2}},?\s+\d{{4}}";
        string pattern =
            $@"\b(?:by|due(?:\s+on)?|deadline(?:\s+is)?|before)\s*:?\s*(?<date>{explicitDate}|today|tomorrow|(?:(?:this|next week on)\s+)?{weekday})\b";
        var dates = new HashSet<DateOnly>();
        foreach (Match match in Regex.Matches(excerpt,
            $@"{pattern}|\([ \t]*(?<date>{dottedDate})[ \t]*\)[ \t]*[,.!?]?[ \t\r]*$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Multiline))
        {
            string value = match.Groups["date"].Value.ToLowerInvariant();
            if (value.Contains('.'))
            {
                if (DateOnly.TryParseExact(value, "d.M.yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dotted))
                    dates.Add(dotted);
                continue;
            }

            if (DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ||
                value.Any(char.IsDigit) && DateOnly.TryParse(value, CultureInfo.GetCultureInfo("en-US"), DateTimeStyles.None, out date))
                dates.Add(date);
            else if (value == "today")
                dates.Add(today);
            else if (value == "tomorrow")
                dates.Add(today.AddDays(1));
            else if (Enum.TryParse<DayOfWeek>(value.Split(' ')[^1], true, out var day))
            {
                int distance = ((int)day - (int)today.DayOfWeek + 7) % 7;
                if (value.StartsWith("next week on "))
                    distance = ((int)day + 6) % 7 + 7 - ((int)today.DayOfWeek + 6) % 7;
                dates.Add(today.AddDays(distance));
            }
        }
        return dates.Count == 1 ? dates.Single() : null;
    }

    private static string? FindImpact(string excerpt, params (string Pattern, string Label)[] choices)
    {
        var positive = choices.Where(choice => Regex.Matches(excerpt, choice.Pattern, RegexOptions.IgnoreCase)
            .Any(match => !Regex.IsMatch(excerpt[Math.Max(0, match.Index - 25)..match.Index],
                @"\b(?:not|no|isn't|isn’t|never)\s+(?:a\s+|that\s+|very\s+)?$", RegexOptions.IgnoreCase)))
            .Select(choice => choice.Label).ToArray();
        return positive is [var label] ? label : null;
    }

    internal static string TrimTo(string text, int length) =>
        text.Length <= length ? text : text[..(char.IsHighSurrogate(text[length - 1]) ? length - 1 : length)].TrimEnd();
}

internal sealed record InboxDestination(string WorkspaceId, string UserId, string ListId, string WorkspaceName,
    string Name, string? Permalink)
{
    internal bool Matches(SlackSession? session) => session?.WorkspaceId == WorkspaceId && session.UserId == UserId;

    internal static string ListIdFromUrl(string text, string workspaceId)
    {
        var link = TaskValues.WebLink(text);
        if (link is null || link.Scheme != "https" || !link.IsDefaultPort ||
            !(link.Host.Equals("slack.com", StringComparison.OrdinalIgnoreCase) ||
              link.Host.EndsWith(".slack.com", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Paste the HTTPS link copied from your Slack list.");

        var path = link.AbsolutePath.Trim('/').Split('/');
        if (path is not ["lists", var workspace, var listId] || workspace != workspaceId ||
            !Regex.IsMatch(listId, @"\AF[A-Z0-9]+\z"))
            throw new InvalidOperationException("Paste a list link from the connected Slack workspace.");

        return listId;
    }
}
