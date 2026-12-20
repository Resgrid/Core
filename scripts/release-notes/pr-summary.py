#!/usr/bin/env python3
"""Write the Summary section of the pull request that produced a commit.

The text becomes the GitHub release body and the notes of the private build receipt, so nothing
else from the pull request (areas, database, testing, checklist) or the git log is published.

The pull request is the one GitHub links to the commit (GET /repos/{repo}/commits/{sha}/pulls),
preferring the one whose merge commit is the commit itself. When the pull request has no Summary
text the pull request title is used, and when no pull request is found the commit subject is used;
both write a workflow warning. A GitHub API failure falls back the same way rather than failing the
release.

Local check without the API:  python3 pr-summary.py --body-file body.md --output summary.md
"""
import argparse
import http.client
import json
import os
import re
import subprocess
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
from pathlib import Path

HEADING = re.compile(r"^ {0,3}(#{1,6})(?:[ \t]+(.*?))?(?:[ \t]+#+)?[ \t]*$")
FENCE = re.compile(r"^ {0,3}(`{3,}|~{3,})(.*)$")
BACKTICKS = re.compile(r"`+")
BLANK_LINE = re.compile(r"\n[ \t]*\n")
MAX_LENGTH = 100000


def closes_fence(marker, fence):
    """A closing fence is the opener's character, at least as long, with nothing after it but spaces (CommonMark): a
    "```html" line inside a ``` block is content, not its end."""
    return (marker is not None and marker.group(1)[0] == fence[0] and len(marker.group(1)) >= len(fence)
            and not marker.group(2).strip(" \t"))


def strip_text_comments(text):
    """Drop closed HTML comments from markdown text, keeping code spans as written. An unclosed "<!--" is text."""
    out, pos = [], 0
    while True:
        start = text.find("<!--", pos)
        tick = text.find("`", pos, start if start >= 0 else len(text))
        if tick >= 0:
            # A code span runs to the next backtick string of the same length in its paragraph; an unmatched one is
            # literal backticks.
            run = BACKTICKS.match(text, tick).end() - tick
            paragraph = BLANK_LINE.search(text, tick)
            close = re.compile(rf"(?<!`)`{{{run}}}(?!`)").search(text, tick + run, paragraph.start() if paragraph else len(text))
            end = close.end() if close else tick + run
            out.append(text[pos:end])
            pos = end
            continue
        if start < 0:
            break
        end = text.find("-->", start + 4)
        if end < 0:
            break
        out.append(text[pos:start])
        pos = end + 3
    out.append(text[pos:])
    return "".join(out)


def strip_comments(lines):
    """The lines without closed HTML comments (the template's guidance), leaving fenced code blocks and code spans alone."""
    out, prose, fence = [], [], None
    for line in lines:
        marker = FENCE.match(line)
        if fence:
            out.append(line)
            if closes_fence(marker, fence):
                fence = None
        elif marker:
            out.extend(strip_text_comments("\n".join(prose)).split("\n") if prose else [])
            prose, fence = [], marker.group(1)
            out.append(line)
        else:
            prose.append(line)
    out.extend(strip_text_comments("\n".join(prose)).split("\n") if prose else [])
    return out


def extract_summary(body):
    """Return the text under the first "Summary" heading, without HTML comments, or ""."""
    lines = strip_comments((body or "").replace("\r\n", "\n").replace("\r", "\n").split("\n"))
    collected, level, fence = None, 0, None
    for line in lines:
        marker = FENCE.match(line)
        if fence:
            if closes_fence(marker, fence):
                fence = None
        elif marker:
            fence = marker.group(1)
        else:
            heading = HEADING.match(line)
            if heading:
                depth, title = len(heading.group(1)), (heading.group(2) or "").strip()
                if collected is None:
                    if title.rstrip(":").strip().lower() == "summary":
                        collected, level = [], depth
                    continue
                if depth <= level:
                    break
        if collected is not None:
            collected.append(line.rstrip())
    if not collected:
        return ""
    return re.sub(r"\n{3,}", "\n\n", "\n".join(collected)).strip()


def find_pull_request(api, repo, commit, token):
    """Return the merged pull request GitHub links to the commit, or None."""
    headers = {"Accept": "application/vnd.github+json", "X-GitHub-Api-Version": "2022-11-28",
               "User-Agent": "resgrid-release-notes"}
    parsed = urllib.parse.urlsplit(api)
    if parsed.scheme != "https" or not parsed.hostname:
        raise ValueError("GITHUB_API_URL must be an https URL")
    if token:
        headers["Authorization"] = f"Bearer {token}"
    request = urllib.request.Request(f"{api}/repos/{repo}/commits/{commit}/pulls?per_page=100", headers=headers)
    for attempt in range(4):
        try:
            with urllib.request.urlopen(request, timeout=30) as response:
                pulls = json.load(response)
            break
        except urllib.error.HTTPError as error:
            if error.code != 429 and error.code < 500 or attempt == 3:
                raise
        except (OSError, http.client.HTTPException):
            # URLError, timeouts and resets are OSErrors; a body cut off mid-read is an HTTPException (IncompleteRead).
            if attempt == 3:
                raise
        time.sleep(2 ** attempt)
    merged = [p for p in pulls if p.get("merged_at")]
    return next((p for p in merged if p.get("merge_commit_sha") == commit), merged[0] if merged else None)


def commit_subject(commit):
    try:
        return subprocess.run(["git", "log", "-1", "--format=%s", commit], capture_output=True, text=True,
                              check=True).stdout.strip()
    except (OSError, subprocess.CalledProcessError):
        return ""


def warn(message):
    print(f"::warning title=Release summary::{message}" if os.environ.get("GITHUB_ACTIONS") else f"warning: {message}",
          file=sys.stderr)


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--repo", default=os.environ.get("GITHUB_REPOSITORY"))
    parser.add_argument("--commit", default=os.environ.get("GITHUB_SHA"))
    parser.add_argument("--body-file", type=Path, help="Read the pull request body from a file instead of the GitHub API")
    args = parser.parse_args()

    if args.body_file:
        summary, fallback = extract_summary(args.body_file.read_text(encoding="utf-8")), ""
    else:
        if not args.repo or not args.commit:
            parser.error("--repo and --commit (or GITHUB_REPOSITORY and GITHUB_SHA) are required")
        api = os.environ.get("GITHUB_API_URL", "https://api.github.com").rstrip("/")
        summary, fallback = "", ""
        try:
            pull = find_pull_request(api, args.repo, args.commit, os.environ.get("GITHUB_TOKEN"))
            if not pull:
                warn(f"No merged pull request is linked to {args.commit[:12]}; using the commit subject.")
        except (OSError, http.client.HTTPException, ValueError) as error:
            reason = f"HTTP {error.code}" if isinstance(error, urllib.error.HTTPError) else type(error).__name__
            warn(f"Could not read the pull request for {args.commit[:12]} ({reason}); using the commit subject.")
            pull = None
        if pull:
            summary, fallback = extract_summary(pull.get("body")), (pull.get("title") or "").strip()
            if not summary:
                warn(f"Pull request #{pull['number']} has no Summary text; using its title.")
        else:
            fallback = commit_subject(args.commit)

    text = (summary or fallback)[:MAX_LENGTH].strip()
    with open(args.output, "w", encoding="utf-8", newline="\n") as output:
        output.write(text + "\n" if text else "")
    print(f"Release summary: {len(text)} characters")


if __name__ == "__main__":
    main()
