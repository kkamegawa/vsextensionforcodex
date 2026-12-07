# plan.md — Codex for Visual Studio 拡張機能 実装計画

## 1. 概要

ローカルにインストールされた **Codex app**（`codex app-server`）を呼び出し、Codex に
コーディングを担当させる Visual Studio 2026（18.12 以降）専用の拡張機能を開発する。UI/UX は GitHub Copilot の
Visual Studio 拡張機能（チャットツールウィンドウ + インライン補完 + スラッシュコマンド）に
準拠する。

本拡張は OpenAI の [Codex App Server プロトコル](https://developers.openai.com/codex/app-server)
（JSON-RPC 2.0 over stdio）を C# クライアントとして実装し、`codex app-server` をサブプロセスとして
起動・制御する。

## 2. ゴール

1. ローカル `codex` CLI（`codex app-server`）をサブプロセスとして起動し、JSON-RPC で通信する。
2. GitHub Copilot 拡張と同等のチャット UI（ツールウィンドウ）を提供する。
3. Codex CLI がサポートするスラッシュコマンド（`/review`、`/compact`、`/goal` など）をサポートする。
4. 必要なスキル・プラグイン・エージェントを GitHub `awesome-copilot` から **Microsoft apm** で管理・インストールする。
5. 拡張開発用エージェント `tfsugjp/skills/.github/agents/visual-studio-extension.agent.md` を apm 経由で参照する。

## 3. 技術スタックと制約

| 項目 | 決定 | 備考 |
|------|------|------|
| 拡張本体ランタイム | **.NET 10** (OOP) | `Microsoft.VisualStudio.Extensibility` SDK 18.12、net10.0-windows10.0.22621.0 |
| Worker ランタイム | **.NET 10** | net10.0、フレームワーク依存。Visual Studio が提供する `dotnet.exe` で起動し、`RollForward` は既定の `Minor` |
| in-process コンポーネント | **なし** | 全機能を OOP で実装する |
| 言語 | **C# 14** | .NET 10 と C# 14 の機能を前提にする |
| 対象 IDE | Visual Studio 2026 (18.12 以降) のみ | arm64 + amd64 |
| Codex CLI | 最低 0.169.0、ターゲット 0.171.0 | 回帰確認の固定版は 0.169.1 と 0.170.0 |
| 拡張モデル | **VisualStudio.Extensibility OOP 実装済み** | `CodexExtension : Extension`、コマンド・ツールウィンドウを同 SDK で実装 |
| Codex 連携 | `codex app-server` を spawn、stdio で JSON-RPC 2.0 (JSONL) | WebSocket/Unix socket は将来検討 |
| UI | Remote UI / WPF（テーマ対応、`EnvironmentColors`・`VsResourceKeys`） | 色のハードコード禁止 |
| 設定 | 新 Unified Settings 体験 | レガシー `DialogPage` 単独は避ける |
| パッケージ管理（エージェント資産） | **Microsoft apm**（`apm.yml` + `apm.lock.yaml`） | awesome-copilot をマーケットプレイスに登録 |

### プラットフォームの決定

- Visual Studio 2026 は OOP の VisualStudio.Extensibility 拡張機能を .NET 10 で実行する。拡張機能は
  Visual Studio 2026 18.12 以降と .NET 10 だけをサポートし、Visual Studio 2022 と .NET 8 はサポートしない
  （[ADR-022](adr/ADR-022-visual-studio-2026-dotnet-10.md)）。
- in-proc の VSSDK コンポーネントは持たない。`Codex.VisualStudio.Contracts` も net10.0 をターゲットにする。
- Codex CLI のバージョン方針と機能ティアは [ADR-024](adr/ADR-024-codex-cli-0-169-minimum.md) と
  [app-server-0-171-design.md](app-server-0-171-design.md) に従う。

## 4. アーキテクチャ

### プロセス構成（実装済み）

```
┌─────────────────────────────────────────────────────────────┐
│ Visual Studio 2026 18.12+ (devenv.exe)                       │
│  Remote UI でツールウィンドウを描画                          │
└─────────────────────────────────────────────────────────────┘
          ↑ VisualStudio.Extensibility の OOP ホスト接続
┌─────────────────────────────────────────────────────────────┐
│ Codex.VisualStudio.Extension (net10.0-windows, OOP プロセス)│
│                                                             │
│  UI Layer                                                   │
│  ┌──────────────────┐   ┌───────────────────────────────┐  │
│  │ CodexToolWindow  │   │ Inline Completion（将来）      │  │
│  │ (Remote UI)      │   │                               │  │
│  └────────┬─────────┘   └────────────────┬──────────────┘  │
│           │                              │                  │
│  Presentation Layer                                         │
│  ┌────────▼─────────────────────────────▼──────────────┐   │
│  │ ChatViewModel / StreamingBuffer / CommandSuggestion  │   │
│  └────────┬────────────────────────────────────────────┘   │
│           │                                                 │
│  Application / Security / Protocol Layers                   │
│  ┌────────▼────────────────────────────────────────────┐   │
│  │ WorkerBridge                                         │   │
│  └────────┬────────────────────────────────────────────┘   │
└───────────┼─────────────────────────────────────────────────┘
            │ 名前付きパイプ + StreamJsonRpc
┌───────────▼─────────────────────────────────────────────────┐
│ Codex.VisualStudio.Worker (net10.0, VS の dotnet.exe で起動)│
│  CodexSessionService / ApprovalPolicyEngine /               │
│  AppServerClient / JsonRpcDispatcher / SecretRedactor       │
└───────────┬─────────────────────────────────────────────────┘
            │ stdin/stdout (JSONL) またはリモート WebSocket
  ┌─────────▼──────────┐
  │ codex app-server   │  ← Codex CLI 0.169.0 以降
  │ (サブプロセス)      │
  └────────────────────┘
```

### レイヤ詳細（ロジカル）

```
UI Layer          ChatToolWindowContent (RemoteUserControl) + ChatToolWindowContent.xaml
Presentation      ChatViewModel / StreamingBuffer / CommandSuggestion
Application       CodexSessionService / SlashCommandService / ApprovalWorkflowService / WorkspaceContextService
Security          ApprovalPolicyEngine / PathAccessPolicy / SecretRedactor / AuditLogService
Protocol          AppServerClient / JsonRpcDispatcher / SchemaVersionGuard / CodexProcessHost
```

### 主要コンポーネント

- **AppServerClient**: `codex app-server` を `System.Diagnostics.Process` で起動。stdin に
  改行区切り JSON を書き込み、stdout を行単位で読んで `id` に対応する `result`/`error`、および
  `id` を持たない通知（`turn/*`、`item/*` 等）にディスパッチする。
- **JsonRpcDispatcher**: stdout reader、response resolver、notification dispatcher を分離し、
  `System.Threading.Channels` で背圧・キャンセル・app-server 終了時の pending request 失敗処理を扱う。
- **SchemaVersionGuard**: `generate-json-schema` 由来の型と実行中 app-server の protocol/schema version を
  起動時に検証し、非互換時は安全に機能を落としてユーザーへ通知する。
- **CodexSessionService**: `initialize` → `initialized` → `thread/start` → `turn/start` の
  ライフサイクルを管理。`turn/interrupt`、`turn/steer`、`thread/resume`、`thread/fork` を提供。
- **ApprovalWorkflowService**: サーバー起点リクエスト
  （`item/commandExecution/requestApproval`、`item/fileChange/requestApproval`、
  `tool/requestUserInput`）を受け、`ApprovalPolicyEngine` の判定結果を UI に表示して decision を返す。
- **ApprovalPolicyEngine**: command/file/network/OAuth/MCP 要求を `read-only`、`workspace-write`、
  `workspace-outside`、`network`、`destructive`、`credential/oauth` などに分類し、既定拒否・承認粒度・
  `acceptForSession` のスコープを一元管理する。
- **PathAccessPolicy**: workspace root、solution directory、temporary directory などの許可境界を解決し、
  symlink や相対パスを正規化して workspace 外ファイル変更を検出する。
- **SecretRedactor / AuditLogService**: stderr、command output、承認要求、監査ログに含まれる token、
  connection string、credential らしき値を redaction し、VS ActivityLog へ安全に記録する。
- **SlashCommandRouter**: 入力テキストの先頭が `/` の場合に組み込みコマンドと構造化スキルを一つの候補面へ平坦化する。組み込みは8件までとし、スキルはWorkerが安全に受理した重複のない全identity（最大200件）を仮想化表示する。スキルは選択チップから `turn/start` の単一 `skill` 入力アイテムへ変換する。
- **StreamingBuffer / StreamingRenderer**: `item/agentMessage/delta`、`item/reasoning/summaryTextDelta`、
  `item/commandExecution/outputDelta`、`turn/diff/updated`、`turn/plan/updated` を 50-100ms 程度でバッチ化し、
  UI スレッドへの反映を抑制する。巨大な command output と diff は仮想化・折りたたみ・上限超過時の
  ログファイル退避を行う。
- **WorkspaceContextService**: solution、active document、selection、Git state などを収集する。収集範囲は
  設定と承認ポリシーに従い、秘密情報やバイナリ/巨大ファイルを送らない。

### セキュリティ設計

- **既定は最小権限**: `codex app-server` は stdio transport を既定とし、WebSocket/Unix socket は明示設定時のみ
  使用する。WebSocket を使う場合は loopback 限定、capability token または signed bearer token 必須とする。
- **承認境界の一元化**: UI は承認結果を表示するだけにし、危険判定は `ApprovalPolicyEngine` に集約する。
  destructive command、workspace 外書き込み、network access、OAuth/MCP tool call は既定で承認必須。
- **パス正規化**: file change 承認前に full path、symlink、case-insensitive 比較、solution/workspace root を
  正規化し、workspace 外への書き込みや traversal を検出する。
- **秘密情報保護**: ログ、stderr、command output、diff preview、telemetry は `SecretRedactor` を経由する。
  API key、OAuth token、connection string、private key 形式は保存・送信前にマスクする。
- **Supply chain 管理**: apm 由来の skill/plugin/agent は `apm.lock.yaml` 固定、導入元 allowlist、
  `apm audit`、MCP/plugin の明示有効化で管理する。
- **管理者ポリシー**: 企業利用向けに managed policy を設け、ユーザー設定より強い制約として自動承認、
  non-loopback transport、未承認 marketplace、MCP/OAuth を禁止できるようにする。

### 性能設計

- **非同期パイプライン**: stdout 読み取り、JSON 解析、response 解決、notification dispatch、UI 更新を
  `Channel<T>` で分離し、キャンセルと backpressure を明示する。
- **UI 更新のバッチ化**: ストリーミング delta は 50-100ms 単位でまとめて描画し、WPF/Remote UI の
  UI thread を高頻度更新から守る。
- **巨大出力の制限**: command output、reasoning summary、diff はメモリ上限を持つ。上限超過時は折りたたみ、
  truncated 表示、または一時ログファイルへの退避を行う。
- **キャッシュと invalidation**: `model/list`、`skills/list`、`plugin/list`、`app/list` はキャッシュし、
  `skills/changed` などの通知や明示 reload で再取得する。live `skills/list`を唯一のスキルカタログ正本とし、
  Workerは60秒TTLのmemory snapshotとworkspace単位の永続stale-while-revalidate snapshotを所有する。
  世代番号、single-flight、`TimeProvider`、atomic write、cross-process lockを使い、turn開始直前には両cacheを
  bypassしてforce reloadし、`Name + Scope + Path`を完全一致検証する。
- **障害時 fail fast**: app-server 終了、protocol mismatch、timeout 時は pending RPC をすべて失敗させ、
  Visual Studio の UI をブロックしない。

## 5. Codex App Server プロトコル対応マッピング

| 機能 | app-server メソッド/通知 |
|------|--------------------------|
| 接続初期化 | `initialize` → `initialized` |
| 会話開始/再開/分岐 | `thread/start` / `thread/resume` / `thread/fork` |
| 履歴一覧・読み取り | `thread/list` / `thread/read` / `thread/turns/list` |
| ターン実行 | `turn/start`（`input`: text/image/localImage） |
| ストリーミング | `turn/started`・`item/started`・`item/*/delta`・`item/completed`・`turn/completed` |
| 中断/追記 | `turn/interrupt` / `turn/steer` |
| 差分・計画 | `turn/diff/updated` / `turn/plan/updated` |
| レビュー（`/review`） | `review/start`（`uncommittedChanges`/`baseBranch`/`commit`/`custom`） |
| 圧縮（`/compact`） | `thread/compact/start`（`contextCompaction` item） |
| ゴール（`/goal`） | `thread/goal/set` / `get` / `clear` |
| シェル実行 | `thread/shellCommand` / `command/exec`（sandbox） |
| モデル一覧 | `model/list`（picker UI） |
| スキル | `skills/list` / `skills/config/write` / `skills/changed` |
| プラグイン/マーケット | `plugin/list` / `plugin/install` / `marketplace/add` |
| アプリ（コネクタ） | `app/list` / `$<app-slug>` mention |
| MCP | `mcpServerStatus/list` / `mcpServer/tool/call` / `mcpServer/oauth/login` |
| 承認 | `item/commandExecution/requestApproval` / `item/fileChange/requestApproval` |
| 承認/サンドボックスポリシー | `turn/start` の `approvalPolicy`、`approvalsReviewer`、`sandboxPolicy` を一体で扱う。手動承認は `on-request` + `user`、代理承認は `on-request` + `auto_review`、Full access は `never` + `dangerFullAccess`。カスタム permission profile は、対応する app-server で `permissionProfile/list` と turn の `permissions` override を使う |
| 設定 | `config/read` / `config/value/write` / `config/batchWrite` |

## 6. UI 仕様（GitHub Copilot 拡張準拠）

- **チャットツールウィンドウ**: 会話履歴、ストリーミング応答、推論サマリー折りたたみ、
  コマンド実行ログ、差分プレビュー（承認/拒否ボタン付き）、計画（plan）ステップ表示。
- **入力欄**: スラッシュコマンド補完、`@`/`$` でスキル・アプリ mention、モデル/努力度セレクタ。
- **承認モードピッカー**: composer アクション行の ComboBox で Ask for approval / Approve on my behalf /
  Full access / Custom (config.toml) と、対応する app-server が公開する permission profile（`[permissions.<id>]`）を選択する
  （GitHub Issue #75）。Agent モード時のみ有効（Chat は従来どおり `never`/`readOnly` 固定）で、表示名と分離した
  安定 ID を `ExtensionSettings` に永続化する。Full access は Codex の sandbox と承認プロンプトを無効化するため、
  Worker の `ApprovalPolicyEngine` / `ProtectedDirectoryPolicy` は app-server が承認要求を送った場合にしか適用できないことを警告し、
  選択時と再起動後の復元時に再確認する。保存する「希望する既定値」と app-server が報告する thread の「実効状態」は分離し、
  override 済み thread から Custom へ戻る場合は新規 thread を開始する。
- **インライン補完**: エディタ内ゴースト テキスト（Phase 4 で検討、初期は任意）。
- **テーマ対応**: `EnvironmentColors` / `VsResourceKeys`、テーマ変更に追従。
- **ローカライズ**: 英語ソース + 日本語リソース（英語フォールバック）。

## 7. apm によるエージェント資産管理

`apm.yml` に以下を宣言し、`apm install` で再現可能にする。`apm.lock.yaml` をコミットする。
対象 runtime はディスク使用量を抑えるため必要な **Codex / GitHub Copilot / Claude** のみに限定する。

```yaml
name: codex-visual-studio-extension
version: 0.1.0
target:
  - codex
  - copilot
  - claude
dependencies:
  apm:
    # 拡張開発用エージェント（ユーザー指定）
    - tfsugjp/skills/.github/agents/visual-studio-extension.agent.md
    # awesome-copilot からのスキル/プラグイン/エージェント（例、要件に応じ確定）
    - github/awesome-copilot/agents/api-architect.agent.md
  mcp:
    # 必要に応じて GitHub MCP 等
    - name: io.github.github/github-mcp-server
      transport: http
```

手順：
1. `apm marketplace add github/awesome-copilot`
2. `apm search "<keyword>@awesome-copilot"` で候補確認
3. `apm install <package>@awesome-copilot` で導入（`apm.yml`/`apm.lock.yaml` 更新）
4. `apm-policy.yml` でトランジティブ MCP/Unicode をガバナンス
5. CI に `microsoft/apm-action` を組み込み再現性を担保

セキュリティ方針：
- `apm.lock.yaml` を必ずコミットし、CI では lockfile から再現する。
- 導入元 marketplace は allowlist 化し、未知の MCP/plugin は既定で無効化する。
- `apm audit` を CI の必須チェックにし、Unicode spoofing、transitive MCP、未固定参照を検出する。
- plugin/agent/skill の有効化はユーザーまたは管理者ポリシーで明示する。

## 8. Issue #140 統合スラッシュメニュー実装

Issue #152 / ADR-013 supersedes this section's workspace-only persistent cache policy.
The current owner, contract v18, and disk-cache admission rules are defined in
[the path/state design](path-state-isolation-design.md).

- Worker契約v15の構造化skill入力を維持し、live `skills/list`を正本とする60秒memory cacheへ、versioned・workspace単位の永続stale-while-revalidate cacheを追加する。永続snapshotは最大200件・workspaceあたり4 MiB・HardExpiry 24時間・全体64 MiBとし、atomic replace、LRU、bounded cross-process lock、generation検証を適用する。
- `/`の単一非Popup仮想化ListBoxへ組み込み8件、Skills header、Workerが安全に受理した重複のない全スキル（最大200件）、Loading/CachedRefreshing/Empty/Unsupported/Failed/Truncated行を平坦化する。UI独自の20件上限は設けない。
- スキル選択は不透明IDを現行snapshotの完全identityへ解決し、最大1件の独立チップへ置換する。`SetComposerText("")`で検索文字列だけを消し、通常Composerは表示し続ける。
- Readyではテキストなしのskill-only turnを許可し、Busy/WaitingForApproval中もチップ操作を許可する。ただしpending中のsend/steerは無効化し、成功したturn/start後だけ同一identityのチップを消す。
- `brandColor`、redacted bounded `defaultPrompt`、plain-text dependenciesを表示専用で扱う。アイコンspikeが成功するまでraw icon path/RPC/DTOは公開せず固定glyphへfallbackする。
- 永続snapshotはstaleかつ選択不可として表示し、live identityとの照合後だけ選択可能にする。`defaultPrompt`、dependency value、icon source path、raw payload、Remote UI selection IDは永続化しない。
- stale/disabled/unsupported、unknown skill approval、scope/pathのRemote UI漏えい、cache改ざん・破損・期限切れ・workspace混線、`skill_approval` outbound混入をfail-closedで検証する。
- Issue #140、英日Wiki、ADR-008からADR-010を設計正本として同期し、0/1/20/21/200/201件、stale-to-fresh、複数VS instance、turn force reloadをCore/UIテストで検証する。実装後にDebug/Release build、VSIX/DLL/XAML hashも再検証する。

## 9. フェーズ分割

| Phase | 目的 | 主な成果物 |
|-------|------|-----------|
| **Phase 0** | リポジトリ準備・PoC | 公開リポジトリ初期化、`apm.yml`、`codex app-server` 起動疎通 PoC |
| **Phase 1** | プロトコル基盤 | `AppServerClient`（JSON-RPC/JSONL）、initialize→thread→turn の最小往復 |
| **Phase 2** | チャット UI（MVP） | ツールウィンドウ、ストリーミング表示、承認ハンドリング |
| **Phase 3** | スラッシュコマンド/スキル | SlashCommandRouter、`/review` `/compact` `/goal`、`skills/list` 連携 |
| **Phase 4** | 拡張機能・統合 | インライン補完、モデルピッカー、MCP/アプリ、設定 UI |
| **Phase 5** | パッケージング/品質 | VSIX 検証、ローカライズ、CI、apm 統合、ドキュメント |

各フェーズの詳細タスクは `task.md` を参照。

## 10. 主要リスクと対応

- **Visual Studio の .NET ランタイム更新**: Worker は Visual Studio が提供する .NET 10 で動作し、
  別のメジャーバージョンには roll forward しない。新しいメジャーバージョンだけを提供する Visual Studio には、
  Extension と Worker のターゲット変更で対応する。
- **Visual Studio 2022 利用者**: 新しいリリースはインストールできない。リリースノートとセットアップ文書に
  Visual Studio 2026 18.12 以降が必要なことを明記する。
- **app-server プロトコルのバージョン差**: 固定した各リリースから `codex app-server generate-json-schema` で
  stable と experimental のスキーマを生成し、契約マニフェストの既知差分と比較する。ペイロードは JSON 要素として
  読み取るため、形が変わった項目はスキーマとパーサーの対応表（[app-server-0-169-design.md](app-server-0-169-design.md)）で
  扱いを決め、テストで確認する。0.169.0 未満の CLI は接続時に拒否する。
- **承認フローの UX**: 破壊的操作は必ず承認 UI を経由。`acceptForSession` 等の粒度を UI に反映。
- **`clientInfo.name`**: エンタープライズ利用時は OpenAI の known clients 登録が必要になる点を明記。
- **サンドボックス/権限**: `thread/shellCommand`・`command/exec` はサンドボックス外実行があるため
  既定で承認必須にする。
- **UI フリーズ/メモリ増加**: streaming delta、command output、diff を直接 UI に追記し続けると
  Visual Studio が重くなるため、バッチ化・仮想化・出力上限を必須にする。
- **秘密情報の漏えい**: stderr、command output、diff、telemetry に credential が含まれる可能性があるため、
  保存・表示・送信前に redaction する。
- **WebSocket transport の露出**: WebSocket は将来検討に留め、使用時は loopback 限定と認証必須にする。
- **apm/plugin/MCP の supply chain**: lockfile、allowlist、audit、既定無効化で未検証資産の実行を防ぐ。

## 11. 参考

- Codex App Server: https://developers.openai.com/codex/app-server
- Codex IDE Slash commands: https://developers.openai.com/codex/ide/slash-commands
- Codex CLI Slash commands: https://developers.openai.com/codex/cli/slash-commands
- 拡張開発エージェント: https://github.com/tfsugjp/skills/blob/main/.github/agents/visual-studio-extension.agent.md
- Microsoft apm: https://github.com/microsoft/apm / https://microsoft.github.io/apm/
- awesome-copilot: https://github.com/github/awesome-copilot

## 12. Codex App Server update and remote connection plan (2026-09-13, amended 2026-09-30)

The approved follow-up plan is maintained in [app-server-update-plan.md](app-server-update-plan.md) and its Japanese translation [app-server-update-plan_ja.md](app-server-update-plan_ja.md). The target contract is CLI 0.159.1, with 0.155.1 retained as the standard/experimental schema regression source. The plan covers secure remote transport; path, authentication-principal, and cache isolation; reconnect, history, and stored attachment recovery; questions, approvals, native user verification, MCP authentication recovery; daily-use app-server features; and integrated verification. Phase ADRs are indexed in `doc/adr/ADR-011` through `ADR-016`.

## 13. Issue #155 日常利用の App Server 機能

英語版 section は [plan-section-13.md](plan-section-13.md)、日本語訳は [plan-section-13_ja.md](plan-section-13_ja.md)。承認済みの詳細設計は [daily-use-app-server-design.md](daily-use-app-server-design.md) と [日本語訳](daily-use-app-server-design_ja.md)、実装順序と検証ゲートは [daily-use-app-server-plan.md](daily-use-app-server-plan.md) と [日本語訳](daily-use-app-server-plan_ja.md) に記録する。

- 基準は CLI 0.159.1、回帰比較は 0.155.1。CLI、SDK、runtime、package は更新せず、Worker contract は統合時の次の利用可能版を使う。
- P0 で contract/schema/DTO/payload registry を整備し、P1 で plan/status/catalog admission、P2 で typed results と mapped actions、P3 で保存済み添付操作、P4 で明示 shell、P5 でローカル Windows sandbox 状態を実装する。P6 で統合 review、全検証、画面証跡を完成させる。
- 完了条件は詳細設計に定める protocol/owner/path/policy 上限、テスト、warning-free Debug/Release、VSIX integrity、Experimental Instance のテーマ・狭幅・keyboard・accessibility 証跡を含む。証跡が未記録の項目は完了としない。Issue #156 の release gate を維持する。

### Issue #174 — Goal Stop

The detailed design is in [English](goal-stop-design.md) and [Japanese](goal-stop-design_ja.md); the implementation plan is in [English](goal-stop-plan.md) and [Japanese](goal-stop-plan_ja.md).

- An Active Goal keeps the composer primary action at Stop between turns and during automatic continuation. Stop attempts a status-only pause, then interrupts the latest running turn for the same thread even if pausing failed or is uncertain; the explicit Stop requires no second confirmation. If no turn runs, return the pause outcome without interrupting. Preserve objective, budget, and usage.
- Scope Goal state and the stop operation to owner, connection generation, and selected thread. Cancel undispatched work for that thread, block queued commands before send, keep unsent composer input, and never replay a mutation after reconnect. Report pause and interrupt outcomes separately.
- Advance the Worker contract from v21 to the next unused version. Validate Goal state synchronization, partial/unknown outcomes, queue races, ordinary Send/Steer/interrupt regressions, pinned 0.159.1 and 0.155.1 contract checks, warning-free Debug/Release builds, VSIX integrity, and Experimental Instance visual/accessibility evidence.

### Issue #198 — Codex App Server 0.162.1 and MXC backend selection

The approved design and plan are in [English](app-server-0-162-1-plan.md) and [Japanese](app-server-0-162-1-plan_ja.md); the decision is [ADR-018](adr/ADR-018-app-server-0-162-1.md).

- Target CLI 0.162.1 with 0.159.1 as the regression fixture; add `config/read` and `configRequirements/read` to the used methods; advance the Worker contract to v24.
- Send `origin: "user"` on every goal mutation, match MCP OAuth completion by `loginId`, treat skill paths as opaque identifiers, and read partial answers, lineage and unknown error variants without contract changes.
- Add Follow Codex configuration / Prefer MXC / Require MXC for local stdio launches only, with diagnosis from readiness, effective configuration and managed policy.
- Validate schema and contract scripts, smoke against both CLI versions, warning-free Debug/Release builds, Core/UI tests, VSIX integrity, off-screen renders, real Windows MXC acceptance and Experimental Instance visual/accessibility evidence.

### Historical Issue #268 — Visual Studio 2026, .NET 10, and Codex App Server 0.169.0

The platform decision is [ADR-022](adr/ADR-022-visual-studio-2026-dotnet-10.md) ([日本語](adr/ADR-022-visual-studio-2026-dotnet-10_ja.md)). The 0.169 version policy is preserved as historical [ADR-023](adr/ADR-023-codex-cli-0-167-minimum.md) ([日本語](adr/ADR-023-codex-cli-0-167-minimum_ja.md)); current policy is [ADR-024](adr/ADR-024-codex-cli-0-169-minimum.md). Feature details remain in [app-server-0-169-design.md](app-server-0-169-design.md) ([日本語](app-server-0-169-design_ja.md)); current protocol behavior is in [app-server-0-171-design.md](app-server-0-171-design.md).

- Support Visual Studio 2026 18.12+ and .NET 10 only, with every project on .NET 10 and C# 14 features adopted across the codebase.
- Historical policy approved on 2026-11-16: minimum 0.167.0, target 0.169.0, regression pins 0.167.2 and 0.168.0, with `Baseline`, `Tier168`, and `Tier169`. ADR-024 supersedes that policy for current support. The 0.169 feature scope remains tracked by #272 and #302–#305.
- Add model provider switching, approval UI improvements, thread management, and diagnostics and status display.
- Work order: design documents (#268), platform (#269), contract (#270), .NET 10 and C# 14 adoption (#271), features (#272). Each phase is a separate pull request.

## 14. Issue #381 — MCP authentication diagnostics and config-derived environment

The approved implementation plan is available in [English](plan-issue381-mcp-environment.md) and [Japanese](plan-issue381-mcp-environment_ja.md). The architecture decision is [ADR-025](adr/ADR-025-mcp-environment-references.md) ([日本語](adr/ADR-025-mcp-environment-references_ja.md)).
