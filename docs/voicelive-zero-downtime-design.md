# FE / BFF / BE 構成での Voice Live 無停止リリース設計

> **ステータス:** C# サンプルを実装し、2026-12-21 に Japan East の Azure Container Apps でデプロイ、リリース E2E、同一リビジョンの実スケールインを検証した。[スケールイン実測報告](voicelive-scale-in-results.md)に成功・失敗した試行と測定範囲を記載する。S1 の attach は非対応と確認したため、P4 は P3b の通話移行へフォールバックする。S2〜S4 など未検証の項目は §9 に記載する。Voice Live WebRTC はプレビューであり、本番採用前に利用者ネットワーク、データ所在地、プレビュー利用条件を確認する。
> **凡例:** ✅ 公式ドキュメントで確認済み / ⚠ ドキュメントに記載がない、または実機未確認（要検証）。

## 0. この文書の位置づけ

既存サンプル（Python、browser → front → relay）は、ACA の Multiple リビジョンで「新規会話は新版、既存会話は旧版」に分ける方式を検証した。本書は次の点を扱う。

- FE → BFF → BE の 3 層構成（.NET / C#）に対する設計
- ACA から Voice Live への接続方式を 4 パターンで比較（WebSocket 中継、WebRTC + sideband）
- 既存セッションを守る仕組み（drain、ロールオーバー、sideband 付け替え、復元）の使い分け

履歴の保存・復元・drain の基本は [application-zero-downtime.md](../application-zero-downtime.md) を前提にし、本書では繰り返さない。

## 1. 要件と前提

### 1.1 要件

| # | 要件 |
| --- | --- |
| R1 | 新規会話は常に最新リビジョンで開始する。 |
| R2 | 進行中の会話をデプロイで切断しない。切断が避けられない場合は、発話の切れ目で音声欠落 500 ms 以内（提案値）に再開する。 |
| R3 | FE、BFF、BE を独立してリリースできる。 |
| R4 | 問題発生時に、直前のリビジョンへ戻せる。 |
| R5 | クラッシュ、スケールイン、SIGKILL などの異常終了でも、会話を復元できる。 |

### 1.2 構成

```mermaid
flowchart LR
  U[Browser<br/>Blazor WebAssembly + JS 音声処理]
  FE[FE<br/>Single revision]
  BFF[BFF<br/>Multiple revision<br/>external ingress]
  BE[BE<br/>Multiple revision<br/>internal ingress]
  VL[Voice Live API]
  ST[(会話ストア・セッション台帳)]
  U -- 静的資産 --> FE
  U -- API / 音声 --> BFF
  BFF -- 内部呼び出し --> BE
  BE -- Voice Live 接続 --> VL
  BFF --- ST
  BE --- ST
```

上図は 3 層の関係だけを示す。音声がどの層を通るかはパターンごとに異なり、[§5](#5-voice-live-接続パターン) で説明する。

### 1.3 前提

| # | 前提 |
| --- | --- |
| A1 | FE は Blazor WebAssembly の静的配信アプリ。ブラウザーは資産を取得した後、BFF に直接接続する。FE が Blazor Server の場合は FE も長寿命接続（SignalR）を持つため、[§10](#10-未決事項) で扱いを決める。 |
| A2 | BFF は外部 ingress を持ち、利用者認証、認可、API 集約を担当する。 |
| A3 | BE は内部 ingress を持ち、ドメインロジック、ツール実行、会話状態の保存を担当する。 |
| A4 | Voice Live は gpt-realtime 系モデルを使う。モデル直接接続か Foundry Agent 接続かは [§10](#10-未決事項) で決める。 |
| A5 | 認証は Entra ID（利用者）とマネージド ID（BE/BFF → Voice Live）を使う。 |

### 1.4 用語

| 用語 | 意味 |
| --- | --- |
| 会話 | アプリ独自の会話 ID で識別する、利用者と AI のやり取り全体。Voice Live セッションを複数回作り直しても、会話は続く。 |
| セッション | 1 本の Voice Live 接続（WebSocket、または WebRTC 通話）。 |
| drain | 旧リビジョンが新規会話を受け付けず、既存会話の終了だけを待つ状態。 |
| ロールオーバー | 発話の切れ目で、新しいセッションに会話を切り替えること。新セッションを先に用意してから旧セッションを閉じる（make-before-break）。 |
| sideband | ブラウザーと Voice Live が WebRTC で音声を直接やり取りし、信頼できるサーバーが別の WebSocket で同じセッションを制御・監視する方式。 |

## 2. 調査結果（設計上の制約）

| # | 事実 | 設計への影響 | 状態 |
| --- | --- | --- | --- |
| V1 | Voice Live の接続は 1 セッション最大 60 分（S0）。 | drain の待機上限は 60 分＋余裕で決まる。60 分前にロールオーバーが必要になる。 | ✅ |
| V2 | 新規接続は 100 回/分（S0 既定、引き上げ可）。同時セッション数の個別上限はない。 | 多数のセッションを一斉に作り直すと上限に達する。ロールオーバーはレート制御とジッターが必要。 | ✅ |
| V3 | API `2026-07-15` のセッションに、サーバーが設定する `expires_at` がある。 | 期限の前にロールオーバーを予約できる。 | ✅ |
| V4 | モデル直接接続には、接続をまたぐセッション再開の記載がない。`conversation.item.create` で履歴を再投入する。Foundry Agent 接続は `conversation_id` を指定すると履歴を引き継いで再接続できる。 | 復元方式は「アプリ管理の履歴」か「Agent の会話 ID」の二択になる。 | ✅ |
| V5 | WebRTC は `/voice-live/realtime/calls` を使う。SDP は WebSocket か HTTP POST で交換する。WebSocket の制御チャンネルは SDP 交換後も開いたままにでき、`session.update` とツール呼び出しに使う。この WebSocket は通常サーバーが開始する。HTTP 署名は SDP 交換後に閉じ、制御チャンネルを持たない。 | sideband の実体は、サーバーが保持する制御 WebSocket。HTTP 署名のみなら ACA はセッション確立後に何も保持しない。 | ✅ |
| V6 | WebRTC 時、ツール呼び出しイベントは制御 WebSocket に届く。VAD、応答、文字起こしのイベントは、ブラウザーへのデータチャネルに届く。対象 API ではデータチャネルから送ったクライアントイベント（`conversation.item.create`、`response.create`）がモデルへ届かないことを実機で確認した。 | P3a は SDP の session instructions に履歴を含める。P3b / P4 は sideband WebSocket でサーバーが履歴を注入する。WebRTC パターンではブラウザーからのテキスト入力を無効にする。 | ✅ 実機検証済み |
| V7 | sideband 制御ではアバターが使えない。WebRTC は global standard デプロイで、最寄りリージョンに自動ルーティングされる。WebRTC と smart turn detection はプレビュー。 | データ所在要件、アバター要件、プレビュー許容の確認が必要。 | ✅ |
| V8 | `/calls/{id}`、`/calls/{id}/attach`、`/sessions/{id}/attach` と `call_id` / `session_id` / `rtc_call_id` を使った再接続を実機検証した。対象リソースでは同じ Voice Live セッションに attach できず、別経路では 400 / 404、新しいセッション ID が返る経路では新規セッションになった。 | P4 の attach は利用できない。P4 は通常のリリースでは attach 接続を作らず、P3b と同じ make-before-break の通話移行へフォールバックする。管理者向けの明示的な診断エンドポイントでのみ attach 候補を確認できる。制御 WebSocket を閉じた後も音声が続くか（S2）は別途未確認。 | attach 非対応を実機確認 |
| V9 | ACA は終了時に SIGTERM を送り、既定 30 秒で SIGKILL する。`terminationGracePeriodSeconds` を設定できる。 | 60 分の drain を終了猶予では賄えない。猶予内で行えるのは「クライアントへの通知と移行」まで。上限値は未確認。 | ✅ / ⚠ |
| V10 | Multiple モードでは複数リビジョンが同時に稼働し、トラフィックの重みは接続（要求）単位で適用する。既存 WebSocket は新リビジョンへ移らない。ラベルで特定リビジョンへ直接到達でき、内部 FQDN にも `<app>---<label>` 形式がある。 | 新規会話だけが新版に入る。BFF → BE の組み合わせは、通常 FQDN（重み）またはラベル FQDN で制御できる。 | ✅ |
| V11 | セッションアフィニティは Single モードの HTTP ingress でのみ使える。 | BFF と BE では使えない。切断後は別レプリカで復元する前提にする。 | ✅ |
| V12 | `template` の変更（イメージ、スケールルール、リビジョン名）は新リビジョンを作る。 | 稼働中の旧リビジョンの minReplicas は後から変えられない。最初から保護的に設定する。 | ✅ |
| V13 | ingress の要求タイムアウトは 240 秒。Premium ingress では要求アイドルを 4〜30 分で設定できる。 | WebSocket でも定期的な keepalive を送る。WebSocket への適用範囲は実機で確認する。 | ✅ / ⚠ |
| V14 | C# SDK `Azure.AI.VoiceLive` は WebSocket セッションを提供する（`StartSessionAsync`、`SessionTarget.FromModel` / `FromAgent`、`AgentSessionConfig.ConversationId`）。WebRTC `/calls` を扱う API は確認できていない。 | WebRTC 系は `HttpClient` / `ClientWebSocket` で直接実装する前提にする。 | ⚠ |

## 3. 設計原則

1. **セッション単位で切り替える。** 新規会話は最新リビジョンへ、既存会話は旧リビジョンに残す。
2. **長寿命接続を持つ層を最小にし、その層の機能を限定して変更を減らす。** その層のリリース頻度が、drain の発生頻度になる。
3. **状態をプロセスの外に置く。** どのプロセスが落ちても、会話を復元できるようにする。
4. **移動は発話の切れ目で行う。** 発話中・応答中・ツール実行中は移動しない。
5. **強制切断は最後の手段にする。** 発生件数を計測し、0 に近づける。
6. **旧版・新版の互換性（N / N-1）を保つ。** BFF と BE は別々に切り替わり、ブラウザーのタブも長く旧版のまま残る。

## 4. 共通基盤（パターンに依存しない部分）

### 4.1 ACA の構成方針

| アプリ | モード | ingress | 長寿命接続（パターン別） | 主な設定 |
| --- | --- | --- | --- | --- |
| FE | Single | external | なし（静的配信） | 資産のキャッシュ制御、readiness |
| BFF | Multiple | external | P1・P2: クライアント WebSocket。P3: なし | readiness（drain 中・満杯で失敗）、終了猶予、固定レプリカ |
| BE | Multiple | internal | P1: Voice Live WebSocket。P2: なし。P3b: 制御 WebSocket | BFF と同じ |

- **トラフィックはリビジョン名で明示する。** `latestRevision: true` を使わず、新リビジョンは 0% で起動し、検証後に昇格する。
- **レプリカ数を固定する。** WebSocket を持つアプリは `minReplicas = maxReplicas` にするか、最低台数をピーク想定に合わせる。スケールインは ACA がレプリカを選べないため、会話中のレプリカが終了する。V12 のとおり旧リビジョンの設定は後から変えられないので、リリース時点で決める。
- **満杯のレプリカを readiness で外す。** 1 レプリカの会話数が上限 K に達したら readiness を失敗させ、新規接続を他へ流す。K は負荷試験で決める。
- **終了猶予を設定する。** `terminationGracePeriodSeconds` を、通知から移行完了までの時間（初期値 120 秒、提案値）に設定する。ACA の上限を確認する（⚠）。
- **keepalive を送る。** クライアント ↔ BFF、BFF ↔ BE の各 WebSocket に、30 秒間隔のアプリレベル Ping を入れる（V13）。

```bicep
// BFF の抜粋（設計スケッチ。実装時に API バージョンと値を確定する）
resource bff 'Microsoft.App/containerApps@2025-07-01' = {
  name: 'bff'
  properties: {
    configuration: {
      activeRevisionsMode: 'Multiple'
      ingress: {
        external: true
        targetPort: 8080
        traffic: [
          { revisionName: activeRevisionName, weight: 100 } // 新リビジョンは昇格まで含めない
        ]
      }
    }
    template: {
      revisionSuffix: releaseId
      terminationGracePeriodSeconds: 120
      containers: [ {
        name: 'bff'
        image: bffImage
        probes: [
          { type: 'Readiness', httpGet: { path: '/ready', port: 8080 }, periodSeconds: 5 }
          { type: 'Liveness',  httpGet: { path: '/health', port: 8080 } }
        ]
      } ]
      scale: { minReplicas: replicas, maxReplicas: replicas }
    }
  }
}
```

### 4.2 会話ストアとセッション台帳

| 保存先 | 内容 | 方針 |
| --- | --- | --- |
| 会話ストア | 会話 ID、所有者、確定済みの発話（順序番号付き）、設定バージョン、スキーマバージョン | C# サンプルの既定は Azure Table Storage の `conversations` テーブル。`COSMOS_ENDPOINT` を設定した任意構成では、`cx-` で始まる会話とツール実行チェックポイントを Cosmos DB に保存し、既存の会話は Table Storage に残す。 |
| セッション・運用台帳 | セッション、sideband 所有者リース、ツール実行チェックポイント、リビジョン状態 | C# サンプルは Table Storage の `sessions`、`sidebandleases`、`tooloperations`、`revisions` テーブルを使う。レプリカがリースを更新し、Release Controller がリビジョン状態を更新する。 |

既定の Azure デプロイは Table Storage を構成し、Cosmos DB は含めない。Cosmos DB は `.NET` サンプルの `dotnet/infra/recovery.bicep` で別途構成し、アプリに `COSMOS_ENDPOINT` を渡した場合に限り有効になる。構成図は、この既定構成と任意構成を分けて示す。

履歴を取得する経路はパターンで異なる（P1/P2 は中継点で取得できる。P3 は [§5.3](#53-p3-webrtc-直結--sideband) を参照）。

### 4.3 リリース手順（アプリごと）

1. 新リビジョンを 0% で作成する（リビジョン名はコミット SHA など）。
2. 新リビジョンの Running と readiness を確認する。
3. ラベル URL に対し、認証付きの合成セッション（Voice Live まで通す）でスモークテストする。
4. トラフィックを新リビジョンへ切り替える。段階的にする場合は重みを分割する。WebSocket の重みは「新規接続」に適用されるため、新規会話単位のカナリアになる。
5. 旧リビジョンを `draining` にする。旧リビジョンの各レプリカは readiness を失敗させる。
6. Release Controller が、旧リビジョンのアクティブセッション数を台帳で監視する。
   - 0 になったら、旧リビジョンを非アクティブ化する。
   - 期限（既定: 最長セッション 60 分＋余裕 5 分）に達したら、残りのセッションをロールオーバー（[§6.2](#62-r2-ロールオーバー)）で移し、非アクティブ化する。それでも残る場合は強制切断（[§6.4](#64-r4-強制切断と復元)）として記録する。
7. ロールバックに備え、直前の安定リビジョンは 0% のまま一定時間（例: 24 時間）保持する。

デプロイ順は **BE → BFF → FE** とする（下位互換を保つ側から先に出す）。ロールバックは逆順にする。

### 4.4 互換性（N / N-1）

- BFF ↔ BE の API、WebSocket のメッセージ、会話ストアのスキーマは、隣接する 2 世代で読み書きできるようにする。
- スキーマ変更は「追加 → 新旧共存 → 切替 → 旧版を戻せなくなってから削除」の順にする。
- BFF 新版が特定の BE 世代を必要とする場合だけ、BFF の設定で BE のラベル FQDN を指定して固定する。通常は固定せず、`http://be`（重み）を使う。

### 4.5 FE（Single リビジョン）

- FE は静的配信を前提にし、Single モードのままにする。ACA は新リビジョンの readiness を確認してから切り替えるため、FE 自体は無停止になる。
- 旧 FE を開いたままのタブが、デプロイ後も BFF に接続する。BFF は `X-Client-Version` ヘッダーを見て、サポート外の古い版には、会話の切れ目で「再読み込みが必要」と通知する。通話中にリロードさせない。
- 資産のファイル名にハッシュを含め、`index.html` と起動マニフェスト（`blazor.boot.json` など）は `no-cache` にする。旧 FE が遅延読み込みする資産が 404 にならないよう、直前世代の資産を一定期間残す。
- 音声の取得・再生（`getUserMedia`、AudioWorklet、WebRTC）はブラウザー API なので、C# から JS interop で呼ぶ。この部分の実装量は、パターンによらず発生する。

### 4.6 観測性

リビジョン・レプリカ単位で次を出力する（会話本文、音声、トークンは出さない）。

- アクティブセッション数、新規セッション数、セッション継続時間
- ロールオーバーの開始数・成功数・失敗数、音声欠落時間（p50 / p95）
- 強制切断数（原因別: デプロイ、スケールイン、クラッシュ、60 分上限）
- 再接続の成功率と所要時間、履歴復元の所要時間
- Voice Live の新規接続エラー（429 を区別）
- ingress の WebSocket 切断（ACA の HTTP ログ）

`Azure.AI.VoiceLive` SDK の ActivitySource（`Azure.AI.VoiceLive`）を OpenTelemetry で Application Insights に送る。

## 5. Voice Live 接続パターン

| パターン | 音声の経路 | ACA が保持する長寿命接続 |
| --- | --- | --- |
| P1 | ブラウザー → BFF → BE → Voice Live（WebSocket 3 段） | BFF と BE の両方 |
| P2 | ブラウザー → BFF → Voice Live（WebSocket、BFF が接続を保持） | BFF のみ |
| P3 | ブラウザー ⇄ Voice Live（WebRTC 直結）。P3a は制御なし、P3b は BE が制御 WebSocket を保持 | P3a: なし。P3b: BE の制御 WebSocket のみ |
| P4 | P3b と同じ。attach が可能なら制御 WebSocket を別レプリカへ付け替える | 現行 Voice Live では attach できないため、P3b と同じ新規通話への移行にフォールバックする |

パターンの通信経路と ACA が保持する接続を [SVG 構成図](voicelive-connection-patterns.svg) と [編集可能な Excalidraw 図](voicelive-connection-patterns.excalidraw) で比較する。P4 は attach の構想と、現行 API で確認したフォールバックを分けて示す。

図のアイコンは [Microsoft の Azure アーキテクチャ アイコン集](https://learn.microsoft.com/azure/architecture/icons/) と [Container Apps の公式アイコン](https://github.com/microsoft/azure-container-apps/blob/main/blog/assets/container-apps.svg) を使用する。Voice Live は Azure AI Services リソース、既定の会話・運用状態ストアは Azure Storage Account の Table service として示す。Cosmos DB は任意構成として区別する。

PowerPoint 向けには、[コンポーネント別にグループ化した SVG](voicelive-connection-patterns-grouped.svg) と [独立 SVG 部品の ZIP](voicelive-connection-patterns-components.zip) を使用する。グループ化した SVG は、パターンの中で各コンポーネントの「枠・公式アイコン・ラベル」と、各接続の「線・矢印・注記」を分けている。共有ストア欄では、既定の Table Storage と任意の Cosmos DB を区別する。アイコンはベクターパスで埋め込み、文字は SVG のテキストとして残している。元の Excalidraw は変更しない。

SVG を挿入した直後は、PowerPoint が 1 枚の画像として扱う。［図形に変換］を使える環境では、変換後に必要に応じてグループ解除・再グループ化する。SVG のグループ階層や文字がそのまま編集可能な状態で保持されるとは限らない。個別の移動・拡大縮小が目的なら、ZIP 内の部品を別々に挿入する。矢印は静的な図形なので、コンポーネントを移動しても自動追従しない。

### 5.1 P1: WebSocket 3 段中継

```mermaid
flowchart LR
  B[Browser] -- WSS 音声・イベント --> BFF[BFF]
  BFF -- WS 音声・イベント --> BE[BE]
  BE -- "WSS /voice-live/realtime" --> VL[Voice Live]
  BE --- ST[(会話ストア・台帳)]
```

- **構成:** BFF が認証し、YARP などで WebSocket を BE へ中継する。BE が Voice Live と接続し、履歴を保存し、ツールを実行する。
- **リリース時:** BFF と BE のどちらのリリースでも、会話が接続の連鎖に固定されているため drain が必要になる。BFF のレプリカが落ちると、BFF が保持するクライアント接続と BE セッションの両方を作り直す（BFF 新レプリカから `http://be` へ接続した先は、元の BE レプリカとは限らない）。
- **利点:** 既存の WebSocket と SDK（GA）だけで実装でき、トークン・キーが BE に閉じる。BE で音声の記録や加工ができる。
- **課題:** 3 接続が 1 会話に付くためメモリと CPU の消費が大きく、drain の対象が 2 層になる。リリースのたびに最大 60 分の重なりが 2 層で発生する。
- **向く場合:** BE で音声を直接扱う必要がある場合（記録、加工、機密性の高い処理）。

### 5.2 P2: BFF が Voice Live 接続を保持（BE はステートレス）

```mermaid
flowchart LR
  B[Browser] -- WSS 音声・イベント --> BFF[BFF<br/>セッションホスト]
  BFF -- "WSS /voice-live/realtime" --> VL[Voice Live]
  BFF -- HTTP ツール実行・履歴 API --> BE[BE<br/>ステートレス]
  BFF --- ST[(会話ストア・台帳)]
  BE --- ST
```

- **構成:** BFF が Voice Live への WebSocket を持ち、関数呼び出しを BE の HTTP API に委譲する。BE は短い要求だけを処理する。
- **リリース時:** BE は通常のリビジョン切替で足りる（実行中のツール呼び出しは冪等キー付きでリトライする）。BFF だけが drain とロールオーバーの対象になる。
- **利点:** 長寿命接続を持つ層が 1 つになり、BE は頻繁にリリースできる。セッションホストの機能を限定して変更を減らせば、drain の発生も減る。接続数が P1 より少ない。
- **課題:** BFF に音声処理が入り、責務が増える。セッションホストを独立したモジュールに分け、認証や API 集約の変更と切り離して、変更頻度を下げる。
- **向く場合:** WebSocket 方式の既定候補。

### 5.3 P3: WebRTC 直結 + sideband

```mermaid
sequenceDiagram
  autonumber
  participant B as Browser
  participant F as BFF
  participant E as BE
  participant V as Voice Live
  B->>F: SDP offer（HTTPS、利用者認証）
  F->>E: SDP offer（内部 HTTP、会話 ID）
  E->>V: WSS /voice-live/realtime/calls を開く
  E->>V: rtc.call.sdp.create（sdp_offer + session 設定）
  V-->>E: rtc.call.sdp.created（sdp_answer）
  E-->>F: SDP answer
  F-->>B: SDP answer
  B->>V: WebRTC 接続（RTP 音声 + データチャネル）
  V-->>E: 制御 WS: session.created、ツール呼び出しイベント
```

音声はブラウザーと Voice Live が直接やり取りするため、ACA を通らない（V5）。ACA の役割は、セッション確立時の SDP 中継と、（P3b のみ）制御 WebSocket の保持になる。

#### P3a: HTTP 署名のみ（sideband なし）

- **構成:** BE が HTTP POST で SDP offer を Voice Live に送り、SDP answer を返す。要求は SDP 交換後に閉じる。セッション設定は multipart の `session` フィールドで渡す。
- **リリース時:** ACA はセッション確立後に何も保持しない。BFF と BE のリリースは、通常のリビジョン切替だけで済み、既存セッションに影響しない。
- **制約:** サーバーが `session.update` を送れず、サーバー側でツールを実行できない（V5）。会話履歴をサーバーで取得する手段が必要になる。成立するのは次の場合。
  - ツールを使わない会話
  - ツールを Voice Live / Foundry Agent 側で実行する構成（Agent 接続が `/calls` で使えるかは ⚠）
- **履歴の取得:** 本サンプルはアプリ管理の会話履歴を SDP の `session.instructions` に含める。Voice Live は WebRTC のデータチャネルから送ったクライアントイベントを受け付けないため、データチャネル経由の履歴注入は使えない。

#### P3b: WebSocket 署名 + sideband（制御チャンネル）

- **構成:** BE が `/calls` へ WebSocket を開き、SDP 交換後も接続を保持する。BE は `session.update` の送信とツール呼び出しの処理を行う。
- **リリース時:**
  - BFF は SDP を中継するだけなので、リリースの影響を受けない。
  - BE は制御 WebSocket を保持するため、旧リビジョンの drain が必要になる。制御 WebSocket が切れても通話が続くなら、影響は「ツール呼び出しが一時的に処理できない」ことに限られる（V8、⚠）。
- **利点:** 音声が ACA を通らず、ACA のメモリ・CPU・帯域の消費が小さい。ブラウザー ↔ Voice Live の遅延が小さく、パケットロスに強い。
- **課題:**
  - ツール呼び出しイベントは制御 WebSocket にだけ届く（V6）。制御 WebSocket が切れている間のツール呼び出しは、処理されない可能性がある。
  - 文字起こしや応答のイベントはデータチャネルに届く（V6）。本サンプルはブラウザーから確定した文字起こしを heartbeat で台帳へ保存する。制御 WebSocket を切断した後のイベント再送は未検証。
  - 対象リソースでは、ブラウザーがデータチャネルから送ったクライアントイベントがモデルへ届かなかった（S11）。そのため、本サンプルでは WebRTC のテキスト入力を無効にする。別のリージョン／API バージョンに同じ制限があるかは確認が必要。
  - プレビューで、global standard（最寄りリージョンへ自動ルーティング）のため、データ所在の要件と合わない場合がある。アバター非対応。
  - 利用者のネットワークが UDP を通さない場合は、WebSocket 方式（P2）へのフォールバックが必要になる。

### 5.4 P4: sideband 付け替え（P3b の拡張）

- **条件:** Voice Live が、既存の通話へ別の WebSocket で再接続（attach）できること（V8）。対象リソースでの実機検証では attach を確認できなかった。
- **リリース時:** サンプルは通常のリリースで attach 接続を作らず、P3b と同様に新しい Voice Live 通話へ make-before-break で移行する。明示的な管理者診断 API は attach 候補を検証する。現行動作では BE 旧リビジョンをセッション終了前に退役できない。Voice Live が将来 attach を提供した場合に備え、`IControlAttachStrategy` を差し替え可能にした。
- **課題:** 2 本の制御 WebSocket が同時に付く間、同じツール呼び出しイベントを両方が受け取る。台帳に「ツール実行リース」と世代番号を持ち、`call_id` を冪等キーにして、二重実行を防ぐ。
- **効果:** attach API が提供され、引き継ぎが実証できた場合に限り、既存のメディア通話を維持したまま制御先を移せる。

### 5.5 比較

| 観点 | P1 3 段中継 | P2 BFF 保持 | P3a HTTP 署名のみ | P3b sideband | P4 付け替え |
| --- | --- | --- | --- | --- | --- |
| ACA の長寿命接続 | BFF + BE | BFF | なし | BE（制御のみ） | BE（制御のみ） |
| BFF リリースの影響 | drain 必要 | drain 必要 | なし | なし | なし |
| BE リリースの影響 | drain 必要 | なし | なし | drain 必要（⚠通話の継続次第） | なし（⚠） |
| 計画リリース時の保護 | R1 / R2 | R1 / R2 | 不要 | R1（＋⚠） | R3 |
| 異常終了時 | 切断 → 復元（R4） | 切断 → 復元（R4） | 通話は継続（⚠） | 制御のみ喪失（⚠） | 制御のみ喪失（⚠） |
| 音声遅延 | 中継 3 段 | 中継 2 段 | 直結（最小） | 直結（最小） | 直結（最小） |
| ACA の CPU・メモリ・帯域 | 大 | 中 | 小 | 小 | 小 |
| サーバーでの履歴取得 | ○ | ○ | ×（別経路が必要） | ⚠ | ⚠ |
| サーバーでのツール実行 | ○ | ○ | ×（Agent 側のみ） | ○（制御中のみ） | ○ |
| 成熟度 | GA | GA | プレビュー | プレビュー | プレビュー + 未確認機能 |
| 利用者ネットワーク | WSS のみ | WSS のみ | UDP 到達が必要 | UDP 到達が必要 | UDP 到達が必要 |
| データ所在 | リソース指定リージョン | リソース指定リージョン | 最寄りリージョン | 最寄りリージョン | 最寄りリージョン |
| アバター | ○ | ○ | ⚠ | × | × |
| 実装量 | 大（2 層） | 中 | 小 | 中 | 大 |

## 6. 既存セッションを守る仕組み

パターンとは別に、「いつ・どう既存セッションを守るか」を 4 つの仕組みで用意する。

### 6.1 R1: drain 待機

[§4.3](#43-リリース手順アプリごと) の手順 5〜6 を使う。旧リビジョンを 0% にして新規会話を止め、会話の自然終了を待つ。待機の上限は V1 により約 60 分で決まる。

```mermaid
sequenceDiagram
  autonumber
  participant C as Release Controller
  participant A as ACA
  participant N as 新リビジョン
  participant O as 旧リビジョン
  participant R as 台帳
  C->>A: 新リビジョンを 0% で作成
  C->>N: ラベル URL でスモークテスト
  C->>A: トラフィックを新 100% / 旧 0% に変更
  C->>R: 旧リビジョンを draining に設定
  O->>R: readiness 失敗、新規受付を停止
  loop 会話が終了するまで（最大 約65分）
    C->>R: 旧リビジョンのアクティブセッション数を確認
  end
  C->>A: 旧リビジョンを非アクティブ化
```

- **効果:** 既存会話に一切手を加えない。
- **制約:** 旧リビジョンのレプリカを最大約 65 分、新旧で 2 倍の容量で維持する。リリースが 1 時間に 1 回を超えると、稼働中のリビジョンが重なる。その場合は R2 で待機を短縮する。

### 6.2 R2: ロールオーバー

発話の切れ目で、新しいセッションへ会話を切り替える。次の 3 つの契機で同じ仕組みを使う。

| 契機 | 内容 |
| --- | --- |
| 計画リリース | drain の期限前、または待機を短縮したいとき |
| 60 分上限 | `expires_at` の 5 分前（V3） |
| SIGTERM / スケールイン | 終了猶予の間に移行する |

```mermaid
sequenceDiagram
  autonumber
  participant C as クライアント
  participant O as 旧セッションホスト
  participant N as 新セッションホスト
  participant S as 会話ストア
  participant V as Voice Live
  O->>C: session.migrating（reason, deadline, resumeToken）
  O->>O: 発話の切れ目を待つ
  C->>N: 新規接続（resumeToken）
  N->>S: 会話を読み込み、所有者を検証
  N->>V: 新セッション開始 + session.update + 履歴投入
  V-->>N: 準備完了
  N-->>C: session.ready（世代 +1）
  C->>N: 音声の送信先を切り替え
  O->>V: 旧セッションを終了
  O->>C: 旧接続を close
```

- **切れ目の条件:** ユーザー発話なし、応答生成・再生が完了、ツール実行なし。再生完了はクライアントの ack で確認する。猶予時間までに条件が満たされない場合は、残りの発話を完了させず、強制的に切り替える。
- **新セッションの準備:** `StartSessionAsync` の後に、会話の設定バージョンで `session.update` を行い、確定済み履歴を `conversation.item.create` で投入する。履歴が長い場合は、要約と直近 N ターンに絞る。Agent 接続では `ConversationId` を指定する。
- **切り替え中の音声:** クライアントが切り替え中の音声を最大 300 ms 保持し、新セッションの準備完了後に送る。
- **レート制御:** 多数のセッションを同時に移すと、V2 の 100 回/分を超える。ロールオーバーはクォータの 50% 以下に制限し、ジッターを付ける。移行に必要な時間（セッション数 ÷ 毎分の上限）を計算し、猶予時間と drain の期限に反映する。
- **前提:** クライアントが、移行の通知を受けて 2 本目の接続を開く（make-before-break）実装を持つこと。
- **適用範囲:** P1 と P2 で使う。P1 では BE 側だけの切り替えなら BFF がサーバー内で行える。BFF の切り替えにはクライアントの再接続が必要で、BE のセッションも作り直す。

### 6.3 R3: sideband 付け替え

P4 でのみ使う。新レプリカが同じ通話へ attach し、ツール実行リースを引き継いでから、旧レプリカが detach する。成立条件は V8 の検証結果次第（[§9](#9-検証計画スパイク) S1）。

### 6.4 R4: 強制切断と復元

クラッシュ、SIGKILL、ネットワーク断、猶予内に移行できなかった会話に対する最後の手段にする。

1. クライアントが切断を検知し、「再接続中」を表示する。
2. 指数バックオフとジッターで、同じ会話 ID を使って再接続する。
3. 接続先が会話の所有者を認可し、会話ストアから確定済みの履歴を取得する。
4. 新しい Voice Live セッションを作り、設定と履歴を投入する。完了後に新しいターンを受け付ける。
5. 処理中だった発話・ツール呼び出しは、保存済みの状態に従って扱う。結果不明の操作は無条件に再実行しない。

### 6.5 どの契機でどの仕組みを使うか

| 契機 | 第一選択 | フォールバック |
| --- | --- | --- |
| 計画リリース（BFF / BE） | R1 | R2 → R4 |
| 60 分上限 | R2 | R4 |
| SIGTERM / スケールイン | R2（終了猶予内） | R4 |
| クラッシュ、SIGKILL | R4 | なし |
| P4 の BE リリース | R3 | R1 |

## 7. 障害シナリオ

| シナリオ | 期待する挙動 | 確認方法 |
| --- | --- | --- |
| 会話中に BFF をリリースする（P2） | 旧リビジョンの会話が継続する。新規会話は新リビジョンで開始する。 | リリース中に会話を継続し、切断が 0 件であること |
| 会話中に BE をリリースする（P2） | ツール呼び出しがリトライで成功する。会話は切れない。 | リリース中にツール呼び出しを連続実行する |
| drain 期限（65 分）を超える | 残りのセッションを R2 で移し、旧リビジョンを退役する。強制切断を記録する。 | 長時間セッションでの試験 |
| 旧リビジョンのレプリカが SIGTERM を受ける | 通知 → R2 で移行。猶予を超える場合は R4 で復元する。 | レプリカを手動で停止する |
| スケールインで会話中のレプリカが終了する | SIGTERM 時と同じ。 | 負荷を下げてスケールインを発生させる |
| 新リビジョンのスモークテストが失敗する | トラフィックを切り替えず、旧リビジョンが 100% のまま。 | 意図的に壊したイメージで確認 |
| Voice Live の新規接続が 429 を返す | R2 を中断して再試行する。既存セッションは維持する。 | クォータを下げた環境で確認 |
| 新旧の組み合わせ（BFF N-1 × BE N など） | 互換性テストが成功する。 | 全組み合わせの契約テスト |
| クライアントが古い FE のまま通話中にデプロイが入る | 通話は継続する。切れ目で再読み込みを案内する。 | 旧 FE を開いたままリリース |
| 多数のクライアントが同時に再接続する | バックオフとジッターで集中を避ける。新規接続のクォータを超えない。 | 負荷試験 |

## 8. 推奨と段階導入

### 8.1 推奨

1. **第 1 段階（GA 機能だけで成立する構成）: P2 + R1 + R2 + R4。**
   - 長寿命接続を BFF の 1 層に絞れる。BE は通常のリビジョン切替で足りる。
   - 60 分上限とデプロイの両方を、同じロールオーバー機構で扱える。
   - BE が Voice Live 接続を保持しなければならない事情（音声の記録・加工、鍵の隔離など）がある場合だけ、P1 を選ぶ。
2. **第 2 段階: WebRTC（P3a / P3b / P4）を検証して判断する。** 次のすべてを満たす場合に採用を検討する。
   - 制御 WebSocket が切れても通話が継続する（S2）
   - サーバーが履歴を取得できる、または別経路で代替できる（S3）
   - 利用者のネットワークで WebRTC が通る（S7）
   - データ所在とプレビュー提供を許容できる
   - Voice Live が attach に対応する場合は P4、対応しない場合は P3a（ツールなし）または P3b + R1 を選ぶ

### 8.2 導入順

| 手順 | 内容 |
| --- | --- |
| 0 | [§9](#9-検証計画スパイク) の検証を実施する（1〜2 週間を目安）。WebSocket 方式の前提は S5・S6・S8・S9・S10、WebRTC 方式の判断材料は S1〜S4・S7・S11・S12 |
| 1 | 共通基盤（会話ストア、台帳、readiness、Release Controller、観測性） |
| 2 | P2 + R1（drain 待機のみで、無停止リリースを成立させる） |
| 3 | R2（ロールオーバー）と 60 分上限対応 |
| 4 | R4（復元）の負荷・障害試験 |
| 5 | WebRTC の採否判断と、採用する場合の P3 / P4 の実装 |

## 9. 検証計画（スパイク）

| # | 目的 | 手順 | 合否の基準 |
| --- | --- | --- | --- |
| S1 | Voice Live の通話に、別の WebSocket で再接続（attach）できるか | `/calls` で通話を作り、`call_id`・セッション ID・`Location` ヘッダー、および複数の attach 候補 URL を確認する | **実測:** attach 非対応。同じ通話 ID を指定しても再接続できず、P4 は P3b の通話移行にフォールバックする。 |
| S2 | 制御 WebSocket を閉じても通話が継続するか | 通話中に制御 WebSocket を切断し、音声が継続するかを見る | 音声と応答が継続する |
| S3 | 制御 WebSocket が文字起こし・応答イベントを受け取るか | 制御 WebSocket のイベントを記録し、`conversation.item.input_audio_transcription.completed` などの有無を確認する | 受信できる（受信できなければ履歴の別経路を設計する） |
| S4 | 制御 WebSocket が切れている間のツール呼び出しの扱い | 切断中にツール呼び出しを発生させ、再接続後にイベントが再送されるかを見る | 再送される、または再発行できる |
| S5 | ACA の WebSocket が 0% 後も維持され、readiness 失敗で新規のみ止まるか | 旧リビジョンを 0% にし、readiness を失敗させて既存接続と新規接続を観察する | 既存は維持され、新規は到達しない |
| S6 | `terminationGracePeriodSeconds` の上限と、SIGTERM 後の挙動 | 値を段階的に設定してデプロイし、SIGTERM から SIGKILL までの時間を計測する | 設定値どおりに猶予が与えられる |
| S7 | 利用者ネットワークから WebRTC が通るか | 社内ネットワーク、VPN、モバイル回線から接続し、必要なポート・プロトコルを確認する | 想定する利用者環境で接続できる |
| S8 | ACA ingress の WebSocket アイドルタイムアウト | 無通信の WebSocket を維持し、切断までの時間を計測する。keepalive の間隔を決める | keepalive で維持できる |
| S9 | 履歴投入でどこまで文脈を復元できるか | 10〜50 ターンの会話を再投入し、続きの会話の品質を評価する | 続きの会話が自然に成立する |
| S10 | スケールインで会話中のレプリカが選ばれるか、WebSocket が HTTP スケールルールにどう数えられるか | 負荷を変化させ、スケールインの対象と接続への影響を観察する | **一部実測:** KEDA cron による実際の2→1で、会話中の BFF / BE が停止対象となり、全5パターンの会話継続を確認した。HTTP スケールルールでの WebSocket の数え方は未検証。 |
| S11 | データチャネルから利用者がクライアントイベントを送れるか（P3 のみ） | ブラウザーから `conversation.item.create` と `response.create` を送り、応答を確認する | **実測:** このリソースではモデルへ届かない。WebRTC のテキスト入力とデータチャネル経由の履歴注入を無効にし、P3a は instructions、P3b / P4 は sideband で履歴を復元する。 |
| S12 | Private Endpoint など、ネットワーク制約の下での WebRTC | 要件がある場合のみ実施 | 要件を満たす |

### 実装と Azure 検証の結果

C# サンプルは [`dotnet/README.md`](../dotnet/README.md) に記載する。P1、P2、P3a、P3b、P4 の各パターン、ファイル／Table ストア、管理 API、`zdd-ctl` リリースコントローラー、単体テスト、Playwright E2E を含む。

- **単体テスト:** `dotnet test dotnet/tests/Zdd.Tests` は 30 件が成功した。停止通知の重複防止も含む。
- **ローカル実 Voice Live E2E:** 5 パターンの音声応答、履歴復元、P1 / P2 / P3a / P3b / P4 の通話移行を確認した。`dotnet test dotnet/tests/Zdd.E2E` は 8 件のローカルパターンテストと、Azure 設定がない場合にスキップする 2 件のリリーステストを検出する。
- **Azure migrate リリース:** Japan East の環境で、P1 / P2 / P3a / P3b / P4 のセッションを開いたまま BE と BFF を順に更新した。新リビジョンが Healthy になった後にトラフィックを移し、旧リビジョンの依存セッションが 0 になってから停止した。各パターンは移行後も接続状態を保ち、追加の会話に応答し、WebSocket の再接続カウンターは 0 だった。P3a は BE のリビジョンに依存しないため、BE drain 時に通話を移行しなかった。
- **Azure wait リリース:** P2 の会話中に BFF の新リビジョンへトラフィックを移した。セッションが続いている間は旧リビジョンを稼働させ、ユーザーが会話を終了した後に旧リビジョンを停止した。
- **Azure 実スケールイン:** 同一リビジョンの BFF / BE をそれぞれ2→1へ縮退させ、全5パターン18会話と、別の P1 / P2 の音声5会話で継続を確認した。会話 ID を維持し、再接続カウンターは0だった。検証後は2レプリカ固定と元の期限設定へ戻した。[実測報告](voicelive-scale-in-results.md)に、音声欠落を保証しない測定限界と連続ツール呼び出しの未解決競合も記載する。
- **ネットワーク:** Storage Account の Public Network Access が無効に固定されていた。Table Private Endpoint、Private DNS、VNet 統合 ACA Environment を追加して、アプリから Table Storage に接続した。WebRTC の利用者ネットワーク別テスト、制御 WebSocket 切断後の継続（S2）、制御チャンネルの履歴／ツールイベント再送（S3 / S4）、SIGKILL 時間（S6）は未検証。
- **FE:** 実装は ASP.NET Core 静的ホストと JavaScript のブラウザー処理であり、Blazor WebAssembly ではない。FE は ACA Single revision、BFF / BE は Multiple revisions で構成した。

## 10. 未決事項

| # | 事項 | 選択肢 | 影響 |
| --- | --- | --- | --- |
| Q1 | FE の種別 | Blazor WebAssembly（前提）/ Blazor Server / その他 | Blazor Server の場合、FE も WebSocket を持つため、FE の Multiple 化と drain が必要になる。 |
| Q2 | Voice Live の接続形態 | モデル直接 / Foundry Agent | 履歴の復元方式（アプリ管理 / 会話 ID）、ツールの実行場所が変わる。 |
| Q3 | BE が Voice Live 接続を保持する必要があるか | はい（P1）/ いいえ（P2） | 長寿命接続の層数と、実装量が変わる。 |
| Q4 | 同時会話数のピークとリリース頻度 | 数値 | 容量（旧新 2 倍）、ロールオーバーのレート、重なるリビジョン数が決まる。 |
| Q5 | データ所在・プレビュー提供・UDP 到達の要件 | 要件の有無 | WebRTC（P3 / P4）の採否が決まる。 |
| Q6 | 会話ストアの選択 | Cosmos DB / Blob + ETag / Redis | 条件付き書き込み、遅延、運用コストが変わる。 |
| Q7 | 許容する中断時間 | 例: 500 ms 以内 | R2 の設計目標とクライアントのバッファ量が決まる。 |

## 11. 参考資料

- [Voice Live API の使い方](https://learn.microsoft.com/azure/ai-services/speech-service/voice-live-how-to)
- [Voice Live API with WebRTC](https://learn.microsoft.com/azure/ai-services/speech-service/voice-live-webrtc)
- [Voice Live 2026-07-15 API リファレンス](https://learn.microsoft.com/azure/ai-services/speech-service/voice-live-api-reference-2026-07-15)
- [Azure Speech のクォータと制限（Voice Live）](https://learn.microsoft.com/azure/ai-services/speech-service/speech-services-quotas-and-limits#voice-live-quotas-and-limits-per-resource)
- [音声エージェントの構築（会話への再接続）](https://learn.microsoft.com/azure/ai-services/speech-service/how-to-voice-agent-integration#reconnect-to-a-previous-agent-conversation)
- [GPT Realtime API via WebRTC（sideband と `call_id`）](https://learn.microsoft.com/azure/foundry/openai/how-to/realtime-audio-webrtc#websocket-sideband-and-observer)
- [GPT-Live（sideband WebSocket の attach）](https://learn.microsoft.com/azure/foundry/openai/how-to/gpt-live#observe-a-session-with-a-sideband-websocket)
- [ACA のリビジョン](https://learn.microsoft.com/azure/container-apps/revisions)
- [ACA のアプリケーションライフサイクル](https://learn.microsoft.com/azure/container-apps/application-lifecycle-management)
- [ACA のトラフィック分割](https://learn.microsoft.com/azure/container-apps/traffic-splitting)
- [ACA のアプリ間通信（ラベル FQDN）](https://learn.microsoft.com/azure/container-apps/connect-apps)
- [ACA のセッションアフィニティ](https://learn.microsoft.com/azure/container-apps/sticky-sessions)
- [ACA の Premium ingress](https://learn.microsoft.com/azure/container-apps/premium-ingress)
