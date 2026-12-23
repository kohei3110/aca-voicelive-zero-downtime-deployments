# Azure Container Apps で Voice Live アプリを切り替える

Azure Container Apps（ACA）上の Voice Live 音声アプリで、会話中の接続を維持しながら新しい版へ切り替えるサンプルです。

**新しい会話は新版へ送り、会話中の WebSocket は旧版に残します。** 旧版は会話の終了を待ってから停止します。接続を新版へ移す仕組みではありません。障害などで切断された場合は、再接続後に Blob Storage の会話履歴を読み込みます。

ブラウザーの接続は BFF（front）が受け付け、relay が Voice Live へ中継します。front と relay は、それぞれ ACA の **Multiple リビジョンモード**で動作します。

## デモ動画

- [日本語音声で relay を切り替える](docs/demo/azure-japanese-release.mp4) — Azure で新しい relay に切り替え、手動でつなぎ直したあとも会話が続くか試しました。新旧イメージでアプリコードは変えず、リリースを識別するラベルだけ変えています。
- [会話要約を段階的に公開する](docs/demo/feature-rollout.mp4) — A 社に先行公開し、問題が起きたら要約だけを止める場合と v1 へ戻す場合を見比べます。Azure には接続せず、ローカルで再現しています（[日本語字幕](docs/demo/feature-rollout.ja.srt)）。
- [英語音声で front を切り替える](docs/demo/azure-audio-demo.mp4) — Azure で音声をやり取りし、front を切り替えたあとに履歴を復元しました。relay は切り替えていません。
- [構成とリビジョン切り替え](docs/demo/architecture.mp4) — どこで配信先を切り替え、接続が切れたらどう戻るかを説明します。
- [ローカルで接続と履歴を確かめる](docs/demo/local-demo.mp4) — 中継 API と Blob をモックに置き換え、BFF への接続と履歴の読み込みを試します。

## 関連ドキュメント

- [会話要約を段階的に公開する](feature-demo.md) — App Configuration で誰に要約を公開するか、問題が起きたら何を戻すか。Azure で試すときは、元の音声アプリとは別の BFF と relay を使い、Voice Live と専用の Blob コンテナに接続します。
- [無停止デプロイに向けたアプリケーション実装の注意点](application-zero-downtime.md) — 旧版を止めるタイミング、切断後の再接続と履歴の復元など、アプリ側で考えておくこと。
- [FE / BFF / BE 構成での Voice Live 無停止リリース設計](docs/voicelive-zero-downtime-design.md) — .NET の 3 層構成を対象に、Voice Live への接続方式（WebSocket 中継、WebRTC + sideband）と既存セッションの保護方式を比較した設計案。
- [C# サンプルの実装・Azure デプロイ・リリース手順](dotnet/README.md) — P1 / P2 / P3a / P3b / P4 の実装、テスト、初回デプロイとリリースコントローラーの使い方。
- [Stg → Prod のリリース運用](docs/cicd.md) — 同一 digest の昇格、認証付きスモークテスト、機能公開とコードの切り戻し。

## ファイル構成

| パス | 内容 |
| --- | --- |
| `app.py` / `demo.html` | BFF・Voice Live 中継 API とブラウザー画面 |
| `feature_demo.py` | 会話要約の段階公開デモ |
| `revision_drain.py` | 旧リビジョンの受付停止と接続・処理数の管理 |
| `retire_revision.py` | トラフィック切替、会話の終了待ち、旧リビジョンの停止 |
| `promote_release.py` | Stg / Prod の front・relay の候補検証とトラフィック切替 |
| `deploy_backend.py` / `run_deployment_job.py` | 旧デモ用の relay 更新処理と ACA Job の起動 |
| `infra/` | Azure リソースの Bicep 定義。基本リソースの入口は `main.bicep` |
| `.github/workflows/` | テストとデプロイの GitHub Actions |
| `tests/` | ローカル単体テストと Azure 上で動かすテストスクリプト |

## テスト

### ローカル単体テスト

Python 3 を用意し、リポジトリのルートで実行します。Azure に接続せずに試せます。

```bash
python3 -m pip install -r requirements.txt
python3 -m unittest discover -s tests -v
```

### Azure 上の音声・再接続テスト

Azure CLI でログインし、対象のサブスクリプションを選びます。音声を送る場合は、モノラル・24 kHz・16 ビット PCM の WAV を用意してください。テストトークンは、コードやコマンド引数に書かず、アクセスを制限したパラメータファイルに入れます。コマンドの `<...>` は検証環境に合わせて置き換えてください。

中継 API の既定は英語です。日本語を使う場合は `VOICE_LANGUAGE` を `ja-JP`、`VOICE_NAME` を `ja-JP-NanamiNeural` にし、`VOICE_INSTRUCTIONS` で日本語の応答を指定します。ただし、下の `live_audio_probe.py` は英語の `cobalt` を聞き取れたか確認するため、日本語音声にはそのまま使えません。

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

> [!WARNING]
> 次のテストは Azure 上の配信先を変更し、旧リビジョンを停止します。本番・共有環境では実行せず、専用の検証環境を使ってください。

引数は `--help` で確認できます。実行前に、対象のリソースグループ、アプリ名、URL、リビジョン名を確認してください。`v1` / `v2` を前提にするテストもあります。

```bash
python3 tests/revision_probe.py --help
python3 tests/front_drain_probe.py --help
python3 tests/auto_reconnect_probe.py --help
```

## デプロイと旧リビジョンの停止

新しいイメージを配備するだけでは、旧版の会話終了待ちと停止は実行されません。手動では次の手順を使います。

GitHub Actions で自動化する場合は、[Stg → Prod のリリース運用](docs/cicd.md)を参照してください。昇格時に旧版は停止しません。以下の退役コマンドは、従来のデモ操作、または切り戻し期間後に計画的に退役する場合の参考です。

### 既存会話を待ってから旧リビジョンを停止する

`retire_revision.py` は、次の順で切り替えます。

1. 通常 URL のトラフィックを新版へ 100% 切り替える。
2. 旧版の新規受付を停止する（drain）。接続済みの WebSocket は閉じない。
3. 旧版の全レプリカで接続・処理数がゼロになるまで待ち、旧版を非アクティブ化する。

**無音や応答の完了では、会話は終了しません。** クライアントが WebSocket を閉じるまで待機します。デモの要約処理も終了待ちの対象です。

#### 実行前の準備

- 旧版・新版の両方に drain 対応コードと Bicep を適用し、`DRAIN_STORAGE_URL` を同じ Storage URL に設定します。`revision-drains` コンテナとアプリの Blob 権限は Bicep で作成します。
- 実行者には、対象コンテナの Storage Blob Data Contributor と、ACA のトラフィック変更・リビジョン停止権限が必要です。Azure CLI でログインし、Storage に接続できる環境から実行します。Private Endpoint のみの場合は、接続可能な VNet 内などで実行してください。
- 新版を配備し、正常に動作することを確認します。front と relay は別々に切り替わるため、新旧の組み合わせでも通信できる必要があります。

drain 未対応の旧版には適用できません。初回導入時は、既存会話の終了を別途確認してから更新してください。

#### 実行コマンド

両方を更新する場合は、まず front に実行し、**完了してから relay に実行**します。front の待機中は旧 relay を停止しないでください。

```bash
python3 retire_revision.py \
  --subscription '<subscription-id>' \
  --group '<resource-group>' --app '<front-app>' \
  --old-revision '<front-app>--v1' --new-revision '<front-app>--v2' \
  --storage-url 'https://<storage-account>.blob.core.windows.net' \
  --timeout 1800

python3 retire_revision.py \
  --subscription '<subscription-id>' \
  --group '<resource-group>' --app '<relay-app>' \
  --old-revision '<relay-app>--v1' --new-revision '<relay-app>--v2' \
  --storage-url 'https://<storage-account>.blob.core.windows.net' \
  --timeout 1800
```

`--timeout 1800` は会話の終了を待つ上限（秒）です。時間を超えても旧版を強制停止しません。

#### 待機中・失敗時の対応

| 状況 | 動作と対応 |
| --- | --- |
| 待機期限を超えた、または状態を取得できない | 旧版は停止しません。切替済みのトラフィックと開始済みの drain はそのままです。原因を確認し、同じ引数で再実行します。 |
| 処理が終わったはずなのに接続・処理数が減らない | 強制終了や書き込み失敗で Blob に接続 ID が残っている可能性があります。全レプリカで対象処理の終了を確認するまで、状態を削除・編集しないでください。 |
| drain 開始後に旧イメージへ戻したい | drain 状態は再起動しても残ります。戻したいイメージを**別のリビジョン名**で配備して切り替えます。 |

drain 中の `/ready` は 503、`/health` は生存確認用に 200 を返します。旧版アプリは新規会話を 503 で拒否しますが、ラベル・リビジョン URL では ACA ingress 側で接続できなくなる場合もあります。状態の共有と受付停止の仕組みは[アプリケーション実装の注意点](application-zero-downtime.md#5-graceful-shutdown-と-drain-を実装する)を参照してください。

### 適用範囲と本番利用時の確認事項

この手順が制御するのは**計画的な切替と停止**です。ACA のスケールイン、障害、手動停止、他のツールによる削除は防げません。drain 中は他のリビジョン操作を行わず、旧版を自動クリーンアップの対象から除外してください。

本番利用に必要な設計をすべて含むサンプルではありません。特に次の点を確認してください。

- **容量:** `minReplicas: 1` は最低台数の指定であり、処理能力の保証ではありません。同時会話数、音声バッファ、メモリ使用量を測り、必要な台数とスケール条件を決めます。
- **認証とデータ保護:** サンプルは共通テストトークンを使い、ユーザーごとの権限や会話 ID の所有者を確認しません。ラベル URL もアクセス制御にはなりません。ユーザー認証・会話へのアクセス権・履歴の保存期間・ログに記録する情報を別途設計します。

## 参考資料

- [ACA のリビジョン](https://learn.microsoft.com/azure/container-apps/revisions)
- [ACA のカスタム VNet](https://learn.microsoft.com/azure/container-apps/custom-virtual-networks)
- [Voice Live](https://learn.microsoft.com/azure/ai-services/speech-service/voice-live)
