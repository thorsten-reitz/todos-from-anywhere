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

internal sealed record DueDateSuggestion(DateOnly Date, string SourcePhrase);

internal sealed record TaskDraft(string Title, string Details = "", DateOnly? DueDate = null, string? Scope = null,
    string? Level = null, DueDateSuggestion? SuggestedDueDate = null)
{
    private static readonly Regex Action = new(
        @"^(?:(?:please|could you|can you|would you|we need to|I need to)\s+)?(?:send|review|check|update|fix|write|ask|confirm|share|schedule|add|remove|create|prepare|finish|follow up|reply|investigate|test|verify|resolve|submit|call|book)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private const string Month = @"(?:Jan(?:uary)?|Feb(?:ruary)?|Mar(?:ch)?|Apr(?:il)?|May|Jun(?:e)?|Jul(?:y)?|Aug(?:ust)?|Sep(?:tember)?|Oct(?:ober)?|Nov(?:ember)?|Dec(?:ember)?)";
    private const string Weekday = @"(?:Monday|Tuesday|Wednesday|Thursday|Friday|Saturday|Sunday)";
    private const string DottedDate = @"\d{1,2}\.\d{1,2}\.\d{4}";
    private static readonly string ExplicitDate =
        $@"{DottedDate}|\d{{4}}-\d{{2}}-\d{{2}}|\d{{1,2}}\s+{Month}\s+\d{{4}}|{Month}\s+\d{{1,2}},?\s+\d{{4}}";
    private static readonly Regex Deadline = new(
        $@"\b(?<cue>no later than|due(?:\s+on)?|deadline(?:\s+is)?|by|until|before|bis(?:\s+zum)?|spätestens(?:\s+am)?)\s*:?\s*(?<date>{ExplicitDate}|today|tomorrow|(?:(?:this|next week on)\s+)?{Weekday})\b" +
        $@"|\([ \t]*(?<date>{DottedDate})[ \t]*\)[ \t]*[,.!?]?[ \t\r]*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Multiline);

    private static readonly Regex ChannelDelivery = new(
        @"\A(?<verb>send|post|share)\s+(?:the\s+)?(?<item>.+)\s+(?:to|in)\s+(?<channel>#[\w-]+|[^.!?]+?\bchannel)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static TaskDraft FromExcerpt(string excerpt, DateOnly today)
    {
        var lines = excerpt.Split(['\r', '\n', '!', '?'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.TrimStart(' ', '-', '•', '*'))
            .Where(line => line.Length > 0).ToArray();
        string first = lines.FirstOrDefault(Action.IsMatch) ?? lines.FirstOrDefault() ?? "";
        first = Regex.Replace(first, @"^(?:please|could you|can you|would you|we need to|I need to)\s+", "", RegexOptions.IgnoreCase);
        first = Regex.Replace(first, @"\s+", " ").TrimEnd('.');
        DateOnly? due = FindDate(excerpt, today);
        if (due is not null && DeadlineMatches(first).LastOrDefault(match =>
            first[(match.Index + match.Length)..].Trim(' ', '\t', ',', '.').Length == 0 &&
            ResolveDate(match.Groups["date"].Value, today) == due) is { } suffix)
            first = first[..suffix.Index].TrimEnd(' ', ',', ';');

        string details = "";
        // A one-line send instruction can be split without changing the action or destination.
        if (lines.Length == 1 && ChannelDelivery.Match(first) is { Success: true } delivery)
        {
            string verb = delivery.Groups["verb"].Value;
            first = $"{char.ToUpperInvariant(verb[0])}{verb[1..].ToLowerInvariant()} {delivery.Groups["item"].Value}";
            details = $"Post it to {delivery.Groups["channel"].Value}";
        }
        return new TaskDraft(TrimTo(first, TaskValues.TitleLimit), Details: TrimTo(details, TaskValues.DetailsLimit), DueDate: due,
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
        var dates = DeadlineMatches(excerpt)
            .Select(match => ResolveDate(match.Groups["date"].Value, today))
            .Where(date => date.HasValue).Distinct().Take(2).ToArray();
        return dates is [var date] ? date : null;
    }

    private static IEnumerable<Match> DeadlineMatches(string text) =>
        Deadline.Matches(text).Cast<Match>().Where(match =>
            !match.Groups["cue"].Value.Equals("until", StringComparison.OrdinalIgnoreCase) ||
            !Regex.IsMatch(text[..match.Index], @"\b(?:not|don['’]t|never|wait)\b[^.;!?\r\n]*\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));

    private static DateOnly? ResolveDate(string value, DateOnly today)
    {
        value = Regex.Replace(value.ToLowerInvariant(), @"\s+", " ");
        if (value.Contains('.'))
            return DateOnly.TryParseExact(value, "d.M.yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dotted)
                ? dotted : null;

        if (DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ||
            Regex.IsMatch(value, $@"\A(?:{ExplicitDate})\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) &&
            DateOnly.TryParse(value, CultureInfo.GetCultureInfo("en-US"), DateTimeStyles.None, out date))
            return date;
        if (value == "today")
            return today;
        if (value == "tomorrow")
            return today.AddDays(1);
        if (!Regex.IsMatch(value, $@"\A(?:(?:this|next week on)\s+)?{Weekday}\z", RegexOptions.IgnoreCase) ||
            !Enum.TryParse<DayOfWeek>(value.Split(' ')[^1], true, out var day))
            return null;

        int distance = ((int)day - (int)today.DayOfWeek + 7) % 7;
        if (value.StartsWith("next week on ", StringComparison.Ordinal))
            distance = ((int)day + 6) % 7 + 7 - ((int)today.DayOfWeek + 6) % 7;
        return today.AddDays(distance);
    }

    internal static DueDateSuggestion? DateSuggestion(string excerpt, DateOnly today, string? isoDate, string? phrase)
    {
        if (string.IsNullOrWhiteSpace(phrase) || phrase.Length > 160 ||
            !excerpt.Contains(phrase, StringComparison.Ordinal) ||
            !DateOnly.TryParseExact(isoDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return null;

        DateOnly? explicitDate = FindDate(phrase, today) ?? ResolveDate(phrase.Trim(), today);
        if (explicitDate is not null)
            return explicitDate == date ? new(date, phrase) : null;

        // An unresolved suggestion must still quote words that refer to a date or time period.
        bool mentionsDate = Regex.IsMatch(phrase,
            $@"(?:\d{{1,4}}[./-]\d{{1,2}}|\b(?:\d{{1,2}}\s+{Month}|{Month}\s+\d{{1,2}}|{Weekday}|today|tomorrow|days?|weeks?|weekend|months?|quarter|morgen|heute|Montag|Dienstag|Mittwoch|Donnerstag|Freitag|Samstag|Sonntag|Tage[n]?|Woche[n]?|Monat[e]?|Quartal)\b)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return mentionsDate ? new(date, phrase) : null;
    }

    private static string? FindImpact(string excerpt, params (string Pattern, string Label)[] choices)
    {
        var positive = choices.Where(choice => Regex.Matches(excerpt, choice.Pattern, RegexOptions.IgnoreCase)
            .Any(match => !Regex.IsMatch(excerpt[Math.Max(0, match.Index - 25)..match.Index],
                @"\b(?:not|no|isn't|isn’t|never)\s+(?:a\s+|that\s+|very\s+)?$", RegexOptions.IgnoreCase)))
            .Select(choice => choice.Label).ToArray();
        return positive is [var label] ? label : null;
    }

    internal static (string Text, bool Complete) IncludeExcerptInDetails(string details, string excerpt)
    {
        if (string.IsNullOrWhiteSpace(excerpt) ||
            details.ReplaceLineEndings("\n").Contains(excerpt.ReplaceLineEndings("\n"), StringComparison.Ordinal))
            return (details, true);

        string prefix = string.IsNullOrWhiteSpace(details) ? "" : details + Environment.NewLine + Environment.NewLine;
        int available = TaskValues.DetailsLimit - prefix.Length;
        if (available <= 0)
            return (details, false);

        string addition = TrimTo(excerpt, available);
        return (prefix + addition, addition.Length == excerpt.Length);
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
