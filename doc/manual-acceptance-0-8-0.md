# VSIX manual acceptance

Use this checklist with the Release VSIX and record each result independently. The automated checks and simulated failures do not establish live acceptance. The CLI recommendation remains 0.177.3 until the required live approval, permission and connection checks pass.

## Preparation

1. Use a disposable workspace and a dedicated Visual Studio 2026 test environment, with a test account and access to the intended servers. Record the VS version, architecture, VSIX version and CLI version for each run. Test Windows x64 and Arm64 separately.
2. Install the Release VSIX selected for this test into the intended test instance. Confirm the installed version in **Extensions > Manage Extensions** and open **View > Codex**. For development, the SDK can deploy the startup project to the Experimental Instance with F5. Record F5 results separately from the packaged VSIX.
3. Run local read-only chat with CLI 0.171.0 and 0.179.0 where available. Also record the recommended 0.177.3 setup. Verify Ready, the reported version and a streamed response. Use the existing setup guide for installation and authentication.
4. Prepare isolated test profiles and controlled server/proxy fixtures for failures. Obtain authorization before changing any sandbox or connection setting. Do not use production data or record tokens, credentials, raw traffic or sensitive notice text.

## Approvals and permissions

1. In Agent mode with **Ask for approval**, use an isolated test server or fixture that emits a command approval followed by a distinct sandbox retry for the same command. Use a harmless operation confined to the disposable workspace. Grant session approval for the first request and deny the retry on its own card. Confirm the action does not run after denial and the final result reflects the denial.
2. Hold a separate approval open. Check the warning when less than 60 seconds remain and the five-minute expiry. Verify the expired card cannot be answered and a different pending card keeps its own deadline. Repeat against an older or unknown peer when available and verify the session-reuse warning.
3. Check `/permissions` and the effective state in `/status`. Change the permission choice for the next turn in the isolated workspace. Exercise switch, resume and fork using the intended server-reported roots and policy. Confirm the displayed effective scope matches the selected thread.
4. With a controlled disconnect while a permission change or message is unconfirmed, reconnect and inspect history and the held draft. Verify the input is not sent twice, remains held until ownership and scope are confirmed, and can be explicitly discarded. Repeat after changing the test account or target and confirm old input is not replayed.

## MCP sign-in

1. Open `/mcp` during a turn and confirm status remains available. Enter `/mcp login`, navigate candidates with the keyboard, and check Tab, Esc, quoted names and pasted text. Selecting a suggestion alone must not start login or send a message.
2. After the turn ends, explicitly select the intended eligible registration and start sign-in. Verify the authorization link is offered for explicit opening. For duplicate or ambiguous names, select the registration through MCP details.
3. Cancel local waiting and confirm no automatic browser opening, sign-in or retry. Refresh status before retrying. If a controlled listener is busy, verify the status guidance and retry manually only when appropriate. Check the ten-minute reservation expiry separately from the five-minute notification retention where the test environment allows it.

## Managed workspace announcements

1. With a test server that supplies managed announcements, verify that one notice appears at a time in server order. Use **Next** and **Dismiss**. Confirm links in notice text are inert and the dismissal control has its fixed localized label.
2. Reload identical content and verify the dismissal persists for the same owner and workspace. Change the content under the same ID in the test fixture and verify it appears again. Check owner and workspace changes, and the in-memory fallback when storage is unavailable.
3. Cause controlled read failures. Verify stale notices disappear after three consecutive failures or 15 minutes from the first failure, whichever occurs first. Check expiry without another reload and after sleep/resume. A successful read resets the failure period.
4. Repeat the approval cards, MCP suggestions and notices in Light, Dark, High Contrast, high DPI and narrow tool-window layouts. Check keyboard focus, wrapping, scrolling, control reachability and dismissal. Capture sanitized evidence of each observed state.

## Windows sandbox and connections

1. On each architecture, test a clean sandbox setup and an upgrade separately. In the Windows sandbox panel check **Follow Codex configuration**, **Prefer MXC**, **Require MXC** and **Do not use MXC** where supported by policy. Restart the local app-server for each change and inspect **Check sandbox status**. Record unknown or managed values. Use legacy **Start setup** only in an authorized test environment.
2. With an approved test network, verify offline loopback blocking, permitted proxy traffic and normal development work. Use a controlled endpoint to observe HTTP 503 recovery on the next turn and the HTTP 401 sign-in prompt. Confirm no automatic sign-in or replay of uncertain mutations.
3. For a remote test server, use the setup guide to save an enabled profile with matching local and server-native roots. Check health, connect explicitly, and verify a read-only request uses the intended server directory. Exercise switch, resume, fork, disconnect and reconnect. Confirm reconnect does not stop the external server or resend uncertain input.
4. Exercise OAuth callbacks over IPv4, IPv6 and explicit ports with an authorized test identity. Confirm the displayed result belongs to the intended server. Mark unavailable routes or environments as unverified.

## Monthly spending and Persistent mode

For monthly spending and Persistent mode, check the stable and experimental endpoints separately. Record the available methods, units, periods, provider scope, effective state, disable/resume behavior and interaction with Goal Stop. Only assess supported features with a controlled account. Record unavailable or unverified behavior and keep the existing recommendation until the required live gates pass.

## Record results

For each scenario record the architecture, VS/VSIX/CLI versions, local or remote target, relevant configuration, steps, expected and observed results, and pass, fail or not run. Attach sanitized screenshots or logs only after reviewing them for secrets. Record the reason and owner for each unverified scenario. Keep manual issue criteria open until their actual checks pass.

See the [setup guide](codex-cli-setup.md) and [design](app-server-0-179-design.md). [日本語](manual-acceptance-0-8-0_ja.md)
