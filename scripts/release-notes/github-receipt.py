#!/usr/bin/env python3
"""Build a stable JSON receipt from GitHub Actions job inputs."""
import argparse
import datetime
import json
import os
from pathlib import Path


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--product", required=True)
    parser.add_argument("--build", required=True)
    parser.add_argument("--job", required=True)
    parser.add_argument("--status", choices=["succeeded", "failed", "cancelled"], default="succeeded")
    parser.add_argument("--notes", type=Path, required=True)
    parser.add_argument("--artifacts", type=Path)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    env = os.environ
    record = dict(
        schema=1, provider="github", project=env["GITHUB_REPOSITORY"],
        pipeline=env["GITHUB_WORKFLOW"], run=env["GITHUB_RUN_ID"], attempt=int(env["GITHUB_RUN_ATTEMPT"]),
        job=args.job, status=args.status, product=args.product, build=args.build,
        ref=env["GITHUB_REF"], commit=env["GITHUB_SHA"],
        completedUtc=datetime.datetime.now(datetime.timezone.utc).isoformat(),
        notes=args.notes.read_text(encoding="utf-8")[:100000],
        artifacts=json.loads(args.artifacts.read_text(encoding="utf-8")) if args.artifacts else [],
        runUrl=f'{env["GITHUB_SERVER_URL"]}/{env["GITHUB_REPOSITORY"]}/actions/runs/{env["GITHUB_RUN_ID"]}',
    )
    args.output.write_text(json.dumps(record, ensure_ascii=False), encoding="utf-8")


if __name__ == "__main__":
    main()
