"""Server-side demo identities and environment-local summary rollout."""

import asyncio
import hashlib
import json
import logging
import os
import re
import time
from dataclasses import dataclass
from datetime import datetime, timezone

from azure.appconfiguration.aio import AzureAppConfigurationClient
from azure.core.exceptions import AzureError

LOG = logging.getLogger(__name__)
FLAG_KEY = "VoiceDemo:SummaryRollout"
REVIEW_FLAG_KEY = "VoiceDemo:ReviewRollout"
TOKEN_PATTERN = re.compile(r"[A-Za-z0-9_-]{32,128}")


def utc_now():
    return datetime.now(timezone.utc).isoformat()


@dataclass(frozen=True)
class User:
    id: str
    internal: bool


def load_users(raw):
    entries = json.loads(raw)
    if not isinstance(entries, list) or not entries:
        raise ValueError("RELEASE_USERS must contain demo identities")
    users = {}
    ids = set()
    for entry in entries:
        if not isinstance(entry, dict) or set(entry) != {"id", "internal", "token_sha256"}:
            raise ValueError("Invalid demo identity")
        user_id, internal, digest = entry["id"], entry["internal"], entry["token_sha256"]
        if (
            not isinstance(user_id, str) or not re.fullmatch(r"[a-zA-Z0-9_-]{1,64}", user_id)
            or type(internal) is not bool
            or not isinstance(digest, str) or not re.fullmatch(r"[a-f0-9]{64}", digest)
            or user_id in ids or digest in users
        ):
            raise ValueError("Invalid or duplicate demo identity")
        users[digest] = User(user_id, internal)
        ids.add(user_id)
    if not any(user.internal for user in users.values()):
        raise ValueError("At least one internal demo identity is required")
    return users


def identify(users, token):
    if TOKEN_PATTERN.fullmatch(token):
        return users.get(hashlib.sha256(token.encode()).hexdigest())
    return None


@dataclass(frozen=True)
class Audience:
    internal: bool
    external_percent: int

    @classmethod
    def parse(cls, raw):
        value = json.loads(raw)
        if (
            not isinstance(value, dict) or set(value) != {"internal", "external_percent"}
            or type(value["internal"]) is not bool or type(value["external_percent"]) is not int
            or not 0 <= value["external_percent"] <= 100
        ):
            raise ValueError("Invalid summary rollout policy")
        return cls(**value)

    def enabled_for(self, user, key=FLAG_KEY):
        if user.internal:
            return self.internal
        bucket = int.from_bytes(hashlib.sha256(f"{key}:{user.id}".encode()).digest()[:8])
        return bucket * 100 < self.external_percent * 2**64


class ReleaseFlags:
    def __init__(self, credential, key=FLAG_KEY):
        self.key = key
        self.interval = int(os.getenv("FEATURE_REFRESH_SECONDS", "5"))
        if self.interval < 1:
            raise ValueError("FEATURE_REFRESH_SECONDS must be at least one")
        self.client = AzureAppConfigurationClient(os.environ["APPCONFIG_ENDPOINT"], credential)
        self.audience = None
        self.applied_at = None
        self.last_error = None
        self.expires = 0

    async def refresh(self):
        try:
            async with asyncio.timeout(self.interval):
                setting = await self.client.get_configuration_setting(key=self.key)
                if setting is None:
                    raise ValueError("Summary rollout policy is missing")
                audience = Audience.parse(setting.value)
        except (AzureError, TimeoutError, ValueError, TypeError) as error:
            self.audience = None
            self.last_error = {"type": type(error).__name__, "at": utc_now()}
            LOG.error("Rollout %s unavailable; feature disabled (%s)", self.key, type(error).__name__)
        else:
            if self.audience != audience:
                self.applied_at = utc_now()
                LOG.info("Rollout %s updated: internal=%s external_percent=%s",
                         self.key, audience.internal, audience.external_percent)
            self.audience = audience
            self.expires = time.monotonic() + 2 * self.interval
            self.last_error = None

    async def run(self):
        while True:
            await asyncio.sleep(self.interval)
            await self.refresh()

    @property
    def available(self):
        return self.audience is not None and time.monotonic() < self.expires

    def enabled_for(self, user):
        return self.available and self.audience.enabled_for(user, self.key)
