# Codex for Visual Studio

ローカルの Codex CLI app server を Visual Studio 内から起動し、チャットツールウィンドウとして利用できるようにする拡張機能です。ストリーミング応答、承認を伴うコマンド実行とファイル変更、スラッシュコマンド、カスタムスキルの呼び出し、ワークスペースコンテキストの受け渡しに対応します。

本拡張はアウトプロセスの `Microsoft.VisualStudio.Extensibility` 拡張 (`net10.0-windows10.0.22621.0`) で、`net10.0` のワーカープロセスを起動します。ワーカーが `codex app-server` の子プロセスを保持し、改行区切りの JSON-RPC を stdio 経由でやり取りします。資格情報を Visual Studio 側で扱うことはありません。
サインインは Codex CLI で行います。

## 使い方

[![Codex for Visual Studio の使い方](https://img.youtube.com/vi/J5mvALbV8Mk/0.jpg)](https://youtu.be/J5mvALbV8Mk)

## 動作要件

- Windows (x64 または Arm64)
- Visual Studio 2026 18.12 以降 (Community / Professional / Enterprise)
- [rust-v0.175.0 リリース](https://github.com/openai/codex/releases/tag/rust-v0.175.0) に含まれる公式 Windows 版 Codex CLI 0.175.0 パッケージ (x64 または Arm64)。正式な最低バージョンは 0.171.0 です。安定版 0.170.x は、必須操作との明確な非互換が確認されない限り互換モードで受け入れます。0.170.0 未満のバージョンと、安定版 0.171.0 より前のプレリリース（0.171.0 のプレリリースを含む）は拒否します。回帰確認の固定版は 0.171.0、0.172.0、0.173.0、0.174.0、推奨対象版は 0.175.0 です。
- `codex login` でサインインできる ChatGPT アカウント
- ChatGPT でサインインして GPT-6.3 Astra を使う場合は Codex CLI 0.177.1 以降が必要です。Windows x64 で Astra を使う場合は 0.177.3 を推奨します。[GPT-6.3 Astra の設定](doc/codex-cli-setup_ja.md#gpt-63-astra)を参照してください。

## セットアップ

詳しい手順は [Codex CLI の設定・利用ガイド](doc/codex-cli-setup_ja.md)を参照してください。CLI の導入・認証・設定ファイル、Connection target の全項目、リモートサーバーの準備、接続と診断を説明しています。

1. [Codex 0.175.0 リリース](https://github.com/openai/codex/releases/tag/rust-v0.175.0) から、使用しているマシンに合った Windows パッケージをダウンロードしてローカルディレクトリへ展開します。x64 では `codex-package-x86_64-pc-windows-msvc.tar.gz`、Arm64 では `codex-package-aarch64-pc-windows-msvc.tar.gz` です。下のスクリプトは自動で適切なほうを選びます。単体の `codex-*.exe` ではなく、必ずパッケージを使ってください。Codex はツールを補助プログラム（`bin\codex-code-mode-host.exe`、`codex-resources\codex-command-runner.exe`、Windows サンドボックスのセットアップ）経由で実行します。これらは `codex.exe` と同じ場所に置く必要があり、単体の exe ではすべてのツール呼び出しが "failed to spawn code-mode host" で失敗します。winget は不要です。winget のパッケージは固定リリースより遅れることがあります。正式な最低バージョンは 0.171.0 です。安定版 0.170.x は、必須操作との明確な非互換が確認されない限り互換モードで受け入れます。0.170.0 未満のバージョンと、安定版 0.171.0 より前のプレリリース（0.171.0 のプレリリースを含む）は拒否します。回帰確認の固定版は 0.171.0、0.172.0、0.173.0、0.174.0、推奨対象版は 0.175.0 です。

   ```powershell
   $arch = if ([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq 'Arm64') { 'aarch64' } else { 'x86_64' }
   $package = "codex-package-$arch-pc-windows-msvc.tar.gz"
   $codexRoot = Join-Path $env:LOCALAPPDATA 'OpenAI\Codex'
   New-Item -ItemType Directory -Force -Path $codexRoot | Out-Null
   $archive = Join-Path $env:TEMP $package
   Invoke-WebRequest -Uri "https://github.com/openai/codex/releases/download/rust-v0.175.0/$package" -OutFile $archive
   Get-FileHash $archive -Algorithm SHA256
   tar -xzf $archive -C $codexRoot
   [Environment]::SetEnvironmentVariable('CODEX_PATH', (Join-Path $codexRoot 'bin\codex.exe'), 'User')
   ```

   先に進む前に、表示された SHA-256 をリリースページのそのアセットの値と照合してください。CI は各固定版の完全な Windows x64 package を取得し、`packageSha256` とアーカイブの SHA-256 を照合してから安全に展開し、`sha256` と package 内 CLI entrypoint の SHA-256 を `app-server-contract.json` と照合します。最新安定版の smoke test では公開 release metadata を使って両方の digest を確認します。スキーマ生成と app-server smoke test では package 内 entrypoint を実行します。x64 と Arm64 の package が公開する app-server 契約は同じです。

2. Visual Studio を再起動し、実行ファイルが 0.175.0 を報告することを確認します。

   ```powershell
   $codexExe = [Environment]::GetEnvironmentVariable('CODEX_PATH', 'User')
   & $codexExe --version
   ```

3. ターミナルから一度サインインします。Visual Studio 側が資格情報に触れることはありません。

   ```powershell
   $codexExe = [Environment]::GetEnvironmentVariable('CODEX_PATH', 'User')
   & $codexExe login
   & $codexExe login status
   ```

4. 本リポジトリの最新リリースから `Codex.VisualStudio.Extension.vsix` をダウンロードし、
   ダブルクリック、または **拡張機能 > 拡張機能の管理** からインストールします。

5. Visual Studio を再起動し、**表示 > Codex** を開きます。

6. ソリューションまたはフォルダーを開き、プロンプトを送信します。最初のターンでワーカーと
   `codex app-server` の子プロセスが起動します。反応がない場合は [FAQ](#faq) を参照してください。

### リモート app-server への接続（Preview・任意）

既定では Codex はローカルの `codex app-server` 子プロセスで動作します。別のマシンで起動済みの app-server でターンを実行するには、次の手順を行います。

> **Preview 機能です。** 上流の WebSocket 転送は実験的機能です。リモート app-server の起動と管理は利用者が行い、拡張機能が管理するのは自身の接続だけです。ルートのヘルスチェックと、サーバー過負荷応答に対する特定の読み取り専用リクエストの上限付きリトライは利用できます。アカウント、プロファイル、作業ルート、接続を変更すると、以前の所有者の選択状態とキャッシュを消去します。サインインまたはサインアウトの後は、拡張機能が新しいセッションに自動で接続します。一時的な接続断では、上限付きの自動再接続と履歴復旧を試みます。認証・証明書・プロファイル・所有者の変更では自動復旧を停止するため、原因を解決して明示的に再接続してください。

1. リモートマシンで WebSocket リスナーを有効にして app-server を起動し、bearer トークンをこのコンピューター上のファイルに保存します。拡張機能はリモート側の起動・更新・ファイル同期を行いません。
2. 両方のマシンが同じ作業ツリーを参照できるようにします。例: ローカルは `C:\src\repo`、サーバーは `/home/<user>/src/repo`。
3. Codex ツールウィンドウのツールバーにある接続先ボタン（`Local` と表示）を選択し、**Add** を選択します。
4. 名前、エンドポイント（`wss://<remote-host>:<port>`。平文の `ws://` は `localhost` とループバック IP アドレスのみ許可）、トークンファイルのパス（ローカルドライブ上の絶対パス。例: `C:\tokens\app-server.token`）、ローカルルート、サーバールートを入力し、**Enabled** をオンにして **Save profile** を選択します。
5. 必要に応じて **Check health** を選択します。エンドポイントのルートにある `/healthz` と `/readyz` へ認証なしのリクエストを送り、結果を接続状態とは別に表示します。正常という結果は、JSON-RPC、認証、ルーティングされたエンドポイントパスが動作することを保証しません。
6. **Connect with this profile** を選択します。ツールバーのボタンにプロフィール名が表示されます。

トークンファイルには 32 文字以上の bearer トークンを 1 つだけ記載します（16 KiB 以下、BOM の有無を問わない UTF-8）。拡張機能は接続時にだけトークンを読み取り、WebSocket ハンドシェイクでのみ送信し、保存も表示もしません。ファイルを非公開に保つのは利用者の責任です。トークンを差し替えた場合は、次回の再接続で使われます。

ルートは両方必須です。作業ディレクトリや添付ファイルのローカルパスはローカルルートからサーバールートへ変換され、ローカルルート外の添付ファイルはターン開始前に拒否されます。リモート接続が切断されるか、サーバーが応答しなくなると状態が degraded になります。ツールバーの再起動ボタン（**Reconnect remote app-server**）を選択すると、このウィンドウの接続だけを開き直します。リモートサーバーは再起動されません。適用中のプロフィールが変更されているか未保存の編集がある場合、再接続は拒否されます。保存してから **Connect with this profile** を選択し直してください。ローカル app-server の場合、同じボタンは **Restart local app-server** です。ローカルプロセスに戻すには **Use local app-server** を選択します。

## 制限事項

- **検証上の制限:** SSO を含むエンタープライズ環境は、プロジェクトで利用できないためテストしません。ワークスペース切り替えは、複数のワークスペースを利用できないためテストしません。experimental 機能は実装しますが、テストは最小限にとどまり、期待どおりに動作しない場合があります。[ADR-021](doc/adr/ADR-021-validation-policy_ja.md) に記載した細かな実行状態の組み合わせは事前に網羅テストせず、Issue が報告された場合または問題に遭遇した場合に再現します。Visual Studio Experimental Instance はテスト用の実行環境であり、Codex の experimental 機能とは別です。
- **Codex CLI のバージョン方針:** 正式な最低バージョンは 0.171.0、回帰確認の固定版は 0.171.0、0.172.0、0.173.0、0.174.0、推奨対象版は 0.175.0 です。安定版 0.170.x は、必須操作との明確な非互換が確認されない限り互換モードで受け入れます。安定版 0.170.x の互換例外を除き、0.171.0 未満のバージョン（0.171.0 のプレリリースを含む）と、バージョンを判定できないサーバーは接続時に拒否します。その他の未固定リリースは個別に動作を検証していません。app-server のプロトコル形状の違いにより、要求が失敗したりイベントが欠落したりすることがあります。
  安定版 0.170.x の互換例外を除き、0.171.0 未満の未対応バージョンだけで再現する問題は対象外です。
- **Codex CLI を複数インストールしていると、意図しないバージョンが選択されることがあります。**
  バージョン管理ツール (mise)、winget、npm、Codex デスクトップアプリはそれぞれ別の場所に `codex`実行ファイルを配置し、`PATH` 上で先に見つかるものが最新とは限りません。ワーカーは次の順序で実行ファイルを解決します。
  1. 環境変数 `CODEX_PATH`
  2. ワーカーオプションで指定された明示パス
  3. `PATH` 上の `codex.exe` (`WindowsApps` の実行エイリアスは除外)
  4. `%LOCALAPPDATA%\OpenAI\Codex\bin`

  `where.exe codex` ですべての候補を確認できます。複数表示される場合は使用したい実行ファイルを`CODEX_PATH` に設定し、Visual Studio を再起動してください。
- **npm 経由のインストールは推奨しません。** `@openai/codex` npm パッケージはこの構成で問題が出ることが分かっています。Node.js の更新後にシムが解決できなくなり、app server が起動直後に終了します。公式 standalone リリース実行ファイルを使用してください。
- **スキル機能は Codex CLI に依存します。** スキルは app server の `skills/list` から取得します。CLI が
  未実装の場合、`Skills` グループにはカタログが利用できない旨が表示され、そのセッションの間は組み込み
  コマンドのみでスラッシュメニューが動作します。`interface.iconSmall` で宣言されたスキルアイコンは
  描画されず、すべての行が固定グリフを使用します。スキル固有の承認要求は許可せず拒否します。
- app-server 契約の対象は 0.175.0、回帰確認版は 0.171.0、0.172.0、0.173.0、0.174.0 です。CI は固定したパッケージのハッシュを検証し、0.170.0 の互換例外、0.171.0 の正式な最低境界、回帰確認版、0.175.0 の対象版で app-server の起動と `initialize` 完了を確認します。x64 ではこれらの各バージョンで Windows sandbox の4種類の設定も smoke test します。Windows Arm64 のネイティブジョブでは 0.175.0 を展開し、同じ4種類の設定で確認します。このテストが確認するのはプロセス起動と `initialize` 完了までで、実際にどの sandbox backend でコマンドが実行されるかではありません。最新安定版も非ブロッキングの初期化 smoke test で確認します。schema 生成とビルドは manifest の固定バージョンを使用します。ローカル実行ファイルは必ず `codex --version` で確認してください。
- 本拡張は Windows 上の Visual Studio 専用です。Visual Studio Code 版やクロスプラットフォーム版はありません。

## FAQ

**表示メニューに Codex ツールウィンドウが出てきません。**
Visual Studio 2026 18.12 以降であること、**拡張機能 > 拡張機能の管理** に本拡張が表示され有効に
なっていることを確認し、VSIX インストール後に Visual Studio を一度再起動してください。

**チャットが応答しない、またはワーカーがすぐ終了します。**
ほとんどの場合は拡張ではなく Codex CLI 側の問題です。ターミナルで `codex --version` (0.175.0)
と `codex login` を確認してください。ターミナルでは成功するのに Visual Studio では失敗する場合は、
別の `codex` が起動しています。[制限事項](#制限事項)のとおり `CODEX_PATH` で固定してください。

**ChatGPT で使える gpt-6.1 などのモデルがモデル選択に出てきません。**
モデル選択には Codex CLI の `model/list` が返したモデルがそのまま表示されます。Codex のモデル一覧は CLI のバージョンごとに配信されるため、`gpt-6.1-sol` は Codex CLI 0.159.1 以降でのみ表示されます。`codex --version` で確認し、0.175.0 に更新してから Visual Studio を再起動してください。

**Codex は応答するのに、ファイル編集やコマンドが "failed to spawn code-mode host" ですべて失敗します。**
`CODEX_PATH` が補助プログラムのない単体の `codex.exe` を指しています。[セットアップ](#セットアップ) の手順でリリースパッケージを展開し、`bin\codex-code-mode-host.exe` と `codex-resources\` が `codex.exe` と同じ構成で並ぶようにしてから、Visual Studio を再起動してください。

**特定の Codex CLI を固定するには？**
環境変数を設定し、変更を引き継ぐために Visual Studio を再起動します。

```powershell
[Environment]::SetEnvironmentVariable('CODEX_PATH', 'C:\path\to\codex.exe', 'User')
```

**ログはどこにありますか？**
`%TEMP%\Kkamegawa.CodexForVisualStudio\diagnostics.log` です。拡張とワーカーが同じファイルに書き込み、それぞれ `[EXTENSION]` と `[WORKER]` のタグが付きます。URL や資格情報らしき値は書き込み前にマスクされます。

<a id="capture-diagnostic-events"></a>
**診断イベントを記録するには？**
`CODEX_VS_DIAGNOSTICS` を Windows のユーザー環境変数に設定し、Visual Studio を再起動して拡張と Worker に反映させます。`1` は登録済みのすべてのイベントを記録し、登録されていない RPC method 名や形式が不正な method 名も固定イベント名 `rpc/unknown` と `rpc/invalid-method` にまとめて記録します。完全一致するイベント名、または末尾に `*` を付けた前方一致フィルターをカンマ区切りで指定できます。`$/cancelRequest` や `$/progress` など既知の StreamJsonRpc 組み込み method も登録されています。登録済み Worker method は `worker/...` の wire 名、または対応する App Server の正式名でフィルターできます。両方に共通する名前は正式名で記録されます。たとえば `thread/delete` は削除イベント、`thread/*` は登録済みの `thread/...` イベント、`worker/thread/*` は登録済みの Worker thread method すべて（正式名で記録される method を含む）を記録します。大文字と小文字は区別しません。未設定、空欄、`0` は記録を無効にします。

```powershell
[Environment]::SetEnvironmentVariable('CODEX_VS_DIAGNOSTICS', 'thread/delete', 'User')
# 登録済みのすべてのイベントを記録する場合:
[Environment]::SetEnvironmentVariable('CODEX_VS_DIAGNOSTICS', '1', 'User')
# イベント記録を無効にする場合:
[Environment]::SetEnvironmentVariable('CODEX_VS_DIAGNOSTICS', $null, 'User')
```

イベントはメタデータのみを含む JSONL ファイルとして `%TEMP%\Kkamegawa.CodexForVisualStudio` に保存されます。ファイル名は `events-<component>-<pid>-<UTC>.jsonl` で、`component` は `extension` または `worker` です。各プロセスが個別のファイルを書き込みます。`correlationId` は Extension と Worker の同じ RPC を突き合わせる HMAC 値で、wire request ID は記録しません。5 MiB ごとにローテーションし、最大 3 個のバックアップを保持します。起動時に各 component の終了済みセッションを新しい順に 3 件まで残し、実行中プロセスのログは保持します。一般的な拡張と Worker のログには、引き続き `diagnostics.log` を利用できます。

MCP イベントだけを記録するには、`CODEX_VS_DIAGNOSTICS` を `mcpServer*,item/mcpToolCall/*` に設定します。MCP の起動イベントには固定分類の状態と、取得できる場合は HTTP ステータスコードを記録します。サーバー名、リクエスト内容、会話IDや登録ID、URL、ヘッダー、環境変数名・値、エラー本文は記録しません。`mcpServer/environment` イベントには、config.toml参照の有無・解決状態、参照値の不足、一部またはすべての値を転送した状態だけを固定分類で記録します。

WorkerはローカルApp Serverの起動前に、Codexの有効なMCP設定から環境変数参照を解決します。`CODEX_HOME` が設定されていればその配下の `config.toml` を使い、未設定なら `%USERPROFILE%\.codex\config.toml` を使います。さらに、信頼済みプロジェクトの `.codex/config.toml` も対象にします。設定参照の解決には最大6秒かかる場合があります。各MCP設定はCodex CLIで解決するため、設定レイヤーとプロジェクト信頼の判定はCodex側が行います。`bearer_token_env_var`、`env_http_headers` の値、ローカルの `env_vars`、HTTPヘッダーヘルパーの環境変数参照を転送します。リモート環境専用の `env_vars` は転送しません。追加できる名前は最大32個です。`NODE_OPTIONS`、`NODE_TLS_REJECT_UNAUTHORIZED`、`LD_LIBRARY_PATH`、`GIT_SSH_COMMAND`、`DOTNET_STARTUP_HOOKS`、`XDG_CONFIG_HOME` のような特定のランタイム注入・TLS検証・設定先変更変数と、拡張機能の診断制御変数は拒否します。`NODE_AUTH_TOKEN` や `GIT_TOKEN` のような名前は利用できます。プロキシやTLS関連を含む固定システム環境変数の許可リストは従来どおりです。

`CODEX_VS_MCP_ENV_ALLOWLIST` は評価用の上書きです。設定されている場合は、config.tomlから解決した参照を置き換え、カンマ区切りで指定した名前だけを使います。空の値ならMCP用の追加環境変数は転送しません。転送動作の比較・再現にだけ使ってください。上書き設定や解決した値はイベント診断に記録しません。App Serverからツールや子プロセスへ環境変数が渡る場合があるため、最小権限の専用トークンを使ってください。MCP専用イベントログを採取するときは `CODEX_VS_DIAGNOSTICS` を設定し、Visual Studioを再起動してください。

**停止ボタンを押したのに、ターンが最後まで進んだように見えます。**
停止要求は Codex に送られますが、実行中のコマンドやモデルの応答は、Codex 側で片付くまで少し出力が続くことがあります。実際にどうなったかは `diagnostics.log` で確認できます。停止ボタンを押すと、次の行が記録されます。

- `Interrupt requested by user`：ボタンを押した時刻（`[EXTENSION]`）
- `turn/interrupt requested` と `turn/interrupt acknowledged ... elapsedMs=`：停止要求の送信と、Codex がそれを受け付けるまでの時間（`[WORKER]`）
- `turn completed after interrupt request ... status=... elapsedMs=`：ターンの最終状態と、押してから実際に終わるまでの時間（`[WORKER]`）

`status=interrupted` なら停止は効いています。`completed` の場合は、停止要求が届く前にターンが終わっていました。

**毎回の承認プロンプトを止められますか？**
チャット入力での `/permissions` (別名 `/approve`)、またはツールウィンドウの承認モードピッカーを使用します。組み込みモードは `ask`、`auto`、`full`、`custom` です。`full` は Codex のサンドボックスと通常の承認プロンプトを無効化するため、明示的な確認を求めます。`/model`、`/reasoning`、`/review`などを含むコマンド一覧は [doc/slash-commands_ja.md](doc/slash-commands_ja.md) を参照してください。

**自分の Codex スキルを実行するには？**
チャット入力で `/` を入力します。組み込みコマンドが先に表示され、続いて現在のワークスペースに対して
Codex CLI が返す `Skills` グループが表示されます。スキルを選択するとコンポーザーの上に削除可能なチップが
追加され、コンポーザーは編集可能なまま残るため、プロンプトを追記することも、スキルだけを送信することも
できます。1 ターンに付けられるスキルは 1 つで、別のスキルを選ぶと置き換わります。無効化されたスキルは
表示されますが選択できません。スキルはステアリング用テキストではなく `turn/start` の構造化入力として
渡されるため、ターン実行中は送信が無効になります。完了を待つか、チップを削除してください。

**設定はどこに保存されますか？**
`%APPDATA%\Kkamegawa.CodexForVisualStudio\settings.json` です。承認モード、reasoning effort、サービスティア、実験 API の有効/無効、ローカル app-server の Windows sandbox バックエンドを保持します。ファイルを削除すると既定値に戻ります。破損している場合は無視され、ツールウィンドウがブロックされることはありません。

Worker は現在の接続所有者のスキルカタログを 60 秒間メモリに保持します。ターン開始時には必ず最新のサーバーカタログで選択スキルを再検証し、リモートスキルのパスはホスト上のファイルではなくサーバーの識別子として扱います。CLI はすべてのプロバイダーで安定したアカウント識別を証明できないため（0.159.1 で確認）、スキルキャッシュのディスク読み書きを無効にし、旧 workspace 単位の `skill-catalog\v1` は再利用しません。プロファイル、作業ルート、アカウント、認証所有者の切り替えで、会話、入力、添付、カタログ、使用量、承認を消去します。再接続では新しい分離所有者を確立します。

**MXC の Windows sandbox はどのように使いますか？**
会話の上にある **Windows sandbox** パネルの **Local app-server backend** で選択します。

| 設定 | 拡張機能が渡す値 | Codex の動作 |
|---|---|---|
| Follow Codex configuration（既定） | なし | Codex 設定と管理ポリシーの `windows.sandbox` と features を使用します。 |
| Prefer MXC | `-c features.prefer_mxc=true` | 管理ポリシーが MXC を許可し、`allowLocalBinding=false` を設定していない場合に MXC を使用します。それ以外は設定済みのバックエンドを維持します。 |
| Require MXC | `-c windows.sandbox=mxc` | MXC を要求します。`windows.allow_mxc=false` または管理ポリシーと矛盾すると、Codex が起動を拒否することがあります。 |
| Do not use MXC | `-c windows.allow_mxc=false` | ローカル app-server で MXC を無効にします。CLI 0.170.0 以上が必要です。MXC を必須とするポリシーでは Codex が起動を拒否することがあります。 |

変更は次回のローカル app-server 起動時に反映されます。再接続が必要な間はパネルにその旨が表示されます。リモートプロファイルは変更しません。**Check sandbox status** は `windows.allow_mxc` が取得できる場合に報告し、管理要件も表示します。値がない場合は不明です。App Server は MXC が必須かどうかを公開しません。また、特定のコマンドがどのバックエンドで実行されたかも証明できません。MXC には setup は不要です。選択欄の下にある elevated／unelevated の setup は、それらの legacy バックエンド専用です。選択によって起動できない場合は、サニタイズ済み CLI エラーと設定を確認してください。

**プロキシやファイアウォールの設定は必要ですか？**
ローカルモードは stdio による子プロセスとローカル名前付きパイプを使用し、プロバイダーとの通信は Codex CLI が行います。リモートモードでは Worker が WebSocket と、任意の認証なしルートヘルスチェックを既存のプロキシ設定で実行します。拡張機能はプロキシやファイアウォールの設定を変更しません。

## ビルドとテスト

開発時の前提条件:

- Visual Studio 2026 18.12 or later with the Visual Studio extension development workload
- .NET 10 SDK
- 公式 Codex CLI 0.175.0 完全 Windows package を展開した `bin\codex.exe` (ビルド時の対象プロトコル schema 生成に使用)

復元とビルド:

```powershell
dotnet restore CodexForVisualStudio.slnx
dotnet build CodexForVisualStudio.slnx -c Release --no-restore
```

`schemas/` は Apache-2.0 ライセンスの Codex CLI が生成する出力であり、MIT ライセンスの本リポジトリ
からは意図的に除外しています。cache は `schemas/<version>/<stable|experimental>/` に分離し、CLI version、surface、generator arguments、metadata、schema sentinel がすべて一致する場合だけ再利用します。`schemas/0.175.0/stable/codex_app_server_protocol.schemas.json` が存在しないか古い場合、Windows 上での `Codex.AppServer.Protocol` のビルドが次と同等の処理を自動実行します。

```powershell
pwsh -NoProfile -File scripts/generate-schemas.ps1 -OutputDirectory schemas -Version 0.175.0 -Surface stable -CodexPath $env:CODEX_PATH
```

generator は `CODEX_PATH` を優先し、未設定時は `PATH` 上の `codex` を参照します。固定 schema contract version、安定版 0.170.0 の互換リリース、別管理の正式な最低境界 0.171.0 を受け付けます。CI は `scripts/validate-contract-manifest.ps1` で `app-server-contract.json`（スキーマバージョン 6）を検証します。宣言された各 schema version について、CI は完全な Windows x64 package を取得して `packageSha256` とアーカイブの SHA-256 を照合し、安全に展開してから `sha256` と package 内 CLI entrypoint の SHA-256 を照合し、その entrypoint で stable / experimental schema を生成します。安定版 0.170.0 の互換リリースと 0.171.0 の最低版は、`codex app-server` を起動して `initialize` を完了する smoke test で確認します。0.171.0、0.172.0、0.173.0、0.174.0 の回帰 schema を対象版 0.175.0 と比較します。build と release job は展開済み package の 0.175.0 entrypoint を `CODEX_PATH` として渡します。CI の build job はさらに最新安定版の Windows x64 package を取得し、release metadata の公開 digest でアーカイブと内包 entrypoint を検証してから、`scripts/smoke-app-server.ps1` を使った非ブロッキング確認をその entrypoint に対して実行します。ローカル schema ビルドでは 0.175.0 package の実行ファイルを `CODEX_PATH` に設定してください:

```powershell
$env:CODEX_PATH = "C:\path\to\codex.exe"
dotnet build CodexForVisualStudio.slnx --no-restore
```

単体テストの実行:

```powershell
dotnet test tests/Codex.VisualStudio.Core.Tests/Codex.VisualStudio.Core.Tests.csproj
dotnet test tests/Codex.VisualStudio.Ui.Tests/Codex.VisualStudio.Ui.Tests.csproj
```

app-server の PoC 実行とスキーマの手動生成:

```powershell
dotnet run --project src/Codex.AppServer.Poc/Codex.AppServer.Poc.csproj -- --schema-out schemas --cwd .
```

WindowsApps 経由でインストールされた Codex は、実行エイリアスが子プロセスからブロックされることがあります。その環境では `--codex <standalone-codex.exe のパス>` を指定してください。

VSIX はアウトプロセス拡張プロジェクトが生成します。

```text
src/Codex.VisualStudio.Extension/bin/Release/net10.0-windows10.0.22621.0/Codex.VisualStudio.Extension.vsix
```

本拡張にインプロセスのパッケージプロジェクトはなく、すべての機能をアウトプロセスで実行します。

実装済みの境界と残作業は [doc/implementation.md](doc/implementation.md) を参照してください。

## Visual Studio でのデバッグ

F5 では SDK 管理の実験用インスタンスへ開発ビルドが配置されます。開発ビルドの既定バージョンは、同じ拡張 ID の公開済み `0.6.0` より新しい `0.6.2` です。リリースビルドはタグから明示的な `-p:Version` を渡すため、この既定値の影響を受けません。

1. Visual Studio で `CodexForVisualStudio.slnx` を開きます。
2. `Codex.VisualStudio.Extension` をスタートアッププロジェクトに設定します。
3. `Debug` 構成を選択し `F5` を押します。ビルド、配置、実験用インスタンスの起動が行われます。
4. 実験用インスタンスで **表示 > Codex** を開きます。

ワーカーは `Codex.VisualStudio.Worker.dll` を引数に取る `dotnet.exe` の子プロセスとして動作します。ワーカーのコードをデバッグする場合は **デバッグ > プロセスにアタッチ** から、コマンドラインにこの DLL がある `dotnet.exe` を選び、マネージド(.NET Core) のコードの種類を指定してください。対応するランタイムホストがない場合は、同梱の `Codex.VisualStudio.Worker.exe` が使われます。

## リリース

リリースはタグ駆動です。

1. リリースコミットを `main` にマージします。
2. `vX.Y.Z` タグを push します (ホットフィックスの再公開向けに `vX.Y.Z.W` も使用できます)。
3. リリースワークフローがタグの `main` 所属を検証し、VSIX の `Identity Version` にタグを書き込み
   (`vX.Y.Z` は `X.Y.Z.0` になります)、ビルドとテストを実行して、VSIX を添付した**ドラフトの**
   GitHub リリースを作成します。
4. ドラフトを確認し、準備ができたら GitHub の Releases ページから手動で公開します。タグ push の
   副作用として自動公開されることはありません。

プルリクエストは CI ワークフローで検証され、ソリューションのビルド、両テストプロジェクトの実行、VSIX のビルドアーティファクトへのアップロードが行われます。

## エージェント資産のセットアップ

エージェント資産は Microsoft APM で管理します。`winget` で CLI をインストールします。

```powershell
winget install microsoft.apm
```
```powershell
apm marketplace add github/awesome-copilot
apm install
apm audit --ci --policy apm-policy.yml
```

APM は `.codex/agents/`、`.github/agents/`、`.claude/agents/` を配置します。`apm_modules/` の
依存キャッシュは Git 管理外です。`apm.yml` と `apm.lock.yaml` から `apm install` で再作成できます。

## アーキテクチャ

- UI 層: チャットツールウィンドウ、コンポーザー、承認プロンプト、差分表示
- プレゼンテーション層: チャット ViewModel、ストリーミングバッファー、スラッシュコマンドとスキルを
  統合した候補リスト
- アプリケーション層: セッションライフサイクル、スラッシュコマンドのルーティング、スキルカタログの
  キャッシュと同一性検証、承認ワークフロー、ワークスペースコンテキスト収集
- セキュリティ層: 承認ポリシー、パスアクセス検査、シークレットの秘匿、監査ログ
- プロトコル層: `codex app-server` のプロセスホスト、JSON-RPC ディスパッチ、スキーマとバージョンの
  ガード、通知処理

既定のトランスポートはローカル stdio です。明示したリモートプロファイルは共通エンドポイントポリシーに従って認証付き WebSocket を使用し、Worker が所有するのは自身のソケットのみです。パスと所有者の境界は [パスマッピングと接続状態の分離](doc/path-state-isolation-design_ja.md) を参照してください。

設計・計画ドキュメント: [doc/design.md](doc/design.md)、[doc/plan.md](doc/plan.md)、
[doc/task.md](doc/task.md)、[doc/implementation.md](doc/implementation.md)、
[doc/adr.md](doc/adr.md)。

## セキュリティ

脆弱性の報告方法は [SECURITY.md](SECURITY.md) を参照してください。`codex app-server` の出力はすべて信頼できない入力として扱い、安全な Markdown パイプラインを通して表示し、ログ出力前に秘匿処理を行います。

## ライセンス

本プロジェクトは MIT ライセンスです。[LICENSE](LICENSE) を参照してください。

英語版: [README.md](README.md)。
