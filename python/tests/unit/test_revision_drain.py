import asyncio
import json
import os
import unittest
from types import SimpleNamespace
from unittest.mock import AsyncMock, patch

from aiohttp import ClientSession, web
from aiohttp.test_utils import TestClient, TestServer
from azure.core.exceptions import ResourceExistsError, ResourceModifiedError, ResourceNotFoundError

import app
import retire_revision
from revision_drain import RevisionDrain


class MemoryBlob:
    def __init__(self):
        self.content = None
        self.etag = 0
        self.ambiguous_write = False

    async def download_blob(self):
        if self.content is None:
            raise ResourceNotFoundError()
        content = self.content
        etag = self.etag
        await asyncio.sleep(0)
        return SimpleNamespace(
            readall=AsyncMock(return_value=content), properties=SimpleNamespace(etag=etag)
        )

    async def upload_blob(self, content, overwrite, etag=None, match_condition=None):
        if not overwrite and self.content is not None:
            raise ResourceExistsError()
        if overwrite and etag != self.etag:
            raise ResourceModifiedError()
        self.content = content
        self.etag += 1
        if self.ambiguous_write:
            self.ambiguous_write = False
            raise ResourceModifiedError()


class DrainTests(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        self.blob = MemoryBlob()
        self.storage = SimpleNamespace(get_blob_client=lambda *_: self.blob)
        self.drain = RevisionDrain(self.storage, "front--v1")
        await self.drain.initialize()

    async def test_shared_admission_and_drain_are_atomic(self):
        other_replica = RevisionDrain(self.storage, "front--v1")
        outcomes = await asyncio.gather(
            self.drain.enter("first"),
            other_replica.enter("second"),
            self.drain.begin(),
        )
        self.assertEqual(
            (await self.drain.status())["active"], sum(outcome is True for outcome in outcomes[:2])
        )
        self.assertFalse(await other_replica.enter("late"))
        await self.drain.leave("first")
        await other_replica.leave("second")
        self.assertEqual(await self.drain.status(), {"draining": True, "active": 0})

    async def test_restart_preserves_drain_and_unfinished_sessions(self):
        await self.drain.enter("unfinished")
        await self.drain.begin()
        restarted = RevisionDrain(self.storage, "front--v1")
        await restarted.initialize()
        self.assertFalse(await restarted.enter("new"))
        self.assertEqual(await restarted.status(), {"draining": True, "active": 1})

    async def test_ambiguous_writes_do_not_duplicate_or_remove_other_sessions(self):
        self.blob.ambiguous_write = True
        await self.drain.enter("first")
        await self.drain.enter("second")
        self.assertEqual((await self.drain.status())["active"], 2)
        self.blob.ambiguous_write = True
        await self.drain.leave("first")
        self.assertEqual((await self.drain.status())["active"], 1)

    async def test_invalid_or_missing_state_is_not_treated_as_empty(self):
        self.blob.content = '{"draining": false, "sessions": ["duplicate", "duplicate"]}'
        with self.assertRaises(ValueError):
            await self.drain.status()
        self.blob.content = None
        with self.assertRaises(ResourceNotFoundError):
            await self.drain.status()

    async def test_existing_websocket_survives_drain_new_connections_are_rejected(self):
        async def socket(request):
            ws = web.WebSocketResponse()
            await ws.prepare(request)
            async for message in ws:
                await ws.send_str(message.data)
            return ws

        relay = web.Application()
        relay.router.add_get("/ws/conversation", socket)
        async with TestServer(relay) as upstream:
            with patch.dict(os.environ, {
                "APP_MODE": "front", "TEST_TOKEN": "sample-token",
                "RELAY_URL": str(upstream.make_url("")),
            }, clear=True):
                application = app.create_app()
                application["drain"] = self.drain
                async with TestClient(TestServer(application)) as client:
                    ws = await client.ws_connect(
                        "/ws/conversation", headers={"Authorization": "Bearer sample-token"}
                    )
                    self.assertEqual((await ws.receive_json())["type"], "front.ready")
                    self.assertEqual((await self.drain.status())["active"], 1)
                    await self.drain.begin()
                    self.assertEqual((await client.get("/ready")).status, 503)
                    self.assertEqual((await client.get("/health")).status, 200)
                    result = await client.get("/ws/conversation")
                    self.assertEqual(result.status, 503)
                    self.assertEqual(result.headers["Retry-After"], "5")
                    await ws.send_str("still connected")
                    self.assertEqual(await ws.receive_str(timeout=1), "still connected")
                    await ws.close()
                    async with asyncio.timeout(1):
                        while (await self.drain.status())["active"]:
                            await asyncio.sleep(0.001)

    async def test_request_remains_registered_until_upstream_cleanup_finishes(self):
        finishing = asyncio.Event()
        release = asyncio.Event()
        application = web.Application(middlewares=[app.drain_requests])
        application["drain"] = self.drain

        async def handler(_request):
            try:
                raise web.HTTPBadGateway()
            finally:
                finishing.set()
                await release.wait()

        application.router.add_post("/internal/summary/example", handler)
        async with TestClient(TestServer(application)) as client:
            task = asyncio.create_task(client.post("/internal/summary/example"))
            await finishing.wait()
            await self.drain.begin()
            self.assertEqual((await self.drain.status())["active"], 1)
            release.set()
            self.assertEqual((await task).status, 502)
            self.assertEqual((await self.drain.status())["active"], 0)

    async def test_relay_keeps_voice_live_connection_and_saves_turn_during_drain(self):
        voice_closed = asyncio.Event()

        async def voice(request):
            ws = web.WebSocketResponse()
            await ws.prepare(request)
            await ws.send_json({"type": "session.created"})
            try:
                async for message in ws:
                    event = json.loads(message.data)
                    if event["type"] == "session.update":
                        await ws.send_json({"type": "session.updated"})
                    elif event["type"] == "conversation.item.create":
                        await ws.send_json({"type": "conversation.item.created"})
                    elif event["type"] == "response.create":
                        await ws.send_json({"type": "response.text.done", "text": "Still here"})
                        await ws.send_json({"type": "response.done", "response": {"status": "completed"}})
            finally:
                voice_closed.set()
            return ws

        blob = SimpleNamespace(
            download_blob=AsyncMock(side_effect=ResourceNotFoundError()),
            upload_blob=AsyncMock(),
        )

        async def setup(application):
            application["http"] = ClientSession()
            application["credential"] = SimpleNamespace(
                get_token=AsyncMock(return_value=SimpleNamespace(token="sample-token")),
                close=AsyncMock(),
            )
            application["storage"] = SimpleNamespace(
                get_blob_client=lambda *_: blob, close=AsyncMock(),
            )
            application["drain"] = self.drain

        service = web.Application()
        service.router.add_get("/voice-live/realtime", voice)
        async with TestServer(service) as upstream:
            with (
                patch.dict(os.environ, {
                    "APP_MODE": "relay", "VOICE_ENDPOINT": str(upstream.make_url("")),
                    "VOICE_MODEL": "test",
                }, clear=True),
                patch.object(app, "setup", setup),
            ):
                async with TestClient(TestServer(app.create_app())) as client:
                    ws = await client.ws_connect("/ws/conversation")
                    self.assertEqual((await ws.receive_json())["type"], "relay.ready")
                    await self.drain.begin()
                    self.assertEqual((await client.get("/ws/another")).status, 503)
                    self.assertFalse(voice_closed.is_set())
                    await ws.send_json({"type": "say", "text": "Are you there?"})
                    self.assertEqual((await ws.receive_json())["text"], "Still here")
                    saved = json.loads(blob.upload_blob.call_args.args[0])
                    self.assertEqual(saved[-1], {"role": "assistant", "text": "Still here"})
                    self.assertEqual((await self.drain.status())["active"], 1)
                    await ws.close()
                    async with asyncio.timeout(1):
                        await voice_closed.wait()
                        while (await self.drain.status())["active"]:
                            await asyncio.sleep(0.001)

    async def test_storage_failure_rejects_new_work(self):
        application = web.Application(middlewares=[app.drain_requests])
        application["drain"] = self.drain
        handler = AsyncMock(return_value=web.Response())
        application.router.add_get("/ws/example", handler)
        self.blob.content = None
        async with TestClient(TestServer(application)) as client:
            with self.assertLogs("voice-poc", level="ERROR"):
                self.assertEqual((await client.get("/ws/example")).status, 503)
        handler.assert_not_awaited()


class RetirementTests(unittest.IsolatedAsyncioTestCase):
    def setUp(self):
        self.args = SimpleNamespace(
            subscription="approved-subscription",
            group="test", app="front", old_revision="front--v1", new_revision="front--v2",
            storage_url="https://example.blob.core.windows.net",
            container="revision-drains", timeout=1, poll_interval=0.001,
        )
        self.old_blob = MemoryBlob()
        self.new_blob = MemoryBlob()
        self.storage = SimpleNamespace(
            get_blob_client=lambda container, name: (
                self.old_blob if name == "front--v1.json" else self.new_blob
            )
        )
        self.old_drain = RevisionDrain(self.storage, "front--v1")
        self.new_drain = RevisionDrain(self.storage, "front--v2")
        self.traffic = [{"revisionName": "front--v2", "weight": 100}]
        self.events = []

    async def cli(self, *args):
        self.events.append(args)
        if args[0] == "show":
            return {"properties": {"configuration": {
                "activeRevisionsMode": "Multiple", "ingress": {"traffic": self.traffic},
            }}}
        if args[:2] == ("revision", "show"):
            return {"properties": {
                "active": True, "healthState": "Healthy", "replicas": 2,
                "template": {"containers": [{"env": [
                    {"name": "APP_MODE", "value": "front"},
                    {"name": "DRAIN_STORAGE_URL", "value": self.args.storage_url},
                ]}]},
            }}
        if args[:2] == ("revision", "deactivate"):
            self.assertEqual(await self.old_drain.status(), {"draining": True, "active": 0})

    async def prepare(self):
        await self.old_drain.initialize()
        await self.new_drain.initialize()

    def deactivations(self):
        return [event for event in self.events if event[:2] == ("revision", "deactivate")]

    async def test_retires_only_after_existing_session_finishes(self):
        await self.prepare()
        await self.old_drain.enter("ongoing")
        with patch.object(retire_revision, "az", side_effect=self.cli):
            task = asyncio.create_task(retire_revision.retire(self.args, self.storage))
            async with asyncio.timeout(1):
                while not (await self.old_drain.status())["draining"]:
                    await asyncio.sleep(0.001)
            self.assertFalse(self.deactivations())
            self.assertFalse(await self.old_drain.enter("late"))
            await self.old_drain.leave("ongoing")
            await task
        self.assertEqual(len(self.deactivations()), 1)
        self.assertTrue(any(event[:3] == ("ingress", "traffic", "set") for event in self.events))
        for event in self.events:
            self.assertEqual(event[event.index("--subscription") + 1], "approved-subscription")

    async def test_timeout_keeps_old_revision_active_and_draining(self):
        await self.prepare()
        await self.old_drain.enter("ongoing")
        self.args.timeout = 0.01
        with patch.object(retire_revision, "az", side_effect=self.cli):
            with self.assertRaises(TimeoutError):
                await retire_revision.retire(self.args, self.storage)
        self.assertFalse(self.deactivations())
        self.assertEqual(await self.old_drain.status(), {"draining": True, "active": 1})

    async def test_uninstrumented_old_revision_is_not_retired(self):
        await self.new_drain.initialize()
        with patch.object(retire_revision, "az", side_effect=self.cli):
            with self.assertRaises(ResourceNotFoundError):
                await retire_revision.retire(self.args, self.storage)
        self.assertFalse(any(event[:3] == ("ingress", "traffic", "set") for event in self.events))
        self.assertFalse(self.deactivations())

    async def test_changed_traffic_or_draining_replacement_blocks_retirement(self):
        await self.prepare()
        self.traffic = [{"revisionName": "front--v1", "weight": 100}]
        with patch.object(retire_revision, "az", side_effect=self.cli):
            with self.assertRaises(RuntimeError):
                await retire_revision.retire(self.args, self.storage)
        self.assertFalse(self.deactivations())
        await self.new_drain.begin()
        with patch.object(retire_revision, "az", side_effect=self.cli):
            with self.assertRaises(ValueError):
                await retire_revision.retire(self.args, self.storage)
        self.assertFalse(self.deactivations())


if __name__ == "__main__":
    unittest.main()
