# ADR-026: Codex CLI 0.179.0 の契約と互換性

[English](ADR-026-codex-cli-0-179-target.md)

- 日付: 2026-12-19
- 状態: Accepted
- 追跡: [#399](https://github.com/kkamegawa/vsextensionforcodex/issues/399)、[#400](https://github.com/kkamegawa/vsextensionforcodex/issues/400)

## 決定

正式最低版は 0.171.0 とし、安定版 0.170.x の互換例外を維持する。契約と CI 上限を 0.179.0 とする。推奨版は必須検証が完了するまで 0.177.3 に保持する。接続先の能力と応答を確認して機能を有効にする。

個別のコマンド承認は既存のセッション許可を流用しない。標準入力の許可は独立させ、操作 ID は接続世代をまたいで一意にする。MCP の認証と管理通知は所有者単位で管理する。

## 結果

中間版の互換性評価は実施しない。CLI の旧版では再試行の再承認を保証できないため、許可提示時に警告する。詳細と検証条件は [設計](../app-server-0-179-design_ja.md) に従う。
