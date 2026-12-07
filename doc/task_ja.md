# task_ja.md — 日本語作業記録

## 2026-12-02: Visual Studio SDK 18.12 SearchBox統合（Issue #369–#372）

関連Issue: #369–#372。承認済み計画: `doc/vs-sdk-18.12-search-design_ja.md`。

- [x] 会話履歴とtranscriptの検索欄をVisual Studio `SearchBox`に置き換え、Remote UIの非同期バインディング同期完了前でも入力中の値が使われるよう、検索文字列をコマンド引数で渡す。最近使った検索語の保存は無効化。
- [x] Unified Settingsのscope判定を通過しなかったため、既存のJSON設定と画面内コントロールを維持。stable APIは有効値を返すが、ユーザー／プロファイル設定かsolution上書きかを判別できない。
- [x] XAMLとViewModelの回帰テスト、および英語・日本語の設計記録を追加。
- [x] Release UI重点テスト4/4成功。Claudeレビュー後の重点回帰テストは3/3成功。Release UI全体は802件成功、1件スキップ、失敗0件（計803件）。Releaseソリューションビルドは警告0・エラー0。
- [x] Visual Studio 18.13 Insiders Experimental Instanceの画面とアクセシビリティツリーで、履歴とtranscriptのSearchBox表示を確認。transcript欄にはアクセシブル名があり、フォーカスも移動する。空・非空の両方でEscapeにより検索欄が閉じることも確認。インスタンスは未接続のため検索結果は未確認。Visual Studio 18.12での実機検証は未実施。
- [x] 2026-12-03 に、メンテナーは 18.13 Insiders Experimental Instance での確認を Issue #372 の受け入れ結果として承認。

以下は[英語の作業記録](task.md#2026-12-01-configured-default-provider-for-new-conversations-issue-350)に追加したIssue #350の日本語版です。

## 2026-12-01: 新規会話での設定済みproviderの使用（Issue #350）

関連Issue: [親Issue #350](https://github.com/kkamegawa/vsextensionforcodex/issues/350)、実装[#352](https://github.com/kkamegawa/vsextensionforcodex/issues/352)、文書[#351](https://github.com/kkamegawa/vsextensionforcodex/issues/351)、Visual Studio受け入れ確認[#353](https://github.com/kkamegawa/vsextensionforcodex/issues/353)。承認済み計画: [英語Wiki](https://github.com/kkamegawa/vsextensionforcodex/wiki/config-default-provider) / [日本語Wiki](https://github.com/kkamegawa/vsextensionforcodex/wiki/config-default-provider_ja)。

- [x] composerからprovider選択と既定provider設定操作を削除し、model選択、保存済み会話のprovider表示、provider案内を維持。
- [x] 新規会話のmodel一覧取得とthread開始ではprovider上書きを省略。保存済み会話は保存providerを使い、Gateway OAuthには設定済みproviderを使う。
- [x] 0.169/0.171の設計文書と回帰テストを英語・日本語で更新。
- [x] Releaseソリューションビルドは警告0・エラー0。Debug/ReleaseのUIテストはそれぞれ795件成功、環境依存のsymlinkテスト3件をスキップ、失敗0件。
- [x] Copilotレビュー指摘を修正: provider指定なしのmodel一覧取得失敗を空成功に変換せず伝播。session層の回帰テストと既存model保持のUIテストが成功。Release Coreテストは866件成功、環境依存のsymlinkテスト5件をスキップ、失敗0件。
- [x] Visual Studio 18.13 Experimental Instanceの受け入れ確認: ユーザー提供のスクリーンショットでprovider選択と既定変更操作がなくなり、会話のproviderが読み取り専用で表示されること、セッション完走、履歴表示を確認。
- [x] `config.toml`のprovider切り替え・再読込は実装済みだが、この環境ではユーザーがproviderを切り替えられないため未テスト。オーナーがこの未検証状態を了承し、Issue #353を完了扱いでクローズ。

## 2026-12-02: チャットヘッダーへの有効なモデルプロバイダー表示（Issue #364–#367）

関連Issue: #364–#367。承認済み計画: provider-header-display（英語・日本語のGitHub Wiki）。

- [x] Remote UIのViewModelに、有効なprovider名と表示状態を追加。新規会話ではカタログの既定providerを解決し、app-serverがprovider IDを省略した新規スレッドには開始時の既定provider情報を保持。provider情報のない履歴スレッドには推測で適用せず、保存済み会話では記録済みprovider名を優先してカタログまたはローカライズ済みの不明なprovider名にフォールバック。
- [x] Sign outの横にテーマ対応の読み取り専用providerラベルを追加し、長い名前の省略表示、全文ツールチップ、アクセシブル名を設定。Composerの重複表示を削除。
- [x] 英語・日本語の設計記録を更新し、既定provider、保存済みprovider、カタログ更新、owner変更、Remote UIバインディングを回帰テストでカバー。
- [x] provider関連の重点テストが成功。Release UIテストは799件成功、環境依存のsymlinkテスト1件をスキップ、失敗0件。Releaseソリューションビルドは警告0件・エラー0件。
- [x] Visual Studio Insiders Experimental Instanceで通常幅・狭い幅、ライト・ダーク各テーマの表示を確認。読み取り専用のOpenAIラベルはSign outの横に表示され、狭い幅では検索と新規スレッド操作が次の行へ移動しても欠けない。
- [x] Copilotレビューを反映: provider snapshotへのアクセスを同期し、遅れてカタログが届いた場合に最初に解決したproviderを保持。レビュー会話への切り替え時にヘッダーのproviderプロパティを通知。既定provider変更後も会話のproviderが維持されることと、レビュー会話への切り替えで両方のヘッダー通知が発生することを回帰テストで確認。
- [x] Release UIテストプロジェクトのビルド成功。レビュー回帰テストは2件成功。UIテスト全体は799件成功、環境依存のsymlinkテスト1件をスキップ、失敗0件。
- [x] Claudeの追加指摘を反映: カタログからsnapshotに保存するprovider名を安全化し、初回カタログに既定providerがない状態も解決済みとして保持。後から既定providerを設定しても以前の会話には割り当てず、重点回帰テスト3件が成功。
- [x] Claude追加対応後の最終Release UIテストは800件成功、環境依存のsymlinkテスト1件をスキップ、失敗0件。

## 2026-12-03: アーカイブ済み会話の履歴（Issue #376）

追跡先は [Issue #376](https://github.com/kkamegawa/vsextensionforcodex/issues/376) です。

- [x] アーカイブ済み履歴の各ページで、作成元フィルターに `unknown` を含めます。未アーカイブの表示では `cli`、`vscode`、`appServer` を取得します。
- [x] アーカイブ一覧の回帰テストは修正前に失敗し、修正後に成功しました。Release の Core テストは867件成功、環境依存のシンボリックリンクのテスト5件をスキップ、失敗0件でした。
- [x] Codex CLI 0.173.0 で、隔離した保存領域の合成会話2件をアーカイブしました。旧条件で取得できたのは作成元が `vscode` の会話だけで、新条件では `unknown` の会話も取得できました。Claude レビューでは対応が必要な指摘はありませんでした。
- [x] 2026-12-06: ユーザーが Visual Studio 2026 Experimental Instance v0.6.2.0 で、アーカイブ済み会話のみの表示とアーカイブ操作を受け入れ。報告された会話の作成元は未確認のままです。

## 2026-12-05: Visual Studioイベント診断とアーカイブ回帰修正（Issue #379）

追跡先は [Issue #379](https://github.com/kkamegawa/vsextensionforcodex/issues/379) です。承認済み計画: vs-event-diagnostics（英語・日本語のGitHub Wiki）。

- [x] CODEX_VS_DIAGNOSTICS による全イベントのオプトイン記録、イベント名の完全一致フィルターと末尾アスタリスクの前方一致フィルターを追加。記録開始前にWorker契約とApp Serverマニフェストからイベント名を読み込み、未知または不正なRPC名には固定イベント名を使います。
- [x] Extension↔WorkerのStreamJsonRpc、Worker↔App ServerのJSONL/WebSocket要求、履歴の一覧・削除UIチェックポイントについて、メタデータのみを記録。ペイロード、会話ID、パス、資格情報、生のエラーメッセージは記録しません。
- [x] Extension↔Worker要求の相関には、通信上の要求IDを保存しないプロセス間HMACを追加。Workerには起動ごとのランダムキーを渡し、子プロセス起動前に消去。App Serverは接続ごとのキーで再接続を区別します。
- [x] 診断記録を障害から分離し、キューを2,048件に制限。書き込みに失敗したイベントは破棄して欠落数に加算し、後続イベントでストリームを再オープン。5 MiBでローテーションしてバックアップを3個保持。終了済みセッションは各コンポーネントで最新3件を保持し、クリーンアップ時にはPIDとプロセス開始時刻を照合します。
- [x] 設定、フィルター、イベント名、相関、ローテーション、保持期間の説明を英語・日本語READMEに追加。
- [x] PR前にClaudeが実装差分をレビューし、文書の指摘を修正。OAuth readiness guardの専用回帰テストは追加・実行していません。git diff --check とUTF-8 BOM/CRLFを確認。
- [x] .NET SDK 10.0.404でReleaseソリューションをビルドし、警告0・エラー0。テストは実行していません。
- [x] 提供されたログとソース履歴から、アーカイブ回帰の原因を特定。v0.6.0に含まれるcb5a63cでprovider別Gateway OAuth状態の取得が追加され、GatewayOAuthRequestProviderIdが設定されているだけでEnsureCredentialReadyが操作を拒否していました。required=falseの成功応答後もprovider IDは残るため、MutateThreadAsyncがApp Serverへ送る前にthread/archiveを拒否していました。
- [x] readiness guardはOAuth状態の読み取り成功を必須とし、App ServerがOAuthを要求する場合のみ未準備を拒否するよう修正。provider IDはログイン先providerの指定に保持します。
- [x] 修正後に.NET SDK 10.0.404でReleaseソリューション全体をビルドし、警告0・エラー0。テストは実行していません。
- [x] 2026-12-06: Visual Studio 2026 Experimental Instance v0.6.2.0 で、アーカイブ済み会話のみの表示とアーカイブ操作をユーザーが受け入れ。
- [x] 2026-12-06: ユーザーがデバッグ用VSIXでの診断記録を受け入れ。フィルター適用時にExtensionとWorkerのログへthread/listとthread/archiveを記録し、イベント欠落はありませんでした。
- [x] 2026-12-07: ユーザーがVisual Studioでフィルターあり・なしのイベント記録と、アーカイブ済み会話の削除操作を実行して受け入れ。

### 2026-12-07: Copilotレビューのフォローアップ

- [x] イベントwriterの完全一致・前方一致フィルター、イベント名の正規化、未知・不正なmethod名、共有キーを使うExtension/Worker間の相関（wire request IDを記録しないこと）、キュー満杯時の欠落数、ファイルのローテーション、終了済みセッションの保持を重点テストで確認。
- [x] OAuth readinessの回帰テストを追加。provider別の`required=false`を正常に読み取ると`thread/delete`を送信でき、状態の読み取りに失敗するとmutationの送信前に拒否されることを確認。
- [x] Release Coreテスト全体は876件成功、環境依存のシンボリックリンクテスト5件をスキップ、失敗0件。
- [x] Releaseソリューションビルドは警告0件・エラー0件。
