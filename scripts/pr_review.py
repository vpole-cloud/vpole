#!/usr/bin/env python3
# Copyright (C) 2026 Victor Shnaider and vPole contributors
# SPDX-License-Identifier: AGPL-3.0-only

"""Publish an independent pull request review as the review bot account.

Only the independent reviewer runs this. The bot token is read from its local file and passed to one
`gh` process at a time through its environment; it never appears in arguments, output or review text.
Any problem with the token or account fails closed: nothing is published and no other account is used.
"""

import argparse
import json
import os
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
TOKEN_FILE = Path.home() / ".config" / "pole" / "review-bot-token"
BOT = "vpole-bot"
VERDICTS = {"approve": "APPROVE", "request-changes": "REQUEST_CHANGES", "comment": "COMMENT"}
# Inherited credentials or targets must not redirect a bot call to another account, host or repository.
GH_OVERRIDES = ("GH_TOKEN", "GITHUB_TOKEN", "GH_ENTERPRISE_TOKEN", "GITHUB_ENTERPRISE_TOKEN", "GH_HOST", "GH_REPO")


class ReviewError(Exception):
    pass


def read_token(path=None):
    path = path or TOKEN_FILE
    try:
        token = path.read_text().strip()
    except OSError:
        raise ReviewError(f"The review bot token is missing at {path}; report this blocker and do not use another account") from None
    if not token:
        raise ReviewError(f"The review bot token at {path} is empty; report this blocker and do not use another account")
    return token


def gh(token, *args, payload=None):
    """Run one gh command as the bot. The token lives only in this process environment."""
    environment = {key: value for key, value in os.environ.items() if key not in GH_OVERRIDES}
    environment["GH_TOKEN"] = token
    result = subprocess.run(["gh", *args], cwd=ROOT, env=environment, capture_output=True, text=True,
                            input=None if payload is None else json.dumps(payload))
    if result.returncode != 0:
        detail = (result.stderr or result.stdout).strip().replace(token, "[redacted]")
        raise ReviewError(f"gh {' '.join(args[:2])} failed: {detail}")
    return result.stdout


def authenticate(token):
    try:
        login = gh(token, "api", "user", "--jq", ".login").strip()
    except ReviewError as error:
        raise ReviewError(f"The review bot token was rejected; renew it and report this blocker ({error})") from None
    if login != BOT:
        raise ReviewError(f"The review token belongs to {login!r}, not {BOT!r}; nothing was published")
    return gh(token, "repo", "view", "--json", "nameWithOwner", "--jq", ".nameWithOwner").strip()


def pull_request(token, repository, number):
    data = json.loads(gh(token, "api", f"repos/{repository}/pulls/{number}"))
    if data.get("state") != "open":
        raise ReviewError(f"Pull request #{number} is not open")
    return data


def load_comments(path):
    if path is None:
        return []
    comments = json.loads(path.read_text())
    if not isinstance(comments, list) or not all(
            isinstance(item, dict) and isinstance(item.get("path"), str) and isinstance(item.get("line"), int)
            and isinstance(item.get("body"), str) and item["body"].strip() for item in comments):
        raise ReviewError("Line comments must be a JSON list of {path, line, body} objects")
    return [{"path": item["path"], "line": item["line"], "side": "RIGHT", "body": item["body"]} for item in comments]


def fold(body, comments):
    lines = [f"- `{item['path']}:{item['line']}`: {item['body']}" for item in comments]
    return body + "\n\n### Line comments\n\n" + "\n".join(lines)


def submit(number, verdict, head, body, comments, token_file=None):
    token = read_token(token_file)
    if token in body or any(token in item["body"] for item in comments):
        raise ReviewError("The review text contains the bot token; nothing was published")
    if not body.strip():
        raise ReviewError("The review summary is empty")
    repository = authenticate(token)
    current = pull_request(token, repository, number)
    if current["head"]["sha"] != head:
        raise ReviewError(f"Pull request #{number} head is {current['head']['sha']}, not the reviewed {head}; review the current head")
    body = f"{body.rstrip()}\n\n---\nReviewed head: `{head}`"
    review = {"commit_id": head, "event": VERDICTS[verdict], "body": body}
    endpoint = f"repos/{repository}/pulls/{number}/reviews"
    try:
        posted = gh(token, "api", endpoint, "--method", "POST", "--input", "-", payload={**review, "comments": comments})
    except ReviewError as error:
        # GitHub rejects a line outside the diff with 422 and creates nothing; keep those findings in the
        # body. Any other failure may have created the review already, so it is never retried.
        if not comments or "HTTP 422" not in str(error):
            raise
        posted = gh(token, "api", endpoint, "--method", "POST", "--input", "-", payload={**review, "body": fold(body, comments)})
    print(f"Posted {VERDICTS[verdict]} review as {BOT}: {json.loads(posted).get('html_url', '')}")
    if verdict != "approve":
        return
    latest = pull_request(token, repository, number)
    if latest["head"]["sha"] != head:
        raise ReviewError(f"Pull request #{number} moved to {latest['head']['sha']} after approval; it stays a draft")
    if latest.get("draft"):
        gh(token, "pr", "ready", str(number), "--repo", repository)
        print(f"Marked pull request #{number} ready for review.")
    else:
        print(f"Pull request #{number} is already ready for review.")


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(dest="command", required=True)
    commands.add_parser("check", help="Verify the bot token and account without publishing anything")
    post = commands.add_parser("submit", help="Post one review; an approval also marks the draft ready")
    post.add_argument("--pr", type=int, required=True)
    post.add_argument("--verdict", choices=VERDICTS, required=True)
    post.add_argument("--head", required=True, help="The exact head commit the review inspected")
    post.add_argument("--body-file", type=Path, required=True)
    post.add_argument("--comments-file", type=Path, help="JSON list of {path, line, body} line comments")
    args = parser.parse_args(argv)
    try:
        if args.command == "check":
            repository = authenticate(read_token())
            print(f"The review bot token is valid for {BOT} on {repository}.")
        else:
            submit(args.pr, args.verdict, args.head, args.body_file.read_text(), load_comments(args.comments_file))
    except (ReviewError, OSError, ValueError) as error:
        print(f"BLOCKED: {error}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
