# Visual Studio SDK 18.12 検索 UI 設計

## スコープ

Visual Studio 2026 SDK 18.12 の共通コントロール `SearchBox` を、会話履歴検索と
トランスクリプト検索に採用する。拡張機能の対象は引き続き .NET 10 と Visual Studio 2026
18.12 以降である。この変更では Visual Studio 2022、.NET 8、複数 IDE ターゲット、複数 VSIX
payload を追加しない。

クエリ処理、結果表示、キャンセル、ページング、ナビゲーションは既存の検索処理を維持し、
検索コントロールとコマンドへの入力方法を変更する。

## 検索コントロールの動作

- 検索用の `TextBox` と隣接する検索ボタンを、Visual Studio の `SearchBox` に置き換える。
- コントロール内の検索ボタンを表示する。Enter キーとボタンの両方が `Searching` イベントを
  発生させるため、Remote UI の `ExtensibilityUICommands.EventHandlers` attached property を
  使って既存の非同期検索コマンドへ接続する。
- コマンド引数にはコントロールの現在の `Text` を渡す。Remote UI のコマンド実行と双方向
  プロパティ同期は非同期である。コマンドは非同期検索開始前に引数を対応する ViewModel の
  検索プロパティへコピーし、送信時点の表示テキストで検索する。
- 双方向テキストバインディングを保つ。Visual Studio のクリア操作はバインド済みテキストを
  空にし、既存のプロパティ変更処理を実行する。履歴検索はキャンセルされて管理対象リストが
  更新され、トランスクリプト検索は無効化されて結果が消える。
- どちらのコントロールも `AllowRecentItems=false` とする。検索語にプロジェクト名や会話の
  内容が含まれる可能性があるため、Visual Studio の最近の検索語には保存しない。
- トランスクリプト検索の Escape キーで閉じる動作、履歴パネルを開いた時の検索フォーカス、
  アクセシブル名、検索状態とキャンセル UI を維持する。
- SDK コントロールは Visual Studio ホストプロセスで読み込む。インプロセスの Shell.Styles
  アセンブリを拡張機能の依存関係や VSIX payload に追加しない。

## Unified Settings の互換性ゲート

この変更では Experimental API とローカル Windows sandbox backend の設定を Unified Settings
へ移行しない。拡張機能ではユーザー／profile 設定と solution 単位の設定を区別する必要がある。
安定版 Settings API は最も適切な scope の有効値を返すが、その値を供給した scope は返さない。
Visual Studio の設定にはユーザー単位と solution 単位の両方がある。このため、承認済みの
ユーザー／profile 限定の動作を保証できない。

既存の設定 UI と JSON 永続化を唯一の正本として維持し、同じ設定を Unified Settings に重複
登録しない。必要なユーザー／profile scope を SDK API で証明または強制できるようになった時に
移行を再検討する。

## 検証

自動 UI テストで両方の SearchBox 宣言、`Searching` のコマンド接続とテキスト引数、最近の検索語を
無効にする設定、トランスクリプト検索の Escape 動作、ViewModel 検索語の同期を確認する。
Release UI テストと Release ソリューションビルドは警告をエラーとして成功する必要がある。
2026-12-03 に、メンテナーは Visual Studio 18.13 Insiders Experimental Instance での手動 UI 確認を
Issue #372 の受け入れ結果として承認した。Visual Studio 18.12 での実機検証は未実施。
