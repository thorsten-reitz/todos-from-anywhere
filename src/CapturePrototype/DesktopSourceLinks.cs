using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Text.RegularExpressions;
using System.Windows.Automation;
using System.Windows.Automation.Text;
using TodosFromAnywhere.Core;

namespace TodosFromAnywhere;

internal static class EditorLocation
{
    internal static CapturedSourceLink? FromTitle(SourceWindow source)
    {
        if (source.AppName is not ("Notepad" or "Notepad++"))
            return null;
        string? path = SourceReference.EditorTitlePath(source.Title, source.AppName);
        return path is null ? null : new(path, "File path · window title");
    }

    internal static CapturedSourceLink? FromActiveTab(SourceWindow source)
    {
        if (source.AppName is not ("Notepad" or "Notepad++"))
            return null;

        var window = AutomationElement.FromHandle(source.Handle);
        string[] paths = window.FindAll(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem))
            .Cast<AutomationElement>()
            .Where(tab => !tab.Current.IsOffscreen && tab.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var pattern) &&
                ((SelectionItemPattern)pattern).Current.IsSelected)
            .Select(tab => SourceReference.FilePath(tab.Current.HelpText) ?? SourceReference.FilePath(tab.Current.Name))
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(2)
            .ToArray();

        return paths is [var path] ? new(path, "File path · active editor tab") : null;
    }
}

internal static class SlackLocation
{
    internal static CapturedSourceLink? FromAddress(string? address, string origin)
    {
        var url = SourceReference.SlackLink(address ?? "");
        return url is null ? null : new(url.AbsoluteUri, origin);
    }

    internal static bool IsMessageLink(CapturedSourceLink? link) =>
        link is not null && SourceReference.SlackLink(link.Address) is { } url && SourceReference.IsSlackMessage(url);

    internal static AutomationElement? MessageForSelection(TextPattern pattern, TextPatternRange selection)
    {
        // Chromium may enclose a text selection in the document rather than the message.
        // In that case use the rendered endpoints, then verify the whole selection is in the item.
        var message = MessageAncestor(selection.GetEnclosingElement());
        if (message is not null)
            return message;

        var rectangles = selection.GetBoundingRectangles();
        if (rectangles.Length == 0)
            return null;
        var from = rectangles[0];
        var to = rectangles[^1];
        if (from.IsEmpty || to.IsEmpty || from.Width <= 0 || to.Width <= 0)
            return null;
        var start = MessageAncestor(AutomationElement.FromPoint(new(from.Left + from.Width / 2, from.Top + from.Height / 2)));
        var end = MessageAncestor(AutomationElement.FromPoint(new(to.Left + to.Width / 2, to.Top + to.Height / 2)));
        if (start is null || end is null || !start.Equals(end))
            return null;

        var itemRange = pattern.RangeFromChild(start);
        return itemRange is not null &&
            itemRange.CompareEndpoints(TextPatternRangeEndpoint.Start, selection, TextPatternRangeEndpoint.Start) <= 0 &&
            itemRange.CompareEndpoints(TextPatternRangeEndpoint.End, selection, TextPatternRangeEndpoint.End) >= 0
            ? start : null;
    }

    internal static AutomationElement? MessageAtPointer(SourceWindow source, string selection)
    {
        if (Native.GetForegroundWindow() != source.Handle || !Native.TryGetPointer(out var position))
            return null;
        try
        {
            var hit = AutomationElement.FromPoint(position);
            var message = MessageAncestor(hit);
            if (message is null || message.Current.ProcessId != source.ProcessId)
                return null;

            string excerpt = NormalizeText(selection);
            string accessible = string.Join(" ", message.FindAll(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text))
                .Cast<AutomationElement>().Select(node => node.Current.Name).Take(100));
            // Use the pointer only if the message contains the captured selection.
            string candidate = NormalizeText(accessible);
            return excerpt.Length >= 12 && candidate.Contains(excerpt, StringComparison.Ordinal) ? message : null;
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or
            System.Runtime.InteropServices.COMException) { return null; }
    }

    private static string NormalizeText(string text) => Regex.Replace(text, @"\s+", " ").Trim();

    private static AutomationElement? MessageAncestor(AutomationElement? node)
    {
        for (int depth = 0; node is not null && depth < 16; depth++, node = TreeWalker.RawViewWalker.GetParent(node))
        {
            if (node.Current.ControlType == ControlType.Document)
                return null;
            if (node.Current.ControlType == ControlType.ListItem || node.Current.ControlType == ControlType.DataItem)
                return node;
        }
        return null;
    }

    internal static CapturedSourceLink? TimestampLink(AutomationElement message)
    {
        var links = message.FindAll(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Hyperlink))
            .Cast<AutomationElement>()
            .Where(IsTimestamp)
            .SelectMany(link => new[]
            {
                link.GetCurrentPropertyValue(ValuePattern.ValueProperty, ignoreDefaultValue: true) as string,
                link.Current.HelpText
            })
            .Select(address => FromAddress(address, "Slack message link · Windows UI Automation"))
            .Where(IsMessageLink)
            .OfType<CapturedSourceLink>()
            .DistinctBy(link => link.Address)
            .Take(2)
            .ToArray();
        return links is [var match] ? match : null;
    }

    private static bool IsTimestamp(AutomationElement link)
    {
        string name = link.Current.Name;
        return link.Current.AutomationId.Contains("timestamp", StringComparison.OrdinalIgnoreCase) ||
            Regex.IsMatch(name, @"\A\s*\d{1,2}:\d{2}(?:\s*(?:AM|PM))?\s*\z",
                RegexOptions.IgnoreCase);
    }

    internal static bool CopyMessageLink(SourceWindow source, AutomationElement message, Func<bool> canCopy)
    {
        AutomationElement? openedMenu = null;
        bool copyRequested = false;
        try
        {
            if (!canCopy() || FocusedMenu(source) is not null)
                return false;
            var more = message.FindFirst(TreeScope.Descendants, new AndCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                Named("More actions", "More message actions", "Weitere Aktionen")));
            if (more is null || !canCopy() || !Invoke(more))
                return false;

            var wait = Stopwatch.StartNew();
            while (wait.ElapsedMilliseconds < 500 && canCopy())
            {
                openedMenu = FocusedMenu(source);
                var copy = openedMenu?.FindFirst(TreeScope.Descendants, new AndCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem),
                    Named("Copy link", "Copy message link", "Link kopieren", "Nachrichtenlink kopieren")));
                if (copy is not null && canCopy() && Invoke(copy))
                {
                    copyRequested = true;
                    return true;
                }
                Thread.Sleep(20);
            }
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or
            System.Runtime.InteropServices.COMException) { }
        finally
        {
            // Only dismiss the menu we opened, in the same foreground window.
            try
            {
                if (!copyRequested && canCopy() && openedMenu is not null && openedMenu.Equals(FocusedMenu(source)))
                    Native.DismissPopup();
            }
            catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or
                System.Runtime.InteropServices.COMException) { }
        }
        return false;
    }

    private static AutomationElement? FocusedMenu(SourceWindow source)
    {
        var node = AutomationElement.FocusedElement;
        for (int depth = 0; node is not null && depth < 10; depth++, node = TreeWalker.RawViewWalker.GetParent(node))
            if (node.Current.ControlType == ControlType.Menu && node.Current.ProcessId == source.ProcessId)
                return node;
        return null;
    }

    private static Condition Named(params string[] names) => new OrCondition(names.Select(name =>
        new PropertyCondition(AutomationElement.NameProperty, name, PropertyConditionFlags.IgnoreCase)).ToArray());

    private static bool Invoke(AutomationElement element)
    {
        if (!element.Current.IsEnabled || !element.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern))
            return false;
        ((InvokePattern)pattern).Invoke();
        return true;
    }
}
