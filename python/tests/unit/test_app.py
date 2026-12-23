import asyncio
import os
import unittest
from unittest.mock import patch

from aiohttp import web
from aiohttp.test_utils import TestClient, TestServer
from azure.core.exceptions import ResourceNotFoundError

import app


class HistoryTests(unittest.IsolatedAsyncioTestCase):
    def test_voice_settings_default_to_english(self):
        with patch.dict(os.environ, {}, clear=True):
            settings = app.voice_session_settings()
        self.assertEqual(settings["input_audio_transcription"]["language"], "en-US")
        self.assertEqual(settings["voice"]["name"], "en-US-AvaNeural")
        self.assertEqual(settings["instructions"], "Respond briefly and accurately. Remember the user's statements.")

    def test_voice_settings_support_japanese(self):
        with patch.dict(os.environ, {
            "VOICE_LANGUAGE": "ja-JP",
            "VOICE_NAME": "ja-JP-NanamiNeural",
            "VOICE_INSTRUCTIONS": "日本語で回答してください。",
        }, clear=True):
            settings = app.voice_session_settings()
        self.assertEqual(settings["input_audio_transcription"]["language"], "ja-JP")
        self.assertEqual(settings["voice"]["name"], "ja-JP-NanamiNeural")
        self.assertEqual(settings["instructions"], "日本語で回答してください。")

    def test_audio_requires_valid_base64_pcm16(self):
        self.assertEqual(app.decode_pcm_audio("AQACAA=="), b"\x01\x00\x02\x00")
        for invalid in ("not-base64", "", "AQID"):
            with self.subTest(invalid=invalid), self.assertRaises(ValueError):
                app.decode_pcm_audio(invalid)

    async def test_missing_blob_starts_empty(self):
        class Blob:
            async def download_blob(self):
                raise ResourceNotFoundError()

        self.assertEqual(await app.load_history(Blob()), [])

    async def test_existing_blob_is_loaded(self):
        class Download:
            async def readall(self):
                return b'[{"role":"user","text":"hello"}]'

        class Blob:
            async def download_blob(self):
                return Download()

        self.assertEqual(await app.load_history(Blob()), [{"role": "user", "text": "hello"}])


class FrontTests(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        async def relay(request):
            ws = web.WebSocketResponse()
            await ws.prepare(request)
            await ws.send_json({"type": "relay.ready", "revision": "relay-v1"})
            async for msg in ws:
                await ws.send_str(msg.data)
            return ws

        relay_app = web.Application()
        relay_app.router.add_get("/ws/{session_id}", relay)
        self.relay = TestServer(relay_app)
        await self.relay.start_server()
        self.env = patch.dict(os.environ, {
            "APP_MODE": "front",
            "TEST_TOKEN": "sample-token",
            "RELAY_URL": str(self.relay.make_url("")),
        })
        self.env.start()
        self.client = TestClient(TestServer(app.create_app()))
        await self.client.start_server()

    async def asyncTearDown(self):
        await self.client.close()
        await self.relay.close()
        self.env.stop()

    async def test_unauthorized_client_is_rejected(self):
        result = await self.client.get("/ws/abc")
        self.assertEqual(result.status, 401)

    async def test_bridge_and_revision_metadata(self):
        ws = await self.client.ws_connect("/ws/abc", headers={"Authorization": "Bearer sample-token"})
        self.assertEqual((await ws.receive_json())["type"], "front.ready")
        self.assertEqual((await ws.receive_json())["revision"], "relay-v1")
        await ws.send_json({"type": "ping"})
        self.assertEqual((await ws.receive_json())["type"], "ping")
        await ws.close()

    async def test_invalid_session_rejected(self):
        result = await self.client.get("/ws/not_valid", headers={"Authorization": "Bearer sample-token"})
        self.assertEqual(result.status, 400)


if __name__ == "__main__":
    unittest.main()
