#!/usr/bin/env python3
"""Refresh the official-registry draft after a GitHub Release is published."""

from __future__ import annotations

import json
import os
import subprocess
import sys
from datetime import datetime, timezone
from pathlib import Path

MOD_ID = "makitoid.slash-context"
WORKFLOW = ".github/workflows/build-release.yml"
MANIFEST_PATH = Path("registry/mods") / MOD_ID / "mod.json"
MAX_RETAINED_VERSIONS = 10


def run(args: list[str]) -> str:
    completed = subprocess.run(
        args,
        check=True,
        capture_output=True,
        text=True,
        encoding="utf-8",
    )
    return completed.stdout


def parse_github_time(value: str) -> int:
    return int(datetime.fromisoformat(value.replace("Z", "+00:00")).timestamp())


def load_attestation(package_path: Path, repo: str) -> dict:
    payload = json.loads(
        run(
            [
                "gh",
                "attestation",
                "verify",
                str(package_path),
                "--repo",
                repo,
                "--signer-workflow",
                f"{repo}/{WORKFLOW}",
                "--deny-self-hosted-runners",
                "--format",
                "json",
            ]
        )
    )
    if not isinstance(payload, list) or not payload:
        raise SystemExit("Attestation verify returned no results.")
    result = payload[0].get("verificationResult") or {}
    certificate = ((result.get("signature") or {}).get("certificate")) or {}
    commit = certificate.get("sourceRepositoryDigest")
    if not isinstance(commit, str) or len(commit) != 40:
        raise SystemExit("Attestation is missing a 40-character source commit.")
    verified_at = int(datetime.now(timezone.utc).timestamp())
    timestamps = result.get("verifiedTimestamps") or []
    if timestamps and isinstance(timestamps[0], dict) and timestamps[0].get("timestamp"):
        verified_at = parse_github_time(str(timestamps[0]["timestamp"]))
    return {
        "type": "github-attestation-slsa-v1",
        "repository": repo,
        "commit": commit.lower(),
        "workflow": WORKFLOW,
        "verifiedAt": verified_at,
    }


def retain_versions(versions: list[dict]) -> list[dict]:
    if len(versions) <= MAX_RETAINED_VERSIONS:
        return versions
    kept: set[int] = set()
    for index, version in enumerate(versions):
        if version.get("channels"):
            kept.add(index)
    for index in range(len(versions)):
        if len(kept) >= MAX_RETAINED_VERSIONS:
            break
        kept.add(index)
    return [version for index, version in enumerate(versions) if index in kept]


def main() -> int:
    repo = os.environ["GITHUB_REPOSITORY"]
    tag = os.environ["GITHUB_REF_NAME"]
    package = os.environ["MOD_PACKAGE"]
    version = tag[1:] if tag.startswith("v") else tag
    package_path = Path("artifacts") / package
    hash_path = Path("artifacts") / "SHA256.txt"

    if not MANIFEST_PATH.is_file():
        raise SystemExit(f"Missing registry manifest: {MANIFEST_PATH}")
    if not package_path.is_file():
        raise SystemExit(f"Missing package: {package_path}")
    if not hash_path.is_file():
        raise SystemExit(f"Missing hash file: {hash_path}")

    sha256 = hash_path.read_text(encoding="ascii").split()[0].lower()
    if len(sha256) != 64:
        raise SystemExit("SHA256.txt does not contain a 64-character digest.")

    release = json.loads(run(["gh", "release", "view", tag, "--repo", repo, "--json", "publishedAt"]))
    published_at = parse_github_time(release["publishedAt"])
    provenance = load_attestation(package_path, repo)

    manifest = json.loads(MANIFEST_PATH.read_text(encoding="utf-8"))
    if manifest.get("id") != MOD_ID:
        raise SystemExit(f"Registry manifest id must be {MOD_ID}.")
    autoupdate = manifest.get("autoupdate") or {}
    if autoupdate.get("repo") != repo or autoupdate.get("workflow") != WORKFLOW:
        raise SystemExit("Registry manifest autoupdate repo/workflow does not match this repository.")

    channel = autoupdate.get("channel") or "stable"
    versions = []
    for entry in manifest.get("versions") or []:
        clone = dict(entry)
        channels = [item for item in clone.get("channels") or [] if item != channel]
        if channels:
            clone["channels"] = channels
        else:
            clone.pop("channels", None)
        if clone.get("version") != version:
            versions.append(clone)

    versions.insert(
        0,
        {
            "version": version,
            "sourceUrl": f"https://github.com/{repo}/releases/download/{tag}/{package}",
            "sha256": sha256,
            "channels": [channel],
            "publishedAt": published_at,
            "provenance": provenance,
        },
    )
    manifest["versions"] = retain_versions(versions)
    MANIFEST_PATH.write_text(json.dumps(manifest, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    print(f"Updated {MANIFEST_PATH} to {version} ({sha256}).")
    return 0


if __name__ == "__main__":
    sys.exit(main())
