# design.md — アーキテクチャ設計決定記録

Session 1・2 での実装・修正作業から得た設計決定と教訓をまとめる。
次のセッション（Codex 等）へ引き継ぐための参照資料。

---

## 1. プロジェクト構成

| プロジェクト | TFM | 役割 |
|---|---|---|
| `Codex.VisualStudio.Extension` | net10.0-windows10.0.22621.0 | OOP 拡張本体（コマンド・ツールウィンドウ・ViewModel・`WorkerBridge`） |
| `Codex.VisualStudio.Worker` | net10.0 | app-server の仲介プロセス。`codex app-server` を起動・接続し、セッション・承認・秘匿化を担う |
| `Codex.VisualStudio.Contracts` | net10.0 | Extension↔Worker 間 RPC 契約 |
| `Codex.AppServer.Protocol` | net10.0 | Codex app-server JSON-RPC のトランスポートとメッセージ |
| `Codex.AppServer.Fake` | net10.0 | テスト用フェイク app-server |
| `Codex.AppServer.Poc` | net10.0 | app-server 接続の検証用コンソール |

対象は Visual Studio 2026 18.12 以降（amd64・arm64）と .NET 10 だけである（[ADR-022](adr/ADR-022-visual-studio-2026-dotnet-10.md)）。in-proc のコンポーネントは持たない。

---

## 2. OOP 拡張の設計決定

### 2.1 Microsoft.VisualStudio.Extensibility SDK を採用した理由

- Visual Studio 2026 の推奨拡張モデル。OOP 拡張は .NET 10 で動作し、クラッシュ時に VS 本体を道連れにしない。
- `RemoteUserControl` / Remote UI でツールウィンドウを VS の WPF プロセスにレンダリングできる。
- `Command`、`ToolWindow` 等を `[VisualStudioContribution]` 属性で宣言的に登録できる。

### 2.2 ExtensionConfiguration.Metadata は必須

OOP モード（`RequiresInProcessHosting = false`）では `Metadata` が `null` だと
CEE0028（コンパイル時評価エラー）で失敗する。最低限の設定：

```csharp
public override ExtensionConfiguration ExtensionConfiguration => new()
{
    Metadata = new(
        id: "<publisher>.<name>.<guid>",      // 実際の値は CodexExtension.cs の ExtensionIdentity.Id を参照
        version: ExtensionAssemblyVersion,   // 基底クラスのプロパティ
        publisherName: "<publisher>",         // 実際の値は ExtensionIdentity.PublisherName を参照
        displayName: "Codex for Visual Studio",
        description: "AI coding assistant powered by OpenAI Codex."),
};
```

実装は `CodexExtension.cs` で `ExtensionIdentity` の `MoreInfo`・`License`・`Icon`・`Tags` も設定する。
本拡張は in-proc hosting を使わないため、`RequiresInProcessHosting` は既定の `false` のままにする。

### 2.3 アセンブリ名と SDK 基底クラス名の衝突

`RootNamespace = "Codex.VisualStudio.Extension"` のとき、
`Extension`（SDK の基底クラス `Microsoft.VisualStudio.Extensibility.Extension`）が
アセンブリと同じ名前空間で解決されず CS0118 になる。

**対処**: エイリアスを使う。

```csharp
using VSX = Microsoft.VisualStudio.Extensibility;

[VSX.VisualStudioContribution]
internal sealed class CodexExtension : VSX.Extension { ... }
```

### 2.4 CA1416（プラットフォーム互換性）の抑制方法

`Microsoft.VisualStudio.Extensibility` SDK の型は「Windows 8.0 以降」とマークされている。
OOP プロセスが `net10.0-windows10.0.22621.0` をターゲットにしているのに
`TreatWarningsAsErrors=true` のため CA1416 がエラーになる。

**対処**: Extension エントリポイントファイルにアセンブリ属性を一度だけ宣言する。

```csharp
// CodexExtension.cs
[assembly: SupportedOSPlatform("windows10.0.22621")]
```

これでプロジェクト全体が Windows 10 以降限定と宣言され、CA1416 が解消する。

### 2.5 コマンド表示名のローカライズ

SDK は `CommandConfiguration` のコンストラクタに生文字列リテラルを渡すと
CEE0027 でエラーにする。

**対処**: `%キー%` 形式 + `string-resources.json` を使う。

```csharp
// Commands/ShowCodexWindowCommand.cs
public override CommandConfiguration CommandConfiguration
    => new("%ShowCodexWindowCommand.DisplayName%")
    {
        Placements = [CommandPlacement.KnownPlacements.ToolsMenu],
    };
```

```json
// string-resources.json（プロジェクトルートに配置）
{
  "ShowCodexWindowCommand.DisplayName": "Codex"
}
```

### 2.6 XAML は EmbeddedResource として埋め込む

`UseWPF=true` を設定すると SDK は XAML ファイルを自動的に `<Page>`（BAML コンパイル）として扱う。
ただし `EnvironmentColors`（`Microsoft.VisualStudio.Shell.15.0` 由来）等 VS 固有型は
Extension プロジェクトで参照できないため、BAML コンパイル時に MC3050 が出る。

**対処**: BAML コンパイル対象から除外して生 XML として埋め込む。

```xml
<Page Remove="ToolWindows\ChatToolWindowContent.xaml" />
<EmbeddedResource Include="ToolWindows\ChatToolWindowContent.xaml">
  <LogicalName>Codex.VisualStudio.Extension.ToolWindows.ChatToolWindowContent.xaml</LogicalName>
</EmbeddedResource>
```

`RemoteUserControl` の SDK がランタイムに VS の WPF プロセスで XAML をロードするため、
`EnvironmentColors` 等は正常に解決される。

**XAML のルート要素は `DataTemplate`**（`x:Class` なし、コードビハインドなし）。
`DataContext` は SDK が `RemoteUserControl` のコンストラクタ引数から自動バインドする。

### 2.7 sealed を付ける

`Extension`・`Command`・`ToolWindow` サブクラスは、外部から継承されないなら `sealed` にする。
`TreatWarningsAsErrors=true` のもとで CA1852 がエラーになるため。

---

## 3. ビルド設定の決定

### 3.1 experimental instance への自動デプロイ

```xml
<!-- Codex.VisualStudio.Extension.csproj -->
<DeployExtension Condition="!('$(BuildingInsideVisualStudio)' == 'true'
                              and '$(Configuration)' == 'Debug')">false</DeployExtension>
<VSSDKTargetPlatformRegRootSuffix>Exp</VSSDKTargetPlatformRegRootSuffix>
<StartArguments>/RootSuffix Exp /log "$(VisualStudioActivityLogPath)"</StartArguments>
```

- VS 内 Debug ビルド → `DeployExtension = true`（VSSDK 既定）→ Exp インスタンスへ自動配置。
- コマンドライン / CI / Release ビルド → `false` → 配置なし。
- `Directory.Build.props` に `DeployToExperimentalInstance` を書いてはいけない（全プロジェクトに漏れる）。

### 3.2 Central Package Management

`Directory.Packages.props` でバージョンを一元管理。各 `.csproj` では `Version=` を省略する。

```xml
<PackageVersion Include="Microsoft.VisualStudio.Extensibility" Version="18.12.*" />
<PackageVersion Include="Microsoft.VisualStudio.Extensibility.Sdk" Version="18.12.*" />
<PackageVersion Include="Microsoft.VisualStudio.Extensibility.Build" Version="18.12.*" />
```

- 上の `18.12.*` は系列を示す表記で、実際の `Directory.Packages.props` には `nuget-validate` で検証した 18.12 系列の正確なバージョンを固定する。
- Visual Studio SDK 系パッケージは Visual Studio 2026 18.12 に対応するバージョンにそろえる。.NET 8 互換のためのバージョン固定は行わない。
- `Sdk` と `Build` は `<PrivateAssets>all</PrivateAssets>` を付ける（ビルド専用ツール）。
- テストプロジェクトが Extension を ProjectReference で参照すると NU1603 が出る（安全な警告）→ `<NoWarn>` で抑制。
- `Microsoft.Extensions.DependencyInjection.Abstractions` のバージョン競合（MSB3277）は
  `<MSBuildWarningsAsMessages>` で抑制できる。

### 3.3 VSIX マニフェスト（source.extension.vsixmanifest）

VSIX マニフェストは Extensibility SDK がビルド時に生成する。ソース管理下の `source.extension.vsixmanifest` は持たない。

- `InstallationTarget` は amd64・arm64 の両アーキテクチャで、バージョン範囲は `[18.12,)` とする。上限は開放し、将来の VS をブロックしない。
- `DotnetTargetVersions` は `net10.0` とする。
- `Prerequisite` の `Microsoft.VisualStudio.Component.CoreEditor` は `[18.0,)` とする。Visual Studio 18.12.1 Stable に含まれる Core Editor は 18.11 系であり、コンポーネントと IDE 本体にはそれぞれのバージョン条件を適用する。
- IDE と .NET の対象は Extensibility SDK とターゲットフレームワークから生成する。Core Editor の条件はパッケージ作成前に指定し、`scripts/Test-VsixContents.ps1` で VSIX 内の XML と JSON の両方を検査する。
- Preview 段階は `<Preview>true</Preview>` を追加する。

### 3.4 Development and release version precedence

`Directory.Build.props` sets the default `VersionPrefix` to `0.6.2`, the current development
version after the published `v0.6.0` release. This keeps F5 deployments in the Experimental
Instance newer than the installed release with the same extension identity. Release builds
continue to pass an explicit `-p:Version` derived from the release tag; that command-line
property takes precedence over the development default and determines the packaged VSIX version.

---

## 4. ワーカーの埋め込み

Extension プロジェクトの MSBuild ターゲットで Worker を VSIX に含める。

```xml
<Target Name="BuildCodexWorker" BeforeTargets="GetVsixSourceItems">
  <MSBuild Projects="../Codex.VisualStudio.Worker/Codex.VisualStudio.Worker.csproj"
           Targets="Build" Properties="Configuration=$(Configuration)" />
  <ItemGroup>
    <VSIXSourceItem Include="../Codex.VisualStudio.Worker/bin/$(Configuration)/net10.0/**/*.*"
                    Exclude=".../**/*.pdb">
      <VSIXSubPath>Worker/%(RecursiveDir)</VSIXSubPath>
    </VSIXSourceItem>
  </ItemGroup>
</Target>
```

`WorkerBridge` starts the packaged `Worker/Codex.VisualStudio.Worker.dll` through the
`dotnet.exe` beside the Extension's active .NET runtime. If that host is unavailable,
it starts the packaged Worker apphost. The Extension and Worker communicate through a
named pipe and StreamJsonRpc. This avoids apphost runtime discovery in the Visual Studio
debug environment while retaining support for runtime layouts without a `dotnet.exe` host.
The Worker is framework-dependent and targets `net10.0`, so it runs on the .NET 10 runtime that
Visual Studio 2026 provides. It keeps the default `RollForward` policy, `Minor`: it runs on the
newest installed .NET 10 patch and never on another major version. The apphost fallback uses the
machine-wide .NET 10 runtime under the same policy.

For local JSONL and remote WebSocket transports, the receive path resolves client responses
immediately. A bounded single-consumer queue delivers notifications in wire order and starts
server requests after earlier notifications complete. Notification handlers may then await a
new app-server request, such as `account/read` after `account/updated`, without blocking its
response on the receive path.
If any read, parse, notification, or write pump stops with an unexpected exception, the
connection closes with that exception: outstanding requests fail with a connection-closed error
and `Closed` triggers the normal reconnect path. A notification handler failure, including a
request timeout, is caught by the notification pump and reported as an error event, so later
notifications are still delivered. An `account/read` timeout reports the account as Unavailable
instead of leaving it at Checking.

---

## 5. テストプロジェクト構成

| プロジェクト | TFM | 備考 |
|---|---|---|
| `Codex.VisualStudio.Core.Tests` | net10.0 | プロトコル・ロジックのユニットテスト |
| `Codex.VisualStudio.Ui.Tests` | net10.0-windows10.0.22621.0 | ViewModel のユニットテスト |

UI テストは Extension への ProjectReference を持つため `UseWPF=true` が必要。
NU1603・MSB3277 を `<NoWarn>` / `<MSBuildWarningsAsMessages>` で抑制する。

---

## 6. 既知の問題・今後の検討事項

| 項目 | 状態 | 優先度 |
|---|---|---|
| `CommandPlacement.KnownPlacements.ToolsMenu` を使用中 → View メニューへ移動したい場合は `CommandGroupConfiguration` + `GroupPlacement.VsctParent(...)` で実装 | 暫定 | 低 |
| `WorkerBridge` が Extension 内にある → 将来 Worker プロセスに移動して責務を分離 | 暫定 | 中 |
| `ChatViewModel.OnUiAsync` の `Application.Current?.Dispatcher` → OOP プロセスでは null になるため直接実行（意図的） | 正常動作 | — |
| DI コンテナへの `AppServerClient` / `CodexSessionService` 登録 → Phase 1 未完了 | 未着手 | 高 |

## 7. Approval mode picker

The Agent composer exposes typed approval options whose display text is separate from the
stable IDs `ask`, `auto`, `full`, `custom`, and `permission:<id>`. Remote UI synchronizes the
selection with `SelectedValuePath=Id`. Chat mode keeps its fixed read-only behavior and disables
the picker while exposing the reason through the adjacent mode control's accessibility help.

A saved permission profile is represented by a bounded loading placeholder until the capability-
gated catalog completes. Only a complete successful catalog may fall back to Custom when a profile
is missing; transient failures and truncated responses preserve the saved ID. Full access must be
confirmed because it disables the Codex sandbox and normal approval prompts. Moving from any turn
override to Custom starts a new thread because omitted overrides do not reset an existing thread.

## 8. Bounded command-output projection

Command output crosses two independently bounded stages. The Worker batches deltas and caps its
visible stream at 2 MiB, while the extension keeps a separate 2 MiB-character sanitized buffer that
is never serialized as a Remote UI member. `ChatItemViewModel.Text` is only the current projection:
the complete short output, a three-logical-line/4,096-character collapsed preview, or the buffered
full output after explicit expansion.

The projection counts CRLF as one break across delta boundaries and preserves empty logical lines.
After the preview boundary is reached, hidden deltas update only small summary properties unless the
preview itself changes. Truncated output uses non-exact buffered-output wording because the overflow
file can contain additional lines that the extension does not scan.

The Remote UI uses a standard WPF `Expander` with a TwoWay expanded-state binding, Visual Studio
dynamic theme resources, UI Automation name/help text, non-wrapping monospace text, and horizontal
scrolling. No custom or third-party control is required.

## 9. Reasoning effort and service-tier pickers (contract version 13)

The composer exposes model-aware Reasoning and Speed pickers after the model selector. Their first entry is `Default`, which omits the turn override and inherits Codex configuration. A concrete selection persists only its canonical catalog ID. When a selected model does not support that ID, the UI temporarily displays `Default` without overwriting the saved preference.

Hidden default models remain absent from the normal model catalog but are represented by `ListModelsResult.DefaultModelInfo`. This preserves reasoning and service-tier capabilities when the default model ID is injected into the picker. Every app-server name and description passes through `SafeMarkdownService` before it reaches Remote UI, while server ordering, canonical casing, and case-insensitive deduplication are retained.

Contract version 13 adds explicit presence flags for effort and service tier. The Worker can send an omitted property to inherit configuration, an explicit null to clear a sticky thread override, or a canonical value. Effective settings are tracked after start, resume, fork, turn start, and thread-settings updates.

`/reasoning` and `/fast` are thread-scoped one-turn overrides consumed only after `turn/start` succeeds. The following turn explicitly restores the persistent selection or captured effective value, including null. Normal and direct Plan turns share the same resolvers.

## 10. Usage presentation and freshness

The signed-in header exposes one Usage flyout backed by `UsagePresentation`. It converts the
app-server's used percentage into a clamped remaining percentage, recognizes the five-hour and
weekly windows, formats reset values as Unix seconds, and sanitizes bounded credit text before it
crosses Remote UI. Missing usage percentages and ambiguous multi-limit maps are not presented as
zero usage.

Usage freshness is scoped to a connection generation and a monotonic push version. The first
signed-in Ready state fetches once, and a Busy-to-Ready transition by itself does not fetch. Each
`TurnCompleted` event and each completed `context/compacted` event are explicit usage-consumption
boundaries: both force a rate-limit read even inside the 60-second TTL so the header and flyout
reflect the completed turn or compaction. Opening the flyout still refreshes only after the TTL.
Disconnect, sign-out, and disposal invalidate the snapshot; failed forced reads keep the last
successful snapshot eligible for a later retry. A turn that ends via a transport-level failure
reports `Degraded` rather than `TurnCompleted`, so no forced read is attempted there — the last
successful snapshot stays visible until reconnection restores `IsUsageAvailable`.
The Usage and History flyouts are mutually exclusive; the Usage popup cycles Tab focus after focus
enters its content, closes with Escape from either the host or popup, uses Visual Studio dynamic
theme resources, and exposes automation names and help text. Raw Remote UI cannot run VS-side
`Popup.Opened` code to transfer keyboard focus; guaranteed opening focus would require an in-process
WPF host.

## 11. Empty solution scaffolding

When the resolved workspace contains no solution or project, the default scaffold choice creates
only `ROOT/<Name>.slnx`. The generated solution is an empty SLNX document with UTF-8 BOM and CRLF
line endings. It deliberately omits `src`, project files, and source files so Codex can shape the
workspace without inheriting an arbitrary application template.

The operation remains non-destructive: an existing solution is never overwritten, and the separate
file-based app choice continues to create only a root-level `Program.cs` without a solution or
project. The generated empty document must remain parseable as XML and accepted by the pinned
`.NET` SDK's `dotnet sln` command.
## Unified slash menu and skill boundary (Issue #140)

The Extension uses one non-popup, virtualized ListBox for the eight built-in candidates and every
distinct skill identity safely accepted by the Worker. ADR-008's 200-skill input bound remains the
security limit, but there is no separate UI cap: empty and filtered queries can render all accepted
enabled and disabled rows. `IsTruncated` produces a passive Worker-truncation row and never a claim
that the catalog is complete. Skill selection is not `SlashCommands.ActiveCommand`: it creates one
`PendingSkill` chip while the normal composer remains visible. Accepting a live row resolves an
opaque selection key against the current `(Name, Scope, Path)` snapshot and clears only the slash
query.

Worker contract v18 preserves the force-reload and exact identity validation before
`turn/start`; only `{ type: "skill", name, path }` is serialized to App Server. Scope and raw
path never enter Remote UI-bound data. Remote skill paths remain server-owned identifiers and
are not probed on the Visual Studio host. Busy and approval-waiting states permit chip changes,
but pending skills disable send/steer until removal or successful start.

The live `skills/list` response is the catalog system of record. The Worker owns a 60-second
memory snapshot for the captured owner partition. `skills/changed` invalidates it, and sticky
`-32601` remains distinct from an empty catalog. Owner replacement clears every catalog and
rejects late refresh results. The v2 persistent store keys by workspace and owner partition,
with 200 skills, 4 MiB per partition, 24-hour hard expiry, 64 MiB total, LRU cleanup, atomic
replacement, and bounded cross-process locking. Default prompts, dependency values, icons,
raw JSON, and Remote UI selection IDs are excluded. The pinned account contract cannot prove
stable owner identity, so current local and remote sessions bypass disk reads and writes and
never reuse v1 workspace-only snapshots. A stale catalog cannot authorize a turn.

Metadata is untrusted display data: brand colors accept only normalized `#RRGGBB` and are applied
as a narrow accent that must fall back to Visual Studio theme resources under High Contrast,
default prompts are redacted/bounded and require an explicit empty-composer button, and
dependencies are plain-text badges with no execution or installation behavior. Metadata that has
no Remote UI surface is not carried across the contract, so `dependencies.tools` and the
`iconSmall` presence flag belong in the contract only once their surface exists. The icon spike is
gated; until a Remote UI image/cache containment proof exists, the presentation uses a fixed glyph
and exposes no raw icon path.

## 12. Connection target, profiles, and diagnosis

The detailed contract is defined in [Secure Remote App Server Connection](secure-remote-connection-design.md)
and its [Japanese translation](secure-remote-connection-design_ja.md). The Extension talks to its local
Worker; local stdio is the default and a saved enabled remote profile explicitly opts into WebSocket.

The toolbar reports the Worker-confirmed target and generation. `Target` identifies the intended target
while Disconnected/Connecting/Degraded; only Ready/Busy/WaitingForApproval is labeled `Connected`.
A local process ID is shown only for an owned child process. Remote state never claims a server PID.
The connection flyout retains Usage/History mutual exclusion, Escape, trapped Tab navigation, Visual
Studio dynamic theme resources, automation names, and a polite status live region.

The flyout follows the user's tasks:

1. Target and independent diagnosis: the selected saved enabled profile has `Check health` and separate
   `/healthz` and `/readyz` results. Labels identify the checked profile, observation time, and authority-root
   scope. A profile with a routing path shows `Route not verified`; a root response does not establish that
   the routed App Server, authentication, RPC, or any feature is available. The active target's actual RPC
   state is shown independently; an inactive checked target is `Not connected`.
2. Saved profile list with Add/Remove, Preview guidance, and explicit unsaved/disabled markers.
3. Selected profile editor: Name, Endpoint, Token file path, Local root, Server root, Enabled, then Save.
4. Validation/apply status, `Connect with this profile`, and `Use local app-server`.

Save validates only metadata through the endpoint-only `RemoteEndpointPolicy` in Contracts: endpoint
scheme/host/URI policy, both roots, unique name, and a nonempty syntactically valid local absolute token-file
path for an enabled profile. Save never reads the token or tests existence/readability. The Worker checks
existence, readability, strict UTF-8, length/size, and bearer format immediately before every handshake.
The UI carries only the file path. Unsaved/disabled profiles cannot apply or issue diagnostic requests;
this enforces explicit opt-in and prevents requests to unvalidated editor input. Health itself requires no
credential-file read or authentication header.
The Worker independently refuses a remote connection missing either root, and existing attachment
checks reject local paths outside the configured local root before `turn/start`.

Save, rename, disable, and delete change eligibility for future connections; they do not change the active
socket or silently fall back to local. The active target remains visible independently of edited/selected
configuration. An explicit reconnect reloads saved settings by the applied profile name and requires the
same canonical endpoint, token-file path, roots, enabled state, and metadata fingerprint as the applied
snapshot. Missing, disabled, changed, or unsaved matching profiles are refused with guidance to apply a
saved profile or choose local. Token-file content rotation is reflected by rereading the matching path.
All same-instance profile/settings mutations (including selection persistence, Save, rename, enable/disable,
delete, and explicit local switch) and reconnect validation/dispatch are serialized; the Worker additionally
checks the expected generation and immutable metadata under its own transition gate.

`Connect with this profile` explicitly applies saved metadata even while Ready, but is disabled during a
transition, active turn, or pending approval. Selecting a row does not apply it. `Use local app-server`
explicitly selects and connects the local process. Diagnostic progress cannot update Worker readiness,
start a remote socket, or replay a mutation. Selection, saved metadata changes, and generation retirement
cancel/clear diagnostic snapshots so late checks cannot overwrite another target.

On a remote close or two silent liveness timeouts, the Worker retires only that current generation and
publishes Degraded. The degraded remote action is `Reconnect remote app-server` through `worker/reconnect`;
`worker/restart` is rejected for remote targets with a typed operation-rejection error before any stop.
The local action is `Restart local app-server`. Connect/reconnect/close are serialized and pending
requests finish on retirement; stale close notifications cannot overwrite a newer Ready state.

Remote mode remains Preview until Issue #153 is complete and upstream WebSocket support is no longer
experimental. Issue #152 supplies account/principal state isolation as specified in section 14. Health diagnosis and the bounded, allowlisted overload retry
contract are available independently of that limitation. Automatic reconnect/history recovery remains
tracked by Issue #153; a failed liveness check does not resend user input or reconnect automatically.

## 13. Interrupt diagnostics

Stopping a turn sends `turn/interrupt`; the app-server may still finish in-flight output before it
sends `turn/completed`. The transcript does not distinguish an interrupted completion, so the
diagnostics log records the stop timeline instead: the Extension writes the click
(`Interrupt requested by user`), and the Worker writes the request, its acknowledgement with the
elapsed time, and, for the interrupted turn only, the final `turn.status` with the time from the
request to the completion. Pending stop timestamps are keyed by connection generation, thread, and
turn, and are cleared on reinitialization so a lost completion cannot accumulate state. The lines
contain only server-assigned thread/turn identifiers and timings.

### Goal Stop — Issue #174

An Active Goal exposes Stop as the composer primary action, including between turns and during automatic continuation. A user Stop attempts a status-only Goal pause first; after that attempt, the same explicit action authorizes interrupting the latest running turn for the same thread without another confirmation. Best-effort interruption continues if pausing failed or has an unknown outcome. Goal state and both operations remain scoped to owner, connection generation, and thread. A successful pause is retained if interruption fails; a failed pause is never presented as Paused. Ordinary no-Goal interruption keeps its existing local-start restriction. The full contract, queue barrier, failure handling, and UI rules are in the [English design](goal-stop-design.md) and [Japanese translation](goal-stop-design_ja.md).

Decision history:

| Date | Previous decision | Current decision | Reason and approval evidence |
|---|---|---|---|
| 2026-10-11 | Goal state did not control the composer; only the ordinary Extension-started-turn interrupt action was available. | An Active Goal exposes an explicit Stop that attempts status-only pause, then interrupts the latest same-thread running turn even when pause fails or is uncertain. | Issue #174 adds Goal control while preserving the ordinary interrupt restriction; the user approved its implementation plan in this conversation on 2026-10-11. |

### Ordinary Interrupt eligibility — Issue #210

Without an Active Goal, Interrupt is offered only for the selected, joined thread's current turn when the status is Busy or WaitingForApproval and the Extension holds local-start proof for that exact owner, connection generation, thread, and turn. Proof comes from the StartTurn response of a composer send, a question-answer follow-up, or a direct `/plan <prompt>`. When the response is lost after dispatch (delivery outcome unknown), the `turn/started` notification on the same owner, connection generation, and thread identifies the turn: one observed while the request was pending, otherwise the next one. A newer local start on that thread supersedes the lost start, so a later turn is never attributed to it. Proof survives temporary idle or different-turn statuses and question waits, is retired by that turn's completion (a completion that precedes the proof prevents it), and is cleared on owner or connection changes, Disconnected, and Degraded. Active, completed, and pending records are bounded. Turns started by other clients remain ineligible. Eligibility changes are pushed to Remote UI, and a diagnostic line records only the connection state and eligibility booleans when they change.

Decision history:

| Date | Previous decision | Current decision | Reason and approval evidence |
|---|---|---|---|
| 2026-10-14 | A start whose response was lost after dispatch never received local-start proof, so its turn could not be interrupted. | The `turn/started` notification on the same owner, connection generation, and thread adopts the lost start's turn until a newer local start supersedes it. | Code review of Issue #210 found the user could not stop a turn they had just sent; the user chose this adoption rule in this conversation on 2026-10-14, accepting the small risk of attributing a concurrently started external turn. |

## 14. Path mapping and connection state isolation

[Path mapping and connection state isolation](path-state-isolation-design.md) and its
[Japanese translation](path-state-isolation-design_ja.md) define the accepted Issue #152
boundary. Local/server path domains use a single component mapper and physical local-root
validation. Every cache, grant, selected conversation, draft, and asynchronous result belongs
to a captured owner partition and connection generation. The pinned account contract cannot
prove a stable account for every provider, so those owners use volatile partitions instead
of sharing workspace-only persisted skill state. Account/principal replacement retires the
previous remote socket before new-owner state is activated. A logout or sign-in started by the
owner then connects a new owner automatically; an unsolicited account change ends in Degraded.

## 15. Connection and history recovery

The [Issue #153 design](connection-history-recovery-design.md) and its
[Japanese translation](connection-history-recovery-design_ja.md) define connection
and history recovery. Worker contract v19 adds bounded history and attachment
metadata reads. An Extension-owned coordinator recovers transient failures with
five bounded attempts. It preserves the active owner boundary in section 14:
only an isolated, in-memory old-owner draft may survive retirement, and explicit
connection/conversation review is required before copying it into the composer.
Restoration and sending are separate actions. A first Worker start that
times out or loses its transport is recovered the same way, without a
recovery draft or conversation selection because no owner existed yet.

Decision history:

| Date | Previous decision | Current decision | Reason and approval evidence |
|---|---|---|---|
| 2026-11-04 | A failed first Worker start ended in Degraded after a 15-second pipe wait, with no retry, and the status detail kept "Checking account...". | The pipe wait is 30 seconds and cancellable; a timeout or transport failure on the first start runs one bounded recovery episode, and the status detail shows the connection message. | A cold Worker start during solution load in the Experimental Instance exceeded 15 seconds and left the tool window unresponsive; the user approved adding first-start recovery to the design in this conversation on 2026-11-04. |

History uses bounded read-only pages and generation-stamped notification
merging. Joining a conversation remains an explicit resume action. Attachment
notifications identify membership changes; bounded list reads supply metadata.
Operations with uncertain delivery are never replayed automatically.
## 16. Questions, permissions, and MCP interaction

[Questions, Permissions, and MCP Interaction Design](interaction-design.md) and its
[Japanese counterpart](interaction-design_ja.md) define the Issue #154 interaction contract.
The Worker contract is v20; allocate the next available version at merge time if the branch
contract changes before integration. CLI, SDK, and runtime versions remain pinned.

App-server questions, permissions, command approvals, and MCP elicitation are independent
pending interactions. The Worker retains the upstream JSON-RPC ID and original wire values;
the Remote UI receives owner/generation-scoped request identities and sanitized display data.
The chat presents each pending interaction in its own card while the turn and regular composer
remain independent. This card collection is separate from the protocol receive pump: notifications
and requests continue to follow the bounded wire-order dispatch rules in section 1. Explicit
submission is required; defaults, focus, and selection do not answer a request. Opaque choice IDs
are mapped to original server values only in the Worker.

Responses are validated against the captured request before the Worker atomically claims its
completion. Answer, cancel, timeout, external resolution, disconnect, and generation retirement
race to at most one response. Resolved and stale requests receive no response, and uncertain
response delivery is never retried. MCP elicitation is keyed by request identity even without a
turn ID.

Question cards support blocking and non-blocking prompts, free text, and “Other”. Secret-marked
input and unsupported native user-verification requests are rejected before their sensitive
payloads reach the Remote UI. Their visible refusal reason contains no challenge, proof, or secret.
Native verification success remains deferred until upstream supports Windows and this extension's
client identity.

Permission approval returns only a subset of requested network/file permissions, scoped to the
turn by default; session persistence requires an explicit choice. Command approval retains every
server-provided choice and its associated permission or rule changes. Neither a permission grant
outside the request nor a rule change disguised as ordinary acceptance is allowed. Destructive
operations continue through the existing approval policy.

MCP form elicitation supports string, number, integer, boolean, single-choice, and multiple-choice
fields with UI- and Worker-side validation. Unsupported extension schemas are refused with a safe
reason and are not advertised as supported. Authorization URLs are Worker-validated and opened
only after an explicit action. Browser launch alone does not prove authentication success. UI
dismissal ends only the local wait because MCP has no OAuth cancellation RPC, and a failed tool
call is never replayed after reauthentication.

For local stdio, the Worker advertises `explicitGatewayOauth` and successfully reads
`account/gatewayOAuth/read` after initialize for each connection before any authentication-required
RPC. A failed or unsupported gate blocks those RPCs and never falls back to automatic browser
authentication. Login, cancellation, changed notifications, and browser actions are bound to the
active owner and generation; the login wait does not block unrelated RPC dispatch. Remote
WebSocket profiles expose status and guidance only and never advertise or invoke Gateway login or
cancellation. Issue #153 owns bounded attachment metadata recovery; Issue #155 owns attachment
operations and presentation.

Implementation and verification tracking is recorded in [Issue #154](https://github.com/kkamegawa/vsextensionforcodex/issues/154) and child issues
[#165](https://github.com/kkamegawa/vsextensionforcodex/issues/165), [#166](https://github.com/kkamegawa/vsextensionforcodex/issues/166), [#167](https://github.com/kkamegawa/vsextensionforcodex/issues/167), and [#168](https://github.com/kkamegawa/vsextensionforcodex/issues/168).

## 17. Daily-use App Server features

[Daily-use App Server Features](daily-use-app-server-design.md) defines the approved Issue #155 design and its [Japanese translation](daily-use-app-server-design_ja.md). It targets CLI 0.159.1 with 0.155.1 regression fixtures, reuses the mapping/ownership, recovery, and interaction foundations from Issues #152–#154, and leaves CLI, SDK, runtime, and package versions unchanged. The Worker contract takes the next available version at merge time.

The design covers optional experimental plan deltas and bounded status notices; live-catalog input admission; explicit, unsandboxed shell execution behind confirmation and local policy; typed bounded results and action-time mapped file validation; client-owned saved attachment metadata and explicit operations; and local-Windows-only sandbox setup with truthful outcome states. It excludes daemon/worktree lifecycle, Realtime, dynamic tools, ExternalMessage, plugin import/editor, native verification success, and attestation.

Implementation and verification are tracked by [Issue #155](https://github.com/kkamegawa/vsextensionforcodex/issues/155), with the package plan in [daily-use-app-server-plan.md](daily-use-app-server-plan.md). Issue #156 remains the integrated release gate; missing screenshot evidence leaves visual acceptance incomplete.

## 18. Integrated release validation

[Integrated Release Validation](release-validation-design.md) defines the approved Issue #156 evidence classes and release-readiness rules, with a [Japanese translation](release-validation-design_ja.md) and a corresponding [implementation plan](release-validation-plan.md) ([日本語](release-validation-plan_ja.md)). It keeps Local-required Windows acceptance separate from External authenticated scenarios, preserves PR #170 as historical evidence, and carries the unfinished Issue #155 Experimental Instance acceptance into #156. This is a documentation/design update; the orchestrator, CI/release changes, and missing tests remain follow-up implementation.

日本語補足：[統合リリース検証設計](release-validation-design_ja.md)と[実装計画](release-validation-plan_ja.md)に、Issue #156 の検証区分と準備完了条件を記載する。Local-required の Windows 受入と External の実認証シナリオを分け、PR #170 を履歴証跡として保持し、Issue #155 の未完了な Experimental Instance 受入を #156 に引き継ぐ。統合 script、CI／Release 変更、不足 test は後続実装とする。

## Interaction theme colors and persistent Plan mode

The approved [design and plan](interaction-theme-plan.md) ([日本語](interaction-theme-plan_ja.md)) defines Visual Studio theme pairings for pending interaction cards and the persistent composer Plan mode control. Plan mode belongs to its conversation and owner, remains selected until explicitly unchecked, and sends an explicit default collaboration mode after disabling. It also shows Codex-style proposed plans with an implementation offer, limits Plan mode to Experimental API connections, and answers pending questions one at a time. Tracking: [Issue #192](https://github.com/kkamegawa/vsextensionforcodex/issues/192), with #193 for theme colors, #194 for Plan mode, #195 for proposed plans and Plan availability, and #196 for one-question-at-a-time cards.

## Codex App Server 0.162.1 support and MXC backend selection

The approved [design and plan](app-server-0-162-1-plan.md) ([日本語](app-server-0-162-1-plan_ja.md)) and [ADR-018](adr/ADR-018-app-server-0-162-1.md) ([日本語](adr/ADR-018-app-server-0-162-1_ja.md)) target CLI 0.162.1 with 0.159.1 as the regression fixture. Every goal mutation sends `origin: "user"`; MCP OAuth completion is matched by `loginId` with a server-name fallback for servers that omit it; skill paths are opaque catalog identifiers; partial answers, turn lineage and unknown error variants are read without contract changes. The local app-server can follow the Codex configuration, prefer MXC, or require MXC through allow-listed launch overrides that apply on the next local start and never reach remote profiles. Sandbox status reports the effective configuration and managed policy without claiming which backend ran a command. Tracking: [Issue #198](https://github.com/kkamegawa/vsextensionforcodex/issues/198), with #199 for the contract baseline, #200 for MXC, #201 for goal origin and OAuth, #202 for receive-side changes and #203 for validation and documentation.

## Current Codex App Server support

[ADR-026](adr/ADR-026-codex-cli-0-179-target.md) ([日本語](adr/ADR-026-codex-cli-0-179-target_ja.md)) and the [0.179 support design](app-server-0-179-design.md) ([日本語](app-server-0-179-design_ja.md)) define the 0.179 contract target, current recommendation policy, compatibility exception, and protocol changes. The 0.174 and earlier designs are historical snapshots.

## 19. Visual Studio SDK 18.12 search UI

[Visual Studio SDK 18.12 Search UI Design](vs-sdk-18.12-search-design.md) ([日本語](vs-sdk-18.12-search-design_ja.md)) defines the adoption of the Visual Studio `SearchBox` for conversation-history and transcript search, including Remote UI command-parameter synchronization and the decision to retain the existing JSON preferences because Unified Settings does not expose the required user/profile scope. Tracking: Issues #369–#372. The maintainer approved the Visual Studio 18.13 Insiders Experimental Instance checks for Issue #372 on 2026-12-03. Manual runtime validation on Visual Studio 18.12 remains unverified.

## Historical Codex App Server 0.169 feature phase

The [0.169 feature design](app-server-0-169-design.md) ([日本語](app-server-0-169-design_ja.md)) records the historical Phase 4 scope and its version policy as approved on 2026-11-16. That old minimum and tier table are superseded by current [ADR-025](adr/ADR-025-codex-cli-0-174-target.md) ([日本語](adr/ADR-025-codex-cli-0-174-target_ja.md)) and the [0.174 support design](app-server-0-174-design.md). The four feature groups remain tracked in #272 and #302–#305.
