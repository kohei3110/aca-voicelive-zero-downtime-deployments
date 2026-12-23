# Voice Live on Azure Container Apps

このリポジトリには、Azure Container Apps（ACA）で Voice Live アプリを更新するための **Python デモ**と **.NET サンプル**があります。どちらも、既存の通話が新しいリビジョンへ自動で移るとは想定せず、会話中の接続を旧版に残してから計画的に退役させる設計を扱います。障害時の音声無欠落や、あらゆる停止要因に対する継続を保証するものではありません。

## どちらから始めるか

- **Python デモ:** BFF と relay、revision drain、段階的な機能公開、Stg → Prod のリリース運用。構成・ローカルテスト・Azure 操作は [Python README](python/README.md) を参照してください。
- **.NET サンプル:** FE → BFF → BE の構成で、Voice Live WebSocket / WebRTC / sideband を含む P1–P4 の接続方式を比較します。[.NET README](dotnet/README.md) に実装、テスト、デプロイ手順があります。

## リポジトリ構成

```text
python/       Python アプリ、Bicep、Dockerfile、テスト
dotnet/       C# の FE / BFF / BE サンプルと独立したインフラ定義
docs/         設計、リリース運用、デモ素材
```

設計背景は [無停止リリース設計](docs/voicelive-zero-downtime-design.md)、アプリ側の注意点は [実装ガイド](application-zero-downtime.md) を参照してください。

## ローカルテスト

Python 3.12、Node.js、.NET 10 SDK を使用します。Python の単体テストとブラウザー画面のテストは Azure に接続しません。

```bash
python3 -m pip install -r python/requirements.txt
python3 -m unittest discover -s python/tests/unit -t python -v
node --test python/tests/browser/test_demo_audio.js

dotnet test dotnet/tests/Zdd.Tests
```

実 Voice Live API を使う E2E テストと Azure 上の運用テストは、各プロジェクトの README を確認し、専用の検証環境で実行してください。
