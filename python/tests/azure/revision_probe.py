"""Change test revisions and check live sessions; only run against dedicated PoC apps."""

import argparse
import asyncio
import json
import uuid

from aiohttp import ClientSession, ClientTimeout, WSMsgType

from live_probe import connect, say


async def az(*args):
    command = ["az", "containerapp", *args, "--only-show-errors", "-o", "json"]
    process = await asyncio.create_subprocess_exec(
        *command, stdout=asyncio.subprocess.PIPE, stderr=asyncio.subprocess.PIPE
    )
    stdout, stderr = await asyncio.wait_for(process.communicate(), timeout=240)
    if process.returncode:
        raise RuntimeError(f"Azure CLI failed: {' '.join(command)}\n{stderr.decode()}")
    return json.loads(stdout) if stdout.strip() else None


async def wait_ready(group, app, revision):
    for _ in range(60):
        state = await az("revision", "show", "-g", group, "-n", app, "--revision", revision)
        properties = state["properties"]
        if properties["provisioningState"] == "Failed":
            raise RuntimeError(f"Revision provisioning failed: {revision}")
        if properties["healthState"] == "Healthy" and properties["replicas"] >= 1:
            print(f"Ready: {revision}", flush=True)
            return
        await asyncio.sleep(5)
    raise TimeoutError(f"Revision did not become ready: {revision}")


async def keep_alive(ws, counts):
    while True:
        await asyncio.sleep(5)
        await ws.send_json({"type": "ping"})
        event = await ws.receive_json(timeout=30)
        if event.get("type") != "pong":
            raise RuntimeError(f"Existing connection ended unexpectedly: {event}")
        counts[0] += 1


def check_keep_alive(task, counts):
    if task.done():
        task.result()
        raise RuntimeError("Existing-session monitor stopped unexpectedly")
    print(f"Existing session remains responsive; {counts[0]} application pings", flush=True)


async def verify_connection(http, url, token, front_revision, relay_revision):
    ws, relay = await connect(http, url, token, str(uuid.uuid4()))
    # connect() prints both observed revisions; relay revision is also checked here.
    if relay["revision"] != relay_revision:
        raise RuntimeError(f"Expected {relay_revision}, received {relay['revision']}")
    await ws.close()
    # Front revision is checked separately via the health endpoint, which follows
    # the same application or label URL and has no authentication requirement.
    async with http.get(f"{url}/health") as response:
        health = await response.json()
    if health["revision"] != front_revision:
        raise RuntimeError(f"Expected {front_revision}, received {health['revision']}")


async def main(args):
    with open(args.token_file, encoding="utf-8") as file:
        token = json.load(file)["parameters"]["testToken"]["value"]
    group, front, relay = args.group, args.front, args.relay
    front_v1, front_v2 = f"{front}--v1", f"{front}--v2"
    relay_v1, relay_v2 = f"{relay}--v1", f"{relay}--v2"
    async with ClientSession(timeout=ClientTimeout(total=120)) as http:
        session_id = str(uuid.uuid4())
        ws, info = await connect(http, args.url, token, session_id)
        if info["revision"] != relay_v1:
            raise RuntimeError("The initial relay was not v1")
        await say(ws, "My secret test word is cobalt. Remember it.")
        counts = [0]
        monitor = asyncio.create_task(keep_alive(ws, counts))
        try:
            for name, old in [(front, front_v1), (relay, relay_v1)]:
                await az("ingress", "traffic", "set", "-g", group, "-n", name,
                         "--revision-weight", f"{old}=100")
            for name, old, new in [(front, front_v1, front_v2), (relay, relay_v1, relay_v2)]:
                await az("revision", "copy", "-g", group, "-n", name,
                         "--from-revision", old, "--revision-suffix", "v2",
                         "--set-env-vars", "RELEASE_VERSION=v2")
                await wait_ready(group, name, new)
                check_keep_alive(monitor, counts)

            await az("revision", "label", "add", "-g", group, "-n", front,
                     "--revision", front_v2, "--label", "candidate", "--yes")
            domain = args.url.removeprefix("https://").split(".", 1)[1]
            label_url = f"https://{front}---candidate.{domain}"
            await verify_connection(http, label_url, token, front_v2, relay_v1)
            await verify_connection(http, args.url, token, front_v1, relay_v1)
            print("Candidate label reached v2 while the application URL remained on v1.", flush=True)

            await az("ingress", "traffic", "set", "-g", group, "-n", relay,
                     "--revision-weight", f"{relay_v2}=100")
            await verify_connection(http, args.url, token, front_v1, relay_v2)
            check_keep_alive(monitor, counts)

            await az("ingress", "traffic", "set", "-g", group, "-n", front,
                     "--revision-weight", f"{front_v2}=100")
            await verify_connection(http, args.url, token, front_v2, relay_v2)
            check_keep_alive(monitor, counts)
            print("Both app URLs switched to v2 without ending the original session.", flush=True)

            for name, old in [(front, front_v1), (relay, relay_v1)]:
                await az("ingress", "traffic", "set", "-g", group, "-n", name,
                         "--revision-weight", f"{old}=100")
            await verify_connection(http, args.url, token, front_v1, relay_v1)
            check_keep_alive(monitor, counts)
            print("Rollback to v1 succeeded while the original session remained connected.", flush=True)

            for name, new in [(front, front_v2), (relay, relay_v2)]:
                await az("ingress", "traffic", "set", "-g", group, "-n", name,
                         "--revision-weight", f"{new}=100")
            await verify_connection(http, args.url, token, front_v2, relay_v2)
            check_keep_alive(monitor, counts)
        finally:
            monitor.cancel()
            await asyncio.gather(monitor, return_exceptions=True)

        await az("revision", "deactivate", "-g", group, "-n", relay, "--revision", relay_v1)
        message = await ws.receive(timeout=90)
        if message.type not in (WSMsgType.CLOSE, WSMsgType.CLOSING, WSMsgType.CLOSED, WSMsgType.ERROR):
            raise RuntimeError(f"Expected old session to close after deactivation: {message.type}")
        print(f"Old relay deactivation closed the session: {message.type.name}.", flush=True)
        await ws.close()

        replacement, restored = await connect(http, args.url, token, session_id)
        if restored.get("restored", 0) < 2 or restored["revision"] != relay_v2:
            raise RuntimeError(f"Expected restored history on v2: {restored}")
        response = await say(replacement, "What was my secret test word? Answer in one word.")
        await replacement.close()
        if "cobalt" not in response["text"].lower():
            raise RuntimeError("Reconnected session did not recall the saved word")
        await az("revision", "activate", "-g", group, "-n", relay, "--revision", relay_v1)
        await wait_ready(group, relay, relay_v1)
        print("Reconnection restored the saved conversation; v1 is active for rollback.", flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--group", required=True)
    parser.add_argument("--front", required=True)
    parser.add_argument("--relay", required=True)
    parser.add_argument("--url", required=True)
    parser.add_argument("--token-file", required=True)
    asyncio.run(main(parser.parse_args()))
