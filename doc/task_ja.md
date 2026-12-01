# task_ja.md — 日本語作業記録

以下は[英語の作業記録](task.md#2026-12-01-configured-default-provider-for-new-conversations-issue-350)に追加したIssue #350の日本語版です。

## 2026-12-01: 新規会話での設定済みproviderの使用（Issue #350）

関連Issue: [親Issue #350](https://github.com/kkamegawa/vsextensionforcodex/issues/350)、実装[#352](https://github.com/kkamegawa/vsextensionforcodex/issues/352)、文書[#351](https://github.com/kkamegawa/vsextensionforcodex/issues/351)、Visual Studio受け入れ確認[#353](https://github.com/kkamegawa/vsextensionforcodex/issues/353)。承認済み計画: [英語Wiki](https://github.com/kkamegawa/vsextensionforcodex/wiki/config-default-provider) / [日本語Wiki](https://github.com/kkamegawa/vsextensionforcodex/wiki/config-default-provider_ja)。

- [x] composerからprovider選択と既定provider設定操作を削除し、model選択、保存済み会話のprovider表示、provider案内を維持。
- [x] 新規会話のmodel一覧取得とthread開始ではprovider上書きを省略。保存済み会話は保存providerを使い、Gateway OAuthには設定済みproviderを使う。
- [x] 0.169/0.171の設計文書と回帰テストを英語・日本語で更新。
- [x] Releaseソリューションビルドは警告0・エラー0。Debug/ReleaseのUIテストはそれぞれ795件成功、環境依存のsymlinkテスト3件をスキップ、失敗0件。
- [ ] Visual Studio 18.13 Experimental Instanceでcomposerを確認する。computer-useのウィンドウアクティブ化が2回失敗したため、スクリーンショットによる受け入れ確認はIssue #353で保留中。
