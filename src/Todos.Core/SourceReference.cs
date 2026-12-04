using System.Text.RegularExpressions;

namespace TodosFromAnywhere.Core;

internal static class SourceReference
{
    internal static Uri? SlackLink(string text)
    {
        var url = TaskValues.WebLink(text.Trim());
        if (url is null || url.Scheme != "https" || !url.IsDefaultPort ||
            !(url.Host == "slack.com" || url.Host.EndsWith(".slack.com", StringComparison.OrdinalIgnoreCase)))
            return null;

        return Regex.IsMatch(url.AbsolutePath, @"\A/(?:archives/[CDG][A-Z0-9]+(?:/p[0-9]+)?|client/T[A-Z0-9]+/[CDG][A-Z0-9]+|files/[UW][A-Z0-9]+/F[A-Z0-9]+(?:/[^/]+)?)/?\z")
            ? url : null;
    }

    internal static bool IsSlackMessage(Uri url) =>
        Regex.IsMatch(url.AbsolutePath, @"\A/archives/[CDG][A-Z0-9]+/p[0-9]+/?\z");

    internal static string? FilePath(string? text)
    {
        string path = text?.Trim() ?? "";
        if (path.Length > 1 && path[0] == '"' && path[^1] == '"')
            path = path[1..^1];

        if (path.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(path, UriKind.Absolute, out var link) || !link.IsFile ||
                link.Query.Length != 0 || link.Fragment.Length != 0 || link.UserInfo.Length != 0)
                return null;
            path = link.LocalPath;
        }

        path = path.Replace('/', '\\');
        var root = Regex.Match(path, @"\A(?:[A-Za-z]:\\|\\\\[A-Za-z0-9][A-Za-z0-9_.-]*\\[^\\]+\\)");
        if (!root.Success || root.Length == path.Length || path.Length > TaskValues.SourceUrlLimit ||
            path.AsSpan(2).IndexOfAny(":<>|\"?*\r\n\t") >= 0 || path.Any(char.IsControl))
            return null;
        var parts = path[root.Length..].Split('\\');
        if (parts.Any(part => part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ')))
            return null;
        return path;
    }

    internal static string? EditorTitlePath(string title, string appName)
    {
        string suffix = " - " + appName;
        return title.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
            ? FilePath(title[..^suffix.Length].TrimStart('*', ' '))
            : null;
    }
}
