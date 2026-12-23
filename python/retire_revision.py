"""Move new traffic to a replacement, drain the old revision, then deactivate it."""

import argparse
import asyncio
import json

from azure.identity.aio import AzureCliCredential
from azure.storage.blob.aio import BlobServiceClient

from revision_drain import RevisionDrain


async def az(*args):
    process = await asyncio.create_subprocess_exec(
        "az", "containerapp", *args, "--only-show-errors", "-o", "json",
        stdout=asyncio.subprocess.PIPE, stderr=asyncio.subprocess.PIPE,
    )
    try:
        stdout, stderr = await asyncio.wait_for(process.communicate(), timeout=240)
    except (asyncio.TimeoutError, asyncio.CancelledError):
        if process.returncode is None:
            process.kill()
        await process.wait()
        raise
    if process.returncode:
        raise RuntimeError(f"Azure CLI failed: {stderr.decode()}")
    return json.loads(stdout) if stdout.strip() else None


def verify_configuration(revision, storage_url, container):
    containers = revision["properties"]["template"]["containers"]
    if len(containers) != 1:
        raise ValueError("Retirement requires a single instrumented application container")
    env = {item["name"]: item.get("value") for item in containers[0].get("env", [])}
    if (
        env.get("DRAIN_STORAGE_URL", "").rstrip("/") != storage_url.rstrip("/")
        or env.get("DRAIN_CONTAINER", "revision-drains") != container
        or env.get("APP_MODE") not in ("front", "relay")
    ):
        raise ValueError("Revision does not use the specified shared drain configuration")


async def retire(args, storage):
    if args.old_revision == args.new_revision:
        raise ValueError("Old and replacement revisions must differ")
    target = ("--subscription", args.subscription, "-g", args.group, "-n", args.app)
    application = await az("show", *target)
    if application["properties"]["configuration"]["activeRevisionsMode"] != "Multiple":
        raise ValueError("Multiple revision mode is required")
    old = await az("revision", "show", *target, "--revision", args.old_revision)
    new = await az("revision", "show", *target, "--revision", args.new_revision)
    for revision in (old, new):
        verify_configuration(revision, args.storage_url, args.container)
        if not revision["properties"]["active"]:
            raise ValueError("Both revisions must be active")
    if new["properties"]["healthState"] != "Healthy" or new["properties"]["replicas"] < 1:
        raise ValueError("Replacement revision is not healthy")
    old_drain = RevisionDrain(storage, args.old_revision, args.container)
    new_drain = RevisionDrain(storage, args.new_revision, args.container)
    # Missing state is an error: never retire an uninstrumented old revision.
    await old_drain.status()
    if (await new_drain.status())["draining"]:
        raise ValueError("Replacement revision is draining")
    await az(
        "ingress", "traffic", "set", *target,
        "--revision-weight", f"{args.new_revision}=100",
    )
    async with asyncio.timeout(args.timeout):
        await old_drain.begin()
        while True:
            status = await old_drain.status()
            print(f'{args.old_revision}: draining, active={status["active"]}', flush=True)
            if status["active"] == 0:
                break
            await asyncio.sleep(args.poll_interval)
    application = await az("show", *target)
    traffic = application["properties"]["configuration"]["ingress"]["traffic"]
    if any(
        route.get("weight", 0) > 0
        and (route.get("revisionName") != args.new_revision or route.get("latestRevision"))
        for route in traffic
    ):
        raise RuntimeError("Traffic changed during drain; refusing to deactivate")
    if sum(route.get("weight", 0) for route in traffic) != 100:
        raise RuntimeError("Replacement does not have 100% of traffic")
    await az("revision", "deactivate", *target, "--revision", args.old_revision)
    print(f"Deactivated drained revision: {args.old_revision}", flush=True)


async def main(args):
    if args.timeout <= 0 or args.poll_interval <= 0:
        raise ValueError("Timeout and poll interval must be positive")
    async with AzureCliCredential(subscription=args.subscription, process_timeout=30) as credential:
        async with BlobServiceClient(args.storage_url, credential=credential) as storage:
            await retire(args, storage)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--subscription", required=True)
    parser.add_argument("--group", required=True)
    parser.add_argument("--app", required=True)
    parser.add_argument("--old-revision", required=True)
    parser.add_argument("--new-revision", required=True)
    parser.add_argument("--storage-url", required=True)
    parser.add_argument("--container", default="revision-drains")
    parser.add_argument("--timeout", type=float, default=1800)
    parser.add_argument("--poll-interval", type=float, default=5)
    arguments = parser.parse_args()
    try:
        asyncio.run(main(arguments))
    except TimeoutError:
        parser.exit(1, "Drain timed out; old revision was NOT deactivated. Drain remains enabled.\n")
