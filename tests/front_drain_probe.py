"""Verify that stopping the old frontend disconnects and allows a restored session."""

import argparse
import asyncio
import json
import uuid

from aiohttp import ClientSession, ClientTimeout, WSMsgType

from live_probe import connect, say
from revision_probe import az, check_keep_alive, keep_alive, wait_ready


async def expect_front(http, url, revision):
    async with http.get(f"{url}/health") as response:
        body = await response.json()
    if body["revision"] != revision:
        raise RuntimeError(f"Expected {revision}, received {body['revision']}")


async def main(args):
    with open(args.token_file, encoding="utf-8") as file:
        token = json.load(file)["parameters"]["testToken"]["value"]
    old, new = f"{args.front}--v1", f"{args.front}--v2"
    await az("ingress", "traffic", "set", "-g", args.group, "-n", args.front,
             "--revision-weight", f"{old}=100")
    async with ClientSession(timeout=ClientTimeout(total=120)) as http:
        await expect_front(http, args.url, old)
        session_id = str(uuid.uuid4())
        ws, _ = await connect(http, args.url, token, session_id)
        await say(ws, "My synthetic test word is cobalt. Remember it.")
        counts = [0]
        monitor = asyncio.create_task(keep_alive(ws, counts))
        try:
            await az("ingress", "traffic", "set", "-g", args.group, "-n", args.front,
                     "--revision-weight", f"{new}=100")
            await expect_front(http, args.url, new)
            check_keep_alive(monitor, counts)
        finally:
            monitor.cancel()
            await asyncio.gather(monitor, return_exceptions=True)
        await ws.send_json({"type": "ping"})
        if (await ws.receive_json(timeout=30)).get("type") != "pong":
            raise RuntimeError("The old frontend connection did not remain responsive")
        print("Old frontend session remains responsive after traffic shift.", flush=True)
        closed = asyncio.create_task(ws.receive(timeout=90))
        await az("revision", "deactivate", "-g", args.group, "-n", args.front,
                 "--revision", old)
        message = await closed
        if message.type not in (WSMsgType.CLOSE, WSMsgType.CLOSING, WSMsgType.CLOSED, WSMsgType.ERROR):
            raise RuntimeError(f"Expected connection close, received {message.type}")
        print(f"Old frontend deactivation closed the session: {message.type.name}.", flush=True)
        await ws.close()
        replacement, restored = await connect(http, args.url, token, session_id)
        if restored.get("restored", 0) < 2:
            raise RuntimeError(f"Conversation was not restored: {restored}")
        result = await say(replacement, "What was my synthetic test word? Answer in one word.")
        await replacement.close()
        if "cobalt" not in result["text"].lower():
            raise RuntimeError("Reconnected session did not recall the saved word")
    await az("revision", "activate", "-g", args.group, "-n", args.front, "--revision", old)
    await wait_ready(args.group, args.front, old)
    print("Frontend reconnection restored history; v1 is active for rollback.", flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--group", required=True)
    parser.add_argument("--front", required=True)
    parser.add_argument("--url", required=True)
    parser.add_argument("--token-file", required=True)
    asyncio.run(main(parser.parse_args()))
