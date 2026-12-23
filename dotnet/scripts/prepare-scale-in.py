#!/usr/bin/env python3
"""Generate protected, reviewable ARM input for the existing scale-in demo apps."""

import argparse
import copy
import datetime as dt
import json
import os
from pathlib import Path
import subprocess


def az(*args):
    return json.loads(subprocess.check_output(["az", *args, "-o", "json"], text=True))


def write_json(path, value):
    path.parent.mkdir(parents=True, exist_ok=True)
    fd = os.open(path, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
    os.fchmod(fd, 0o600)
    with os.fdopen(fd, "w") as stream:
        json.dump(value, stream, indent=2)


def omit_nulls(value):
    if isinstance(value, dict):
        return {k: omit_nulls(v) for k, v in value.items() if v is not None}
    if isinstance(value, list):
        return [omit_nulls(v) for v in value]
    return value


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--resource-group", required=True)
    parser.add_argument("--tag", required=True)
    parser.add_argument("--suffix", required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--fixed", action="store_true")
    parser.add_argument("--session-max-seconds", type=int, default=3600)
    parser.add_argument("--rollover-lead-seconds", type=int, default=300)
    parser.add_argument("--bff-end-minutes", type=int, default=12)
    parser.add_argument("--be-end-minutes", type=int, default=18)
    args = parser.parse_args()
    if not 0 < args.rollover_lead_seconds < args.session_max_seconds:
        parser.error("Require 0 < rollover-lead-seconds < session-max-seconds")
    secret_env = {
        "token-signing-key": "TOKEN_SIGNING_KEY",
        "demo-token": "DEMO_TOKEN",
        "internal-key": "INTERNAL_KEY",
        "admin-key": "ADMIN_KEY",
    }
    secret_names = set(secret_env) | {"ghcr-token"}
    pull_token_path = Path(__file__).resolve().parents[1] / ".azure" / "ghcr-pull-token"
    pull_token = pull_token_path.read_text(encoding="utf-8").rstrip("\n")
    if not pull_token or "\n" in pull_token or "\r" in pull_token:
        raise ValueError("GHCR pull token file must contain one non-empty token line")
    template = {
        "$schema": "https://schema.management.azure.com/schemas/2019-04-01/deploymentTemplate.json#",
        "contentVersion": "1.0.0.0",
        "parameters": {name: {"type": "secureString"} for name in secret_names},
        "resources": [],
    }
    summary = {}
    now = dt.datetime.now(dt.timezone.utc)
    for app in ("bff", "be"):
        live = az("containerapp", "show", "-g", args.resource_group, "-n", app)
        properties = live["properties"]
        config = copy.deepcopy(properties["configuration"])
        config["ingress"].pop("fqdn", None)
        config["ingress"].pop("targetPortHttpScheme", None)
        config.pop("targetLabel", None)
        for registry in config["registries"]:
            for key in ("username", "passwordSecretRef"):
                if not registry.get(key):
                    registry.pop(key, None)
        for secret in config["secrets"]:
            name = secret["name"]
            if name not in secret_names:
                raise ValueError(f"Unrecognized secret {name}: refusing to overwrite configuration")
            secret["value"] = f"[parameters('{name}')]"
        revision = copy.deepcopy(properties["template"])
        revision["revisionSuffix"] = args.suffix
        scale = revision["scale"]
        scale.update(minReplicas=2 if args.fixed else 1, maxReplicas=2, rules=[])
        end = now + dt.timedelta(minutes=getattr(args, f"{app}_end_minutes"))
        if not args.fixed:
            scale["rules"] = [{
                "name": "scalein-demo",
                "custom": {
                    "type": "cron",
                    "metadata": {
                        "timezone": "Etc/UTC",
                        "start": "0 0 * * *",
                        "end": f"{end.minute} {end.hour} * * *",
                        "desiredReplicas": "2",
                    },
                },
            }]
        for container in revision["containers"]:
            if container["name"] != app:
                raise ValueError("Unexpected container: refusing to change this app")
            repository, separator, _ = container["image"].rpartition(":")
            if not separator:
                raise ValueError(f"Image reference has no tag: {container['image']}")
            container["image"] = f"{repository}:{args.tag}"
            container.pop("imageType", None)
            container["resources"].pop("ephemeralStorage", None)
            values = {
                "APP_VERSION": args.tag,
                "SESSION_MAX_SECONDS": str(args.session_max_seconds),
                "ROLLOVER_LEAD_SECONDS": str(args.rollover_lead_seconds),
            }
            for entry in container["env"]:
                if entry.get("secretRef"):
                    entry.pop("value", None)
                if entry["name"] in values:
                    entry["value"] = values.pop(entry["name"])
                    entry.pop("secretRef", None)
            container["env"].extend({"name": k, "value": v} for k, v in values.items())
        resource = {
            "type": "Microsoft.App/containerApps",
            "apiVersion": "2025-01-01",
            "name": app,
            "location": live["location"],
            "identity": {
                "type": live["identity"]["type"],
                "userAssignedIdentities": {key: {} for key in live["identity"]["userAssignedIdentities"]},
            },
            "properties": {
                "managedEnvironmentId": properties["managedEnvironmentId"],
                "configuration": config,
                "template": revision,
            },
        }
        if properties.get("workloadProfileName"):
            resource["properties"]["workloadProfileName"] = properties["workloadProfileName"]
        template["resources"].append(omit_nulls(resource))
        summary[app] = {
            "revision": f"{app}--{args.suffix}",
            "scaleInAfter": None if args.fixed else end.replace(second=0, microsecond=0).isoformat(),
            "previousTraffic": config["ingress"]["traffic"],
            "scale": scale,
        }
    secret_values = {name: os.environ[env] for name, env in secret_env.items()}
    secret_values["ghcr-token"] = pull_token
    params = {
        "$schema": "https://schema.management.azure.com/schemas/2019-04-01/deploymentParameters.json#",
        "contentVersion": "1.0.0.0",
        "parameters": {name: {"value": secret_values[name]} for name in secret_names},
    }
    write_json(args.output / "template.json", template)
    write_json(args.output / "parameters.json", params)
    write_json(args.output / "summary.json", summary)
    print(json.dumps(summary, indent=2))


if __name__ == "__main__":
    main()
