#!/usr/bin/env python3
"""Submit or replay a build receipt without logging credentials or submitted prose."""
import argparse
import json
import os
import time
import urllib.error
import urllib.parse
import urllib.request


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, request, body, code, message, headers, url):
        return None


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("receipt", help="Path to a schema 1 JSON receipt")
    args = parser.parse_args()
    endpoint = os.environ.get("RESGRID_RELEASE_NOTES_URL", "")
    token = os.environ.get("RESGRID_RELEASE_PRODUCER_TOKEN", "")
    parsed = urllib.parse.urlsplit(endpoint)
    if parsed.scheme != "https" or not parsed.hostname or parsed.username or parsed.password or parsed.query or parsed.fragment:
        parser.error("RESGRID_RELEASE_NOTES_URL must be a trusted HTTPS build intake endpoint")
    if len(token) < 32:
        parser.error("Configure RESGRID_RELEASE_PRODUCER_TOKEN")
    with open(args.receipt, "rb") as source:
        body = source.read(1_048_577)
    if len(body) > 1_048_576:
        parser.error("Receipt exceeds 1 MiB")
    receipt = json.loads(body)
    if receipt.get("schema") != 1:
        parser.error("Receipt must use schema 1")
    opener = urllib.request.build_opener(NoRedirect())
    request = urllib.request.Request(endpoint, data=body, headers={
        "Content-Type": "application/json", "X-Resgrid-Release-Producer": token,
    }, method="POST")
    for attempt in range(5):
        try:
            with opener.open(request, timeout=30) as response:
                print("Build receipt", json.load(response)["buildId"])
                return
        except urllib.error.HTTPError as error:
            transient = error.code == 429 or 500 <= error.code <= 599
            if not transient:
                parser.exit(1, f"Build intake rejected the receipt (HTTP {error.code}).\n")
            raw_delay = error.headers.get("Retry-After", "")
            delay = min(int(raw_delay), 60) if raw_delay.isdigit() else 2 ** attempt
        except (urllib.error.URLError, TimeoutError):
            delay = 2 ** attempt
        if attempt < 4:
            time.sleep(delay)
    parser.exit(1, "Build intake is unavailable. Replay the same receipt when service returns.\n")


if __name__ == "__main__":
    main()
