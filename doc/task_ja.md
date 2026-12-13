## 2026-12-12: PR #383 Copilotレビュー対応（Issue #357–#363）

- [x] 18件のレビュー指摘を確認し、管理サインイン完了処理、起動時間の保持、Markdownナビゲーションの選択状態・パス再検証、provider別利用量更新、失敗・中断した再試行の終了表示を修正しました。制限時のMarkdown action無効化、slash補完、状態保存の直列化、app-server確認済み承認状態、安全な引用境界は現行実装とテストで確認しました。
- [x] 管理サインイン後の復旧、リモート引用パス、アーカイブ状態、古い選択結果、provider利用量push、再試行終了の回帰テストを追加しました。
- [x] `UnknownTurnErrorsUseBoundedRedactedFallbackAndShowRetryOnlyWhenActive`のPR #383 CI失敗を再現して修正しました。ローカライズされたエラー案内・再試行案内・サーバーメッセージのラベルと本文を合わせて2,048文字以内に収めます。en-USとja-JPの両方を検証し、修正前の英語出力で失敗する回帰テストにしました。
- [x] Releaseソリューションビルドは警告0・エラー0。Release Coreは958件成功、環境依存スキップ5件。Release UIは838件成功、環境依存スキップ1件。
- [x] GitHub Actions CI run #503でcontract-manifest、0.171.0/0.177.3のスキーマ生成・検証、Releaseビルド、Core/UIテストが成功しました。
- [ ] Visual Studio Experimental Instanceでの受け入れ確認は未完了です。Bedrock/Enterpriseの実環境評価とWindowsからLinuxへの実接続評価は免除・未検証です。リモート差分表示は #392 で別途追跡します。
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

### 2026-12-07: MCP認証診断と環境変数転送（Issue #381）

追跡先は [Issue #381](https://github.com/kkamegawa/vsextensionforcodex/issues/381) です。

- [x] ローカルApp Serverの起動前に、Codexの `config.toml` から有効なMCP設定の環境変数参照を解決。Codexホームとプロジェクト設定から候補名を取得し、同じ実行ファイル・Codexホーム・作業ディレクトリで `codex mcp get --json` を実行して有効設定を解決します。問い合わせの標準出力・標準エラーはログに記録しません。`bearer_token_env_var`、`env_http_headers`、ローカルの `env_vars`、HTTPヘッダーヘルパーが参照する値だけを転送し、リモート専用参照は除外します。
- [x] `CODEX_VS_MCP_ENV_ALLOWLIST` は評価用の上書きとして維持。設定されている場合はconfig由来の参照を置き換え、空の値ならMCP用の独自環境変数を転送しません。任意の継承環境変数は引き続き除外し、ランタイム注入名と拡張機能制御名を拒否します。
- [x] MCP起動とOAuthの状態分類、取得できる場合の数値HTTPステータスを、フィルター可能なイベント診断へ追加。サーバー名・ID、リクエスト内容、URL、ヘッダー、環境変数名・値、生のエラー文は記録しません。
- [x] MCPイベント専用フィルター、config.toml由来の参照、評価用上書き、最小権限の専用トークンを使う方針を英語・日本語READMEに記載。
- [x] OS、Visual Studio、拡張機能、Codex CLIの各バージョンを記録できる英語のみの不具合報告フォームを追加。診断イベントのマニュアルへリンクし、メタデータのみのイベントログをZIP形式で任意添付するよう案内。
- [x] 承認済みの [ADR-025](adr/ADR-025-mcp-environment-references_ja.md) と英語・日本語の実装計画を追加。
- [x] Claudeが実装と英語のみの不具合報告フォームをレビュー。HTTPエラー形式、設定解決、環境制御、ZIP添付案内に関する指摘を反映。
- [x] Claudeの再レビューで、.cmd の引用符、起動前の最大待ち時間、Semaphoreの破棄、日本語の CODEX_HOME 説明を指摘。cmd.exeの /c 用の生コマンドライン形式を維持し、Semaphoreを破棄、設定参照の最大6秒待ちをREADMEに記載、日本語READMEの説明を修正。
- [x] Claudeのコード・文書の分割レビューで、ローダー/TLS/Git制御変数、[mcp_servers] 配下のドットキー、.cmd パス中のパーセント記号、FAQ見出し構造、CLIバージョン例の不足を指摘。危険な変数名を追加拒否し、ルートテーブルのドットキーを認識、パーセント記号入りスクリプトパスの設定照会をスキップ、FAQの質問・アンカー形式を復元、テンプレート例をCLI 0.171.0に整合。
- [x] Claudeの最終分割レビューでは、実装、日英文書、英語のみのIssueフォームに対応が必要な指摘はありませんでした。
- [x] Releaseソリューションをビルドし、警告0件・エラー0件。テストは実行していません。
- [x] 承認済みの日英計画をWikiに公開し、両Home索引を更新。英語ページ(https://github.com/kkamegawa/vsextensionforcodex/wiki/mcp-authentication-diagnostics)と日本語ページ(https://github.com/kkamegawa/vsextensionforcodex/wiki/mcp-authentication-diagnostics_ja)の公開を確認。
- [x] PowerShellで公開ルート、両Homeの表、言語ペア、計画日付を手動検証。Pythonが未導入で取得もネットワーク制限により失敗したため、skillのPython validatorは実行できませんでした。

### 2026-12-07: MCP環境変数の回帰テスト追加

- [x] MCP設定候補の検出、環境変数参照の抽出、不完全な読み取り、config由来の転送、評価用上書き、安全でない名前の拒否を検証する決定的なCoreテストを追加。
- [x] `McpEnvironmentVariableConfigReaderTests` と `CodexProcessHostTests` のRelease対象テストを実行。成功27件、失敗0件、スキップ0件。Releaseソリューションビルドは警告0件・エラー0件。
- [x] ClaudeのPR全体レビューでローダー変数の拒否範囲と複数行設定の走査に関する軽微な問題を確認。拒否対象を限定し、複数行値の状態を追跡して回帰テストを追加。Claudeの最終レビューで対応が必要な指摘はなく、コメント内の `=` の扱いも `FindUnquotedEquals` で確認しました。

### 2026-12-12: Codex CLI 0.175.0対応（#384–#389）

追跡先は [Issue #384](https://github.com/kkamegawa/vsextensionforcodex/issues/384) と子Issue #385–#389 です。承認済み計画: [Codex CLI 0.175 support](https://github.com/kkamegawa/vsextensionforcodex/wiki/codex-cli-0-175-support)。

- [x] 目標を0.175.0、最低要件を0.171.0に設定。必要操作で明確な非互換が示されない限り、安定版0.170.xも引き続き使用可能にしました。
- [x] 契約マニフェスト、バージョンゲート、パッケージハッシュ、インストーラーの固定バージョン、CI/Releaseメタデータ、日英セットアップガイドを更新。x64の0.170.0、0.171.0、0.175.0で4種類のsandbox設定によるApp Server起動を確認しました。
- [x] 0.171.0～0.174.0と0.175.0のstable/experimentalスキーマを比較し、0.170.0～0.175.0のstable/experimentalメソッド面を検証しました。
- [x] スレッド単位のprovider利用状況と月次支出、情報表示のみのmanaged `requirements.allowLocal` 診断、読み取り専用のステージ済み・未ステージ・未追跡worktree変更と上限付き差分を実装しました。
- [x] Claudeレビューを受け、worktree読み取り時のリポジトリ／サブモジュールのcontent filter実行を防止し、ネストした未追跡リポジトリは他の変更を無効化せず除外、rename元パスの区分を修正しました。さらにリクエスト世代・キャンセル所有権とUIスレッド上の状態更新を修正しました。
- [x] 最終Releaseソリューションビルドは警告0件・エラー0件。Coreテスト998件成功、環境依存のスキップ5件。UIテスト844件成功、環境依存のスキップ1件。契約マニフェスト検証と差分の空白チェックも成功しました。
- [x] ユーザーの判断により、BedrockとEnterpriseの実環境評価は免除。どちらも未検証です。
- [ ] Windows Arm64のネイティブ起動確認と、公開ブランチのGitHub CIを完了する。CIの互換性ジョブはサポート対象の最低版0.171.0と上限版0.177.3だけを対象にする。
- [ ] Visual Studio Experimental Instanceの表示・アクセシビリティ確認を完了する。WindowsからLinuxへの実接続確認は免除され、未検証のままです。リモート差分表示は #392 で別途追跡します。
- [ ] 残る統合受け入れ証跡を記録するまで、#389と親Issue #384をオープンのままにします。

### 2026-12-12: PR #390 Copilotレビュー対応

- [x] 未解決だったCopilotスレッド13件に対応しました。利用量の原子的な反映、worktree要求のスコープと選択変更時のリセット、provider単位の利用量読み取りと通知、カスタムproviderでの利用量表示、rate-limitの安全なマージ、外側のspend-controlフラグを修正しました。
- [x] Releaseソリューションビルドは警告0件・エラー0件。Release Coreテストは1,007件成功、環境依存のスキップ5件、失敗0件。Release UIテストは863件成功、環境依存のスキップ3件、失敗0件。
- [x] このローカルビルドでは、固定版0.171.0のCLI実行ファイルが環境になかったため、既存の0.171.0スキーマを使用しました。この実行に限りスキーマキャッシュ検証を迂回しています。生成スキーマや検証迂回はコミットしていません。
- [x] GitHub Actions CI run #504でPR #390のレビュー対応を検証しました。contract-manifest、0.171.0/0.177.3のスキーマ生成・検証、Releaseビルド、Core/UIテスト、ARM64 smoke checkが成功しました。
- [ ] Visual Studio Experimental Instanceでの受け入れ確認は未完了です。WindowsからLinuxへの実接続確認は免除・未検証です。リモート差分表示は #392 で別途追跡します。
### 2026-12-12: Windows x64 での GPT-6.3 Astra

- [x] 公式の 0.177.1 と 0.177.3 の Windows x64 パッケージおよび実行ファイルのハッシュを検証しました。両版で PR #390 の Worker が Ready になり、一覧に Astra を返しました。両版の App Server で ChatGPT にサインインし、一時的な会話で Astra の短いテキスト応答を確認しました。
- [x] #385 が追跡する 0.175.0 のリリース検証とは別に、Astra の最低要件を 0.177.1、Windows x64 の推奨を 0.177.3 と記載しました。Astra の Visual Studio 実画面、Windows Arm64、リモート接続は未検証です。
