# Visual Studio 拡張機能で Codex CLI を設定して使う

[English](codex-cli-setup.md) · [README](../README_ja.md)

このガイドは、現行の拡張機能の利用方法を説明します。正式な最低バージョンは 0.171.0 です。安定版 0.170.x は、必須操作との明確な非互換が確認されない限り互換モードで受け入れます。0.170.0 未満のバージョンと、安定版 0.171.0 より前のプレリリース（0.171.0 のプレリリースを含む）は拒否します。動作評価は最低版 0.171.0 と CI 上限 0.180.0 を対象とし、中間バージョンは評価しません。実機での承認、権限、接続確認が完了するまで、推奨 CLI は 0.177.3 のままです。内部の app-server 契約・schema 対象は 0.180.0 です。最初はローカルで利用してください。Connection target は App Server の接続先を選ぶ画面です。CLI のインストールや実行ファイルの指定はここでは行いません。Connected to: Local、No remote profiles と表示されていれば、通常の利用にリモートプロファイルの追加は不要です。

## 目次

- [GPT-6.3 Astra](#gpt-63-astra)
- [Codex CLI 0.180.0 のサポート](#cli-0180-support)
- [1. 接続方式を選ぶ](#1-接続方式を選ぶ)
- [2. Windows 用 CLI の完全パッケージを導入する](#2-windows-用-cli-の完全パッケージを導入する)
- [3. 同じ CLI で認証する](#3-同じ-cli-で認証する)
- [4. 3種類の設定を区別する](#4-3種類の設定を区別する)
- [5. ローカルで最初の会話を始める](#5-ローカルで最初の会話を始める)
- [6. Connection target 画面の読み方](#6-connection-target-画面の読み方)
- [7. 認証付きリモート App Server を準備する](#7-認証付きリモート-app-server-を準備する)
- [8. 再接続・トークン更新・ローカルへの復帰](#8-再接続トークン更新ローカルへの復帰)
- [9. 設定の問題を調べる](#9-設定の問題を調べる)
- [10. 参照先と検証の範囲](#10-参照先と検証の範囲)

## GPT-6.3 Astra

ChatGPT でサインインして GPT-6.3 Astra を使うには、Codex CLI **0.177.1 以降**と、アカウントおよびワークスペースでのモデル利用権限が必要です。モデルは段階的に提供されます。[OpenAI の Codex モデル案内](https://help.openai.com/en/articles/20001275-chatgpt-work-and-codex)

Windows x64 で Astra を使う場合は、[0.177.3 の完全パッケージ](https://github.com/openai/codex/releases/tag/rust-v0.177.3)を使います。ローカル接続では `CODEX_PATH` に新しいパッケージの `bin\codex.exe` を指定し、Visual Studio を再起動します。リモート接続では、サーバー管理者が App Server ホスト側の CLI を更新した後に再接続します。モデル一覧に **GPT-6.3 Astra** が表示されたら、新しい会話で選択してください。

過去の Astra 個別確認では、Windows x64 の 0.177.1 と 0.177.3 を使用しました。両版で拡張 Worker のモデル一覧に Astra が表示され、ChatGPT サインイン時に App Server が Astra の短いテキスト応答を返しました。この確認はローカルの Worker と App Server が対象で、Visual Studio の表示、Windows Arm64、リモート接続は対象外でした。現在の互換性評価は 0.171.0 と 0.180.0 を対象とし、中間バージョンは評価しません。内部の app-server 契約・schema 対象は 0.180.0 です。

## 1. 接続方式を選ぶ

| | Local（既定） | Remote（Preview） |
|---|---|---|
| Visual Studio | Windows PC | Windows PC |
| Codex の実行場所 | その PC の CLI 子プロセス | 別ホストなどで事前に起動した App Server |
| CLI の選択 | `CODEX_PATH` などによる実行ファイル解決 | サーバー管理者がサーバー側の CLI を指定 |
| CLI のログイン・設定 | Windows ユーザーの Codex ホーム | サーバープロセス実行ユーザーの Codex ホーム |
| 通信 | Worker が管理する標準入出力（stdio） | Worker が管理する WebSocket |
| 作業ツリー | 開いたローカルのソリューション／フォルダー | ローカル／サーバールートから同じ作業ツリーを参照 |
| サーバーの管理 | 拡張機能が子プロセスを起動・再起動 | 管理者が起動・管理し、拡張機能は接続・再接続 |
| 必要なプロファイル | なし | 保存済みで Enabled のリモートプロファイル |

拡張機能は、リモートへのインストール、サーバーの起動・停止・更新、ファイル同期を行いません。内容の異なる2つのチェックアウトにパスを設定しても同期されません。

## 2. Windows 用 CLI の完全パッケージを導入する

必要なものは、Windows x64 または Arm64、Visual Studio 2026 **18.12 以降**、Codex で利用できるアカウント／プロバイダー、拡張機能の VSIX です。

1. README の動作要件にある公式 rust-v0.177.3 リリースへのリンクを開きます。
2. x64 なら `codex-package-x86_64-pc-windows-msvc.tar.gz`、Arm64 なら `codex-package-aarch64-pc-windows-msvc.tar.gz` をダウンロードします。
3. 完全パッケージを使用し、`bin\codex.exe`、`bin\codex-code-mode-host.exe`、`codex-resources\` を含む配置を維持します。単体の実行ファイルでは初期接続できても、ツール実行が `failed to spawn code-mode host` で失敗することがあります。
4. ダウンロードしたアーカイブの SHA-256 を、リリースページにある同じアセットのダイジェストと照合します。`app-server-contract.json` の `packageSha256` はアーカイブ、`sha256` は展開後の `bin\codex.exe` のダイジェストです。`scripts/install-codex.ps1` は両方を検証します。

以下は **PowerShell 7** で実行します。ダウンロードしたアーカイブのパスと、そのパッケージの正しいハッシュを入力します。一致しなければ展開せず停止し、一致すればバージョン専用のディレクトリへ展開します。

~~~powershell
$archive = (Resolve-Path -LiteralPath (Read-Host 'Downloaded .tar.gz path')).Path
$expectedHash = (Read-Host 'SHA-256 for this package from the release page').Trim()
$actualHash = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash
if ($expectedHash -notmatch '^[0-9a-fA-F]{64}$' -or $actualHash -ine $expectedHash) {
    throw 'Package SHA-256 mismatch.'
}
$codexInstall = Join-Path $env:LOCALAPPDATA 'OpenAI\Codex\0.177.3'
New-Item -ItemType Directory -Force -Path $codexInstall | Out-Null
tar -xzf $archive -C $codexInstall
if ($LASTEXITCODE -ne 0) { throw 'Package extraction failed.' }
$codexExe = Join-Path $codexInstall 'bin\codex.exe'
if (-not (Test-Path -LiteralPath $codexExe -PathType Leaf)) {
    throw 'Locate bin\codex.exe in the extracted package and correct codexInstall.'
}
if (-not (Test-Path -LiteralPath (Join-Path $codexInstall 'bin\codex-code-mode-host.exe'))) {
    throw 'The complete CLI package is required.'
}
$version = & $codexExe --version
if ($LASTEXITCODE -ne 0 -or $version.Trim() -ne 'codex-cli 0.177.3') {
    throw 'Expected codex-cli 0.177.3.'
}
$env:CODEX_PATH = $codexExe
[Environment]::SetEnvironmentVariable('CODEX_PATH', $codexExe, 'User')
$version
~~~

アーカイブに追加の親ディレクトリがある場合は、展開先の実際の `bin\codex.exe` を探し、そのフルパスを `CODEX_PATH` に設定してください。隣接するリソースも一緒に維持します。新しい CLI の導入だけで、この拡張機能との動作検証が済んだことにはなりません。

### 使用する実行ファイルを指定する

`CODEX_PATH` に指定するのは実行ファイルそのもののパスです。ディレクトリ、引数付きコマンド、App Server の接続先ではありません。保存する値に引用符自体を含めないでください。

Worker はローカル CLI を次の順に探します。

1. `CODEX_PATH` が指す、実在するファイル。
2. 内部の Worker オプションで明示されたパス。現行 UI は `codex` を指定し、実行ファイル選択画面はありません。
3. `PATH` 上の `codex.exe`、続いて `codex.cmd`／`codex.bat`。WindowsApps の実行エイリアスは除外します。
4. `%LOCALAPPDATA%\OpenAI\Codex\bin` 以下の `codex.exe`。
5. 最後に、指定されたコマンド名での起動を試みます。

`CODEX_PATH` が無効だと別のインストール先へフォールバックする場合があります。アカウントやモデルを調べる前に、指定したファイルを確認します。

~~~powershell
$codexExe = [Environment]::GetEnvironmentVariable('CODEX_PATH', 'User')
if (-not $codexExe -or -not (Test-Path -LiteralPath $codexExe -PathType Leaf)) {
    throw 'Set CODEX_PATH to the intended codex.exe first.'
}
& $codexExe --version
where.exe codex
~~~

`where.exe codex` は `PATH` の検索結果です。Worker が優先する `CODEX_PATH` のファイルを示すものではありません。また `CODEX_PATH` を設定しても `PATH` には追加されません。単なる `codex` コマンドが使えない、または別バージョンを指す場合でも、以下の例の `& $codexExe` で目的の CLI を呼び出せます。

永続化した環境変数を変更したら、**すべての Visual Studio インスタンスを閉じて起動し直します**。起動済み IDE の環境は更新されません。ターミナルでの `$env:CODEX_PATH` だけの指定は、そのターミナルとそこから起動した子プロセスにのみ適用されます。

## 3. 同じ CLI で認証する

Visual Studio と同じ Windows アカウント、同じ Codex ホームで実行します。

~~~powershell
$codexExe = [Environment]::GetEnvironmentVariable('CODEX_PATH', 'User')
& $codexExe login
& $codexExe login status
~~~

ブラウザーでログインを完了し、status コマンドが成功することを確認します。ブラウザーからのコールバック通信が使えず、アカウント／ワークスペースでデバイスログインが許可されている場合は、次を使用できます。

~~~powershell
& $codexExe login --device-auth
& $codexExe login status
~~~

資格情報は Codex CLI が管理します。拡張機能の設定に記入したり、チャットに貼り付けたりしないでください。App Server に接続できていても、プロバイダーのアカウントが未ログインの場合があります。

Windows の既定の Codex ホームは `%USERPROFILE%\.codex` です。意図して `CODEX_HOME` を使う場合は、ログイン処理と Visual Studio の両方に同じ値を渡し、IDE を再起動します。WSL の Linux ホームにある認証・設定は、Windows ネイティブ CLI の状態とは別です。

API キー認証を使う場合は、既存のシークレット管理手段から標準入力に渡す CLI の `login --with-api-key` を使用します。キーをコマンド引数やリモートプロファイルに書かないでください。ローカル子プロセスには `OPENAI_API_KEY` を渡せますが、任意のプロバイダー固有環境変数がすべて転送されるわけではありません。ターミナルで動くプロバイダーでも、この子プロセスで利用できる認証設定への調整が必要な場合があります。

リモート接続では、**サーバーホストでサーバープロセス実行ユーザーを認証**します。ローカル Windows CLI のログインでは、リモート側のプロバイダー認証は完了しません。

## 4. 3種類の設定を区別する

| 設定 | 保存先・管理主体 | 変更方法 |
|---|---|---|
| CLI 実行ファイル | Windows の `CODEX_PATH`、続いて実行ファイル解決の候補 | 環境変数を設定し Visual Studio を再起動 |
| CLI／プロバイダーの既定値 | `%USERPROFILE%\.codex\config.toml` または `CODEX_HOME\config.toml`、信頼済みプロジェクトの設定層 | 対象 TOML を編集し、起動時設定はローカル App Server を再起動して反映 |
| 拡張機能の選択値・リモートプロファイル | `%APPDATA%\Kkamegawa.CodexForVisualStudio\settings.json` | 拡張機能の操作と Connection target 画面 |
| リモートのプロバイダー・設定 | サーバーユーザーの Codex ホームと起動環境 | サーバー管理者が変更し、必要に応じ外部管理サーバーを再初期化／再起動 |

この拡張機能には汎用的な `config.toml` エディター、任意の App Server 起動引数、CLI の `--profile` 選択画面はありません。**リモート接続プロファイル**は接続先、トークンファイルのパス、ルートを保存するもので、Codex CLI の設定プロファイルとは異なります。

通常のローカル利用では TOML の手動編集は不要です。既定値を明示する場合は、既存設定に必要なキーだけを取り込み、ファイル全体を置き換えないでください。

~~~toml
approval_policy = "on-request"
sandbox_mode = "workspace-write"
model_reasoning_effort = "medium"
~~~

ユーザー設定、信頼済みプロジェクトの `.codex\config.toml`、実行時の上書き、組織が強制する要件が結果に影響します。信頼していないプロジェクトではプロジェクト設定を読み込みません。設定と指示を確認してから信頼するか判断してください。組織ポリシーによって選べる値が制限される場合もあります。

拡張機能のモデル・推論・速度・権限の選択によって、ターンの既定値を上書きできます。設定ファイルだけで判断せず、`/status` で選択値と実効状態を確認してください。汎用の CLI 設定プロファイルと権限プロファイルも別の機能です。

拡張機能の JSON には `ExperimentalApiEnabled`、`ApprovalModeId`、`ReasoningEffortId`、`ServiceTierId`、`RemoteProfiles`、`SelectedRemoteProfileName` を保存します。トークン本体は保存しません。拡張機能の実行中は手動編集を避けてください。リセットする場合は IDE を閉じてバックアップしてから削除します。保存済みプロファイルと選択値もリセットされます。

## 5. ローカルで最初の会話を始める

1. **Extensions > Manage Extensions** から VSIX を導入するか、[README](../README_ja.md)のリポジトリリリースリンクからダウンロードして導入し、Visual Studio を再起動します。
2. Codex に作業させたいソリューションまたはフォルダーを開きます。
3. **View > Codex** を開きます。
4. **Connection target** は **Local** のままにします。リモート一覧が空でも正常です。
5. 読み取り中心なら **Chat**、コマンド実行やファイル変更を伴う作業なら **Agent** を選びます。
6. 既定のモデル、またはサーバーが提示したモデルを選び、「ファイルを変更せず、このソリューションのプロジェクト構成を説明して」などの短い依頼を送ります。
7. 接続状態、表示される CLI バージョン、応答のストリーミングを確認します。必要に応じ `/status` を確認します。

ローカル Worker が `codex app-server` を標準入出力で起動し、管理します。リスナーの手動起動、トークンファイルの作成、ターミナル UI の事前起動は不要です。

主な操作は次のとおりです。

| 操作 | 意味 |
|---|---|
| `/model` | サーバーが返したモデルを表示・選択。利用可否はアカウントにも依存 |
| `/reasoning` | 対応する推論強度を選択。ピッカーの既定値は永続化できる |
| `/fast` | 対応する速度／サービスティアを変更 |
| `/permissions` | 権限モードを表示・選択。`/approve` は別名 |
| `/status` | 現在のセッションと次ターン／実効設定を確認 |
| 入力先頭の `/` メニュー | 組み込みコマンドと利用可能なスキル |
| `#` のファイル候補・添付操作 | ワークスペースのコンテキストを範囲内で追加 |
| Stop | 実行中の作業を停止。未確定状態を確認してから次の依頼を送る |

Agent の権限には **Ask for approval**、**Approve on my behalf**、**Full access**、**Custom (config.toml)**、対応する権限プロファイルがあります。Chat は読み取り専用に固定されます。Full access は Codex のサンドボックスと通常の承認要求を無効化するため確認が必要です。Custom では、そのスレッドにすでに適用した上書きを解除できません。そのようなスレッドを Custom に戻す場合は新しいスレッドを開始します。

**Experimental API** は既定でオフで、次回の初期化／再接続から反映されます。対応する実験 API 機能に必要な場合に有効にしてください。CLI の導入や認証の設定ではありません。対応 CLI と experimental API の接続では、会話履歴に未読状態を表示し、「既読にする」「未読にする」を明示操作できます。会話を開いたり操作したりしても、自動で既読にはなりません。明示的な `/shell` コマンドは、対応するどの CLI バージョンでもサンドボックス外で Full access 実行されます。使う前に確認画面と[コマンドガイド](slash-commands_ja.md)を確認してください。

### 承認の再試行、MCP サインイン、ワークスペース通知

コマンドの承認をセッションで再利用できる場合、0.179.0 未満またはバージョン不明の接続先では、再試行が個別の承認なしに実行される可能性を警告します。別のコマンドコールバックには、同じコマンドでも個別の一回限りの判断が必要です。承認要求ごとに期限があります。残り 1 分未満になると警告が表示されます。期限切れの要求には回答できません。

ターン実行中も `/mcp` で状態を確認できます。MCP サインインはターンが実行されていないときだけ開始できます。**Cancel sign-in** はローカルの待機だけを停止します。CLI のリスナーが動作し続ける場合があります。リスナーが使用中なら、状態を更新し、時間を置いて手動で再試行してください。ログイン構文は[コマンドガイド](slash-commands_ja.md)を参照してください。

既存の設定要件によるワークスペース通知は **Next** で切り替え、**閉じる**（Dismiss）で現在の通知を非表示にします。通知文のリンクは操作できないテキストとして表示します。閉じた通知は接続先、アカウント、ワークスペースに応じたハッシュで保存します。安定した所有者情報や保存先が使えない場合はメモリ内に保持します。同じ ID でも内容が変わると再表示します。読み取りが 3 回連続で失敗した場合、または最初の失敗から 15 分経過した場合は、先に到達した条件で古い通知を非表示にします。読み取り成功時に失敗期間をリセットします。[設計](app-server-0-179-design_ja.md)を参照してください。

リリースの検証は[手動受け入れテスト](manual-acceptance-0-8-0_ja.md)を参照してください。

<a id="cli-0180-support"></a>
### Codex CLI 0.180.0 のサポート

契約対象は 0.180.0 ですが、必要な確認がすべて完了するまで利用者向けの推奨版は 0.177.3 のままです。CI の動作評価は最低版 0.171.0 と上限版 0.180.0 で行い、中間バージョンは継続的には評価しません。機能の利用可否は接続中の app-server が使う CLI バージョンで決まります。Local 接続ではローカル CLI、Remote 接続ではサーバー側 CLI が対象です。推奨版の 0.177.3 では 0.180.0 の新機能の一部を利用できない場合があります。ローカル CLI を更新してもリモート側は更新されないため、サーバー管理者がホスト上の CLI を更新してください。以下は 0.180.0 対象での拡張機能の動作を説明し、0.179.0 までの既存動作を維持します。CLI のバージョンだけでは、特定のローカル／リモートシナリオが合格した証拠になりません。

| 機能 | 動作 |
|---|---|
| 承認 reviewer | Chat は読み取り専用で、ユーザーによる確認を使います。Agent モードの Ask はユーザー確認、Auto は自動確認 reviewer を指定します。Custom では、上書き履歴のないスレッドでレビュアーの指定を省きます。以前の指定が残る可能性がある場合は、新規スレッドへの切り替えを確認します。条件を満たす `workspace-write` セッションでは、reviewer が未指定の場合にサーバーが自動確認を既定値にすることがあります。Full access でも確認が必要です。権限ピッカーには要求したモードを表示し、実効権限には現在のスレッドで確認済みの reviewer だけを表示します。変更確認中は未確認状態になります。サーバーの既定値をユーザーの選択として保存しません。 |
| 長時間の MCP 呼び出し | CLI がタスクをポーリングしている間、進捗は該当する MCP ツールカードに表示されます。別の通知を作ったり、入力を求めたりしません。呼び出し／ターンの終了、または接続所有者の変更時にカードの進捗を消します。 |
| ファイル引用 | App Server 接続がローカルでも、引用元がリモート実行環境の場合があります。メッセージのストリーミング中はリンクを無効にします。完了後も、現在の信頼済みワークスペースへのマッピング内で一意に解決できる場合だけリンクを有効にし、クリック時に再確認します。マッピングがない、または曖昧な場合はテキスト表示のままです。安定 API には信頼できる実行環境 ID がないため、マッピングに成功しても元の実行環境との同一性は証明できません。実行環境メタデータのない過去の履歴は、既存の元スレッド resolver を使います。 |
| Gateway 通知 | CLI 0.180.0 以降を使う接続先、登録済み Gateway、機能の有効化が必要です。Gateway 通知は既存の設定要件通知とは別に表示されます。**Dismiss** は表示中の公開 ID をサーバーの Codex ホーム内に gateway scope とともに記録します。同じホームと scope を共有するクライアントは、次回の読み取りで閉じた状態を確認できます。新しい公開 ID の通知は再表示できます。通知内リンクは操作できないテキストです。 |
| 委任・スケジュール済みプロンプト | 履歴とプレビューで、委任プロンプトと対応する cron／heartbeat 実行を識別します。認識済みのスケジュール実行でも、本文形式が不正、未知の wrapper、または非テキストの場合は、会話履歴にはローカライズした出典ラベルだけを表示し、拡張機能は本文をターンの要約、スレッドのプレビュー、ローカル検索に含めません。接続先サーバーは独自の検索インデックスを管理します。拡張機能は履歴を表示し、新しいスケジュール操作は提供しません。 |
| 生成画像 | 保存先は CLI の `tools.image_generation.storage` 設定で決まり、既定値は `codex_home` です。`workspace` は実行環境の作業ディレクトリにある `generated_images` 以下へ保存します。これはスレッドのディレクトリと異なる場合があります。ファイル操作は許可された信頼済みワークスペースのマッピング内に限定されます。安定 API の画像項目には信頼できる実行環境 ID がないため、別マシンの同じ形のパスが同じファイルとは証明できません。保存ファイルを利用できない場合は、有効な inline PNG/JPEG だけをプレビューできます。Base64 デコード後 10 MiB 以下、各辺 4,096 px 以下、合計 16,000,000 px 以下が条件です。`fileId` だけではファイル操作を有効にしません。 |
| 実効設定の読み取り | 利用者向けの新しい設定はありません。推論サマリーと Windows sandbox 診断では、上書き元を除外して実効値を要求します。レイヤー化された preset の読み取り動作は変えません。未対応パラメーターエラーの場合、この接続に限り安全な読み取りを1回再試行できます。 |

ワークスペースへの画像保存を使うには、対象の Codex 設定層に次を追加します。

~~~toml
[tools.image_generation]
storage = "workspace"
~~~

リモート実行では、ファイル操作を行う前に、サーバーが報告した保存先が信頼済みのローカルワークスペースへマッピングされることを確認します。スレッドのディレクトリが実行環境の作業ディレクトリと同じとは限りません。

### 0.180.0 受け入れ確認チェックリスト

特定の build は[手動受け入れテスト](manual-acceptance-0-8-0_ja.md)を使い、次の基準で評価します。

- 公式パッケージと実行ファイルの hash を確認し、0.171.0 と 0.180.0 の stable／experimental schema を生成して、warning のない Release build と Core／UI テストを完了する。
- バージョン境界と 0.179.0 までの既存動作を確認する。0.179.0 未満の接続先に対するセッション承認再試行の警告を含む。
- 新規 Custom スレッドと、上書き済みスレッドのモード変更で reviewer 状態を確認する。該当スレッドの根拠が届くまでは未確認になることを確認する。
- 同時進行する MCP 呼び出し、早着・重複・遅延進捗、完了、再接続／所有者変更を試し、該当カードだけが更新されることを確認する。
- 完了済み・履歴内のファイル引用について、ローカル／マップ済みリモート実行、メタデータ欠落、パスの曖昧さ、ワークスペース境界での拒否を確認する。
- 共有 Codex ホームと分離したホームで gateway 通知を確認する。閉じる成功・失敗と再読込を含む。
- 委任、cron、heartbeat の履歴を transcript、プレビュー、サマリー、検索で確認する。不正形式と非テキストの例も含める。
- 許可／拒否される保存先、inline のみのプレビュー、不正または大きすぎる画像データで生成画像を確認する。
- 上書き元を除外する前後で実効設定値と preset 順を比較する。通常経路で追加要求がなく、明示フォールバックは安全な読み取り1回であることを確認する。
- Visual Studio 2026 でローカルとマップ済みリモート接続を Light、Dark、狭いレイアウトで確認し、操作と情報が見やすいことを確かめる。

### Windows sandbox

**Windows sandbox** パネルで、ローカル app-server のバックエンドを **Follow Codex configuration**、**Prefer MXC**、**Require MXC**、**Do not use MXC** から選択します。選択は次回のローカル app-server 起動時に反映されます。**Check sandbox status** は windows.allow_mxc を取得できる場合に報告し、管理要件も表示します。値がない場合は不明で、App Server は MXC が必須かどうかを公開しません。**Start setup** は legacy の elevated／unelevated の setup を実行します。MXC には setup は不要です。**Do not use MXC** は CLI 0.170.0 以上が必要で、ローカル起動時に windows.allow_mxc=false を渡します。いずれもローカル専用で、リモートホストの設定は行いません。各設定の動作は [README の FAQ](../README_ja.md#faq) を参照してください。

## 6. Connection target 画面の読み方

| 表示・操作 | 意味 |
|---|---|
| **Connected to: Local**／プロファイル名 | 現在の接続先の表示。実際の稼働状態は別途確認 |
| **Remote profiles (Preview)** | オプションの WebSocket 接続用に保存したメタデータ |
| **No remote profiles. Codex runs on the local app-server.** | 保存済みプロファイルがない状態。ローカル利用は可能 |
| **Add** | 新規プロファイルの編集を開始。接続はしない |
| **Remove** | 選択した保存済み情報を削除。外部サーバーは停止しない |
| **Save profile** | メタデータを検証・保存。トークン読取や接続テストはしない |
| **Check health** | 選択した保存済み・有効なプロファイルのリスナーを診断 |
| **Connect with this profile** | 保存済み・有効なプロファイルを適用し RPC 接続 |
| **Use local app-server** | ローカルの子プロセスへ切り替え |
| **Close** | この画面を閉じる |

「Save the profile before connecting with it」は、保存・有効化を済ませ、未保存の変更がない状態にする必要があるという意味です。プロファイルがない、必須項目が不足・不正、編集が未保存の場合、接続ボタンが無効なのは正常です。一覧で選択しただけ、または保存しただけでは接続先は切り替わりません。ただし保存済みの行を選択すると、次回の Worker 接続／起動に使うプロファイルとして選択が永続化されます。未保存の行は保存済みリモート接続先にはなりません。IDE 再起動後も意図した接続先を確認してください。

添付画面の Preview 文言には、アカウント別・接続先別の状態分離が未提供という注意が含まれます。現行コードには所有者変更時の状態クリアや復旧処理もありますが、この表示は状態分離の全シナリオがリリース検証済みであるという保証ではありません。リモートは Preview として、意図したサーバーとワークスペースに限定して使用してください。

## 7. 認証付きリモート App Server を準備する

Visual Studio のプロファイル入力より**先に**、サーバー管理者が次を用意します。

1. 対応プラットフォームの CLI 0.177.3 完全パッケージと、動作する実行ヘルパー。
2. サーバープロセス実行ユーザーのプロバイダー認証。サーバー上で `login status` を確認。
3. サーバールートから参照できる同じ作業ツリー。既存のストレージ／作業環境の運用で内容を一致させる。
4. 十分なランダム性を持つ Bearer トークンと認証付き WebSocket リスナー。
5. ループバック以外では、WebSocket Upgrade に対応し Authorization を App Server へ渡す TLS 接続先。拡張機能は信頼できる TLS を要求し、証明書検証を無効にできない。
6. Windows PC のローカルドライブ上に、**同じクライアント用 Bearer トークン**を保存した非公開ファイル。

認証は2種類あります。Bearer トークンは App Server への接続を認証し、サーバーの Codex ログインはモデル／プロバイダーの利用を認証します。トークンファイルは `auth.json`、OpenAI API キー、JWT の署名シークレットではありません。

### リスナーを起動する

例では環境固有の値を入力します。この文書の作成作業でサーバーを起動することはありません。ローカル確認、SSH 転送、または同一ホスト上の TLS リバースプロキシではループバックで待ち受けます。直接のリモートプロファイル接続先は `wss://<SERVER_HOST>:<TLS_PORT>/<OPTIONAL_ROUTE>` です。平文の `ws://<LOOPBACK_HOST>:<PORT>` はループバックのみ使用できます。

**Windows サーバーの PowerShell 7** では、非公開の親ディレクトリを先に作り、新しいトークンファイルパスを指定します。32バイトの乱数を64文字の16進数にし、画面に表示せず保存します。

~~~powershell
$serverCodex = (Resolve-Path -LiteralPath (Read-Host 'Server codex.exe path')).Path
$serverVersion = & $serverCodex --version
if ($LASTEXITCODE -ne 0 -or $serverVersion.Trim() -ne 'codex-cli 0.177.3') {
    throw 'Expected codex-cli 0.177.3 on the server.'
}
& $serverCodex login status
if ($LASTEXITCODE -ne 0) { throw 'Sign in as the server process user first.' }
$serverTokenFile = Read-Host 'New absolute local token-file path'
if (-not [IO.Path]::IsPathFullyQualified($serverTokenFile)) { throw 'Use an absolute path.' }
if (-not (Test-Path -LiteralPath (Split-Path -Parent $serverTokenFile) -PathType Container)) {
    throw 'Create the private parent directory first.'
}
if (Test-Path -LiteralPath $serverTokenFile) { throw 'Choose a new file; do not overwrite a token.' }
$serverToken = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
$tokenStream = [IO.File]::Open($serverTokenFile, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write)
try {
    $tokenBytes = [Text.Encoding]::UTF8.GetBytes($serverToken)
    $tokenStream.Write($tokenBytes)
} finally {
    $tokenStream.Dispose()
    $serverToken = $null
}
$listenUri = Read-Host 'App Server ws listener URI'
& $serverCodex app-server --listen $listenUri --ws-auth capability-token --ws-token-file $serverTokenFile
~~~

通常のアクセス制御の運用でファイルを非公開にしてください。このコマンドはフォアグラウンドで実行され、停止するまで継続します。

macOS/Linux サーバーの bash では、公式リリースアセットからそのホスト用の 0.177.3 完全パッケージを先に導入します。次のトークン生成例には OpenSSL が必要です。

~~~bash
read -r -p 'Server codex executable path: ' server_codex
server_version=$("$server_codex" --version) || exit 1
[ "$server_version" = "codex-cli 0.177.3" ] || { printf 'Expected codex-cli 0.177.3.\n' >&2; exit 1; }
"$server_codex" login status || exit 1
read -r -p 'New absolute local token-file path: ' server_token_file
case "$server_token_file" in /*) ;; *) printf 'Use an absolute path.\n' >&2; exit 1 ;; esac
[ -d "$(dirname "$server_token_file")" ] || { printf 'Create the private parent directory first.\n' >&2; exit 1; }
(umask 077; set -o noclobber; openssl rand -hex 32 > "$server_token_file") || exit 1
read -r -p 'App Server ws listener URI: ' listen_uri
"$server_codex" app-server --listen "$listen_uri" \
  --ws-auth capability-token --ws-token-file "$server_token_file"
~~~

既存の承認された安全な転送手段で、このトークンを Windows のローカルドライブ上の非公開ファイルへコピーします。クライアント側で別のトークンを生成してはいけません。signed-bearer-token 方式を使う環境では、クライアントファイルには有効な発行済み Bearer トークンを入れ、サーバーの共有署名シークレットは入れません。

リスナーの `--listen` と、App Server の実行バックエンドを選ぶ `--code-mode-host` は別の設定です。この拡張機能からバックエンドは設定しません。CLI 自身の待受 URI に `wss` を指定できるとは限りません。固定版のヘルプは TCP 待受に `ws` を挙げており、TLS 終端とルーティングは環境側で準備します。

### プロファイルに入力する

**Connection target > Add** を開いて入力します。

| 項目 | 入力する値 |
|---|---|
| **Name** | たとえば `Development server`。空でない一意の名前。大文字小文字を区別せず重複を検査 |
| **Endpoint (wss://, or ws:// for loopback)** | クライアントから接続する絶対 WebSocket 接続先。ルーティングパスは可。URL 内の資格情報、クエリ、フラグメントは不可 |
| **Token file path** | Windows のローカルドライブ上の絶対パス。例：`C:\CodexSecrets\development.token`。UNC／ネットワークドライブは不可 |
| **Local root (this PC)** | ローカルのソリューション／フォルダーを含む絶対ルート。例：`C:\src\sample` |
| **Server root (remote app-server)** | サーバーから見た同じ作業ツリーの絶対パス。例：`/srv/work/sample` または `D:\work\sample` |
| **Enabled** | 新規プロファイルは無効で作成される。接続を許可するためチェックする |

トークンファイルは UTF-8（BOM はあってもなくても可）、最大 **16 KiB**、**32文字以上**の ASCII Bearer トークン1個を格納します。前後の空白は除去しますが、途中の空白・制御文字、不正な文字コードは拒否します。シンボリックリンクやジャンクションでも最終参照先はローカルファイルである必要があります。保存時はパスの書式を確認し、接続時に Worker が読取可否と内容を検査します。

**Save profile**、必要に応じ **Check health**、そしてソリューション／フォルダーを開いた状態で **Connect with this profile** を選びます。ツールバーのプロファイル名、接続状態、`/status` を確認します。まず読み取り専用の依頼を送り、サーバーの作業ディレクトリが意図どおりか確認してください。

### ルート対応付けとヘルスチェックを理解する

ローカルルートが `C:\src\sample`、サーバールートが `/srv/work/sample` の場合：

| ローカルパス | サーバーパス |
|---|---|
| `C:\src\sample` | `/srv/work/sample` |
| `C:\src\sample\src\app.cs` | `/srv/work/sample/src/app.cs` |
| `C:\src\sample-other\app.cs` | ローカルルート外のため拒否 |
| リンク先がワークスペース境界を逸脱するパス | 適用される物理パス包含検査で拒否 |

ルートにはディレクトリを指定し、ソリューションファイルや接続 URL は指定しません。相対成分を維持してサーバーのパス規則で変換しますが、ディレクトリ作成、ファイルコピー、ローカルドライブからサーバー共有への変換は行いません。サーバーの権限とサンドボックスはサーバー側で適用します。

ヘルスチェックは Bearer トークンを送らず、接続先の authority 直下の `/healthz` と `/readyz` を要求します。接続先が `wss://<HOST>:<PORT>/codex` でもルート直下への要求です。プロキシには別途ヘルスルートが必要な場合があります。HTTP 成功だけでは WebSocket Upgrade、トークン、初期化、設定したルートの動作を確認できず、ヘルスチェック失敗でも RPC 接続できる場合があります。

## 8. 再接続・トークン更新・ローカルへの復帰

ローカルの管理対象子プロセスには **Restart local app-server**、リモート接続には **Reconnect remote app-server** を使用します。リモートの再接続ではサーバーを再起動しません。

現行実装は一時的な接続／Worker の消失に対して、最大5回、1回45秒、全体5分の上限で自動復旧を試みることがあります。認証、証明書、プロファイル／ルート、所有者の変更では自動復旧を停止します。読み取り専用 RPC の過負荷リトライは別の上限付き処理です。いずれも到達が不明なユーザー入力、承認、シェルコマンド、添付変更を再送する許可にはなりません。

下書きが復元されたら、復旧した履歴と内容を確認してから明示的に送信します。プロファイル・アカウント・ルートの変更では以前の所有者の会話や入力状態がクリアされる場合があるため、接続先の切り替えで下書きが維持されるとは考えないでください。

トークンを更新するときは、サーバーの認証情報更新と合わせて、クライアントファイルを同じ新トークンで置き換えてから明示的に再接続します。Worker は各ハンドシェイクで再読取しますが、内容の変更だけでは再接続しません。プロファイルのメタデータを編集したら、再度 **Save profile > Connect with this profile** を選びます。適用済み情報が古い、または未保存の場合は Reconnect が拒否されます。

ローカルへ戻るには **Use local app-server** を選びます。Remove は保存済み情報を削除し、残るプロファイルがあれば隣接する行を次回接続用の選択として永続化します。現在の接続は停止・切り替えしません。適用中のプロファイルを削除すると再接続／復旧時に検証できなくなるため、別の保存済みプロファイルを明示的に適用するかローカルを選択してください。

## 9. 設定の問題を調べる

| 症状 | 確認・対処 |
|---|---|
| View > Codex がない | 対応 Visual Studio、拡張機能の有効化、導入後の IDE 再起動を確認 |
| CLI が見つからない／別バージョン | `CODEX_PATH` の実ファイルと `& $codexExe --version` を確認し、全 IDE を再起動 |
| 送信しても応答がない | ソリューション／フォルダーを開き、同じユーザー／ホームでログイン確認。接続状態と診断を確認 |
| code-mode host の起動で全ツールが失敗 | 完全パッケージを導入し、ヘルパー・リソースを維持 |
| WSL や別ターミナルだけログイン済み | ネイティブ環境のユーザー、ホーム、`CODEX_HOME`、実行ファイル、継承環境を一致させる |
| モデルがない／拒否される | サーバーのカタログとアカウント権限を確認。リモートならサーバー CLI のバージョンも確認 |
| config.toml の変更が反映されない | プロジェクトの信頼、設定層、拡張機能の上書きを確認。対象サーバーを再起動し `/status` を確認 |
| Connect／Check health が無効 | 保存済み・有効・必須項目入力済みで未保存変更のないプロファイルを選択。Connect 前にワークスペースを開く |
| トークンファイルがない／読めない／不正 | ローカルの絶対パス、実行ユーザーの読取可否、UTF-8・トークン書式・サイズを確認 |
| 認証が拒否される | クライアント Bearer と接続先の検証情報を一致させ、別途サーバーのプロバイダーログインを確認 |
| 証明書が拒否される | 接続先の信頼、ホスト名、証明書チェーンを修正。検証の回避は不可 |
| Healthy なのに接続できない | WebSocket Upgrade／ルーティング、トークン、RPC 初期化を別々に確認 |
| 添付／作業ディレクトリが拒否される | 両ルートが対象ワークスペースを含むか、相対対応、逸脱するリンクを確認 |
| 編集後に Reconnect が拒否される | 保存して更新後のプロファイルを明示的に適用。古い設定で再試行しない |
| 社内ネットワークで失敗 | 継承したプロキシ・CA 環境変数と Windows プロキシ設定を確認。TLS は無効化しない |

診断は **View > Output** の **Codex Diagnostics**、および `%TEMP%\Kkamegawa.CodexForVisualStudio\diagnostics.log` を確認します。拡張機能／Worker の記録にはタグが付き、機密値は伏せられます。共有前にも内容を確認し、CLI／拡張機能のバージョン、Local／Remote、失敗した手順、分類済みエラーを提示します。トークンファイル、`auth.json`、認証済みの生通信は共有しないでください。

ローカル CLI 子プロセスへの環境変数は固定の許可リストで、`PATH`、`PATHEXT`、`CODEX_PATH`、`CODEX_HOME`、`OPENAI_API_KEY`、プロキシ変数（`HTTP_PROXY`、`HTTPS_PROXY`、`ALL_PROXY`、`NO_PROXY`）、対応する CA 変数などを渡します。すべてのシェル変数が CLI へ渡るという意味ではありません。永続環境変数を変更したら Visual Studio を再起動してください。

## 10. 参照先と検証の範囲

- [README](../README_ja.md)：公式リリースへのリンク、必要環境、簡単な導入手順。
- [スラッシュコマンド](slash-commands_ja.md)：コマンドの書式と権限の意味。
- [リモート接続設計](secure-remote-connection-design_ja.md)、[パス／所有者分離](path-state-isolation-design_ja.md)、[接続・履歴復旧](connection-history-recovery-design_ja.md)：実装の境界。
- 固定接続仕様 (app-server-contract.json)：正式な最低版 0.171.0、安定版 0.170.0 の互換リリース、targetVersion 0.180.0、CI 上限 0.180.0。動作の互換性評価は最低版 0.171.0 と上限版 0.180.0 だけで行い、中間 CLI バージョンは評価しません。
- OpenAI 公式ドキュメントの項目名：**Codex CLI**、**Authentication**、**Config basics**、**Codex App Server**。環境固有の接続先はプレースホルダーです。管理者が提示した実際の値に置き換えます。スクリプトは実際の値を対話入力します。

このガイドはソース、CLI 0.159.1 の `app-server --help`、公式手順と照合しました。2026-10-12 の同一 PC のループバック試験では、資格情報の読み込み後に所有者パーティションだけが変わり世代が進まないため、UI が **Connecting / Checking account** のままになる製品不具合を確認しました。修正版は所有者世代を進め、初期化イベントより前に確定所有者の Connecting を通知します。SDK で配置した拡張機能 0.2.1.0、完全版 Windows パッケージ 0.159.1、既存の ChatGPT ログインで再検証し、UI のヘルスチェック、Local→Remote の接続（**Ready / Signed in**）、実際のモデル応答、試験用ワークスペース内のマーカーファイル読取、拒否されたトークンを修正した後の手動再接続が成功しました。外部管理のサーバーはその間同じプロセスで稼働しました。リモートプロファイルを選択済みの状態で別途新規に IDE を起動した場合も、**Ready / Signed in**、CLI 0.159.1、**Connected to: Loopback test** が表示され、Worker は外部リスナーに接続し、ローカル CLI 子プロセスは起動しませんでした。別 PC、TLS、異なる OS 間のマッピング、添付、サーバー側のトークンローテーション、新規プロバイダーログインは今回の検証に含みません。0.162.1 契約については、`codex app-server --help` が 0.159.1 と同一であることと、公式 0.162.1 Windows x64 実行ファイルで `initialize` が完了することを確認しました。上記のループバック、TLS、リモートのシナリオは 0.162.1 では再実施していません。上記の接続試験は履歴情報であり、現行 CLI の対応方針を示すものではありません。正式な最低版は 0.171.0 です。安定版 0.170.x は、必須操作との明確な非互換が確認されない限り受け入れ、0.170.0 未満のバージョンと、安定版 0.171.0 より前のプレリリース（0.171.0 のプレリリースを含む）は拒否します。動作評価は 0.171.0 と 0.180.0 を対象とし、中間バージョンは評価しません。実機での承認、権限、接続確認が完了するまで、利用者向けの推奨版は 0.177.3 のままです。内部の app-server 契約・schema 対象は 0.180.0 です。
