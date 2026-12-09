# Azure Container Apps で Voice Live アプリを切り替える

Voice Live で会話している途中に、新しい版を出したらどうなるか。Azure Container Apps（ACA）で v1 から v2 に切り替え、すでにつながっている会話と、切り替え後に始めた会話の行き先を確かめました。

**新しい接続だけを v2 に送り、会話中の WebSocket は v1 に残せました。** v1 を止めると接続は切れます。その場合はつなぎ直し、Blob に保存した会話履歴を読み込んで続きを話します。会話中の接続をそのまま v2 へ移すデモではありません。

> [!WARNING]
> リビジョン操作テストは、Azure 上で実際に配信先を変えたり、旧版を止めたりします。本番や共有環境では実行せず、専用の検証環境を使ってください。

## デモ動画

- [日本語音声で relay を切り替える](docs/demo/azure-japanese-release.mp4) — Azure で新しい relay に切り替え、手動でつなぎ直したあとも会話が続くか試しました。新旧イメージでアプリコードは変えず、リリースを識別するラベルだけ変えています。
- [会話要約を段階的に公開する](docs/demo/feature-rollout.mp4) — A 社に先行公開し、問題が起きたら要約だけを止める場合と v1 へ戻す場合を見比べます。Azure には接続せず、ローカルで再現しています（[日本語字幕](docs/demo/feature-rollout.ja.srt)）。
- [英語音声で front を切り替える](docs/demo/azure-audio-demo.mp4) — Azure で音声をやり取りし、front を切り替えたあとに履歴を復元しました。relay は切り替えていません。
- [構成とリビジョン切り替え](docs/demo/architecture.mp4) — どこで配信先を切り替え、接続が切れたらどう戻るかを説明します。
- [ローカルで接続と履歴を確かめる](docs/demo/local-demo.mp4) — 中継 API と Blob をモックに置き換え、BFF への接続と履歴の読み込みを試します。

## 関連ドキュメント

- [会話要約を段階的に公開する](feature-demo.md) — App Configuration で誰に要約を公開するか、問題が起きたら何を戻すか。Azure で試すときは、元の音声アプリとは別の BFF と relay を使い、Voice Live と専用の Blob コンテナに接続します。
- [無停止デプロイに向けたアプリケーション実装の注意点](application-zero-downtime.md) — 旧版を止めるタイミング、切断後の再接続と履歴の復元など、アプリ側で考えておくこと。

## 検証構成

ブラウザーからの WebSocket 接続は BFF（front）が受け付け、relay が Voice Live へ中継します。会話履歴の保存先は Blob Storage です。front と relay はどちらも ACA の **Multiple リビジョンモード**で動かします。配信先はアプリごとに切り替えるので、片方だけを更新した状態でも通信できる必要があります。

検証環境は Japan East の専用リソースグループに作りました。ACA、Blob Storage、AI Services、ACR、Log Analytics、マネージド ID を使っています。組織のポリシーに合わせて、VNet、Blob の Private Endpoint、Private DNS も追加しました。環境固有のパラメータや詳しい操作ログは公開していません。

## 検証結果

2026 年 12 月 7 日の日本語音声テストでは、会話中の接続を開いたまま、新しいイメージで作った relay のリビジョンに配信先を変えました。手動で接続を閉じてつなぎ直すと、履歴が 2 件復元され、Voice Live は前の会話で伝えた色を「青色」と答えました。このテストでは、障害時に自動で再接続するかどうかまでは試していません。

| 項目 | 結果 |
| --- | --- |
| 配信の切り替え | v1 の WebSocket を開いたまま v2 が Ready になり、通常 URL の新しい接続を v2 に送れた。v1 にも戻せた。 |
| `candidate` ラベル | 通常 URL の配信先を変えずに、ラベル URL から v2 を確認できた。 |
| 会話の復元 | 旧リビジョンを止めたあと、新しい Voice Live セッションに Blob の履歴を読み込むと、前の発言を踏まえた応答が返った。 |
| 音声 | 合成 WAV を文字起こしし、音声で応答が返った。応答は 16 チャンク、355,200 バイト（約 7.4 秒）。 |
| 負荷 | 1・2・4 並列で、計 7 件の要求が成功。スケールアウトは起きなかった。 |
| メモリ上限 | 0.5 GiB に制限した別の ACA Job が終了コード 137 で終了した。`OOMKilled` の記録や、アプリ本体がどこまでメモリを使えるかは確認していない。 |

少数の合成データを使った短時間のテストです。本番の負荷に耐えられるか、すべての接続を維持できるかまでは分かりません。詳しい条件は[この PoC での確認範囲](application-zero-downtime.md#11-この-poc-での確認範囲)にまとめています。

## ファイル構成

| パス | 内容 |
| --- | --- |
| `app.py` | 検証用の BFF と Voice Live 中継 API |
| `infra/main.bicep` | リソースグループと基本リソースを作る Bicep の入口（サブスクリプションスコープ） |
| `infra/resources.bicep` | ACA 環境、Storage、AI Services、ACR、ID など |
| `infra/private-network.bicep` | VNet、Private Endpoint、Private DNS、VNet 統合 ACA 環境 |
| `infra/apps.bicep` | BFF と中継 API の Container Apps |
| `infra/oom-job.bicep` | アプリ本体とは別にメモリ上限を試す ACA Job |
| `tests/test_app.py` | アプリのローカル単体テスト |
| `tests/live_probe.py` | 合成会話、再接続、会話履歴の復元 |
| `tests/live_audio_probe.py` | WAV 入力、文字起こし、音声応答の保存・再生 |
| `tests/load_probe.py` | 最大 4 並列の音声負荷試験 |
| `tests/revision_probe.py` | トラフィック切替、ラベル、切り戻し、旧リビジョン停止 |
| `tests/front_drain_probe.py` | BFF の旧リビジョン停止と再接続 |
| `tests/auto_reconnect_probe.py` | リビジョン停止後の制限付き自動再接続 |
| `tests/oom_worker.py` | メモリ上限を試す Job のワーカー |

## テスト

### ローカル単体テスト

Python 3 を用意し、リポジトリのルートで実行します。Azure に接続せずに試せます。

```bash
python3 -m pip install -r requirements.txt
python3 -m unittest discover -s tests -v
```

### Azure 上の音声・再接続テスト

Azure CLI でログインし、対象のサブスクリプションを選びます。音声を送る場合は、モノラル・24 kHz・16 ビット PCM の WAV を用意してください。テストトークンは、コードやコマンド引数に書かず、アクセスを制限したパラメータファイルに入れます。コマンドの `<...>` は検証環境に合わせて置き換えてください。

中継 API の既定は英語です。日本語で試したときは `VOICE_LANGUAGE` を `ja-JP`、`VOICE_NAME` を `ja-JP-NanamiNeural` にし、`VOICE_INSTRUCTIONS` には日本語で答えるよう指定しました。ただし、下の `live_audio_probe.py` は英語の `cobalt` を聞き取れたか確認するため、日本語音声にはそのまま使えません。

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

macOS で応答をその場で聞くには、`live_audio_probe.py` に `--play` を付けます。再生には `afplay` を使います。

### リビジョン操作テスト

次の 3 本は、配信先の変更や旧版の停止を伴うテストです。引数は `--help` で確認できます。実行する前に、専用のリソースグループ、アプリ名、URL が合っているかを確認してください。`v1` / `v2` を前提にするテストもあるので、リビジョン名も照合します。

```bash
python3 tests/revision_probe.py --help
python3 tests/front_drain_probe.py --help
python3 tests/auto_reconnect_probe.py --help
```

## 運用上の注意

- **配信 0% と旧版の停止は別です。** 0% にしても会話中の接続は残ります。停止前は新しい接続を受け付けず、進行中の処理が終わるのを待ちます（drain）。終了猶予時間だけに頼らず、クライアントへの通知、履歴の保存、切断するときの再接続も設計しておきます。
- **front と relay は別々に切り替わります。** 新旧が混ざっても通信できるか、どちらか片方を戻した場合も含めて確かめます。
- **`minReplicas: 1` は最低台数です。** 切り替え先でどれだけ会話を受けられるかは、同時会話数や音声バッファ、メモリ使用量を測って見積もります。
- **ラベル URL はアクセス制御の代わりになりません。** デモは共通のテストトークンを使い、ユーザーごとの権限や会話 ID の所有者は確認していません。本番に持ち込むなら、認証・認可に加え、履歴をどれくらい残すか、ログに載せてよい情報は何かも決めてください。

## 検証環境の状態

2026 年 12 月 5 日に確認した時点では、front と relay ともに通常トラフィックは v6 が 100%、切り戻し先の v2 が 0% でした。v6 と v2 は各アプリで `minReplicas: 1`。front の `candidate` ラベルは v2 を指し、v1 と v3〜v5 は非アクティブでした。現在の配信先を示すものではありません。

検証用のリソースは残してあります。ACA のレプリカ、ACR、ログ、Private Endpoint などは料金がかかることがあります。片付ける場合は、ほかのデモが使っていないか、必要なデータが残っていないかを管理者と確認してから削除してください。

## 参考資料

- [ACA のリビジョン](https://learn.microsoft.com/azure/container-apps/revisions)
- [ACA のカスタム VNet](https://learn.microsoft.com/azure/container-apps/custom-virtual-networks)
- [Voice Live](https://learn.microsoft.com/azure/ai-services/speech-service/voice-live)
