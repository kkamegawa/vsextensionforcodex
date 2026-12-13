# Codex App Server 0.174 対応設計

[English](app-server-0-174-design.md)

[ADR-025](adr/ADR-025-codex-cli-0-174-target.md)（[日本語](adr/ADR-025-codex-cli-0-174-target_ja.md)）で正式な最低版、安定版 0.170 の互換例外、ターゲット、回帰確認版を定義する。承認済みの機能計画と Issue 階層は [#357](https://github.com/kkamegawa/vsextensionforcodex/issues/357) と子 Issue [#358–#363](https://github.com/kkamegawa/vsextensionforcodex/issues/358) で追跡する。

## バージョンと契約の方針

| 用途 | バージョン | 動作 |
| --- | --- | --- |
| 互換性 fixture | 安定版 0.170.0 | 必須操作に互換性があれば許可し、既存の機能ゲートを維持 |
| 正式な最低版 | 0.171.0 | ローカル・リモート app-server の対応ベースライン |
| 回帰確認版 | 0.171.0、0.172.0、0.173.0 | stable と experimental のスキーマをターゲットと比較 |
| ターゲットと推奨版 | 0.174.0 | 既定の公式 Windows x64 配布版、スキーマターゲット |

バージョン判定は `initialize` の後、`initialized` の前に行う。安定版 0.171.0 より古いバージョンを拒否する。ただし安定版 0.170.x は互換例外とし、必須操作との非互換が立証されない限り許可する。0.171.0 のプレリリースも安定版の最低要件を満たさないため拒否し、0.170 系のプレリリースも拒否する。ビルドメタデータは境界判定に影響しない。Capability と設定は接続した app-server に基づいて確認する。

0.174.0 の stable スキーマは、0.171.0 と比べてファイルが1件追加・34件変更、0.172.0 と比べて1件追加・29件変更、0.173.0 と比べて26件変更となる。experimental スキーマは、0.171.0 と比べて4件追加・48件変更、0.172.0 と比べて4件追加・37件変更、0.173.0 と比べて3件追加・34件変更となる。これは生成スキーマのファイル数であり、RPC メソッド数ではない。CI は各回帰版のメソッド表と両方の契約面を確認する。

モデル一覧にはサーバーが判断する `availableAccessPrograms.daybreakAvailability` と、`inputModalities`、`multiAgentVersion`、`serviceTiers`、既定 service tier などのモデル情報が含まれる。experimental の thread 契約には保存済みの `daybreakEnabled` と `daybreakProgramPropagationEnrolled` が加わる。experimental realtime timeline には、受理済み入力を含む `sessionInputSaved` 項目が加わる。このリリースではスキーマのみ記録し、Daybreak の選択や realtime 操作 UI は追加しない。拡張機能は引き続き有効 provider のサーバー返却モデル一覧を表示し、未知の値や variant を許容する。

## 拡張機能が利用する動作

| 分野 | 拡張機能の動作 |
| --- | --- |
| Turn エラーと再試行 | API キー、プロジェクト、組織の利用上限を session budget と区別する。`willRetry` を速やかに表示し、該当 turn を処理中に保つ。成功または最終失敗時には同じエラー行を更新し、スレッド、turn、owner、provider で履歴を分離する。サーバーのテキストは表示前に秘匿情報を除去し、長さを制限する。 |
| Status | サーバーが確認した有効な権限、承認ポリシー、利用可能な reviewer を表示する。使用量と rate limit は有効な provider に一致する場合だけ表示し、利用不可を明示する。秘匿情報を除去したコピーを提供する。 |
| スレッド・引用リンク | 許可された Markdown と検索・履歴コンテンツ内の `codex://threads/<id>` を検証して内部アクションにする。子 agent は所有元スレッドを解決し、lookup 失敗時は draft を保持する。アーカイブ済みスレッドは読み取り専用で開く。`file.cs:42-44` と `file.cs#L42-L44` は、エディターで範囲全体を選択する前にパス、owner、実体の包含関係を再検証する。抑制済みコンテンツは操作可能にしない。 |
| Slash 引数補完 | `/goal`、`/review`、`/model`、`/reasoning`、`/permissions` と alias に対して、セッションで有効な候補を出す。編集中の引数 token のみを置換し、後続テキストを保ち、確定時に送信しない。候補一覧が閉じているときは通常の Tab フォーカス移動を維持する。 |
| 推論サマリー | 新しい会話向けに Auto、Concise、Detailed、None を推論 effort と独立して提供する。CLI の有効値を読み取り、利用者が対応値を明示選択するまでは継承する。 |
| MCP 起動 | 任意の stdio サーバーはキャッシュ済みツールを使える間はアイドル状態を保つ。初回利用時に起動し、status 読み取りで起動しない。任意の `durationMs` はサーバー、環境、スレッドに紐付け、古くなったら消去する。必須起動、失敗、共有接続、サーバー管理のツール別 reviewer 設定を尊重する。 |
| Provider | Bedrock Mantle / Runtime、Vertex AI、HTTPS gateway を含め、設定済み provider と返却されたモデル一覧を利用する。Provider 設定、資格情報、ポリシー、既定値変更を拡張機能に重複実装しない。 |
| 管理対象サインイン | ローカルの管理対象 configuration server login は CLI 専用 startup OAuth フローを使う。ユーザーが明示的に操作するまではブラウザーを開かず、HTTPS URL の検証、キャンセル、上限時間付き待機を行う。同じ preflight process で要件を読み直し、その後に通常 app-server を起動する。リモート接続向けにローカル helper を起動しない。資格情報とポリシーは CLI が管理する。 |
| リモートパスと再開 | Working directory、workspace root、sandbox writable root はサーバー側の形式で保持する。ローカルファイル操作のときだけパスを変換し、owner、マッピング、包含関係を再検証する。再接続後はページ化履歴と遅れて届いた項目を反映してからキューを解放する。読み取り専用スレッドの再開を繰り返しても変更権限を付与しない。 |
| 生成画像メタデータ | `imageMetadata` は任意で、backend が選ぶ情報として扱う。認識済みの画像内容や参照をメタデータから独立して描画し、未知・不正なメタデータで画像を抑制しない。抑制済み assistant コンテンツは表示、コピー、エクスポートに含めない。 |

契約にはスキーマのみのモデル・provider 項目、experimental への伝播、realtime の保存入力 variant、その他未使用の variant も記録する。Worker は未使用フィールドの追加を許容する。新しいスキーマに載っていることだけを理由にメソッドを呼び出さない。

## 受け入れ条件

自動確認では公式配布物と完全パッケージのハッシュ、stable と experimental スキーマ生成、3つの回帰版との比較、メソッド表、スキーマキャッシュ利用を検証する。0.171.0 安定版の最低要件、0.171.0 プレリリースの拒否、安定版 0.170.x の互換性、0.170 プレリリースの拒否、ビルドメタデータ、新版通知も確認する。0.171.0 を単独でスモーク確認し、配布 CLI パッケージの展開と起動も検証する。上記の機能と失敗境界は Fake テストで確認する。警告をエラーとして Release build と Core/UI テストを実行する。

Visual Studio では CLI 0.174.0 と VS 2026 Experimental Instance を使う。支出上限／再試行表示、権限と provider 単位の使用量 status、reasoning summary 設定、会話・引用範囲ナビゲーション、slash 引数補完について Light/Dark スクリーンショットを記録する。キーボードフォーカス、誤送信防止、複数行 paste、失敗や古い lookup 後の draft 保持、アーカイブ読み取り専用、再試行の最終失敗と回復、設定保存、owner 変更時の表示を確認する。任意 MCP サーバーが status 読み取りでは起動せず初回利用時に起動することも確認する。Windows から Linux への resume と包含制約付きファイル操作、読み取り専用 resume の反復、履歴 catch-up は Fake の結果と区別して記録する。適用対象の確認がすべて記録されるまで Issue #363 は open のままにする。承認済みの実環境評価免除は Bedrock と Enterprise のみ。

Bedrock と Enterprise の実環境評価は、実装完了を条件に今回のリリースでは免除できる。実サービスの動作は未検証とし、実行時に確認済みとは記載しない。通常の Visual Studio、リモートパス、MCP の受け入れ確認は対象に含める。
