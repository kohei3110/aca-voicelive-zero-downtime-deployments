# App Configuration による会話要約の段階公開

既存の音声 PoC を変更せず、専用の BFF / relay を同じ ACA 環境に追加するサンプルです。
通常の会話と要約は実際の Azure Voice Live を呼び出し、会話履歴は専用の
`feature-demo-conversations` Blob コンテナへ保存します。合成データ以外は使用しないでください。
予約相談は架空の題材であり、実際の予約管理システムへの変更操作は実行しません。

## 何を比較するか

| 制御 | このサンプルでの役割 |
| --- | --- |
| ACA Multiple リビジョン | baseline v1 と candidate v2 のコード配信先 |
| App Configuration | 要約の公開対象とデモ用の障害注入 |
| 既存の契約管理を想定した固定データ | A / B 社は契約あり、C 社は契約なし |
| 環境変数 | 接続先、更新間隔などの起動設定 |
| Managed Identity | App Configuration、Blob、Voice Live、ACR への認証 |
| ACA secret | 検証専用アクセストークン |

利用可否は **v2 の実装あり AND 契約あり AND 公開対象** です。契約判定はサーバーでも行い、
ブラウザーの表示を変更しても C 社は要約 API を利用できません。顧客選択自体は共通の検証トークンを
持つ操作担当者向けのデモであり、本番のテナント認証・認可を実装したものではありません。

Key Vault は新規作成しません。本番で秘密情報が必要な場合の保存先であり、公開フラグの保存先ではありません。
このサンプルの共通トークンは ACA secret に保存します。本番では Entra ID などによる認証へ置き換えてください。

## 実装

- `feature_demo.py`: 認証、顧客別利用可否、SDK のキャッシュ更新、要約 API。
- `demo.html`: 日本語の会話・要約・反映観測画面。外部 CDN は使用しません。
- `demo_control.py`: Azure CLI と SDK を使う管理用コマンド。Azure の変更操作は画面には公開しません。
- `infra/feature-demo.bicep`: Standard ストア、専用 ID、Blob コンテナ、RBAC。
- `infra/feature-demo-apps.bicep`: 専用の BFF / relay。
- `tests/test_feature_demo.py`: 公開条件、契約の強制、更新、障害分離、認証のテスト。

`FEATURE_DEMO_ENABLED=true` のアプリだけがデモのルートを登録します。既存の `/ws/{session_id}`、
既存の Blob コンテナ、既存アプリのトラフィック設定はそのままです。

### イメージとリビジョン

同じソースから `DEMO_RELEASE=v1` / `v2` のビルド引数で能力の異なるデモ用イメージを作ります。
v1 は公開フラグが ON でも要約を提供せず、v2 は契約とフラグを確認して提供します。
単にリビジョン名を変えただけのデモではありませんが、独立した過去のソースコミットを再現するものでもありません。
本番のリリースでは、各バージョンのソースから作った不変のイメージを使用してください。

### フラグと更新

ラベルはすべて `demo` です。Portal の Feature manager でも編集できます。

| フラグ | 内容 |
| --- | --- |
| `VoiceDemo.Summary` | 要約の公開。`Microsoft.Targeting` で `tenant-a` のみ、または全体へ公開 |
| `VoiceDemo.SummaryFailure` | v2 の要約 API だけを HTTP 503 にする |
| `VoiceDemo.AppFailure` | v2 の新規会話と疎通 API を HTTP 503 にする |

`azure-appconfiguration-provider` と `featuremanagement` を利用します。
バックグラウンドで SDK の `refresh()` を呼び、SDK が最短 5 秒間隔で変更を確認します。
変更適用時には feature manager の評価キャッシュも更新します。通常要求のたびにストアを読みません。
これはデモ向けの短い更新間隔です。スケールアウト時はレプリカ数に応じて読み取り回数が増えます。

更新に失敗した場合は最後のキャッシュを使い、エラーをサーバーログと画面に明示します。
したがって、障害中に ON のキャッシュが残る可能性があり、フラグは強制的・即時の全体停止を保証しません。
必要なフラグが未作成の場合は起動せず、実行中に欠けた場合は明示的な構成エラーを返します。

フラグを OFF にしても開始済みの要約処理や会話を取り消すわけではありません。
その後の要約 API 呼び出しを拒否します。

Voice Live の上流 WebSocket は専用の受信タスクと有界キューで読み続けます。
ユーザーが発話していない間も heartbeat の Pong を処理し、配信操作を待つ間の
アイドル切断を防ぎます。コンテキスト終了時には受信タスクも終了します。

## Azure への配置

既存 PoC と同じ Azure CLI + Bicep の方式です。対象サブスクリプションと専用リソースグループを
明示し、適用前に `validate` / `what-if` を実行してください。既存アプリにこのテンプレートを適用しないでください。

1. `Microsoft.AppConfiguration` の登録状態、Japan East の利用可否、既存 ACA 環境の空き容量を確認します。
2. `infra/feature-demo.bicep` に既存の `registryName`、`storageName`、`voiceName`、
   操作担当者の `operatorPrincipalId` を渡して配置します。既存リソースは参照のみです。
   Object ID は対象サブスクリプションのディレクトリのものを使います。
   複数テナントにログインしている場合、CLI の既定ディレクトリのユーザー ID を流用しないでください。
3. アクセストークンをランダムに生成し、ソース管理外の `chmod 600` のファイルに保存します。
   下記の管理設定を作り、`demo_control.py init` で 3 フラグを作成します。
   `init` はストアの専用タグを確認しますが、BFF が存在することは要求しません。
4. 2 イメージを ACR でビルドします。共通のベースレイヤーをキャッシュできる順番で実行します。

```bash
az acr build --subscription "$SUBSCRIPTION" --resource-group "$RESOURCE_GROUP" --registry "$REGISTRY" \
  --image voice-feature-demo:v1 --build-arg DEMO_RELEASE=v1 \
  --build-arg RELEASE_VERSION=feature-demo-v1 .

az acr build --subscription "$SUBSCRIPTION" --resource-group "$RESOURCE_GROUP" --registry "$REGISTRY" \
  --image voice-feature-demo:v2 --build-arg DEMO_RELEASE=v2 \
  --build-arg RELEASE_VERSION=feature-demo-v2 .
```

5. `infra/feature-demo-apps.bicep` に基盤の出力、既存 ACA 環境の ID / ドメイン、
   `frontImage=<registry>/voice-feature-demo:v1` と `relayImage=<registry>/voice-feature-demo:v2`、
   `testToken` を保護されたパラメータファイルで渡します。初期状態は front の v1 が 100% です。
6. 同じ front に v2 を作成し、candidate ラベルを付けます。通常トラフィックは v1 に固定したままにします。

```bash
az containerapp update --subscription "$SUBSCRIPTION" --resource-group "$RESOURCE_GROUP" \
  --name voice-feature-front --image "$REGISTRY_SERVER/voice-feature-demo:v2" \
  --revision-suffix v2

az containerapp revision label add --subscription "$SUBSCRIPTION" \
  --resource-group "$RESOURCE_GROUP" --name voice-feature-front \
  --revision voice-feature-front--v2 --label candidate
```

7. 通常 URL、candidate ラベル URL、実際のリビジョン名を管理設定に記録します。
   ラベル URL は `https://<app-name>---candidate.<environment-domain>` の形式です。
   ラベル URL は認証を省略する仕組みではありません。

### 管理設定ファイル

次の形式の JSON をソース管理外に保存します。実際の秘密情報を README やコマンド引数へ貼り付けないでください。

```json
{
  "demo_kind": "appconfig-feature-demo",
  "subscription": "<approved-subscription-id>",
  "resource_group": "<dedicated-resource-group>",
  "front_name": "voice-feature-front",
  "app_config_name": "<store-name>",
  "app_config_endpoint": "https://<store-name>.azconfig.io",
  "front_url": "https://<front-fqdn>",
  "candidate_url": "https://<candidate-label-fqdn>",
  "baseline_revision": "voice-feature-front--v1",
  "candidate_revision": "voice-feature-front--v2",
  "test_token": "<random-token>"
}
```

`chmod 600 <settings-file>` が必要です。管理 CLI は `demo_kind`、リビジョンの所属、
Azure 上の `purpose=appconfig-feature-demo` タグを確認してから変更します。
変更しない `verify` コマンド以外は対象を確認してください。

```bash
python3 demo_control.py --settings "$SETTINGS" init
python3 demo_control.py --settings "$SETTINGS" verify
```

ストアのローカルキー認証は無効です。操作担当者の App Configuration Data Owner、
BFF の App Configuration Data Reader の反映には時間がかかる場合があります。
管理 CLI のデータ書き込みは、対象サブスクリプションを明示した
`AzureCliCredential` でそのテナントのトークンを取得し、別テナントの既定ログインへ依存しません。
relay は専用コンテナに対する Blob Data Contributor と Voice Live の推論権限、
両アプリは ACR に対する AcrPull だけを使用します。

## 10〜15 分のデモ手順

画面に保護された設定ファイルのトークンを入力してログインします。トークンは
HttpOnly / SameSite=Strict cookie で使用し、HTTPS の Azure 上では Secure 属性も付けます。
URL や localStorage には保存しません。

### 1. コードの段階的な配信

```bash
python3 demo_control.py --settings "$SETTINGS" audience off
python3 demo_control.py --settings "$SETTINGS" traffic 0
```

A 社で会話を開始します。架空の予約について相談し、会話接続を保持したまま配信割合を変えます。

```bash
python3 demo_control.py --settings "$SETTINGS" traffic 10
python3 demo_control.py --settings "$SETTINGS" traffic 50
python3 demo_control.py --settings "$SETTINGS" traffic 100
```

画面の HTTP 処理先と会話の接続先を見比べます。既存 WebSocket は v1 のままです。
この時点では要約は未公開です。配信割合は確率的なもので、少数の要求で割合どおりの件数にはなりません。

### 2. A 社へ先行公開、次に契約顧客へ公開

```bash
python3 demo_control.py --settings "$SETTINGS" audience pilot
python3 demo_control.py --settings "$SETTINGS" audience all
```

`pilot` では A 社だけ、`all` では A / B 社が利用できます。
C 社はフラグ判定が ON でも契約判定で拒否されます。会話を終了して要約を生成します。
要約は保存済みの会話を別の Voice Live セッションで処理し、元の会話履歴へは追加しません。

### 3. 要約だけに障害を起こし、機能を停止

```bash
python3 demo_control.py --settings "$SETTINGS" fault summary on
python3 demo_control.py --settings "$SETTINGS" audience off
```

障害注入時の要約は HTTP 503、機能 OFF 反映後は HTTP 409 です。
通常の会話と疎通確認は成功し、v2 自体は稼働し続けます。

### 4. v2 全体に障害を起こし、v1 へ切り戻し

```bash
python3 demo_control.py --settings "$SETTINGS" fault summary off
python3 demo_control.py --settings "$SETTINGS" fault app on
python3 demo_control.py --settings "$SETTINGS" traffic 0
```

v2 の新規会話と疎通確認は HTTP 503 になります。v1 に配信を戻すと新規要求が復旧します。
可観測性のために状態 API と readiness は障害注入の対象外です。実際のプロセス異常を再現するテストではありません。

### 最後に正常状態へ戻す

```bash
python3 demo_control.py --settings "$SETTINGS" fault app off
python3 demo_control.py --settings "$SETTINGS" fault summary off
python3 demo_control.py --settings "$SETTINGS" audience pilot
python3 demo_control.py --settings "$SETTINGS" traffic 100
```

## 自動シナリオ

専用デモに対してのみ実行します。フラグとトラフィックを変更し、実際の Voice Live を呼び出します。
失敗した場合も最後に v2 100%、A 社先行公開、障害注入 OFF への復元を試みます。
終了コードと結果を確認してください。復元自体の失敗を無視しないでください。

```bash
python3 -m unittest discover -s tests -v

python3 demo_control.py --settings "$SETTINGS" scenario \
  --confirm-demo-mutations --output /path/outside/repository/scenario-result.json
```

24 要求ずつの観測分布は参考値です。設定した 10 / 50 / 100% の値は Azure 管理 API でも照合します。
配信切替後も v1 の既存接続で実際の Voice Live 応答を取得し、v1 への切り戻し後にも新規接続で会話します。
既存接続の確認では、クライアントの生存確認を続けながら発話を最低 45 秒間空けます。
機能反映時間は変更コマンド完了後から対象状態を API が観測するまでの値です。
画面の「観測を開始」は、ボタンを押してからの管理者操作時間も含む別の値です。

## 検証範囲と費用

DB の破壊的変更、実トラフィックでの負荷、厳密な顧客別ルーティング、全レプリカへの同時反映、
処理中要求の中断、長時間通話の無停止移動、障害時の自動再接続は検証しません。
Multiple モードで ACA 標準の sticky session を前提にしないでください。
ブラウザー操作の自動確認はテキスト入力で行い、物理マイク・スピーカーの実機品質は未検証です。

2026-12-07 の専用 Azure 環境では、10 / 50 / 100% の配信、A 社限定からの公開拡大、
契約のない C 社の拒否、要約だけの停止、v1 への切り戻しを確認しました。
発話を約 63 秒間空けた既存 v1 接続でも実際の Voice Live 応答を取得しています。
機能 OFF は操作完了後約 5.2 秒で対象 API に反映されました。いずれも少数要求の観測値であり、
本番の可用性、反映時間、すべてのレプリカへの同時反映を保証するものではありません。

ストアは Standard 1 個、追加の小規模 ACA レプリカは front v1 / v2 と relay 各 1 個が基本です。
Standard ストアの参考基本料は 1.20 米ドル/日で、ACA、ログ、ストレージ、ビルド、Voice Live の
利用料は別です。リージョン・契約等で価格は変わります。
確認用に残したリソースには継続課金が発生します。既存 PoC とリソースグループを共有するため、
このデモの片付け目的でリソースグループ全体を削除しないでください。
