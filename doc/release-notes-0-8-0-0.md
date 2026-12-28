# Codex for Visual Studio 0.8.0.0

[日本語](release-notes-0-8-0-0_ja.md)

## Returning to a conversation

- History shows the saved conversation name when available and otherwise uses the opening message. Replaying a successful turn no longer adds an error row.
- Select a conversation to preview it in read-only mode. Choose **Join conversation** to resume pending questions and plan decisions for that conversation. The Join button stays above the scrollable actions area.
- Each conversation remembers its permission selection. If Codex cannot confirm a permission change after a resume, fork or reconnect, queued messages stay on hold.

## Reading responses

- The transcript hides unsupported content and empty result cards while keeping supported parts of the same response.
- `/status` shows the full report in the transcript. A short notice in the composer keeps the input field in view.

## Approvals and sign-in

- Individual command requests require a fresh decision. A warning appears before a pending approval expires.
- Type `/mcp login` followed by a space to see registered servers. You can run `/mcp status` during a turn. If the server list times out, retry the status check.
- In managed workspaces, you can read and dismiss administrator announcements individually.

## CLI compatibility

The recommended Codex CLI remains **0.177.3** and the minimum is **0.171.0**. This release includes support for selected app-server features from **0.179.0**.
