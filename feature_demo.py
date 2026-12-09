"""Isolated App Configuration demo routes; never enabled on the existing apps."""

import asyncio
import hmac
import logging
import os
import uuid
from contextlib import suppress
from datetime import datetime, timezone
from pathlib import Path
from urllib.parse import urlsplit

from aiohttp import ClientError, web
from azure.appconfiguration.provider import SettingSelector
from azure.appconfiguration.provider.aio import load
from azure.core.exceptions import AzureError
from azure.identity.aio import DefaultAzureCredential, ManagedIdentityCredential
from featuremanagement import FeatureManager, TargetingContext, TargetingFilter

LOG = logging.getLogger("voice-poc.feature-demo")
SUMMARY_FLAG = "VoiceDemo.Summary"
SUMMARY_FAILURE = "VoiceDemo.SummaryFailure"
APP_FAILURE = "VoiceDemo.AppFailure"
REQUIRED_FLAGS = {SUMMARY_FLAG, SUMMARY_FAILURE, APP_FAILURE}
COOKIE_NAME = "feature_demo_session"
TENANTS = {
    "tenant-a": {"name": "A社", "entitled": True},
    "tenant-b": {"name": "B社", "entitled": True},
    "tenant-c": {"name": "C社", "entitled": False},
}


def utc_now():
    return datetime.now(timezone.utc).isoformat()


def api_error(status, code, message):
    return web.json_response({"error": code, "message": message}, status=status)


def authenticated(request):
    expected = os.environ["TEST_TOKEN"]
    authorization = request.headers.get("Authorization")
    if authorization is not None:
        return hmac.compare_digest(authorization.encode(), f"Bearer {expected}".encode())
    return hmac.compare_digest(request.cookies.get(COOKIE_NAME, "").encode(), expected.encode())


def same_origin(request):
    origin = request.headers.get("Origin")
    if not origin:
        return True
    parsed = urlsplit(origin)
    local = request.host.split(":")[0] in ("localhost", "127.0.0.1")
    return parsed.netloc == request.host and (parsed.scheme == "https" or (local and parsed.scheme == "http"))


@web.middleware
async def demo_auth(request, handler):
    if request.path not in ("/", "/health", "/ready"):
        if not same_origin(request):
            return api_error(403, "invalid_origin", "Cross-origin demo access is not allowed")
        if not authenticated(request):
            return api_error(401, "unauthorized", "Enter the protected demo access token")
    response = await handler(request)
    response.headers["Cache-Control"] = "no-store"
    response.headers["X-Content-Type-Options"] = "nosniff"
    response.headers["Referrer-Policy"] = "no-referrer"
    response.headers["X-Frame-Options"] = "DENY"
    return response


def tenant_from(request):
    tenant_id = request.match_info["tenant_id"]
    if tenant_id not in TENANTS:
        raise web.HTTPNotFound(text="Unknown synthetic tenant")
    return tenant_id


def conversation_id(request):
    session_id = request.match_info["session_id"]
    try:
        parsed = uuid.UUID(session_id)
    except ValueError as error:
        raise web.HTTPBadRequest(text="Expected a UUID conversation ID") from error
    if str(parsed) != session_id:
        raise web.HTTPBadRequest(text="Expected a canonical UUID conversation ID")
    return f"{tenant_from(request)}-{session_id}"


class FlagCache:
    def __init__(self, configuration, release, interval=5):
        if release not in ("v1", "v2"):
            raise ValueError("DEMO_RELEASE must be v1 or v2")
        self.configuration = configuration
        self.release = release
        self.interval = interval
        self.applied_at = utc_now()
        self.last_error = None
        self.manager = FeatureManager(configuration, feature_filters=[TargetingFilter()])

    def validate(self):
        definitions = self.configuration["feature_management"]["feature_flags"]
        names = set(definitions) if isinstance(definitions, dict) else {flag["id"] for flag in definitions}
        missing = REQUIRED_FLAGS - names
        if missing:
            raise ValueError(f"Missing demo feature flags: {', '.join(sorted(missing))}")

    def refreshed(self):
        self.validate()
        self.manager = FeatureManager(self.configuration, feature_filters=[TargetingFilter()])
        self.applied_at = utc_now()
        self.last_error = None
        LOG.info("Feature configuration changed; applied_at=%s", self.applied_at)

    async def refresh_failed(self, error):
        self.last_error = {"type": type(error).__name__, "at": utc_now()}
        LOG.error("Feature refresh failed; retaining cached flags; error=%s", type(error).__name__)

    def state(self, tenant_id):
        self.validate()
        tenant = TENANTS[tenant_id]
        context = TargetingContext(user_id=tenant_id, groups=["demo-tenants"])
        flags = {
            name: self.manager.is_enabled(name, context)
            for name in sorted(REQUIRED_FLAGS)
        }
        implemented = self.release == "v2"
        return {
            "tenant_id": tenant_id,
            "tenant_name": tenant["name"],
            "entitled": tenant["entitled"],
            "release": self.release,
            "revision": os.getenv("CONTAINER_APP_REVISION", "local"),
            "summary_implemented": implemented,
            "summary_flag": flags[SUMMARY_FLAG],
            "summary_available": implemented and tenant["entitled"] and flags[SUMMARY_FLAG],
            "summary_failure": implemented and flags[SUMMARY_FAILURE],
            "app_failure": implemented and flags[APP_FAILURE],
            "configuration_applied_at": self.applied_at,
            "last_refresh_error": self.last_error,
            "refresh_interval_seconds": self.interval,
            "flags": flags,
        }


async def refresh_loop(cache):
    while True:
        await asyncio.sleep(1)
        try:
            await cache.configuration.refresh()
        except (AzureError, ValueError, KeyError, TypeError) as error:
            await cache.refresh_failed(error)


async def setup_front(application):
    credential = (
        ManagedIdentityCredential(client_id=os.environ["AZURE_CLIENT_ID"])
        if os.getenv("IDENTITY_ENDPOINT")
        else DefaultAzureCredential()
    )
    release = os.environ["DEMO_RELEASE"]
    interval = int(os.getenv("FEATURE_REFRESH_SECONDS", "5"))
    if interval < 1:
        raise ValueError("FEATURE_REFRESH_SECONDS must be at least one")
    cache = FlagCache({}, release, interval)
    try:
        configuration = await load(
            endpoint=os.environ["APPCONFIG_ENDPOINT"],
            credential=credential,
            selects=[SettingSelector(key_filter="VoiceDemo:None")],
            feature_flag_enabled=True,
            feature_flag_selectors=[SettingSelector(key_filter="VoiceDemo.*", label_filter="demo")],
            feature_flag_refresh_enabled=True,
            refresh_interval=interval,
            on_refresh_success=cache.refreshed,
            on_refresh_error=cache.refresh_failed,
        )
    except (AzureError, ValueError):
        await credential.close()
        raise
    cache.configuration = configuration
    cache.manager = FeatureManager(configuration, feature_filters=[TargetingFilter()])
    try:
        cache.validate()
    except (ValueError, KeyError, TypeError):
        await configuration.close()
        await credential.close()
        raise
    application["demo_flags"] = cache
    application["demo_credential"] = credential
    application["demo_refresh_task"] = asyncio.create_task(refresh_loop(cache))


async def cleanup_front(application):
    task = application.get("demo_refresh_task")
    if task:
        task.cancel()
        with suppress(asyncio.CancelledError):
            await task
        await application["demo_flags"].configuration.close()
        await application["demo_credential"].close()


def feature_state(request, tenant_id):
    try:
        return request.app["demo_flags"].state(tenant_id)
    except (ValueError, KeyError, TypeError) as error:
        LOG.exception("Invalid demo feature configuration")
        raise web.HTTPServiceUnavailable(
            text='{"error":"invalid_configuration","message":"Check App Configuration and server logs"}',
            content_type="application/json",
        ) from error


async def index(_request):
    return web.FileResponse(Path(__file__).with_name("demo.html"))


async def login(request):
    response = web.json_response({"authenticated": True})
    local = request.host.split(":")[0] in ("localhost", "127.0.0.1")
    response.set_cookie(
        COOKIE_NAME, os.environ["TEST_TOKEN"], httponly=True, secure=not local,
        samesite="Strict", max_age=3600, path="/",
    )
    return response


async def logout(_request):
    response = web.json_response({"authenticated": False})
    response.del_cookie(COOKIE_NAME, path="/")
    return response


async def state(request):
    return web.json_response(feature_state(request, tenant_from(request)))


async def probe(request):
    result = feature_state(request, tenant_from(request))
    result["ok"] = not result["app_failure"]
    return web.json_response(result, status=503 if result["app_failure"] else 200)


def configure_front(application, proxy_socket):
    async def socket(request):
        session_id = conversation_id(request)
        current = feature_state(request, tenant_from(request))
        if current["app_failure"]:
            return api_error(503, "demo_app_failure", "Injected v2 failure; new conversations are unavailable")
        try:
            return await proxy_socket(
                request, session_id, headers={"Authorization": f'Bearer {os.environ["TEST_TOKEN"]}'}
            )
        except (ClientError, asyncio.TimeoutError):
            LOG.exception("Demo relay connection failed")
            return api_error(502, "relay_unavailable", "Could not connect to the demo relay")

    async def summary(request):
        session_id = conversation_id(request)
        tenant_id = tenant_from(request)
        current = feature_state(request, tenant_id)
        if not current["entitled"]:
            return api_error(403, "not_entitled", "This synthetic tenant has no summary entitlement")
        if not current["summary_implemented"]:
            return api_error(409, "baseline_release", "Summary is not available in the v1 baseline")
        if not current["summary_flag"]:
            return api_error(409, "feature_disabled", "Summary rollout is disabled for this tenant")
        if current["app_failure"]:
            return api_error(503, "demo_app_failure", "Injected v2 application failure")
        if current["summary_failure"]:
            LOG.warning("Injected summary-only failure; tenant=%s", tenant_id)
            return api_error(503, "demo_summary_failure", "Injected summary failure; normal conversation still works")
        try:
            async with request.app["http"].post(
                f'{os.environ["RELAY_URL"].rstrip("/")}/internal/summary/{session_id}',
                headers={"Authorization": f'Bearer {os.environ["TEST_TOKEN"]}'},
            ) as response:
                body = await response.json()
                if response.status != 200:
                    return web.json_response(body, status=response.status)
        except (ClientError, asyncio.TimeoutError, ValueError):
            LOG.exception("Demo summary relay failed")
            return api_error(502, "summary_upstream_error", "Summary generation failed; check server logs")
        return web.json_response({**body, "tenant_id": tenant_id, "revision": current["revision"]})

    application.middlewares.append(demo_auth)
    application.router.add_get("/", index)
    application.router.add_post("/api/demo/login", login)
    application.router.add_post("/api/demo/logout", logout)
    application.router.add_get("/api/demo/state/{tenant_id}", state)
    application.router.add_get("/api/demo/probe/{tenant_id}", probe)
    application.router.add_get("/api/demo/ws/{tenant_id}/{session_id}", socket)
    application.router.add_post("/api/demo/summary/{tenant_id}/{session_id}", summary)
    application.on_startup.append(setup_front)
    application.on_cleanup.append(cleanup_front)


def configure_relay(application, summarize_history, load_history):
    async def summary(request):
        session_id = request.match_info["session_id"]
        # A tenant prefix plus canonical UUID is the only supported demo blob name.
        valid = any(
            session_id.startswith(f"{tenant}-")
            and len(session_id) == len(tenant) + 37
            for tenant in TENANTS
        )
        if not valid:
            raise web.HTTPBadRequest(text="Invalid tenant conversation ID")
        try:
            uuid.UUID(session_id[-36:])
        except ValueError as error:
            raise web.HTTPBadRequest(text="Invalid conversation UUID") from error
        blob = application["storage"].get_blob_client(
            os.environ["CONVERSATION_CONTAINER"], f"{session_id}.json"
        )
        try:
            history = await load_history(blob)
            if not history:
                return api_error(404, "no_conversation", "Complete a conversation before generating its summary")
            async with asyncio.timeout(90):
                result = await summarize_history(application, history)
        except (AzureError, ClientError, RuntimeError, asyncio.TimeoutError):
            LOG.exception("Voice Live summary generation failed")
            return api_error(502, "summary_generation_failed", "Voice Live summary failed; check relay logs")
        return web.json_response({
            "summary": result, "source": "Azure Voice Live / Blob conversation history",
            "relay_revision": os.getenv("CONTAINER_APP_REVISION", "local"),
        })

    application.middlewares.append(demo_auth)
    application.router.add_post("/internal/summary/{session_id}", summary)
