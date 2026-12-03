# Visual Studio SDK 18.12 Search UI Design

## Scope

Adopt the Visual Studio 2026 SDK 18.12 `SearchBox` common control for the extension's
conversation-history search and full-transcript search. The extension continues to target
Visual Studio 2026 18.12 and later on .NET 10. This change does not add Visual Studio 2022,
.NET 8, multiple IDE targets, or multiple VSIX payloads.

The existing history-search and transcript-search operations remain the source of truth for
query handling, result presentation, cancellation, pagination, and navigation. The work changes
the search controls and their command handoff.

## Search control behavior

- Replace each search `TextBox` and adjacent Search button with the Visual Studio `SearchBox`.
- Show the control's built-in search button. Enter and that button both raise the `Searching`
  event, which is routed to the existing async search command through Remote UI's
  `ExtensibilityUICommands.EventHandlers` attached property.
- Bind the search command parameter to the control's current `Text`. Remote UI command and
  two-way property synchronization are asynchronous, so the command first copies this parameter
  into the corresponding view-model search property and then starts the existing search flow.
  This keeps the submitted query aligned with the text visible when the user submitted it.
- Keep two-way text binding. The Visual Studio clear affordance clears the bound text and invokes
  the existing property-change behavior: history search is canceled and the managed list refreshes;
  transcript search is invalidated and its results are cleared.
- Set `AllowRecentItems` to `false` for both controls. Search text can contain private project or
  conversation terms and must not be stored in Visual Studio's recent-search list.
- Preserve transcript-search Escape-to-close behavior, search focus when the history panel opens,
  accessible names, and the existing search-status and cancellation UI.
- Use the SDK control from Visual Studio's host process. Do not add the in-process Shell.Styles
  assembly as an extension dependency or package payload.

## Unified Settings compatibility gate

Do not migrate the Experimental API or local Windows sandbox backend preferences to Unified
Settings in this change. The extension must continue to distinguish user/profile preferences from
solution-scoped settings. The stable settings API returns an effective value from the most
relevant scope but does not report which scope supplied it, while Visual Studio settings can be
scoped to either the user or a solution. That evidence is insufficient to guarantee the approved
user/profile-only behavior.

Keep the existing settings UI and JSON persistence as the single source of truth. Do not add a
second Unified Settings registration for the same preferences. Reconsider migration only after an
SDK API can prove or enforce the required user/profile scope.

## Validation

Automated UI tests must cover both SearchBox declarations, their `Searching` command routes and
text parameters, disabled recent-item support, transcript Escape behavior, and the command's
synchronous view-model query update. Release UI tests and a Release solution build must pass with
warnings treated as errors. On 2026-12-03, the maintainer accepted the manual UI checks in the
Visual Studio 18.13 Insiders Experimental Instance for Issue #372. Manual runtime validation on
Visual Studio 18.12 remains unverified.
