# Voice Live 無停止リリースの C# サンプル

FE（ASP.NET Core 静的ホスト）→ BFF（.NET）→ BE（.NET）を Azure Container Apps に配置し、5 パターンの Voice Live 接続を比較します。FE は単一リビジョン、BFF と BE は複数リビジョンで動かします。ブラウザーの音声処理と画面は JavaScript で実装しています。Blazor WebAssembly の実装ではありません。

| パターン | 音声経路 | リリース時の動作 |
| --- | --- | --- |
| P1 | Browser → BFF → BE → Voice Live WebSocket | BE セッションと BFF トンネルを make-before-break で切り替える |
| P2 | Browser → BFF → Voice Live WebSocket。BE は HTTP ツール API | BFF セッションを make-before-break で切り替える |
| P3a | Browser ⇄ Voice Live WebRTC。HTTP SDP シグナリング | ACA に通話を保持しない。BE リリースでは通話を移行せず、期限前のみ新しい通話に切り替える |
| P3b | Browser ⇄ Voice Live WebRTC + BE sideband WebSocket | BE が drain を通知し、クライアントが新しい通話を作って会話履歴を復元する |
| P4 | P3b + sideband の付け替え | Voice Live の attach を試す。現行 API は再接続をサポートしないため、P3b と同じ通話移行へフォールバックする |

## ローカルで試す

必要なもの: .NET 10 SDK、Azure CLI で Voice Live にアクセスできる認証、Chrome。ローカルは `az login` の資格情報を使います。

```bash
cd dotnet
mkdir -p /tmp/zdd-logs
cp scripts/local-env.example.sh /tmp/zdd-logs/env.sh
# /tmp/zdd-logs/env.sh の VOICELIVE_ENDPOINT を編集し、ローカル専用の TOKEN_SIGNING_KEY / INTERNAL_KEY / ADMIN_KEY に変更する。
chmod 600 /tmp/zdd-logs/env.sh
az login
./scripts/run-local.sh
```

`run-local.sh` を起動したまま別ターミナルで E2E を実行します。

画面の「保存済みの会話」で一覧を更新し、会話を選ぶと保存された発話を表示できます。「前の発話を表示」で過去に遡れます。「この会話を再開」は停止中に選択でき、既存の会話 ID で接続します。保存するのは確定したテキストで、音声そのものは保存しません。WebRTC の発話は heartbeat で送るため、送信前の切断などで保存されない場合があります。

これは共有デモ用の機能です。同じデモトークンを持つ人は共有ユーザーの履歴を表示できます。`X-Demo-User` は利用者が指定できるため、個人認証やアクセス分離として使えません。実運用では認証と認可、保存期間、削除方法を別途実装してください。Azure Table の一覧は既存データを含めてテーブル全体を走査するため、大量データには別途インデックスが必要です。

```bash
cd dotnet
dotnet test tests/Zdd.Tests
dotnet test tests/Zdd.E2E
```

E2E は実際の Voice Live API を使います。ローカル環境変数は `scripts/run-local.sh` が `/tmp/zdd-logs/env.sh` から読み込みます。秘密値は Git へ追加せず、ローカルの環境変数や保護されたファイルで管理してください。E2E は固定の日本語 WAV を偽マイクとして Chrome に渡します。

## Azure に初回デプロイする

現在のサンプルは Japan East の検証環境で、BE と BFF の 2 レプリカ、FE の 1 レプリカで動作します。初回デプロイには、指定した Azure サブスクリプションへのログイン、GHCR の `write:packages` CLI 認証、`read:packages` のみを持つ classic PAT、.NET 10 SDK が必要です。PAT は **GitHub Settings → Developer settings → Personal access tokens → Tokens (classic) → Generate new token (classic)** で作成し、`read:packages` だけを選びます。PAT はContainer Appsのpull専用です。デモ用秘密値とARM用パラメーターファイルは `.azure/alternate-environment.*` に権限 `600` で保存します。これらのファイルは `.gitignore` 対象です。通常デプロイが終了するとスクリプトがPATを含むARMパラメーターファイルを削除します。PAT をチャットへ貼らず、Gitにも追加しないでください。

```bash
export GHCR_USERNAME=<github-username>
export GH_CONFIG_DIR=<isolated-gh-config>
umask 077
mkdir -p .azure
read -s -p "GHCR read-only PAT: " GHCR_PULL_TOKEN; printf '\n'
printf '%s\n' "$GHCR_PULL_TOKEN" > .azure/ghcr-pull-token
unset GHCR_PULL_TOKEN
chmod 600 .azure/ghcr-pull-token
export AZURE_CONFIG_DIR=<isolated-azure-config>
export RG=rg-voicelive-zdd-japaneast-20261222
export SUBSCRIPTION_ID=1b8e30ae-83d6-48ec-8d25-d083eec0e754
PREPARE_ONLY=1 ./scripts/deploy.sh v1
az deployment sub validate --subscription "$SUBSCRIPTION_ID" --location japaneast \
  --template-file infra/deployment.bicep \
  --parameters @.azure/alternate-environment.parameters.json
az deployment sub what-if --subscription "$SUBSCRIPTION_ID" --location japaneast \
  --template-file infra/deployment.bicep \
  --parameters @.azure/alternate-environment.parameters.json
./scripts/deploy.sh v1
```

このスクリプトは Docker daemon を使わず、.NET SDK のコンテナー発行機能から `ghcr.io/<username>/zdd-{fe,bff,be}` へ push します。pushには分離されたGH CLIの `write:packages` 認証を使い、Container Appsのpullには `read:packages` 専用PATをsecretとして設定します。スクリプトは Azure の選択中サブスクリプションが `SUBSCRIPTION_ID` と一致しない場合に停止します。これは初回デプロイ用です。以降のリリースでは `push-images.sh` と `zdd-ctl release` を使い、`apps.bicep` を再適用しないでください。FE は Single revision、BFF / BE は Multiple revisions で作成します。BE は内部 ingress、BFF と FE は外部 ingress です。Storage Table は Private Endpoint 経由で ACA からだけ接続します。

## 無停止リリース

新しいイメージを push してから `Zdd.Ctl` を実行します。pushには分離されたGH CLIの `write:packages` 認証を使います。コントローラーは新リビジョンを 0% で起動して readiness を確認し、新規トラフィックを移してから旧リビジョンを drain します。`wait` は既存セッションの終了を待ち、`migrate` はクライアントへ make-before-break 移行を促します。台帳上で旧リビジョンに依存する生きたセッションが 0 になる前に、旧リビジョンを停止しません。

```bash
export GHCR_USERNAME=<github-username>
export GH_CONFIG_DIR=<isolated-gh-config>
./scripts/push-images.sh v2
source .azure/alternate-environment.secrets.env
export ZDD_RG=<resource-group>
export ZDD_BFF_URL=https://<bff-fqdn>
export ZDD_ADMIN_KEY=$ADMIN_KEY

dotnet run --project tools/Zdd.Ctl -- status
dotnet run --project tools/Zdd.Ctl -- release be \
  --image ghcr.io/<username>/zdd-be:v2 --suffix v2 --mode migrate
dotnet run --project tools/Zdd.Ctl -- release bff \
  --image ghcr.io/<username>/zdd-bff:v2 --suffix v2 --mode wait
```

`--mode wait` は `--wait-timeout`（既定 300 秒）を過ぎると、台帳にセッションが残っている限り旧版を停止せず終了します。`--force` は旧リビジョンを強制停止するため、セッション切断を許可する検証以外では指定しないでください。`rollback <app> <revision>` は指定リビジョンに 100% を戻します。

`release` が wait timeout で終了した後にセッションが自然終了したら、`retire <app> <old-revision>` を実行して台帳が空であることを再確認し、旧リビジョンを停止します。

## テスト

- `tests/Zdd.Tests`: トークン、ファイル／インメモリストア、履歴、移行条件、drain とセッション待機を検証します。
- `tests/Zdd.E2E`: 実 Voice Live API と Chrome を使って、P1 / P2 / P3a / P3b / P4 の会話継続、移行、履歴復元を検証します。
- Azure リリース E2E は環境変数 `ZDD_RG`, `ZDD_IMAGE_NAMESPACE`, `ZDD_RELEASE_TAGS`（未使用のイメージタグをカンマ区切り）を設定して実行します。テストは実際に ACA のリビジョンとトラフィックを変更し、旧版を停止します。専用の検証環境でのみ実行してください。

```bash
ZDD_FE_URL=https://<fe-fqdn> \
ZDD_BFF_URL=https://<bff-fqdn> \
ZDD_DEMO_TOKEN=<demo-token> \
ZDD_ADMIN_KEY=<admin-key> \
ZDD_RG=<resource-group> \
ZDD_IMAGE_NAMESPACE=<github-username> \
ZDD_RELEASE_TAGS=v2,v3,v4 \
dotnet test tests/Zdd.E2E --filter FullyQualifiedName~ReleaseTests
```

### Cosmos DB を使った障害復旧

`infra/recovery.bicep` は既存環境に Cosmos DB for NoSQL、SQL Private Endpoint、Private DNS、既存マネージドIDのデータ権限を追加します。キー認証とパブリックアクセスは無効です。コンテナーのパーティションキーは `/conversationId`、オートスケールの最大値は1,000 RU/sです。既定ではゾーン冗長を有効にします。東日本の検証環境では容量不足のため、利用者の承認を得て `zoneRedundant=false` を指定します。ゾーン障害への耐性は同等ではありません。

BFFとBEに `COSMOS_ENDPOINT`、`COSMOS_DATABASE=zdd`、`COSMOS_CONTAINER=recovery` を設定します。`STORAGE_TABLE_ENDPOINT` はセッション台帳、リビジョン状態、sidebandの所有者リースに引き続き必要です。`cx-` で始まる会話はCosmos DB、その他の既存会話はTable Storageへ保存します。BE、BFFの順に対応版を0%で起動し、正常起動を確認してからトラフィックを移します。最後にFEへ `CONVERSATION_ID_PREFIX=cx-` を設定します。FEの既定値はローカル利用向けの `c-` です。

**`cx-` 会話を作成した後は、Cosmos非対応の旧イメージへ戻さないでください。** 同じ会話がTable側に作られ、履歴が分断されます。ロールバック先も同じCosmos設定とルーティングに対応したイメージに限定します。初期構築用 `apps.bicep` の再適用はトラフィック設定も変更するため、更新に使いません。

WebSocketのテキスト入力は安定したイベントIDを持ち、サーバーは保存完了後に `input.saved` を返します。クライアントは未確認の入力を再接続後に再送し、ストアは同じIDの重複保存を防ぎます。ツールは実行前と実行完了後に状態を保存し、保存済みの結果を再利用します。結果と履歴は別の書き込みですが、再開時に履歴への記録漏れを補います。実行中にプロセスが消えた場合は結果を不明として扱い、外部への副作用を自動で再実行しません。上流の `conversation.item.created` を確認するまで、ツール出力を配信済みとは扱いません。

Cosmos DBはソケットや未保存の音声を復元しません。WebRTCの確定文字起こしもheartbeatで保存する前にブラウザーが停止すると失われる可能性があります。任意の障害での音声無欠落、任意に長い障害での有限時間内復旧、一般的な外部処理のexactly-onceは保証しません。

`RecoveryTests` は `ZDD_RECOVERY_FAULTS=1` を指定した専用環境だけで実行します。実ツール結果の保存・再開、BFFプロセスの強制終了、ブラウザー内のWebRTCパケット損失を区別して測定します。パケット損失試験はCDPで100%損失を設定し、RTP受信バイトが停止したことと解除後の増加を確認します。ノード障害やAzure側ネットワーク障害の試験ではありません。

強制終了APIは既定で無効です。検証専用のBFFリビジョンだけに `ENABLE_FAULT_INJECTION=1` を設定し、通常トラフィックを0%に保ち、リビジョンラベルURLを `ZDD_BFF_URL` に指定して強制終了テストだけを実行します。テスト側はそのブラウザーのBFF接続先だけを差し替えます。APIには管理キー、正確なレプリカ名、合成会話IDが必要で、別の会話が同居するレプリカは拒否します。終了後は台帳が空になったことを確認し、ラベルと検証リビジョンを撤去します。通常リビジョンでは有効にしません。

LinuxでアプリがPID 1の場合、自己SIGKILLの要求を受理しても終了しない構成があるため、APIは409で拒否します。検証専用リビジョンでは、コンテナーの `command` を `["/bin/sh"]`、`args` を `["-c", "dotnet /app/Zdd.Bff.dll & wait $!"]` にして、.NETプロセスを子として起動します。このラッパーは本番用のシグナル転送を実装していません。通常リビジョンには継承せず、元の起動設定と `ENABLE_FAULT_INJECTION=0` を復元してください。HTTP 202だけで注入成功と判断せず、終了コード137、再起動回数、実際の再接続を照合します。

2026-12-22の実環境では、P1／P2の実ツール結果をCosmos DBへ保存し、上流での出力受信と履歴の再開を確認しました。P3bも音声要求から実際の `get_server_info` 結果を保存し、出力の受信確認まで成功しました。専用BFFのSIGKILL後は、要求開始から9,628 msで別レプリカへ接続し、同じ会話ID、履歴2件、好きな色の文脈、新たな音声受信を確認しました。音声の無欠落を示す試験ではありません。CDPのパケット損失試験はRTPを停止できず未合格です。ノード障害、実際の音声ネットワーク遮断、実上流429は未検証です。詳細と失敗した試行は[実測結果](../docs/voicelive-scale-in-results.md#cosmos-dbとsigkillによる復旧検証---2026-12-22)に残しています。

### 実際のスケールインを検証する

お客様とのWeb会議には、[進行台本と実行手順](../docs/customer-scale-in-demo.md)を使ってください。`bash scripts/customer-demo.sh run` は、全5パターンの一覧画面を開き、P3bの1会話を実マイク、残りを合成音声で進めます。Azureを変更せず、事前に設定した同一リビジョンの2→1縮退と、縮退後の応答・新たな音声受信を確認します。`bash scripts/customer-demo.sh check` はAzureへ接続せず、画面と判定処理を確認します。

`ScaleInTests` は、会話を両レプリカへ分散させ、同じリビジョンのレプリカ数が 2→1 に減るまで会話を保持します。リビジョン名、停止対象のレプリカ、会話 ID、再接続、文字起こし、音声受信、ブラウザー出力の RMS を保存します。RMS の無音区間には通常の発話間の無音も含むため、これだけで「音声が1サンプルも途切れない」とは判定しません。

事前に専用の検証リビジョンを用意してください。`scripts/prepare-scale-in.py` は既存 BFF／BE の構成を読み、`min=1 / max=2` と KEDA cron の終了時刻を設定した ARM テンプレートを生成します。適用前の検証・プレビューが必要です。生成する保護されたパラメーターファイルには秘密値が入るため、Git に追加しないでください。`--fixed` は検証後に2レプリカ固定へ戻すための新リビジョンを生成します。検証中に min/max を変更した場合は新リビジョンの作成になるため、実スケールインの証跡として扱いません。

```bash
# dotnet/ で、専用リビジョンへトラフィックを移し、2レプリカの正常稼働を確認してから実行する。
source .azure/secrets.env
export ZDD_FE_URL=https://<fe-fqdn> ZDD_BFF_URL=https://<bff-fqdn>
export ZDD_DEMO_TOKEN="$DEMO_TOKEN" ZDD_ADMIN_KEY="$ADMIN_KEY" ZDD_RG=<resource-group>
export ZDD_SCALE_IN=1 ZDD_EVIDENCE_DIR="$PWD/.azure/scale-in-evidence"
dotnet test tests/Zdd.E2E --filter FullyQualifiedName~ScaleInTests
```

既定では全5パターンを調べ、P1／P2 は好きな色のテキスト入力と音声応答を繰り返します。`ZDD_SCALE_IN_MIC=1` では P1／P2 を偽マイクの音声入出力で検証します。`ZDD_E2E_WAV` に `assets/ask-color-ja.wav` の絶対パスを指定すると、ツールを使わない短文会話で検証できます。後者を併走させる場合は別の出力先と証跡ディレクトリを使ってください。スケールイン後には固定2レプリカ構成をデプロイし、旧リビジョンの依存会話がゼロになったことを確認してから停止します。生成スクリプトのセッション上限は既定で3600秒、期限前移行は300秒前です。復元時は `--session-max-seconds` と `--rollover-lead-seconds` で元の値を明示してください。

## 検証済み制約

- [実スケールインの実測結果](../docs/voicelive-scale-in-results.md)に、2026-12-21 の全5パターン18会話と P1／P2 の音声5会話、2026-12-22 の別環境での全5パターン15会話、失敗した試行と測定範囲を記載しています。音声欠落0 msを保証する結果ではありません。
- 初期のP3b試験は `get_server_info` の実結果を確認できず失敗しました。2026-12-22の修正後は、WebRTCデータチャネルの応答ライフサイクルを認証付きで制御接続へ中継し、実結果の保存と上流での出力受信を確認しました。反復ツール呼び出しや全障害タイミングでの正しさまで実証した結果ではありません。
- `ControlFaultTests` は、管理 API から1つの P3b 通話の制御用 WebSocket だけを閉じ、同じ会話の移行と音声継続を検証します。これは BE プロセスの SIGKILL や音声ネットワーク全体の断ではありません。

```bash
# dotnet/ で、専用の検証環境・合成音声を使って実行する。
source .azure/alternate-environment.secrets.env
export ZDD_FE_URL=https://<fe-fqdn> ZDD_BFF_URL=https://<bff-fqdn>
export ZDD_DEMO_TOKEN="$DEMO_TOKEN" ZDD_ADMIN_KEY="$ADMIN_KEY"
export ZDD_CONTROL_SIDEBAND_FAULT=1
export ZDD_E2E_WAV="$PWD/tests/Zdd.E2E/assets/ask-color-ja.wav"
dotnet test tests/Zdd.E2E --filter FullyQualifiedName~ControlFaultTests
```
- Voice Live の WebRTC データチャネルは、クライアントが送る `conversation.item.create` / `response.create` を受け付けません。WebRTC パターンのテキスト入力を無効にし、P3a は SDP の session instructions に履歴を書き込み、P3b / P4 は sideband WebSocket から履歴を送ります。
- HTTP WebRTC offer の上流 429 は最大3回・30秒の予算で再試行し、`Retry-After` を優先します。予算超過時は BFF が `Retry-After` を FE まで返します。`ClientWebSocket` の handshake では、このターゲットフレームワークから応答ヘッダーを取得できないため、WebSocket 429 の自動再試行と `Retry-After` の尊重は未対応です。
- Voice Live の attach API は現行の対象リソースでは使えません。P4 はその場で probe した後、通話を新規作成する P3b の移行へ切り替えます。既存の WebRTC 通話そのものを別レプリカへ引き継ぐ機能ではありません。
- テナント設定により Storage Account の Public Network Access が無効のままになったため、VNet 統合 ACA Environment、Table Private Endpoint、Private DNS を作成しました。
- Voice Live WebRTC はプレビューです。P3a / P3b / P4 の採用可否は、利用者のネットワーク、データ所在地、プレビュー利用条件を確認して判断してください。

詳細は [設計と実機検証結果](../docs/voicelive-zero-downtime-design.md) を参照してください。
