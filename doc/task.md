## 2026-12-12: Copilot review follow-up for PR #383 (Issues #357–#363)

- [x] Addressed the 18 review threads: guarded managed-login completion, retained startup timing, protected Markdown navigation against stale selection/path changes, corrected provider-scoped usage updates, and ensured failed or interrupted retries show a terminal state. Existing fixes for restrictive markdown actions, slash completion, overlapping status saves, server-confirmed approval state, and safe citation boundaries were verified.
- [x] Added focused regressions for managed sign-in recovery, remote citation path mapping, archive membership, stale selection, provider usage pushes, and terminal retry errors.
- [x] Reproduced and fixed the PR #383 CI failure in `UnknownTurnErrorsUseBoundedRedactedFallbackAndShowRetryOnlyWhenActive`: the complete localized error, retry guidance, server-message label, and server text now fit a 2,048-character budget. Regression coverage checks both en-US and ja-JP and fails on the pre-fix English output.
- [x] Release solution build passed with 0 warnings and 0 errors. Release Core passed 958 tests with 5 environment-dependent skips; Release UI passed 838 tests with 1 environment-dependent skip.
- [x] GitHub Actions CI run #503 passed contract-manifest, 0.171.0/0.177.3 schema generation and verification, Release build, and Core/UI tests for this review update.
- [ ] Visual Studio Experimental Instance acceptance remains pending. Bedrock/Enterprise live evaluation and Windows-to-Linux live acceptance remain waived and unverified. Remote worktree diff is tracked separately in #392.
# task.md — 実装タスク（フェーズ別チェックリスト）
## 2026-12-06: Codex CLI 0.174.0 implementation and Claude review follow-up (Issues #357–#363)

Implementation handoff: [English](codex-cli-0-174-implementation.md) / [日本語](codex-cli-0-174-implementation_ja.md).

- [x] Implement the approved 0.174.0 scope on `codex/357-cli-0174-support`; preserve minimum 0.171.0 and stable 0.170.x compatibility unless a required operation proves incompatible.
- [x] Incorporated Claude review findings: reset canceled managed sign-in state without touching a newer owner, bounded OAuth output while reading, shared process-stop completion, detected unsupported startup options after process exit, and only reported retry success for explicitly completed turns. UI results are owner-scoped; reasoning-summary save/read failures and busy/owner changes stay visible; usage limits follow the effective provider; thread citations use their source cwd and open with the requested range; provider labels expose the selected name; duplicate slash completions are removed.
- [x] Script audit found the English/Japanese README and setup guide described rejecting only 0.170 prereleases. Updated both languages and ADR-025 to state that all prereleases below stable 0.171.0, including 0.171.0 prereleases, are rejected while stable 0.170.x remains the compatibility exception.
- [x] Serialized Release solution build (`--no-restore --maxcpucount:1`) passed with .NET SDK 10.0.404, 0 warnings, and 0 errors. Release Core passed 913 tests with 7 environment-dependent symbolic-link skips (920 total); Release UI passed 826 tests with 3 such skips (829 total).
- [ ] The default parallel solution build exits 1 in this agent session during project-reference evaluation, after `Codex.AppServer.Fake` builds, with no compiler errors or warnings. A diagnostic log identifies the failing nested MSBuild task but no underlying denial or project error. The serialized build and both complete test suites pass; retain this local parallel-build anomaly as an unresolved environment check.
- [x] Focused managed-startup/Core tests passed 137/137; focused review-regression/UI tests passed 34/34. `git diff --check` and UTF-8 BOM/CRLF checks passed for changed text files.
- [x] Manifest validation, all ten stable/experimental used-method surfaces from 0.170.0 through 0.174.0, and six expected-difference schema comparisons passed.
- [ ] Bedrock and Enterprise live evaluation is waived and runtime behavior remains unverified. Windows-to-Linux live acceptance, minimum/compatibility CLI smoke runs, packaged CLI extraction/smoke run, first-use MCP timing, and Visual Studio Experimental Instance screenshots remain outstanding; see Issue #363. Keep the parent and acceptance issue open.

- [x] Merged current `main` (`6756fdd`) into the feature branch, resolving the `CodexProcessHost.cs` conflict while preserving managed OAuth and main-branch lifecycle/diagnostic changes.
- [x] PR CI run 47845814027 failed at `Find VSIX`: the source Worker contract was v31 while `Test-VsixContents.ps1` still required v30. Updated the verifier to require v31; the local Release VSIX verifier passed.
- [x] Pushed the verifier correction in commit `84ce06a`. CI run 47923616036 passed all 19 check runs, including Release build, Core/UI suites, schema/version checks, VSIX validation, and latest app-server smoke.
- [x] Updated Issue #357 Status to In progress and recorded current PR/CI progress. All six acceptance work items remain open pending integrated acceptance under #363.

## 2026-12-04 Visual Studio 18.12 Stable VSIX installation

Related platform support work is tracked in [Issue #269](https://github.com/kkamegawa/vsextensionforcodex/issues/269).

- [x] Compared the v0.6.0 release asset with the Visual Studio 18.12.1 Stable catalog. The IDE build `18.12.12412.261` met the VSIX target. Core Editor `18.11.12301.404` fell below the v0.6.0 component requirement of `18.12`.
- [x] Set the Core Editor prerequisite to `[18.0,)` during the VSIX build. The IDE target remains `[18.12,)` for amd64 and arm64, with .NET 10 as the extension runtime.
- [x] The updated package inspection rejected the previous prerequisite. Release built the local `0.6.0.1` VSIX with zero build warnings or errors. The new VSIX passed XML and JSON manifest inspection, and both version requirements matched the Stable catalog.
- [x] Release Core tests passed 867 with 5 filesystem-link skips. Release UI tests passed 803 with 1 filesystem-link skip.
- [x] The packaged Worker returned contract version 30 from `worker/status` on Visual Studio 18.13.12412.241 Insiders using its bundled .NET 10.0.15 runtime.
- [ ] Direct installation on a Visual Studio 18.12 Stable instance remains unverified.

## 2026-12-02: Visual Studio SDK 18.12 SearchBox integration (Issues #369–#372)

Tracking: Issues #369–#372. Approved plan: `doc/vs-sdk-18.12-search-design.md`.

- [x] Replaced history and transcript search inputs with the Visual Studio `SearchBox`; routed searches through Remote UI command parameters so the current input is used before asynchronous binding synchronization completes. Recent-item persistence is disabled.
- [x] Kept existing JSON-backed preference controls after the Unified Settings scope gate failed: the stable API exposes the effective value but cannot prove that it came from user/profile scope rather than a solution override.
- [x] Added XAML and ViewModel regression coverage and English/Japanese design records.
- [x] Initial focused Release UI tests passed 4/4; Claude follow-up regression tests passed 3/3. Full Release UI suite passed 802 tests, skipped 1, and had 0 failures (803 total). Release solution build completed with 0 warnings and 0 errors.
- [x] Visual Studio 18.13 Insiders Experimental Instance screenshots and accessibility tree confirmed the history and transcript SearchBox controls render; transcript input has its accessible name and receives focus. Escape closed the search panel with both empty and non-empty input. The instance was disconnected, so no search results were exercised. Manual runtime validation on Visual Studio 18.12 remains unverified.
- [x] The maintainer approved the 18.13 Insiders Experimental Instance checks for Issue #372 on 2026-12-03.

`plan.md` のフェーズ分割に対応する詳細タスク。各タスクは独立してレビュー可能な小さなスライスを意図する。



## 2026-12-01: Configured default provider for new conversations (Issue #350)

Tracking: [parent Issue #350](https://github.com/kkamegawa/vsextensionforcodex/issues/350), implementation [#352](https://github.com/kkamegawa/vsextensionforcodex/issues/352), with docs [#351](https://github.com/kkamegawa/vsextensionforcodex/issues/351) and Visual Studio acceptance [#353](https://github.com/kkamegawa/vsextensionforcodex/issues/353). Approved plan: [English Wiki](https://github.com/kkamegawa/vsextensionforcodex/wiki/config-default-provider) / [Japanese Wiki](https://github.com/kkamegawa/vsextensionforcodex/wiki/config-default-provider_ja).

- [x] Remove the provider selector and default-provider action from the composer while keeping the model picker, saved-conversation provider label, and provider guidance.
- [x] Omit the provider override for new-conversation model lists and thread starts; keep saved conversations scoped to their stored provider and use the configured provider for Gateway OAuth.
- [x] Update the 0.169/0.171 design documents and regression coverage in English and Japanese.
- [x] Release solution build completed with zero warnings and errors. Debug and Release UI suites each passed 795 tests with 3 environment-dependent symlink tests skipped and no failures.
- [x] The Copilot review finding was fixed: unscoped model-list failures now propagate instead of becoming empty successes. The session-level regression test and the existing-model-retention UI test pass. Release Core tests passed 866 with 5 environment-dependent symlink tests skipped and no failures.
- [x] Visual Studio 18.13 Experimental Instance acceptance: user-provided screenshots show the provider selector/default action removed, the conversation provider displayed read-only, a completed session, and the history view.
- [x] Live `config.toml` provider switching/reload is implemented but untested because the user cannot switch providers in this environment; the owner accepts this verification gap and Issue #353 is closed.

## 2026-11-24: Enterprise MCP sign-in and OTLP header helpers (Issue #330)

Tracking: [Issue #330](https://github.com/kkamegawa/vsextensionforcodex/issues/330), under [Issue #326](https://github.com/kkamegawa/vsextensionforcodex/issues/326). The documentation is included in [PR #336](https://github.com/kkamegawa/vsextensionforcodex/pull/336), stacked on [PR #335](https://github.com/kkamegawa/vsextensionforcodex/pull/335).

- [x] Document the Codex CLI 0.171+ MCP sign-in flow for identity providers that do not issue refresh tokens, including opening the authorization page and returning from the browser.
- [x] Explain that same-named registrations across environments require enabling Experimental API and reconnecting before selecting the intended registration.
- [x] Document user-configured OTLP HTTP header helpers in 0.170 and managed helpers in 0.171, including upgrading target clients before enabling managed keys and removing both keys and waiting for policy propagation before downgrading.
- [x] Preserve the boundary that Codex CLI owns token exchange, validation, helper execution, and credential refresh; Enterprise environment acceptance is waived and recorded as unverified.
- [x] PR #336 Release checks passed on the reviewed implementation: Release build, schema verification, Core/UI suites, and VSIX validation. The Core authentication regression set passed 76/76. Copilot review identified two missing guidance items; this follow-up adds them in English and Japanese. Enterprise-specific acceptance remains unverified as approved.


## 2026-11-24: APM skill updates

- [x] Added 11 individual dotnet-azure-lessons skill folders and dotnet-mutation-testing, pinned to commit `b0a86ec27fd431d929f14566fe494f0feafd68f2`. Individual folders avoid deploying the Codex reviewer whose tools restriction APM drops.
- [x] Migrated deprecated `target` to `targets` and regenerated the lockfile with APM 0.38.0 (lockfile v4). Updated refs intentionally to maintainer-provided versions: dotnet/skills `a6bf43a` to `c227688`, api-architect `d85f762` to `f10fdb8`, and github-plan-wiki `1c7aba1` / 0.2.0 to `b0a86ec` / 0.2.1.
- [x] Verified a clean temporary install, frozen replay, and `apm audit --ci --no-policy`; all 15 audit checks passed with no drift. The GitHub plan/wiki package is registered as a Claude native plugin in the clean install.
- [x] APM warns that an unrelated dotnet/skills primitive has invalid `keywords` frontmatter; it was not integrated. Existing ignored generated files in the PR worktree were preserved.

## 2026-11-25: Codex CLI compatibility matrix and logout review follow-up (Issue #331)

Tracking: [Issue #331](https://github.com/kkamegawa/vsextensionforcodex/issues/331) and [PR #337](https://github.com/kkamegawa/vsextensionforcodex/pull/337).

- [x] Record the real CLI initialization matrix and supported version/schema checks in PR #337.
- [x] Preserve the confirmed `SignedOut` result when the owner's transport closes before a logout response, including overlapping requests; `WorkerRpcOwnerBoundaryTests` passed 14/14.

## 2026-11-25: Windows Sandboxパネルを会話スクロール領域へ移動

詳細: [English work record](task-windows-sandbox-panel-scroll.md) / [日本語作業記録](task-windows-sandbox-panel-scroll_ja.md)。関連する既存Issueは [#200](https://github.com/kkamegawa/vsextensionforcodex/issues/200)（終了済み）。設計は[英語Wiki](https://github.com/kkamegawa/vsextensionforcodex/wiki/windows-sandbox-panel-scroll) / [日本語Wiki](https://github.com/kkamegawa/vsextensionforcodex/wiki/windows-sandbox-panel-scroll_ja)で承認済み。

- [x] Windows Sandboxパネルを会話リストの先頭行へ移し、会話内容と同じ縦スクロールに含める。会話履歴と保存状態には合成行を含めない。
- [x] 空会話の歓迎表示を先頭行に移し、sandbox操作と同じスクロール面に置く。リサイクル仮想化とピクセルスクロールを維持する。
- [x] 仮想化された通常メッセージ用DataTemplateとsandboxパネル用DataTemplateを分離し、パネルが非表示の非空スレッドでは合成行を外す。ViewModel投影は安定行と共通接頭・接尾を維持し、範囲変更やResetの不整合を修復する。
- [x] ViewModel投影、XAML構造、範囲コレクション操作、空文字の全プロパティ通知の回帰テストを追加・更新。対象テスト9件成功。Release UI全体テストは654成功、3スキップ、0失敗（計657件）。Debug／Releaseソリューションビルドは警告0、エラー0。Claudeの最終差分レビューで実行可能な指摘なし。
- [x] Visual Studio Experimental Instanceで処理を開始した後にsandboxパネルが表示領域から消えることを、2026-11-26のスクリーンショットで確認。ユーザーが受け入れを承認した。先行するActivityLogの`IToolWindowProvider`／ServiceHubエラー後に表示確認が完了した。


## 2026-11-25: Approval checkpoints and MCP tool hints review follow-up (Issue #303)

Tracking: [Issue #303](https://github.com/kkamegawa/vsextensionforcodex/issues/303), under [Issue #272](https://github.com/kkamegawa/vsextensionforcodex/issues/272), and [PR #338](https://github.com/kkamegawa/vsextensionforcodex/pull/338).

- [x] Verify that `humanCommand` handling is limited to command approvals, requires a visible nonblank command, declines permissions the checkpoint cannot display, and uses only valid one-time decisions offered by the server.
- [x] Verify that unknown approval kinds cannot reuse session grants or offer persistent choices, while `writeStdin` keeps its supported session-grant behavior.
- [x] Add a v30 source contract gate to VSIX content inspection before comparing the built assembly contract. Focused Core tests passed 9/9, UI tests passed 2/2, and Release VSIX content inspection passed with contract v30.

- [ ] Capture Visual Studio 2026 Light and Dark screenshots during the final Experimental Instance acceptance.

## 2026-11-21: Versioned assistant message display for 0.170+ (Issue #328)

Tracking: [Issue #328](https://github.com/kkamegawa/vsextensionforcodex/issues/328), under [Issue #326](https://github.com/kkamegawa/vsextensionforcodex/issues/326). The implementation follows the approved [0.171 design](app-server-0-171-design.md).

- [x] Preserve live assistant streaming for CLI 0.169 while buffering 0.170+ assistant deltas until the completed item or authoritative history provides its display decision.
- [x] Apply `show`, `hide`, and `block` decisions before rendering; suppress moderated messages when instructions are absent, invalid, unsupported, or unknown. Treat absent and explicit `null` moderation as ordinary unmoderated messages.
- [x] Apply the same decision to restored history, resumed and forked conversations, conversation export, and diagnostics while retaining safe Markdown handling, redaction, fallback parts, and choice-prompt detection.
- [x] Drop pending assistant text on disconnect and recover from authoritative history after reconnect.
- [x] Initial Core regression tests: 3 passed; the final focused Core set passed 5/5. Related UI tests, including all `ConversationTextFormatterTests`: 15 passed; the final UI/formatter set passed 14/14 and future-tier buffering UI tests passed 4/4. PR #333 CI exposed 15 UI fixtures that still modeled delta-only messages; they now explicitly select Baseline for legacy streaming or send ItemCompleted with Show for 0.170+. The previously failing focused tests passed 15/15; two Claude review regression cases were added, the focused review-regression set passed 8/8 after the first follow-up and 4/4 after the final history/live overlap fix, and the complete Release UI suite passed 632/632 on the final code. Follow-up fixes preserve approved history text on overlap with live completion, omit empty completed rows, fail closed without an item ID, suppress late deltas, and prevent hidden choice prompts from creating synthetic input. `git diff --check` passed; changed source and test files use UTF-8 BOM and CRLF.
- [ ] Visual Studio screenshot acceptance could not run because the computer-use service timed out; real IDE acceptance remains tracked by [Issue #331](https://github.com/kkamegawa/vsextensionforcodex/issues/331).

## 2026-11-21: Codex CLI 0.169–0.171 compatibility baseline (Issue #327)

Tracking: [Issue #327](https://github.com/kkamegawa/vsextensionforcodex/issues/327), under [Issue #326](https://github.com/kkamegawa/vsextensionforcodex/issues/326). Approved policy: [ADR-024](adr/ADR-024-codex-cli-0-169-minimum.md); protocol decisions: [0.171 design](app-server-0-171-design.md).

- [x] Set 0.169.0 as the local and remote minimum, retain rejection coverage for 0.168.0 and earlier, and set 0.171.0 as the recommended target.
- [x] Pin 0.169.1 and 0.170.0 for regression comparisons; keep 0.169.0 in the separate minimum-boundary contract.
- [x] Generate the official 0.169.0 stable and experimental schemas, confirm structural equivalence with 0.169.1, and compare both regression pins with 0.171.0.
- [x] Verify the minimum CLI initialize smoke, all four version method surfaces, schema cache contract, manifest outputs, PowerShell parsing, and UTF-8 BOM/CRLF formatting.
- [x] Release Core version-boundary tests: 20 passed, 0 failed, 0 skipped.
- [x] Extend the local release verifier to include the minimum-boundary download, initialize smoke, stable/experimental schema generation, and equivalence check, while keeping regression comparisons separate.
- [x] Verify the installer package download and extraction end to end; the local pinned-package attempt did not return, and PR #332 CI later passed package download, digest verification, and extraction.
- [ ] Complete Core/UI suites and Visual Studio acceptance remain tracked by #331; the Release solution build passed in PR #332 CI.

## 2026-10-09: Integrated release validation design and documentation (Issue #156)

Tracking: [Issue #156](https://github.com/kkamegawa/vsextensionforcodex/issues/156), under [Issue #149](https://github.com/kkamegawa/vsextensionforcodex/issues/149). Approved [design](release-validation-design.md) and [implementation plan](release-validation-plan.md); [Japanese work record](task-issue156_ja.md).

- [x] Reconcile the release-validation scope with main at b44e856, Worker contract v21, CLI 0.159.1, regression fixtures 0.155.1, existing implementation, and PR #170 evidence.
- [x] Define Local-required and External scenario classes, result states, explicit External blocked acceptance, retry/skip treatment, sanitized artifacts, Windows requirements, and native-verification refusal checks.
- [x] Carry unfinished Issue #155 Experimental Instance visual/accessibility acceptance into #156 despite #155 being closed.
- [x] Synchronize the bilingual design, plan, umbrella documentation, Issue #156, and Wiki indexes. This records design/documentation only; no validation script, CI workflow, or missing test was implemented or run.
- [x] Address PR #171 review: normalize the six added Markdown files to UTF-8 BOM/CRLF, reconcile Japanese Issue #155 status records with its current closed state, and mark the unverified PR #170 skip reasons as unknown. Tracking: [PR #171](https://github.com/kkamegawa/vsextensionforcodex/pull/171).

## 2026-10-08: Daily-use App Server features (Issue #155)

Tracking: [Issue #155](https://github.com/kkamegawa/vsextensionforcodex/issues/155), under [Issue #149](https://github.com/kkamegawa/vsextensionforcodex/issues/149). Approved [design](daily-use-app-server-design.md) and [plan](daily-use-app-server-plan.md); [Japanese work record](task-issue155_ja.md).

- [x] Read the approved Wiki and reconcile ADR-016, design section 17, plan section 13, Phase 6, and slash-command specifications.
- [x] P0: Worker contract v21, pinned 0.159.1 methods/schema classifications, 0.155.1 regression fixtures, typed contracts and saved-payload registry.
- [x] P1: bounded plan delta/final reconciliation, notices, effective-model modality admission, and additive catalog/status fields.
- [x] P2: typed live/history results, bounded PNG/JPEG previews, and owner-scoped mapped file actions.
- [x] P3: explicit saved attachment add/remove, known payload actions, provenance validation, and uncertain outcomes without mutation replay.
- [x] P4: exact /shell parsing, explicit target/command confirmation, local policy, acknowledgement state, and per-thread pending lock.
- [x] P5: local Windows sandbox readiness/setup, confirmed mode/solution root, completion ordering, and one attempt per connection generation.
- [x] P6 automated portion: integration review, Debug/Release builds, full Core/UI suites, schema checks, package hashes, and actual off-screen WPF preview rendering.
- [ ] P6 visual portion: Experimental Instance screenshots and Light/Dark/High Contrast, narrow-width, keyboard/focus, and accessibility acceptance.

Final automated results: Core Debug/Release each 399 passed, 0 failed, 5 skipped (404 total); UI Debug/Release each 370 passed, 0 failed, 1 skipped (371 total). Both full solution builds report 0 warnings and 0 errors. Debug/Release VSIX DLL hashes match their build outputs, raw embedded XAML matches source, and both packages carry contract v21. See [implementation evidence](implementation.md#issue-155-daily-use-app-server-features).

The WPF preview fragment was parsed and rendered with XamlReader/RenderTargetBitmap; its output image was inspected. This is separate from Experimental Instance acceptance. Visual Studio 2026 Enterprise 18.10.3 is installed, but native CUA APIs are disabled and no Experimental screenshots were obtained. Issue #155 closed after PR #170; the outstanding Experimental Instance visual/accessibility evidence is carried into #156 as Local-required.

## 2026-10-04: Issue #153 recovery design reconciliation ([Issue #153](https://github.com/kkamegawa/vsextensionforcodex/issues/153))

Approved plan: [English design](connection-history-recovery-design.md) / [Japanese design](connection-history-recovery-design_ja.md). Publication: [English Wiki](https://github.com/kkamegawa/vsextensionforcodex/wiki/connection-history-recovery) / [Japanese Wiki](https://github.com/kkamegawa/vsextensionforcodex/wiki/connection-history-recovery_ja).

- [x] Compare implementation baseline `517d991`, Issue #153, the pinned 0.159.1 contract, and completed dependencies #150/#151/#152; record the accepted scope without changing runtime behavior.
- [x] Define transient-only, single-flight recovery with five attempts; quarantine the previous owner's draft until explicit review and restoration; separate read-only history from explicit resume.
- [x] Define bounded history/notification reconciliation, complete attachment pagination and identity-only notifications, and uncertain operations with zero automatic replay. Keep rich attachment operations in #155.
- [x] Prepare the English/Japanese detailed design, existing design/ADR amendments, Issue body, and bilingual Wiki/Home changes under the user-approved plan.
- [x] Publish and read back the corrected Issue and bilingual Wiki (Wiki commit `ca79534`). Verify the Issue body matches, all 10 published documents match committed bytes, all 34 public Home Wiki links resolve, and routes/dates, relative document links, UTF-8 BOM/CRLF, and `git diff --check` pass.
- [x] Implement Worker contract v19, bounded transient recovery, isolated draft review/restore/discard, explicit history selection and Join, paged history/attachment metadata, generation-aware notification merging, and unknown-outcome tracking with zero automatic replay.
- [x] Verify Release Core tests (343 passed / 5 skipped) and UI tests (335 passed / 1 skipped); Debug and Release solution builds (zero warnings/errors); the 0.159.1 and 0.155.1 stable schema-cache, method-surface, and schema-difference contracts; and Release VSIX DLL hashes, embedded XAML, identity, publisher, and Preview flag.
- [x] Address [PR #164](https://github.com/kkamegawa/vsextensionforcodex/pull/164) review findings: retire a dead Worker transport before an explicit Connect, skip per-turn history items from another turn, keep a cancelled local connect attempt as cancellation so the coordinator retries it, merge attachment membership by type and identity key, coalesce attachment refreshes into one single-flight scan, and correct the ADR-014 status and design text. Release build has zero warnings; Core 350/350 and UI 338/338 pass.
- [ ] Verify recovery, history, draft, and attachment presentation in Experimental Instance screenshots. Visual evidence remains pending; Visual Studio 2026 Enterprise 18.10.3 is installed in the current environment.

## 2026-10-04: Issue #152 reconciliation and follow-up ([Issue #152](https://github.com/kkamegawa/vsextensionforcodex/issues/152))

Plan: [English Wiki](https://github.com/kkamegawa/vsextensionforcodex/wiki/path-state-isolation) / [Japanese Wiki](https://github.com/kkamegawa/vsextensionforcodex/wiki/path-state-isolation_ja). Evidence: [verification record](path-state-isolation-verification.md).

- [x] Compare Issue #152, Wiki Phase 3, the path/state design, ADR-013, and the code. Check the items PR #162 delivered, delegate changed-file links/artifacts/open-reveal to Issue #155 and stored attachments/history/drafts to Issue #153, and amend the Wiki, Issue, and Preview condition.
- [x] Record the account-change lifecycle in the design and ADR-013: the owner's own logout or matching sign-in completion connects a new owner automatically; an unsolicited account change stays Degraded.
- [x] Implement the automatic new-owner connection, whole-turn rejection of missing/unreadable/protected attachments, mapped thread working directory, and the Worker rate-limit emission filter.
- [x] Add remote-mode integration tests (working directory, permission profile, `localImage`, IDE context, unmappable approval path, thread working directory), an automated junction test, and account-change lifecycle tests (Worker and UI).
- [x] Fix the Experimental Instance degradation: CLI 0.159.1 sends `account/updated` after startup without an account change. Account notifications now reread the account and retire the owner only when the Worker-only account fingerprint changes; a notification processed during the owner's own logout counts as that logout (Codex review finding).
- [x] Verify Debug/Release builds (zero warnings), Release Core 331 passed / 5 skipped and UI 318 passed / 1 skipped, CLI 0.159.1 schema-cache and live initialize, and `git diff --check`.
- [x] Experimental Instance acceptance by the maintainer: startup reaches Ready signed in, and Sign out reaches a new Ready session with Sign in available (screenshots). Remote profile switching, attachment rejection, and remote skill selection rely on the automated tests.

## 2026-10-03: Path mapping and owner state isolation ([Issue #152](https://github.com/kkamegawa/vsextensionforcodex/issues/152))

Evidence: [English verification record](path-state-isolation-verification.md) / [Japanese verification record](path-state-isolation-verification_ja.md).

- [x] Re-review the accepted Wiki Phase 3 and ADR-013 against the merged Issue #151 implementation; record the final owner/cache contract in the paired path/state design.
- [x] Add separate local/server path domains, component-based Windows/POSIX mapping, safe Windows aliases, and physical local link containment; use them for cwd, IDE context, attachments, and inbound approval paths.
- [x] Keep remote skill paths as bounded exact server identifiers and reject unmappable explicit attachments before `turn/start`.
- [x] Add volatile Worker/attempt owner partitions, context-owned grants and streaming buffers, cache invalidation, contract v18 owner-scoped mutations and notifications, and serialized owner validation/send.
- [x] Reset selected UI state at an owner boundary and reject stale model, skill, usage, history, input, authentication, send, and suggestion completions.
- [x] Disable disk-cache reads and writes when authoritative account continuity cannot be established; retain the bounded v2 composite owner/workspace file format for future admitted owners.
- [x] Verify Debug and Release solution builds (zero warnings/errors), full Release Core (311 passed / 5 symlink-capability skips) and UI (317 passed / 1 symlink-capability skip), pinned 0.159.1 stable/experimental contract surfaces, schema-cache contract, live initialize smoke, and `git diff --check`.
- [x] Verify actual Windows junctions: accept existing and future files through an in-root junction; reject both through an escaping junction. Inspect the Release VSIX: contract v18, both Contracts copies and Worker/Extension DLL hashes match their Release outputs, raw embedded XAML matches source, and publisher/identity/Preview remain correct.
- [ ] Observe Experimental Instance connection switches, attachment rejection, and remote skill selection in screenshots. Visual Studio discovery returned no installed instance; `orca` was not recognized, so the computer-use path cannot run.

## 2026-09-13: Codex App Server update and remote connection (approved plan)

- [x] Phase 1 ([Issue #150](https://github.com/kkamegawa/vsextensionforcodex/issues/150)): target the CLI 0.155.1 contract, compare 0.154.0 and 0.155.1 stable/experimental schemas, update schema cache metadata, exact request routing, capability probes, and connection-generation state. Verified with four official schema generations, cache/contract checks, 72 focused tests, 130 full Core tests, a zero-warning Release solution build, and a live 0.155.1 initialize/thread/turn round trip.
- [ ] Phase 2: add explicitly enabled secure WebSocket transport for already running remote servers, authentication, health distinction, and bounded reconnect.
- [ ] Phase 3: add component-wise local/server root mapping and connection/account/authentication-principal/workspace state partitioning, including invalidation of the previous owner's session, WebSocket state, model catalog, caches, and late events.
- [ ] Phase 4: retain in-memory drafts, reconnect and page history plus stored attachments, merge notifications, and prevent uncertain message/approval/attachment mutation replay.
- [ ] Phase 5: raise the Worker contract for questions, permissions, native user verification, MCP forms/authentication and OAuth revocation recovery with safe secret/proof handling.
- [ ] Phase 6: add plan/status/artifact and stored attachment rendering, model catalog capabilities, explicit `thread/shellCommand`, and local sandbox setup status.
- [ ] Phase 7 / Issue #156: validate the 0.155.1 regression baseline against CLI 0.159.1, with Worker contract v21; separate Local-required and External scenarios and apply the approved retry, skip, evidence, and release-readiness rules.
- [x] Tracking: parent Issue and seven linked child Issues; English/Japanese Wiki plan and Home indexes. The detailed Issue #150 plan was pushed to the bilingual Wiki on 2026-09-22.

## 2026-09-23: PR #157 review fixes ([PR #157](https://github.com/kkamegawa/vsextensionforcodex/pull/157), [Issue #150](https://github.com/kkamegawa/vsextensionforcodex/issues/150), [Issue #151](https://github.com/kkamegawa/vsextensionforcodex/issues/151), [Issue #152](https://github.com/kkamegawa/vsextensionforcodex/issues/152))

- [x] Read the `turn/completed` turn id from `params.turn.id` and track the thread whose `turn/start` is in flight, so completion-before-response and new-thread `turn/started` are handled on the real wire shape.
- [x] Accept integer and string request ids in `serverRequest/resolved`.
- [x] Share `JsonRpcServerRequestDispatcher` between the stdio and WebSocket transports, deliver WebSocket notifications in order, tolerate isolated malformed frames, and fail pending requests as connection-closed. Added WebSocket transport tests over an in-memory socket.
- [x] Report remote connection loss as `Degraded` in the Worker without treating an intentional restart as a loss.
- [x] Reject an explicit attachment outside the remote local root before the turn starts, and show the reason in the transcript while keeping the attachment.
- [x] Persist remote profiles only through validated Save, stop rewriting settings on load, and remove the unused DI registration.
- [x] Build and release CI use the pinned 0.155.1 executable. The latest release runs a non-blocking app-server smoke test, and the latest-release API lookup is authenticated. README setup pins 0.155.1.
- [x] Schema-cache version rejection is tested with stub executables. The schema validation target is incremental.
- [x] Recorded the Worker contract v16 decision (ADR-011 amendment) and the transport corrections (ADR-012 amendment). Updated the Phase 5 contract statement in the plan and restored the `plan.md` section order.
- [ ] Health diagnostics and other remaining Phase 2/3 items stay in Issues #151 and #152.
- Validation: Release solution build with 0 warnings. Core 147/147 (three runs), UI 288/288 (one skipped), `scripts/test-schema-cache.ps1`, and `scripts/smoke-app-server.ps1` passed locally with Codex 0.155.1.

## 2026-09-30: PR #157 second review fixes ([PR #157](https://github.com/kkamegawa/vsextensionforcodex/pull/157), [Issue #151](https://github.com/kkamegawa/vsextensionforcodex/issues/151))

- [x] Confirm WebSocket notifications are delivered in wire order by one consumer (existing test).
- [x] Require both `localRoot` and `serverRoot` for a remote connection in the Worker.
- [x] Publish a remote connection loss only for the still-current connection, under the transition gate.
- [x] Add the connection-target flyout: remote profile list, editor, Save, Connect with this profile, and Use local app-server (design.md section 12, ADR-012 amendment).
- [x] Tests: root validation, close during connect, command state after loss, profile apply flow, flyout exclusivity, XAML binding reachability.
- Validation: Release build with 0 warnings. Core 153/153 (three runs), UI 295/295 (one skipped).

## 2026-09-30: Contract update to Codex CLI 0.159.1 and Preview release scope ([Issue #150](https://github.com/kkamegawa/vsextensionforcodex/issues/150), [Issue #156](https://github.com/kkamegawa/vsextensionforcodex/issues/156), [PR #157](https://github.com/kkamegawa/vsextensionforcodex/pull/157))

- [x] Pin 0.159.1 as the target and 0.155.1 as the regression baseline in `app-server-contract.json`; read pinned versions from the manifest in the schema scripts.
- [x] Generate 0.155.1/0.159.1 stable and experimental schemas and record the measured differences; confirm every used method exists.
- [x] Add contract tests for the 0.159.1 plan type and model catalog fields; update the test user agent.
- [x] Update README (setup, limitations, FAQ for missing models), ADR-011, and the plan documents to 0.159.1.
- [x] Label the remote connection as Preview in the flyout, README, design.md, and ADR-012.
- [x] README setup installs the release package (x64 or Arm64) instead of the standalone executable. A standalone `codex.exe` lacks `codex-code-mode-host.exe` and the `codex-resources` helpers, so every tool call failed with "failed to spawn code-mode host" in the Experimental Instance. Added FAQ entries for that error and for models missing from the picker.
- [x] Update the CI and release workflows to 0.155.1/0.159.1 (edited by the maintainer; the `.github` directory is outside the agent's write permission).
- [x] Experimental Instance with 0.159.1: `Ready · Codex 0.159.1`, and a turn completed.
- [x] Experimental Instance with the package install: `gpt-6.1-sol` is selectable and commands run.
- [x] Command output header: the label was an inline `Expander.Header` element that inherited the Expander foreground, so it turned white on the light hover background. It is now realized by `HeaderTemplate`; verified in the Experimental Instance.
- [x] Interrupt diagnostics: a Stop press whose turn ended with `status: interrupted` looked like a normal completion, and the log had no record of when Stop was pressed. The Extension and Worker now log the click, the `turn/interrupt` acknowledgement, and the final status with elapsed time (design.md section 13, README FAQ).
- [x] Experimental Instance: pressing Stop during a turn writes the three interrupt log lines.
- [x] Interrupt button: `RaiseCommandStates` had lost the `InterruptCommand` and `AccountCommand` raises when the connection-target commands were added, so the button stayed disabled during a turn. Restored and covered by a test; verified in the Experimental Instance.
- Validation: Release build with 0 warnings. Core 155/155, UI 295/295 (one skipped). Schema cache, compare, surface, and smoke checks passed with 0.159.1.

## 2026-07-21: Merge main into PR #31 (issue #25) and resolve conflicts

- [x] Resolve `ChoicePromptParser.cs` confirmation-regex conflict by adopting main's line-anchored `\A...to\b` pattern (issue #45), compatible with this branch's question-line scoping fix (issue #33).
- [x] Resolve `ChatToolWindowContent.xaml` action-row conflict by dropping this branch's superseded `Grid.Row="1"` DockPanel (would have collided with the slash-command `ItemsControl` already at `Grid.Row="1"`) and keeping main's `Grid.Row="3"` accessibility live region; the richer `Grid.Row="5"` action row already covers this branch's Attach/Mode/Model/Experimental API controls.
- [x] Resolve `ViewModelTests.cs` and `doc/implementation.md` conflicts (pure additive union with main).
- [x] Validate: solution builds with 0 warnings/0 errors; 95 Core tests and 268 UI tests pass.
- Ref: PR #31, issue #25.

## 2026-08-11: Complete skill catalog and persistent cache (Issue #140, ADR-010)

- [x] Add ADR-010 and synchronize the repository design, plan, task, and English/Japanese slash-command specifications. ADR-010 supersedes only ADR-009's twenty-skill presentation cap and volatile-cache-only assumption.
- [x] Remove the UI `.Take(20)` path and render every distinct Worker-accepted skill identity, including disabled rows, while retaining the Worker safety cap of 200 and a distinct `IsTruncated` state.
- [x] Add a Worker-owned, versioned, per-workspace persistent stale-while-revalidate snapshot alongside the existing 60-second memory cache. Return cached rows as stale and non-selectable, single-flight the live refresh, and publish only the newest generation.
- [x] Implement bounded cache storage under `%LOCALAPPDATA%\Kkamegawa.CodexForVisualStudio\skill-catalog\v1`: at most 200 skills, 4 MiB per workspace, a 24-hour hard expiry, 64 MiB total, atomic replacement, LRU cleanup, bounded cross-process locking, and fail-open-to-live handling for corrupt or unavailable cache files.
- [x] Exclude `defaultPrompt`, dependency values, icon source paths, raw app-server JSON, and Remote UI selection IDs from persistence. Revalidate all loaded fields and keep raw paths outside Remote UI data members.
- [x] Preserve live `skills/list` as the catalog system of record. A `turn/start` must bypass memory and disk snapshots, force reload, require an enabled exact `Name + Scope + Path`, and retain the pending chip on refresh or validation failure.
- [x] Add Core/UI/file-store coverage for 0/1/20/21/200/201 entries, full keyboard/UI Automation reachability, stale-to-fresh replacement, empty/unsupported/failed/truncated states, workspace isolation, corrupt/expired/oversize files, generation races, concurrent instances, cleanup, and force-reload invocation safety.
- [ ] Update Issue #140 and both Wiki languages with the approved ADR-010 amendment. After implementation and validation, update `doc/implementation.md`, rerun Debug/Release and full tests, and replace all VSIX/DLL/embedded-XAML/deployed-artifact evidence.

## 2026-08-11: Unified slash menu and structured skill invocation (Issue #140)

This section records the original ADR-009 implementation. ADR-010 supersedes its skill presentation
cap and cache durability decisions without rewriting the completed history below.

- [x] Update Issue #140 and the English/Japanese Wiki plan with the reviewed v15 contract, busy-state, candidate limits, identity validation, metadata boundaries, and icon spike gate.
- [x] Add ADR-009. ADR-008 remains authoritative for capability probing, flattened catalogs, complete identity, and missing-data tolerance; only explicitly admitted metadata fields are superseded.
- [x] Raise the Worker contract to v15 with `SkillInvocationInfo`, metadata DTOs, skills invalidation observer, 60-second `TimeProvider` cache, generation guard, and exact enabled-skill revalidation before `turn/start`.
- [x] Add one unified virtualized slash list with built-in rows, skill rows, scope labels, loading/unsupported/empty/truncated states, stable ranking, and non-selectable state rows.
- [x] Add one independent pending skill chip. It replaces the previous chip, clears only the slash query, permits text-free Ready turns, blocks pending send/steer while Busy, and clears only after successful matching `turn/start`.
- [x] Bound and sanitize brand color, default prompt preview, and dependency badges. Keep default prompt insertion explicit and non-sending; keep icon data behind the fixed-glyph spike gate.
- [ ] Add final Remote UI screenshot and Experimental Instance hash verification after the icon spike is accepted.
- [x] Complete Core/UI regression coverage for cache TTL/generation, metadata fallback, ranking/collisions, chip lifecycle, and structured input serialization.

## 2026-07-21: Stabilize intermittent CI build failures (issue #110)

- [x] Replace the fixed `Task.Delay(250)` in `StreamingBufferTests.cs` (3 tests) with a poll-until-condition-or-timeout wait, removing the race against the `StreamingBuffer`'s 75ms flush timer.
- [x] Validate: solution builds with 0 warnings/0 errors (Release); `StreamingBufferTests` pass 8/8 consecutive local runs; 95 Core tests and 268 UI tests pass.
- [ ] Add inline PowerShell retry (max 3 attempts) around the `Test core` / `Test UI` steps in `.github/workflows/ci.yml` — deferred: `Edit(.github/workflows/**)` is denied by this environment's permission settings, so the change is provided as a diff for manual application instead of being committed by the agent.
- Ref: issue #110.

## 2026-07-20: PR #89 review and merge validation

- [x] Confirm that the PR branch already contains the current `main` commit without conflicts.
- [x] Re-base plain text inputs on the Visual Studio TextBox style so slash-command arguments keep a themed foreground/background pair.
- [x] Preserve hidden default model metadata when only the top-level default identifier is reported.
- [x] Make the reasoning override test independent from persisted user settings.
- [x] Validate the integrated Release outputs with 95 Core tests and 244 UI tests passing.

## 2026-07-20: Reasoning and service-tier pickers (#85, #86, #93-#98)

- [x] Upgrade the Extension/Worker contract to version 13 with effort and service-tier presence flags.
- [x] Preserve hidden default model capabilities separately from the visible catalog.
- [x] Track effective turn settings across thread lifecycle and settings updates.
- [x] Add sanitized, model-aware persistent Reasoning and Speed pickers to Remote UI.
- [x] Make `/reasoning` and `/fast` thread-scoped, canonical, success-consumed, and sticky-restoring.
- [x] Update the Fake app-server and add Core/UI regression coverage.

---

## Phase 0: リポジトリ準備・PoC

### 0.1 公開リポジトリ初期化
- [x] `.gitignore`（Visual Studio / .NET 用）を追加
- [x] `LICENSE`（MIT 等）を追加
- [x] `README.md`（概要・前提条件・ビルド手順の雛形）を追加
- [x] `.editorconfig`（UTF-8 BOM、CRLF、C# 規約）を追加
- [x] `.github/copilot-instructions.md`（publisher 名一貫性、英語ソース等）を追加

### 0.2 apm セットアップ
- [x] apm CLI をインストール（macOS では `uv tool install apm-cli`）
- [x] `apm marketplace add github/awesome-copilot`
- [x] `apm.yml` を作成し `tfsugjp/skills/.github/agents/visual-studio-extension.agent.md` を宣言
- [x] GitHub Copilot / Claude / Codex 向け target を設定し、必要最小限の agent だけを展開
- [x] `apm install` 実行、`apm.lock.yaml` を生成・コミット
- [x] `apm-policy.yml` を追加（トランジティブ MCP / Unicode ガバナンス）
- [x] `apm audit --ci --policy apm-policy.yml` で lockfile・allowlist・drift を検証

### 0.3 codex app-server 疎通 PoC
- [x] ローカルに `codex` CLI が存在することを確認（`codex --version`）
- [x] `codex app-server generate-json-schema --out ./schemas` でスキーマ取得
- [x] 最小 C# コンソールで `codex app-server` を spawn → `initialize`/`initialized`/`thread/start`/`turn/start` 往復を確認
- [x] VisualStudio.Extensibility の **.NET 8** 実機対応範囲を検証し、機能ギャップを記録

**完了条件**: 公開リポジトリが初期化され、apm でエージェントが導入でき、C# から app-server と最小往復ができる。

---

## Phase 1: プロトコル基盤（AppServerClient）

### 1.1 プロセス管理
- [x] `CodexProcessHost`: `codex app-server`（stdio）を起動/終了、再起動、終了コード監視
- [x] codex 実行パス解決（PATH / 設定で上書き可能）
- [x] stderr をログへ転送
- [x] `ProcessStartInfo` は `UseShellExecute=false`、引数配列、固定 working directory、最小環境変数で構成
- [x] stderr / exit code / crash reason を `SecretRedactor` 経由で VS ActivityLog に記録（OutputChannel 経由）
- [x] app-server 終了時に pending RPC と active turn を fail fast し、UI をブロックしない

### 1.2 JSON-RPC レイヤ
- [x] `JsonRpcMessage` 型（request/response/notification、`jsonrpc` ヘッダはワイヤ上省略）
- [x] stdin へ改行区切り JSON 書き込み（JSONL）
- [x] stdout 行単位読み取り → `id` 対応の `result`/`error` を `TaskCompletionSource` に解決
- [x] `id` なし通知を購読者へディスパッチ（`IObservable` / event）
- [x] WebSocket 過負荷エラー（`-32001`）等のリトライ方針（将来 WS 用に抽象化）
- [x] stdout reader / JSON parser / response resolver / notification dispatcher を `Channel<T>` で分離
- [x] request timeout、cancellation、orphan `TaskCompletionSource` cleanup を実装
- [x] 1 行あたりの最大 JSON サイズと malformed JSON 時の復旧方針を定義
- [x] WebSocket は既定無効。使用時は loopback + capability token / signed bearer token を必須化

### 1.3 ライフサイクル
- [x] `InitializeAsync`（`clientInfo.name` = `codex_visual_studio`、`optOutNotificationMethods` 対応）
- [x] `experimentalApi` opt-in をオプション化
- [x] `ThreadStartAsync` / `ThreadResumeAsync` / `ThreadForkAsync`
- [x] `TurnStartAsync`（text/image/localImage 入力、model/effort/sandbox オーバーライド）
- [x] 通知 → ドメインイベント変換（`turn/*`, `item/*`）

### 1.4 型生成
- [x] `generate-json-schema` 出力から C# DTO を生成 or 手書き（バージョン整合チェック）
- [x] `SchemaVersionGuard` で実行中 app-server とクライアント DTO の互換性を起動時に検証（`InitializeAsync` で `serverInfo.version` を確認）
- [x] 未知の method / notification / enum 値はクラッシュせずログ記録し、可能なら degraded mode で継続

### 1.5 信頼境界・安全性
- [x] `ApprovalPolicyEngine` を実装し、command/file/network/oauth/MCP 要求を統一判定
- [x] risk category（`read-only` / `workspace-write` / `workspace-outside` / `network` / `destructive` / `credential/oauth`）を定義
- [x] `PathAccessPolicy` で full path、symlink、relative path、case-insensitive 比較を正規化
- [x] workspace 外書き込み、破壊的コマンド、資格情報らしき文字列を検出
- [x] 承認決定を session/thread/turn 単位でスコープ管理し、`acceptForSession` の有効範囲を監査可能にする
- [x] `SecretRedactor` で token、connection string、private key、OAuth credential を表示/保存前にマスク
- [x] `AuditLogService` で承認要求・決定・拒否・policy block を VS ActivityLog に記録（OutputChannel 経由で `WorkerBridge` / `ChatViewModel` に実装）

### 1.6 ストリーミング性能
- [x] `StreamingBuffer` を実装し、delta を 50-100ms 程度でバッチ化
- [x] command output / diff / reasoning summary にメモリ上限と truncation 表示を導入
- [x] 長い command output は折りたたみ、リングバッファ、または一時ログファイル退避に切り替える
- [x] notification burst 時に UI thread へ直接連続 dispatch しないことをテストで確認

**完了条件**: `AppServerClient` で thread/turn を開始し、ストリーミング通知をイベントとして受け取れる。app-server 終了・大量 delta・危険操作要求でも Visual Studio が固まらず、承認ポリシーが一元的に適用される。

---

## Phase 2: チャット UI（MVP）

### 2.1 拡張プロジェクト雛形

> **アーキテクチャ変更（Session 2 実施済み）**: 当初の「in-proc Package + out-of-proc Worker」構成から
> `Microsoft.VisualStudio.Extensibility` SDK による完全 OOP 構成に移行した（`design.md` 参照）。

- [x] OOP Extension プロジェクト（`Codex.VisualStudio.Extension`、net8.0-windows10.0.22621.0）を作成
  - `Microsoft.VisualStudio.Extensibility` SDK を使用
  - `CodexExtension : Extension`、`ShowCodexWindowCommand : Command`、`CodexToolWindow : ToolWindow`
  - `RemoteUserControl`（`ChatToolWindowContent` + `ChatToolWindowContent.xaml`）による Remote UI
- [x] in-proc Package（`Codex.VisualStudio.Package`、net472）を将来の差分ビュー用プレースホルダとして維持
- [x] ビルド設定（Central Package Management、arm64 マニフェスト、experimental instance デプロイガード）を整備
- [x] 拡張メタデータ（拡張名・publisher・VSIX ID、`ExtensionConfiguration.Metadata`）を設定
- [ ] DI コンテナで `AppServerClient` / `CodexSessionService` を登録

### 2.2 ツールウィンドウ
- [x] チャットツールウィンドウ（Remote UI / WPF）を実装
  - XAML は `EmbeddedResource`（`<Page>` でなく生 XML）として埋め込み — `EnvironmentColors` 等 VS 固有型をランタイムで解決するため
- [x] テーマ対応（`EnvironmentColors` / `VsResourceKeys`、色ハードコード禁止）
- [x] MVVM 構成（ViewModel / async コマンド / CancellationToken 対応）

### 2.3 ストリーミング表示
- [x] `item/agentMessage/delta` のバッチ追記（`StreamingBuffer` 経由）
- [x] `item/reasoning/summaryTextDelta` の折りたたみ表示（長文上限あり）
- [x] `commandExecution` 実行ログ（`item/commandExecution/outputDelta`、仮想化/折りたたみ/上限あり）
- [x] `fileChange` 差分プレビュー（`turn/diff/updated`、巨大 diff は折りたたみ）
- [x] `turn/plan/updated` の計画ステップ表示（状態更新でレイアウトが跳ねない）
- [x] `turn/completed` / `error` のステータス表示
- [x] 順序付きリスト（`1.` 番号保持）・ネストリスト（深さ別インデント、2 段でキャップ）のブロック描画 (#25)
- [x] トランスクリプトの `VirtualizingPanel.ScrollUnit=Pixel`（可変高アイテムのスクロール跳ね防止） (#25)

### 2.4 承認ハンドリング
- [x] `item/commandExecution/requestApproval` → `ApprovalPolicyEngine` 判定付き承認 UI（accept/acceptForSession/decline/cancel）
- [x] `item/fileChange/requestApproval` → path 正規化と workspace 境界判定付き承認 UI
- [x] `networkApprovalContext` 用のネットワーク承認 UI（host、port、protocol、session scope を表示）
- [x] risk category、承認スコープ、有効期限、policy block 理由を UI に表示
- [x] 承認対象の command/file/network 内容を `SecretRedactor` 経由で表示
- [x] `serverRequest/resolved` の整合処理
- [x] 承認/選択の解決後にカードを消し、結果のみの 1 行（"Accepted — <対象>" / "Selected — <選択肢>"）をトランスクリプトへ表示（Copilot Chat 準拠） (#25)

### 2.5 操作
- [x] 送信 / 中断（`turn/interrupt`）/ 追記（`turn/steer`）ボタン
- [x] コンポーザーの Ctrl+Enter で送信（`SendCommand`、Enter 単独は改行を維持）(#5)
- [x] 会話履歴一覧（`thread/list`）と再開（`thread/resume`）
- [x] app-server 未起動/クラッシュ/非互換時の degraded UI と再起動導線
- [x] `account/read` によるログイン状態表示と `account/login/start` による ChatGPT ブラウザ認証導線
- [x] UI thread ブロック、過剰メモリ使用、長大出力表示の回帰テスト

**完了条件**: GitHub Copilot 風チャット UI で Codex と対話でき、承認・中断・差分表示が機能する。

---

## Phase 3: スラッシュコマンド / スキル

### 3.1 スラッシュコマンドルーター
- [x] 入力先頭 `/` を検出してコマンドへルーティング（GitHub Issue #46）
- [x] `/review`（`review/start`: uncommittedChanges / baseBranch / commit / custom）
- [x] `/compact`（`thread/compact/start`、専用compaction event表示）
- [x] `/goal`（`thread/goal/set` / `get` / `clear`、専用goal event）
- [x] Codex IDEコマンドの許可リスト、非対応コマンド非表示、`//`エスケープ
- [x] コマンド補完 UI（入力時サジェスト、コマンドチップ、固定引数）
- [x] 実行中のスレッド別FIFOキュー、設定置換、切断・再起動・スレッド消失時取消
- [x] Worker契約v8と型付きcompact/review/fork/goal/MCP/feedback/rate-limit RPC
- [x] `/ide-context`、`/init`、`/status`のVisual Studio内処理
- [x] レビュー指摘対応: 次ターン設定の消費、キュードレイン網羅（失敗後継続・選択スレッド・セッションキュー）、compaction完了時のReady復帰、`/fork`後の履歴復元、`/model`大文字小文字非区別、`/goal show`エイリアス、候補の編集距離閾値（GitHub Issue #51、sub-issues #52-#56）
- [x] Remove the stale Experimental Instance registration, centralize extension identity diagnostics, and add slash-command display and packaging regression coverage (GitHub Issue #51, sub-issue #58)
  - The former identity has zero remaining Experimental Instance metadata or deployment hits; the current identity remains registered.
  - Slash-command normal, hover, and selection states use paired Visual Studio theme resources without reduced text opacity, preserving contrast across themes.
  - Worker diagnostics cancellation, process teardown, and output shutdown are serialized and awaited to prevent exceptions when a debugging session ends.
  - Debug solution build completed with zero warnings and zero errors; Core tests passed 70/70 and UI tests passed 171/171 with `--no-build`.
  - The VSIX manifest, packaged assembly, embedded Remote UI XAML, and SDK-managed Experimental deployment were inspected; packaged, build, and deployed assembly hashes matched.

### 3.2 スキル
- [x] `skills/list`（`cwds` スコープ、`forceReload`）でスキル一覧取得（60秒memory cache + invalidation）
- [x] 統合Slashメニューの独立チップ + `skill` 入力アイテムでスキル明示呼び出し
- [ ] `skills/config/write` で有効/無効切替
- [x] `skills/changed` 通知で一覧を再取得（invalidation）
- [ ] ADR-010に従い、全件仮想化表示とWorker永続stale-while-revalidate cacheを実装

### 3.3 apm との連携（スキル/プラグイン導入）
- [ ] awesome-copilot から必要スキル/プラグイン/エージェントを `apm install` で導入する手順をドキュメント化
- [ ] 導入済み資産が codex の `skills/list` / `plugin/list` に反映されることを確認
- [ ] `apm.lock.yaml` 固定、marketplace allowlist、未知 plugin/MCP の既定無効化をドキュメント化
- [ ] `apm audit` で Unicode spoofing、transitive MCP、未固定参照を検出する運用を定義

**完了条件**: 主要スラッシュコマンドが UI から実行でき、スキル呼び出しと apm 管理が機能する。

---

## Phase 4: 拡張機能・統合

### 4.1 モデル / 努力度
- [x] `model/list`（`includeHidden`）でモデルピッカー UI（`ChatViewModel.PopulateModelsAsync`、起動時 1 回ロード）
- [x] Load the startup model catalog before Remote UI account synchronization can block initialization (#39)
- [x] Add bounded model discovery diagnostics across the extension, Worker RPC, and app-server request boundaries (#39)
- [ ] モデル一覧の明示的な再取得（refresh）コマンド
- [x] スラッシュコマンドのreasoning effort、personality、service tier選択にモデル能力を反映（GitHub Issue #46）

### 4.2 インライン補完（任意）
- [ ] エディタ内ゴーストテキスト補完プロバイダ（in-proc が必要なら .NET Framework 4.7.2 フォールバック）
- [ ] 補完要求の debounce、キャンセル、active document 変更時の stale response 破棄
- [ ] 送信する editor context のサイズ上限と秘密情報 redaction

### 4.3 MCP / アプリ（コネクタ）
- [x] `/mcp`から`mcpServerStatus/list`でMCPサーバー状態表示（GitHub Issue #46）
- [ ] `mcpServer/oauth/login`（OAuth、`mcpServer/oauthLogin/completed`）
- [ ] `app/list` でアプリ一覧、`$<app-slug>` mention 入力（キャッシュ + invalidation）
- [ ] OAuth は PKCE / MSAL public client（client secret を拡張に埋め込まない）
- [ ] MCP tool call と OAuth login は `ApprovalPolicyEngine` と managed policy の対象にする
- [ ] token は OS/VS の安全な資格情報ストアを使い、ログ・設定ファイルに保存しない

### 4.4 設定 UI（新 Unified Settings）
- [ ] codex 実行パス、既定モデル、サンドボックス/承認ポリシー、ローカライズ等
- [ ] `config/read` / `config/value/write` / `config/batchWrite` で codex 設定連携
- [ ] managed policy を読み込み、ユーザー設定より強い制約として自動承認・non-loopback transport・未承認 marketplace・MCP/OAuth を制御
- [ ] 設定変更時に app-server restart が必要な項目と即時反映項目を明示

### 4.5 承認モードピッカー（GitHub Issue #75）

ChatGPT デスクトップと同等の承認方法選択 UI。レビュー済みの wire マッピングと設計詳細は #75 を参照。

- [x] Sub-issue A (#76): 組み込みモード（Ask for approval / Approve on my behalf / Full access / Custom (config.toml)）を、表示名と安定 ID を分離した Remote UI DTO で追加する。Agent モード時のみ有効にし、設定ストアを注入可能にして永続化する。`turn/start` には手動承認=`on-request` + `user` + `workspaceWrite`、代理承認=`on-request` + `auto_review` + `workspaceWrite`、Full access=`never` + `user` + `dangerFullAccess` を送る
- [x] Sub-issue B (#77): 手書き TOML 解析は行わず、対応する app-server の `permissionProfile/list`（`cwd`、ページング）で `[permissions.<id>]` を取得し、実験 API と runtime capability が利用できる場合だけ turn の `permissions` override で選択する。未対応時はプロファイル項目を表示せず組み込みモードを継続する
- [x] Sub-issue C (#78): `/permissions` を正式名、`/approve` を互換エイリアスとして実装し、`/status`、候補表示、`doc/slash-commands*.md`・`doc/design.md`・`doc/implementation.md` を更新する
- [x] Full access は Codex の sandbox と承認プロンプトを無効化し、Worker のポリシーは app-server が承認要求を送った場合だけ評価されることを、確認 UI・ToolTip・Automation HelpText・ドキュメントで正確に警告する
- [x] 保存する「希望する既定値」と thread start/resume/fork response および `thread/settings/updated` から得る「実効状態」を分離し、`/status` で両者の差を表示する。Full access は再起動後に無確認で復元しない
- [x] `turn/start` override は後続 turn に残るため、Ask / Auto / Full / profile から Custom に切り替える場合は新規 thread の作成を確認し、null/省略を reset として扱わない
- [x] profile カタログの非同期ロード中は保存済み選択を保持し、取得成功後に限って欠落 profile を Custom へフォールバックする。RPC 一時失敗で設定を上書きしない
- [x] XAML バインド対象の option collection / selected ID / enablement に `[DataMember]` を付け、Remote UI シリアライズ、アクセシビリティ、`/status` の実効値、Fake/実 app-server の wire 値を回帰テストする

**完了条件**: モデル選択・承認モードピッカー・MCP/アプリ・設定 UI が動作し、必要に応じインライン補完を提供できる。

---

## Phase 5: パッケージング / 品質

### 5.1 ローカライズ
- [ ] 英語ソース + 日本語リソース（英語フォールバック）

### 5.2 パッケージング検証
- [ ] VSIX 内容物の検証（出力ディレクトリではなく VSIX 実体）
- [ ] 依存 DLL が各コンポーネント横に配置されることを確認
- [ ] Experimental Instance での読み込み検証（`ActivityLog.xml` 活用）
- [ ] 決定論的パッケージング（その場限りの登録ハック排除）

### 5.3 CI / 再現性
- [ ] ビルド/テスト CI（GitHub Actions）
- [ ] `microsoft/apm-action` で apm 資産の再現性を CI に組み込み
- [ ] `apm audit` をコンテンツセキュリティチェックとして実行
- [ ] lockfile drift、未知 marketplace、未固定 plugin/skill 参照を CI で失敗させる
- [ ] unit test: JSON-RPC timeout/cancel/crash、policy 判定、path 正規化、secret redaction
- [ ] UI/perf test: 大量 delta、巨大 command output、巨大 diff で UI が固まらないことを検証

### 5.4 ドキュメント
- [ ] README に前提（ローカル codex CLI / apm）・セットアップ・OAuth アプリ登録手順
- [ ] アーキテクチャ図・プロトコルマッピング・トラブルシューティング
- [ ] セキュリティモデル（承認カテゴリ、managed policy、ログ redaction、transport 制約）を記載
- [ ] 性能モデル（streaming buffer、出力上限、キャッシュ/invalidation、既知の制限）を記載

**完了条件**: VSIX が検証済みで配布可能、CI と apm 統合で再現性が担保され、ドキュメントが整備される。

---

## 横断タスク（全フェーズ）

- [ ] 英語ソースコード・コメント、UTF-8 BOM・CRLF を維持
- [ ] async-first / CancellationToken 対応
- [ ] 認証・設定・拡張アクションのサービス抽象化
- [ ] 破壊的操作は必ず承認フローを経由
- [ ] `codex app-server` のバージョン差をスキーマ生成で検証
- [ ] すべての外部入力（app-server 通知、command output、diff、apm metadata、MCP/app metadata）を untrusted として扱う
- [ ] UI に表示する動的文字列は markdown/HTML/ANSI escape の扱いを明確にし、意図しないリンク・装飾・制御文字を無害化
- [ ] long-running operation は CancellationToken、timeout、progress/error reporting を持つ
- [ ] telemetry/logging は opt-in 方針、redaction、保存期間、管理者ポリシーを明確にする

---

## Work log

### 2026-07-20: Implemented bounded collapsible command output (issue #80)

Implemented issue #80 and sub-issues #81, #82, and #83. Sanitized command deltas now accumulate
in a non-serialized extension buffer capped at 2 MiB of characters. Output remains inline through
three logical lines and 4,096 characters, then starts collapsed with only that bounded preview
published to Remote UI. Hidden streaming deltas no longer republish the accumulated full text.

The transcript uses a standard WPF Expander with TwoWay state, native keyboard/UI Automation
behavior, Visual Studio dynamic theme resources, non-wrapping monospace text, and horizontal
scrolling. CRLF split across deltas is counted once, truncated output avoids unverified total-line
claims, and no third-party control or package was added. ADR-003 records the projection boundary.

The expanded header now retains its normal themed surface instead of remaining in the pressed
state. Hover and pressed foregrounds can override the inherited normal foreground, so every state
keeps a matching Visual Studio foreground/background pair. Non-truncated items also publish an
empty truncation notice across Remote UI.

- Validation: Release solution build completed with zero warnings and zero errors.
- Tests: Core tests passed 95/95 with `--no-build`.
- Tests: UI tests passed 267 with one symlink test skipped when the Windows test process lacked
  symlink privilege.

### 2026-07-20: Implemented empty SLNX-only scaffolding (issue #88)

Implemented issue #88 and sub-issues #102, #103, and #104. The empty-workspace prompt now
offers a root-level empty solution that contains no implicit project or source layout. The SLNX
file uses the sanitized workspace name, exact empty-solution XML, UTF-8 BOM, and CRLF, and the
existing non-overwrite and file-based app behaviors remain intact. ADR-006 records the decision.

- Validation: Release solution build completed with zero warnings and zero errors.
- Tests: eight focused scaffold tests are included; Core tests passed 95/95 and UI tests passed
  251 with one symlink test skipped when the Windows test process lacked symlink privilege.
- Compatibility: generated SLNX files passed XML parsing and `dotnet sln ... list` validation.

### 2026-07-20: Implemented usage presentation and freshness (issue #87)

Implemented issue #87 and sub-issues #99, #100, and #101. The Worker now preserves missing usage
percentages, while the extension presents clamped remaining limits, known window labels, Unix reset
times, and sanitized credits in both the popup and `/status`. Signed-in connection generations fetch
once; a 60-second popup TTL, monotonic push versions, and lifecycle invalidation prevent stale reads.
Transient refresh failures preserve the last-good snapshot and remain retryable. The themed Usage
popup is mutually exclusive with History, binds Escape at both host and popup levels, and opens only
compile-time approved destinations through an exact allowlist. ADR-005 records the freshness and
Remote UI focus contracts.

- Validation: project-scoped Release builds completed with zero warnings and zero errors. Core and UI
  tests passed with `--no-build`, covering parser, presentation, freshness, read/push races,
  lifecycle invalidation, links, and embedded XAML structure.

### 2026-07-20: Implemented the approval mode picker (issue #75)

Implemented issue #75 and sub-issues #76, #77, and #78. The Agent composer now exposes
stable built-in approval modes and capability-gated permission profiles, while Chat keeps
the exact read-only tuple. Contract version 12 carries the approval reviewer, mutually
exclusive permission-profile selection, and app-server-reported effective thread state.
Full access and Custom transitions use explicit confirmation, saved profile selections
survive asynchronous discovery failures, and `/permissions` plus `/approve` share the same
safe selection path.

- Validation: Release UI build completed with zero warnings and zero errors.
- Tests: Core tests passed 89/89 and UI tests passed 206/206 with `--no-build`.
- Packaging: the VSIX contains the Worker and both matching Contracts assemblies; packaged
  binaries match their Release outputs and the approval picker XAML remains a raw embedded
  `DataTemplate` resource.

### 2026-07-19: Addressed attachment and presentation review feedback (PR #74)

Disposed completed file-suggestion refresh cancellation sources without racing newer
refreshes, made temporary workspace cleanup reliable when tests fail, and restored exact
cardinality checks for slash-command key bindings so duplicate bindings are detected.

### 2026-07-19: Improved chat author label contrast (issue #73)

Set the transcript author label foreground directly to the Visual Studio tool-window text
theme resource and restored full opacity. This keeps the `You` and `Codex` labels paired
with the existing tool-window card background across light, dark, and High Contrast themes,
including live theme changes in the Remote UI host.

### 2026-07-19: Implemented file attachment support (issue #67)

Implemented the approved file attachment plan with SDK-backed multi-file selection,
removable attachment chips, workspace file suggestions triggered by `#`, and typed
`mention`/`localImage` turn inputs. Explicit selections are validated at both process
boundaries, capped and de-duplicated, while steering remains text-only and preserves
attachments for the next turn. ADR-001 records the Remote UI constraints and trust-boundary
decisions.

### 2026-07-18: Verified and closed slash command review findings (issue #51)

All fixes for issue #51 and its sub-issues (#52, #53, #54, #55, #56, #58) had already been
implemented on the `fix/51-slash-command-review-findings` branch and merged to `main` via
PR #60 (squash commit 2b005c6), but the issues remained open. Verified each fix against
current `main` and closed every issue with an evidence comment.

- Verification: Release build with 0 warnings (`TreatWarningsAsErrors=true`); full test
  suite passed without rebuilding (Core.Tests 70/70, Ui.Tests 171/171), including the
  regression tests named in each sub-issue.
- Closed: #52 (next-turn settings consumption), #53 (queue drain gaps), #54 (Ready state
  after compaction), #55 (/fork history load), #56 (model matching / goal alias /
  suggestion threshold), #58 (stale Experimental deployment), and parent #51.

### 2026-07-18: Displayed the connected Codex version (issue #61)

Implemented issue #61 and sub-issues #62, #63, and #64. The Worker now reads a
bounded, validated version from the app-server initialize user agent, carries it
through contract version 9, and clears stale values outside connected states.
The Remote UI header displays the sanitized value as `Ready · Codex <version>`
and preserves it for busy and approval states with narrow-width truncation and
one accessible live-region announcement.

- Validation: Release build completed with 0 warnings and 0 errors.
- Tests: Core.Tests 75/75 and Ui.Tests 179/179 passed from the Release build.
- Documentation: implementation notes, worker contract notes, the security
  policy, and the approved Wiki plan were updated.

### 2026-07-20: Release readiness — docs, VSIX identity, and CI (issue #105)

Prepared the first Marketplace-bound release. Rewrote `README.md` for end users
(requirements, setup, limitations, FAQ, release flow), added `README_ja.md`, moved the
VSIX identity to `relaycodexforvs.KazushiKamegawa.<GUID>`, bundled the English
license and the extension icon into the VSIX, and made the VSIX version follow the git
tag through the generated assembly version.

- Issues: #105 (parent), #106 (README), #107 (VSIX identity and bundled assets),
  #108 (CI and release workflows).
- Documented limitations: Codex CLI older than the verified 0.145.0 is unsupported,
  multiple Codex installations can launch an older build (`CODEX_PATH` pins it), and npm
  installs are known to misbehave so winget is recommended.
- Validation: Release build with 0 warnings; Core.Tests 95/95 and Ui.Tests 268/268 passed.
  A build with `-p:Version=1.2.3.4` produced a VSIX whose `Identity Version` was `1.2.3.4`.
- Decision record: `doc/adr.md` ADR-007.

### 2026-07-20: Fixed a dangling-symlink write bypass found by CI (PR #109)

The GitHub-hosted Windows CI runner has symlink-creation privilege that local
development machines typically lack, so `CreateEmptySolution_DoesNotFollowDanglingSolutionSymlink`
had always been skipped locally and never actually exercised. On CI it failed for real:
`ProjectScaffolder.WriteFileIfMissing` opened the target path with
`FileMode.CreateNew` without first checking for an existing leaf entry, and Windows
transparently follows a dangling symbolic link for that open mode, so scaffolding could
write a new file at the link's target instead of leaving the existing link alone.
Added an upfront `PathEntryExists` check before the open.

- Validation: Release build 0 warnings; Ui.Tests 268/268 passed locally (the symlink
  test itself still reports Inconclusive/skipped locally, lacking the OS privilege).

### 2026-08-10: Restored selected-surface foreground contrast (issue #137)

Paired the active slash-command chip background with the Visual Studio selected glyph
foreground and generalized the selected-chip icon style for both attachment removal and
slash-command clearing. Fixed slash-command option labels and thread-history text now inherit
their owning selectable control's state foreground without an implicit `TextBlock` foreground
overriding it. Structural regression coverage verifies the exact selected, hover, and pressed
theme-resource pairs and both inheritance paths.

- Validation: focused UI test compilation was blocked before source compilation because the
  sandbox denied access to the local Windows SDK discovery directory.
- Formatting: modified XAML, C#, and Markdown files retain UTF-8 BOM and CRLF line endings.

### 2026-08-12: Refresh usage after conversation turn completion

Added the approved turn-completion usage refresh. The Extension now forces the existing
`worker/account/rateLimits` read after every `TurnCompleted` event, after the transcript projection
has finished. `TurnCompleted` covers turns the app-server reports as interrupted (it still arrives
as `turn/completed`); a transport-level failure instead reports `Degraded`, under which no forced
read is attempted (see the ADR-005 amendment). Existing connection-generation, TTL, push-version,
cancellation, and last-good-snapshot behavior remain unchanged; no Worker, RPC contract, XAML, or
package changes are required.

- Tests: added UI regression coverage for TTL-bypassing refresh, unavailable-account no-op behavior,
  and retry after a failed post-turn read.
- Validation: CI (`ci.yml`, commit `f04cfd0`) built the solution in Release with zero warnings and
  ran the full `Codex.VisualStudio.Core.Tests` and `Codex.VisualStudio.Ui.Tests` suites, not only the
  focused usage/turn subset reported at design time. Result: `build` check SUCCESS. The Visual Studio
  Experimental Instance check (real turn completion, header/popup/updated-time sync) remains to be
  run interactively and is tracked as its own sub-issue rather than closed by this entry.
- Tracking: no parent/sub-issue set was created before this branch was pushed, so the branch name
  omits an issue number (`codex/feature-refresh-usage-after-turn` instead of
  `codex/feature-<parent-issue>-refresh-usage-after-turn` per the original plan). A parent issue and
  sub-issues were opened retroactively and linked from PR #142; the branch itself was not renamed to
  avoid disrupting the open PR.

### 2026-08-12: Also refresh usage after context compaction

Code review of PR #142 found that `/compact` consumes model calls but does not always raise
`TurnCompleted` — the app-server may report completion only through `context/compacted`
(`WorkerRpcService.PublishContextCompactedAsync` already special-cases this for `Ready` recovery).
`ChatViewModel.OnContextCompactedAsync` now also forces a `worker/account/rateLimits` read when
`IsCompleted` is true, using the same post-projection ordering and `force: true` gate as the
turn-completion path. In-progress compaction events remain a no-op.

- Tests: added `ChatViewModel_ContextCompacted_ForcesUsageRefreshWithinTtl` and
  `ChatViewModel_ContextCompacted_InProgressDoesNotRefreshUsage`.
- Validation: `dotnet build CodexForVisualStudio.slnx -c Release` — 0 warnings, 0 errors. Full suite
  run locally: `Codex.VisualStudio.Core.Tests` 113/113, `Codex.VisualStudio.Ui.Tests` 285/285.
  Visual Studio Experimental Instance check still pending (tracked in the sub-issue above).

### 2026-09-22: Use the latest Codex release locally in CI ([Issue #150](https://github.com/kkamegawa/vsextensionforcodex/issues/150))

Replaced the remaining inline release download logic with `scripts/install-codex.ps1`.
Schema generation continues to use the manifest-pinned 0.154.0 and 0.155.1 Windows x64
assets and their SHA-256 values. The build and release jobs additionally download the
latest stable Windows x64 asset into the runner-local temporary directory, verify the
published digest, run `--version`, and pass the resulting path through `CODEX_PATH`.
This keeps the protocol contract reproducible while ensuring every executable CI path
uses a locally downloaded standalone Codex binary rather than winget.

### 2026-09-28: Fix version selection, Worker startup, and account refresh in the ARM64 Experimental Instance ([Issue #158](https://github.com/kkamegawa/vsextensionforcodex/issues/158))

- [x] Launch the packaged Worker DLL through the `dotnet.exe` beside the Extension's active
  .NET runtime, with the existing Worker apphost as a fallback when that host is absent.
- [x] Add a regression test for selecting the runtime host and preserving a Worker DLL path
  containing spaces as one process argument.
- [x] Dispatch JSONL notifications and server requests through a bounded ordered pump while
  resolving responses immediately; add a regression test for a notification awaiting `account/read`.
- [x] Verify UI tests (289 passed, one skipped), a zero-warning Release extension build,
  and the Worker DLL, EXE, and runtime configuration in the VSIX.
- [x] Verify Core tests (148 passed) and UI tests (289 passed, one skipped) after the JSONL fix.
- [x] Verify the WinGet Codex 0.157.1 executable initializes its app-server and returns an
  existing signed-in account from `account/read`.
- [x] Start the Release Worker DLL with the Visual Studio-bundled `dotnet.exe` and WinGet Codex
  0.157.1, then confirm `worker/connect` returns Ready and `worker/account/status` returns SignedIn.
- [x] Diagnose the reported F5 failure: the Experimental Instance loaded the globally installed
  0.2.0.0 VSIX instead of the newly deployed 0.1.0.0 VSIX with the same extension ID. The runtime
  log showed the old Worker launch path and the same hostfxr load failure.
- [x] Raise the default development version to 0.2.1 and verify the Debug VSIX manifest and
  extension assembly are 0.2.1.0. The Debug build has zero warnings and errors; the release
  workflow's explicit `-p:Version` continues to override the default.
- [x] Record the version precedence decision in `doc/adr/ADR-017-development-vsix-version.md`
  and verify the Debug UI suite (289 passed, one skipped).
- [x] Confirm F5 in the Visual Studio Experimental Instance loads the 0.2.1.0 VSIX, launches the
  Worker with `dotnet.exe`, connects to Codex 0.157.1, and reaches Ready and SignedIn. The user
  confirmed the UI result, and the 2026-09-28 07:51 diagnostic log confirms each runtime state.

### 2026-09-28: Close the JSONL connection when a pump faults ([Issue #159](https://github.com/kkamegawa/vsextensionforcodex/issues/159))

- [x] Confirm the notification/response deadlock is already fixed by #158 and covered by
  `NotificationHandler_CanAwaitRequestResponse`.
- [x] Run every `JsonLineRpcConnection` pump through a guard that closes the connection on an
  unexpected exception, and fail pending requests before canceling the lifetime so callers see
  `JsonRpcConnectionClosedException`.
- [x] Report notification handler timeouts as error events, and report an `account/read` timeout
  as Unavailable instead of leaving the account at Checking.
- [x] Add Core tests for a write pump failure, a timed-out notification handler followed by a
  later notification, and an account notification whose `account/read` times out.
- [x] Verify a zero-warning Release build of the solution, UI tests (286 passed, one skipped), and
  Core tests (133 passed). The two `CodexProcessHostTests` failures also occur on the unmodified base.

### 2026-10-01: Revise the secure remote connection design (Issue #151)

- [x] Reconcile the design review with existing transport, profile, retry, and diagnostic implementations.
- [x] Define shared endpoint validation, bounded token I/O and secret leases, profile freshness, independent root health diagnostics, startup deadlines, idle peer detection, and the exact retry allowlist in paired English/Japanese design documents.
- [x] Synchronize design.md section 12 and the paired Phase 2 plan; retain ADR-012 history and add a proposed amendment and Japanese translation.
- [x] Prepare paired Wiki plan pages and matching Home index changes for user review.
- [x] Publish the paired Wiki plans and Home index after user authorization; update Issue #151 with the design clarifications and remaining acceptance evidence.
- [x] Confirm the revised design and ADR amendment before any later implementation (design confirmed before the 2026-10-02 implementation; ADR-012 amendment accepted in [PR #161](https://github.com/kkamegawa/vsextensionforcodex/pull/161)).
- [x] Implement, build, test, inspect the VSIX, and verify the Experimental Instance display against the design acceptance criteria (see the 2026-10-02 implementation record and [PR #161](https://github.com/kkamegawa/vsextensionforcodex/pull/161)).

Design: [Secure Remote App Server Connection](secure-remote-connection-design.md) / [日本語](secure-remote-connection-design_ja.md).
The user restricted this follow-up to Issue/Wiki publication. Wiki commits `2705f9b` (publication) and `5b29eb8` (canonical page/language links) are pushed; the latter matches remote master. Issue #151 body is updated and verified; its title and open state are preserved. Both published plan pages and both Home pages render in the browser, with canonical index and language links verified. Implementation and build/UI verification remain pending.

### 2026-10-02: Implement the secure remote connection (Issue #151)

- [x] Contracts: shared endpoint, bearer-token, and token-path policies; profile fingerprint; target snapshot; typed `-32051` rejection; contract v17 with `worker/reconnect` and `worker/connection/diagnose`.
- [x] Protocol: shared-policy WebSocket admission, allowlist-owned `SendReadOnlyRequestAsync`, caller-owned invoker, 30-second keep-alive, and inbound activity sequence.
- [x] Worker: networking factory with proxy mapping and loopback pinning, bounded token reader, secret leases and redacted diagnostics, staged 45-second startup, Restart/Reconnect separation, health diagnosis, and idle watchdog.
- [x] Extension: shared validation at Save, operation gate, reconnect freshness checks, Restart local / Reconnect remote labels, and the health check rows in the connection-target flyout.
- [x] Tests: policy, token, lease, proxy/DNS, TLS/authentication/redirect, health, retry, startup, watchdog, reconnect, and view-model coverage. Release build with zero warnings; Core 274 passed (2 pre-existing failures reproduced on the base commit, 1 skipped); UI 306 passed (1 skipped); contract-surface and schema-cache checks; VSIX inspection.
- [x] Review fix: exact `localhost` tries every verified loopback address in order, so a listener on only `::1` (or only `127.0.0.1`) is reachable for the WebSocket handshake and health diagnosis.
- [x] Pinned 0.159.1 `test-schema-cache.ps1` (schema cache contract tests passed) and `smoke-app-server.ps1` (initialize succeeded), run on 2026-10-02 against the hash-verified release asset from `install-codex.ps1`.
- [x] Experimental Instance display: the maintainer confirmed the local connection-target flyout and the widened usage popup with screenshots on 2026-10-03 and accepted the remaining items (remote actions, failures, health states, themes, narrow width, keyboard focus) without recorded screenshots.
- [x] PR #161 fifth review fix: the idle watchdog uses its own activity generation, advanced after each timestamp update and captured before the expiry check, as the probe-episode baseline, so a message racing with that check restarts the idle window instead of being absorbed. Release build zero warnings; Core 281 passed (same 2 order-dependent failures, 1 skipped); watchdog tests stable over repeated runs. Tracking: [PR #161](https://github.com/kkamegawa/vsextensionforcodex/pull/161).
- [x] PR #161 sixth review fix: a `WebSocketException` raised while the parent token (caller or overall startup deadline) is canceled is preserved as cancellation; only a stage-local cancellation becomes `Timeout`. Release build zero warnings; Core 282 passed (same 2 order-dependent failures, 1 skipped). Tracking: [PR #161](https://github.com/kkamegawa/vsextensionforcodex/pull/161).
- [x] PR #161 seventh review fixes: Apply, Save, and Remove capture the row they were invoked for before waiting on the profile operation gate and act on that row (Apply persists that profile's selection under the gate before connecting); editing the checked profile's metadata clears the health result and discards an in-flight completion. Release build zero warnings; UI 308 passed (1 skipped). Tracking: [PR #161](https://github.com/kkamegawa/vsextensionforcodex/pull/161).
- [x] PR #161 eighth review fix: a selection change raises the Save and Remove `CanExecute` notifications immediately instead of only after the queued selection persistence, so Remote UI buttons stay current while a connect holds the profile operation gate. UI 309 passed (1 skipped). Tracking: [PR #161](https://github.com/kkamegawa/vsextensionforcodex/pull/161).
- [x] PR #161 ninth review fixes: an ungated connect takes the profile operation gate before the connect guard and releases it only after clearing the guard, so a queued profile action always dispatches its own connect; a failed connect to a saved remote profile keeps that remote target (generation 0), shows Reconnect remote app-server, and Restart reruns the saved-profile connect instead of a local restart. UI 312 passed (1 skipped). Tracking: [PR #161](https://github.com/kkamegawa/vsextensionforcodex/pull/161).
- [x] Confirm the ADR-012 amendment status: accepted by the maintainer on 2026-10-02 in [PR #161](https://github.com/kkamegawa/vsextensionforcodex/pull/161); both language versions record it as Accepted.
- [x] PR #161 review fixes: the connection-target label captures the applied profile under the profile operation gate; the idle watchdog measures silence from the last inbound message (activity signal on `IInboundActivitySource`); the health-check label shows the observation time; the Check health test asserts `CanExecute` notifications; design references name `ReadOnlyRetryPolicy`/`ReadOnlyRequestAllowlist`. Release build zero warnings; Core 275 passed (same 2 pre-existing failures, 1 skipped); UI 306 passed (1 skipped). Tracking: [PR #161](https://github.com/kkamegawa/vsextensionforcodex/pull/161).
- [x] PR #161 second review fixes: the idle watchdog keeps one activity baseline per probe episode and the Worker revalidates it under the transition gate before retiring the socket; positive trusted-TLS handshake (`127.0.0.1` and pinned `localhost`) and hostname-mismatch tests via a custom-root chain policy without machine trust changes. Release build zero warnings; Core 281 passed (1 skipped, with `CODEX_PATH` set to the pinned 0.159.1 CLI); UI 306 passed (1 skipped). Tracking: [PR #161](https://github.com/kkamegawa/vsextensionforcodex/pull/161).
- [x] PR #161 third review fixes: the bearer-token buffer is cleared on every exit of the read (open, final-path, read, cancellation, parse); remote close handlers are admitted under `trackedCallbacksGate` before logging and suppressed once `DisposeAsync` snapshots its callbacks, so no exception is logged after the token lease is released. Release build zero warnings; Core 279 passed (the 2 known failures are order-dependent and pass in isolation, 1 skipped); UI 306 passed (1 skipped). Tracking: [PR #161](https://github.com/kkamegawa/vsextensionforcodex/pull/161).
- [x] PR #161 fourth review fixes: the read-only retry's close handler tolerates invocation after its cancellation source is disposed; the token reader no longer pre-checks `FileInfo.Exists`, so an existing but unreadable file is `TokenFileUnreadable` and only a missing file or directory is `TokenFileMissing`. Release build zero warnings; Core 281 passed (same 2 order-dependent failures, 1 skipped); UI 306 passed (1 skipped). Tracking: [PR #161](https://github.com/kkamegawa/vsextensionforcodex/pull/161).

Implementation record: [implementation.md](implementation.md#secure-remote-app-server-connection-issue-151-2026-10-02). Tracking: [Issue #151](https://github.com/kkamegawa/vsextensionforcodex/issues/151).
## 2026-10-05: Questions, permissions, and MCP interaction (Issue #154)

- [x] Review the v19 contract, fixed CLI 0.159.1 protocol, existing implementation, and published bilingual plan; correct the contract baseline to v20 (the next available version).
- [x] Approve and publish the bilingual interaction design, ADR-015 revision, Issue #154 scope, and child issue hierarchy (#165–#168).
- [x] Add typed Worker/Extension contracts and RPCs for questions, scoped permissions, command choices, MCP elicitation, unsupported interactions, and authentication state/actions.
- [x] Add a shared owner/generation/request-scoped pending registry with validation, timeout, external-resolution, retirement, and at-most-once completion handling.
- [x] Add independent pending interaction cards and explicit response flows for questions, permissions, approvals, and supported MCP forms.
- [x] Add local Gateway OAuth status/read gating and explicit login/cancel/browser actions; restrict remote profiles to status and guidance.
- [x] Reject secret-marked input and unsupported native user-verification requests before sensitive payloads reach the UI; keep success-path capability undeclared.
- [x] Complete the Fake App Server and fixed CLI 0.159.1 contract checks, CLI contract surface verification, stable schema comparison from 0.155.1 to 0.159.1, and schema-cache tests.
- [x] Record final Core/UI test totals: Core Debug 369 passed, 0 failed, 5 skipped (374 total); UI Debug 342 passed, 0 failed, 1 skipped (343 total).
- [x] Verify full solution Debug and Release builds with 0 warnings and 0 errors; emit the Release VSIX.
- [x] Inspect the Release assembly raw XAML hash against the source XAML and record the VSIX SHA-256: `BA83A86AFA1988B8FA8A2C387415435F5F727054E0379C3E241ED252AF83AB85`.
- [ ] Complete Experimental Instance screenshots for Light/Dark/High Contrast, narrow width, keyboard, read-aloud/accessibility, multiple cards, and authentication states. Visual acceptance remains pending; Visual Studio 2026 Enterprise 18.10.3 is installed in the current environment.

### Validation evidence

- Initial Core run during implementation: 336 passed, 18 failed, 5 skipped; this interim result is superseded by final validation.
- Core Debug: 369 passed, 0 failed, 5 skipped (374 total).
- UI Debug: 342 passed, 0 failed, 1 skipped (343 total).
- Full solution Debug and Release builds: 0 warnings, 0 errors in each; Release VSIX emitted.
- CLI contract surface verification: passed; stable schema comparison 0.155.1→0.159.1: passed; schema-cache tests: passed.
- Release assembly raw XAML SHA-256 matches source XAML. Release VSIX SHA-256: `BA83A86AFA1988B8FA8A2C387415435F5F727054E0379C3E241ED252AF83AB85`.
- Visual/accessibility acceptance: pending; no Experimental Instance screenshots are recorded. Visual Studio 2026 Enterprise 18.10.3 is installed in the current environment.

Tracking: [Issue #154](https://github.com/kkamegawa/vsextensionforcodex/issues/154) and children [#165](https://github.com/kkamegawa/vsextensionforcodex/issues/165), [#166](https://github.com/kkamegawa/vsextensionforcodex/issues/166), [#167](https://github.com/kkamegawa/vsextensionforcodex/issues/167), and [#168](https://github.com/kkamegawa/vsextensionforcodex/issues/168).

### 2026-10-10: Collapse authentication status details ([Issue #173](https://github.com/kkamegawa/vsextensionforcodex/issues/173))

- [x] Record the requested final presentation in the paired interaction design: retain the compact Gateway summary/recovery actions and Check status; expand MCP details explicitly; add a persistent MCP details toggle beside Check status. The toggle remains visible in both states and preserves keyboard focus when collapsing.
- [x] Add serialized expansion state and a persistent MCP details toggle. Preserve authentication data and pending actions; keep collapsed details closed after notifications or in-flight responses; reset expansion on owner retirement. The stable toggle remains visible and retains keyboard focus while its checked state reflects expansion.
- [x] Add four regression tests for hide/recheck, retained actions, asynchronous races, owner reset/stale responses, and embedded XAML bindings. Allow the existing image-preview test's root detection to recognize a Git worktree's `.git` file.
- [x] Validate the Release solution build (0 warnings, 0 errors), focused tests (4 passed), full UI tests (378 passed, 1 skipped), and full Core tests (402 passed, 5 skipped). Skipped cases require filesystem-link support unavailable in this environment.
- [x] Verify packaged Extension DLL matches the Release output and embedded raw XAML matches source. The renders under `artifacts/hide-auth-status/` cover the earlier Hide status iteration only, not the final toggle.
- [x] Address the PR #175 review: label the toggle MCP details and bind its checked state two-way to the expansion state (removing the unbound Hide command and the toggle command); share `RoundButtonStyle` (now `ButtonBase`) with the toggle so disabled and hover states stay consistent; show a compact hint while collapsed details hide pending MCP sign-in, authorization, or dismiss actions; remove the one-off `.gitattributes` rule; strengthen the regression tests (five tests, including pending-action tracking).
- [x] Re-validate after the review: Release solution build (0 warnings, 0 errors), full UI tests (380 passed, 0 skipped), and full Core tests (407 passed on rerun; the first run reported one failure that did not reproduce and was not identified). Inspect off-screen WPF renders of the final authentication XAML at 700/380 pixels in Light, Dark, and High Contrast palettes for collapsed-with-pending, expanded, and collapsed-clear states. Render evidence is under `artifacts/issue173-mcp-details/`; the isolated harness supplies theme brushes, the inherited foreground, and presentation data, so it does not establish Experimental Instance integration or live theme switching.

The initial full UI run exposed the pre-existing `.git` directory assumption in the image-preview test. Accepting both a `.git` directory and a worktree `.git` file resolves that test-harness issue; the final UI suite above passes in the dedicated worktree. This bug fix updates the existing design and does not add a feature-plan Wiki page.

The separate goal cancellation defect is tracked in [Issue #174](https://github.com/kkamegawa/vsextensionforcodex/issues/174); its implementation is outside this PR.

Japanese record: [日本語](task-issue173_ja.md).

### 2026-10-11: Goal Stop ([Issue #174](https://github.com/kkamegawa/vsextensionforcodex/issues/174))

- [x] Record the approved design and plan in [English](goal-stop-design.md) / [Japanese](goal-stop-design_ja.md) and [English](goal-stop-plan.md) / [Japanese](goal-stop-plan_ja.md), with summaries in `design.md` and `plan.md`. After the integration review, add the composer stop-state table and the Worker rules for failed reads, timeouts, unsupported pause, overlapping stops, and starting turns.
- [x] Advance the Worker contract to v22 with `worker/thread/goal/stop` (`StopThreadGoalRequest` / `StopThreadGoalResult`, independent pause and interrupt outcomes).
- [x] Worker: read the goal, send a status-only pause, then interrupt the latest same-thread turn. Revalidate owner, generation, and thread around each call. Timeouts are unknown outcomes and are never retried. An unsupported pause still attempts the interrupt. Overlapping stops are serialized. A turn start without a server turn ID is reported as unknown.
- [x] Extension: Goal state from command results, notifications, and reads, guarded by projection revisions. The composer stop phases (None / Stopping / AwaitingTurn / Unknown / Retry) all have exits and run under one lock. There is a single primary Stop action with matching glyph, tooltip, and automation name/help text. Ctrl+Enter uses a send-only `SendKeyCommand`. Slash commands stay available while a goal is Active and are blocked only while a stop is unresolved. Queued thread commands are cancelled and fenced. The goal is refreshed only after a reconnect, with no replay.
- [x] Fake App Server `Issue174GoalStop` scenario and integration tests; Worker ordering, failure, and race tests; ViewModel tests for stuck states, notifications, stale results, unsupported servers, keyboard, and slash visibility.
- [x] Parallel sub-agent reviews of Worker concurrency and ViewModel/WPF behavior. Findings fixed and covered by tests: timeouts escaping the interrupt, unsupported-pause handling, false duplicate failures, unresolvable Check Stop Status, permanent Stopping, missing completion notifications, sticky Unsupported/Retry states, stale operations after thread switches, over-blocked slash commands, duplicate send buttons, stale help text, and lingering stop messages.
- [x] Validate Debug and Release solution builds (0 warnings, 0 errors each); Core 415 passed / 5 skipped (420); UI 399 passed / 1 skipped (400); stable and experimental schema comparisons 0.155.1→0.159.1, contract-surface verification for both 0.159.1 surfaces, and schema-cache validation all passed.
- [x] Release VSIX integrity: packaged Extension and Contracts DLLs (root and `Worker/`) match the build output; embedded XAML matches source (`3B6475D56A21E8E68AAF64B84A94AF9426AF4C55A3780E1D05E855CA4AF84805`); `ContractVersions.Current` is 22. VSIX SHA-256: `8F2FB7C6013815448D8C327D8F8EC508DF3DB097EA0A1DB5A18EA3BFDEB617C8`.
- [ ] Experimental Instance acceptance (Light, Dark, High Contrast, narrow width, keyboard/focus, UI Automation, and screenshots of Active Goal, stopping, stopped, and reconnected states). Not performed: desktop automation was unavailable in this session. These criteria remain incomplete.

Japanese record: [日本語](task-issue174_ja.md).

### 2026-10-12: Codex CLI setup and usage documentation

- [x] Follow the maintainer-approved documentation plan; reuse [App Server update tracking / Issue #149](#2026-09-13-codex-app-server-update-and-remote-connection-approved-plan). Prepare bilingual Wiki plan pages and Home rows under `artifacts/codex-cli-docs/wiki`; publication was explicitly declined, so these remain unpublished local drafts.
- [x] Add [English](codex-cli-setup.md) and [Japanese](codex-cli-setup_ja.md) guides covering the complete pinned Windows package, executable resolution/CODEX_PATH, login and Codex home, configuration ownership, first local turn, permissions, every Connection target field, authenticated server startup on Windows/macOS/Linux, token handling, root mapping, recovery and diagnosis.
- [x] Add README navigation in both languages; use the configured executable for setup verification/login, and reconcile the remote recovery summary with current implementation.
- [x] Review connection/profile claims against source; clarify selection persistence, newly disabled profiles, active-profile deletion and reconnect eligibility. Verify the pinned 0.159.1 CLI public help supports the documented listener/auth flags.
- [x] Validate five PowerShell snippets with the PowerShell parser, one bash snippet with bash -n and the TOML example with tomllib; do not execute installation/login/listener examples. Verify identical language-pair code blocks and matching heading/table structures, all local guide links and contents anchors, UTF-8 BOM/CRLF and whitespace. Wiki route/category/date validation passes.
- [x] Run git diff --check. No application code or packages changed; application builds, live provider authentication, real remote TLS and Experimental Instance acceptance were not run for this documentation change. Validation summary: `artifacts/codex-cli-docs/validation.json`.

Japanese record: [日本語](task-codex-cli-setup_ja.md).

### 2026-10-12: Codex CLI remote setup live validation

- [x] Run the requested same-PC remote test through the Visual Studio Experimental Instance UI, following the setup guide and reusing the App Server / Issue #149 tracking above. Verify the complete official 0.159.1 Windows package SHA-256 and existing ChatGPT login; run a separately managed loopback WebSocket server with a temporary capability token and isolated test workspace.
- [x] Confirm UI health probes return HTTP 200; directly verify missing and invalid tokens return HTTP 401, while the valid token completes WebSocket upgrade and initialize. Worker diagnostics confirm authenticated initialize and account lookup reach Ready.
- [x] Reproduce an acceptance failure both on Local-to-Remote switch and fresh IDE startup: UI stays Connecting / Checking account and Send and reconnect remain disabled. The owner fingerprint changes after token loading at the same owner generation; the UI rejects the Ready snapshot. No chat, path-mapping or reconnect success is claimed.
- [x] Preserve screenshots, sanitized diagnostic excerpts and probe results in `artifacts/codex-cli-docs/remote-test`. Update both guides with the measured limitation. No application source changes, new provider login, cross-machine/TLS tests, or Wiki publication. Restore the original extension settings and workspace, stop the test server and remove both temporary token files.

Japanese record: [日本語](task-codex-cli-setup_ja.md).

### 2026-10-12: Repair remote startup owner finalization

- [x] Implement the approved repair for the remote acceptance failure; reuse [Issue #152](https://github.com/kkamegawa/vsextensionforcodex/issues/152). Keep the bilingual approved plan as local drafts in `artifacts/codex-cli-docs/remote-fix`; do not publish Wiki pages.
- [x] Document the final startup lifecycle in both path/state isolation designs. After authenticated handshake, atomically finalize session/target/history and advance owner generation only when the credential-bound partition changes. Preserve connection generation and strict UI owner validation. Publish finalized Connecting before initialization/account notifications; stamp failures with the appropriate provisional or finalized owner.
- [x] Add Worker regressions for ordered status/account stamps, stale provisional requests, handshake failure, and initialization failure, plus a UI regression for Ready/account acceptance and retired/same-generation foreign-owner rejection. Focused Worker: 48 passed. Release Core: 419 passed / 5 skipped; UI: 401 passed / 1 skipped (existing environment-dependent link tests).
- [x] Debug/Release solution builds: 0 warnings / 0 errors. Validate both 0.159.1 schema caches and stable/experimental contract surfaces against 0.155.1. Release VSIX Worker and deployed Worker hashes match build output; raw XAML is embedded. UTF-8 BOM/CRLF and whitespace checks pass.
- [x] Actual Experimental Instance: SDK-managed F5 Release deployment, saved enabled profile, root probes Healthy HTTP 200, Local→Remote Ready/Signed in, exact model response, tool read of the test marker, invalid bearer Degraded, corrected bearer + explicit Reconnect Ready/Signed in. Server process remains the same. Screenshots and text evidence: `artifacts/codex-cli-docs/remote-fix`.
- [x] Fresh IDE startup rendered acceptance (retested 2026-10-12 after the earlier capture failure): with the saved enabled profile pre-selected, a new Canary Experimental Instance rendered Ready, Codex 0.159.1, Signed in and Connected to: Loopback test. The Worker held the only TCP connection to the external loopback listener and spawned no local CLI child. The deployed Worker DLL hash matched the Release output. Evidence and cleanup (settings restored byte-for-byte, test IDE/server stopped, temporary tokens removed) are in `artifacts/codex-cli-docs/remote-fresh`. Composer input was not exercised because the IDE is granted click-only computer-use access. The residual recovery banner after a successful reconnect was fixed separately; see the next entry.

Japanese record: [日本語](task-codex-cli-setup_ja.md#2026-10-12-リモート起動時の所有者確定を修正).

- [x] Cleanup: stop the owned test IDE/server, restore settings byte-for-byte, and remove both temporary token files. Retain local evidence and the source-development IDE for review.

### 2026-10-12: Clear the connection-failure banner on Ready ([Issue #177](https://github.com/kkamegawa/vsextensionforcodex/issues/177))

- [x] Design first: added the connection-failure banner ownership rule to the connection/history recovery design (English and Japanese). Wiki publication was not performed.
- [x] `ChatViewModel` records whether `RecoveryStatusText` came from a connection failure (terminal Degraded status, non-transient connection loss, or a failed recovery episode). Applying a Ready status, which every caller has already validated as current-owner and current-generation, clears only that banner. Any other notice replaces the record and remains. A queued failure banner is dropped if a newer Ready was applied first.
- [x] Regression tests: manual reconnect to Ready clears the authentication-rejected banner (fails without the fix); a stale-generation Ready keeps it; an unknown-delivery notice survives Busy→Ready.
- [x] Debug and Release builds: 0 warnings, 0 errors. Release UI 404 passed / 1 skipped; Core 419 passed / 5 skipped (existing environment-dependent skips).
- [x] Canary Experimental Instance with the rebuilt Extension DLL deployed (hash matched): a fresh IDE with a mismatching client token showed Degraded with "Reconnection requires sign-in or updated credentials."; after correcting the token file, Reconnect reached Ready / Signed in and the banner disappeared. Evidence and cleanup (settings restored byte-for-byte, test IDE/server stopped, tokens removed) are in `artifacts/codex-cli-docs/remote-banner`.

### 2026-10-12: Interaction theme colors and persistent Plan mode

Approved [design and plan](interaction-theme-plan.md) ([日本語](interaction-theme-plan_ja.md)). Tracking: [#192](https://github.com/kkamegawa/vsextensionforcodex/issues/192), [#193](https://github.com/kkamegawa/vsextensionforcodex/issues/193), [#194](https://github.com/kkamegawa/vsextensionforcodex/issues/194). Japanese work record: [日本語](task-issue192_ja.md).

- [x] Pair interaction-card and message-row foreground/background theme resources. Use official Visual Studio RadioButton/CheckBox styles with explicit normal foreground. Repair the command-output header normal foreground through a style setter so hover/pressed template triggers remain effective.
- [x] Add a two-way, accessible Plan mode checkbox to the wrapping composer settings. Both `/plan` forms enable persistent mode; success, failure, completion and interruption do not consume it. Disabling sends `default` explicitly on subsequent turns without altering a running turn.
- [x] Preserve per-thread state and same-owner recovery; clear it on owner change. Snapshot the target thread mode before asynchronous context capture, so queued commands and changes during turn start cannot change another conversation's mode. Retain existing model selection and reject an empty required model rather than guessing a replacement.
- [x] Release Core: 421 passed / 5 skipped / 0 failed. Release UI: 419 passed / 1 skipped / 0 failed. Skips are the existing environment-dependent symbolic-link cases; TRX evidence is retained in `artifacts/issue192/test-results`.
- [x] Debug and Release full-solution builds: 0 warnings / 0 errors. Release VSIX identity, payload hashes, Worker contract and byte-for-byte embedded Remote UI XAML inspection passed; evidence is in `artifacts/issue192/vsix-inspection.json`.
- [x] Supplemental offscreen WPF rendering: 12 combinations of representative Dark/Light/High Contrast palettes, 400/1100px widths, and checked/unchecked Plan state. Runtime foreground assertions and wrapping assertions passed; representative screenshots were visually inspected. The harness uses extracted production fragments, substitutes VS style resources with standard WPF base styles, and does not validate actual VS host templates. Evidence: `artifacts/issue192/render/output`.
- [x] Publish the approved bilingual Wiki pair and paired Home rows using github-plan-issues/github-wiki-plan. Public page checks covered all 44 distinct plan/language/Home links with no failures; Wiki commit `71ebb7c`.
- [ ] Actual Visual Studio Experimental Instance acceptance: Dark/Light/Blue/High Contrast, live theme switching, hover/pressed/disabled/focus states, keyboard operation and narrow-width Remote UI rendering. Native application control/capture is unavailable in this session, so these checks are not reported as passed. Tracking issues remain open.

#### Review fixes, Codex-style proposed plans and one-question-at-a-time cards

Tracking: [#195](https://github.com/kkamegawa/vsextensionforcodex/issues/195), [#196](https://github.com/kkamegawa/vsextensionforcodex/issues/196).

- [x] Verified against codex 0.161.0: `turn/start.collaborationMode` is rejected with "requires experimentalApi capability" on a non-experimental connection. Plan mode is now available only with Experimental API (disabled checkbox with explanatory tooltip, `/plan` guidance); the Worker omits `default` and rejects `plan` before dispatch on such connections.
- [x] A required collaboration mode without a model no longer throws after adding the optimistic row: the send is rejected up front with a status message and the composer is kept. Without a required mode an empty selection still defers to the app-server default.
- [x] Plan mode alone no longer quarantines a draft; Plan state changes from `/plan` run on the UI context for the current owner only; the threadless selection moves to the conversation created from it; per-conversation state stores only enabled conversations and is derived instead of mirrored.
- [x] Proposed plans (`item/plan/delta` and the completed `plan` item, verified as the real Plan-mode output) render as Markdown blocks under "Proposed plan". After a completed Plan turn an "Implement this plan?" card switches the conversation to default mode and sends "Implement the plan.", or keeps Plan mode; it expires with the conversation or next turn.
- [x] Pending questions are answered one at a time ("Question n of N", Back/Next, Submit on the last step, all answers sent together). Pending cards scroll by pixel so a tall card reaches its actions.
- [x] Plan availability and the sent collaboration mode follow the capability negotiated by the current connection (`ConnectionTargetSnapshot.ExperimentalApi`, contract version 23), not the saved setting: a setting change before reconnect neither enables Plan nor stops the explicit `default` on an experimental connection.
- [x] Review follow-up: argumentless `/plan` without a conversation enables the threadless selection; the implementation offer uses the mode the completed turn was started with; Plan selections are set aside on connection loss and restored only when transient recovery reconnects, because every attempt receives a new owner partition.
- [x] Tests that use Plan mode now set Experimental API explicitly instead of depending on the machine's settings file. Release Core 424 passed / 5 skipped; Release UI 436 passed / 1 skipped; Debug and Release builds 0 warnings / 0 errors.
- [x] Live WPF rendering binds the real view models to the production templates (Dark/Light): question steps 1 and 3, a tall card scrolled to Submit, the implementation offer and the proposed plan from the real probe text; all assertions passed and images were inspected. Evidence: `artifacts/issue192/live-render/output`. VS host templates remain unverified: Visual Studio could only be granted click-level control, so typing a prompt in the Experimental Instance was not possible.

### 2026-10-31: Codex App Server 0.166.0 compatibility

Tracking: [#241](https://github.com/kkamegawa/vsextensionforcodex/issues/241). Task and acceptance evidence: [English](task-app-server-0-166.md) · [日本語](task-app-server-0-166_ja.md). Detailed implementation evidence: [English](implementation-app-server-0-166.md) · [日本語](implementation-app-server-0-166_ja.md). The issue checklist is complete. Maintainer visual acceptance is recorded in #242 and #244; the earlier Computer Use timeout means this entry does not claim a screenshot was captured in that session.

### 2026-10-14: Preserve ordinary Interrupt after Plan implementation and questions

Tracking: [Issue #210](https://github.com/kkamegawa/vsextensionforcodex/issues/210); related [Issue #22](https://github.com/kkamegawa/vsextensionforcodex/issues/22) and interactive acceptance [Issue #188](https://github.com/kkamegawa/vsextensionforcodex/issues/188). Approved repair plan: [English Wiki](https://github.com/kkamegawa/vsextensionforcodex/wiki/stop-after-plan-questions) and [Japanese Wiki](https://github.com/kkamegawa/vsextensionforcodex/wiki/stop-after-plan-questions_ja); published Wiki commit `0021eb5`.

- [x] Follow the maintainer-approved repair plan. Preserve acknowledged local-turn proof by owner, connection generation, thread and turn across temporary null/different status IDs and question waits; share bookkeeping between composer/question follow-ups and direct `/plan <prompt>` starts. The reported IDE notification ordering remains unconfirmed.
- [x] Retire exact completed turns, including completion before the start acknowledgement; clear proof and pending acknowledgements on owner/connection changes, Disconnected and Degraded. Bound active, pending and completion tracking. Ordinary interruption still requires the exact current joined/selected local turn in Busy or WaitingForApproval; external turns remain ineligible. Existing Goal Stop behavior is retained.
- [x] Notify Remote UI when interruption eligibility changes. Add deduplicated diagnostics containing only state and eligibility booleans, with no prompt, answer, path or raw ID.
- [x] Confirm three new regressions fail against the original implementation: direct Plan interruptibility, temporary status losing local-start proof, and completion-before-acknowledgement resurrection. All 28 focused Stop/Goal tests pass after repair. Add eight regression cases covering Plan implementation and structured/prose question answers, exact Interrupt request identity, state transitions, completion ordering and owner/connection/thread isolation.
- [x] Debug and Release solution builds: 0 warnings, 0 errors each. Per configuration: UI 447 passed / 1 skipped; Core 451 passed / 5 skipped. The six existing skipped checks remain incomplete. Initial sandboxed UI failures in image-preview cache writes were eliminated by running with normal filesystem access; no image-preview implementation or tests were changed.
- [x] Release VSIX integrity passes for packaged DLLs, raw XAML and contract version 24. VSIX SHA-256: `884943a51f123cbcdc795fbd8aa2ea5ed6b5e675f37175dce51ab648b7455eb3`. Evidence: `artifacts/stop-fix/vsix-release.json` and build/TRX logs under `artifacts/stop-fix`.
- [x] Run the standalone WPF harness with the production ViewModel and button binding paths extracted from embedded XAML. Inspect screenshots showing enabled Interrupt after the structured answer and after transient Ready/null to Busy recovery. Click the bound button and confirm the exact current thread/turn/owner request. Evidence: `artifacts/stop-fix/visual/bin/Debug/net8.0-windows10.0.22621.0/screenshots` and `visual-result.txt`. Standard WPF button styles are used.
- [x] Validate the bilingual Wiki index/routes/dates and verify all 50 public Home/page/language links. Evidence: `artifacts/stop-fix/wiki-public-verification.json`.
- [x] Maintainer confirmed Visual Studio Experimental Instance acceptance for the repaired Plan-to-implementation question flow, including the actual VS host action behavior.

- [x] Code-review follow-up: a start whose response is lost after dispatch adopts the `turn/started` turn on the same owner, connection generation, and thread (observed during the request or next), until a newer local start on that thread supersedes it (decision recorded in `doc/design.md` section 13). Interruptibility is re-evaluated once per status change after the Goal projection updates, Goal presentation changes go through the same notifier, and the diagnostic is formatted only when its values change. Active, completed and pending records use a shared `BoundedOrderedMap`/`BoundedOrderedSet`. Three regression cases added (lost response before/after `turn/started`, supersession by a newer start) plus a bounded-map test. Release and Debug solution builds: 0 warnings, 0 errors; Release UI 451 passed / 1 skipped, Core 451 passed / 5 skipped.

- [x] Prose questions: `ChoicePromptParser` now recognizes several questions in one agent message, each followed by numbered or bulleted options (a trailing parenthetical after the question mark is allowed), and the synthetic card shows one step per question; the reply lists each answered question with its answer. Contract recorded in `doc/interaction-design.md`. Added parser cases (the real three-question message from the IDE log, numbered questions with nested options, questions without two options, bullets not directly under a question) and an end-to-end card submission test. The production question-card XAML rendered with the real view model shows steps 1 to 3 and sends one combined reply. Evidence: `artifacts/choice-prompt/visual` (`screenshots/`, `visual-result.txt`). Release solution build 0 warnings, 0 errors; Release UI 457 passed / 1 skipped, Core 451 passed / 5 skipped. When the last agent message holds no choice prompt, the 16 most recent earlier messages of the turn are scanned from newest to oldest for questions with option lists (a bare confirmation question there is ignored), so the IDE case where codex followed its questions with status messages now shows the card; three view-model cases cover this, and the harness reproduces it with trailing status messages. Release UI 460 passed / 1 skipped, Core 451 passed / 5 skipped; 0 warnings, 0 errors.
- [x] PR review follow-up: a direct `/plan <prompt>` start whose response is lost after dispatch now keeps its pending start for `turn/started` adoption, like a composer send; earlier-message scanning retains 16 messages besides the last one; earlier messages accept only questions directly followed by options (the loose numbered-list fallback stays limited to the last message). Added three cases. Release UI 463 passed / 1 skipped, Core 451 passed / 5 skipped; 0 warnings, 0 errors.

Detailed record: [English](task-stop-after-plan-questions.md) · [日本語](task-stop-after-plan-questions_ja.md).
### 2026-10-16: Dependency security updates with preserved major versions

Tracking: [#212](https://github.com/kkamegawa/vsextensionforcodex/issues/212). Japanese record: [日本語](task-dependency-updates_ja.md).

- [x] Use the existing `chore/2026-10-pkgupdate` branch and do not publish Wiki pages. All .NET target frameworks and the SDK selection remain unchanged.
- [x] Fix vulnerable MessagePack 2.5.302 (GHSA-qhrr-8q5h-9q3h) with an explicit Contracts reference centrally pinned to 2.5.307; MessagePack.Annotations also resolves to 2.5.307.
- [x] Complete the approved follow-up maintenance for direct and transitive packages: 57 additional package IDs / 116 project-package pairs updated. Enable central transitive pinning and use project-conditioned versions in `Directory.Packages.props`. Retain already-current dependencies, including Memory 4.6.3 and Unsafe 6.1.2, when newer parent packages lower their minimum dependencies.
- [x] Preserve the per-project 8/9/10 series: Contracts keeps Json 8.0.6, Encodings.Web/Pipelines 8.0.0; Extension uses 9.0.21 for all three; Core/UI tests use 10.0.13. The full graph comparison confirms no unapproved package-major or target-framework changes.
- [x] Representative updates: Test SDK 18.11.0, MSTest 4.5.1, Testing Platform 2.5.1, Drawing.Common 8.0.32, DependencyInjection/Composition/Immutable 9.0.21 where the existing graph uses 9.x, DependencyModel 10.0.13, Nerdbank.MessagePack 1.4.82, Nerdbank.Streams 2.14.405, PolyType 1.4.1, and Newtonsoft.Json 13.0.4.
- [x] Apply the explicitly approved exceptions: Threading family 17.x to 18.12.1 for Nerdbank.Streams; test-only DiagnosticSource 5.x to non-deprecated 8.0.1 (Contracts remains 8.0.1, Extension remains 9.0.21); deprecated metadata-only NETCore.Platforms 5.0.0 to 5.0.4. The owner approved safe versions published more than 365 days ago and specifically approved the NETCore.Platforms deprecation exception.

The latest public, compatible version is used under the existing-runtime constraints. Three higher version numbers are intentionally excluded:

| Package | Selected | Excluded candidate and reason |
| --- | --- | --- |
| Microsoft.NET.StringTools | 18.4.0, retained | Every stable 18.6.3 or newer release requires .NET 10/11 support and emits an unsupported-framework warning on .NET 8. No warning suppression or retargeting was added. |
| Microsoft.VisualStudio.Utilities | 17.13.40008 | 17.14.40264 requires Drawing.Common 9.x; the existing 8.x series must remain. |
| Microsoft.VisualStudio.SDK.Analyzers | 17.7.113 | Higher 17.7.120/122 releases are unlisted. |

- [x] Validate selected versions with the `nuget-validate` skill and current NuGet metadata: listed, no known vulnerabilities, and non-deprecated except the explicitly approved NETCore.Platforms 5.0.4. Correct the local scratch validator's listing lookup to use `catalogEntry.listed`; this prevents selecting unlisted Analyzer builds. Newly introduced test-only Mono.Cecil 0.11.6 also passed metadata checks and is the latest stable 0.x version. All nine projects have zero known vulnerable direct or transitive dependencies. Evidence: `artifacts/minor-checked-*.json`, `minor-update-nuget-versions.json`, `minor-update-completion-audit.json`, and `minor-packages-vulnerable.json`.
- [x] Debug and Release full-solution builds: 0 warnings, 0 errors. Evidence: `artifacts/minor-build-debug.log` and `artifacts/minor-build-release.log`.
- [x] Debug and Release tests each executed with Core 451 passed / 5 skipped / 0 failed and UI 463 passed / 1 skipped / 0 failed. Both underlying `dotnet test` processes exited 0.
- [ ] Strict all-tests release acceptance remains blocked by the six existing symbolic-link cases per configuration: the environment lacks the required privilege. `Invoke-TestSuitesWithEvidence.ps1` correctly exited 1 and recorded `blocked`. Evidence: `artifacts/minor-update-debug/test-results.json`, `artifacts/minor-update-release/test-results.json`, their TRX files and sanitized logs.
- [x] Release VSIX inspection passed: Worker payload hashes, embedded Remote UI XAML, and all 39 root DLL hashes match the build outputs. Evidence: `artifacts/minor-update-vsix.json` and `artifacts/minor-update-root-payload.json`. SDK host-shared suppression remains intact: Extension has no direct Threading/Nerdbank.Streams assembly reference; Worker ships Threading 18.12.1 (assembly 18.7.0.0) beside the matching Streams DLL and dependency manifest. No new Visual Studio Experimental Instance or minimum-version VS2022 host acceptance is claimed.
- [x] The open-PR inspection found no Dependabot PR requiring closure. No UI layout or behavior implementation was changed.

### 2026-10-16: Show emphasized Goal confirmation questions

Tracking: [Issue #214](https://github.com/kkamegawa/vsextensionforcodex/issues/214). Japanese record: [日本語](task-goal-question-card_ja.md). The fix branch `codex/214-goal-question-card` is stacked on dependency-update PR #213 (`chore/2026-10-pkgupdate`); the child PR targets that branch.

- [x] Follow the approved repair plan and existing prose-question contract in `doc/interaction-design.md`. No Wiki pages were published.
- [x] Normalize inline Markdown before checking the single-confirmation fallback's terminal question mark. The observed bold Japanese question now produces the same Yes/No card as plain text. Keep bare confirmations inside fenced code from becoming new cards after normalization; retain existing option-list and earlier-message behavior.
- [x] Cover the exact raw message, English/Japanese emphasis variants, the bare fenced-code negative case, and Goal blocked followed by Ready/no current turn and TurnCompleted. The card requires explicit Submit, sends one selected answer, and rejects a card captured by a previous owner. All 28 focused parser/Goal checks passed.
- [x] Debug and Release solution builds: 0 warnings, 0 errors. Per configuration: Core 451 passed / 5 skipped / 0 failed; UI 472 passed / 1 skipped / 0 failed. Both underlying test processes exited 0. The strict evidence harness reports blocked because of the six existing symbolic-link privilege limitations; those checks remain incomplete. Evidence: `artifacts/issue214/build-*.log`, `debug/test-results.json`, `release/test-results.json`, and their sanitized logs/TRX files.
- [x] Render the extracted production question-card XAML with the real Goal ViewModel fixture and inspect both screenshots: unanswered Yes/No and Yes selected before Submit. The complete Japanese question and both options/actions are visible. Selection alone sends nothing; the bound Submit command sends one Yes answer. Evidence: `artifacts/issue214/visual/bin/Release/net8.0-windows10.0.22621.0/screenshots` and `visual-result.txt`. Standard WPF styles substitute Visual Studio resources; this does not establish Experimental Instance or actual VS host-template acceptance.
- [x] Release VSIX payload, embedded Remote UI XAML, and contract version 24 inspection passed. Evidence: `artifacts/issue214/vsix.json`.

### 2026-10-23: Codex App Server 0.163.0 implementation

Detailed task and verification record: [English](task-app-server-0-163.md) · [日本語](task-app-server-0-163_ja.md). Automated implementation checks and the PR #225 review follow-up are complete; the Experimental Instance theme, narrow-width, keyboard, and screen-reader checks were omitted by agreement.

### 2026-10-23: Keep automatic recovery current after the Worker is replaced

Tracking: [Issue #224](https://github.com/kkamegawa/vsextensionforcodex/issues/224). Japanese record: [日本語](task-issue224_ja.md). Design: `doc/connection-history-recovery-design.md`, the paragraph after "A previous bridge's late signal cannot retire the replacement bridge.", and its Japanese counterpart.

- [x] Root cause: a replacement Worker numbers owner and connection generations from zero and uses a new state partition, so its Ready status was rejected against the retired Worker's higher owner generation. The tool window stayed Degraded until Restart was used twice.
- [x] After the recovery bridge swap, retire the previous owner baseline: keep state, message, target kind, and display identity; clear connection generation, owner generation, and state partition. The retired bridge is unsubscribed first.
- [x] Regression test `ChatViewModel_TransientRecoveryAppliesReplacementWorkerWithLowerGenerations` covers Ready, the replacement owner, the synchronized conversation list, and a later Busy notification. It fails without the fix.
- [x] Debug and Release solution builds: 0 warnings, 0 errors. Per configuration: Core 464 passed / 5 skipped / 0 failed; UI 490 passed / 1 skipped / 0 failed.
- [x] Experimental Instance with Codex 0.163.0: killing the Worker's `codex app-server` child recovered automatically to Ready within about 4 seconds with a new Worker process. The header showed Connection restored, the conversation history list loaded, and the diagnostics log had no stale-generation rejection. A second kill of the next replacement Worker's app-server also recovered to Ready. After it, the usage panel and history list loaded, a conversation opened as read-only history, and the Extension and its Worker logged no errors.

### 2026-10-25: Codex App Server 0.164.0 support

Detailed task and verification record: [English](task-app-server-0-164.md) · [日本語](task-app-server-0-164_ja.md). Tracking: [#226](https://github.com/kkamegawa/vsextensionforcodex/issues/226). Automated checks, real CLI acceptance, local diagnostic ZIP, preset save/delete, and maintainer-approved Experimental Instance visual acceptance are complete.

### 2026-10-26: Compaction outcome isolation review fix

Tracking: [#230](https://github.com/kkamegawa/vsextensionforcodex/issues/230), within the approved [0.164.0 plan](app-server-0-164-plan.md). Fixed cross-conversation compaction messages in #236 and propagated the fix into #237. Four regression tests were added; Debug and Release UI suites each passed 569 tests with 1 symbolic-link skip. Release solution build and VSIX inspection passed, and standalone WPF transcript renders were inspected. Details and evidence limits: [English](implementation-app-server-0-164.md) · [日本語](implementation-app-server-0-164_ja.md).

### 2026-10-31: Codex App Server 0.166.0 design and plan

Tracking: [#240](https://github.com/kkamegawa/vsextensionforcodex/issues/240) with sub-issues [#241](https://github.com/kkamegawa/vsextensionforcodex/issues/241), [#242](https://github.com/kkamegawa/vsextensionforcodex/issues/242), [#243](https://github.com/kkamegawa/vsextensionforcodex/issues/243), and [#244](https://github.com/kkamegawa/vsextensionforcodex/issues/244). Documents only; no source code changed.

- [x] Added the approved [design](app-server-0-166-design.md), [plan](app-server-0-166-plan.md), and [ADR-020](adr/ADR-020-app-server-0-166.md) in English and Japanese, and the 2026-10-31 ADR-011 amendment.
- [x] Created the parent Issue and four native sub-issues with their blocking order, and read back the hierarchy (`subIssuesSummary.total` = 4).
- [x] Published the plan to the wiki as `codex-cli-0-166-support` in English and Japanese, added both Home rows, and passed the wiki route validation.
- [x] Addressed the PR review of the feature tier table: question Markdown and conversation text stay in Baseline, and the adopted-changes table in both design documents now states that they apply to every supported version with no version gate. The approved scope is unchanged.

### 2026-11-01: Codex App Server 0.166.0 stable features

Tracking: [#242](https://github.com/kkamegawa/vsextensionforcodex/issues/242). All seven tasks and maintainer acceptance are complete. Task and acceptance evidence: [English](task-app-server-0-166.md) · [日本語](task-app-server-0-166_ja.md). Implementation record: [English](implementation-app-server-0-166.md) · [日本語](implementation-app-server-0-166_ja.md). Detailed runtime combinations accepted as untested are listed under ADR-021.

- [x] Commit `b3b23e4` passed Debug and Release builds with zero warnings and errors, the Release VSIX inspection, and contract validation. Each configuration had 553 passing Core tests and 602 passing UI tests, with no failures. Five Core and one UI symbolic-link cases were skipped because Windows denied link creation; ADR-021 excludes these cases from 0.166 release verification, so the skips do not block acceptance.
- [x] `verify-contract-surface.ps1` passed for all six supported versions on both surfaces with `account/usage/read` in the method tables. The Worker only requests per-conversation USD on 0.166.0 or later.
- [x] Real CLI checks covered the 0.161.0 review start and history row, and the 0.166.0 schema, completed reviews, and `codex doctor` run. The isolated 0.166.0 Responses request used the configured `review_model`, or the conversation model when omitted.
- [x] Experimental Instance acceptance was completed for the conversation text editor tab, history scope ComboBox, and restoration of a saved non-empty Reasoning summary; PR #248 records these maintainer checks alongside /doctor, conversation search, Plan selection and copy, High Contrast, and Narrator.

### 2026-11-04: Conversation text fidelity

Tracking: [#250](https://github.com/kkamegawa/vsextensionforcodex/issues/250). Snapshot history text preserves literal code and command output after secret redaction. MCP text and fallback explanations remain visible, and credential-key detection does not match ordinary identifier suffixes. The maintainer confirmed a real long-history snapshot and later found no empty Reasoning entries in accessible histories after the fix; the original cause remains undetermined. See the English and Japanese task records for evidence.

### 2026-11-04: Validation policy

Tracking: [#240](https://github.com/kkamegawa/vsextensionforcodex/issues/240) and [#244](https://github.com/kkamegawa/vsextensionforcodex/issues/244). Added [ADR-021](adr/ADR-021-validation-policy.md) and README limitations in English and Japanese. Enterprise and workspace-switching environments are unverified; experimental features receive minimal testing. Symbolic-link cases are excluded from 0.166 release verification and remain recorded as skips. On 2026-11-06 the maintainer accepted the listed fine-grained runtime combinations without additional manual testing; they remain functional expectations and are reproduced if an issue is reported or encountered. Existing 60-second idle close/resume evidence is retained in #241. Issue #250's unresolved empty-content behavior is deferred until it recurs.

Validation: reviewed the bilingual policy text, links, and document-only diff. No new runtime tests were run.

### 2026-11-06: Issue #252 active-turn lifecycle

Tracking: [#252](https://github.com/kkamegawa/vsextensionforcodex/issues/252). The Worker now tracks `turn.id` and `rootTurnId` as aliases, clears the active turn when either ID completes, resets stale state when adopting another thread, and prevents inline review responses from reviving completed turns. A Fake App Server process regression reproduces the mismatched IDs; UI regressions cover queued review dispatch after the turn returns to idle. Detailed acceptance evidence is in [the 0.166 task record](task-app-server-0-166.md).

Validation: Before PR #254 review fixes, the Release solution build passed with 0 warnings and 0 errors; Core tests passed 560 with 5 symbolic-link skips; UI tests passed 607 with 1 symbolic-link skip. After commit `e7e9a18`, Release Worker/Core compilation and 7 focused active-turn/review tests passed (3 new and 4 existing related tests); `git diff --check` passed. The maintainer confirmed in the Visual Studio Experimental Instance that an inline `/review` followed by `/review --new-thread custom ...` from conversation history starts the separate conversation in the same window.

### 2026-11-16: Phase 0 — design documents for Visual Studio 2026, .NET 10, and Codex CLI 0.169

Tracking: [#268](https://github.com/kkamegawa/vsextensionforcodex/issues/268) with [#273](https://github.com/kkamegawa/vsextensionforcodex/issues/273), [#274](https://github.com/kkamegawa/vsextensionforcodex/issues/274), [#275](https://github.com/kkamegawa/vsextensionforcodex/issues/275), [#276](https://github.com/kkamegawa/vsextensionforcodex/issues/276). Plan: wiki page `plan/2026-11-15/vs2026-dotnet10-codex-cli-0-169`.

- [x] #276: Generated stable and experimental schemas from the published Windows executables of 0.166.0, 0.167.0, 0.167.1, 0.167.2, 0.168.0, and 0.169.0 after checking each executable against its release digest. 0.169.0 was the latest stable release on 2026-11-16. 0.167.0, 0.167.1, and 0.167.2 produce identical schemas apart from generator metadata; runtime behavior is verified only on the pinned 0.167.2. The 0.166.0 to 0.169.0 method and shape differences are recorded in the 0.169 design; file-level differences from 0.167.2 and 0.168.0 to 0.169.0 were produced with `compare-schemas.ps1` for the Phase 3 manifest.
- [x] #275: Added [app-server-0-169-design.md](app-server-0-169-design.md) and [the Japanese copy](app-server-0-169-design_ja.md). Every app-server method and field in it was checked against the generated 0.169.0 schema. Maintainer decisions of 2026-11-16: provider switching covers list, selection, and the default provider through `config/value/write` (`modelProvider/config/write` is not adopted); sections are display-only; `/personality` is removed; `humanCommand` is declared only with the experimental API.
- [x] #274: Added [ADR-022](adr/ADR-022-visual-studio-2026-dotnet-10.md), [ADR-023](adr/ADR-023-codex-cli-0-167-minimum.md), their Japanese copies, the ADR-011 amendment, and the ADR index in `adr.md`.
- [x] #273: Rewrote the platform sections of `plan.md` and `design.md` for Visual Studio 2026 18.12+ and .NET 10, and corrected the VSIX installation target in `design.md` section 3.3 (the generated manifest contained `[17.14,)`, not `[17.9,)`).
- [x] The maintainer approved the feature design in the 0.169 design document on 2026-11-16.

Validation: document-only change. Checked the design document names against the 0.169.0 schema, the links, and the absence of statements that Visual Studio 2022, 17.x, or .NET 8 is supported. No build or tests were run.

### 2026-11-17: Phase 1 — Visual Studio 2026 and .NET 10

Tracking: [Issue #269](https://github.com/kkamegawa/vsextensionforcodex/issues/269). Approved plan: `plan/2026-11-15/vs2026-dotnet10-codex-cli-0-169`.

- [x] Retargeted all solution projects to .NET 10 (`net10.0` or `net10.0-windows10.0.22621.0`), moved Contracts from `netstandard2.0` to `net10.0`, removed the unused `net472` in-process placeholder, and configured the framework-dependent Worker for `RollForward=Minor`.
- [x] Aligned the Visual Studio Extensibility SDK package baseline to 18.12; the VSIX requires `[18.12,)` and declares `amd64` and `arm64` targets. Updated CI, release, Dependabot, and VSIX content validation.
- [x] Adapted SDK analyzer/API changes and updated the affected unit tests. Updated README, CLI setup guides, implementation notes, and repository agent guidance for the new platform baseline.
- [x] Copilot review follow-up: read the Solution Explorer selection from the Shell client-context category while preserving the active document separately; add regression coverage and identify older runtime/packaging notes as historical.
- [x] Release solution build: 0 warnings and 0 errors.
- [x] Release tests: Core 594 passed / 7 skipped / 0 failed; UI 612 passed / 3 skipped / 0 failed, including the Solution Explorer selection regression.
- [x] Release VSIX content inspection passed, including Visual Studio `[18.12,)`, `amd64`/`arm64`, `.NET 10`, packaged dependencies and Worker `RollForward=Minor`.
- [x] `git diff --check` passed.
- [x] Visual Studio Enterprise 2026 Insiders 18.13.12409.143: F5 built and deployed the VSIX to the Experimental Instance; the solution loaded and the Codex tool window rendered. It reported `Ready · Codex 0.161.0` and `Signed in · plus`. The screen was visually inspected. The Windows sandbox setup card showed no active solution root; its readiness check was not run. No Codex turn was sent, so that acceptance criterion remains pending.

### 2026-11-18 — C# 14 extension blocks and field-backed properties

Tracking: [Issue #298](https://github.com/kkamegawa/vsextensionforcodex/issues/298) and [PR #320](https://github.com/kkamegawa/vsextensionforcodex/pull/320).

- Completed the extension-method audit. `JsonRpcConnectionRetryExtensions` is the sole extension-method container in production code. Verified that the Release assembly retains its public static extension method, parameter names, and optional policy default.
- Finished the property audit and converted property-owned storage while preserving defaults, accessor visibility, data contracts, and notification behavior. Kept explicit fields for direct access outside their accessors. Added a regression test for code block accessibility notifications.
- The Release solution build completed with 0 warnings and 0 errors. Release UI tests passed 612 of 612. The first Core run passed 594 of 595 with one Fake App Server response timeout. The standalone Core rerun passed 595 of 595.
- Verified the Release VSIX contents, inspected the off-screen WPF preview, and checked UTF-8 BOM, CRLF, and `git diff --check`. Experimental Instance display verification remains pending. Claude review was deferred at the maintainer's request.

### 2026-11-18: Phase 2 — TimeProvider integration (#299)

Tracking: [Issue #299](https://github.com/kkamegawa/vsextensionforcodex/issues/299), under [Issue #271](https://github.com/kkamegawa/vsextensionforcodex/issues/271). Approved plan: wiki page `plan/2026-11-15/vs2026-dotnet10-codex-cli-0-169`.

- [x] Routed remaining production clock and elapsed-time operations through injected `TimeProvider`: chat usage and skill-cache timestamps, monotonic recovery deadlines and timeout sources, workspace file-search cache expiry, approval-grant timestamps, and streaming flush timers.
- [x] Added deterministic `TimeProvider` coverage for approval timestamps, recovery episode deadlines, workspace cache expiry, and chat usage refreshes.
- [x] Copilot review follow-up: pass the view model's injected clock to its default workspace search service and cover the wiring through the view model.

Validation: Updated PR GitHub Actions passed after the review follow-up, including the Release solution build, UI suite with the default-service cache-expiry regression, schema checks, and all other CI jobs. The Core suite passed 610/611 in each of three full local runs; each run had one different timing-sensitive integration test failure. All three tests passed when rerun together in isolation (3/3). `SecurityServicesTests` passed 15/15 and `git diff --check` passed. The full Core suite remains nondeterministic in this local environment.
### 2026-11-18: Phase 2 — WebSocket keep-alive timeout (#300)

Tracking: [Issue #300](https://github.com/kkamegawa/vsextensionforcodex/issues/300), under [Issue #271](https://github.com/kkamegawa/vsextensionforcodex/issues/271). Approved plan: wiki page `plan/2026-11-15/vs2026-dotnet10-codex-cli-0-169`.

- [x] Configure `ClientWebSocketOptions.KeepAliveInterval` to 30 seconds and `KeepAliveTimeout` to 10 seconds so a missing PONG aborts an unresponsive remote transport.
- [x] Add a local WebSocket peer test that accepts the handshake, observes a PING, withholds PONG, and verifies connection closure. Update the English and Japanese remote-connection design records.

Validation: Release solution build passed with 0 warnings and 0 errors. `WebSocketJsonRpcConnectionTests` passed 14/14, including the missing-PONG timeout case. `git diff --check` passed.
### 2026-11-26: Issue #304 thread management gap fixes

- Tracked linked-fork relationships from an unfiltered complete `thread/list` scan before hiding child rows. The UI regression reads a real linked-child page through `FakeWorkerBridge.ListThreadsAsync`, verifies that the child remains hidden, and confirms parent deletion is blocked. The delete guard also blocks children with a linked parent; incomplete or stale scans leave deletion disabled. Owner changes invalidate pending confirmations and fork-index state.
- Restricted correlated requests to `thread/search/stream`, bounded search terms, required nonempty GUID request IDs, and ensured pending entries are removed even when timeout-token setup fails. Search terms containing only whitespace are rejected. Added bounded `threadSection/list` retry validation and default worker-interface implementations for older workers.
- `ThreadMutationRequest` and `ThreadSearchRequest` are WorkerBridge call arguments and are not part of the Remote UI `ChatViewModel` data-context graph. The production bridge uses StreamJsonRpc's default Newtonsoft `JsonMessageFormatter`; a real formatter roundtrip test verifies request payloads and inherited owner-scope fields. `OwnerScopedRequest` opts into normal property serialization, while list-section RPCs use the concrete `GetThreadListScopesRequest` type so Newtonsoft can instantiate requests.
- Timeout tests verify cancel dispatch, late-partial handler removal, and correlated pending cleanup. Archive/unarchive rejections remain visible without changing selection/archive mode. The legacy contract-version test asserts that the previous version is rejected before local or remote process start.
- Kept the history-search cancellation source alive until its owning search finishes, and moved linked-fork indexing inside the cancellation handler. A regression test cancels search during a blocked fork-index read, refreshes the archived view, then verifies the replacement search completes.
- Claude review follow-up: fork summaries with missing parent IDs no longer erase known links; deletion notifications overlay in-flight index rebuilds; canceled/stale rebuilds clear their own overlay; mutation responses retired with their connection become outcome-unknown; stream timeouts send best-effort cancel; history notification subscribers fail independently. Archive/unarchive no longer require the delete/revert confirmation flag. Search title confirmation uses a stable, sanitized name.
- Final Release solution build passed with 0 warnings and 0 errors. Core full suite: 758 passed / 7 filesystem-link skips / 0 failed (765 total). UI full suite: 683 passed / 3 filesystem-link skips / 0 failed (686 total). `git diff --check` passed. VSIX content inspection passed for Worker contract v30 (SHA-256 `54b1a6877369d80e484608dee21216e5272aa9348bb78563d31e8de0746444d7`).
- Codex CLI 0.169.0 app-server initialize and thread lifecycle smoke (start, inject, unsubscribe, idle unload, resume, delete) passed with an isolated `CODEX_HOME`. Operation-by-operation acceptance and Visual Studio Light/Dark screenshots remain pending.


### 2026-11-27: Issue #304 concurrency review follow-up

- Fixed the thread-list Busy retry race where a request from a retired owner could lose its pending refresh while a live request for the replacement owner was active. The pending drain re-reads the current owner, and retired-owner results remain fenced from the current list.
- Added a deterministic UI regression covering generations 1 through 3, Busy observation, queueing behind the latest owner's active request, pending-drain completion, and rejection of the delayed generation-2 result. All waits have bounded timeouts.
- Focused Claude review found no actionable defects in the final Busy handling and test. The earlier Failed-status concern was not applicable because the refresh method sets an owner-scoped failure status before returning Failed.
- Release solution build passed with 0 warnings and 0 errors. UI suite: 692 passed / 3 filesystem-link skips / 0 failed (695 total). Core suite: 769 passed / 7 filesystem-link skips / 0 failed (776 total). The focused Busy-owner regression passed 1/1. `git diff --check` passed before this task-log entry was appended.
- The user reported reinstalling Visual Studio Insiders 0.172. The last desktop check still showed the Windows lock screen, so operation-by-operation Visual Studio acceptance remains pending. APM manifests were checked; no uncommitted APM changes were present in this worktree.

### 2026-11-27: Issue #304 review follow-up

Tracking: [Issue #304](https://github.com/kkamegawa/vsextensionforcodex/issues/304) and [PR #340](https://github.com/kkamegawa/vsextensionforcodex/pull/340).

- Restricted linked-parent metadata to `attachedToThreadId`; `forkedFromId` no longer blocks independent threads from deletion. Added Core coverage for both list and search responses.
- Classified only `PreDispatchRejected` as a definite remote mutation failure. Other `RemoteInvocationException` codes report an unknown outcome. Added archive, delete, and revert coverage for pre-dispatch, upstream, and unrecognized codes.
- Reverted-history notifications now reload the selected transcript while the history list is closed. Successful reverts and notifications invalidate older selected-history reads before replacement. Added deterministic tests for both paths.
- Claude reviewed the follow-up twice. The first review's three test-coverage findings were addressed; the second review found no actionable defects.

Validation: Release build passed with 0 warnings and 0 errors. Core tests passed 771/771 with 5 filesystem-link skips (776 total). UI tests passed 699/699 with 1 filesystem-link skip (700 total). All changed-path focused tests passed (Core 1/1, UI 6/6). One full-solution test run had a single timing-sensitive worker-start timeout failure; the test passed in isolation (1/1), and the complete UI suite passed on rerun. `git diff --check` passed. APM manifests match `HEAD` and have no changes for this commit. Visual Studio operation-by-operation acceptance remains pending.

### 2026-11-28: Issue #304 Remote UI scope accessibility follow-up
Tracking: [Issue #304](https://github.com/kkamegawa/vsextensionforcodex/issues/304) and [PR #340](https://github.com/kkamegawa/vsextensionforcodex/pull/340).

- Localized the history scope names, tooltip, and screen-reader name/help text in English and Japanese. Bound the label text through Remote UI data members and added presentation-contract coverage for keyboard cancel targeting.
- Claude first identified an inconsistent initial-culture check. The initial scope is now initialized with the same `IsJapaneseUi` value used by all other labels. Language is captured at view-model construction, consistent with existing localized presentation properties. Final Claude review found no actionable findings.

- Follow-up fixes scope changes that race with an active history search: the old request is retired atomically with the scope generation update, stale pages and results are discarded, and a public-selector UI test verifies that search restarts for the new scope.

Validation: Release solution build produced the VSIX with 0 warnings and 0 errors. Core tests passed 777 with 5 filesystem-link skips (782 total); UI tests passed 712 with 1 filesystem-link skip (713 total). `git diff --check` and UTF-8 BOM/CRLF checks passed. Visual Studio operation-by-operation acceptance and Light/Dark screenshots for the previously implemented thread-management UI remain pending; the new history-panel acceptance has its one-theme criterion in the 2026-11-29 entry below.

### 2026-11-28: Phase 4 — model provider switching (#302)

Tracking: Issue #302 under Issue #272. Approved plan: plan/2026-11-15/vs2026-dotnet10-codex-cli-0-169; feature requirements: doc/app-server-0-169-design.md section 4.1.

- [x] Added provider discovery and selection for new conversations while preserving the provider attached to saved conversations.
- [x] Added version-selected default-provider mutation, provider-scoped model discovery and Gateway OAuth, and explicit UI outcomes for policy/configuration/write failures.
- [x] Serialized default-provider writes, preserved unknown outcomes without replay, and captured the provider at the start of a new-conversation operation.
- [x] Displayed unknown provider errors after Worker-side secret and endpoint redaction plus UI SafeMarkdown sanitization; recognized provider errors and Gateway OAuth failures use localized guidance.
- [x] #302 Release validation: solution build 0 warnings/0 errors; Core 759 passed with 5 filesystem-link skips (764 total); UI 702 passed with 1 filesystem-link skip (703 total). `git diff --check` and UTF-8 BOM/CRLF checks passed.
- [x] Addressed PR review follow-up: refresh local unscoped Gateway OAuth readiness after a successful default-provider change; keep the old readiness invalidated if that refresh fails or is canceled; gate the default-provider action on the same live worker states as the selector.
- [x] Review-fix checks: Core focused provider mutation tests passed 3/3; the full Release UI suite passed 703/704 with 1 filesystem-link skip; focused readiness tests passed 4/4; `git diff --check` and UTF-8 BOM/CRLF checks passed. Visual Studio disabled-state screenshots remain pending.
- [x] CI #439 initially exposed provider UI fixtures that attempted selector/default-provider actions while `FakeWorkerBridge` was Disconnected. The affected fixtures now publish Ready before those interactions, and the full local Release UI rerun passes. GitHub CI rerun after publishing this follow-up remains pending.
- [ ] Visual Studio 2026 Experimental Instance acceptance on real CLI 0.169.0 remains pending; see the PR checklist.

### 2026-11-29: Issue #304 conversation history panel and reset
Tracking: [Issue #304](https://github.com/kkamegawa/vsextensionforcodex/issues/304) and [PR #340](https://github.com/kkamegawa/vsextensionforcodex/pull/340). Approved plan: [Conversation History Panel and Reset](https://github.com/kkamegawa/vsextensionforcodex/wiki/thread-history-panel) and [Japanese](https://github.com/kkamegawa/vsextensionforcodex/wiki/thread-history-panel_ja).

- Kept conversation history inside the Visual Studio tool-window tree, layered over its flexible transcript viewport. Header and details use bounded scrolling, the virtualized list owns the flexible area, and list pagination stays directly below it outside the collapsed details expander. The pending delete/revert confirmation uses a separate row above the list with fixed Confirm/Cancel controls; opening it collapses the details controls.
- Added Reset to restore All conversations, unarchived, all sections, and no search. It cancels active search, discards late results, clears row selection, related conversations, revert-turn selection, detail expansion, and delete/revert confirmation, then reloads the list without changing the active conversation or sending a server mutation.
- Scoped null row-selection suppression to collection rebuilds, fenced pending scope selections across Reset, and kept related-conversation/attachment items reachable through the bounded details scroll region. Updated the English/Japanese design record and GitHub Wiki plan; added reset-state, selection, pagination, and in-tree layout regression coverage; replaced the prior Popup-specific UI contract test.

Validation: .NET SDK 10.0.404. Release solution build passed with 0 warnings and 0 errors. Core tests passed 777 with 5 filesystem-link skips (782 total); the full UI suite passed with 715 passed and 1 filesystem-link skip (716 total). Focused Reset, selection-rebuild, and XAML layout tests passed 4/4. XAML XML parsing, UTF-8 BOM/CRLF checks, and `git diff --check` passed. Visual Studio Insiders 18.13.12412.241 was identified with `vswhere -prerelease`, and the Release VSIX was generated. Manual acceptance remains pending in the Visual Studio 2026 Experimental Instance with CLI 0.169.0: verify tool-window containment and useful list height; try the compact-height layout and list pagination; open delete/revert confirmation and check its buttons remain visible; run Reset from filtered, archived, searched, and selected states; confirm the active conversation stays open and no mutation is sent; capture one screenshot in the accepted theme. No APM manifest or lockfile changes are present. Claude final review found no actionable findings.

### 2026-11-29: PR #340 linked-child deletion behavior
Tracking: [Issue #304](https://github.com/kkamegawa/vsextensionforcodex/issues/304) and [PR #340](https://github.com/kkamegawa/vsextensionforcodex/pull/340).

- Aligned history deletion with the approved design: a linked child can be deleted when it has no linked children of its own; a parent remains protected while any child remains. The complete fork-index and running-thread safeguards remain in place.
- Replaced the generic unavailable-action text with the specific connection, running-turn, unverified-index, or remaining-child reason. Kept the selected conversation preview when `thread/read` omits it so the named delete confirmation remains useful.
- Expanded the existing linked-fork regression and added reason-display coverage for incomplete index and non-ready worker states. The test verifies child confirmation, grandchild protection, parent protection until the final child deletion notification, and the confirmed request.

Validation: Release solution build passed with 0 warnings and 0 errors. Focused deletion tests passed 2/2; the full UI suite passed 716 with 1 filesystem-link skip (717 total). The Release VSIX was generated. Manual Visual Studio acceptance of the updated delete behavior remains pending.

### 2026-11-30: PR #340 Delete confirmation prompt
Tracking: [Issue #304](https://github.com/kkamegawa/vsextensionforcodex/issues/304) and [PR #340](https://github.com/kkamegawa/vsextensionforcodex/pull/340). Approved plan: [Conversation History Panel and Reset](https://github.com/kkamegawa/vsextensionforcodex/wiki/thread-history-panel) and [Japanese](https://github.com/kkamegawa/vsextensionforcodex/wiki/thread-history-panel_ja).

- Replaced Delete's in-panel confirmation row with Visual Studio's `ShowPromptAsync` modal prompt. Cancel is the default and dismissal result; the message names the conversation, warns that deletion is irreversible, and says local file changes are preserved. Revert remains in-panel.
- Kept the existing owner, selection, Ready, running-turn, linked-child, approval-policy, and RPC dispatch guards. Each prompt has an identity so Reset, owner/selection changes, or an older response cannot confirm another delete. Prompt errors and stale confirmations produce visible status messages.
- Added regression coverage for Cancel, missing/throwing prompt services, prompt identity races, Reset and owner invalidation, linked-child races, and selected-conversation changes during deletion.
- Updated the approved English and Japanese design records and Wiki plan.

Validation: Repository-selected .NET SDK 10.0.404. Full Release solution build passed with 0 warnings and 0 errors. Full tests passed: Core 777 passed / 5 filesystem-link skips / 0 failed (782 total); UI 726 passed / 1 filesystem-link skip / 0 failed (727 total). `git diff --check` passed. Final Claude review found no actionable findings. Release VSIX generated. Manual Visual Studio 2026 Experimental Instance acceptance of the modal prompt remains pending. No APM manifest or lockfile changes are present.

### 2026-11-30: PR #340 Copilot review follow-up
Tracking: [Issue #304](https://github.com/kkamegawa/vsextensionforcodex/issues/304) and [PR #340](https://github.com/kkamegawa/vsextensionforcodex/pull/340). Approved plan: [Conversation History Panel and Reset](https://github.com/kkamegawa/vsextensionforcodex/wiki/thread-history-panel) and [Japanese](https://github.com/kkamegawa/vsextensionforcodex/wiki/thread-history-panel_ja).

- Inline `review/start` reserves its conversation against delete and other conversation mutations, and refuses to replace the service's single pending turn-start presentation. Per-connection, per-thread turn identities keep overlapping turns busy until their own completion. Completions without turn identity clear the thread's legacy busy state; root-only completions retire work for that root. Caller cancellation propagates directly, while a request that may have been dispatched remains guarded until completion.
- History selection survives delayed null writeback while its row is still loaded; users clear that selection with Reset, which also preserves the open conversation. Refreshes update archive state on the same selected conversation; queued refresh replays the active experimental search; retiring an already-disposed search source no longer interrupts Reset or scope changes.
- The history list and expanded details share available height proportionally, while collapsed details use only their header and pagination keeps its compact row. Added Worker and UI regression coverage.
- Visual Studio acceptance of Delete's standard modal prompt: the prompt appeared in the Experimental Instance and Cancel left the conversation intact. The user accepted this behavior on 2026-11-30.

Validation: Final Release solution build and VSIX generation passed with 0 warnings and 0 errors. Full Core suite passed 785 with 5 filesystem-link skips (790 total). Full UI suite passed 729 with 1 filesystem-link skip (730 total); focused Core review and busy-state regressions passed 9/9 and focused UI tests passed 5/5. One preceding full Core run had a timing-sensitive plan-delta failure, which passed in isolation and on two subsequent full runs. Final Claude review found no actionable defects. Its only remaining note is to verify the expanded/collapsed RowDefinition.DataTrigger in the Visual Studio Experimental Instance because XML contract tests cannot prove actual rendering. `git diff --check` passed. APM manifests and lockfiles are unchanged. The newly adjusted compact-height history proportions still need a screenshot check in Visual Studio Experimental Instance; the accepted screenshot covers the Delete modal prompt.

### 2026-11-30: PR #340 compact history height follow-up
Tracking: Issue #304 and PR #340. Approved plan: Conversation History Panel and Reset.

- User-provided short-window screenshots showed that the history header and filters remained visible while the conversation list and pagination were clipped. The top-level Authentication panel and Composer were still taking Auto-row height while the read-only history view was open.
- The Authentication panel now retains its existing `HasInteractionAuthStatus` visibility when history is closed, and collapses only while history is open. The Composer similarly collapses for the history view and returns when it closes. No conversation or server state changes.

Validation: Repository-selected .NET SDK 10.0.404. Release solution build and VSIX generation passed with 0 warnings and 0 errors. `git diff --check` passed. Claude review found no actionable findings; it confirmed the Composer has no local `Visibility` value overriding the trigger. The compact-window screenshots still need user re-verification in the Visual Studio Experimental Instance. No tests were run for this follow-up.

### 2026-11-30: PR #340 minimum-height correction for history
Tracking: Issue #304 and PR #340. Approved plan: Conversation History Panel and Reset.

- Follow-up screenshots showed the shortest Experimental Instance viewport still clipped the history list and pagination. The root chat view's 360-pixel minimum height forced content below that viewport even after the Authentication panel and Composer were collapsed.
- Kept the 360-pixel minimum for normal chat use, and set it to zero only while the history panel is open so the in-tree history surface can fit the actual tool-window viewport.

Validation: Repository-selected .NET SDK 10.0.404. Release solution build and VSIX generation passed with 0 warnings and 0 errors. XAML XML parsing and `git diff --check` passed. Claude review found no actionable findings. Compact-height screenshot verification in the Visual Studio Experimental Instance remains pending. No tests were run for this follow-up.

### 2026-11-30: PR #340 prioritize history in short viewports
Tracking: Issue #304 and PR #340. Approved plan: Conversation History Panel and Reset.

- The latest short-height screenshots showed that the root status/account header still consumed enough vertical space to leave no visible conversation rows, even after the root minimum height was disabled for history.
- Collapse that header while history is open. The history panel keeps its own Reset and Close controls; closing it restores the status/account header.
- The root focus scope sends focus to the history search on open and back to the history toggle on close, without choosing a focus target on initial view load.

Validation: Repository-selected .NET SDK 10.0.404. Release solution build and VSIX generation passed with 0 warnings and 0 errors. XAML XML parsing and `git diff --check` passed. Claude review found no actionable findings after the focus-return change. The user verified screenshots with one or more history rows visible at the compact heights. CI on the first pushed revision exposed a missing `[DataMember]` on the new Remote UI binding property; the attribute was restored, and `ChatToolWindowXaml_EveryBindingRoot_IsSerializableDataMember` passed locally. CI on the corrected revision passed, including the Release build, Core and UI suites, and latest CLI smoke check. The full test suites were not run locally.

### 2026-11-30: PR #342 Copilot review follow-up
Tracking: [Issue #302](https://github.com/kkamegawa/vsextensionforcodex/issues/302), under [Issue #272](https://github.com/kkamegawa/vsextensionforcodex/issues/272), and [PR #342](https://github.com/kkamegawa/vsextensionforcodex/pull/342).

- Hardened provider error sanitization for bare hostnames, UNC paths, explicit endpoints, and private IPv4 addresses while preserving source paths, file diagnostics, and explicit four-part version values.
- Prevented hidden provider selections from being sent when the selector is not visible. A late Gateway OAuth cancellation failure now preserves a newer status from another provider.
- Added Core and UI regression coverage. The XAML status width remains checked through the parsed `MaxWidth` and `TextWrapping` assertions.

Validation: .NET SDK 10.0.404. Release solution build passed with 0 warnings and 0 errors. Focused Core regressions passed 7/7 and focused UI regressions passed 4/4. Full local Release suites had 0 failed tests: Core 823 passed with 5 filesystem-link skips (828 total); UI 770 passed with 1 filesystem-link skip (771 total). The suite runner reports `blocked` because this machine cannot create the symlinks required by those skipped tests. Final Claude review found no actionable findings. `git diff --check` passed. No APM manifest or lockfile changes were needed.

### 2026-11-28: Phase 4 — diagnostics and status display (#305)

Tracking: Issue #305 under Issue #272. Approved plan: `plan/2026-11-15/vs2026-dotnet10-codex-cli-0-169`; feature requirements: `doc/app-server-0-169-design.md` section 4.4. Later 0.171 behavior follows the accepted version-specific addenda in #326–#331.

- [x] Confirmed deferred MCP servers show Not started, startup failures remain redacted, reauthentication remains available, and the composer stays usable.
- [x] Added assistant `contentTokenCount` to completed assistant message details only when a nonnegative value is present; omitted and null values remain absent.
- [x] Added account security reminders with account-plus-user identity matching, stale-response rejection, session dismissal, safe text, and HTTPS-only actions.
- [x] Added known terminal-error guidance with bounded secret-redacted server messages; unknown error details remain hidden, and terminal errors never trigger a retry. Fake/Core coverage includes `tooManyDenials`, token counts, security notices, 0.171 owner refresh, and `bioPolicy`.
- [x] Regression coverage: FakeDiagnosticsScenarioCoversAccountNoticeTokenCountOwnerRefreshAndBioPolicy verifies terminal error events are emitted once and do not start a retry; AccountNotificationInvalidatesPendingNoticeBeforeRoutingRefresh discards stale account notices; `McpRuntimeDetailsAreReadOnlyForSupportedVersions`, `McpStartupFailureIncludesRedactedBoundedServerError`, `McpStartupReauthenticationObservedBeforeLoginResponseSurvivesEarlySuccessCompletion`, `PendingMcpStartupDoesNotBlockComposerSend`, `ChatItem_ContentTokenCountShowsZeroAndHidesMissingOrNegativeValues`, and `AccountSecuritySetupReadDoesNotBlockRefreshAndDiscardsStaleIdentityResponse`.
- [x] Release solution validation with .NET SDK 10.0.404 completed with 0 warnings and 0 errors. Core: 777 passed / 5 filesystem-link skips (782 total). UI: 723 passed / 1 filesystem-link skip (724 total).
- [x] PR #343 Copilot follow-up: merge delayed security notices into the latest account snapshot and suppress them after a later non-signed-in read; preserve notices in Worker RPC snapshots; apply token counts in both 0.169 and 0.170+ transcript completion paths; reject catalog account snapshots superseded by a newer notification. Focused regressions passed: Core 3/3, UI 3/3; the targeted Debug builds completed with 0 warnings and 0 errors.
- [x] Claude follow-up: account reads use synchronized generations plus an explicit in-flight lifecycle so stale snapshots are rejected, stale events/returns are fenced, and failed/canceled reads cannot strand pending notices; pending notices merge only into the current signed-in snapshot and are cleared by a committed non-signed-in result; ready-catalog refresh ignores transient `Checking` notifications when guarding its result and reads account state on the UI dispatcher. Full Release suites passed with .NET SDK 10.0.404: Core 786 passed / 5 filesystem-link skips (791 total), UI 727 passed / 1 filesystem-link skip (728 total), with 0 warnings and 0 errors. Regression coverage includes reverse read scheduling, serialized status publication including a TCS-controlled delayed-notice observer, delayed notice completion during a newer read, failed-read cleanup and retry, Worker RPC completion synchronization, `Checking` followed by `SignedIn`, and notification supersession during catalog discovery. The `Issue305Diagnostics` Fake app-server integration already verifies `tooManyDenials` mapping, redaction, replay, and no retry.
- The user-provided Visual Studio Experimental screenshot shows `Ready · Codex 0.169.0`, confirming the minimum CLI connection. It does not cover the #305 diagnostic operations or Light/Dark screenshots.
- [ ] Visual Studio 2026 Experimental Instance acceptance on real CLI 0.169.0, including Light and Dark screenshots, remains pending.

### 2026-11-30: PR #343 Copilot review follow-up

Tracking: Issue #305 under Issue #272; PR #343. Approved plan: `plan/2026-11-15/vs2026-dotnet10-codex-cli-0-169`; feature requirements: `doc/app-server-0-169-design.md` section 4.4.

- [x] Resolved 13 Copilot review threads covering token counts, account ownership and stale reads, security notices, bounded diagnostic details, MCP startup status, and worker UI culture.
- [x] Made Worker account snapshot revision handling consistent, preserved unversioned fallback statuses, and reset revision watermarks at target transitions. The UI rejects older account snapshots and resets its watermark on owner or connection changes.
- [x] Bounded MCP startup status fallbacks to two minutes, preserved expired results as Unknown, and let explicit inventory runtimeStatus supersede cached startup values.
- [x] Moved security notice property and command notifications outside the account update lock; restored Unavailable results when login is requested without a connection.
- [x] Final Release solution build passed with .NET SDK 10.0.404, 0 warnings, and 0 errors. Core: 803 passed / 5 filesystem-link skips (808 total). UI: 732 passed / 1 filesystem-link skip (733 total). `git diff --check` passed.
- [x] Final Claude review found no practical blocker. No APM manifest or lockfile changes were required.
- [ ] Visual Studio 2026 Experimental Instance acceptance screenshots for the diagnostics and status UI remain pending.
### 2026-11-30: Phase 1 completion audit

Tracking: Issue #269; residual implementation: #278 and #283. Approved plan: `plan/2026-11-15/vs2026-dotnet10-codex-cli-0-169`.

- [x] Removed the orphaned `src/Codex.VisualStudio.Package/Properties/AssemblyInfo.cs` left after the placeholder project removal. Updated the endpoint-redaction test fixture and its expected result to use a `net10.0` output path; `src/`, `tests/`, and `scripts/` contain no `net8.0` references.
- [x] Release solution build with .NET SDK 10.0.404: 0 warnings, 0 errors. The first schema-generation build emitted sandbox-related Codex temporary-directory warnings; the subsequent build against the validated 0.171.0 schema cache passed without warnings.
- [x] Release VSIX inspection passed: generated installation targets `[18.12,)`, amd64/arm64, `net10.0`, packaged Worker hashes, and `RollForward=Minor`.
- [x] Existing README/setup/implementation and agent guidance meet #286; generated manifest values meet #280; project targets and the zero-warning build meet #277. These three issues were closed after current-state verification.
- [x] Outside-sandbox Release suites have no failures: Core 865 passed / 5 skipped (870 total); UI 799 passed / 1 skipped (800 total). All six skips require unavailable symbolic-link privileges, so the evidence runner correctly reports `blocked`, not an unconditional pass. The initial sandbox run had five file-move access-denied failures; the full-access rerun resolved them.
- [x] Windows CI run 46434850735 passed all 870 Core and 800 UI tests with zero skips and zero retries, including required link capabilities; Release build, VSIX inspection, and latest CLI smoke passed. Its tested merge candidate and merged PR #345 have the same source tree.
- [ ] Real Visual Studio 2026 18.12 Worker startup and one completed turn with screenshots remain unverified. No runtime acceptance or release-workflow success is inferred from the unit tests.
- [x] #279: all 32 added/updated package versions passed the nuget-validate skill (listed, not deprecated, no known vulnerabilities); the full dependency graph has no known vulnerability. All 12 OOP host-shared assemblies declared by the exact SDK targets are absent at the VSIX root. Existing deprecated transitive metadata/runtime packages were reported separately and were not introduced by this migration. Issue #279 was closed after verification.
- [x] #285: the existing packaged-manifest test passed before and after two independent mutations. Lowering the installation floor to 17.14 and changing the .NET target to net8.0 each failed the expected assertion; the original VSIX SHA256 was restored exactly. Issue #285 was closed.
- [x] #283 packaging startup: extracted only the packaged Worker payload and launched it through the installed VS 18.13 Insiders .NET 10.0.15 host; its named pipe connected. Closing the smoke client's pipe caused an abnormal shutdown, so this proves startup and connectivity only, not graceful shutdown or real IDE turn acceptance.
### 2026-11-30: Release validation stack, step 1

Tracking: Issue #284 under Issue #269. Approved platform plan: `plan/2026-11-15/vs2026-dotnet10-codex-cli-0-169`. Delivery follows the user's request for stacked pull requests with Claude review before each PR is created.

- [x] Split tag release validation and draft publication into separate jobs. Checkout, build, tests, and package inspection use read-only repository contents permission; only the dependent publish job receives write permission and it does not check out source.
- [x] Preserve the existing VSIX artifact filename and draft release behavior. Supply the repository and tag explicitly, verify the remote tag still resolves to the validated commit, and require an existing tag during draft creation.
- [x] Parsed the staged YAML and PowerShell blocks. Mocked GitHub commands verify the explicit repository, escaped tag lookup, API failure and moved-tag rejection, and unchanged VSIX asset label. Three- and four-part numeric tag versions normalize correctly. No real release was created.
- [ ] Manual validation-only execution is supplied by the next stacked change; this refactor remains tag-triggered only. Actual .NET 10 release-workflow execution and Visual Studio 18.12 acceptance remain outstanding.
### 2026-11-30: Release validation stack, step 2

Tracking: Issue #284 under Issue #269; stacked on PR #346. Approved platform plan: `plan/2026-11-15/vs2026-dotnet10-codex-cli-0-169`.

- [x] Added manual workflow dispatch that runs the existing .NET 10 restore, build, all tests, package inspection, and evidence upload with read-only repository contents permission. The tag ancestry step, release VSIX artifact upload, and write-enabled publication job remain tag-push-only.
- [x] Derive the manual VSIX version from the repository's single unconditional `VersionPrefix`. Reject missing, duplicate, conditioned, and nonnumeric values; retain tag version normalization for tag-triggered releases.
- [x] Staged YAML and extracted PowerShell validation passed. Mock cases cover the current manual version, three- and four-part tag versions, malformed tags, and missing/duplicate/conditioned properties. No real release was created during these checks.
- [x] Before creating the second PR, Release workflow dispatch run 46440402641 at commit 5660dde passed with .NET SDK 10.0.404: 0 build warnings/errors, Core 870 passed, UI 800 passed, zero skips/retries, and all 24 VSIX inspection checks passed. The tag ancestry step and release artifact upload were skipped, and the publish job was skipped; no tag or release was created. The recorded execution used the stacked branch; Issue #284 closes when the verified stack reaches main.

### 2026-12-01: Packaged Worker startup verification, stack step 1

Tracking: Issue #281 under Issue #269. Approved platform plan: `plan/2026-11-15/vs2026-dotnet10-codex-cli-0-169`.

- [x] Added a packaged-Worker verifier that discovers a completed Visual Studio IDE in the requested minor version, selects its bundled .NET 10 host, checks the packaged `RollForward=Minor`, and extracts a bounded Worker payload into a fresh folder.
- [x] Added a .NET 10 probe using the packaged contract and RPC assemblies without new NuGet references. It requires a typed `worker/status` response with the matching Worker contract version, so a pipe accepting a connection alone is not startup evidence. The verifier drains output, bounds execution, clears credential and runtime override variables, and cleans up only its own processes.
- [x] Local harness verification on Visual Studio 18.13.12412.241 returned contract version 30 and Disconnected using its bundled .NET 10 runtime. The probe built with zero warnings/errors. Wrong-version, empty-payload, archive-escape, and no-server timeout checks passed. Source formatting is UTF-8 BOM and CRLF.
- [ ] The local 18.13 run does not satisfy the required 18.12 acceptance. The following stacked change executes this verifier on the Windows hosted image that contains Visual Studio 18.12 and records the actual discovered version. This does not claim IDE tool-window or turn acceptance for the parent issue.

### 2026-12-01: Visual Studio 18.12 Worker acceptance, stack step 2

Tracking: Issue #281 under Issue #269; stacked on PR #348. Approved platform plan: `plan/2026-11-15/vs2026-dotnet10-codex-cli-0-169`.

- [x] Added an opt-in `verify_vs1812_worker` boolean to manual release validation. Requested verification uses the supported `windows-2025-vs2026` hosted image and requires the packaged Worker verifier to succeed against exactly Visual Studio 18.12. Ordinary manual and tag runs retain their existing runner selection; publication remains tag-push-only.
- [x] Release workflow dispatch run 46455328220 at commit 30429fc97d14cd91b802fe8dc89fbf3ef5a3bdc6 passed before the second PR was created. The completed Enterprise IDE was Visual Studio 18.12.12412.261; its bundled .NET runtime was 10.0.15. The packaged Worker answered typed `worker/status` with contract version 30 and Disconnected. The recorded VSIX and Worker SHA256 values match the same run's package inspection evidence.
- [x] The same run used .NET SDK 10.0.404 and built with 0 warnings and 0 errors. Core 870/870 and UI 800/800 passed with zero skips and retries; all 24 VSIX inspection checks passed, including packaged `RollForward=Minor`. Validation evidence includes `worker-startup.json`. The publish job, tag ancestry check, and release VSIX upload were skipped; no tag or release was created.
- [x] The roll-forward decision is recorded in `doc/design.md` and ADR-022 and applied in the Worker project. This completes the two acceptance criteria of Issue #281 when the verified stack reaches main.
- [ ] Parent Issue #269 tool-window opening, extension connection, completed turn, and screenshots on Visual Studio 18.12 remain unverified; the Worker backend acceptance does not claim these UI results.

### 2026-12-02: Effective model provider in the chat header (Issues #364–#367)

Tracking: Issues #364–#367. Approved plan: provider-header-display (English and Japanese GitHub Wiki pages).

- [x] Added Remote UI view-model properties for the effective provider name and its visibility. New conversations resolve the provider marked as default in the current catalog; newly started threads retain that provider snapshot when the app-server omits its provider ID, while providerless historical threads remain unlabeled. Saved conversations prefer their stored provider name and fall back to catalog or localized unknown-provider text.
- [x] Added a theme-aware, read-only provider label beside Sign out, with truncation, a full-name tooltip, and an accessible name. Removed the duplicate provider label from the composer.
- [x] Updated English and Japanese design records and added regression coverage for default resolution, saved provider fallback, catalog updates, owner changes, and the Remote UI binding contract.
- [x] Focused provider tests passed. The full Release UI suite passed 799 tests, skipped 1 environment-dependent symbolic-link test, and had 0 failures. The Release solution build completed with 0 warnings and 0 errors.
- [x] Visual Studio Insiders Experimental Instance acceptance passed at normal and narrow widths in both Light and Dark themes. The read-only OpenAI badge stays beside Sign out; at narrow width, search and new-thread controls reflow to a second row without clipping.
- [x] Addressed the Copilot review: synchronized provider snapshot access, preserved the first provider resolved when a late catalog arrives, and notified the provider header when adopting a review conversation. Regression coverage verifies stable provider identity after a default change and both header property notifications after review-thread adoption.
- [x] Release UI test project built successfully. Focused review regression tests passed (2/2); the full UI suite passed 799 tests, skipped 1 environment-dependent symbolic-link test, and had 0 failures.
- [x] Applied the Claude follow-up: safely sanitized provider names stored from the catalog and treated an initial catalog without a default as a resolved state. A later default change no longer assigns a provider to that earlier conversation; the focused regression tests passed (3/3).
- [x] After the Claude follow-up, the final Release UI suite passed 800 tests, skipped 1 environment-dependent symbolic-link test, and had 0 failures.

### 2026-12-03: Archived conversation history (Issue #376)

Tracking: [Issue #376](https://github.com/kkamegawa/vsextensionforcodex/issues/376).

- [x] Include `unknown` in the source filter for every archived history page. The unarchived view continues to request `cli`, `vscode`, and `appServer`.
- [x] The archived request regression failed before the fix and passed after it. The Release Core suite passed 867 tests, with 5 environment-dependent symbolic-link tests skipped and 0 failures.
- [x] Codex CLI 0.173.0 archived two synthetic conversations in an isolated store. The old filter returned only the `vscode` conversation. The expanded filter also returned the `unknown` conversation. Claude found no actionable issues in the code diff.
- [x] User accepted in the Visual Studio 2026 Experimental Instance running v0.6.2.0 that archived-only conversations display and archive actions work. The originally reported conversation source remains unconfirmed.

### 2026-12-05: Generic Visual Studio event diagnostics (Issue #379)

Tracking: Issue #379. Approved plan: `vs-event-diagnostics` (English and Japanese GitHub Wiki pages).

- [x] Added opt-in `CODEX_VS_DIAGNOSTICS` capture for all registered events, exact filters, and trailing-asterisk prefix filters. Registered names load from the Worker contracts and App Server manifest before capture starts; unknown and invalid RPC names use fixed event names.
- [x] Added metadata-only event records for Extension↔Worker StreamJsonRpc, Worker↔App Server JSONL/WebSocket requests, and history list/delete UI checkpoints. Payloads, conversation IDs, paths, credentials, and raw error messages are not written.
- [x] Added cross-process HMAC correlation for Extension↔Worker requests without persisting wire request IDs. Worker receives a random per-start key and clears it before starting child processes. App Server trackers use per-connection keys to distinguish reconnects.
- [x] Kept diagnostics bounded and failure-isolated: 2,048-record asynchronous queue; failed records are dropped and counted, and later events reopen the stream; 5 MiB rotation with three backups; and retention of the three most recent closed sessions per component. Session cleanup compares the PID and process start time.
- [x] Updated the English and Japanese README with configuration, filter, event-name, correlation, rotation, and retention behavior.
- [x] Claude reviewed the implementation diff before PR; the documentation findings were corrected. No dedicated regression test was added or run for the OAuth readiness guard. `git diff --check` and UTF-8 BOM/CRLF checks passed.
- [x] Release solution build with .NET SDK 10.0.404 completed with 0 warnings and 0 errors. Tests were not run.
- [x] Confirmed the archive regression from the supplied logs and source history: commit cb5a63c (included in v0.6.0) added provider-scoped Gateway OAuth reads and made EnsureCredentialReady reject operations whenever GatewayOAuthRequestProviderId was set. A successful response with required=false still left that ID set, so MutateThreadAsync rejected thread/archive before dispatching it to App Server.
- [x] Fixed the readiness guard to require a successful OAuth status read and to block only when OAuth is required but not ready. The provider ID remains available to scope login to its provider.
- [x] Rebuilt the complete Release solution after the fix with .NET SDK 10.0.404: 0 warnings and 0 errors. Tests were not run.
- [x] User accepted archive-only conversation display and archive actions in the Visual Studio 2026 Experimental Instance running v0.6.2.0.
- [x] User accepted runtime diagnostics capture from the debug VSIX: Extension and Worker logs recorded filtered thread/list and thread/archive events with no dropped events.
- [x] User completed and accepted Visual Studio runtime verification of filtered and unfiltered event capture and the archived-conversation delete operation.

### 2026-12-07: Copilot review follow-up

- [x] Added focused event-writer tests for exact and prefix filters, canonical event-name normalization, unknown and invalid method handling, shared-key Extension/Worker correlation without raw request IDs, bounded-queue drop reporting, file rotation, and closed-session retention.
- [x] Added OAuth readiness regressions: a successful provider-scoped `required=false` read allows `thread/delete`; a failed status read blocks the mutation before dispatch.
- [x] The Release Core test suite passed: 876 passed, 5 environment-dependent symbolic-link tests skipped, 0 failures.
- [x] The Release solution build completed with 0 warnings and 0 errors.

### 2026-12-07: MCP authentication diagnostics and environment forwarding (Issue #381)

Tracking: [Issue #381](https://github.com/kkamegawa/vsextensionforcodex/issues/381).

- [x] Resolve environment-variable references from enabled MCP entries in Codex `config.toml` before local App Server startup. Candidate names are discovered from the Codex home and project config files; `codex mcp get --json` resolves each effective entry using the same executable, Codex home, and working directory. The query output and its stderr are not logged. Only present values referenced by `bearer_token_env_var`, `env_http_headers`, local `env_vars`, or HTTP header helpers are forwarded; remote-only references are skipped.
- [x] Retained `CODEX_VS_MCP_ENV_ALLOWLIST` only as an evaluation override. When present, it replaces config-derived references; an empty value forwards no custom MCP variables. Arbitrary inherited variables remain filtered, and runtime-injection variables and extension control variables are rejected.
- [x] Extended filtered event diagnostics with fixed MCP startup and OAuth status stages, including a numeric HTTP status when available. Server names and IDs, request payloads, URLs, headers, environment-variable names and values, and raw error text are excluded.
- [x] Documented MCP-only event filters, config-derived references, the evaluation override, and the dedicated least-privilege token expectation in the English and Japanese README.
- [x] Added an English-only bug report form that captures OS, Visual Studio, extension, and Codex CLI versions; it links to the diagnostic manual and recommends optionally attaching metadata-only event logs as a ZIP.
- [x] Added accepted [ADR-025](adr/ADR-025-mcp-environment-references.md) and bilingual implementation plans for config-derived MCP references.
- [x] Claude reviewed the implementation and English-only issue form. Applied its actionable feedback on HTTP error formats, config resolution, environment controls, and optional ZIP attachment instructions.
- [x] Claude's follow-up review found a .cmd quoting risk, bounded startup delay, an undisposed semaphore, and a Japanese CODEX_HOME wording mismatch. Preserved cmd.exe's raw /c command-line quoting, disposed the semaphore, documented the six-second maximum lookup delay, and corrected the Japanese README.
- [x] Claude's split code/documentation review found gaps for loader/TLS/Git-control variables, dotted keys under [mcp_servers], percent characters in .cmd paths, FAQ heading structure, and the CLI version example. Added exact environment-variable exclusions, recognized root-table dotted keys, skipped unsafe percent-containing script paths, restored the FAQ question/anchor pattern, and aligned the template example with CLI 0.171.0.
- [x] Claude's final split review found no actionable findings in the implementation, bilingual documentation, or English-only issue form.
- [x] The Release solution build completed with 0 warnings and 0 errors. Tests were not run.
- [x] Published the approved bilingual plan and updated both Wiki Home indexes. [English page](https://github.com/kkamegawa/vsextensionforcodex/wiki/mcp-authentication-diagnostics) and [Japanese page](https://github.com/kkamegawa/vsextensionforcodex/wiki/mcp-authentication-diagnostics_ja) are live.
- [x] Manually validated public routes, both Home tables, paired dates, and plan dates in PowerShell. The skill's Python validator could not run because Python was unavailable and interpreter download was blocked.

### 2026-12-07: MCP environment regression-test follow-up

- [x] Added deterministic Core tests for MCP config candidate discovery, environment-reference extraction, incomplete reads, config-derived forwarding, evaluation overrides, and unsafe-name rejection.
- [x] Ran targeted Release Core tests for `McpEnvironmentVariableConfigReaderTests` and `CodexProcessHostTests`: 27 passed, 0 failed, 0 skipped. The Release solution build completed with 0 warnings and 0 errors.
- [x] Full Claude review found two low-severity issues with loader-name filtering and multiline config scanning. Narrowed the loader exclusions, tracked multiline values, and added regression coverage. Claude's final review found no actionable findings; its conditional comment-parsing note was verified against `FindUnquotedEquals`.

### 2026-12-07: PR #382 Copilot review follow-up

- [x] Addressed the actionable Copilot review feedback for MCP config discovery, effective environment-reference extraction, bounded subprocess cleanup, UTF-8 query output, WebSocket diagnostic stages, and safe handling of short server names and secret values.
- [x] Serialized local and remote process start/stop ownership, retained secret-redaction leases through stderr completion, and made disposal terminal so a queued start cannot recreate a process after disposal.
- [x] Added regression tests for config discovery deadlines and contention, partial references, inline MCP tables, supported server-name punctuation, UTF-8 query output, short-secret boundaries, output-lease lifetime, disposal, and WebSocket stage classification.
- [x] Claude's final review found no actionable issues. The Visual Studio extension lifecycle follow-up review also found no remaining disposal race.
- [x] The final Release solution build completed with 0 warnings and 0 errors. The full Release Core suite passed 903 tests, skipped 5 environment-dependent symbolic-link tests, and had 0 failures.

### 2026-12-12: Codex CLI 0.175.0 support (#384–#389)

Tracking: [Issue #384](https://github.com/kkamegawa/vsextensionforcodex/issues/384) and child issues #385–#389. Approved plan: [Codex CLI 0.175 support](https://github.com/kkamegawa/vsextensionforcodex/wiki/codex-cli-0-175-support).

- [x] Set 0.175.0 as the target and 0.171.0 as the minimum. Keep stable 0.170.x eligible unless a required operation is proven incompatible.
- [x] Updated the contract manifest, version gates, package hashes, installer pins, CI/release metadata, and English/Japanese setup guidance. x64 app-server startup passed for 0.170.0, 0.171.0, and 0.175.0 with all four configured sandbox modes.
- [x] Compared stable and experimental schemas for 0.171.0–0.174.0 against 0.175.0 and verified stable/experimental method surfaces for 0.170.0–0.175.0.
- [x] Added thread-scoped provider usage and monthly spend, informational managed `requirements.allowLocal` diagnostics, and read-only staged/unstaged/untracked worktree changes with bounded diffs.
- [x] Claude review hardened worktree inspection against repository and submodule content filters, ignored nested untracked repository directories without hiding other changes, corrected rename-path ownership, and fixed request-generation, cancellation, and UI-thread state updates.
- [x] Final Release solution build passed with 0 warnings and 0 errors. Core tests passed 998 with 5 environment-dependent skips; UI tests passed 844 with 1 environment-dependent skip. Contract manifest validation and diff whitespace checks passed.
- [x] Bedrock live evaluation and enterprise live evaluation are waived by the user and remain unverified.
- [ ] Run the native Windows Arm64 startup checks and GitHub CI for the published branch. CI compatibility jobs are limited to the supported minimum 0.171.0 and upper endpoint 0.177.3.
- [ ] Complete Visual Studio Experimental Instance display/accessibility checks. Windows-to-Linux live verification is waived and remains unverified; remote worktree diff is tracked separately in #392.
- [ ] Keep #389 and parent #384 open until the remaining integrated acceptance evidence is recorded.

### 2026-12-12: PR #390 Copilot review follow-up

- [x] Addressed the 13 previously unresolved Copilot threads covering atomic usage publication, worktree request scope and reset behavior, provider-scoped usage reads and notifications, custom-provider availability, bounded rate-limit merges, and the outer spend-control flag.
- [x] Release solution build passed with 0 warnings and 0 errors. Release Core tests passed 1,007 with 5 environment-dependent skips and 0 failures; Release UI tests passed 863 with 3 environment-dependent skips and 0 failures.
- [x] This local build used the cached 0.171.0 schema output because the pinned 0.171.0 CLI executable was unavailable. The schema-cache validator was bypassed for this local build only; no generated schema cache or validation bypass is committed.
- [x] GitHub Actions CI run #504 passed for the PR #390 review implementation: contract-manifest, 0.171.0/0.177.3 schema generation and verification, Release build, Core/UI tests, and ARM64 smoke check.
- [ ] Visual Studio Experimental Instance acceptance remains pending. Windows-to-Linux live verification remains waived and unverified; remote worktree diff is tracked separately in #392.
### 2026-12-12: GPT-6.3 Astra on Windows x64

- [x] Verified the official 0.177.1 and 0.177.3 Windows x64 package and executable digests. The PR #390 Worker reached Ready and returned a visible Astra model with each version. Each App Server completed a short Astra text turn using ChatGPT sign-in in an ephemeral thread.
- [x] Documented the Astra minimum of 0.177.1 and the Windows x64 recommendation of 0.177.3 under the 0.175.0 release validation target tracked by #385. Visual Studio rendering, Windows Arm64 and remote sessions remain unverified for Astra.
