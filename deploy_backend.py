"""Deploy and retire one backend from a private-network Container Apps Job."""

import argparse
import asyncio
import copy
import json
import os
import re
from types import SimpleNamespace

from azure.core import MatchConditions
from azure.core.exceptions import ResourceExistsError, ResourceNotFoundError
from azure.identity.aio import AzureCliCredential
from azure.storage.blob.aio import BlobServiceClient

from retire_revision import az, retire, verify_configuration
from revision_drain import RevisionDrain


async def arm_patch(resource_id, body):
    process = await asyncio.create_subprocess_exec(
        "az", "rest", "--method", "patch",
        "--uri", f"https://management.azure.com{resource_id}?api-version=2025-07-01",
        "--body", json.dumps(body), "--only-show-errors", "-o", "none",
    )
    try:
        if await asyncio.wait_for(process.wait(), 240):
            raise RuntimeError("Revision template update failed; inspect the Azure operation")
    except (TimeoutError, asyncio.CancelledError):
        if process.returncode is None:
            process.kill()
        await process.wait()
        raise


def current_revision(application):
    config = application["properties"]["configuration"]
    if config["activeRevisionsMode"] != "Multiple":
        raise ValueError("Multiple revision mode is required")
    traffic = config["ingress"]["traffic"]
    weighted = [route for route in traffic if route.get("weight", 0) > 0]
    if (
        len(weighted) != 1
        or weighted[0]["weight"] != 100
        or weighted[0].get("latestRevision")
        or not weighted[0].get("revisionName")
    ):
        raise ValueError("Pin exactly one named revision at 100% before deployment")
    return weighted[0]["revisionName"]


def candidate_template(old, args):
    verify_configuration(old, args.storage_url, args.container)
    template = copy.deepcopy(old["properties"]["template"])
    container = template["containers"][0]
    env = {entry["name"]: entry.get("value") for entry in container.get("env", [])}
    if env.get("APP_MODE") != "relay":
        raise ValueError("Only relay deployments are supported")
    if template.get("scale", {}).get("minReplicas", 0) < 1:
        raise ValueError("At least one replica is required during rollout")
    if not any(
        probe.get("type") == "Readiness"
        and probe.get("httpGet", {}).get("path") == "/ready"
        for probe in container.get("probes", [])
    ):
        raise ValueError("A drain-aware /ready probe is required")
    template["revisionSuffix"] = args.release
    container["image"] = args.image
    return template


async def rollout(args, storage):
    target = ("--subscription", args.subscription, "-g", args.group, "-n", args.app)
    application = await az("show", *target)
    journal = storage.get_blob_client(
        args.container, f"deployments/{args.app}/{args.release}.json"
    )
    try:
        download = await journal.download_blob()
    except ResourceNotFoundError:
        old_name = current_revision(application)
        old = await az("revision", "show", *target, "--revision", old_name)
        candidate_template(old, args)
        if not old["properties"]["active"]:
            raise ValueError("The serving revision is inactive")
        if (await RevisionDrain(storage, old_name, args.container).status())["draining"]:
            raise ValueError("The serving revision is already draining")
        state = {
            "old_revision": old_name,
            "new_revision": f"{args.app}--{args.release}",
            "image": args.image,
            "complete": False,
        }
        # Persist intent before ARM writes so the same release can resume safely.
        await journal.upload_blob(json.dumps(state), overwrite=False)
        download = await journal.download_blob()
    state = json.loads(await download.readall())
    if (
        not isinstance(state, dict)
        or type(state.get("complete")) is not bool
        or state.get("image") != args.image
        or state.get("new_revision") != f"{args.app}--{args.release}"
        or not isinstance(state.get("old_revision"), str)
        or not state["old_revision"].startswith(f"{args.app}--")
        or state["old_revision"] == state["new_revision"]
    ):
        raise ValueError("Deployment journal does not match this release")
    if state["complete"]:
        print("Release already completed; no changes made", flush=True)
        return
    if current_revision(application) not in (state["old_revision"], state["new_revision"]):
        raise RuntimeError("Traffic belongs to another rollout; refusing to overwrite it")
    old = await az("revision", "show", *target, "--revision", state["old_revision"])
    template = candidate_template(old, args)
    revisions = await az("revision", "list", *target)
    replacement = next(
        (revision for revision in revisions if revision["name"] == state["new_revision"]),
        None,
    )
    if replacement is None:
        if not old["properties"]["active"]:
            raise RuntimeError("Old revision is inactive before replacement deployment")
        await arm_patch(application["id"], {"properties": {"template": template}})
    async with asyncio.timeout(args.ready_timeout):
        while True:
            revisions = await az("revision", "list", *target)
            replacement = next(
                (r for r in revisions if r["name"] == state["new_revision"]), None
            )
            if replacement is not None:
                candidate_template(replacement, args)
                properties = replacement["properties"]
                if properties["template"]["containers"][0]["image"] != args.image:
                    raise ValueError("Replacement image does not match the release digest")
                if not properties["active"]:
                    raise RuntimeError("Replacement is inactive; refusing to reactivate it")
                if properties.get("provisioningState") == "Failed":
                    raise RuntimeError("Replacement provisioning failed")
                if properties.get("healthState") == "Healthy" and properties.get("replicas", 0) > 0:
                    break
            await asyncio.sleep(args.poll_interval)
    if (await RevisionDrain(storage, state["new_revision"], args.container).status())["draining"]:
        raise RuntimeError("Replacement is draining")
    application = await az("show", *target)
    if current_revision(application) not in (state["old_revision"], state["new_revision"]):
        raise RuntimeError("Traffic changed while provisioning; refusing to switch")
    if old["properties"]["active"]:
        await retire(SimpleNamespace(
            **vars(args), old_revision=state["old_revision"],
            new_revision=state["new_revision"],
        ), storage)
    elif current_revision(application) != state["new_revision"]:
        raise RuntimeError("Old revision inactive without replacement traffic")
    else:
        # Recover an interrupted run after deactivate but before journal completion.
        if await RevisionDrain(storage, state["old_revision"], args.container).status() != {
            "draining": True, "active": 0,
        }:
            raise RuntimeError("Inactive old revision does not have a completed drain")
    state["complete"] = True
    await journal.upload_blob(
        json.dumps(state), overwrite=True, etag=download.properties.etag,
        match_condition=MatchConditions.IfNotModified,
    )
    print(f'Completed {state["old_revision"]} -> {state["new_revision"]}', flush=True)


async def locked_rollout(args, storage):
    lock = storage.get_blob_client(args.container, f"deployments/{args.app}/lock")
    try:
        await lock.upload_blob(json.dumps({"release": None}), overwrite=False)
    except ResourceExistsError:
        pass
    # An infinite lease fails closed after a crash; operators must verify the
    # previous execution has stopped before explicitly breaking an orphan lease.
    lease = await lock.acquire_lease(lease_duration=-1)
    try:
        lock_state = json.loads(await (await lock.download_blob()).readall())
        if not isinstance(lock_state, dict) or set(lock_state) != {"release"}:
            raise ValueError("Invalid deployment lock state")
        if lock_state["release"] not in (None, args.release):
            raise RuntimeError(
                f'Unfinished release {lock_state["release"]}; resume it before another rollout'
            )
        await lock.upload_blob(
            json.dumps({"release": args.release}), overwrite=True, lease=lease,
        )
        await rollout(args, storage)
        await lock.upload_blob(json.dumps({"release": None}), overwrite=True, lease=lease)
    finally:
        await asyncio.shield(lease.release())


async def main(args):
    if not re.fullmatch(r"cd-[a-z0-9-]{1,45}", args.release):
        raise ValueError("Invalid release suffix")
    registry = os.environ["REGISTRY_SERVER"]
    if not re.fullmatch(
        re.escape(registry) + r"/[a-z0-9._/-]+@sha256:[0-9a-f]{64}", args.image
    ):
        raise ValueError("Use an immutable image digest from the configured registry")
    if min(args.timeout, args.ready_timeout, args.poll_interval) <= 0:
        raise ValueError("Timeouts and polling interval must be positive")
    login = await asyncio.create_subprocess_exec(
        "az", "login", "--identity", "--client-id", os.environ["AZURE_CLIENT_ID"],
        "--allow-no-subscriptions", "--output", "none", "--only-show-errors",
    )
    if await asyncio.wait_for(login.wait(), 120):
        raise RuntimeError("Managed identity login failed")
    async with AzureCliCredential(subscription=args.subscription, process_timeout=30) as credential:
        async with BlobServiceClient(args.storage_url, credential=credential) as storage:
            await locked_rollout(args, storage)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--image", required=True)
    parser.add_argument("--release", required=True)
    parser.add_argument("--subscription", default=os.environ.get("DEPLOY_SUBSCRIPTION"))
    parser.add_argument("--group", default=os.environ.get("DEPLOY_GROUP"))
    parser.add_argument("--app", default=os.environ.get("DEPLOY_APP"))
    parser.add_argument("--storage-url", default=os.environ.get("DRAIN_STORAGE_URL"))
    parser.add_argument("--container", default="revision-drains")
    parser.add_argument("--timeout", type=float, default=1800)
    parser.add_argument("--ready-timeout", type=float, default=600)
    parser.add_argument("--poll-interval", type=float, default=5)
    arguments = parser.parse_args()
    if not all((arguments.subscription, arguments.group, arguments.app, arguments.storage_url)):
        parser.error("Subscription, resource group, app, and drain storage are required")
    asyncio.run(main(arguments))
