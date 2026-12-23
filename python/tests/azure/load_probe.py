"""Run a bounded concurrent audio workload against the dedicated ACA PoC."""

import argparse
import asyncio
import base64
import json
import time
import uuid
import wave

from aiohttp import ClientSession, ClientTimeout


async def round_trip(http, url, token, encoded_audio, ordinal):
    session_id = str(uuid.uuid4())
    started = time.monotonic()
    async with http.ws_connect(
        f"{url.rstrip('/')}/ws/{session_id}",
        headers={"Authorization": f"Bearer {token}"},
        heartbeat=20,
        max_msg_size=12 * 1024 * 1024,
    ) as ws:
        front = await ws.receive_json(timeout=90)
        relay = await ws.receive_json(timeout=90)
        await ws.send_json({"type": "audio", "audio": encoded_audio})
        response = await ws.receive_json(timeout=120)
        if response.get("type") != "audio_response":
            raise RuntimeError(f"Audio load request {ordinal} failed: {response}")
        return {
            "ordinal": ordinal,
            "front_revision": front.get("revision"),
            "relay_revision": relay.get("revision"),
            "input_transcript": response.get("input_transcript"),
            "output_audio_bytes": response.get("audio_bytes"),
            "response_seconds": round(time.monotonic() - started, 2),
        }


async def main(args):
    if args.max_concurrency < 1 or args.max_concurrency > 4:
        raise ValueError("The live audio test is intentionally capped at four concurrent sessions")
    with open(args.token_file, encoding="utf-8") as file:
        token = json.load(file)["parameters"]["testToken"]["value"]
    with wave.open(args.input, "rb") as wav:
        if wav.getframerate() != 24000 or wav.getnchannels() != 1 or wav.getsampwidth() != 2:
            raise ValueError("Input must be mono 24 kHz signed 16-bit PCM WAV")
        encoded_audio = base64.b64encode(wav.readframes(wav.getnframes())).decode("ascii")
    async with ClientSession(timeout=ClientTimeout(total=180)) as http:
        for concurrency in (1, 2, 4):
            if concurrency > args.max_concurrency:
                break
            start = time.monotonic()
            results = await asyncio.gather(*[
                round_trip(http, args.url, token, encoded_audio, index + 1)
                for index in range(concurrency)
            ])
            print(json.dumps({
                "concurrency": concurrency,
                "batch_seconds": round(time.monotonic() - start, 2),
                "results": results,
            }, ensure_ascii=False), flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--url", required=True)
    parser.add_argument("--token-file", required=True)
    parser.add_argument("--input", required=True)
    parser.add_argument("--max-concurrency", type=int, default=4)
    asyncio.run(main(parser.parse_args()))
