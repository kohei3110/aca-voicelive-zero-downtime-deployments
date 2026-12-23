import asyncio
import os
import unittest
import uuid
from types import SimpleNamespace
from unittest.mock import AsyncMock, patch

from aiohttp import ClientSession, web
from aiohttp.test_utils import TestClient, TestServer
from azure.core.exceptions import AzureError

import feature_demo as demo
import demo_control
import app


def configuration(audience="pilot"):
    return {
        "feature_management": {
            "feature_flags": [
                {
                    "id": demo.SUMMARY_FLAG,
                    "enabled": audience != "off",
                    "conditions": {"client_filters": [{
                        "name": "Microsoft.Targeting",
                        "parameters": {"Audience": {
                            "Users": ["tenant-a"] if audience == "pilot" else [],
                            "Groups": [],
                            "DefaultRolloutPercentage": 100 if audience == "all" else 0,
                        }},
                    }]},
                },
                {"id": demo.SUMMARY_FAILURE, "enabled": False},
                {"id": demo.APP_FAILURE, "enabled": False},
            ]
        }
    }


class FlagTests(unittest.IsolatedAsyncioTestCase):
    def test_pilot_targets_a_but_not_b_or_c(self):
        cache = demo.FlagCache(configuration(), "v2")
        self.assertTrue(cache.state("tenant-a")["summary_available"])
        self.assertFalse(cache.state("tenant-b")["summary_flag"])
        self.assertFalse(cache.state("tenant-c")["summary_available"])

    def test_public_rollout_does_not_grant_an_entitlement(self):
        cache = demo.FlagCache(configuration("all"), "v2")
        self.assertTrue(cache.state("tenant-b")["summary_available"])
        self.assertTrue(cache.state("tenant-c")["summary_flag"])
        self.assertFalse(cache.state("tenant-c")["summary_available"])

    def test_refresh_rebuilds_evaluation_after_a_flag_change(self):
        config = configuration()
        cache = demo.FlagCache(config, "v2")
        self.assertTrue(cache.state("tenant-a")["summary_available"])
        config["feature_management"]["feature_flags"][0]["enabled"] = False
        cache.refreshed()
        self.assertFalse(cache.state("tenant-a")["summary_available"])

    async def test_refresh_failure_is_visible_while_retaining_cached_flags(self):
        cache = demo.FlagCache(configuration(), "v2")
        await cache.refresh_failed(AzureError("test outage"))
        result = cache.state("tenant-a")
        self.assertTrue(result["summary_available"])
        self.assertEqual(result["last_refresh_error"]["type"], "AzureError")


class OperatorTests(unittest.TestCase):
    def test_flag_write_uses_the_approved_subscription_not_the_implicit_default(self):
        settings = {"subscription": "approved-subscription", "app_config_endpoint": "https://demo.azconfig.io"}
        with (
            patch.object(demo_control, "AzureCliCredential") as credential,
            patch.object(demo_control, "AzureAppConfigurationClient") as client,
        ):
            demo_control.set_audience(settings, "pilot")
        credential.assert_called_once_with(
            subscription="approved-subscription", process_timeout=30
        )
        setting = client.return_value.__enter__.return_value.set_configuration_setting.call_args.args[0]
        self.assertEqual(setting.key, f".appconfig.featureflag/{demo.SUMMARY_FLAG}")
        self.assertEqual(setting.label, "demo")


class VoiceConnectionTests(unittest.IsolatedAsyncioTestCase):
    async def test_idle_voice_connection_keeps_processing_heartbeat_pongs(self):
        async def upstream(request):
            ws = web.WebSocketResponse()
            await ws.prepare(request)
            await ws.send_json({"type": "session.created"})
            async for _message in ws:
                await ws.send_json({"type": "probe.ok"})
            return ws

        service = web.Application()
        service.router.add_get("/voice-live/realtime", upstream)
        server = TestServer(service)
        await server.start_server()
        try:
            async with ClientSession() as http:
                connect = http.ws_connect

                def fast_heartbeat(*args, **kwargs):
                    kwargs["heartbeat"] = 0.1
                    return connect(*args, **kwargs)

                credential = SimpleNamespace(get_token=AsyncMock(return_value=SimpleNamespace(token="test-token")))
                with (
                    patch.dict(os.environ, {"VOICE_ENDPOINT": str(server.make_url("")), "VOICE_MODEL": "test"}),
                    patch.object(http, "ws_connect", side_effect=fast_heartbeat),
                ):
                    async with app.voice_connection({"http": http, "credential": credential}) as voice:
                        await asyncio.sleep(0.4)
                        await voice.send_json({"type": "probe"})
                        self.assertEqual((await app.receive_event(voice))["type"], "probe.ok")
        finally:
            await server.close()


class DemoApiTests(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        self.env = patch.dict(os.environ, {"TEST_TOKEN": "sample-token"})
        self.env.start()
        self.headers = {"Authorization": "Bearer sample-token"}
        self.session_id = str(uuid.uuid4())
        self.config = configuration()
        self.upstream_calls = []

        async def upstream_summary(request):
            self.upstream_calls.append({
                "session_id": request.match_info["session_id"],
                "authorization": request.headers.get("Authorization"),
            })
            return web.json_response({"summary": "Synthetic summary", "source": "test relay"})

        relay = web.Application()
        relay.router.add_post("/internal/summary/{session_id}", upstream_summary)
        self.relay = TestServer(relay)
        await self.relay.start_server()
        self.relay_env = patch.dict(os.environ, {"RELAY_URL": str(self.relay.make_url(""))})
        self.relay_env.start()
        self.http = ClientSession()
        self.application = web.Application()
        self.application["http"] = self.http
        self.application["demo_flags"] = demo.FlagCache(self.config, "v2")

        async def proxy(_request, session_id, headers=None):
            return web.json_response({"session_id": session_id})

        demo.configure_front(self.application, proxy)
        self.application.on_startup.remove(demo.setup_front)
        self.application.on_cleanup.remove(demo.cleanup_front)
        self.client = TestClient(TestServer(self.application))
        await self.client.start_server()

    async def asyncTearDown(self):
        await self.client.close()
        await self.http.close()
        await self.relay.close()
        self.relay_env.stop()
        self.env.stop()

    def summary_url(self, tenant="tenant-a"):
        return f"/api/demo/summary/{tenant}/{self.session_id}"

    async def test_api_requires_authentication_and_rejects_cross_origin(self):
        result = await self.client.get("/api/demo/state/tenant-a")
        self.assertEqual(result.status, 401)
        result = await self.client.get(
            "/api/demo/state/tenant-a", headers={"Authorization": "Bearer 無効なトークン"}
        )
        self.assertEqual(result.status, 401)
        result = await self.client.get(
            "/api/demo/state/tenant-a", headers={**self.headers, "Origin": "https://evil.example"}
        )
        self.assertEqual(result.status, 403)

    async def test_login_uses_an_http_only_cookie_without_echoing_token(self):
        result = await self.client.post("/api/demo/login", headers=self.headers)
        self.assertEqual(result.status, 200)
        self.assertTrue(result.cookies[demo.COOKIE_NAME]["httponly"])
        self.assertEqual(result.cookies[demo.COOKIE_NAME]["samesite"], "Strict")
        self.assertNotIn("sample-token", await result.text())

    async def test_contract_and_rollout_are_enforced_on_summary_api(self):
        for tenant, status in (("tenant-b", 409), ("tenant-c", 403)):
            result = await self.client.post(self.summary_url(tenant), headers=self.headers)
            self.assertEqual(result.status, status)
        self.assertEqual(self.upstream_calls, [])

    async def test_summary_reads_only_the_selected_tenant_conversation(self):
        result = await self.client.post(self.summary_url(), headers=self.headers)
        self.assertEqual(result.status, 200)
        self.assertEqual(self.upstream_calls[0]["session_id"], f"tenant-a-{self.session_id}")
        self.assertEqual(self.upstream_calls[0]["authorization"], "Bearer sample-token")
        self.assertEqual((await result.json())["tenant_id"], "tenant-a")

    async def test_disabling_flag_blocks_direct_summary_requests(self):
        self.config["feature_management"]["feature_flags"][0]["enabled"] = False
        result = await self.client.post(self.summary_url(), headers=self.headers)
        self.assertEqual(result.status, 409)
        self.assertEqual((await result.json())["error"], "feature_disabled")
        self.assertEqual(self.upstream_calls, [])

    async def test_summary_failure_does_not_break_normal_conversation(self):
        self.config["feature_management"]["feature_flags"][1]["enabled"] = True
        result = await self.client.post(self.summary_url(), headers=self.headers)
        self.assertEqual(result.status, 503)
        result = await self.client.get(
            f"/api/demo/ws/tenant-a/{self.session_id}", headers=self.headers
        )
        self.assertEqual(result.status, 200)
        self.assertEqual((await result.json())["session_id"], f"tenant-a-{self.session_id}")
        result = await self.client.get("/api/demo/probe/tenant-a", headers=self.headers)
        self.assertEqual(result.status, 200)

    async def test_app_failure_affects_v2_but_not_v1_baseline(self):
        self.config["feature_management"]["feature_flags"][2]["enabled"] = True
        result = await self.client.get("/api/demo/probe/tenant-a", headers=self.headers)
        self.assertEqual(result.status, 503)
        self.application["demo_flags"].release = "v1"
        result = await self.client.get("/api/demo/probe/tenant-a", headers=self.headers)
        self.assertEqual(result.status, 200)
        result = await self.client.post(self.summary_url(), headers=self.headers)
        self.assertEqual(result.status, 409)
        self.assertEqual((await result.json())["error"], "baseline_release")

    async def test_unknown_tenant_and_invalid_session_are_rejected(self):
        result = await self.client.get("/api/demo/state/unknown", headers=self.headers)
        self.assertEqual(result.status, 404)
        result = await self.client.post("/api/demo/summary/tenant-a/not-a-uuid", headers=self.headers)
        self.assertEqual(result.status, 400)

    async def test_missing_flag_is_an_explicit_configuration_error(self):
        self.config["feature_management"]["feature_flags"].pop()
        result = await self.client.get("/api/demo/state/tenant-a", headers=self.headers)
        self.assertEqual(result.status, 503)
        self.assertEqual((await result.json())["error"], "invalid_configuration")


if __name__ == "__main__":
    unittest.main()
