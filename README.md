# AutoWeaver

Copyright © Vasan Rajeswaran Code Labs

AutoWeaver is a Windows browser workflow application built with WPF and .NET 9. It supports recording and editing workflows, live execution through WebView2, background execution through Patchright, scheduled jobs, API-driven inputs, and browser network profiles.

Current source version: **0.20.18**.

## Build requirements

- Windows with the .NET 9 SDK.
- Access to the NuGet packages referenced in `AutoWeaver.csproj` for the initial restore.
- Browser engines configured for the execution mode being used: WebView2 for the Studio and a supported Chromium browser for background execution.

Node.js and pnpm are needed only when rebuilding the bundled accessibility JavaScript. The generated browser assets are already included under `Assets`.

## Build and run

From this project directory:

```powershell
dotnet build AutoWeaver.csproj --configuration Release
dotnet run --project AutoWeaver.csproj --configuration Release
```

The default build output is `bin\Release\net9.0-windows\AutoWeaver.exe`. Keep its supporting files and folders together.

To place build output outside the source directory:

```powershell
dotnet build AutoWeaver.csproj --configuration Release --artifacts-path ..\AutoWeaver-build
```

## Create a self-contained Windows release

```powershell
.\Publish-Release.ps1 -Folder Release0209
```

The script builds and publishes Windows x64 output to `bin\Release0208`, includes the .NET runtime, and verifies the required runtime and VPN helper files. Distribute the entire folder, including `.playwright` and `Assets`.

If `bin\ProfileBundle` exists, the publishing script also includes those profiles in the release. Review that folder before distributing a package.

For a server update, stop the existing app and worker before replacing the deployed files, then restart them from the new release directory.

## Rebuild the accessibility asset

```powershell
pnpm install --frozen-lockfile
pnpm build:accessibility
```

This regenerates `Assets\Vendor\accessibility.js` and its accompanying license file. It is not required for a normal .NET build.

## Recorded target compatibility

Modern question-scoped matching and its confidence thresholds remain in place. Older recordings that identify a question through a truncated fieldset heading also remain supported. Version 0.20.8 fixes an inconsistent whitespace comparison at the truncation boundary; existing workflow files do not need to be re-recorded for this issue. A different question or ambiguous target still fails verification.

## Questions with changing wording

Select a step to see its **Related question**, then choose **Edit question / ignore wording**. Select the changing word or phrase and click **Ignore wording ($IGNORE$)**, use the text box's right-click command, or type the marker manually. For example:

```text
Apart from $IGNORE$, which other retailers do you use to buy groceries?
```

The marker matches one phrase of 1–120 characters, including names with spaces. Wording outside it must match, and the target answer is still checked independently. Only one marker is allowed. A rule that fits multiple questions with the same target fails as ambiguous. Steps without an edited question keep their existing matching rules. The original recording is retained, and **Reset to recorded question** removes the override. While the workflow is stopped, you can also check **Also apply this question rule to related steps** to update other recorded answers under the same question, page and frame—useful for randomized nests.

Older recordings can contain only the beginning of a question. The editor labels this and keeps **Match only this beginning of the question** checked. To require the entire question, enter the full text and uncheck it. New recordings and inspected targets capture the full question where available.

While recording in the main page, select wording in a question heading (or right-click a word directly) and choose **Ignore this wording in the question ($IGNORE$)**. This updates related steps from the current recording session and applies to subsequent actions in that question. It does not edit the website or record an extra right-click action. For embedded frames or headings whose text cannot be selected, use the step editor.

Rules are stored in the workflow and used by the shared matcher for Studio, background, scheduled and retried runs. The same checks apply to clicks, checkbox/radio actions, text entry, dropdowns and other actions that identify a single element. Recorded alternative selectors must also satisfy the question checks.

## API input verification

Both browser engines use the shared implementation in `Services\ApiFieldPopulation.cs`.

- Each step execution fetches one response and retains the original response, decoded value, normalized input, expected field value, and transformation history in memory.
- Password fields preserve the decoded value and require exact matching.
- Other fields may normalize boundary whitespace and documented browser text representations. Internal content is preserved; multiline browser fields record line-ending normalization.
- Verification reads back the actual field value and waits for a stable result after page processing.
- Recovery uses bounded attempts with different supported input methods and reuses the fetched value. It stops after navigation or an observed potentially mutating server action.
- Diagnostics record transformations and recovery decisions without exposing field contents. Existing explicit API-value tracking for Jobs remains opt-in.

A new workflow execution fetches fresh API values. Saved workflow files do not contain runtime API responses.

## Focused browser checks

The application includes a focused check for API field population:

```powershell
.\bin\Release\net9.0-windows\AutoWeaver.exe --api-input-check
```

It uses a local fixture website and isolated browser profiles to exercise WebView2 and Patchright. The result is written to `api-input-check.txt` beside the executable. It covers normalization, passwords, multiline and editable content, alternate input methods, delayed corruption, insertion, and prevention of repeated submissions.

Use `--target-compatibility-check` to check legacy and modern recorded targets in both engines. It exercises truncated heading boundaries, rejects different questions, and verifies that modern group evidence takes precedence over legacy hints. Results are written to `target-compatibility-check.txt` beside the executable.

Use `--question-matching-check` for focused question-template action checks in both engines plus editor and recording-menu checks. `--question-editor-check` runs only the editor/recording checks. These use a local fixture and isolated profiles; reports are written beside the executable.

## Source layout

| Location | Purpose |
| --- | --- |
| `AutoWeaver.csproj` | Application build configuration and dependencies |
| Root `.cs` and `.xaml` files | Application startup, windows, UI, and built-in checks |
| `Models` | Workflow and application data models |
| `Services` | Browser engines, execution, scheduling, networking, and supporting services |
| `Assets` | Runtime browser scripts, practice pages, icons, and bundled tools |
| `Themes` | WPF styling resources |
| `scripts` | Asset generation and deployment/support scripts |
| `Publish-Release.ps1` | Self-contained release publishing |

The standalone test projects and historical documentation are not included in this cleaned source folder. Built-in check code remains because it is referenced by the application.

## Data and bundled components

Application data is stored under `%LocalAppData%\AutoWeaver`. Keep that data separate from source and release output when updating the application.

Third-party license and source information for bundled components is retained under `Assets\Vendor` and `Assets\Tools`.

## Recording and repair integrity (0.20.18)

Repair actions precede the execution position of a nested choice. Repair readiness uses the same target identity and question rules as replay, in the candidate's recorded frame. Skipping an obsolete nest disables all its enabled alternatives, so a different random choice cannot revive it on a later run. Skipped steps remain available in the editor.

Mouse release, capture loss and leaving the steps list cancel pending drag gestures. Recording amendments cannot merge fields across frames or restore a step deleted during live editing. These changes do not infer or automatically rearrange an existing workflow's page order.

`--workflow-integrity-check` runs isolated local checks of recording ingestion, repair identity, nesting, drag cancellation and save/load integrity. No production workflow or website is executed.

## Available nest options

Enable **Choose from available options** in the nest editor to select automatically from its enabled, recorded click or checkbox choices on the current question. All choices must share the same question rule, page, frame and group. The engine waits for stable matching options, excludes disabled options, and retains its selection during step retries. Ambiguous or missing matches stop with a clear explanation. Existing nests keep their current behaviour unless this setting is enabled. Studio and background/scheduled execution use the same selection mechanism.

Each run and repetition receives a fresh input rhythm for pointer curves, safe click positions, press duration, typing, action delays and natural scrolling. Explicit wait steps retain their specified duration. Click-position variation is bounded and Studio checks that the point actually hits the intended target before using it.

Recording and page auto-grouping also compare the last two non-scroll actions' exact recorded question context, within an eight-row limit. This supports keeping answers to one question together when the page outline changes. Navigation, submissions, document/frame/tab changes and saved page boundaries take precedence. Truncated questions and edited `$IGNORE$` patterns do not supply this evidence. The rule changes grouping only, not step order or execution matching.

Background sessions use a standard browser user-agent before the first navigation, including default profiles, schedules and retries. The default version comes from the selected browser executable. Saved `HeadlessChrome/` tokens become `Chrome/`; unsupported custom headless identifiers are rejected before launch. VPN routing does not alter this policy.

Use the step editor gear menu → **Adapt Viewport** to save the most frequently recorded browser content size with a workflow. Background and scheduled runs then use that size even when RDP is disconnected; Studio retains its interactive window size. Importing an unadapted workflow with recorded dimensions offers **Adapt now**. Save afterwards; existing schedules with their own saved workflow copy must be updated too. Workflows without recorded dimensions show an explanation instead of guessing a size.
