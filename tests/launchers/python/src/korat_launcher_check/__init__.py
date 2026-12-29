"""Answers every line of stdin with one line of JSON. It ends with its stdin, or with "ignore-stdin"
only when somebody ends it, at the latest after a minute."""

import json
import os
import sys
import time


def main() -> None:
    for line in sys.stdin.buffer:
        answer = {"process": os.getpid(), "arguments": sys.argv[1:], "received": line.decode().rstrip("\r\n")}
        sys.stdout.buffer.write(json.dumps(answer).encode() + b"\n")
        sys.stdout.buffer.flush()
    if sys.argv[1:2] == ["ignore-stdin"]:
        time.sleep(60)
