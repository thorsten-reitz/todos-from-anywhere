<h1><img src="docs/images/app-icon.png" alt="" width="32" height="32" align="middle"> TODOs from anywhere</h1>

A Windows 11 tray app that turns a text selection into a task in a private Slack List. Review the task before saving, then use Slack to edit, complete, and reopen it on any device.

![Task review window with a sample Jira task, due date, impact, source link, and Save task button](docs/images/task-review.png)

## Download and install v1.0.4

The release runs on Windows 11 x64 and includes the .NET runtime.

- Run the [Windows installer][installer] to install for your Windows user and add a Start Menu shortcut. Administrator rights are unnecessary. The installer is unsigned.
- For a portable copy, extract the [Windows ZIP][portable] and open **TODOsFromAnywhere.exe**.

When upgrading, exit the running app from the system tray first. The new version uses your existing settings and pending tasks. [Release notes][release]

## Connect Slack

You need a Slack workspace on a paid plan with access to Slack Lists. The **Client ID identifies the Slack app registration**. One internal app registration is enough for the workspace. Members use that same Client ID and each authorize access from their own Slack account. If someone already set up the integration or its pilot in your workspace, ask them for the existing Client ID and skip to [Connect your Windows app](#connect-your-windows-app). [Slack Lists availability][slack-lists]

### Register the Slack app once

A member with permission to create internal apps can do this. If your workspace requires app approval, a Workspace Owner or app manager can approve the app. [Slack’s app approval guide][slack-approval]

1. In [Slack’s Your Apps dashboard][slack-apps], choose **Create an App** or **Create New App**, then **From a manifest**. If the manifest option is hard to find, [open the creation flow with the manifest prefilled][slack-prefilled].
2. Select the paid workspace where you want to use Slack Lists. In the manifest editor, select **YAML** and paste the contents of [slack-app-manifest.yml](tools/SlackListsPilot/slack-app-manifest.yml) if they are not already filled in.
3. Review the configuration and choose **Create**. The manifest enables PKCE and token rotation, registers `http://localhost:49181/slack/oauth/callback`, and requests the `lists:read` and `lists:write` user scopes. Slack shows the app as **TODOs from anywhere Pilot** when you use the manifest as supplied. [Slack’s manifest guide][slack-manifests]
4. Open the new app’s **Basic Information → App Credentials** and copy **Client ID**. Share this ID with the people who will use the app. The Windows setup uses the Client ID and browser consent. Keep the Client Secret and any tokens private.

### Connect your Windows app

1. Open the tray menu and go to **Settings → Slack**. Paste the **Slack Client ID** from your workspace’s app registration and select **Connect to Slack**.
2. On the same computer, complete the Slack consent screen in your browser. Select the intended workspace and sign in with your own Slack account. If Slack asks for approval, have a Workspace Owner or app manager approve the app, then retry **Connect to Slack**. Confirm the workspace and account shown in Settings after you return.
3. On your first device, select **Create private list**. On additional devices, authorize with the same Slack account, copy the link to that list in Slack, and paste it into **Use existing list**. This puts tasks from both devices in the same list.
4. In Slack, check **Share → Only invited people can access** and review the invitees. To separate open and completed tasks, save an **Open** view filtered to unchecked items and a **Completed** view filtered to checked items. Set **Open** as the default in Slack.

## Choose a drafting model

Settings opens with **Ollama on this device** as the suggested provider. Start Ollama, open **AI model**, choose an installed local text model, and select **Test model**. The test uses a sample excerpt and produces a preview. Save the settings after the test. You can enable **Draft automatically on capture** for that local model. Change the port if your Ollama service uses a different loopback port. Configure [Ollama’s local-only mode](https://docs.ollama.com/faq#how-do-i-disable-ollamas-cloud-features) if you want to disable cloud features at the Ollama service as well.

For hosted drafting, select **OpenAI** or **Anthropic Claude**, enter a provider API key, load the models, and test a model that supports structured text output. The review names the provider and requires an explicit **Draft with…** action each time it sends an excerpt. Choose **No AI** to use the built-in draft. Replacing or disconnecting the provider removes its previously saved key from the app settings.

## Capture and sync

1. Select text in Slack, Outlook, a browser, or another Windows app. Press **Ctrl+Alt+F10**. You can change the shortcut under **Settings → Keyboard shortcuts** or choose **Capture in 3 seconds** from the tray to switch back to the source manually. If selection capture fails, paste the excerpt into the review.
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

[release]: https://github.com/thorsten-reitz/todos-from-anywhere/releases/tag/v1.0.4
[installer]: https://github.com/thorsten-reitz/todos-from-anywhere/releases/download/v1.0.4/TODOs-from-anywhere-v1.0.4-win-x64-setup.exe
[portable]: https://github.com/thorsten-reitz/todos-from-anywhere/releases/download/v1.0.4/TODOs-from-anywhere-v1.0.4-win-x64.zip
[slack-apps]: https://api.slack.com/apps
[slack-prefilled]: https://api.slack.com/apps?new_app=1&manifest_yaml=display_information%3A%0A%20%20name%3A%20TODOs%20from%20anywhere%20Pilot%0Aoauth_config%3A%0A%20%20redirect_urls%3A%0A%20%20%20%20-%20http%3A%2F%2Flocalhost%3A49181%2Fslack%2Foauth%2Fcallback%0A%20%20scopes%3A%0A%20%20%20%20user%3A%0A%20%20%20%20%20%20-%20lists%3Aread%0A%20%20%20%20%20%20-%20lists%3Awrite%0A%20%20pkce_enabled%3A%20true%0Asettings%3A%0A%20%20org_deploy_enabled%3A%20false%0A%20%20socket_mode_enabled%3A%20false%0A%20%20token_rotation_enabled%3A%20true%0A
[slack-lists]: https://slack.com/help/articles/27452748828179-Use-lists-in-Slack
[slack-approval]: https://slack.com/help/articles/222386767-Manage-app-approval-for-your-workspace
[slack-manifests]: https://docs.slack.dev/app-manifests/configuring-apps-with-app-manifests/
