"""Plan and publish signed, CI-qualified Nightly artifact indexes."""

import base64
import datetime as dt
import json
import os
import subprocess as sp
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

REPO = "andre487/WindowsMegaProxy"
BRANCH = "published/github-nightly"


def api(path, data=None):
    command = ["gh", "api", f"repos/{REPO}/{path}"]
    if data is not None:
        command += ["--method", "POST", "--input", "-"]
    return json.loads(sp.check_output(command, input=json.dumps(data) if data is not None else None, encoding="utf-8"))


def git(*args):
    return sp.check_output(["git", "-c", "i18n.logOutputEncoding=UTF-8", *args], encoding="utf-8").strip()


def qualified(sha):
    runs = api(f"actions/workflows/ci.yml/runs?head_sha={sha}&event=push&branch=main&per_page=10")["workflow_runs"]
    return bool(runs and runs[0]["head_sha"] == sha and runs[0]["status"] == "completed" and runs[0]["conclusion"] == "success")


def previous():
    refs = api("git/matching-refs/heads/" + BRANCH)
    refs = [ref for ref in refs if ref["ref"] == "refs/heads/" + BRANCH]
    if not refs:
        return None, None
    sha = refs[0]["object"]["sha"]
    file = api("contents/nightly.json?ref=" + sha)
    return sha, json.loads(base64.b64decode(file["content"]))


def should_build(sha, previous_index, today):
    return not previous_index or previous_index["sha"] != sha and previous_index["published"] != today


def main(action):
    sha = git("rev-parse", "HEAD")
    today = dt.datetime.now(dt.timezone.utc).date().isoformat()
    parent, old = previous()
    if action == "plan":
        if os.environ.get("GITHUB_RUN_ATTEMPT", "1") != "1":
            return
        if not qualified(sha) or not should_build(sha, old, today):
            return
        if old:
            sp.run(["git", "merge-base", "--is-ancestor", old["sha"], sha], check=True)
        base = ET.parse("Directory.Build.props").findtext("PropertyGroup/Version")
        height = int(git("rev-list", "--first-parent", "--count", "HEAD"))
        if not 0 < height <= 65535:
            raise ValueError("Nightly revision exceeds Windows version limits.")
        with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as output:
            output.write(f"build=true\nsha={sha}\nversion={base}.{height}\n")
        return
    if action != "publish" or not qualified(sha):
        raise ValueError("Nightly publication requires successful main CI.")
    directory = Path("artifacts/release")
    manifest = (directory / "update-manifest.json").read_bytes()
    signature = (directory / "update-manifest.sig").read_bytes()
    info = json.loads(manifest)
    if info["commit"] != sha or info.get("channel") != "nightly" or str(info["runId"]) != os.environ["GITHUB_RUN_ID"]:
        raise ValueError("Nightly package identity mismatch.")
    index = dict(sha=sha, published=today, version=info["version"],
                 manifest=base64.b64encode(manifest).decode(), signature=base64.b64encode(signature).decode())
    notes = git("log", "--format=- %s (%h)", f"{old['sha']}..{sha}" if old else sha, "--max-count=100")
    with open(os.environ["GITHUB_STEP_SUMMARY"], "a", encoding="utf-8") as summary:
        summary.write(f"# Nightly {info['version']}\n\n{notes}\n")
    entries = []
    for name, content in (("nightly.json", json.dumps(index)), ("CHANGELOG.md", f"# Nightly {info['version']}\n\n{notes}\n")):
        blob = api("git/blobs", dict(content=content, encoding="utf-8"))["sha"]
        entries.append(dict(path=name, mode="100644", type="blob", sha=blob))
    tree = api("git/trees", dict(tree=entries))["sha"]
    commit = api("git/commits", dict(message="Publish Nightly " + sha, tree=tree, parents=[parent] if parent else []))["sha"]
    if parent:
        sp.run(["gh", "api", "--method", "PATCH", f"repos/{REPO}/git/refs/heads/{BRANCH}",
                "--input", "-"], input=json.dumps(dict(sha=commit, force=False)), encoding="utf-8", check=True)
    else:
        api("git/refs", dict(ref="refs/heads/" + BRANCH, sha=commit))


if __name__ == "__main__":
    main(sys.argv[1])
