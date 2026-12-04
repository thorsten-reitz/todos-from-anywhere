using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Automation;

namespace TodosFromAnywhere;

internal sealed record CopyResult(string? Text, CapturedSourceLink? Url, string Status, bool ClipboardRestoreFailed = false);

internal static class ClipboardCapture
{
    private const uint UnicodeText = 13;
    private static readonly uint Html = Native.RegisterClipboardFormat("HTML Format");

    internal static CopyResult TryCopy(SourceWindow source, IntPtr owner) =>
        Copy(source, owner, copyFirefoxAddress: false);

    internal static CopyResult TryCopyFirefoxAddress(SourceWindow source, IntPtr owner) =>
        Copy(source, owner, copyFirefoxAddress: true);

    internal static CopyResult TryCopySlackLink(SourceWindow source, IntPtr owner, AutomationElement message) =>
        Copy(source, owner, copyFirefoxAddress: false, slackMessage: message);

    private static CopyResult Copy(SourceWindow source, IntPtr owner, bool copyFirefoxAddress, AutomationElement? slackMessage = null)
    {
        var released = Stopwatch.StartNew();
        while (IsForeground(source) && Native.CopyKeysHeld() && released.ElapsedMilliseconds < 750)
            Thread.Sleep(15);

        if (!IsForeground(source) || Native.CopyKeysHeld())
            return Failed("The source changed or a shortcut key was still down.");

        using Snapshot? saved = Snapshot.TryTake(owner);
        if (saved is null)
            return Failed("The clipboard was busy or contained data the app could not safely preserve.");

        if (!IsForeground(source) || saved.Sequence != Native.GetClipboardSequenceNumber())
            return Failed("The source or clipboard changed during capture.");

        bool focusedAddress = false;
        try
        {
            if (copyFirefoxAddress)
            {
                focusedAddress = Native.SelectBrowserAddress();
                if (!focusedAddress)
                    return Failed("Firefox did not accept the address-bar shortcut.");
                Thread.Sleep(65);
                if (!IsForeground(source) || Native.CopyKeysHeld() ||
                    saved.Sequence != Native.GetClipboardSequenceNumber())
                    return Failed("The source or clipboard changed before copying the Firefox address.");
            }

            if (slackMessage is not null)
            {
                if (!SlackLocation.CopyMessageLink(source, slackMessage,
                    () => IsForeground(source) && saved.Sequence == Native.GetClipboardSequenceNumber()))
                    return Failed("Slack did not expose Copy link for the selected message.");
                return ReadFreshCopy(source, owner, saved, readHtml: false);
            }

            if (!Native.SendCopy())
                return Failed("Windows could not send the copy shortcut to the source app.");

            return ReadFreshCopy(source, owner, saved, readHtml: !copyFirefoxAddress);
        }
        finally
        {
            if (focusedAddress && IsForeground(source) && !Native.CopyKeysHeld())
                Native.DismissPopup();
        }
    }

    private static CopyResult ReadFreshCopy(SourceWindow source, IntPtr owner, Snapshot saved, bool readHtml)
    {
        var wait = Stopwatch.StartNew();
        while (wait.ElapsedMilliseconds < 950)
        {
            if (!IsForeground(source))
                return Failed("The source lost focus before the clipboard result could be verified.");

            if (Native.GetClipboardSequenceNumber() == saved.Sequence || !Native.OpenClipboard(owner))
            {
                Thread.Sleep(20);
                continue;
            }

            try
            {
                if (Native.GetClipboardSequenceNumber() == saved.Sequence)
                    continue;

                IntPtr currentOwner = Native.GetClipboardOwner();
                if (currentOwner == IntPtr.Zero || Native.ProcessIdForWindow(currentOwner) != source.ProcessId)
                    return Failed("The clipboard changed outside the source app. The new clipboard was left in place.");

                string? text = ReadText();
                CapturedSourceLink? url = readHtml && (source.IsBrowser || source.AppName == "Slack")
                    ? ReadHtmlSourceUrl(source) : null;

                // The owner and sequence were checked while the clipboard was open. Restore under
                // that same lock so a copy made by another app cannot slip in between the checks and restore.
                bool restored = saved.RestoreOpenClipboard();
                string result = restored
                    ? "Previous clipboard contents restored."
                    : "Windows could not fully restore the previous clipboard.";
                return string.IsNullOrWhiteSpace(text)
                    ? new(null, url, "The source did not copy any selected text. " + result, !restored)
                    : new(text, url, result, !restored);
            }
            finally
            {
                Native.CloseClipboard();
            }
        }

        return Failed("The source did not report a fresh copy in time.");
    }

    private static CopyResult Failed(string status) => new(null, null, status);

    private static bool IsForeground(SourceWindow source) =>
        Native.GetForegroundWindow() == source.Handle && Native.ProcessIdForWindow(source.Handle) == source.ProcessId;

    private static string? ReadText()
    {
        byte[]? bytes = ReadBytes(UnicodeText, (Capture.TextLimit + 2) * sizeof(char));
        if (bytes is null)
            return null;

        string text = Encoding.Unicode.GetString(bytes, 0, bytes.Length & ~1);
        int end = text.IndexOf('\0');
        return end >= 0 ? text[..end] : text;
    }

    private static CapturedSourceLink? ReadHtmlSourceUrl(SourceWindow source)
    {
        byte[]? bytes = Html == 0 ? null : ReadBytes(Html, 4096);
        if (bytes is null)
            return null;

        using var lines = new StringReader(Encoding.UTF8.GetString(bytes));
        for (int lineNumber = 0; lineNumber < 12 && lines.ReadLine() is { } line; lineNumber++)
        {
            if (line.StartsWith("SourceURL:", StringComparison.OrdinalIgnoreCase))
            {
                string address = line["SourceURL:".Length..].Trim();
                return source.AppName == "Slack" ? SlackLocation.FromAddress(address, "Slack URL · copied HTML")
                    : CapturedSourceLink.FromBrowser(address, "Source URL · copied HTML");
            }
            if (line.StartsWith('<'))
                break;
        }

        return null;
    }

    private static byte[]? ReadBytes(uint format, int limit)
    {
        IntPtr data = Native.GetClipboardData(format);
        if (data == IntPtr.Zero)
            return null;

        int length = (int)Math.Min((ulong)limit, Native.GlobalSize(data).ToUInt64());
        IntPtr address = length == 0 ? IntPtr.Zero : Native.GlobalLock(data);
        if (address == IntPtr.Zero)
            return null;

        try
        {
            byte[] buffer = new byte[length];
            Marshal.Copy(address, buffer, 0, length);
            return buffer;
        }
        finally
        {
            Native.GlobalUnlock(data);
        }
    }

    private sealed class Snapshot : IDisposable
    {
        private const ulong MemoryLimit = 32 * 1024 * 1024;
        private readonly List<(uint Format, IntPtr Handle)> _formats = [];
        internal uint Sequence { get; private set; }

        internal static Snapshot? TryTake(IntPtr owner)
        {
            if (!Native.OpenClipboard(owner))
                return null;

            var saved = new Snapshot();
            bool success = false;
            try
            {
                ulong memory = 0;
                uint format = 0;
                while ((format = Native.EnumClipboardFormats(format)) != 0)
                {
                    if (saved._formats.Count >= 64 || !IsDuplicable(format))
                        return null;

                    IntPtr source = Native.GetClipboardData(format);
                    if (source == IntPtr.Zero)
                        return null;

                    if (!IsGdi(format))
                    {
                        ulong size = Native.GlobalSize(source).ToUInt64();
                        if (size == 0 || size > MemoryLimit - memory)
                            return null;
                        memory += size;
                    }

                    IntPtr duplicate = Native.OleDuplicateData(source, (ushort)format, 0);
                    if (duplicate == IntPtr.Zero)
                        return null;
                    saved._formats.Add((format, duplicate));
                }
                if (Marshal.GetLastPInvokeError() != 0)
                    return null;

                saved.Sequence = Native.GetClipboardSequenceNumber();
                success = true;
                return saved;
            }
            finally
            {
                Native.CloseClipboard();
                if (!success)
                    saved.Dispose();
            }
        }

        internal bool RestoreOpenClipboard()
        {
            if (!Native.EmptyClipboard())
                return false;

            bool complete = true;
            for (int i = 0; i < _formats.Count; i++)
            {
                var (format, handle) = _formats[i];
                if (Native.SetClipboardData(format, handle) == IntPtr.Zero)
                    complete = false;
                else
                    _formats[i] = (format, IntPtr.Zero); // Windows now owns this handle.
            }
            return complete;
        }

        // These standard clipboard formats use supported GDI handles or movable global memory.
        // Registered formats are accepted only after the GlobalSize check. Private, owner-display,
        // and nested metafile handles are deliberately left to the source application.
        private static bool IsDuplicable(uint format) =>
            format is 1 or 2 or 4 or 5 or 6 or 7 or 8 or 9 or 10 or 11 or 12 or 13 or 14 or 15 or 16 or 17
                or 0x81 or 0x82 or 0x8E || format >= 0xC000;

        private static bool IsGdi(uint format) => format is 2 or 9 or 14 or 0x82 or 0x8E;

        public void Dispose()
        {
            foreach (var (format, handle) in _formats)
            {
                if (handle == IntPtr.Zero)
                    continue;
                if (format is 2 or 9 or 0x82)
                    Native.DeleteObject(handle);
                else if (format is 14 or 0x8E)
                    Native.DeleteEnhMetaFile(handle);
                else
                    Native.GlobalFree(handle);
            }
            _formats.Clear();
        }
    }
}
