using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Automation;
using System.Windows.Automation.Text;
using TodosFromAnywhere.Core;

namespace TodosFromAnywhere;

internal sealed record SourceWindow(IntPtr Handle, uint ProcessId, string AppName, string Title, bool IsBrowser)
{
    internal static SourceWindow FromForeground()
    {
        IntPtr window = Native.GetForegroundWindow();
        uint pid = Native.ProcessIdForWindow(window);
        StringBuilder title = new(512);
        Native.GetWindowText(window, title, title.Capacity);

        string process = "";
        if (pid != 0)
        {
            try
            {
                using Process app = Process.GetProcessById((int)pid);
                process = app.ProcessName;
            }
            catch (ArgumentException) { } // The app may have just closed.
            catch (InvalidOperationException) { }
        }

        string friendly = process.ToLowerInvariant() switch
        {
            "chrome" => "Google Chrome",
            "msedge" => "Microsoft Edge",
            "firefox" => "Firefox",
            "slack" => "Slack",
            "outlook" => "Outlook (classic)",
            "olk" => "Outlook (new)",
            "winword" => "Microsoft Word",
            "excel" => "Microsoft Excel",
            "powerpnt" => "Microsoft PowerPoint",
            "notepad" => "Notepad",
            "notepad++" => "Notepad++",
            "" => "Unknown app",
            _ => process
        };
        bool isBrowser = process.ToLowerInvariant() is "chrome" or "msedge" or "firefox";
        return new(window, pid, friendly, title.ToString(), isBrowser);
    }
}

internal sealed record CapturedSourceLink(string Address, string Origin)
{
    internal static CapturedSourceLink? FromBrowser(string? address, string origin)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out Uri? url) ||
            (url.Scheme != Uri.UriSchemeHttps && url.Scheme != Uri.UriSchemeHttp) ||
            !string.IsNullOrEmpty(url.UserInfo) || string.IsNullOrEmpty(url.Host))
            return null;

        return new(url.AbsoluteUri, origin);
    }
}

internal sealed record CaptureResult(SourceWindow Source, string? Text, CapturedSourceLink? Url, string Status)
{
    internal static CaptureResult Manual(SourceWindow source, CapturedSourceLink? url, string reason) =>
        new(source, null, url, reason + " Paste the selection here with Ctrl+V.");
}

internal static class Capture
{
    internal const int TextLimit = 24_000;
    private static Task<Selection>? _automationProbe;
    private static Task<string?>? _firefoxAddressProbe;
    private static Task<AutomationElement?>? _slackPointerProbe;

    // Invoked serially by the tray controller on the WPF dispatcher.
    internal static async Task<CaptureResult> ReadAsync(SourceWindow source, IntPtr clipboardWindow)
    {
        CapturedSourceLink? editorPath = EditorLocation.FromTitle(source);
        Selection selection = new(null, editorPath);
        if (_automationProbe is null || _automationProbe.IsCompleted)
        {
            _automationProbe = Task.Run(() => ReadAutomation(source, editorPath));
            try
            {
                selection = await _automationProbe.WaitAsync(TimeSpan.FromMilliseconds(650));
            }
            catch (TimeoutException)
            {
                // An accessibility provider can block. Do not start more probes while it is blocked.
            }
        }

        string? text = selection.Text;
        CapturedSourceLink? url = selection.Url;
        string status = "Captured via Windows UI Automation.";
        if (text is null)
        {
            CopyResult copy = await Task.Run(() => ClipboardCapture.TryCopy(source, clipboardWindow));
            text = copy.Text;
            if (url is null || SlackLocation.IsMessageLink(copy.Url))
                url = copy.Url;
            status = copy.Status;
            if (text is not null)
                status = "Captured via clipboard. " + status;
        }

        AutomationElement? message = selection.SlackMessage;
        if (message is null && text is not null &&
            !SlackLocation.IsMessageLink(url) &&
            (source.AppName == "Slack" || SourceReference.SlackLink(url?.Address ?? "") is not null) &&
            _automationProbe is not { IsCompleted: false } && _slackPointerProbe is not { IsCompleted: false })
        {
            string copiedText = text;
            _slackPointerProbe = Task.Run(() => SlackLocation.MessageAtPointer(source, copiedText));
            try { message = await _slackPointerProbe.WaitAsync(TimeSpan.FromMilliseconds(300)); }
            catch (TimeoutException) { }
        }

        if (message is not null && !SlackLocation.IsMessageLink(url) &&
            Native.GetForegroundWindow() == source.Handle)
        {
            CopyResult copied = await Task.Run(() => ClipboardCapture.TryCopySlackLink(source, clipboardWindow, message));
            if (SlackLocation.FromAddress(copied.Text, "Slack message link · Copy link") is { } permalink &&
                SlackLocation.IsMessageLink(permalink))
                url = permalink;
            if (copied.ClipboardRestoreFailed)
                status += " " + copied.Status;
        }

        if (url is null && source.AppName == "Firefox")
        {
            (url, string? addressStatus) = await ResolveFirefoxUrlAsync(source, clipboardWindow);
            if (addressStatus is not null)
                status += " " + addressStatus;
        }

        return text is null ? CaptureResult.Manual(source, url, status)
            : new(source, Limit(text), url, WithLimit(status, text));
    }

    private static async Task<(CapturedSourceLink? Url, string? Status)> ResolveFirefoxUrlAsync(
        SourceWindow source, IntPtr clipboardWindow)
    {
        if (Native.GetForegroundWindow() != source.Handle || _firefoxAddressProbe is { IsCompleted: false })
            return (null, null);

        _firefoxAddressProbe = Task.Run(() => FirefoxLocation.ReadVisibleAddress(source));
        string? displayed;
        try
        {
            displayed = await _firefoxAddressProbe.WaitAsync(TimeSpan.FromMilliseconds(450));
        }
        catch (TimeoutException)
        {
            return (null, null);
        }

        if (string.IsNullOrWhiteSpace(displayed))
            return (null, null);

        CapturedSourceLink? visible = CapturedSourceLink.FromBrowser(displayed, "Firefox address bar · Windows UI Automation");
        if (visible is not null)
            return (visible, null);

        // A visible location can have its scheme hidden. Copy it only after the text is captured.
        CopyResult copy = await Task.Run(() => ClipboardCapture.TryCopyFirefoxAddress(source, clipboardWindow));
        CapturedSourceLink? verified = FirefoxLocation.VerifyCopiedAddress(displayed, copy.Text);
        return (verified, copy.ClipboardRestoreFailed ? copy.Status : null);
    }

    private static Selection ReadAutomation(SourceWindow source, CapturedSourceLink? editorPath)
    {
        string? text = null;
        CapturedSourceLink? url = editorPath;
        AutomationElement? slackMessage = null;
        try
        {
            if (Native.GetForegroundWindow() != source.Handle)
                return new(null, editorPath);

            AutomationElement? focus = AutomationElement.FocusedElement;
            if (focus is null || Native.GetForegroundWindow() != source.Handle)
                return new(null, editorPath);

            bool belongsToSource = false;
            var path = new List<AutomationElement>();
            for (AutomationElement? node = focus; node is not null && path.Count < 28;)
            {
                path.Add(node);
                IntPtr handle = new(node.Current.NativeWindowHandle);
                if (node.Current.ProcessId == source.ProcessId || handle == source.Handle ||
                    (handle != IntPtr.Zero && Native.IsChild(source.Handle, handle)))
                    belongsToSource = true;

                if (handle == source.Handle)
                    break;

                node = TreeWalker.RawViewWalker.GetParent(node);
            }
            if (!belongsToSource || Native.GetForegroundWindow() != source.Handle)
                return new(null, editorPath);

            bool slack = source.AppName == "Slack";
            if (source.IsBrowser || slack)
            {
                foreach (AutomationElement node in path)
                {
                    if (node.Current.ControlType != ControlType.Document ||
                        node.GetCurrentPropertyValue(ValuePattern.ValueProperty, ignoreDefaultValue: true) is not string document)
                        continue;
                    url = slack ? SlackLocation.FromAddress(document, "Slack conversation URL · Windows UI Automation")
                        : CapturedSourceLink.FromBrowser(document, "Browser document URL · Windows UI Automation");
                    if (url is not null)
                        break;
                }
            }
            slack |= source.IsBrowser && SourceReference.SlackLink(url?.Address ?? "") is not null;

            foreach (AutomationElement node in path)
            {
                if (!node.TryGetCurrentPattern(TextPattern.Pattern, out object pattern))
                    continue;
                text = SelectedText((TextPattern)pattern, slack, out slackMessage);
                if (text is not null)
                    break;
            }
            if (slackMessage is not null && !SlackLocation.IsMessageLink(url))
                url = SlackLocation.TimestampLink(slackMessage) ?? url;
            url ??= EditorLocation.FromActiveTab(source);
        }
        catch (ElementNotAvailableException) { } // Preserve anything read before the source disappeared.
        catch (InvalidOperationException) { }
        catch (COMException) { }
        return Native.GetForegroundWindow() == source.Handle ? new(text, url, slackMessage) : new(null, editorPath);
    }

    private static string? SelectedText(TextPattern pattern, bool slack, out AutomationElement? message)
    {
        message = null;
        if (pattern.SupportedTextSelection == SupportedTextSelection.None)
            return null;

        StringBuilder selected = new();
        var ranges = pattern.GetSelection();
        foreach (TextPatternRange range in ranges)
        {
            int remaining = TextLimit + 1 - selected.Length;
            if (remaining <= 0)
                break;

            string text = range.GetText(remaining);
            if (string.IsNullOrWhiteSpace(text))
                continue;

            if (selected.Length > 0)
                selected.AppendLine();
            selected.Append(text);
        }
        if (slack && selected.Length > 0 && ranges.Length == 1)
        {
            try { message = SlackLocation.MessageForSelection(pattern, ranges[0]); }
            catch (Exception ex) when (ex is ElementNotAvailableException or ArgumentException or InvalidOperationException or COMException) { }
        }
        return selected.Length == 0 ? null : selected.ToString();
    }

    private static string Limit(string text) => text.Length <= TextLimit
        ? text
        : text[..(char.IsHighSurrogate(text[TextLimit - 1]) ? TextLimit - 1 : TextLimit)];

    private static string WithLimit(string status, string text) => text.Length > TextLimit
        ? status + " Only the first 24,000 characters are shown."
        : status;

    private sealed record Selection(string? Text, CapturedSourceLink? Url, AutomationElement? SlackMessage = null);
}
