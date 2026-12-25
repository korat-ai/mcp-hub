"""Validate the aggregate-only discovery measurement receipt."""
import json
import os
from pathlib import Path
import stat


TIMINGS = ("busy", "quiet", "quiet_check", "held", "recovery")
STORES = ("busy_store", "quiet_store")
TIMING_FIELDS = {"listed", "observed", "skipped", "p50_us", "p95_us", "max_us"}
RECORDS = {"receipts": "receipt_bytes", "heads": "head_bytes",
           "streams": "stream_bytes", "gaps": "gap_bytes"}
STORE_FIELDS = {"payload_bytes", *RECORDS, *RECORDS.values()}
MAX_RECEIPT_BYTES = 8192


def unique_object(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError("Duplicate field")
        result[key] = value
    return result


def require_fields(value, fields):
    if not isinstance(value, dict) or value.keys() != fields:
        raise ValueError("Unexpected fields")


def require_counts(value, fields):
    require_fields(value, fields)
    if any(type(count) is not int or not 0 <= count <= 2**63 - 1 for count in value.values()):
        raise ValueError("Unexpected count")


def verify_discovery(pair: Path, *, rounds: int) -> dict:
    try:
        # Reject links and non-regular files before reading any fixture data.
        fd = os.open(pair / "discovery.json", os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK)
        with os.fdopen(fd, "rb") as receipt:
            metadata = os.fstat(receipt.fileno())
            if (not stat.S_ISREG(metadata.st_mode) or metadata.st_uid != os.geteuid()
                    or metadata.st_nlink != 1 or metadata.st_mode & 0o022
                    or metadata.st_size > MAX_RECEIPT_BYTES):
                raise ValueError("Untrusted receipt")
            data = receipt.read(MAX_RECEIPT_BYTES + 1)
        if len(data) > MAX_RECEIPT_BYTES:
            raise ValueError("Oversized receipt")
        summary = json.loads(data, object_pairs_hook=unique_object)
        require_fields(summary, {"rounds", "off", "on"})
        if type(summary["rounds"]) is not int or summary["rounds"] != rounds:
            raise ValueError("Unexpected rounds")
        for mode in ("off", "on"):
            result = summary[mode]
            require_fields(result, {*TIMINGS, *STORES})
            for name in TIMINGS:
                timing = result[name]
                require_counts(timing, TIMING_FIELDS)
                listed = rounds * (8 if name == "busy" else 1)
                observed = listed if mode == "on" and name != "busy" else 0
                if mode == "on" and name == "quiet":
                    # A simultaneous optional save may miss. Preserve its measured
                    # outcome separately from the subsequent quiet check.
                    observed = timing["observed"]
                skipped = listed - observed if mode == "on" else 0
                if (timing["listed"], timing["observed"], timing["skipped"]) != (listed, observed, skipped):
                    raise ValueError("Unexpected discovery outcome")
                if not 0 < timing["p50_us"] <= timing["p95_us"] <= timing["max_us"]:
                    raise ValueError("Unexpected timing")
            for name in STORES:
                store = result[name]
                require_counts(store, STORE_FIELDS)
                for count, size in RECORDS.items():
                    if bool(store[count]) != bool(store[size]):
                        raise ValueError("Unexpected record size")
                employees = 2 if name == "busy_store" else 1
                streams = employees if mode == "on" else 0
                heads = int(mode == "on" and name == "busy_store")
                if ((store["receipts"], store["streams"], store["heads"], store["gaps"])
                        != (employees, streams, heads, 0) or bool(store["payload_bytes"]) != (mode == "on")):
                    raise ValueError("Unexpected discovery storage")
        return summary
    except (OSError, ValueError, RecursionError):
        # Malformed data can include identifiers or other text. Never echo it.
        raise RuntimeError("Missing or invalid employee discovery confirmation") from None
