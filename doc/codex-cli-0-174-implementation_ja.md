# Codex CLI 0.174.0 実装引き継ぎ

日付: 2026-12-06
ブランチ: `codex/357-cli-0174-support`
追跡先: 親 Issue #357 と作業 Issue #358〜#363。

## バージョン方針

- 対象および推奨する安定版 CLI: 0.174.0。
- 正式な最低要件: ローカルおよびリモート app-server ともに 0.171.0。
- 安定版 0.170.x は互換モードで受け入れ、必須操作との非互換が立証された場合に限り拒否する。安定版 0.170.0 は契約メタデータと互換性テストに含めた。
- 0.171.0、0.172.0、0.173.0 を回帰検証対象に含めた。0.169.x 以前、および安定版 0.171.0 より前に並ぶプレリリース（0.170.x と 0.171.0 のプレリリースを含む）は `initialized` 前に拒否する。安定版 0.170.x だけを最低版未満の互換例外とする。

## 実装範囲

- CLI バージョン契約、配布ピン、CI、インストーラーメタデータ、stable/experimental スキーマ面、セットアップガイドを 0.174.0 対応に更新した。
- スコープ付き支出上限エラー、リトライを反映するエラー表示、プロバイダー単位の使用量、有効な権限サマリーを追加した。
- 会話とネストした agent への内部ナビゲーション、引用行範囲のエディター移動、対応 slash command の引数補完を追加した。複数行入力を保持し、補完時に turn を送信しない。
- reasoning summary の選択と MCP 起動時間の表示を追加した。
- Bedrock と Enterprise の設定済みプロバイダー、ローカルの構成サーバー sign-in 用 managed startup OAuth、サーバー側のリモートパス処理、任意 stdio MCP の遅延起動を実装した。
- 使用する protocol variant と状態遷移に Fake および回帰テストを追加した。

## 検証結果

- Release ソリューションビルド: 警告 0、エラー 0。
- Release Core テスト: 成功 900、スキップ 7、失敗 0（計 907）。
- Release UI テスト: 成功 820、スキップ 3、失敗 0（計 823）。
- stale slash 補完と traversal パスの focused 回帰テスト: 2/2 成功。
- 契約マニフェスト検証は minimum 0.171.0 / target 0.174.0 で成功。
- 0.170.0〜0.174.0 の stable/experimental 全スキーマで使用メソッド面の検証に成功。
- 0.171.0、0.172.0、0.173.0 から 0.174.0 への stable/experimental スキーマ比較に成功。

## 未完了の受け入れ確認

- Bedrock 環境がないため実動作は未検証。承認済み計画に基づき実装完了を受け入れ条件とし、実環境評価は免除。
- Enterprise 実環境の動作は未検証。承認済み計画に基づき実装完了を受け入れ条件とし、実環境評価は免除。
- Visual Studio Experimental Instance の受け入れ確認は未実施。エラー／リトライ、権限・status・provider 使用量、reasoning 設定、thread／引用ナビゲーション、slash 補完の Light/Dark スクリーンショット、キーボードフォーカス、誤送信防止、draft 保持、アーカイブ読み取り専用を確認する。
- protocol・プラットフォーム確認も未完了。0.171.0 の単独スモーク確認、安定版 0.170.0 接続、Windows から Linux への実 resume と包含制約付きファイル操作、読み取り専用 resume の反復と履歴 catch-up、任意 MCP の初回起動・失敗、UI 経由の複数行 paste、配布 CLI tarball 展開・smoke run を記録する。これらを記録または明示的に免除するまで Issue #363 を open のままにする。Bedrock と Enterprise の実環境評価はすでに免除済みであり、未検証と記録する。
- 変更は上記ブランチの共有 worktree `worktrees/codex-0174-support` に未 commit であり、commit と PR は公開していない。次のセッションはローカルのみのブランチを fetch せず、同じ worktree を引き継ぐ。commit が作成されるまでは candidate revision SHA は存在しない。

## 次の引き継ぎ

既存の共有 worktree で作業を続け、Issue #363 に残る IDE、最低版、配布物、クロスプラットフォームの検証結果を記録する。candidate revision は commit 後に記録する。Bedrock と Enterprise の実環境評価は成功扱いにせず、「実装完了・環境評価免除」として記録する。
