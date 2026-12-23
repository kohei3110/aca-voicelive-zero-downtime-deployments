# Python デモ

ACA 上の BFF と relay を更新する方法を示すサンプルです。新しい WebSocket 接続は新版へ送りますが、接続中の会話は旧リビジョンに残します。旧版は新規受付を止め、接続・処理が終了してから計画的に退役させます。切断後は Blob Storage の会話履歴を使って再接続できますが、ソケットや未保存の音声は復元しません。

この仕組みは計画的なリリースを扱います。ACA のスケールイン、プロセス停止、ネットワーク障害など、任意の障害に対する継続や音声無欠落を保証するものではありません。

## 構成

| パス | 役割 |
| --- | --- |
| `app.py`, `demo.html` | BFF / relay API とブラウザー画面 |
| `feature_demo.py`, `demo_control.py` | 合成テナント向けの段階的な機能公開デモ |
| `revision_drain.py`, `retire_revision.py` | 受付停止、接続終了待ち、旧リビジョンの退役 |
| `promote_release.py`, `release_access.py` | Stg / Prod の候補検証、認証、リリース制御 |
| `deploy_backend.py`, `run_deployment_job.py` | ACA Job 経由の旧 relay 更新 |
| `infra/` | Python デモ用の Azure Bicep 定義 |
| `tests/unit/` | Azure に接続しない Python 単体テスト |
| `tests/azure/` | Azure 上で実行する音声、負荷、revision/drain プローブ |
| `tests/browser/` | ブラウザー画面の JavaScript テスト |

## テスト

リポジトリのルートで実行します。

```bash
python3 -m pip install -r python/requirements.txt
python3 -m unittest discover -s python/tests/unit -t python -v
node --test python/tests/browser/test_demo_audio.js
```

Azure で実行するプローブは、Azure CLI で対象サブスクリプションにログインしたうえで、保護されたトークンファイルと検証用アプリを指定してください。revision 操作テストは配信先を変更し、旧リビジョンを停止する場合があります。本番・共有環境では実行しないでください。

```bash
python3 python/tests/azure/live_probe.py --help
python3 python/tests/azure/live_audio_probe.py --help
python3 python/tests/azure/load_probe.py --help
python3 python/tests/azure/revision_probe.py --help
python3 python/tests/azure/front_drain_probe.py --help
python3 python/tests/azure/auto_reconnect_probe.py --help
```

## 既存会話を待ってから旧リビジョンを停止する

`retire_revision.py` は通常 URL のトラフィックを新版へ移し、旧版の新規受付を止めてから、旧版の全レプリカで接続・処理数がゼロになるまで待ちます。接続中の WebSocket は閉じません。**クライアントが接続を閉じるまで待つため、無音や応答完了だけでは会話終了と判定しません。**

実行前に、旧版と新版の両方が drain 対応イメージであること、`DRAIN_STORAGE_URL` と drain 用 Blob コンテナが共有されていること、Storage Blob Data Contributor と Container Apps のトラフィック・revision 操作権限があることを確認してください。新旧の front と relay はそれぞれ別に切り替えます。front の退役が完了するまで旧 relay を停止しないでください。drain 未対応の旧版には適用できません。

```bash
python3 python/retire_revision.py \
  --subscription '<subscription-id>' \
  --group '<resource-group>' --app '<front-app>' \
  --old-revision '<front-app>--v1' --new-revision '<front-app>--v2' \
  --storage-url 'https://<storage-account>.blob.core.windows.net' \
  --timeout 1800

python3 python/retire_revision.py \
  --subscription '<subscription-id>' \
  --group '<resource-group>' --app '<relay-app>' \
  --old-revision '<relay-app>--v1' --new-revision '<relay-app>--v2' \
  --storage-url 'https://<storage-account>.blob.core.windows.net' \
  --timeout 1800
```

待機期限を超えた場合や drain 状態を読めない場合、スクリプトは旧版を強制停止しません。状態とトラフィックを確認してから同じ操作を再開してください。この手順は計画的な切り替え用で、ACA のスケールインや予期しない障害は制御しません。詳細は[実装上の注意点](../application-zero-downtime.md)を参照してください。

## Azure の手順

- [段階的な機能公開デモ](../feature-demo.md): 専用の BFF / relay、機能フラグ、障害注入と復元。
- [Stg → Prod のリリース運用](../docs/cicd.md): 同一イメージ digest の昇格、候補検証、切り戻し。
- [アプリケーション実装の注意点](../application-zero-downtime.md): WebSocket、履歴、drain の制約。

Azure デプロイや revision 切り替えはリソースを変更します。対象環境、パラメーター、権限を確認し、ドキュメントの validate / what-if と安全上の注意に従ってください。
