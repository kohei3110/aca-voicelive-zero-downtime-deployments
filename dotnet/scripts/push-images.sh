#!/usr/bin/env bash
# FE / BFF / BE のコンテナーイメージをビルドしてプライベート GHCR へ push する（Docker は不要）。
#   GHCR_USERNAME=<user> GH_CONFIG_DIR=<isolated-gh-config> ./scripts/push-images.sh <tag> [Fe Bff Be]
set -euo pipefail
cd "$(dirname "$0")/.."

TAG="${1:?イメージのタグを指定してください}"
shift || true
APPS=("$@")
[[ ${#APPS[@]} -eq 0 ]] && APPS=(Fe Bff Be)
GHCR_USERNAME="${GHCR_USERNAME:?GHCR ユーザー名を指定してください}"
GHCR_IMAGE_NAMESPACE="${GHCR_IMAGE_NAMESPACE:-$GHCR_USERNAME}"
GHCR_PUSH_TOKEN="${GHCR_PUSH_TOKEN:-}"
if [[ -z "$GHCR_PUSH_TOKEN" ]]; then
  : "${GH_CONFIG_DIR:?GH_CONFIG_DIR を分離された write:packages 認証に設定してください}"
  GHCR_PUSH_TOKEN="$(env -u GH_TOKEN GH_CONFIG_DIR="$GH_CONFIG_DIR" gh auth token --user "$GHCR_USERNAME")"
fi

export SDK_CONTAINER_REGISTRY_UNAME="$GHCR_USERNAME"
export SDK_CONTAINER_REGISTRY_PWORD="$GHCR_PUSH_TOKEN"

for app in "${APPS[@]}"; do
  case "$app" in
    Fe) image_name=fe ;;
    Bff) image_name=bff ;;
    Be) image_name=be ;;
    *) echo "未対応のアプリ名です: $app" >&2; exit 1 ;;
  esac
  echo "==> $app → ghcr.io/$GHCR_IMAGE_NAMESPACE/zdd-$image_name (tag $TAG)"
  dotnet publish "src/Zdd.$app" -c Release -r linux-x64 --self-contained false /t:PublishContainer \
    -p:ContainerRegistry=ghcr.io -p:ContainerRepository="$GHCR_IMAGE_NAMESPACE/zdd-$image_name" \
    -p:ContainerImageTag="$TAG" -p:ContainerRuntimeIdentifier=linux-x64
done
