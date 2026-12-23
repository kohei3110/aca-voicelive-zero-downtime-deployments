"""Send a WAV as PCM audio through the deployed Voice Live relay."""

import argparse
import asyncio
import base64
import json
import wave

from aiohttp import ClientSession, ClientTimeout


async def main(url, token_file, input_file, output_file, play):
    with open(token_file, encoding="utf-8") as file:
        token = json.load(file)["parameters"]["testToken"]["value"]
    with wave.open(input_file, "rb") as wav:
        if wav.getframerate() != 24000 or wav.getnchannels() != 1 or wav.getsampwidth() != 2:
            raise ValueError("Input must be mono 24 kHz signed 16-bit PCM WAV")
        input_pcm = wav.readframes(wav.getnframes())
    async with ClientSession(timeout=ClientTimeout(total=150)) as http:
        async with http.ws_connect(
            f"{url.rstrip('/')}/ws/audio-test",
            headers={"Authorization": f"Bearer {token}"},
            heartbeat=20,
            max_msg_size=12 * 1024 * 1024,
        ) as ws:
            front = await ws.receive_json(timeout=90)
            relay = await ws.receive_json(timeout=90)
            if front.get("type") != "front.ready" or relay.get("type") != "relay.ready":
                raise RuntimeError(f"Unexpected readiness: {front}, {relay}")
            await ws.send_json({"type": "audio", "audio": base64.b64encode(input_pcm).decode("ascii")})
            result = await ws.receive_json(timeout=120)
            if result.get("type") != "audio_response":
                raise RuntimeError(f"Expected audio response: {result}")
            if "cobalt" not in result["input_transcript"].lower():
                raise RuntimeError(f"Speech was not transcribed as expected: {result['input_transcript']}")
            output_pcm = base64.b64decode(result["audio"], validate=True)
            if not output_pcm or len(output_pcm) % 2:
                raise RuntimeError("The response did not contain valid PCM16 audio")

    with wave.open(output_file, "wb") as wav:
        wav.setnchannels(1)
        wav.setsampwidth(2)
        wav.setframerate(result["sample_rate"])
        wav.writeframes(output_pcm)
    print(json.dumps({
        "front_revision": front.get("revision"),
        "relay_revision": relay.get("revision"),
        "input_transcript": result["input_transcript"],
        "response_text": result["text"],
        "response_audio_chunks": result["audio_chunks"],
        "response_audio_bytes": len(output_pcm),
        "response_audio_seconds": len(output_pcm) / (result["sample_rate"] * 2),
        "output_file": output_file,
    }, ensure_ascii=False))

    if play:
        process = await asyncio.create_subprocess_exec("afplay", output_file)
        result_code = await process.wait()
        if result_code:
            raise RuntimeError(f"afplay exited with status {result_code}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--url", required=True)
    parser.add_argument("--token-file", required=True)
    parser.add_argument("--input", required=True)
    parser.add_argument("--output", required=True)
    parser.add_argument("--play", action="store_true", help="Play the returned audio locally")
    args = parser.parse_args()
    asyncio.run(main(args.url, args.token_file, args.input, args.output, args.play))
