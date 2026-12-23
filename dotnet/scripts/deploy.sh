#!/usr/bin/env bash
# 初回デプロイ: GHCR へイメージを push → subscription-scope Bicep で Azure リソースを作成。
# 前提: 対象サブスクリプションで az login 済み、GHCR の write:packages CLI 認証、
#       read:packages のみを持つ .azure/ghcr-pull-token、.NET 10 SDK。Docker は不要。
#   RG=rg-voicelive-zdd-japaneast-20261222 SUBSCRIPTION_ID=<id> GH_CONFIG_DIR=<isolated-gh-config> ./scripts/deploy.sh [imageTag]
set -euo pipefail
cd "$(dirname "$0")/.."

RG="${RG:?RG（リソースグループ名）を指定してください}"
SUBSCRIPTION_ID="${SUBSCRIPTION_ID:?対象サブスクリプション ID を指定してください}"
LOCATION="${LOCATION:-japaneast}"
GHCR_USERNAME="${GHCR_USERNAME:?GHCR ユーザー名を指定してください}"
GHCR_IMAGE_NAMESPACE="${GHCR_IMAGE_NAMESPACE:-$GHCR_USERNAME}"
GHCR_PULL_TOKEN_FILE="${GHCR_PULL_TOKEN_FILE:-.azure/ghcr-pull-token}"
GHCR_PULL_TOKEN="${GHCR_PULL_TOKEN:-}"
if [[ -z "$GHCR_PULL_TOKEN" ]]; then
  [[ -f "$GHCR_PULL_TOKEN_FILE" ]] || {
    echo "GHCR pull token file がありません: $GHCR_PULL_TOKEN_FILE" >&2
    exit 1
  }
  IFS= read -r GHCR_PULL_TOKEN < "$GHCR_PULL_TOKEN_FILE" || true
fi
[[ -n "$GHCR_PULL_TOKEN" ]] || {
  echo "GHCR pull token が空です。" >&2
  exit 1
}
export GHCR_USERNAME GHCR_IMAGE_NAMESPACE GHCR_PULL_TOKEN
ACTIVE_SUBSCRIPTION="$(az account show --query id -o tsv)"
if [[ "$ACTIVE_SUBSCRIPTION" != "$SUBSCRIPTION_ID" ]]; then
  echo "選択中の Azure サブスクリプションが指定値と一致しません。" >&2
  exit 1
fi
TAG="${1:-v1}"
OPERATOR_ID="${OPERATOR_PRINCIPAL_ID:-$(az ad signed-in-user show --query id -o tsv)}"
SECRETS_FILE=".azure/alternate-environment.secrets.env"
PARAMETERS_FILE=".azure/alternate-environment.parameters.json"

mkdir -p .azure
umask 077
if [[ ! -f "$SECRETS_FILE" ]]; then
  {
    echo "TOKEN_SIGNING_KEY=$(openssl rand -hex 32)"
    echo "DEMO_TOKEN=$(openssl rand -hex 16)"
    echo "INTERNAL_KEY=$(openssl rand -hex 24)"
    echo "ADMIN_KEY=$(openssl rand -hex 24)"
  } > "$SECRETS_FILE"
fi
chmod 600 "$SECRETS_FILE"
# shellcheck disable=SC1090
source "$SECRETS_FILE"
export TOKEN_SIGNING_KEY DEMO_TOKEN INTERNAL_KEY ADMIN_KEY

export RG LOCATION OPERATOR_ID TAG
python3 - "$PARAMETERS_FILE" <<'PY'
import json
import os
import sys
from pathlib import Path

values = {
    "resourceGroupName": os.environ["RG"],
    "location": os.environ["LOCATION"],
    "operatorPrincipalId": os.environ["OPERATOR_ID"],
    "ghcrImageNamespace": os.environ["GHCR_IMAGE_NAMESPACE"],
    "ghcrUsername": os.environ["GHCR_USERNAME"],
    "ghcrToken": os.environ["GHCR_PULL_TOKEN"],
    "imageTag": os.environ["TAG"],
    "initialRevisionSuffix": os.environ["TAG"],
    "tokenSigningKey": os.environ["TOKEN_SIGNING_KEY"],
    "demoToken": os.environ["DEMO_TOKEN"],
    "internalKey": os.environ["INTERNAL_KEY"],
    "adminKey": os.environ["ADMIN_KEY"],
}
path = Path(sys.argv[1])
path.write_text(json.dumps({key: {"value": value} for key, value in values.items()}))
path.chmod(0o600)
PY
unset GHCR_PULL_TOKEN

if [[ "${PREPARE_ONLY:-0}" == "1" ]]; then
  echo "Deployment parameters prepared in $PARAMETERS_FILE; no resources or images were created."
  exit 0
fi

trap 'rm -f -- "$PARAMETERS_FILE"' EXIT

GHCR_PUSH_TOKEN="${GHCR_PUSH_TOKEN:-}"
if [[ -z "$GHCR_PUSH_TOKEN" ]]; then
  : "${GH_CONFIG_DIR:?GH_CONFIG_DIR を分離された write:packages 認証に設定してください}"
  GHCR_PUSH_TOKEN="$(env -u GH_TOKEN GH_CONFIG_DIR="$GH_CONFIG_DIR" gh auth token --user "$GHCR_USERNAME")"
fi

echo "==> build and push images (ghcr.io/$GHCR_IMAGE_NAMESPACE, tag $TAG)"
export SDK_CONTAINER_REGISTRY_UNAME="$GHCR_USERNAME"
export SDK_CONTAINER_REGISTRY_PWORD="$GHCR_PUSH_TOKEN"
for app in Fe Bff Be; do
  case "$app" in
    Fe) image_name=fe ;;
    Bff) image_name=bff ;;
    Be) image_name=be ;;
  esac
  dotnet publish "src/Zdd.$app" -c Release -r linux-x64 --self-contained false /t:PublishContainer \
    -p:ContainerRegistry=ghcr.io -p:ContainerRepository="$GHCR_IMAGE_NAMESPACE/zdd-$image_name" \
    -p:ContainerImageTag="$TAG" -p:ContainerRuntimeIdentifier=linux-x64
done

echo "==> create resource group, foundation and Container Apps"
az deployment sub create --subscription "$SUBSCRIPTION_ID" --location "$LOCATION" \
  --name "voicelive-zdd-${TAG}" --template-file infra/deployment.bicep \
  --parameters "@$PARAMETERS_FILE" \
  --query "properties.outputs" -o json
