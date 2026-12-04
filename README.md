# TODOs from anywhere

A Windows 11 tray app that turns a text selection into a task in a private Slack List. Review the task before saving, then use Slack to edit, complete, and reopen it on any device.

## Set up the Windows app

1. Exit the earlier capture prototype from the system tray if it is still running. Extract the release ZIP into a folder and open **TODOsFromAnywhere.exe**.
2. In **Settings → Slack**, enter the Client ID from your Slack app’s **Basic Information** page and choose **Connect to Slack**. You can reuse the app from the integration pilot. For a new Slack app, create it using [slack-app-manifest.yml](tools/SlackListsPilot/slack-app-manifest.yml) in a paid workspace. The manifest enables desktop PKCE and includes the loopback callback and two user scopes used by the app.
3. Confirm the workspace and account after browser authorization. Choose **Create private list** on your first device. On another device, sign in with the same account and paste the production list’s Slack link into **Use existing list**.
4. In Slack, confirm **Share → Only invited people can access** and check the invitees. To separate open and completed tasks, save an **Open** view filtered to unchecked items and a **Completed** view filtered to checked items. Set Open as the default in Slack.
5. In **Settings → Keyboard shortcuts**, check that **Ctrl+Alt+F10** registered or choose a different combination. The tray menu also offers **Capture in 3 seconds** if you need to switch back to the source manually.

## Choose a drafting model

Settings opens with **Ollama on this device** as the suggested provider. Start Ollama, open **AI model**, choose an installed local text model, and select **Test model**. The test uses a sample excerpt and produces a preview. Save the settings after the test. You can enable **Draft automatically on capture** for that local model. Change the port if your Ollama service uses a different loopback port. Configure [Ollama’s local-only mode](https://docs.ollama.com/faq#how-do-i-disable-ollamas-cloud-features) if you want to disable cloud features at the Ollama service as well.

For hosted drafting, select **OpenAI** or **Anthropic Claude**, enter a provider API key, load the models, and test a model that supports structured text output. The review names the provider and requires an explicit **Draft with…** action each time it sends an excerpt. Choose **No AI** to use the built-in draft. Replacing or disconnecting the provider removes its previously saved key from the app settings.

## Capture and sync

1. Select text in Slack, Outlook, a browser, or another Windows app. Press the global shortcut. If selection capture fails, paste the excerpt into the review.
2. Edit the task and its details, due date, impact, and source. Explicit deadlines such as `until 10.12.2026` fill the due date locally. For a short channel task, the title gives the action and the details give the destination. Use **Settings** in the footer to configure a model. If the model returns an incomplete draft, the original text is added to Details alongside any text already there. If the model suggests a date the local parser cannot resolve, the review quotes the source phrase and offers **Use suggested date**. New drafts start at **Me** and **Important** when the source gives no impact. Existing Slack lists that use **Company-wide** accept **Company** from the app.
3. Check the source. The app tries to capture the Slack message permalink, browser page URL, or full Notepad or Notepad++ file path where the source exposes it. You can add a link or file path in **Edit source**. **Show file** selects the file in Explorer. Slack receives web links in **Source** and local file paths in **Source context**. **Show excerpt** displays the text used to draft the task.
4. Press **Ctrl+Enter** or click **Save task**. **Esc** cancels. If Slack is unreachable, the task stays in the protected local queue across restarts and sync resumes while the tray app is running.
5. Open **Pending tasks** from the tray to inspect, edit, or remove waiting items. If Slack may already have accepted an item, the app searches for its capture ID before offering **Check and retry**. Keep pending items tied to their original account and list by reconnecting that Slack account if required.
6. Choose **Open my task list** in the tray. Use Slack on any device to edit tasks, follow source links, mark them complete, or reopen them.

## Build and verify locally

Install the .NET 10 SDK on Windows 11. From the repository root run:

```powershell
dotnet build .\src\CapturePrototype\CapturePrototype.csproj -c Release
dotnet run --project .\tools\AppChecks -c Release
dotnet run --project .\src\CapturePrototype\CapturePrototype.csproj -c Release
```

To publish a self-contained Windows x64 executable:

```powershell
dotnet publish .\src\CapturePrototype\CapturePrototype.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o .\artifacts\todos-win-x64
```

| Windows smoke test | Expected result |
| --- | --- |
| Capture Jira and another page in Chrome and Firefox | Source points to the actual page. The title and all task fields are editable. |
| Capture a Slack message and a thread reply | The app uses the message link when Slack exposes it and shows the available conversation context otherwise. Compare any captured permalink with Slack’s **Copy link**. |
| Capture a saved file in Notepad or Notepad++ | The full path appears when the editor exposes it. Check **Show file**, then confirm the path appears in **Source context** in Slack. |
| Capture a task ending in `(11.12.2026)` and resize the review window | The due date is 11 December 2026 and the Source section extends down to the footer. |
| Force a clipboard fallback with plain text, an image, or formatted text already copied | The app preserves supported clipboard formats and leaves a newer copy alone. A failed copy opens a paste prompt. |
| Use 125–200% display scaling and increase Windows text size | Labels remain readable, and scrolling leaves the save and cancel controls reachable. |
| Save while disconnected, exit, and reconnect after relaunch | The pending task appears once in the original Slack list. |
| Test Ollama, then turn it off | Local drafting works when available. The built-in draft remains editable when Ollama is unavailable. |
| Switch to a hosted model | The test uses the sample. Capturing real text requires a new decision to send the excerpt each time. |

The separate Slack pilot remains available for testing app authorization and Slack field mapping with a synthetic item.

```powershell
dotnet run --project .\tools\SlackListsPilot -- '<Slack Client ID>'
```
