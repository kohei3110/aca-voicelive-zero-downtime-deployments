"""Operate only the isolated Azure feature demo using a protected settings file."""

import argparse
import asyncio
import json
import os
import subprocess
import time
import uuid
from collections import Counter
from datetime import datetime, timezone
from pathlib import Path

from aiohttp import ClientSession, ClientTimeout
from azure.appconfiguration import AzureAppConfigurationClient, ConfigurationSetting
from azure.identity import AzureCliCredential

from feature_demo import APP_FAILURE, SUMMARY_FAILURE, SUMMARY_FLAG

CONTENT_TYPE = "application/vnd.microsoft.appconfig.ff+json;charset=utf-8"


def azure(settings, *arguments):
    command = ["az", *arguments, "--subscription", settings["subscription"], "--only-show-errors", "-o", "json"]
    result = subprocess.run(
        command, check=False, capture_output=True, text=True,
        env={**os.environ, "AZURE_DEFAULTS_GROUP": ""},
    )
    if result.returncode:
        raise RuntimeError(f"Azure operation failed: {result.stderr.strip()}")
    return json.loads(result.stdout) if result.stdout.strip() else None


def read_settings(path):
    path = Path(path)
    if path.stat().st_mode & 0o077:
        raise ValueError("The settings file contains a token; restrict permissions with chmod 600")
    settings = json.loads(path.read_text(encoding="utf-8"))
    if settings.get("demo_kind") != "appconfig-feature-demo":
        raise ValueError("Not an isolated feature-demo settings file")
    required = (
        "subscription", "resource_group", "front_name", "app_config_name",
        "app_config_endpoint", "front_url", "candidate_url", "baseline_revision",
        "candidate_revision", "test_token",
    )
    for key in required:
        if not settings.get(key):
            raise ValueError(f"Missing deployment setting: {key}")
    for key in ("baseline_revision", "candidate_revision"):
        if not settings[key].startswith(f'{settings["front_name"]}--'):
            raise ValueError("Revision is not part of the dedicated demo front")
    return settings


def check_demo_tags(settings, require_front=True):
    resources = [("appconfig", "show", "--name", settings["app_config_name"])]
    if require_front:
        resources.append(("containerapp", "show", "--name", settings["front_name"]))
    for arguments in resources:
        purpose = azure(
            settings, *arguments, "--resource-group", settings["resource_group"],
            "--query", "tags.purpose",
        )
        if purpose != "appconfig-feature-demo":
            raise ValueError("Refusing to mutate a resource without the appconfig-feature-demo purpose tag")


def set_flag(settings, name, enabled, audience=None):
    value = {"id": name, "enabled": enabled, "conditions": {"client_filters": []}}
    if audience in ("pilot", "all"):
        value["conditions"]["client_filters"] = [{
            "name": "Microsoft.Targeting",
            "parameters": {"Audience": {
                "Users": ["tenant-a"] if audience == "pilot" else [],
                "Groups": [],
                "DefaultRolloutPercentage": 100 if audience == "all" else 0,
            }},
        }]
    # Azure CLI rejects tenant and subscription together; the subscription selects its tenant.
    with AzureCliCredential(subscription=settings["subscription"], process_timeout=30) as credential:
        with AzureAppConfigurationClient(settings["app_config_endpoint"], credential) as client:
            client.set_configuration_setting(ConfigurationSetting(
                key=f".appconfig.featureflag/{name}", label="demo",
                content_type=CONTENT_TYPE, value=json.dumps(value),
            ))
    return time.monotonic()


def set_audience(settings, audience):
    return set_flag(settings, SUMMARY_FLAG, audience != "off", audience)


def set_traffic(settings, percentage):
    if not 0 <= percentage <= 100:
        raise ValueError("Candidate traffic must be between 0 and 100")
    azure(
        settings, "containerapp", "ingress", "traffic", "set",
        "--name", settings["front_name"], "--resource-group", settings["resource_group"],
        "--revision-weight",
        f'{settings["baseline_revision"]}={100 - percentage}',
        f'{settings["candidate_revision"]}={percentage}',
        "--query", "[].{revision:revisionName,weight:weight}",
    )
    traffic = azure(
        settings, "containerapp", "show", "--name", settings["front_name"],
        "--resource-group", settings["resource_group"], "--query", "properties.configuration.ingress.traffic",
    )
    actual = {rule["revisionName"]: rule["weight"] for rule in traffic}
    if actual.get(settings["candidate_revision"], 0) != percentage:
        raise RuntimeError(f"Azure did not apply the requested candidate weight: {traffic}")
    return traffic


async def request_json(http, settings, path, *, method="GET", expected=200, candidate=False):
    base = settings["candidate_url"] if candidate else settings["front_url"]
    async with http.request(method, f'{base.rstrip("/")}{path}') as response:
        result = await response.json()
        if response.status != expected:
            raise RuntimeError(f"Unexpected HTTP {response.status} for {path}: {result}")
        return result


async def wait_state(http, settings, predicate, *, tenant="tenant-a", candidate=False, timeout=120):
    deadline = time.monotonic() + timeout
    last = None
    while time.monotonic() < deadline:
        last = await request_json(http, settings, f"/api/demo/state/{tenant}", candidate=candidate)
        if predicate(last):
            return last
        await asyncio.sleep(1)
    raise TimeoutError(f"Feature/revision did not converge within {timeout}s: {last}")


async def voice_connect(http, settings, session_id):
    ws = await http.ws_connect(
        f'{settings["front_url"].rstrip("/")}/api/demo/ws/tenant-a/{session_id}',
        heartbeat=20,
    )
    front = await ws.receive_json(timeout=90)
    relay = await ws.receive_json(timeout=90)
    if front.get("type") != "front.ready" or relay.get("type") != "relay.ready":
        await ws.close()
        raise RuntimeError(f"Unexpected voice connection: {front}, {relay}")
    return ws, front, relay


async def say(ws, text):
    await ws.send_json({"type": "say", "text": text})
    result = await ws.receive_json(timeout=120)
    if result.get("type") != "response" or not result.get("text") or result.get("audio_chunks", 0) < 1:
        raise RuntimeError(f"Voice Live did not return a real response: {result}")
    return result


async def verify(settings):
    async with ClientSession(
        headers={"Authorization": f'Bearer {settings["test_token"]}'},
        timeout=ClientTimeout(total=150),
    ) as http:
        results = {
            tenant: await request_json(http, settings, f"/api/demo/state/{tenant}")
            for tenant in ("tenant-a", "tenant-b", "tenant-c")
        }
        if results["tenant-c"]["summary_available"]:
            raise RuntimeError("Tenant C must never gain the paid entitlement")
        async with http.get(
            f'{settings["front_url"]}/api/demo/state/tenant-a', headers={"Authorization": ""}
        ) as response:
            if response.status != 401:
                raise RuntimeError("Unauthenticated API access was not rejected")
    return results


async def run_scenario(settings):
    results = []
    session_id = str(uuid.uuid4())
    summary_path = f"/api/demo/summary/tenant-a/{session_id}"
    async with ClientSession(
        headers={"Authorization": f'Bearer {settings["test_token"]}'},
        timeout=ClientTimeout(total=150),
    ) as http:
        try:
            await asyncio.to_thread(set_flag, settings, SUMMARY_FAILURE, False)
            await asyncio.to_thread(set_flag, settings, APP_FAILURE, False)
            await asyncio.to_thread(set_audience, settings, "off")
            await asyncio.to_thread(set_traffic, settings, 0)
            await wait_state(http, settings, lambda value: value["release"] == "v1" and not value["summary_flag"])
            await wait_state(
                http, settings,
                lambda value: not value["summary_flag"] and not value["app_failure"] and not value["summary_failure"],
                candidate=True,
            )
            ws, front, _ = await voice_connect(http, settings, session_id)
            try:
                response = await say(ws, "架空の予約についての相談です。予約日を金曜日から土曜日に変更したいです。")
                voice_idle_started = time.monotonic()
                results.append({"step": "baseline_real_conversation", "front": front, "response": response})
                for percentage in (10, 50, 100):
                    rules = await asyncio.to_thread(set_traffic, settings, percentage)
                    if percentage == 100:
                        await wait_state(http, settings, lambda value: value["release"] == "v2")
                    semaphore = asyncio.Semaphore(6)

                    async def sample():
                        async with semaphore:
                            return (await request_json(http, settings, "/api/demo/state/tenant-a"))["release"]

                    observed = Counter(await asyncio.gather(*(sample() for _ in range(24))))
                    await ws.send_json({"type": "ping"})
                    if (await ws.receive_json(timeout=30)).get("type") != "pong":
                        raise RuntimeError("The original voice connection did not remain usable")
                    results.append({
                        "step": "code_rollout", "candidate_percent": percentage,
                        "configured_traffic": rules, "observed_24_requests": dict(observed),
                        "existing_socket_front": front["revision"],
                    })
                while time.monotonic() - voice_idle_started < 45:
                    await asyncio.sleep(5)
                    await ws.send_json({"type": "ping"})
                    if (await ws.receive_json(timeout=30)).get("type") != "pong":
                        raise RuntimeError("The original connection closed while waiting for voice continuity")
                idle_seconds = round(time.monotonic() - voice_idle_started, 3)
                continued = await say(ws, "この接続で会話を続けられることを確認します。短く「接続は継続しています」と回答してください。")
                results.append({
                    "step": "existing_voice_continues_after_rollout",
                    "front_revision": front["revision"], "idle_seconds": idle_seconds,
                    "response": continued,
                })
            finally:
                await ws.close()

            changed = await asyncio.to_thread(set_audience, settings, "pilot")
            await wait_state(http, settings, lambda value: value["summary_available"])
            b = await wait_state(http, settings, lambda value: not value["summary_flag"], tenant="tenant-b")
            summary = await request_json(http, settings, summary_path, method="POST")
            if not summary.get("summary", "").strip():
                raise RuntimeError("Voice Live returned an empty summary")
            await request_json(
                http, settings, f"/api/demo/summary/tenant-b/{session_id}", method="POST", expected=409
            )
            await request_json(
                http, settings, f"/api/demo/summary/tenant-c/{session_id}", method="POST", expected=403
            )
            results.append({
                "step": "pilot", "b_available": b["summary_available"],
                "summary": summary, "seconds_through_summary": round(time.monotonic() - changed, 3),
            })

            changed = await asyncio.to_thread(set_audience, settings, "all")
            await wait_state(http, settings, lambda value: value["summary_available"], tenant="tenant-b")
            c = await wait_state(http, settings, lambda value: value["summary_flag"], tenant="tenant-c")
            if c["summary_available"]:
                raise RuntimeError("Public rollout incorrectly granted tenant C an entitlement")
            await request_json(
                http, settings, f"/api/demo/summary/tenant-c/{session_id}", method="POST", expected=403
            )
            results.append({
                "step": "entitled_public_rollout", "c_flag": c["summary_flag"],
                "c_available": c["summary_available"], "observed_seconds": round(time.monotonic() - changed, 3),
            })

            await asyncio.to_thread(set_flag, settings, SUMMARY_FAILURE, True)
            await wait_state(http, settings, lambda value: value["summary_failure"])
            await request_json(http, settings, summary_path, method="POST", expected=503)
            ws, _, relay = await voice_connect(http, settings, session_id)
            try:
                ordinary = await say(ws, "先ほど相談した変更後の予約日はいつですか。短く回答してください。")
            finally:
                await ws.close()
            results.append({
                "step": "summary_failure_only", "summary_status": 503,
                "normal_conversation": ordinary, "restored_items": relay.get("restored", 0),
            })

            changed = await asyncio.to_thread(set_audience, settings, "off")
            await wait_state(http, settings, lambda value: not value["summary_available"])
            await request_json(http, settings, summary_path, method="POST", expected=409)
            await request_json(http, settings, "/api/demo/probe/tenant-a")
            results.append({
                "step": "feature_rollback", "summary_status": 409, "normal_probe_status": 200,
                "observed_seconds": round(time.monotonic() - changed, 3),
            })

            await asyncio.to_thread(set_flag, settings, SUMMARY_FAILURE, False)
            await asyncio.to_thread(set_flag, settings, APP_FAILURE, True)
            await wait_state(http, settings, lambda value: value["app_failure"])
            await request_json(http, settings, "/api/demo/probe/tenant-a", expected=503)
            await asyncio.to_thread(set_traffic, settings, 0)
            baseline = await wait_state(http, settings, lambda value: value["release"] == "v1")
            await request_json(http, settings, "/api/demo/probe/tenant-a")
            ws, restored_front, _ = await voice_connect(http, settings, session_id)
            try:
                recovered = await say(ws, "切り戻し後の会話の確認です。短く「会話できます」と回答してください。")
            finally:
                await ws.close()
            results.append({
                "step": "revision_rollback", "v2_probe_status": 503, "v1_probe_status": 200,
                "revision": baseline["revision"], "voice_front": restored_front,
                "recovered_conversation": recovered,
            })
        finally:
            await asyncio.to_thread(set_flag, settings, SUMMARY_FAILURE, False)
            await asyncio.to_thread(set_flag, settings, APP_FAILURE, False)
            await asyncio.to_thread(set_audience, settings, "pilot")
            await asyncio.to_thread(set_traffic, settings, 100)
            await wait_state(
                http, settings,
                lambda value: value["release"] == "v2" and value["summary_available"]
                and not value["app_failure"] and not value["summary_failure"],
            )
            await wait_state(http, settings, lambda value: not value["summary_flag"], tenant="tenant-b")
    return {"verified_at": datetime.now(timezone.utc).isoformat(), "steps": results, "final_state": "v2 100%, pilot A, faults off"}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--settings", required=True, help="Protected JSON deployment settings (chmod 600)")
    commands = parser.add_subparsers(dest="command", required=True)
    commands.add_parser("init", help="Initialize all three flags in the new demo store")
    audience = commands.add_parser("audience")
    audience.add_argument("value", choices=("off", "pilot", "all"))
    fault = commands.add_parser("fault")
    fault.add_argument("kind", choices=("summary", "app"))
    fault.add_argument("value", choices=("on", "off"))
    traffic = commands.add_parser("traffic")
    traffic.add_argument("candidate_percent", type=int)
    commands.add_parser("verify", help="Read-only API/authentication verification")
    scenario = commands.add_parser("scenario", help="Mutate only the dedicated demo and exercise the full scenario")
    scenario.add_argument("--confirm-demo-mutations", action="store_true", required=True)
    scenario.add_argument("--output", help="Write the synthetic verification results as JSON")
    args = parser.parse_args()
    settings = read_settings(args.settings)
    if args.command != "verify":
        check_demo_tags(settings, require_front=args.command != "init")
    if args.command == "init":
        set_flag(settings, SUMMARY_FAILURE, False)
        set_flag(settings, APP_FAILURE, False)
        set_audience(settings, "off")
        result = {"initialized": True}
    elif args.command == "audience":
        set_audience(settings, args.value)
        result = {"audience": args.value}
    elif args.command == "fault":
        set_flag(settings, SUMMARY_FAILURE if args.kind == "summary" else APP_FAILURE, args.value == "on")
        result = {"fault": args.kind, "enabled": args.value == "on"}
    elif args.command == "traffic":
        result = set_traffic(settings, args.candidate_percent)
    elif args.command == "verify":
        result = asyncio.run(verify(settings))
    else:
        result = asyncio.run(run_scenario(settings))
        if args.output:
            Path(args.output).write_text(json.dumps(result, ensure_ascii=False, indent=2), encoding="utf-8")
    print(json.dumps(result, ensure_ascii=False, indent=2))


if __name__ == "__main__":
    main()
