#!/usr/bin/env python3
"""Create a private release-notes receipt from a TeamCity build-finish step."""
import argparse
import datetime
import json
from pathlib import Path


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("project", "pipeline", "build-id", "version", "ref", "commit"):
        parser.add_argument("--" + name, required=True)
    parser.add_argument("--product", choices=["core", "omni", "relay"], required=True)
    parser.add_argument("--attempt", type=int, default=1)
    parser.add_argument("--job", default="build")
    parser.add_argument("--status", choices=["succeeded", "failed", "cancelled"], required=True)
    parser.add_argument("--notes", type=Path, required=True)
    parser.add_argument("--artifacts", type=Path)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    receipt = dict(
        schema=1, provider="teamcity", project=args.project, pipeline=args.pipeline, run=args.build_id,
        attempt=args.attempt, job=args.job, status=args.status, product=args.product, build=args.version,
        ref=args.ref, commit=args.commit, completedUtc=datetime.datetime.now(datetime.timezone.utc).isoformat(),
        notes=args.notes.read_text(encoding="utf-8")[:100000],
        artifacts=json.loads(args.artifacts.read_text(encoding="utf-8")) if args.artifacts else [],
    )
    args.output.write_text(json.dumps(receipt, ensure_ascii=False), encoding="utf-8")


if __name__ == "__main__":
    main()
