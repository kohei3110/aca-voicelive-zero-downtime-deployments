"""Force a revision shutdown and verify bounded automatic reconnect and recovery."""

import argparse
import asyncio
import json
import uuid

from aiohttp import ClientError, ClientSession, ClientTimeout, WSMsgType

from live_probe import say
from revision_probe import az, wait_ready


async def connect_with_retry(http, url, token, session_id, attempts=8):
    delay = 1
    for attempt in range(1, attempts + 1):
        try:
            ws = await http.ws_connect(
                f"{url.rstrip('/')}/ws/{session_id}",
                headers={"Authorization": f"Bearer {token}"},
                heartbeat=20,
                max_msg_size=12 * 1024 * 1024,
            )
            front = await ws.receive_json(timeout=90)
            relay = await ws.receive_json(timeout=90)
            if front.get("type") != "front.ready" or relay.get("type") != "relay.ready":
                raise RuntimeError(f"Unexpected readiness: {front}, {relay}")
            print(json.dumps({
                "attempt": attempt,
                "front_revision": front["revision"],
                "relay_revision": relay["revision"],
                "restored": relay.get("restored", 0),
            }), flush=True)
            return ws, relay
        except (ClientError, asyncio.TimeoutError) as error:
            if attempt == attempts:
                raise RuntimeError("Automatic reconnect exhausted its bounded retries") from error
            print(f"Reconnect attempt {attempt} failed; retrying in {delay}s.", flush=True)
            await asyncio.sleep(delay)
            delay = min(delay * 2, 8)
    raise RuntimeError("Automatic reconnect ended unexpectedly")


async def main(args):
    with open(args.token_file, encoding="utf-8") as file:
        token = json.load(file)["parameters"]["testToken"]["value"]
    session_id = str(uuid.uuid4())
    async with ClientSession(timeout=ClientTimeout(total=180)) as http:
        old = f"{args.app}--{args.old_revision}"
        new = f"{args.app}--{args.new_revision}"
        await az("ingress", "traffic", "set", "-g", args.group, "-n", args.app,
                 "--revision-weight", f"{old}=100")
        ws, _ = await connect_with_retry(http, args.url, token, session_id)
        await say(ws, "My synthetic reconnect word is cobalt. Remember it.")

        await az("ingress", "traffic", "set", "-g", args.group, "-n", args.app,
                 "--revision-weight", f"{new}=100")
        await wait_ready(args.group, args.app, new)
        await az("revision", "deactivate", "-g", args.group, "-n", args.app,
                 "--revision", old)
        message = await ws.receive(timeout=90)
        if message.type not in (
            WSMsgType.CLOSE, WSMsgType.CLOSING, WSMsgType.CLOSED, WSMsgType.ERROR,
        ):
            raise RuntimeError(f"Expected injected revision shutdown, received {message.type}")
        print(f"Injected revision shutdown observed: {message.type.name}.", flush=True)
        await ws.close()

        replacement, relay = await connect_with_retry(http, args.url, token, session_id)
        if relay.get("restored", 0) < 2:
            raise RuntimeError(f"Reconnect did not restore saved conversation: {relay}")
        answer = await say(replacement, "What was my synthetic reconnect word? Answer in one word.")
        if "cobalt" not in answer["text"].lower():
            raise RuntimeError("Reconnected conversation did not recover its saved state")
        await replacement.close()
        await az("revision", "activate", "-g", args.group, "-n", args.app, "--revision", old)
        await wait_ready(args.group, args.app, old)
        print("Automatic reconnect recovered the conversation; old revision reactivated.", flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--group", required=True)
    parser.add_argument("--app", required=True)
    parser.add_argument("--old-revision", default="v2")
    parser.add_argument("--new-revision", default="v3")
    parser.add_argument("--url", required=True)
    parser.add_argument("--token-file", required=True)
    asyncio.run(main(parser.parse_args()))
