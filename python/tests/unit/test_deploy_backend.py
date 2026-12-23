import asyncio
import copy
import json
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import AsyncMock, patch

import deploy_backend
import retire_revision
import run_deployment_job
from revision_drain import RevisionDrain
from tests.unit.test_revision_drain import MemoryBlob


class DeploymentBlob(MemoryBlob):
    async def upload_blob(self, content, overwrite, etag=None, match_condition=None, lease=None):
        await super().upload_blob(
            content, overwrite, etag=self.etag if lease is not None else etag,
            match_condition=match_condition,
        )


class Storage:
    def __init__(self):
        self.blobs = {}
        self.lease = SimpleNamespace(release=AsyncMock())

    def get_blob_client(self, container, name):
        if (container, name) not in self.blobs:
            blob = DeploymentBlob()
            blob.acquire_lease = AsyncMock(return_value=self.lease)
            self.blobs[container, name] = blob
        return self.blobs[container, name]


class RolloutTests(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        self.args = SimpleNamespace(
            subscription="subscription", group="group", app="relay", release="cd-123",
            image="registry/relay@sha256:" + "a" * 64, storage_url="https://storage",
            container="revision-drains", timeout=1, ready_timeout=1, poll_interval=0.001,
        )
        self.storage = Storage()
        self.old = {
            "name": "relay--old",
            "properties": {
                "active": True, "healthState": "Healthy", "replicas": 1,
                "template": {
                    "revisionSuffix": "old",
                    "scale": {"minReplicas": 1, "maxReplicas": 2},
                    "containers": [{
                        "name": "relay", "image": "old-image",
                        "env": [
                            {"name": "APP_MODE", "value": "relay"},
                            {"name": "DRAIN_STORAGE_URL", "value": "https://storage"},
                            {"name": "TEST_TOKEN", "secretRef": "test-token"},
                        ],
                        "probes": [{"type": "Readiness", "httpGet": {"path": "/ready"}}],
                    }],
                },
            },
        }
        self.application = {
            "id": "/subscriptions/subscription/resourceGroups/group/providers/Microsoft.App/containerApps/relay",
            "properties": {"configuration": {
                "activeRevisionsMode": "Multiple",
                "ingress": {"traffic": [{"revisionName": "relay--old", "weight": 100}]},
            }},
        }
        self.revisions = {"relay--old": self.old}
        self.events = []
        self.old_drain = RevisionDrain(self.storage, "relay--old")
        await self.old_drain.initialize()
        self.cli_patch = patch.object(deploy_backend, "az", side_effect=self.cli)
        self.retire_cli_patch = patch.object(retire_revision, "az", side_effect=self.cli)
        self.arm_patch = patch.object(deploy_backend, "arm_patch", side_effect=self.patch_template)
        self.cli_patch.start()
        self.retire_cli_patch.start()
        self.arm_patch.start()
        self.addCleanup(self.cli_patch.stop)
        self.addCleanup(self.retire_cli_patch.stop)
        self.addCleanup(self.arm_patch.stop)

    async def cli(self, *args):
        self.events.append(args[:3])
        if args[0] == "show":
            return copy.deepcopy(self.application)
        if args[:2] == ("revision", "show"):
            return copy.deepcopy(self.revisions[args[-1]])
        if args[:2] == ("revision", "list"):
            return copy.deepcopy(list(self.revisions.values()))
        if args[:3] == ("ingress", "traffic", "set"):
            self.application["properties"]["configuration"]["ingress"]["traffic"] = [
                {"revisionName": args[-1].split("=")[0], "weight": 100}
            ]
            return
        if args[:2] == ("revision", "deactivate"):
            self.revisions[args[-1]]["properties"]["active"] = False
            return
        raise AssertionError(args)

    async def patch_template(self, resource_id, body):
        new = copy.deepcopy(self.old)
        new["name"] = "relay--cd-123"
        new["properties"]["template"] = body["properties"]["template"]
        self.revisions[new["name"]] = new
        await RevisionDrain(self.storage, new["name"]).initialize()

    async def test_rollout_preserves_template_and_waits_for_existing_session(self):
        before = copy.deepcopy(self.old)
        await self.old_drain.enter("conversation")
        task = asyncio.create_task(deploy_backend.locked_rollout(self.args, self.storage))
        try:
            async with asyncio.timeout(1):
                while not (await self.old_drain.status())["draining"]:
                    await asyncio.sleep(0)
            self.assertTrue(self.old["properties"]["active"])
            self.assertFalse(task.done())
            self.assertEqual(deploy_backend.current_revision(self.application), "relay--cd-123")
            await self.old_drain.leave("conversation")
            await task
        finally:
            if not task.done():
                task.cancel()
                await asyncio.gather(task, return_exceptions=True)
        self.assertFalse(self.old["properties"]["active"])
        self.assertEqual(
            self.revisions["relay--cd-123"]["properties"]["template"]["containers"][0]["env"],
            before["properties"]["template"]["containers"][0]["env"],
        )
        self.storage.lease.release.assert_awaited_once()
        self.events.clear()
        await deploy_backend.rollout(self.args, self.storage)
        self.assertFalse(any(event[0] == "ingress" for event in self.events))

    async def test_readiness_failure_does_not_switch_or_drain(self):
        async def unready(resource_id, body):
            await self.patch_template(resource_id, body)
            self.revisions["relay--cd-123"]["properties"]["healthState"] = "Unhealthy"

        self.args.ready_timeout = 0.01
        with patch.object(deploy_backend, "arm_patch", side_effect=unready):
            with self.assertRaises(TimeoutError):
                await deploy_backend.locked_rollout(self.args, self.storage)
        self.assertEqual(await self.old_drain.status(), {"draining": False, "active": 0})
        self.assertEqual(deploy_backend.current_revision(self.application), "relay--old")
        self.assertTrue(self.old["properties"]["active"])

    async def test_timeout_keeps_old_active_and_same_release_resumes_without_redeploy(self):
        self.args.timeout = 0.01
        await self.old_drain.enter("conversation")
        with self.assertRaises(TimeoutError):
            await deploy_backend.locked_rollout(self.args, self.storage)
        self.assertTrue(self.old["properties"]["active"])
        self.assertEqual(await self.old_drain.status(), {"draining": True, "active": 1})
        other_release = SimpleNamespace(**{**vars(self.args), "release": "cd-456"})
        with self.assertRaisesRegex(RuntimeError, "Unfinished release"):
            await deploy_backend.locked_rollout(other_release, self.storage)
        await self.old_drain.leave("conversation")
        with patch.object(deploy_backend, "arm_patch", new_callable=AsyncMock) as update:
            await deploy_backend.locked_rollout(self.args, self.storage)
            update.assert_not_awaited()
        self.assertFalse(self.old["properties"]["active"])

    async def test_concurrent_execution_cannot_enter_rollout(self):
        lock = self.storage.get_blob_client("revision-drains", "deployments/relay/lock")
        lock.acquire_lease.side_effect = RuntimeError("Lease already held")
        with patch.object(deploy_backend, "rollout", new_callable=AsyncMock) as rollout:
            with self.assertRaisesRegex(RuntimeError, "Lease already held"):
                await deploy_backend.locked_rollout(self.args, self.storage)
            rollout.assert_not_awaited()
        self.storage.lease.release.assert_not_awaited()

    async def test_other_rollout_or_digest_mismatch_is_not_overwritten(self):
        self.args.ready_timeout = 0.001
        with patch.object(deploy_backend, "arm_patch", new_callable=AsyncMock):
            with self.assertRaises(TimeoutError):
                await deploy_backend.rollout(self.args, self.storage)
        self.args.image = "different"
        with self.assertRaisesRegex(ValueError, "journal"):
            await deploy_backend.rollout(self.args, self.storage)
        self.args.image = "registry/relay@sha256:" + "a" * 64
        self.application["properties"]["configuration"]["ingress"]["traffic"] = [
            {"revisionName": "relay--other", "weight": 100}
        ]
        with self.assertRaisesRegex(RuntimeError, "another rollout"):
            await deploy_backend.rollout(self.args, self.storage)
        self.assertTrue(self.old["properties"]["active"])

    async def test_interruption_after_deactivate_can_finish_the_journal(self):
        journal = self.storage.get_blob_client("revision-drains", "deployments/relay/cd-123.json")
        original_upload = journal.upload_blob

        async def interrupt_complete(content, **kwargs):
            if json.loads(content)["complete"]:
                raise ConnectionError("Lost completion write")
            await original_upload(content, **kwargs)

        with patch.object(journal, "upload_blob", side_effect=interrupt_complete):
            with self.assertRaises(ConnectionError):
                await deploy_backend.rollout(self.args, self.storage)
        self.assertFalse(self.old["properties"]["active"])
        await deploy_backend.rollout(self.args, self.storage)
        self.assertTrue(json.loads(journal.content)["complete"])

    def test_latest_routing_and_noninstrumented_templates_are_rejected(self):
        self.application["properties"]["configuration"]["ingress"]["traffic"] = [
            {"latestRevision": True, "weight": 100}
        ]
        with self.assertRaises(ValueError):
            deploy_backend.current_revision(self.application)
        self.old["properties"]["template"]["containers"][0]["probes"] = []
        with self.assertRaisesRegex(ValueError, "/ready"):
            deploy_backend.candidate_template(self.old, self.args)


class LauncherTests(unittest.TestCase):
    def test_waits_for_exact_execution_and_preserves_job_environment(self):
        with tempfile.TemporaryDirectory() as directory:
            args = SimpleNamespace(
                subscription="s", group="g", job="j", release="cd-1",
                image="backend@sha256:abc", controller_image="controller@sha256:def",
                timeout=60, output=str(Path(directory) / "execution.json"),
            )
            template = {"containers": [{
                "name": "deployer", "env": [{"name": "DEPLOY_APP", "value": "relay"}],
                "resources": {"cpu": 0.5, "memory": "1Gi"},
            }]}
            with (
                patch.object(run_deployment_job, "az_rest", side_effect=[
                    {"properties": {"template": template}},
                    {"properties": {"status": "Succeeded"}},
                ]) as rest,
                patch.object(run_deployment_job, "start_job", return_value={"name": "j-exact"}) as start,
            ):
                run_deployment_job.run(args)
            self.assertIn("/executions/j-exact?", rest.call_args.args[1])
            self.assertEqual(start.call_args.args[1]["containers"][0]["env"], template["containers"][0]["env"])
            self.assertEqual(json.loads(Path(args.output).read_text())["execution"], "j-exact")

    def test_ambiguous_start_is_not_retried(self):
        args = SimpleNamespace(
            subscription="s", group="g", job="j", release="cd-1",
            image="i", controller_image="c", timeout=1, output="unused.json",
        )
        with (
            tempfile.TemporaryDirectory() as directory,
            patch.object(run_deployment_job, "az_rest", return_value={
                "properties": {"template": {"containers": [{}]}}
            }),
            patch.object(run_deployment_job, "start_job", return_value=None) as start,
        ):
            args.output = str(Path(directory) / "execution.json")
            with self.assertRaisesRegex(RuntimeError, "inspect Job executions"):
                run_deployment_job.run(args)
            start.assert_called_once()

    def test_wait_timeout_preserves_execution_without_stopping_the_job(self):
        with tempfile.TemporaryDirectory() as directory:
            args = SimpleNamespace(
                subscription="s", group="g", job="j", release="cd-1",
                image="i", controller_image="c", timeout=1,
                output=str(Path(directory) / "execution.json"),
            )
            with (
                patch.object(run_deployment_job, "az_rest", return_value={
                    "properties": {"template": {"containers": [{}]}}
                }) as rest,
                patch.object(run_deployment_job, "start_job", return_value={"name": "j-running"}) as start,
                patch.object(run_deployment_job.time, "monotonic", side_effect=[0, 2]),
            ):
                with self.assertRaisesRegex(TimeoutError, "NOT stopped"):
                    run_deployment_job.run(args)
            self.assertEqual(json.loads(Path(args.output).read_text())["execution"], "j-running")
            start.assert_called_once()
            rest.assert_called_once()


if __name__ == "__main__":
    unittest.main()
