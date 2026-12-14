"""Verify a digest-pinned front/relay pair before moving ACA traffic."""

import asyncio
import copy
import json
import os
import re
import uuid
from pathlib import Path

from aiohttp import ClientSession, ClientTimeout

from deploy_backend import arm_patch, current_revision
from retire_revision import az


def candidate_template(revision, mode, environment, image, suffix, relay_url=None):
    template = copy.deepcopy(revision["properties"]["template"])
    containers = template["containers"]
    if len(containers) != 1:
        raise ValueError(f"{mode}: expected one application container")
    container = containers[0]
    env = {entry["name"]: entry for entry in container["env"]}
    for key, value in {
        "APP_MODE": mode, "RELEASE_ENVIRONMENT": environment, "FEATURE_DEMO_ENABLED": "true",
    }.items():
        if env.get(key, {}).get("value") != value:
            raise ValueError(f"{mode}: invalid {key} for this deployment target")
    probes = {(p["type"], p.get("httpGet", {}).get("path")) for p in container.get("probes", [])}
    if not {("Startup", "/health"), ("Readiness", "/ready")} <= probes:
        raise ValueError(f"{mode}: startup and readiness probes are required")
    if template["scale"]["minReplicas"] < 1:
        raise ValueError(f"{mode}: at least one warm replica is required")
    if relay_url:
        env["RELAY_URL"]["value"] = relay_url
    container["image"] = image
    template["revisionSuffix"] = suffix
    return template


def revision_url(revision):
    name = revision["name"]
    fqdn = revision["properties"]["fqdn"]
    if not fqdn.startswith(f"{name}.") or not re.fullmatch(r"[a-z0-9.-]+", fqdn):
        raise ValueError(f"{name}: expected an ACA revision-specific FQDN")
    return f"https://{fqdn}"


class Target:
    def __init__(self, mode):
        self.mode = mode
        self.name = os.environ[f"{mode.upper()}_APP"]
        if not self.name:
            raise ValueError(f"{mode}: app name is required")
        self.args = ("--subscription", os.environ["AZURE_SUBSCRIPTION_ID"],
                     "-g", os.environ["RESOURCE_GROUP"], "-n", self.name)

    async def revision(self, name):
        return await az("revision", "show", *self.args, "--revision", name)

    async def serving(self):
        return current_revision(await az("show", *self.args))

    async def serves_from(self, url):
        revisions = await az("revision", "list", *self.args)
        return any(
            revision["properties"]["active"]
            and url == f'https://{revision["properties"].get("fqdn")}'
            for revision in revisions
        )

    async def has_capacity(self, revision, required):
        props = revision["properties"]
        if (
            not props["active"] or props["provisioningState"] != "Provisioned"
            or props["healthState"] != "Healthy" or props["replicas"] < required
        ):
            return False
        replicas = await az("replica", "list", *self.args, "--revision", revision["name"])
        ready = 0
        for replica in replicas:
            containers = replica["properties"]["containers"]
            if containers and all(c.get("started") is True and c.get("ready") is True for c in containers):
                ready += 1
        return ready >= required

    async def prepare(self, old, environment, image, suffix, relay_url=None):
        template = candidate_template(old, self.mode, environment, image, suffix, relay_url)
        name = f"{self.name}--{suffix}"
        app = await az("show", *self.args)
        if current_revision(app) != old["name"]:
            raise RuntimeError(f"{self.mode}: traffic changed before provisioning")
        if not any(r["name"] == name for r in await az("revision", "list", *self.args)):
            await arm_patch(app["id"], {"properties": {"template": template}})
        baseline = old["properties"]
        minimum = template["scale"]["minReplicas"]
        # Do not cut over to fewer replicas than the serving revision currently needs.
        required = max(minimum, baseline.get("replicas", 0))
        if required > template["scale"]["maxReplicas"]:
            raise RuntimeError(f"{self.mode}: candidate cannot match serving capacity")
        async with asyncio.timeout(720):
            while True:
                revisions = await az("revision", "list", *self.args)
                new = next((revision for revision in revisions if revision["name"] == name), None)
                if new is None:
                    await asyncio.sleep(5)
                    continue
                props = new["properties"]
                actual = props["template"]["containers"][0]
                if actual["image"] != image or (
                    relay_url and not any(
                        entry.get("name") == "RELAY_URL" and entry.get("value") == relay_url
                        for entry in actual["env"]
                    )
                ):
                    raise ValueError(f"{name}: existing candidate does not match the release")
                if props["provisioningState"] == "Failed" or not props["active"]:
                    raise RuntimeError(f"{name}: candidate failed provisioning or is inactive")
                if await self.has_capacity(new, required):
                    return new
                await asyncio.sleep(5)

    async def switch(self, old, new):
        app = await az("show", *self.args)
        if current_revision(app) != old:
            raise RuntimeError(f"{self.mode}: traffic changed; refusing to overwrite it")
        if old != new:
            baseline, candidate = await asyncio.gather(self.revision(old), self.revision(new))
            minimum = candidate["properties"]["template"]["scale"]["minReplicas"]
            if not await self.has_capacity(candidate, max(minimum, baseline["properties"]["replicas"])):
                raise RuntimeError(f"{new}: candidate no longer has sufficient ready replicas")
            # Keep any existing revision labels, including the previous revision's.
            ingress = app["properties"]["configuration"]["ingress"]
            traffic = [
                {**route, "weight": 100 if route.get("revisionName") == new else 0}
                for route in ingress["traffic"] if route.get("label")
            ]
            if not any(route["weight"] == 100 for route in traffic):
                traffic.append({"revisionName": new, "weight": 100})
            await arm_patch(app["id"], {"properties": {"configuration": {
                "ingress": {**ingress, "traffic": traffic},
            }}})
            async with asyncio.timeout(60):
                while True:
                    serving = await self.serving()
                    if serving == new:
                        break
                    if serving != old:
                        raise RuntimeError(f"{self.mode}: unexpected revision during traffic switch")
                    await asyncio.sleep(3)

    async def verify_public_route(self, expected, token):
        app = await az("show", *self.args)
        url = f'https://{app["properties"]["configuration"]["ingress"]["fqdn"]}/api/demo/probe/tenant-a'
        headers = {"Authorization": f"Bearer {token}"}
        async with asyncio.timeout(60), ClientSession(timeout=ClientTimeout(total=10)) as client:
            while True:
                async with client.get(url, headers=headers, allow_redirects=False) as response:
                    if response.status == 200 and (await response.json())["revision"] == expected:
                        return
                await asyncio.sleep(3)


async def smoke(url, front, relay, environment, internal, external):
    path = "/api/demo/probe/tenant-a"
    headers = {"Authorization": f"Bearer {internal}"}
    async with ClientSession(timeout=ClientTimeout(total=30)) as client:
        for token, status in (
            (None, 401), (external, 403 if environment == "stg" else 200), (internal, 200),
        ):
            auth = {"Authorization": f"Bearer {token}"} if token else {}
            async with client.get(url + path, headers=auth, allow_redirects=False) as response:
                if response.status != status:
                    raise RuntimeError(f"Candidate authorization probe expected {status}, got {response.status}")
                if status == 200:
                    state = await response.json()
                    if state["revision"] != front or not state["configuration_ready"]:
                        raise RuntimeError("Probe did not reach the candidate or its flag store is unavailable")
        async with client.ws_connect(
            f"{url}/api/demo/ws/tenant-a/{uuid.uuid4()}", headers=headers,
        ) as ws:
            for role, expected in (("front", front), ("relay", relay)):
                event = await ws.receive_json(timeout=30)
                if event.get("type") != f"{role}.ready" or event.get("revision") != expected:
                    raise RuntimeError(f"WebSocket did not reach the expected {role} revision")
            await ws.send_json({"type": "ping"})
            if (await ws.receive_json(timeout=10)).get("type") != "pong":
                raise RuntimeError("Candidate relay did not respond to WebSocket ping")


async def main():
    environment, image, suffix = (os.environ[key] for key in ("RELEASE_ENVIRONMENT", "IMAGE", "RELEASE"))
    if (
        environment not in ("stg", "prod")
        or not re.fullmatch(r"[a-z0-9.-]+/voice-app@sha256:[a-f0-9]{64}", image)
        or not re.fullmatch(r"rel-[0-9]+-[0-9]+", suffix)
    ):
        raise ValueError("Invalid environment, image digest or release suffix")
    internal, external = (os.environ[key] for key in ("SMOKE_INTERNAL_TOKEN", "SMOKE_EXTERNAL_TOKEN"))
    if not internal or not external or internal == external:
        raise ValueError("Distinct internal and external smoke identities are required")
    front, relay = Target("front"), Target("relay")
    if front.name == relay.name:
        raise ValueError("front and relay must be separate apps")
    old_front, old_relay = await asyncio.gather(front.serving(), relay.serving())
    front_baseline, relay_baseline = await asyncio.gather(front.revision(old_front), relay.revision(old_relay))
    for baseline in (front_baseline, relay_baseline):
        props = baseline["properties"]
        if not props["active"] or props["healthState"] != "Healthy":
            raise RuntimeError(f"{baseline['name']}: serving revision is not healthy and active")
    template = candidate_template(front_baseline, "front", environment, image, suffix)
    old_relay_url = next(
        entry["value"] for entry in template["containers"][0]["env"] if entry["name"] == "RELAY_URL"
    )
    if not await relay.serves_from(old_relay_url):
        raise RuntimeError("The serving front must be pinned to an active relay revision")
    report = {
        "environment": environment, "image": image, "release": suffix,
        "previous_front": old_front, "previous_relay": old_relay,
        "front": f"{front.name}--{suffix}", "relay": f"{relay.name}--{suffix}",
        "status": "preparing",
    }
    path = Path("release-execution.json")
    path.write_text(json.dumps(report, indent=2) + "\n")
    new_relay = await relay.prepare(relay_baseline, environment, image, suffix)
    new_front = await front.prepare(front_baseline, environment, image, suffix, revision_url(new_relay))
    async with asyncio.timeout(120):
        await smoke(revision_url(new_front), new_front["name"], new_relay["name"], environment, internal, external)
    if (await asyncio.gather(front.serving(), relay.serving())) != [old_front, old_relay]:
        raise RuntimeError("Traffic changed during validation; refusing to cut over")
    report["status"] = "smoke-passed"
    path.write_text(json.dumps(report, indent=2) + "\n")
    await relay.switch(old_relay, new_relay["name"])
    await front.switch(old_front, new_front["name"])
    await front.verify_public_route(new_front["name"], internal)
    report["status"] = "promoted"
    path.write_text(json.dumps(report, indent=2) + "\n")
    print(f"{environment}: promoted {new_front['name']} and {new_relay['name']} ({image}); prior revisions retained")


if __name__ == "__main__":
    asyncio.run(main())
