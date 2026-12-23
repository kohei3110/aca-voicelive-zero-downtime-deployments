# Web会議用：複数のVoice Live会話をスケールイン中も継続する

## 見せる内容

発表者はP3bの1会話に実マイクで話します。スクリプトは残りの会話に日本語WAVを繰り返し入力し、全5パターンを並行して動かします。全会話のトークンを画面へ出さず、会話ID、初期配置、文字起こし、移行・再接続、新しい音声の受信量を一覧に表示します。

各パターンを最低2会話ずつ、合計10会話以上で開始します。P1はBFFとBEの両方、P2はBFF、P3bとP4はBEの両レプリカに会話が載るまで追加します。上限は各6会話、P3aは2会話なので、最大26会話です。上限までに分散できなければ中止します。「停止対象に会話がなかった」というデモを成功扱いしません。自動会話は合成音声の負荷です。実際の利用者との自然な対話を再現したものとして紹介しません。

| 方式 | 縮退中に説明する点 |
| --- | --- |
| P1 | 音声がBFFとBEを通る。BFFのトンネルとBEの通話を移行する |
| P2 | 音声接続をBFFが持ち、BEはHTTPツールを提供する |
| P3a | 音声はブラウザーとVoice Liveを直接結ぶ。ACAの縮退では通話移行を必要としない |
| P3b | 音声は直接接続し、BEがsidebandを持つ。停止前に新しい通話へ切り替える |
| P4 | 現在のサービスではsidebandの付け替えを使えず、新しい通話への移行にフォールバックする |

これは**計画的なスケールイン**のデモです。任意の障害やSIGKILL、ノード障害、音声ネットワーク遮断、実上流429への耐性を示す試験ではありません。音声の無欠落も保証しません。

## 会議前に準備する

専用のデモ環境を使い、他の利用者を接続させないでください。全会話は実際のVoice Live APIを呼び出すため課金と同時接続枠を消費します。現在の固定2レプリカ構成をそのまま使っても自動縮退しません。後述のスケジュール付き構成を、承認・検証後に別途配置する必要があります。FEの再デプロイは不要です。

必要なものは.NET 10、Azure CLI、インストール済みのChrome、ヘッドセットです。実マイク用Chromeと合成音声用Chromeは**別のブラウザープロセス**として起動します。マイクを許可し、macOSではChromeのマイク権限も確認してください。

会議アプリではブラウザーのウィンドウとコンピューター音声を共有します。タブだけの共有では、別Chromeプロセスの音声が会議へ届かない場合があります。会議参加者に聞こえることを事前に確認してください。ヘッドセットでAI音声の回り込みを防ぎ、会議アプリのノイズ抑制もリハーサルで確認します。トークン、ターミナル、Azureの秘密設定画面は共有しません。

以降はリポジトリルートで実行します。まず**ローカル確認だけ**を実行できます。

```bash
bash dotnet/scripts/customer-demo.sh check
```

このコマンドは合成データで画面、出力ミュート、判定処理を確認します。AzureやVoice Liveには接続しません。実環境の合格証跡には使いません。

次に、対象環境へログインした分離プロファイルを指定し、環境変数を設定します。Azure CLIの既定プロファイルへ切り替えないでください。秘密ファイルは既存の権限600のものを使い、`set -x` を有効にしません。

```bash
# 実際に対象環境へログインしたプロファイルのパスを指定する。
export AZURE_CONFIG_DIR=/path/to/isolated-azure-profile
export ZDD_SUBSCRIPTION_ID=1b8e30ae-83d6-48ec-8d25-d083eec0e754
export ZDD_RG=rg-voicelive-zdd-japaneast-20261222
export ZDD_FE_URL=https://fe.purplebay-8957716d.japaneast.azurecontainerapps.io
export ZDD_BFF_URL=https://bff.purplebay-8957716d.japaneast.azurecontainerapps.io
set -a
source dotnet/.azure/alternate-environment.secrets.env
set +a
export ZDD_DEMO_TOKEN="$DEMO_TOKEN" ZDD_ADMIN_KEY="$ADMIN_KEY"
bash dotnet/scripts/customer-demo.sh preflight
```

`preflight` はサブスクリプションIDの一致を確認し、BFF・BEのモードとトラフィックを読み取るだけです。`run` の開始時には、100%配信中のリビジョンがHealthyか、実レプリカが2台ずつか、台帳に他の生きた会話がないかも確認します。`cx-` 会話IDを使用するCosmos対応版のFE・BFF・BEを使います。

## 縮退を予約する：承認後に運用担当者が実行する

**この節はAzureの構成・トラフィックを変更します。`customer-demo.sh` はこの操作を実行しません。** 会議に先立ってリハーサルし、生成から配置・ウォームアップまでの実測時間で終了時刻を決めます。少なくとも30〜45分の枠を確保し、「ボタンを押すと即座に縮退する」と説明しないでください。

最初に元の配信リビジョンを保存します。元が固定2台、cronなし、通常のエントリーポイント、障害注入無効であることも確認してください。`status` が表示するlive-sessionsは全リビジョンで0にします。

```bash
umask 077
mkdir -p dotnet/.azure
dotnet run --project dotnet/tools/Zdd.Ctl -- status
export ORIGINAL_BFF_REVISION="$(az containerapp revision list -g "$ZDD_RG" -n bff \
  --subscription "$ZDD_SUBSCRIPTION_ID" \
  --query '[?properties.trafficWeight==`100`].name | [0]' -o tsv)"
export ORIGINAL_BE_REVISION="$(az containerapp revision list -g "$ZDD_RG" -n be \
  --subscription "$ZDD_SUBSCRIPTION_ID" \
  --query '[?properties.trafficWeight==`100`].name | [0]' -o tsv)"
az containerapp show -g "$ZDD_RG" -n bff --subscription "$ZDD_SUBSCRIPTION_ID" \
  > dotnet/.azure/customer-demo-before-bff.json
az containerapp show -g "$ZDD_RG" -n be --subscription "$ZDD_SUBSCRIPTION_ID" \
  > dotnet/.azure/customer-demo-before-be.json
```

次は生成例です。`cx1222d` は既存のCosmos対応イメージを使う例で、別の版を使う場合もCosmos対応を必須にします。未使用のsuffixを使います。BFFの終了時刻は生成時刻の30分後、BEは35分後です。KEDAのクールダウン、ポーリング、終了猶予により、**実際のレプリカ削除は終了時刻より後**になります。生成したUTC時刻を `summary.json` で確認してください。日付をまたぐ時間帯は避け、開始前に時刻が過ぎたら未適用のテンプレートを別suffixで生成し直します。テンプレートを作ったらすぐvalidate/what-ifし、そのまま続けて適用してからデモを開始してください。処理が予定時間を超えた場合は、新しいsuffixでテンプレートを作り直します。デモは既定45分で中止するため、縮退検知後に全会話の確認時間を確保できない場合も未合格です。

```bash
export DEMO_SUFFIX="meet$(date -u +%m%d%H%M)"
export DEMO_PREP="$PWD/dotnet/.azure/customer-$DEMO_SUFFIX"
python3 dotnet/scripts/prepare-scale-in.py \
  --resource-group "$ZDD_RG" --tag cx1222d --suffix "$DEMO_SUFFIX" \
  --output "$DEMO_PREP" --session-max-seconds 3600 --rollover-lead-seconds 420 \
  --bff-end-minutes 30 --be-end-minutes 35
```

生成処理はAzureを読み取りますが、変更しません。GHCR pullトークンと既存の秘密値から権限600のパラメーターファイルを作ります。共有・コミットしないでください。

適用前に、両アプリのtrafficが**元のリビジョン名への100%**を維持することを確認します。`latestRevision: true` があれば適用せず、明示的なリビジョン指定にする設計を先に確認してください。Cosmos、Private Endpoint、マネージドIDの設定を残し、障害注入やテスト用command/argsを引き継いでいないことも確認します。

```bash
az deployment group validate --subscription "$ZDD_SUBSCRIPTION_ID" -g "$ZDD_RG" \
  --template-file "$DEMO_PREP/template.json" --parameters @"$DEMO_PREP/parameters.json"
az deployment group what-if --subscription "$ZDD_SUBSCRIPTION_ID" -g "$ZDD_RG" \
  --template-file "$DEMO_PREP/template.json" --parameters @"$DEMO_PREP/parameters.json"
# 検証・差分確認・変更承認が済んだ場合だけ適用する。
az deployment group create --subscription "$ZDD_SUBSCRIPTION_ID" -g "$ZDD_RG" \
  --name "$DEMO_SUFFIX" --mode Incremental \
  --template-file "$DEMO_PREP/template.json" --parameters @"$DEMO_PREP/parameters.json"
```

新しい `be--$DEMO_SUFFIX` と `bff--$DEMO_SUFFIX` がHealthyかつ実レプリカ2台になったことを、revisionとreplicaの一覧で確認します。古いリビジョンの会話が0のままであることを再確認してから、新規接続を切り替えます。

```bash
az containerapp revision list -g "$ZDD_RG" -n be --subscription "$ZDD_SUBSCRIPTION_ID" -o table
az containerapp replica list -g "$ZDD_RG" -n be --revision "be--$DEMO_SUFFIX" \
  --subscription "$ZDD_SUBSCRIPTION_ID" -o table
az containerapp revision list -g "$ZDD_RG" -n bff --subscription "$ZDD_SUBSCRIPTION_ID" -o table
az containerapp replica list -g "$ZDD_RG" -n bff --revision "bff--$DEMO_SUFFIX" \
  --subscription "$ZDD_SUBSCRIPTION_ID" -o table
dotnet run --project dotnet/tools/Zdd.Ctl -- status

# Healthy・2台・他の会話なしを確認した後に実行する。
az containerapp ingress traffic set -g "$ZDD_RG" -n be --subscription "$ZDD_SUBSCRIPTION_ID" \
  --revision-weight "be--$DEMO_SUFFIX=100"
az containerapp ingress traffic set -g "$ZDD_RG" -n bff --subscription "$ZDD_SUBSCRIPTION_ID" \
  --revision-weight "bff--$DEMO_SUFFIX=100"
dotnet run --project dotnet/tools/Zdd.Ctl -- retire be "$ORIGINAL_BE_REVISION"
dotnet run --project dotnet/tools/Zdd.Ctl -- retire bff "$ORIGINAL_BFF_REVISION"
```

`retire` は台帳が空でなければ停止しません。旧版を残すと0%でも旧版のレプリカが稼働し得るので、現行の2→1とアプリ全体の台数を混同しないでください。**ここから測定完了までは、リビジョン、traffic、min/max、cron、drain状態を変更しません。** 特にmin/maxの手動更新は新しいリビジョンを作るため、同一リビジョンでの実スケールインを示す証拠になりません。

## 当日の進行台本

### 1. 開始して会話を紹介する

```bash
export ZDD_DEMO_MINUTES=45
bash dotnet/scripts/customer-demo.sh run
```

Chromeの一覧画面を共有し、ヘッドセットを装着して「会話を準備」を押します。画面がP3bの案内を表示したら、次のように話します。P3bのマイクはタブを切り替えても入力を続けます。

> 「今から複数の会話を並行して動かします。私が話す1会話以外は合成音声で進めます。P1からP4の一覧で、停止するレプリカに載っている会話も含めて確認します。」
>
> AIへ：「私の好きな色は青です。覚えてください。」

自動会話の配置が完了し、全会話で初回の発話・応答・音声を受け取るまで待ちます。実マイクが無音のままでは監視段階へ進みません。初回応答待ちは配置後2分で中止します。両レプリカへの配置前に縮退した場合も中止します。

### 2. スケールインを待ちながら対話する

> 「今はBFFとBEがそれぞれ2レプリカです。この会話IDを維持したまま、同じリビジョンのレプリカを1台に減らします。新しい版へのリリースではありません。音声がACAを通る方式と、Voice Liveへ直接届く方式を同時に見ています。」
>
> AIへ：「さっき伝えた好きな色を使って、短い挨拶を考えてください。」

待ち時間には各パターンの音声経路を説明します。必要なら「実マイクの画面」で通常FEへ切り替え、同じChromeウィンドウの一覧タブへ戻ります。「この会話を聴く」を押すと、ほかをミュートして1会話だけ再生します。実マイクの会話へ戻す操作も同じです。音声をミュートしても入力と音声計測は続きます。

### 3. BFFとBEの削除を順に示す

一覧はAzureのrevisionとreplicaを約15秒間隔で照会します。レプリカ削除を検出すると、該当レプリカ名に取り消し線が入り、`2 → 1` と表示します。接続・音声はブラウザー側でも約100ms間隔で観測しますが、すべての短い音切れを検出する測定ではありません。

> 「BFFが1台になりました。停止したレプリカに載っていた会話も、会話IDを変えずに応答しています。P3aの音声は最初からACAを経由していないため、この縮退では通話を移行していません。」
>
> 「次にBEも1台になりました。制御接続を持つ方式では、必要な会話を停止前に移行しています。」

移行数の増加と再接続数の増加を区別して示します。再接続、接続状態の異常、FEエラー、計測エラーは赤く表示し、その後回復しても失敗記録を消しません。エラーが出た場合に成功したと読み上げないでください。

### 4. 縮退後に、新しい発話と音声を確認する

**両アプリが1台になった後**に、色を言い直さず質問します。

> AIへ：「最初に伝えた、私の好きな色は何でしたか。」
>
> 「同じ会話で、前に伝えた内容を使って答えています。他の自動会話も、縮退後に新たな応答と音声を受信したことを確認しています。」

全行が「継続確認」になるまで待ちます。スクリプトは縮退前の音声バイト総数だけでは合格にしません。両アプリの実削除を確認した時点を基準に、各会話で新たな確定応答、バイト増分、非無音の音声を必要とします。停止した初期配置のレプリカに依存していた会話では、移行数の増加も必要です。色の意味的な一致や聞こえ方は発表者が確認します。自動会話の回答内容まで「記憶が正しい」と自動判定する機能はありません。

発表者が会話の文脈と聞こえ方を確認したら、「聞き取りを確認して終了」を押します。スクリプトは証跡を保存し、全会話とChromeを閉じます。終了画面の `screen.png` を振り返りに使えます。

> 「今回観測した範囲では、計画的な縮退の前後で会話を継続できました。これは任意の障害や、音声が1サンプルも欠けないことを保証する結果ではありません。」

## 中止する場合と証跡

「中止して会話を停止」を押します。画面を閉じた場合、配置不足、Azure照会失敗、リビジョン変更、未知のレプリカへの置換、全停止、制限時間超過も未合格です。開始・HTTP接続待ちの間は、中止の反映に時間がかかる場合があります。普段はターミナルの強制終了より画面の中止を使ってください。

更新が5秒以上止まると「更新停止 / 状態は未確認」と表示し、確認ボタンを無効にします。PCのスリープや会議アプリによるブラウザーの負荷にも注意してください。

スクリプトは毎回、新しい権限限定ディレクトリ `dotnet/.azure/customer-demo-<UTC時刻>-<乱数>/` を作ります。

| ファイル | 内容 |
| --- | --- |
| `before.json` | 開始時のサブスクリプション、配信リビジョン、実レプリカ |
| `timeline.json` | 監視中の実レプリカと会話状態 |
| `cx-*.json` | 初期配置、縮退後の計測基準、文字起こし、接続・音声サンプル、失敗理由 |
| `result.json` | 全体の成否、最終レプリカ、失敗理由。両方の削除と全会話の確認前は合格しない |
| `customer-demo.trx` / `screen.png` | 実行結果と終了画面 |

初期確認で中止した場合などは、一部ファイルを作成しません。音声波形・生音声は保存しませんが、会話テキストを含むため証跡をそのままお客様や外部へ渡さないでください。会話はサーバー側のCosmos DBにも残ります。停止操作は会話履歴を削除しません。

## 終了後に固定2台へ戻す：運用担当者が実行する

デモ終了・中止後は、まず `status` と台帳で**全リビジョンの依存会話が0**であることを確認します。0にならなければ復元・停止を急がず、残っている会話の利用者を確認してください。

```bash
dotnet run --project dotnet/tools/Zdd.Ctl -- status
# 全会話の終了を確認してから、事前に保存した固定2台・Cosmos対応の旧版へ戻す。
dotnet run --project dotnet/tools/Zdd.Ctl -- rollback be "$ORIGINAL_BE_REVISION"
dotnet run --project dotnet/tools/Zdd.Ctl -- status
# BEのHealthy・2台を確認してからBFFも戻す。
dotnet run --project dotnet/tools/Zdd.Ctl -- rollback bff "$ORIGINAL_BFF_REVISION"
dotnet run --project dotnet/tools/Zdd.Ctl -- status
# 両方が元の版・100%・Healthy・2台、依存会話0であることを確認して停止する。
dotnet run --project dotnet/tools/Zdd.Ctl -- retire be "be--$DEMO_SUFFIX"
dotnet run --project dotnet/tools/Zdd.Ctl -- retire bff "bff--$DEMO_SUFFIX"
```

このrollbackはトラフィックも変更します。専用環境で、会話終了後に実行してください。元のリビジョンが固定2台・Cosmos対応ではない場合は戻さず、`prepare-scale-in.py --fixed` などで適切な復元版を別途準備します。元のセッション上限・期限前移行時間も復元する必要があります。不要になった秘密パラメーターファイルは、対象パスを確認して個別に削除し、`.azure` 全体を削除しないでください。
