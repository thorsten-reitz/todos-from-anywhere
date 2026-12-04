# todos-from-anywhere
A Windows Tray Tool that enables creation of TODOs from any app, and stores them in Slack Lists.

## Run the capture pilot

Install the .NET 10 SDK on Windows 11 and run these commands from the repository root.

    dotnet build .\src\CapturePrototype\CapturePrototype.csproj -c Release
    dotnet run --project .\src\CapturePrototype\CapturePrototype.csproj -c Release

Find the app in the Windows tray. Select text in your source app and press **Ctrl+Alt+F10**. The review window shows the selected text, capture method, source app, and any URL the app recovered. Press **Esc** or choose **Done** to close the review. If the shortcut is in use, choose **Capture in 3 seconds** from the tray and switch back to the source app.

The current milestone is a local capture pilot. It uses Windows UI Automation first and a clipboard fallback when needed. The review stays in memory.

## Publish a local Windows x64 executable

    dotnet publish .\src\CapturePrototype\CapturePrototype.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o .\artifacts\capture-win-x64

Run **TODOsFromAnywhere.Capture.exe** from that output directory.

## Pilot checks

| Scenario | Expected result |
| --- | --- |
| Select text in Outlook or Slack desktop | The selection, app name, and visible window context appear. Paste an exact source link when you have one. |
| Capture an open Jira issue in Chrome or Firefox | Compare the reported URL with the open issue. |
| Capture an existing ChatGPT conversation in Firefox | Compare the reported URL with the conversation address. The review shows how the link was obtained. |
| Copy formatted text or an image before a fallback capture | When the app reports restoration, paste into a compatible editor and verify the previous contents. |
| Use the app on a display with larger text or DPI scaling | The review text remains readable and the Done button is reachable. |
