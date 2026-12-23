# 会話要約を段階的に公開する

このデモでは、コードの更新と機能の公開を別々に切り替えます。まず Azure Container Apps（ACA）で v2 を配信し、A 社に会話要約を先行公開。その後、ほかの契約顧客にも広げます。要約に問題があれば要約だけを止め、v2 全体に問題があれば v1 に戻します。

[デモ動画（ローカル再現）](docs/demo/feature-rollout.mp4) · [字幕ファイル](docs/demo/feature-rollout.ja.srt) · [誰が要約を使えるか](#誰が要約を使えるか) · [問題が起きたとき](#問題が起きたとき) · [構成](#構成) · [準備とデモの進め方](#azure-での準備とデモの進め方) · [確認したこと・していないこと](#確認したことしていないこと) · [費用とリソース](#費用とリソース)

## 誰が要約を使えるか

要約を使えるのは、**会話を v2 が処理し、顧客に契約があり、その顧客への公開フラグが ON** の場合です。

| 公開設定 | A 社（契約あり） | B 社（契約あり） | C 社（契約なし） |
| --- | --- | --- | --- |
| `off`：未公開 | 不可 | 不可 | 不可 |
| `pilot`：A 社先行 | 利用可 | 不可 | 不可 |
| `all`：すべての顧客に公開 | 利用可 | 利用可 | 不可（フラグは ON） |

v1 には要約機能がないため、公開フラグを ON にしても要約は使えません。C 社はフラグが ON でも契約がないので、要約 API を直接呼び出した場合も拒否されます。

## 問題が起きたとき

| 症状 | 操作 | 復旧の確認 |
| --- | --- | --- |
| 要約だけが HTTP 503 になり、会話と疎通確認は成功する | 公開フラグを `off` にする | 変更が反映されると要約 API は HTTP 409 を返す。v2 の新しい会話と疎通確認はそのまま使える |
| v2 の新しい会話と疎通確認が HTTP 503 になる | `traffic 0` で v1 に戻す | 通常 URL の新しい要求が v1 に届き、会話と疎通確認が復旧する。v1 では要約できない |

公開フラグを OFF にしても、すでに始まった処理は止まりません。変更が反映された後の要約 API 呼び出しが拒否されます。トラフィックを切り替えても、接続中の WebSocket は別のリビジョンには移りません。

## 構成

既存の音声 PoC には手を加えず、専用の BFF と relay を同じ ACA 環境に追加します。BFF が契約と公開フラグを確認し、relay が Azure Voice Live との会話と履歴の保存を担当します。会話履歴は専用の `feature-demo-conversations` Blob コンテナに保存します。要約は保存した履歴を使って別の Voice Live セッションで作成するため、元の会話に書き足されることはありません。

会話には架空の相談だけを使います。実際の予約管理システムには接続せず、デモ用の合成データ以外は使用しません。

| 制御 | 役割 |
| --- | --- |
| ACA の Multiple リビジョン | 新しい HTTP 要求と WebSocket 接続を v1 / v2 に振り分ける |
| App Configuration | 顧客への公開フラグと、デモ用の障害注入を管理する |
| 契約管理を模した固定データ | 契約のある A / B 社、契約のない C 社を設定する |
| 環境変数 | 接続先や設定の更新間隔を指定する |
| Managed Identity | App Configuration、Blob、Voice Live、ACR への接続に使う |
| ACA secret | デモへのアクセスに使うトークンを保存する |

画面上の顧客選択は、ひとつの共通トークンを使うデモ担当者向けのものです。実際のユーザーやテナントを認証・認可する仕組みではありません。本番では Entra ID などを使ってください。Key Vault はこのデモでは作成しません。本番で秘密情報が必要な場合の保存先で、公開フラグの保存には使いません。

画面では「いま開いている会話」の接続先と「直近の状態取得を処理したリビジョン」を並べて表示します。会話を開いたまま管理者が配信を切り替え、再度話して応答を確認してください。状態取得は1要求の観測であり、配信割合や全リビジョンの健全性、会話の無停止を保証する表示ではありません。App Configuration の欄は、選択した顧客について、コードの実装・契約・公開フラグの3条件を示します。どちらの判定も直近の状態取得を処理したリビジョンに基づくため、次の要求の配信先によって結果が変わる場合があります。

### 実装ファイル

- `python/feature_demo.py` — 認証、契約と公開フラグの判定、設定更新、要約 API
- `python/demo.html` — 会話、要約、設定の反映状況を確認する画面（外部 CDN は不使用）
- `python/demo_control.py` — Azure CLI と SDK を使う管理コマンド。画面から Azure の設定は変更できません
- `python/infra/feature-demo.bicep` — App Configuration、専用 ID、Blob コンテナ、RBAC
- `python/infra/feature-demo-apps.bicep` — デモ用 BFF と relay
- `python/tests/unit/test_feature_demo.py` — 公開条件、契約判定、設定更新、障害時の挙動、認証のテスト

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

Voice Live との WebSocket 接続は専用タスクで受信を続け、有界キューでメッセージを渡します。発話がない間も heartbeat の Pong を処理するため、デプロイ操作を待つ間のアイドル切断を防げます。接続を閉じると受信タスクも終了します。

### マイクでの会話

「会話を開始」で接続が完了するとマイクの使用許可を求めます。許可後はブラウザー内の音量ベースの VAD が発話を検出し、約 600 ms の無音で自動送信します。発話ごとの録音・送信ボタン操作は不要です。先頭の約 300 ms を保持して語頭の欠落を抑え、無音だけでは送信しません。1 回の送信は最大 10 秒で、長い発話は途中でも送信します。

応答待ち・音声再生中は入力を取り込まず、再生完了後に自動で待機へ戻ります。これはスピーカー音の再送を抑える交互通話で、応答への割り込みには対応しません。「マイクをミュート」は送信せずに未確定の音声を破棄します。会話終了・ログアウト・切断でもマイクと再生を停止します。マイクを許可しない場合もテキスト入力は利用できます。

音声は発話単位で既存の `audio` イベント（モノラル・24 kHz・PCM16）として送信し、応答全体を受信してから再生します。常時ストリーミング方式への変更ではありません。VAD の閾値は `python/demo.html` の `vad` に定義しています。音量ベースのため、雑音や小さな声での精度は実機での調整・確認が必要です。マイクの利用には HTTPS（ローカルは localhost）と対応ブラウザーが必要です。

## Azure での準備とデモの進め方

以下は Azure 環境に配置して試す場合の手順です。動画は同じ画面を使ったローカル再現で、Azure の動作や音声品質を測定したものではありません。

### 配置の準備

配置には Azure CLI と Bicep を使います。対象サブスクリプションを確認し、専用のリソースグループを用意してください。適用前に `validate` と `what-if` を実行します。既存アプリにこのテンプレートを適用しないでください。

1. `Microsoft.AppConfiguration` の登録状態、Japan East の利用可否、既存 ACA 環境の空き容量を確認します。
2. `python/infra/feature-demo.bicep` に既存の `registryName`、`storageName`、`voiceName`、
   操作担当者の `operatorPrincipalId` を渡して配置します。既存リソースは参照のみです。
   Object ID は対象サブスクリプションのディレクトリのものを使います。
   複数テナントにログインしている場合、CLI の既定ディレクトリのユーザー ID を流用しないでください。
3. アクセストークンをランダムに生成し、ソース管理外の `chmod 600` のファイルに保存します。
   下記の管理設定を作り、`python/demo_control.py init` で 3 フラグを作成します。
   `init` はストアの専用タグを確認しますが、BFF が存在することは要求しません。
4. 2 イメージを ACR でビルドします。共通のベースレイヤーをキャッシュできる順番で実行します。

```bash
az acr build --subscription "$SUBSCRIPTION" --resource-group "$RESOURCE_GROUP" --registry "$REGISTRY" \
  --image voice-feature-demo:v1 --build-arg DEMO_RELEASE=v1 \
  --build-arg RELEASE_VERSION=feature-demo-v1 --file Dockerfile python

az acr build --subscription "$SUBSCRIPTION" --resource-group "$RESOURCE_GROUP" --registry "$REGISTRY" \
  --image voice-feature-demo:v2 --build-arg DEMO_RELEASE=v2 \
  --build-arg RELEASE_VERSION=feature-demo-v2 --file Dockerfile python
```

5. `python/infra/feature-demo-apps.bicep` に基盤の出力、既存 ACA 環境の ID / ドメイン、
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

#### 管理設定ファイルの用意

次の形式の JSON を、ソース管理の対象外に保存します。トークンなどの秘密情報を README やコマンド引数に書かないでください。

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

ファイルのアクセス権を `chmod 600 <settings-file>` に制限してください。管理 CLI は変更の前に `demo_kind` とリビジョンの所属、Azure リソースの `purpose=appconfig-feature-demo` タグを確認します。`verify` 以外のコマンドでは Azure の設定が変わるので、実行前に対象を確認してください。

```bash
python3 python/demo_control.py --settings "$SETTINGS" init
python3 python/demo_control.py --settings "$SETTINGS" verify
```

ストアのローカルキー認証は無効です。担当者に付与する App Configuration Data Owner と、BFF に付与する App Configuration Data Reader の権限が使えるようになるまで、時間がかかる場合があります。
管理 CLI は対象サブスクリプションを指定した `AzureCliCredential` で、そのテナントのトークンを取得します。別テナントの既定ログインには依存しません。relay に付与するのは専用コンテナの Blob Data Contributor と Voice Live の推論権限です。両アプリには ACR の AcrPull 権限だけを付与します。

### デモの進め方（10〜15 分）

画面に、保護された設定ファイルに保存したトークンを入力してログインします。トークンは HttpOnly / SameSite=Strict の Cookie で扱います。Azure の HTTPS 環境では Secure 属性も付き、URL や localStorage には保存されません。

#### 1. v2 にトラフィックを移す

```bash
python3 python/demo_control.py --settings "$SETTINGS" audience off
python3 python/demo_control.py --settings "$SETTINGS" traffic 0
```

A 社で会話を開始します。架空の予約について相談し、会話接続を保持したまま配信割合を変えます。

```bash
python3 python/demo_control.py --settings "$SETTINGS" traffic 10
python3 python/demo_control.py --settings "$SETTINGS" traffic 50
python3 python/demo_control.py --settings "$SETTINGS" traffic 100
```

画面で HTTP 要求の処理先と会話の接続先を見比べてください。トラフィックを v2 に切り替えても、接続中の WebSocket は v1 に残ります。要約はまだ公開しません。配信割合は確率で決まるため、少ない要求では設定した割合と実際の件数が一致しないことがあります。

#### 2. A 社から要約を公開する

```bash
python3 python/demo_control.py --settings "$SETTINGS" audience pilot
python3 python/demo_control.py --settings "$SETTINGS" audience all
```

`pilot` にすると A 社だけが、`all` にすると A 社と B 社が要約を使えます。C 社は公開フラグが ON でも契約がないため使えません。A 社に戻り、会話を終了してから要約を生成します。

#### 3. 要約だけを止める

```bash
python3 python/demo_control.py --settings "$SETTINGS" fault summary on
```

「要約の障害注入」が ON になったら、要約が失敗し、疎通確認は成功することを確かめます。次に公開フラグを OFF にします。

```bash
python3 python/demo_control.py --settings "$SETTINGS" audience off
```

障害注入時の要約は HTTP 503、機能 OFF 反映後は HTTP 409 です。
通常の会話と疎通確認は成功し、v2 自体は稼働し続けます。

#### 4. v1 に戻す

```bash
python3 python/demo_control.py --settings "$SETTINGS" fault summary off
python3 python/demo_control.py --settings "$SETTINGS" fault app on
```

「v2全体の障害注入」が ON になったら、疎通確認が HTTP 503 になることを確かめ、v1 に戻します。

```bash
python3 python/demo_control.py --settings "$SETTINGS" traffic 0
```

v2 への新しい会話と疎通確認は HTTP 503 になります。v1 に戻したら、新しい会話と疎通確認が成功することを確かめてください。状態表示用の API と readiness には障害を注入しません。この操作で実際にプロセスが停止するわけではありません。

#### デモ環境を元に戻す

```bash
python3 python/demo_control.py --settings "$SETTINGS" fault app off
python3 python/demo_control.py --settings "$SETTINGS" fault summary off
python3 python/demo_control.py --settings "$SETTINGS" audience pilot
python3 python/demo_control.py --settings "$SETTINGS" traffic 100
```

### 自動シナリオ

専用デモに対してのみ実行します。フラグとトラフィックを変更し、実際の Voice Live を呼び出します。
失敗した場合も最後に v2 100%、A 社先行公開、障害注入 OFF への復元を試みます。
終了コードと結果を確認してください。復元自体の失敗を無視しないでください。

```bash
python3 -m unittest discover -s python/tests/unit -t python -v
node --test python/tests/browser/test_demo_audio.js

python3 python/demo_control.py --settings "$SETTINGS" scenario \
  --confirm-demo-mutations --output /path/outside/repository/scenario-result.json
```

24 要求ずつの観測分布は参考値です。設定した 10 / 50 / 100% の値は Azure 管理 API でも照合します。
配信切替後も v1 の既存接続で実際の Voice Live 応答を取得し、v1 への切り戻し後にも新規接続で会話します。
既存接続の確認では、クライアントの生存確認を続けながら発話を最低 45 秒間空けます。
機能反映時間は変更コマンド完了後から対象状態を API が観測するまでの値です。
画面の「観測を開始」は、ボタンを押してからの管理者操作時間も含む別の値です。

## 確認したこと・していないこと

2026-12-07 に専用の Azure 環境で、トラフィックを 10 / 50 / 100% に切り替え、A 社への先行公開から対象拡大、C 社の拒否、要約だけの停止、v1 への切り戻しまで確認しました。
既存の v1 接続では、発話のない状態を約 63 秒保ったあとも Voice Live の応答を受け取れました。機能を OFF にしてから対象 API で確認できるまで、約 5.2 秒かかりました。いずれも少数の要求で試した結果で、本番環境で同じ時間や可用性を保証するものではありません。

次の項目は検証していません：データベースの破壊的変更、実トラフィック相当の負荷、顧客別の厳密なルーティング、全レプリカへの同時反映、処理中の要求の中断、長時間の通話を切らさずに移動すること、障害時の自動再接続。
Multiple モードで、ACA 標準の sticky session が使えるとは限りません。ブラウザーのテストではテキストを入力しており、実機のマイク・スピーカーの品質は確認していません。

### 費用とリソースの片付け

## 費用とリソース

基本構成では Standard ストアを 1 個使い、front の v1 / v2 と relay に小規模なレプリカを 1 個ずつ追加します。Standard ストアの参考価格は 1 日 1.20 米ドルです。ACA、ログ、ストレージ、イメージのビルド、Voice Live の料金は別にかかります。実際の金額はリージョンや契約によって異なります。
検証用リソースは残してあり、引き続き料金がかかる場合があります。既存 PoC とリソースグループを共有しているため、このデモだけを片付ける目的でリソースグループ全体を削除しないでください。
