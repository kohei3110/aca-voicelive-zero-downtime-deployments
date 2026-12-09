# ACA + Voice Live 無停止リリース検証

Azure Container Apps（ACA）で Voice Live アプリをリリースする際の、リビジョン切替・切り戻し・会話の再接続を検証するサンプルです。

> [!WARNING]
> このリポジトリには、専用の検証環境で実行する Azure 操作テストが含まれます。実行すると ACA のトラフィックやリビジョン状態が変わる場合があります。本番環境では実行しないでください。
>
> 検証用 Azure リソースは削除されずに残っており、継続課金が発生する可能性があります。利用中のリソースやリソースグループを確認してから、管理者と削除要否を判断してください。

## デモ動画

- [構成とリビジョン切替](docs/demo/architecture.mp4): 構成、切替、再接続、検証範囲の解説。
- [ローカル接続デモ](docs/demo/local-demo.mp4): BFF の接続と履歴読み込みの実行結果。中継 API と Blob はモックです。
- [日本語音声・新リリースの検証](docs/demo/azure-japanese-release.mp4): 日本語音声で会話し、新しい relay リビジョンへの切替後、明示的に再接続して履歴を復元した結果。両イメージのアプリコードは同じで、リリース識別ラベルが異なります。
- [英語音声・front 切替の検証](docs/demo/azure-audio-demo.mp4): 実際の英語音声入出力と front 切替後の履歴復元。relay は切り替えていません。

## 関連ドキュメント

アプリケーションの設計・実装については、[無停止デプロイに向けたアプリケーション実装の注意点](application-zero-downtime.md)を参照してください。

App Configuration を組み合わせた顧客別の機能公開、要約機能だけの停止、リビジョンの切り戻しは、
[会話要約の段階公開デモ](feature-demo.md)を参照してください。既存の音声アプリとは別の BFF / relay を使い、
実際の Voice Live と専用 Blob コンテナを利用します。

## 検証構成

BFF と Voice Live 中継 API をそれぞれ ACA の **Multiple リビジョンモード**で動かし、会話履歴を Blob Storage に保存します。リビジョンの切替はアプリごとに行うため、BFF と中継 API のバージョン間で互換性を保つ必要があります。

検証環境は Japan East の専用リソースグループに作成しました。ACA、Blob Storage、AI Services、ACR、Log Analytics、マネージド ID に加え、組織ポリシーへの対応として VNet、Blob Private Endpoint、Private DNS を使用しています。環境固有のデプロイパラメータや詳細な操作記録は、機密情報保護のため公開リポジトリに含めていません。

## 検証結果

**新規接続の切替と切り戻し、旧リビジョン停止後の会話復元を確認しました。既存の Voice Live 接続を新リビジョンへ移動できるわけではありません。** 接続が切れた場合は、新しい接続を作り、保存済みの会話履歴から復元します。

| 項目 | 結果 |
| --- | --- |
| リビジョン切替 | v1 の WebSocket 接続を維持したまま v2 を Ready にし、通常 URL の新規接続を切替・切り戻しできた |
| ラベル | `candidate` ラベル経由で v2 を確認。通常 URL のトラフィックとは独立していた |
| 会話復元 | 旧リビジョン停止後、新しい Voice Live セッションで Blob の履歴を復元し、以前の発言を回答に利用できた |
| 音声 | 合成 WAV の文字起こしと音声応答を確認。応答は 16 チャンク、355,200 bytes（約 7.4 秒） |
| 負荷 | 1・2・4 並列の合計 7 要求が成功。スケールアウトは発生しなかった |
| メモリ上限 | 0.5 GiB 制限の分離 ACA Job が exit code 137 で終了。`OOMKilled` の明示的記録や、実アプリの OOM 閾値は確認していない |

結果は少数の合成データによる短時間の検証であり、本番規模の容量や、すべての接続の維持を保証するものではありません。音声の詳細、試験条件、未検証事項は [アプリ実装の注意点](application-zero-downtime.md#11-この-poc-での確認範囲) を参照してください。

2026-12-07 の日本語音声検証では、新しいイメージから relay のリビジョンを作成し、既存接続が応答する状態でトラフィックを切り替えました。接続を手動で閉じて再接続すると履歴 2 件を復元し、以前に伝えた「青色」を回答しました。障害時の自動再接続は検証していません。

## ファイル構成

| パス | 内容 |
| --- | --- |
| `app.py` | 検証用 BFF と Voice Live 中継 API |
| `infra/main.bicep` | リソースグループと基本リソースを作成するサブスクリプションスコープのテンプレート |
| `infra/resources.bicep` | ACA 環境、Storage、AI Services、ACR、ID など |
| `infra/private-network.bicep` | VNet、Private Endpoint、Private DNS、VNet 統合 ACA 環境 |
| `infra/apps.bicep` | BFF と中継 API の Container Apps |
| `infra/oom-job.bicep` | メモリ上限を確認する分離 ACA Job |
| `tests/test_app.py` | アプリのローカル単体テスト |
| `tests/live_probe.py` | 合成会話、再接続、会話履歴の復元 |
| `tests/live_audio_probe.py` | WAV 入力、文字起こし、音声応答の保存・再生 |
| `tests/load_probe.py` | 最大 4 並列の音声負荷試験 |
| `tests/revision_probe.py` | トラフィック切替、ラベル、切り戻し、旧リビジョン停止 |
| `tests/front_drain_probe.py` | BFF の旧リビジョン停止と再接続 |
| `tests/auto_reconnect_probe.py` | リビジョン停止後の制限付き自動再接続 |
| `tests/oom_worker.py` | OOM 検証 Job が使用するメモリ確保処理 |

## テスト

### ローカル単体テスト

Python 3 と `requirements.txt` の依存関係をインストールし、リポジトリのルートから実行します。

```bash
python3 -m pip install -r requirements.txt
python3 -m unittest discover -s tests -v
```

### Azure 上の音声・再接続テスト

Azure CLI で対象サブスクリプションにログインし、音声入力には mono、24 kHz、16-bit PCM の WAV を用意してください。テストトークンはソースコードやコマンド引数に直接記載せず、アクセスを制限したパラメータファイルで管理します。以下の `<...>` は検証環境に合わせて置き換えてください。

中継 API の言語と音声は `VOICE_LANGUAGE`、`VOICE_NAME`、`VOICE_INSTRUCTIONS` で設定できます。未指定時は英語です。日本語の検証ではそれぞれ `ja-JP`、`ja-JP-NanamiNeural`、日本語で回答する指示を設定しました。以下の `live_audio_probe.py` は英語の合成語 `cobalt` を確認するため、日本語音声にはそのまま使用できません。

```bash
python3 tests/live_probe.py \
  --url 'https://<front-fqdn>' \
  --token-file '<protected-parameters.json>'

python3 tests/live_audio_probe.py \
  --url 'https://<front-fqdn>' \
  --token-file '<protected-parameters.json>' \
  --input '<input.wav>' \
  --output '<response.wav>'

python3 tests/load_probe.py \
  --url 'https://<front-fqdn>' \
  --token-file '<protected-parameters.json>' \
  --input '<input.wav>'
```

音声の再生も行う場合は `live_audio_probe.py` に `--play` を追加します。このオプションは macOS の `afplay` を使用します。

### リビジョン操作テスト

`revision_probe.py`、`front_drain_probe.py`、`auto_reconnect_probe.py` は Azure 上のトラフィックやリビジョンを変更・停止します。専用 PoC のリソースグループ、アプリ名、URL を指定し、処理内容を確認してから実行してください。名前に `v1` / `v2` を使うテストもあるため、対象環境のリビジョン名が一致することも事前に確認します。**本番環境や共有環境では実行しないでください。**

テストごとの引数は次のコマンドで確認できます。

```bash
python3 tests/revision_probe.py --help
python3 tests/front_drain_probe.py --help
python3 tests/auto_reconnect_probe.py --help
```

## 運用上の注意

- 通常トラフィックを 0% にしても、既存 WebSocket の接続先は変わりません。旧リビジョン停止時の切断を想定し、再接続と会話復元を実装します。
- `minReplicas: 1` は最低レプリカ数であり、切替後の負荷を処理できる容量の保証ではありません。会話数、音声バッファ、メモリを実測して計画します。
- ACA の終了猶予時間だけでは、長時間の会話完了を保証できません。停止通知、drain、状態保存をアプリ側で設計します。
- BFF と中継 API の切替は原子的ではありません。両者のバージョン間と、切り戻し時の互換性を確認します。
- ラベル URL はアクセス制御ではありません。候補リビジョンの確認にも認証・認可を別途適用します。
- この PoC はテストトークンを使い、ユーザー単位の認可や会話 ID の所有者確認を実装していません。本番利用前に認証、認可、データ保持、ログの機密情報対策を実装してください。

## 検証環境の状態

**最終確認: 2026-12-05**。両アプリは v6 が通常トラフィック 100%、v2 が 0% の有効なロールバック先でした。front の `candidate` ラベルは v2 を指し、v1 と中間検証版 v3〜v5 は非アクティブでした。各アプリで v2 と v6 の `minReplicas: 1` が稼働していました。以降の環境変更はこの README には反映されていない可能性があります。

検証用リソースは削除していません。ACA のレプリカ、ACR、ログ、Private Endpoint などに料金が発生する可能性があります。削除する場合は、対象リソースグループがこの PoC 専用であることと、必要なデータが残っていないことを確認してから実施してください。

## 参考資料

- [ACA のリビジョン](https://learn.microsoft.com/azure/container-apps/revisions)
- [ACA のカスタム VNet](https://learn.microsoft.com/azure/container-apps/custom-virtual-networks)
- [Voice Live](https://learn.microsoft.com/azure/ai-services/speech-service/voice-live)
