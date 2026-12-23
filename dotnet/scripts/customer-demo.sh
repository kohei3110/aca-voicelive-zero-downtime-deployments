#!/usr/bin/env bash
set -euo pipefail
umask 077
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
MODE="${1:---help}"
case "$MODE" in
  --help|help)
    cat <<'HELP'
Usage: bash dotnet/scripts/customer-demo.sh [preflight|run|check]
  preflight  Read the explicitly selected Azure account and app topology only.
  run        Open real Voice Live calls and a meeting dashboard; never change Azure.
  check      Run offline evidence/audio/dashboard checks; never call Azure/Voice Live.

run/preflight require AZURE_CONFIG_DIR, ZDD_SUBSCRIPTION_ID, ZDD_RG,
ZDD_FE_URL, ZDD_BFF_URL. run also requires ZDD_DEMO_TOKEN and ZDD_ADMIN_KEY.
run uses installed Chrome, a real microphone for one P3b call, and a WAV for
the other calls. ZDD_DEMO_MINUTES defaults to 35 (1..45).
Prepare scheduled 2-to-1 revisions separately; see docs/customer-scale-in-demo.md.
HELP
    exit 0 ;;
  check)
    exec dotnet test "$ROOT/tests/Zdd.E2E" \
      --filter 'FullyQualifiedName~CustomerDemoStateTests|FullyQualifiedName~CustomerDemoDashboardTests' ;;
  preflight|run) ;;
  *) printf 'Unknown mode: %s\n' "$MODE" >&2; exit 2 ;;
esac
: "${AZURE_CONFIG_DIR:?AZURE_CONFIG_DIR is required}"
: "${ZDD_SUBSCRIPTION_ID:?ZDD_SUBSCRIPTION_ID is required}"
: "${ZDD_RG:?ZDD_RG is required}"
: "${ZDD_FE_URL:?ZDD_FE_URL is required}"
: "${ZDD_BFF_URL:?ZDD_BFF_URL is required}"
[[ -d "$AZURE_CONFIG_DIR" ]] || { printf 'AZURE_CONFIG_DIR does not exist\n' >&2; exit 2; }
actual="$(az account show --query id -o tsv)"
[[ "$actual" == "$ZDD_SUBSCRIPTION_ID" ]] || { printf 'Azure subscription mismatch; stopping\n' >&2; exit 2; }
for app in bff be; do
  az containerapp show --subscription "$ZDD_SUBSCRIPTION_ID" -g "$ZDD_RG" -n "$app" \
    --query '{app:name,mode:properties.configuration.activeRevisionsMode,traffic:properties.configuration.ingress.traffic}' -o json
done
[[ "$MODE" == run ]] || exit 0
: "${ZDD_DEMO_TOKEN:?ZDD_DEMO_TOKEN is required}"
: "${ZDD_ADMIN_KEY:?ZDD_ADMIN_KEY is required}"
export ZDD_CUSTOMER_DEMO=1 ZDD_HEADED=0
export ZDD_E2E_WAV="${ZDD_E2E_WAV:-$ROOT/tests/Zdd.E2E/assets/ask-color-ja.wav}"
[[ -f "$ZDD_E2E_WAV" ]] || { printf 'WAV file does not exist\n' >&2; exit 2; }
mkdir -p "$ROOT/.azure"
export ZDD_EVIDENCE_DIR
ZDD_EVIDENCE_DIR="$(mktemp -d "$ROOT/.azure/customer-demo-$(date -u +%Y%m%dT%H%M%SZ)-XXXXXX")"
printf 'Private evidence directory: %s\n' "$ZDD_EVIDENCE_DIR"
exec dotnet test "$ROOT/tests/Zdd.E2E" \
  --filter 'FullyQualifiedName=Zdd.E2E.CustomerDemoTests.Present_all_patterns_during_same_revision_scale_in' \
  --results-directory "$ZDD_EVIDENCE_DIR" --logger 'trx;LogFileName=customer-demo.trx'
