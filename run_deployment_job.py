"""Start one private deployment Job and wait for that exact execution."""

import argparse
import copy
import json
import subprocess
import tempfile
import time
from pathlib import Path


def az_rest(method, uri, body=None):
    command = [
        "az", "rest", "--method", method, "--uri", uri,
        "--only-show-errors", "--output", "json",
    ]
    with tempfile.TemporaryDirectory() as directory:
        if body is not None:
            path = Path(directory) / "body.json"
            path.write_text(json.dumps(body))
            command += ["--body", f"@{path}"]
        result = subprocess.run(command, capture_output=True, text=True, timeout=240, check=True)
    return json.loads(result.stdout) if result.stdout.strip() else None


def start_job(args, template):
    with tempfile.TemporaryDirectory() as directory:
        path = Path(directory) / "execution.yaml"
        path.write_text(json.dumps(template))
        # The CLI follows ARM's 202 Location response as well as a direct 200.
        # Do not retry this call if its result is uncertain.
        result = subprocess.run([
            "az", "containerapp", "job", "start",
            "--subscription", args.subscription, "-g", args.group, "-n", args.job,
            "--yaml", str(path), "--only-show-errors", "-o", "json",
        ], capture_output=True, text=True, timeout=240, check=True)
    return json.loads(result.stdout) if result.stdout.strip() else None


def run(args):
    base = (
        f"https://management.azure.com/subscriptions/{args.subscription}"
        f"/resourceGroups/{args.group}/providers/Microsoft.App/jobs/{args.job}"
    )
    api = "?api-version=2025-07-01"
    job = az_rest("get", base + api)
    template = copy.deepcopy(job["properties"]["template"])
    if len(template["containers"]) != 1 or template.get("initContainers"):
        raise ValueError("A single deployment container without init containers is required")
    container = template["containers"][0]
    container["image"] = args.controller_image
    container["command"] = ["/opt/deployer/bin/python", "/app/deploy_backend.py"]
    container["args"] = ["--image", args.image, "--release", args.release]
    evidence = {
        "job": args.job, "execution": None, "release": args.release, "image": args.image,
        "controller_image": args.controller_image,
    }
    Path(args.output).write_text(json.dumps(evidence, indent=2) + "\n")
    # Never blindly retry start: an ambiguous response may still start a Job.
    execution = start_job(args, template)
    if not execution or not execution.get("name"):
        raise RuntimeError("No execution ID returned; inspect Job executions before retrying")
    name = execution["name"]
    evidence["execution"] = name
    Path(args.output).write_text(json.dumps(evidence, indent=2) + "\n")
    print(f"Deployment execution: {name}", flush=True)
    deadline = time.monotonic() + args.timeout
    while time.monotonic() < deadline:
        result = az_rest("get", base + f"/executions/{name}" + api)
        status = result["properties"]["status"]
        if status == "Succeeded":
            print(f"Deployment succeeded: {name}", flush=True)
            return
        if status in ("Failed", "Stopped", "Degraded", "Canceled"):
            raise RuntimeError(f"Deployment execution {name}: {status}; inspect Job logs")
        time.sleep(10)
    raise TimeoutError(
        f"Stopped waiting for {name}; the Azure Job was NOT stopped. "
        "Inspect its status before another deployment."
    )


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    for argument in ("subscription", "group", "job", "image", "controller-image", "release"):
        parser.add_argument(f"--{argument}", required=True)
    parser.add_argument("--timeout", type=float, default=3000)
    parser.add_argument("--output", default="deployment-execution.json")
    try:
        run(parser.parse_args())
    except subprocess.CalledProcessError as error:
        parser.exit(1, f"Azure CLI failed: {error.stderr}\n")
