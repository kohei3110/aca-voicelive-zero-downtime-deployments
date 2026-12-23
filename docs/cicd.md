# Stg → Prod のリリース運用

`Release Voice Live` は、1 回ビルドした `voice-app@sha256:…` を Stg の front・relay に配備し、検証・承認後に **同じ digest** を Prod の front・relay に昇格します。タグはコミット・run・attempt ごとに付け、ACR で書き換えと削除をロックします。実行記録には digest、旧・新のリビジョン名、切替結果が残ります。

## 初回セットアップ

1. Stg / Prod に別リソースグループ、会話と drain 用の別 Storage アカウント、別の Voice Live リソースを用意します。既存の ACA Environment を共用するか分離するかは、ネットワーク・障害境界・コストに基づき決めます。Storage がプライベートの場合は両 Environment の DNS と経路を確認します。ACR は共用し、データ・シークレットは共用しません。
2. 初回のベースラインイメージを digest で指定し、`python/infra/release-subscription.bicep` を **Bootstrap として**環境ごとに実行します。最初は `deployApps=false` で各環境の Storage・Voice Live・App Configuration・ID・権限を準備し、権限伝播を確認してから `deployApps=true` でアプリを作成します。事前に各段階の ARM validation と what-if を実施します。`releaseEnvironment` はそれぞれ `stg` / `prod`、`environmentDomain` は対象 ACA Environment の既定ドメインです。各環境で `voice-<env>-front`、内部専用の `voice-<env>-relay` が作られます。`auditWorkspaceId` に指定した Log Analytics に Flag の監査ログを出力します。**このテンプレートを日常リリースには使いません。再適用すると Bootstrap 用の配信先設定も適用されます。**
3. 環境ごとに独立した 32 文字以上のランダムな `relayToken` と、後述の `releaseUsers` を安全なパラメータファイルまたはシークレット管理基盤から渡します。front は `/login` で個別デモトークンを受け付け、アプリ・API・WebSocket はサーバー側で認証します。Stg は社外ユーザーを拒否します。ログイン画面とプラットフォーム用の `/health`、`/ready` だけが未認証で応答します。直接のリビジョン URL にも同じ認可が適用されます。
4. GitHub Environments `voice-publish`、`stg`、`prod` を作り、**すべて `main` からのみ配備可能**にします。このデモでは依頼により Prod の required reviewers は設定しません。人手による承認待ちや自己承認の防止はありません。Prod の準備が完了するまではリポジトリ変数 `VOICE_PROD_PROMOTION_ENABLED` を設定しないでください。

| GitHub Environment | Variables | Secrets / Azure 権限 |
| --- | --- | --- |
| `voice-publish` | `AZURE_CLIENT_ID`, `AZURE_TENANT_ID`, `AZURE_SUBSCRIPTION_ID`, `AZURE_REGISTRY_NAME`, `AZURE_REGISTRY_SERVER` | 専用 OIDC ID に ACR の参照・認証・push・タグメタデータ更新権限。アプリ更新権限なし |
| `stg` / `prod` | `AZURE_CLIENT_ID`, `AZURE_TENANT_ID`, `AZURE_SUBSCRIPTION_ID`, `AZURE_RESOURCE_GROUP`, `AZURE_FRONT_APP`, `AZURE_RELAY_APP` | `SMOKE_INTERNAL_TOKEN`, `SMOKE_EXTERNAL_TOKEN`。環境別の OIDC ID に、その環境の 2 アプリへの `Microsoft.App/containerApps/read`, `Microsoft.App/containerApps/write`, `Microsoft.App/containerApps/revisions/read`, `Microsoft.App/containerApps/revisions/replicas/read` を付与 |

OIDC の federated credential は対応する GitHub Environment の実際の `sub` に一致させます。タグをロックできること、runner から front の revision URL に到達できること、front から同じ Environment 内の内部 relay revision URL に到達できることを確認します。ネットワークで Stg front を非公開にする場合は、到達可能な承認済み runner を別途用意します。自動配備する場合のみ、準備完了後にリポジトリ変数 `VOICE_AUTO_RELEASE=true` を設定します。設定しなければ `main` からの手動実行だけです。Prod の準備後に `VOICE_PROD_PROMOTION_ENABLED=true` を設定し、Stg で機能・回帰・運用を検証した後、`Promote verified Voice Live release` を `main` から手動実行して成功した Stg の run ID を指定します。成功記録と digest を照合して Prod へ昇格しますが、GitHub は追加の人手承認を求めません。

### デモ認証と Feature Flag

`releaseUsers` は `[{"id":"stable-user-id","internal":true,"token_sha256":"<64 桁の SHA-256>"}]` 形式です。ユーザーごと・環境ごとに異なるランダムな URL-safe トークン（32〜128 文字）を発行し、サーバーにはハッシュだけを登録します。`internal` は運用者が管理し、リクエストヘッダー・合成テナント選択では変更できません。Stg の社外拒否を確認するため、各環境に社内・社外の両スモーク ID を登録します。会話キーは安定 ID で分離します。これは合成データ用の簡易認証であり、実ユーザー向け公開前には検証済み Entra External ID トークンと管理下の属性に置き換えてください。

各 App Configuration ストアにキー `VoiceDemo:SummaryRollout`（ラベルなし、JSON 文字列）を設定します。例：

| 環境 | 初期設定 |
| --- | --- |
| Stg | `{"internal":true,"external_percent":0}` |
| Prod | `{"internal":false,"external_percent":0}` |

会話の振り返りは別のキー `VoiceDemo:ReviewRollout`（ラベルなし、JSON 文字列）で制御します。Stg の社内限定検証では `{"internal":true,"external_percent":0}`、機能を停止するときは `{"internal":false,"external_percent":0}` にします。会話を終了すると、認証済みユーザー自身の保存済み履歴から発言回数と最後の発言を表示します。Flag を取得できない場合はこの機能だけを OFF にします。Stg の社外拒否と会話所有者の認可は Flag と別に実施します。

デモでは、旧 front を 100% にして会話を開始し、準備済みの新版 front を 100% に切り替えます。開いていた WebSocket は旧版に接続されたままですが、接続維持は保証されません。画面を再読み込みし、新版の「会話の振り返り」を試します。Portal の App Configuration で上記キーを ON / OFF にし、再配備せず表示が変わることを確認します。旧 front へ戻す前に、その版のログイン・会話動作と接続先 relay を確認してください。

デプロイは Flag を変更しません。Prod 昇格後、承認された担当者が `internal` を変更して社内確認し、承認された段階で `external_percent` を増やします。同じユーザー ID は固定のバケットに割り当てられ、割合を上げても既存対象が除外されません。Flag が ON でも要約の契約認可は別に必要です。取得失敗、設定不正、キャッシュ期限切れ時は要約だけを OFF にします。反映は通常、設定ポーリング間隔（既定 5 秒）と画面の再取得間隔に依存します。

Flag 変更は App Configuration Data Owner を与えた担当者に限定し、リリース記録と `AACAudit` を関連付けます。トラフィック変更は Azure Activity Log と Actions の実行記録を確認します。承認者、緊急権限、監査保存期間、公開割合・観測時間・判定閾値は運用前に定めてください。エラー率、遅延、WebSocket の切断・再接続、会話・要約の成功率をそれぞれ確認してから拡大します。

### 切り替えと復旧

- 通常トラフィックは旧版に 100% 固定し、候補の Startup / Readiness、起動レプリカ数、未認証・社内・社外のアクセス制御、WebSocket が候補 front → 候補 relay → Voice Live に到達することを確認します。候補が現行レプリカ数を満たせなければ切り替えません。負荷に合わせて min / max と同時稼働分の容量を事前に確保してください。
- スモーク成功後に relay、次に front を 100% 切り替えます。どちらの front も同じリリースの relay revision URL を参照するため、間の状態でも新旧を混ぜません。レプリカを drain・停止する操作は行いません。コードのカナリアが必要な場合のみ、承認の上で front の revision weight を変更します。これはリクエストの割合で、要約 Flag の**ユーザー**割合とは別です。カナリア中は自動昇格を開始しません。
- **要約の問題:** 対象環境の JSON を `{"internal":false,"external_percent":0}` に戻します。**コードの問題:** 旧 front / relay が Healthy・Active であることと、旧 front の接続先を確認し、記録された旧 front を通常 URL の 100% に戻します。必要に応じて relay の通常配信先も旧版に戻します。**データ・設定の問題:** リリースを止め、環境別のデータ・設定復旧手順を使います。
- 片方の切替だけが完了した場合、まず実際の配信先を確認します。旧 front は旧 relay に固定されているので、relay の通常配信先だけが候補へ移っても、旧 front の処理は旧 relay に残ります。他の手動変更を止め、調査後に **Re-run failed jobs** で同じ digest と release を再利用するか、記録した旧版に戻します。Actions は workflow 内で直列化しますが、同時の IaC・ポータル・別パイプライン操作は運用で禁止します。
- 旧版は切り戻し期間中、**drain せず**維持します。期間後の退役は、旧 front と旧 relay の両方がロールバック対象外であること、旧 front からその relay への通信が完了したことを確認してから行います。新旧の Blob 形式・セッション・API は互換性を保ちます。ACA の切替だけでは WebSocket の維持を保証できないため、実クライアントで負荷・接続・ドレイン・再接続を検証してください。

## 参考: 旧 relay 専用の CI/CD

以下は旧デモの実績・復旧手順です。旧 `Deploy backend` workflow は `Release Voice Live` に置き換わりました。従来の ACA Job は新しい Stg / Prod の配備には使用しません。

GitHub Actions の hosted runner でテストとイメージ作成を実行し、既存 VNet の ACA Job から private Blob に接続して relay を更新します。Storage のパブリックアクセスは有効化しません。front、機能フラグ、ラベル、未対応のレガシーリビジョンは更新対象にしません。

## 実行順

1. PR と `main` 更新で Python テストを実行する。
2. `main` の対象コード更新、または `Deploy backend` の手動実行で、テスト成功後にバックエンドと制御用イメージを ACR に作成する。
3. Job を実行単位のテンプレートで起動し、イメージはタグではなく digest で固定する。
4. Job が Blob のアプリ単位ロックを取得し、現在 100% 配信中のリビジョンと更新先を journal に保存する。
5. 旧版のテンプレートからイメージと revision suffix だけ変更する。秘密値は取得せず、secretRef、環境変数、プローブ、リソース設定は引き継ぐ。
6. 新版が Healthy、1 レプリカ以上、drain 未開始になってから `python/retire_revision.py` の処理を呼ぶ。新版へ 100% 切替し、旧版の新規受付を止め、全接続・処理が 0 になってから旧版だけ停止する。
7. Actions は起動した execution ID の完了を待ち、digest・release・execution ID を artifact に残す。

Readiness はアプリ起動と drain 状態の確認で、Voice Live の応答品質や新旧 API の互換性を保証しません。互換性のない更新や DB スキーマの破壊的変更は対象外です。

## 有効化済み環境の確認結果

2026 年 12 月 10 日、既存 Japan East 環境で有効化し、[実際の GitHub Actions 実行](https://github.com/kohei3110/aca-voicelive-zero-downtime-deployments/actions/runs/48434993508)が成功しました。OIDC ログイン、ACR への両イメージの build/push、private-network Job の実行、旧版の終了待ちと停止まで、手元の退役コマンドに置き換えずに実行しています。

| 項目 | 実測結果 |
| --- | --- |
| 専用 Job | `voice-feature-deploy`、実行 `voice-feature-deploy-qwvtqoi` が成功 |
| 更新先 | `voice-feature-relay--cd-48434993508` が通常トラフィック 100% |
| 既存会話 | 更新前から開いた同じ WebSocket が drain 開始後も合言葉を記憶し、Voice Live の音声応答を 5 チャンク返した |
| 新規会話 | 新版に到達し、音声応答を 16 チャンク返した |
| 停止タイミング | 旧版は `draining=true, active=1` で稼働を継続。クライアントを閉じ、`active=0` になってから停止 |
| 対象外の設定 | front のイメージ・配信先、配信中の HTML、テナント A/B/C の機能フラグ判定は変更なし |

初回は OIDC subject の不一致で失敗し、実際の subject に修正して **Re-run failed jobs** で成功しました。合成テキスト入力と実際の Voice Live 音声チャンクによる短時間の確認であり、連続マイク入力・端末再生・本番負荷の無中断を保証するものではありません。

## 初回セットアップ

**以下は管理者が別途承認して実施する手順です。コードの追加だけでは Azure や GitHub の設定は変わりません。** 権限付与と Job 作成には対応する管理権限が必要です。既存アプリの両版に drain 対応コード、同じ `DRAIN_STORAGE_URL`、`/ready`、`minReplicas >= 1` が必要です。通常トラフィックは `latestRevision` ではなく、対応済みのリビジョン名へ明示的に 100% 固定してください。

既存環境の値を確認し、制御用イメージを先にビルドします。Bootstrap は GitHub の ID ではなく承認済み管理者で実施します。

```bash
SUBSCRIPTION='<subscription-id>'
GROUP='<resource-group>'
REGISTRY='<acr-name>'
ENVIRONMENT_ID='<existing-vnet-connected-aca-environment-resource-id>'
STORAGE='<existing-private-storage-name>'
GITHUB_SUBJECT='<exact OIDC sub for this repository and Environment>'

az acr build --subscription "$SUBSCRIPTION" --resource-group "$GROUP" --registry "$REGISTRY" \
  --image voice-deployer:bootstrap --file Dockerfile.deploy python

REGISTRY_SERVER=$(az acr show --subscription "$SUBSCRIPTION" \
  --resource-group "$GROUP" --name "$REGISTRY" --query loginServer -o tsv)
CONTROLLER_DIGEST=$(az acr repository show --subscription "$SUBSCRIPTION" \
  --resource-group "$GROUP" --name "$REGISTRY" --image voice-deployer:bootstrap --query digest -o tsv)

az deployment group what-if --subscription "$SUBSCRIPTION" \
  --resource-group "$GROUP" --template-file python/infra/deployment-job.bicep \
  --parameters environmentId="$ENVIRONMENT_ID" registryName="$REGISTRY" \
  registryServer="$REGISTRY_SERVER" storageName="$STORAGE" \
  githubSubject="$GITHUB_SUBJECT" \
  controllerImage="$REGISTRY_SERVER/voice-deployer@$CONTROLLER_DIGEST"
```

プレビューと権限を確認・承認してから、同じパラメータで `az deployment group create` を実行します。既定の対象は `voice-feature-relay`、Job 名は `voice-feature-deploy` です。`githubSubject` は実際の GitHub OIDC token の `sub` に厳密に一致させます。所有者・リポジトリ ID や subject のカスタマイズが含まれる場合があるため、名前だけから推測しません。このリポジトリの実測値は `repo:kohei3110@38392404/aca-voicelive-zero-downtime-deployments@1484516074:environment:azure-feature-demo` でした。別 Environment を使う場合は workflow の Environment 名も一致させます。既存ネットワーク、Storage、アプリ自体はこの Bicep では作成しません。

追加リソースは専用 Job、2 個の user-assigned managed identity、GitHub OIDC の federated credential、2 個のカスタムロール定義と 5 個のロール割当です。

| ID | 権限とスコープ |
| --- | --- |
| GitHub ID | ACR の AcrPush、対象 Job の参照・起動・execution 参照 |
| Job ID | ACR の AcrPull、対象 relay の参照・更新・revision 参照/停止、`revision-drains` コンテナだけの Storage Blob Data Contributor |

アプリの既存 managed identity を制御用に流用しません。サブスクリプション全体の Contributor や client secret は不要です。**Job 起動者はイメージ・コマンドを上書きできるため、Job の ID 権限を利用できるデプロイ管理者と同等に扱ってください。** ACR の publish 権限も信頼できる管理者に限ります。Job は実行時間に応じた費用が発生します。

GitHub に `azure-feature-demo` Environment を作り、**deployment branch を `main` のみに制限**してください。必要なら required reviewers を設定します。OIDC subject は Environment に固定しているため、この制限は必須です。自動配備が必要な場合は、承認待ちの設定が意図と合うか確認します。

次の Environment variables を設定します。値は秘密鍵ではありません。

| Variable | 値 |
| --- | --- |
| `AZURE_CLIENT_ID` | Bicep 出力 `githubClientId` |
| `AZURE_TENANT_ID` | Bicep 出力 `tenantId` |
| `AZURE_SUBSCRIPTION_ID` | 対象 subscription ID |
| `AZURE_RESOURCE_GROUP` | 対象 resource group |
| `AZURE_REGISTRY_NAME` | 既存 ACR 名 |
| `AZURE_REGISTRY_SERVER` | ACR の login server（scheme なし） |
| `AZURE_DEPLOYMENT_JOB` | Bicep 出力 `deploymentJobName` |

権限伝播、イメージの pull、Job からの private DNS/Blob 接続を実環境で確認してから有効化します。初回 workflow の main 反映で自動実行されるため、**先に Environment の branch 制限・variables・必要な承認ルールを設定**します。初回は合成会話を開いて main 更新を行い、新規会話が新版、既存会話が旧版に残り、終了後だけ旧版が停止することを確認します。本実装のローカルテストはこのクラウド実機検証の代わりにはなりません。

## 失敗・待機期限・再開

- 正常性確認は既定 10 分、会話終了待ちは 30 分です。Job の上限は 50 分、Actions の Job 待機は 50 分です。待機期限で旧版を強制停止したり、drain を解除したりしません。
- Actions は `cancel-in-progress: false` で直列化します。Job は無期限 Blob lease でも排他します。Actions をキャンセルしても **Azure Job は止まりません**。まず execution の状態とログを確認します。
- 通常エラー・drain 待機期限では lease を解放しますが、ロック Blob の未完了 release は保持し、別 release の更新を拒否します。元の release と同じ digest で再開します。Job のクラッシュ・強制停止・実行上限では lease も残ることがあります。
- Actions の **Re-run failed jobs** は成功済み publish の digest と元の run ID を再利用するため、同じ journal から継続できます。実行中の Azure Job がないことを先に確認します。**Re-run all jobs** は再ビルドにより digest が変わる場合があり、同じ release と違う digest の組合せは安全のため拒否します。
- `deployment-execution-<run-id>-<attempt>` artifact の JSON に release、両イメージ digest、execution ID が入ります。起動結果が不明な場合は ID が null の記録が残るため、Job の execution 一覧で確認し、起動をむやみに再試行しません。
- `revision-drains/deployments/<app>/<release>.json` が再開用 journal、`deployments/<app>/lock` が排他 Blob です。未完了 release がある間に別のデプロイツールで配信先を変更しないでください。別の release が配信中なら上書きを拒否します。

新版が起動できないなど、同じ digest では修復できない **配信切替前の失敗**は管理者による中止が必要です。GitHub と手動の起動を止め、全 Job の終了、通常トラフィックが元の旧版 100%、旧版の `draining=false` を確認してから、ロック Blob の `release` だけを ETag 条件付きで null に戻します。その後、修正済みイメージを別 release として配備します。journal と各 revision の drain 状態は変更せず、失敗した候補も自動停止しません。すでに配信切替・drain を開始していたら、この中止手順は使わず元の release を再開します。

手動再開時は、artifact の値をそのまま指定します。`az containerapp job start --yaml` をサポートする Azure CLI が必要です（制御用イメージは 2.84.0）。ローカル端末から private Blob への接続は不要です。

```bash
python3 python/run_deployment_job.py \
  --subscription '<subscription-id>' --group '<resource-group>' \
  --job 'voice-feature-deploy' \
  --image '<recorded-backend-image@sha256:...>' \
  --controller-image '<recorded-controller-image@sha256:...>' \
  --release '<recorded-cd-run-id>'
```

孤立した lease は、**当該 Job の全実行と旧 controller プロセスが終了済みで、他のデプロイが一切動いていないことを確認してから**管理者が解除します。Storage に到達できる VNet 内の端末から `az storage blob lease break --auth-mode login --account-name '<storage>' --container-name revision-drains --blob-name 'deployments/<app>/lock'` を実行し、解除完了を確認して元の release を再開します。controller が生存中の lease 解除は禁止です。revision ごとの接続 ID や drain 状態を削除して回避してはいけません。

drain 済みの旧版へ単純に配信を戻す rollback はできません。戻したいイメージの digest を新しい release 名で配備し、同じ安全な切替手順を使います。この自動化は計画的な退役の制御であり、プラットフォーム障害・スケールイン・他の管理者による停止は防ぎません。
