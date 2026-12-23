"""Durable, revision-wide admission control shared by all replicas."""

import asyncio
import json
import os
import re

from azure.core import MatchConditions
from azure.core.exceptions import ResourceExistsError, ResourceModifiedError
from azure.identity.aio import AzureCliCredential, ManagedIdentityCredential
from azure.storage.blob.aio import BlobServiceClient


class RevisionDrain:
    def __init__(self, storage, revision, container="revision-drains"):
        if not re.fullmatch(r"[a-zA-Z0-9-]{1,128}", revision):
            raise ValueError("Invalid revision name")
        self.blob = storage.get_blob_client(container, f"{revision}.json")

    async def initialize(self):
        try:
            await self.blob.upload_blob(
                json.dumps({"draining": False, "sessions": []}), overwrite=False
            )
        except ResourceExistsError:
            await self.status()

    async def read(self):
        async with asyncio.timeout(10):
            download = await self.blob.download_blob()
            state = json.loads(await download.readall())
        if (
            not isinstance(state, dict)
            or type(state.get("draining")) is not bool
            or not isinstance(state.get("sessions"), list)
            or any(not isinstance(item, str) for item in state["sessions"])
            or len(set(state["sessions"])) != len(state["sessions"])
        ):
            raise ValueError("Invalid revision drain state")
        return state, download.properties.etag

    async def status(self):
        state, _ = await self.read()
        return {"draining": state["draining"], "active": len(state["sessions"])}

    async def update(self, operation, session_id=None):
        async with asyncio.timeout(30):
            while True:
                state, etag = await self.read()
                if operation == "enter":
                    if session_id in state["sessions"]:
                        return True
                    if state["draining"]:
                        return False
                    state["sessions"].append(session_id)
                elif operation == "leave":
                    if session_id not in state["sessions"]:
                        return True
                    state["sessions"].remove(session_id)
                elif operation == "drain":
                    if state["draining"]:
                        return True
                    state["draining"] = True
                else:
                    raise ValueError("Unknown drain operation")
                try:
                    await self.blob.upload_blob(
                        json.dumps(state), overwrite=True, etag=etag,
                        match_condition=MatchConditions.IfNotModified,
                    )
                    return True
                except ResourceModifiedError:
                    # The same session ID makes retries safe after an ambiguous write.
                    await asyncio.sleep(0.01)

    async def enter(self, session_id):
        return await self.update("enter", session_id)

    async def leave(self, session_id):
        await self.update("leave", session_id)

    async def begin(self):
        await self.update("drain")


async def main(args):
    credential = (
        ManagedIdentityCredential(client_id=os.environ["AZURE_CLIENT_ID"])
        if os.getenv("IDENTITY_ENDPOINT")
        else AzureCliCredential(subscription=args.subscription, process_timeout=30)
    )
    async with credential:
        async with BlobServiceClient(args.storage_url, credential=credential) as storage:
            drain = RevisionDrain(storage, args.revision, args.container)
            if args.action == "begin":
                await drain.begin()
            print("DRAIN_STATUS=" + json.dumps(await drain.status()), flush=True)


if __name__ == "__main__":
    import argparse

    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--revision", required=True)
    parser.add_argument("--action", choices=("status", "begin"), default="status")
    parser.add_argument("--storage-url", default=os.getenv("DRAIN_STORAGE_URL"))
    parser.add_argument("--container", default=os.getenv("DRAIN_CONTAINER", "revision-drains"))
    parser.add_argument("--subscription")
    arguments = parser.parse_args()
    if not arguments.storage_url:
        parser.error("--storage-url or DRAIN_STORAGE_URL is required")
    if not os.getenv("IDENTITY_ENDPOINT") and not arguments.subscription:
        parser.error("--subscription is required outside a managed-identity environment")
    asyncio.run(main(arguments))
