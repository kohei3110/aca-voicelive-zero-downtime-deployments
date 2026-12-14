import hashlib
import json
import os
import time
import unittest
import uuid
from types import SimpleNamespace
from unittest.mock import AsyncMock, Mock, patch

from aiohttp import ClientSession, web
from aiohttp.test_utils import TestClient, TestServer
from azure.core.exceptions import AzureError

import feature_demo
import promote_release
from release_access import REVIEW_FLAG_KEY, Audience, ReleaseFlags, User

INTERNAL, EXTERNAL = "a" * 32, "b" * 32
USERS = json.dumps([
    {"id": name, "internal": internal, "token_sha256": hashlib.sha256(token.encode()).hexdigest()}
    for name, internal, token in [("employee", True, INTERNAL), ("customer", False, EXTERNAL)]
])


class ReleaseAccessTests(unittest.IsolatedAsyncioTestCase):
    async def client_for(self, environment):
        async def proxy(request, session_id, headers):
            return web.json_response({"id": session_id})

        application = web.Application()
        flags = Mock(
            enabled_for=Audience(True, 0).enabled_for, available=True,
            applied_at=None, last_error=None, interval=5,
        )
        application["release_flags"] = flags
        application["review_flags"] = Mock(
            enabled_for=Audience(True, 0).enabled_for, available=True,
        )
        with patch.dict(os.environ, {
            "RELEASE_ENVIRONMENT": environment, "RELEASE_USERS": USERS, "TEST_TOKEN": "relay-only",
        }):
            feature_demo.configure_front(application, proxy)
        application.on_startup.remove(feature_demo.setup_front)
        application.on_cleanup.remove(feature_demo.cleanup_front)
        client = TestClient(TestServer(application))
        await client.start_server()
        self.addAsyncCleanup(client.close)
        return client

    @staticmethod
    def bearer(token):
        return {"Authorization": f"Bearer {token}"}

    async def test_stg_rejects_external_user_for_page_api_login_and_socket(self):
        client = await self.client_for("stg")
        paths = ("/", "/api/demo/state/tenant-a", f"/api/demo/ws/tenant-a/{uuid.uuid4()}")
        for path in paths:
            response = await client.get(path, headers={**self.bearer(EXTERNAL), "X-Internal": "true"})
            self.assertEqual(response.status, 403)
        response = await client.post("/login", data={"token": EXTERNAL})
        self.assertEqual(response.status, 403)
        response = await client.get("/", allow_redirects=False)
        self.assertEqual((response.status, response.headers["Location"]), (303, "/login"))
        response = await client.post("/login", data={"token": INTERNAL}, allow_redirects=False)
        self.assertEqual(response.status, 303)
        self.assertTrue(response.cookies[feature_demo.COOKIE_NAME]["httponly"])
        response = await client.get("/api/demo/state/tenant-a")
        self.assertTrue((await response.json())["summary_available"])

    async def test_browser_login_preserves_same_origin_and_rejects_other_origins(self):
        client = await self.client_for("stg")
        page = await client.get("/login")
        self.assertEqual(page.headers["Referrer-Policy"], "same-origin")
        for origin in ("null", "https://example.invalid"):
            response = await client.post("/login", headers={"Origin": origin}, data={"token": INTERNAL})
            self.assertEqual(response.status, 403)
            self.assertEqual((await response.json())["error"], "invalid_origin")
        origin = str(client.make_url("/").origin())
        response = await client.post("/login", headers={"Origin": origin}, data={"token": INTERNAL},
                                     allow_redirects=False)
        self.assertEqual(response.status, 303)
        self.assertEqual(response.headers["Referrer-Policy"], "no-referrer")

    async def test_prod_flag_is_independent_from_access_entitlement_and_conversation_owner(self):
        client = await self.client_for("prod")
        with patch.dict(os.environ, {"TEST_TOKEN": "relay-only"}):
            response = await client.get("/api/demo/state/tenant-a", headers=self.bearer(EXTERNAL))
            self.assertEqual(response.status, 200)
            self.assertFalse((await response.json())["summary_available"])
            path = f"/api/demo/ws/tenant-a/{uuid.uuid4()}"
            ids = []
            for token in (INTERNAL, EXTERNAL, INTERNAL):
                response = await client.get(path, headers=self.bearer(token))
                ids.append((await response.json())["id"])
        self.assertEqual(ids[0], ids[2])
        self.assertNotEqual(ids[0], ids[1])
        response = await client.post(f"/api/demo/summary/tenant-c/{uuid.uuid4()}", headers=self.bearer(INTERNAL))
        self.assertEqual(response.status, 403)

    async def test_review_is_flag_gated_and_uses_owned_conversation(self):
        requests = []

        async def relay(request):
            requests.append((request.match_info["session_id"], request.headers.get("Authorization")))
            return web.json_response({"user_message_count": 2, "last_user_message": "Synthetic"})

        upstream = web.Application()
        upstream.router.add_get("/internal/review/{session_id}", relay)
        server = TestServer(upstream)
        await server.start_server()
        self.addAsyncCleanup(server.close)
        client = await self.client_for("prod")
        http = ClientSession()
        self.addAsyncCleanup(http.close)
        client.server.app["http"] = http
        session_id = str(uuid.uuid4())
        path = f"/api/demo/review/tenant-a/{session_id}"
        with patch.dict(os.environ, {"TEST_TOKEN": "relay-only", "RELAY_URL": str(server.make_url(""))}):
            denied = await client.get(path, headers=self.bearer(EXTERNAL))
            self.assertEqual(denied.status, 403)
            self.assertFalse(requests)
            allowed = await client.get(path, headers=self.bearer(INTERNAL))
            self.assertEqual(allowed.status, 200)
            self.assertEqual((await allowed.json())["user_message_count"], 2)
            owner_id = uuid.uuid5(uuid.NAMESPACE_URL, f"voice-demo:employee:{session_id}")
            self.assertEqual(requests, [(f"tenant-a-{owner_id}", "Bearer relay-only")])
            client.server.app["review_flags"] = Mock(enabled_for=lambda user: False, available=True)
            disabled = await client.get(path, headers=self.bearer(INTERNAL))
            self.assertEqual(disabled.status, 403)
            self.assertEqual(len(requests), 1)

    async def test_review_relay_uses_persisted_history_and_requires_auth(self):
        history = [
            {"role": "user", "text": "first"},
            {"role": "assistant", "text": "reply"},
            {"role": "user", "text": "last"},
        ]
        application = web.Application()
        application["storage"] = Mock()
        feature_demo.configure_relay(application, AsyncMock(), AsyncMock(return_value=history))
        client = TestClient(TestServer(application))
        await client.start_server()
        self.addAsyncCleanup(client.close)
        path = f"/internal/review/tenant-a-{uuid.uuid4()}"
        with patch.dict(os.environ, {"TEST_TOKEN": "relay-only", "CONVERSATION_CONTAINER": "conversations"}):
            self.assertEqual((await client.get(path)).status, 401)
            response = await client.get(path, headers=self.bearer("relay-only"))
            self.assertEqual(await response.json(), {"user_message_count": 2, "last_user_message": "last"})


class ReleaseFlagTests(unittest.IsolatedAsyncioTestCase):
    async def test_review_flag_failure_does_not_change_summary_flag(self):
        with patch.dict(os.environ, {"APPCONFIG_ENDPOINT": "https://flags.example"}), patch(
            "release_access.AzureAppConfigurationClient"
        ) as client:
            client.return_value.get_configuration_setting = AsyncMock(side_effect=[
                SimpleNamespace(value='{"internal":true,"external_percent":0}'), AzureError("offline"),
            ])
            summary = ReleaseFlags(Mock())
            review = ReleaseFlags(Mock(), REVIEW_FLAG_KEY)
            await summary.refresh()
            await review.refresh()
            self.assertTrue(summary.enabled_for(User("employee", True)))
            self.assertFalse(review.enabled_for(User("employee", True)))

    def test_external_rollout_is_deterministic_and_monotonic(self):
        users = [User(str(index), False) for index in range(500)]
        cohorts = [{user.id for user in users if Audience(True, percent).enabled_for(user)}
                   for percent in (0, 5, 50, 100)]
        self.assertEqual(cohorts[0], set())
        self.assertEqual(len(cohorts[-1]), len(users))
        self.assertTrue(cohorts[0] < cohorts[1] < cohorts[2] < cohorts[3])
        self.assertEqual(cohorts[1], {user.id for user in reversed(users) if Audience(True, 5).enabled_for(user)})

    async def test_refresh_error_or_expired_cache_disables_only_the_feature(self):
        with patch.dict(os.environ, {"APPCONFIG_ENDPOINT": "https://flags.example"}), patch(
            "release_access.AzureAppConfigurationClient"
        ) as client:
            fetch = AsyncMock(side_effect=[
                SimpleNamespace(value='{"internal":true,"external_percent":0}'), AzureError("offline"),
                None,
            ])
            client.return_value.get_configuration_setting = fetch
            flags = ReleaseFlags(Mock())
            user = User("employee", True)
            self.assertFalse(flags.enabled_for(user))
            await flags.refresh()
            self.assertTrue(flags.enabled_for(user))
            flags.expires = time.monotonic() - 1
            self.assertFalse(flags.enabled_for(user))
            await flags.refresh()
            self.assertFalse(flags.enabled_for(user))
            self.assertEqual(flags.last_error["type"], "AzureError")
            await flags.refresh()
            self.assertFalse(flags.enabled_for(user))
            self.assertEqual(flags.last_error["type"], "ValueError")


def revision(mode, suffix):
    name = f"voice-stg-{mode}--{suffix}"
    return {
        "name": name,
        "properties": {
            "active": True, "healthState": "Healthy", "fqdn": f"{name}.aca.example",
            "template": {
                "scale": {"minReplicas": 1, "maxReplicas": 2},
                "containers": [{
                    "env": [
                        {"name": "APP_MODE", "value": mode},
                        {"name": "RELEASE_ENVIRONMENT", "value": "stg"},
                        {"name": "FEATURE_DEMO_ENABLED", "value": "true"},
                        {"name": "TEST_TOKEN", "secretRef": "test-token"},
                        {"name": "RELAY_URL", "value": "https://voice-stg-relay--bootstrap.aca.example"},
                    ],
                    "probes": [{"type": kind, "httpGet": {"path": path}}
                               for kind, path in [("Startup", "/health"), ("Readiness", "/ready")]],
                }],
            },
        },
    }


class PromotionTests(unittest.IsolatedAsyncioTestCase):
    def setUp(self):
        self.image = "registry.example/voice-app@sha256:" + "a" * 64
        self.suffix = "rel-123-1"
        env = patch.dict(os.environ, {
            "IMAGE": self.image, "RELEASE": self.suffix, "RELEASE_ENVIRONMENT": "stg",
            "SMOKE_INTERNAL_TOKEN": INTERNAL, "SMOKE_EXTERNAL_TOKEN": EXTERNAL,
        })
        env.start()
        self.addCleanup(env.stop)
        self.front, self.relay = [self.target(mode) for mode in ("front", "relay")]
        targets = patch("promote_release.Target", side_effect=[self.front, self.relay])
        path = patch("promote_release.Path")
        self.record = path.start().return_value.write_text
        self.addCleanup(path.stop)
        targets.start()
        self.addCleanup(targets.stop)

    def target(self, mode):
        old, new = revision(mode, "bootstrap"), revision(mode, self.suffix)
        return SimpleNamespace(
            name=f"voice-stg-{mode}", serving=AsyncMock(return_value=old["name"]),
            revision=AsyncMock(return_value=old), prepare=AsyncMock(return_value=new),
            serves_from=AsyncMock(return_value=True), switch=AsyncMock(), verify_public_route=AsyncMock(),
        )

    async def test_failed_candidate_smoke_keeps_both_old_revisions_serving(self):
        with patch("promote_release.smoke", side_effect=RuntimeError("candidate smoke failed")):
            with self.assertRaisesRegex(RuntimeError, "candidate smoke failed"):
                await promote_release.main()
        self.front.switch.assert_not_awaited()
        self.relay.switch.assert_not_awaited()

    async def test_success_smokes_pair_with_same_digest_before_switch_and_records_promotion(self):
        async def smoke(*args):
            self.front.switch.assert_not_awaited()
            self.relay.switch.assert_not_awaited()
            self.assertEqual(args[1:3], (f"{self.front.name}--{self.suffix}", f"{self.relay.name}--{self.suffix}"))

        with patch("promote_release.smoke", side_effect=smoke):
            await promote_release.main()
        self.assertEqual(self.front.prepare.await_args.args[2], self.image)
        self.assertEqual(self.relay.prepare.await_args.args[2], self.image)
        self.assertIn(f"{self.relay.name}--{self.suffix}.", self.front.prepare.await_args.args[4])
        self.front.switch.assert_awaited_once()
        self.relay.switch.assert_awaited_once()
        self.assertEqual(json.loads(self.record.call_args.args[0])["status"], "promoted")

    def test_candidate_rejects_wrong_environment_and_preserves_secret_reference(self):
        old = revision("front", "bootstrap")
        with self.assertRaisesRegex(ValueError, "RELEASE_ENVIRONMENT"):
            promote_release.candidate_template(old, "front", "prod", self.image, self.suffix)
        template = promote_release.candidate_template(old, "front", "stg", self.image, self.suffix)
        self.assertIn({"name": "TEST_TOKEN", "secretRef": "test-token"}, template["containers"][0]["env"])


class ReplicaReadinessTests(unittest.IsolatedAsyncioTestCase):
    async def test_switch_patches_only_traffic_and_preserves_existing_label(self):
        baseline, candidate = revision("front", "bootstrap"), revision("front", "rel-123-1")
        baseline["properties"]["replicas"] = 1
        old, new = baseline["name"], candidate["name"]
        app = {"id": "/app", "properties": {"configuration": {
            "activeRevisionsMode": "Multiple",
            "ingress": {"targetPortHttpScheme": "http", "traffic": [
                {"revisionName": old, "label": "baseline", "weight": 100},
            ]},
        }}}
        with patch.dict(os.environ, {
            "FRONT_APP": "voice-stg-front", "AZURE_SUBSCRIPTION_ID": "sub", "RESOURCE_GROUP": "stg",
        }):
            target = promote_release.Target("front")
        with (
            patch("promote_release.az", return_value=app),
            patch("promote_release.arm_patch") as update,
            patch.object(target, "revision", side_effect=[baseline, candidate]),
            patch.object(target, "has_capacity", return_value=True),
            patch.object(target, "serving", return_value=new),
        ):
            await target.switch(old, new)
        update.assert_awaited_once_with("/app", {"properties": {"configuration": {"ingress": {
            "traffic": [
                {"revisionName": old, "label": "baseline", "weight": 0},
                {"revisionName": new, "weight": 100},
            ],
        }}}})

    async def test_reported_replica_count_does_not_replace_startup_and_readiness_checks(self):
        candidate = revision("front", "rel-123-1")
        candidate["properties"].update(provisioningState="Provisioned", replicas=2)
        replicas = [
            {"properties": {"containers": [{"started": True, "ready": True}]}},
            {"properties": {"containers": [{"started": True, "ready": False}]}},
        ]
        with patch.dict(os.environ, {
            "FRONT_APP": "voice-stg-front", "AZURE_SUBSCRIPTION_ID": "sub", "RESOURCE_GROUP": "stg",
        }):
            target = promote_release.Target("front")
        with patch("promote_release.az", return_value=replicas):
            self.assertFalse(await target.has_capacity(candidate, 2))
            self.assertTrue(await target.has_capacity(candidate, 1))
