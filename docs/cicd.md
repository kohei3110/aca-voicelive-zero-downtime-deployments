# バックエンドの CI/CD

GitHub Actions の hosted runner でテストとイメージ作成を実行し、既存 VNet の ACA Job から private Blob に接続して relay を更新します。Storage のパブリックアクセスは有効化しません。front、機能フラグ、ラベル、未対応のレガシーリビジョンは更新対象にしません。

## 実行順

1. PR と `main` 更新で Python テストを実行する。
2. `main` の対象コード更新、または `Deploy backend` の手動実行で、テスト成功後にバックエンドと制御用イメージを ACR に作成する。
3. Job を実行単位のテンプレートで起動し、イメージはタグではなく digest で固定する。
4. Job が Blob のアプリ単位ロックを取得し、現在 100% 配信中のリビジョンと更新先を journal に保存する。
5. 旧版のテンプレートからイメージと revision suffix だけ変更する。秘密値は取得せず、secretRef、環境変数、プローブ、リソース設定は引き継ぐ。
6. 新版が Healthy、1 レプリカ以上、drain 未開始になってから `retire_revision.py` の処理を呼ぶ。新版へ 100% 切替し、旧版の新規受付を止め、全接続・処理が 0 になってから旧版だけ停止する。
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
  --image voice-deployer:bootstrap --file Dockerfile.deploy .

REGISTRY_SERVER=$(az acr show --subscription "$SUBSCRIPTION" \
  --resource-group "$GROUP" --name "$REGISTRY" --query loginServer -o tsv)
CONTROLLER_DIGEST=$(az acr repository show --subscription "$SUBSCRIPTION" \
  --resource-group "$GROUP" --name "$REGISTRY" --image voice-deployer:bootstrap --query digest -o tsv)

az deployment group what-if --subscription "$SUBSCRIPTION" \
  --resource-group "$GROUP" --template-file infra/deployment-job.bicep \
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
python3 run_deployment_job.py \
  --subscription '<subscription-id>' --group '<resource-group>' \
  --job 'voice-feature-deploy' \
  --image '<recorded-backend-image@sha256:...>' \
  --controller-image '<recorded-controller-image@sha256:...>' \
  --release '<recorded-cd-run-id>'
```

孤立した lease は、**当該 Job の全実行と旧 controller プロセスが終了済みで、他のデプロイが一切動いていないことを確認してから**管理者が解除します。Storage に到達できる VNet 内の端末から `az storage blob lease break --auth-mode login --account-name '<storage>' --container-name revision-drains --blob-name 'deployments/<app>/lock'` を実行し、解除完了を確認して元の release を再開します。controller が生存中の lease 解除は禁止です。revision ごとの接続 ID や drain 状態を削除して回避してはいけません。

drain 済みの旧版へ単純に配信を戻す rollback はできません。戻したいイメージの digest を新しい release 名で配備し、同じ安全な切替手順を使います。この自動化は計画的な退役の制御であり、プラットフォーム障害・スケールイン・他の管理者による停止は防ぎません。
