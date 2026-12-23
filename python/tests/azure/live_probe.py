"""Exercise a synthetic Voice Live conversation and reconnect to its saved history."""

import argparse
import asyncio
import json
import uuid

from aiohttp import ClientSession, ClientTimeout


async def connect(http, url, token, session_id):
    ws = await http.ws_connect(
        f"{url.rstrip('/')}/ws/{session_id}",
        headers={"Authorization": f"Bearer {token}"},
        heartbeat=20,
    )
    front = await ws.receive_json(timeout=90)
    relay = await ws.receive_json(timeout=90)
    if front.get("type") != "front.ready" or relay.get("type") != "relay.ready":
        raise RuntimeError(f"Unexpected connection events: {front}, {relay}")
    print(json.dumps({"front": front, "relay": relay}))
    return ws, relay


async def say(ws, text):
    await ws.send_json({"type": "say", "text": text})
    result = await ws.receive_json(timeout=90)
    if result.get("type") != "response" or not result.get("text") or result.get("audio_chunks", 0) < 1:
        raise RuntimeError(f"Unexpected Voice Live response: {result}")
    print(json.dumps(result, ensure_ascii=False))
    return result


async def main(url, token_file):
    with open(token_file, encoding="utf-8") as file:
        token = json.load(file)["parameters"]["testToken"]["value"]
    session_id = str(uuid.uuid4())
    async with ClientSession(timeout=ClientTimeout(total=120)) as http:
        ws, _ = await connect(http, url, token, session_id)
        await say(ws, "My favorite color is cobalt. Remember it.")
        await ws.close()
        ws, relay = await connect(http, url, token, session_id)
        if relay.get("restored", 0) < 2:
            raise RuntimeError(f"Conversation was not restored: {relay}")
        result = await say(ws, "What is my favorite color? Answer in one word.")
        await ws.close()
        if "cobalt" not in result["text"].lower():
            raise RuntimeError("The response did not recall the saved synthetic fact")
    print("Voice Live reconnect and conversation restoration succeeded.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--url", required=True)
    parser.add_argument("--token-file", required=True, help="Protected ARM deployment parameters file")
    args = parser.parse_args()
    asyncio.run(main(args.url, args.token_file))
