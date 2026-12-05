# ACA + Voice Live 無停止リリース検証

## 構成と対象

推奨する基本構成は、BFF と Voice Live 中継 API をそれぞれ ACA の Multiple リビジョンモードで運用し、会話状態を外部化する方式。両アプリのリビジョン切替は別操作のため、組み合わせの後方互換性が必要。

アプリケーション側の設計・実装の注意点は [無停止デプロイに向けたアプリケーション実装の注意点](application-zero-downtime.md) を参照。

今回の検証では Japan East の専用リソースグループ `rg-aca-voicelive-poc-japaneast-20261205` に、2 ACA、Blob Storage、AI Services、ACR、Log Analytics とマネージド ID を作成した。組織ポリシーにより Storage のパブリックアクセスが無効化されたため、VNet、Blob Private Endpoint、Private DNS、VNet 統合 ACA 環境も追加した。最初の非 VNet 統合環境とその 2 アプリも残っている。

## 実機で確認したこと

- Voice Live `gpt-realtime-2.1-mini` への実接続で音声チャンクを受信。テキストの会話履歴を Blob に保存し、接続し直した新しい Voice Live セッションへ 2 件を再投入して、以前の発言を回答に利用できた。
- BFF と中継 API の v1 をそれぞれ 100% に固定してから v2 を作成。v2 が Ready になるまで v1 の WebSocket は応答した。
- BFF の `candidate` ラベル URL は v2 に到達し、通常 URL は v1 に到達した。ラベル付き v2 の通常 URL 向けトラフィックは 0% だった。
- 中継 API、BFF の順に通常 URL を v2 へ 100% 切替し、新規接続先を確認。切替中も元の v1 接続はアプリケーションレベルの ping に応答した。
- 両アプリを v1 に切り戻し、新規接続先と元の接続の応答を確認した。
- 再び v2 へ切り替えてから、元の接続先だった中継 API の v1 を非アクティブ化すると接続は切断された。同じ会話 ID で明示的に再接続すると v2 が 2 件の履歴を復元し、以前の発言を回答に利用できた。
- 別の会話で BFF の v1 を停止した場合も接続が切断され、同じ会話 ID で v2 へ接続し直して 2 件の履歴を復元できた。両 v1 は停止試験後に再有効化した。

### 追加の音声・再接続・負荷・OOM 試験

- 音声入力は mono 24 kHz PCM16 の合成 WAV を送信し、Voice Live が `My synthetic test word is cobalt remember it.` と文字起こしした。応答音声 16 チャンク、355,200 bytes（7.4 秒）を受信して WAV に保存し、`afplay` が正常終了した。
- 今回のモデル直接接続、API `2025-10-01`、`azure-speech` の組み合わせでは `turn_detection: null` がエラーとなり、`azure_semantic_vad` を使用した。単発音声を送る検証 API では 700 ms の無音を末尾に付け、VAD のターン確定後に明示的に応答を生成するよう修正した。
- 再接続プローブで relay v2、front v2 をそれぞれ切断し、v6 へ再接続。指数バックオフ付きプローブが同一会話 ID の履歴 2 件を復元し、以前の合成語 `cobalt` を回答した。
- 音声ラウンドトリップを 1、2、4 並列で実施し、全 7 要求が成功。バッチ所要時間はそれぞれ 5.72 秒、7.01 秒、7.11 秒。全応答で入力文字起こしと音声出力を確認した。
- ACA の分離 Job に 0.5 GiB のメモリ上限を設定し、768 MiB を確保する試験を実施。ログは 496 MiB 確保まで記録し、その後 exit code 137 で終了、Job は `Failed` となった。メモリ制限による強制終了と整合するが、`OOMKilled` の明示的な記録は取得していない。実アプリの OOM 閾値ではない。
- 負荷試験中、front と relay は各 1 レプリカで ready、コンテナ再起動数 0。分単位の Azure Monitor サンプルでは working set は front 約 140–147 MiB、relay 約 140–155 MiB。短時間の負荷ピークを完全に捕捉した保証はなく、この試験でスケールアウトは発生しなかった。

これらは少数の合成データと短時間の試験であり、すべての接続の維持や本番負荷での無停止を保証するものではない。v1/v2 は同じコンテナイメージ、v3〜v6 は音声機能の検証と修正を含むイメージで作成した。

現在は両アプリとも v6 が通常トラフィック 100%、v2 は 0% でロールバック用に有効保持。front の `candidate` ラベルも v2 を指す。v1 と中間検証版 v3〜v5 は非アクティブ化した。各アプリで v2 と v6 の `minReplicas: 1` が稼働するため、計 4 レプリカ相当の最低容量を維持する。

## 運用上の注意

- 0% は新規トラフィックの切替であり、既存接続の移動や終了を意味しない。旧リビジョンを 0% のまま維持し、旧版ごとの接続数・経過時間・異常率を監視してから停止する。スケールインや障害による切断もあるので再接続が必要。
- 再接続は既存セッションの移行ではなく、新しい Voice Live セッションの作成と履歴の再投入。サンプルは応答完了したテキストのみを保存し、途中の音声、未完了ターン、ツール実行、重複送信や並行更新を扱わない。試験クライアントには bounded retry を実装したが、本番クライアントの再接続・重複排除設計は別途必要。
- `minReplicas: 1` は各アクティブリビジョンの最低数であり、旧版のスケール数に相当する処理容量を保証しない。今回の最大 4 並列は短い合成音声による単一レプリカ試験で、スケールアウトや実アプリの OOM は検証していない。0.5 GiB の隔離 ACA Job で exit 137 を観測したが、`OOMKilled` は確認していない。
- ラベル URL はアクセス制御ではない。社内限定確認には認証・認可やネットワーク制御を別途設ける。`candidate` ラベルと通常 URL のトラフィック分割は独立している。
- 既定の終了猶予は 30 秒で設定可能だが、長い会話を確実に完了させる仕組みではない。停止時の drain と明示的な再接続を設計する。
- 旧版の保持時間は一律の推奨値ではなく、最大会話時間、監視期間、コスト、切り戻し要件から決める。旧版・新版が同時稼働する間は容量と料金が増える。
- 今回は BFF の認証を共有テストトークンに簡略化し、中継 API は内部 ingress に依存している。本番用のユーザー別認可、会話 ID の所有権確認、暗号化、保存期間管理、監査・機密情報保護は別途必要。
- BFF と中継 API の切替は原子的ではない。互換性のある中継 API を先に展開し、BFF を切替後、各旧版の会話終了を確認する。切り戻し時の組み合わせも事前に試験する。

## 自動化と導入順

1. 会話状態の永続化と互換性、接続数の可視化、クライアントの指数バックオフ付き再接続・重複防止を実装する。
2. CI/CD でイメージをビルドし、旧版の通常 URL 向けトラフィックを固定、新版を 0% で展開、Ready とラベル URL の疎通を検証する。ラベル URL の利用は別途認可する。
3. レプリカ・メモリ余力とエラー率を確認しながら中継 API、BFF を段階的に移行する。各段階で監視し、閾値超過時は旧版に切り戻す。
4. 旧版の接続がなくなり、保持期間とロールバック条件を満たした後に非アクティブ化する。無期限に待たず、期限時の通知・再接続方針を定める。

GitHub Actions の実行、監視ゲート、期限ベースの drain、自動ロールバックおよび本番負荷試験は未実装・未検証。Deployment Labels モードや外部ゲートウェイでの Blue/Green も今回の対象外。

## サンプル

- `app.py`: 検証専用の BFF・中継 API。
- `infra/main.bicep`, `infra/resources.bicep`: 基盤、`infra/private-network.bicep`: Private Endpoint と VNet 統合環境、`infra/apps.bicep`: ACA。
- `tests/live_probe.py`: 合成会話、音声チャンク、明示的再接続と履歴復元。
- `tests/live_audio_probe.py`: 合成 WAV を送り、文字起こし・音声応答を確認して WAV を保存・再生する。
- `tests/auto_reconnect_probe.py`: 専用 PoC のリビジョンを切り替えて停止し、bounded retry と履歴復元を確認する。
- `tests/load_probe.py`: 実 Voice Live への 1/2/4 並列の音声負荷試験。
- `tests/oom_worker.py`, `infra/oom-job.bicep`: 分離 ACA Job でのメモリ上限試験。実アプリの停止試験ではない。
- `tests/revision_probe.py`: 専用 PoC のトラフィック変更・ラベル・切戻し・旧リビジョン停止を実行する。既存環境の状態を変更し、v1/v2 という名前を使うため、本番や既存リビジョンには実行しない。
- `tests/front_drain_probe.py`: 専用 PoC で BFF の旧リビジョン停止と再接続を検証する。トラフィックとリビジョン状態を変更する。

テストトークンはソースに含めず、アクセス制限した ARM パラメータファイルの `parameters.testToken.value` に保存する。実行例:

```bash
python3 tests/live_probe.py --url 'https://<front-fqdn>' --token-file '<protected-parameters.json>'
```

検証環境は削除していない。Container Apps の常時稼働レプリカ、ACR、ログ、Private Endpoint、Azure 管理のロードバランサー・Public IP などに継続課金が発生する。

参考: [ACA リビジョン](https://learn.microsoft.com/azure/container-apps/revisions)、[カスタム VNet](https://learn.microsoft.com/azure/container-apps/custom-virtual-networks)、[Voice Live](https://learn.microsoft.com/azure/ai-services/speech-service/voice-live)。
