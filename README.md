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

## Verify Slack Lists on a Windows machine

The separate pilot checks desktop Slack authorization and task field mapping using synthetic data. It creates a fresh private test list after you confirm the signed-in workspace.

1. In a paid Slack test workspace, create a [Slack app from a manifest](https://api.slack.com/apps) using [slack-app-manifest.yml](tools/SlackListsPilot/slack-app-manifest.yml). The manifest enables desktop PKCE, sets the loopback callback, and requests the two Lists user scopes. If the workspace requires app approval, complete it before running the check.
2. Copy the app's **Client ID** from Basic Information and run this from the repository root.

       dotnet run --project .\tools\SlackListsPilot -- <Slack Client ID>

   Replace the placeholder with the Client ID. Use the Client ID alone. The pilot uses a browser authorization flow and keeps the resulting token in memory for the run.
3. Sign in and confirm that the account and workspace shown in the terminal are correct. Enter **y** to create the list and sample task. The terminal reports the list ID as soon as Slack creates it, reads the task back, and prints the list link if Slack provides one.
4. Open the **TODOs from anywhere pilot** list in Slack. Confirm that its visibility is private and the sample has a due date, impact scope and level, a clickable source, and an unchecked completion box. If a write fails or times out after the list is created, check the list by name or ID before rerunning.

See [Slack desktop PKCE](https://docs.slack.dev/authentication/using-pkce/) and the [Slack Lists API](https://docs.slack.dev/reference/methods/slackLists.create/).
