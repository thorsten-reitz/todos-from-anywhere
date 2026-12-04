using System;
using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace TodosFromAnywhere;

internal static class FirefoxLocation
{
    private const string AddressId = "urlbar-input";

    // Read Firefox chrome only. A content page can have arbitrary controls with similar names.
    internal static string? ReadVisibleAddress(SourceWindow source)
    {
        try
        {
            if (Native.GetForegroundWindow() != source.Handle)
                return null;

            AutomationElement root = AutomationElement.FromHandle(source.Handle);
            AutomationElement? toolbar = root.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, "nav-bar"));
            AutomationElement? address = toolbar?.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, AddressId));

            if (address is null || address.Current.ProcessId != source.ProcessId ||
                address.Current.IsOffscreen || address.Current.HasKeyboardFocus ||
                !IsBrowserChrome(address, root))
                return null;

            object value = address.GetCurrentPropertyValue(ValuePattern.ValueProperty, ignoreDefaultValue: true);
            return Native.GetForegroundWindow() == source.Handle && value is string { Length: > 0 } text
                ? text.Trim()
                : null;
        }
        catch (ElementNotAvailableException) { return null; }
        catch (InvalidOperationException) { return null; }
        catch (ArgumentException) { return null; }
        catch (COMException) { return null; }
    }

    private static bool IsBrowserChrome(AutomationElement address, AutomationElement window)
    {
        AutomationElement? node = address;
        for (int depth = 0; node is not null && depth < 14; depth++)
        {
            if (Automation.Compare(node, window))
                return true;
            if (node.Current.ControlType == ControlType.Document)
                return false;
            node = TreeWalker.RawViewWalker.GetParent(node);
        }
        return false;
    }

    internal static CapturedSourceLink? VerifyCopiedAddress(string displayed, string? copied)
    {
        CapturedSourceLink? result = CapturedSourceLink.FromBrowser(copied?.Trim(), "Firefox address bar · clipboard fallback");
        if (result is null)
            return null;

        // Firefox can hide the scheme. Restore it only from the fresh address-bar copy,
        // and reject the copy if the URL does not agree with the address observed beforehand.
        string scheme = new Uri(result.Address).Scheme;
        CapturedSourceLink? expected = CapturedSourceLink.FromBrowser(displayed, result.Origin)
            ?? CapturedSourceLink.FromBrowser(scheme + "://" + displayed, result.Origin);
        return expected?.Address == result.Address ? result : null;
    }
}
