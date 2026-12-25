"""Partition Auth discovery by whole methods and validate each resulting TRX."""
from __future__ import annotations

from collections import Counter, defaultdict
from dataclasses import dataclass
import json
from pathlib import Path
import re

from check_product_tests import (
    AUTH_PROJECT, LOGIN_CASES, PILOT_WEB_CLASS, PRODUCT_CASES, SUITES, check_trx,
)


WEB_PARTS = 4


def _method(case: str | tuple[str, str]) -> str:
    return case[0] if isinstance(case, tuple) else case


def _trx_label(display: str) -> str:
    # TRX writes non-BMP characters as two lowercase UTF-16 escapes. Retain
    # all other characters verbatim, including U+2028 and U+2029.
    return re.sub(r"[\U00010000-\U0010ffff]", lambda m: json.dumps(m[0])[1:-1], display)


def _check_manifest(cases: dict[str, tuple[str, str]]) -> None:
    # Compare the whole manifest before any splitting. In particular, moving
    # a mandatory class out of SUITES must not silently drop its requirements.
    expected = Counter()
    for name, scenarios in {**PRODUCT_CASES, **LOGIN_CASES}.items():
        if name.startswith(AUTH_PROJECT + "."):
            for case in scenarios:
                fqn = f"{name}.{_method(case)}"
                display = f"{fqn}({case[1]})" if isinstance(case, tuple) else fqn
                expected[fqn, display] += 1
    methods = {fqn for fqn, _ in expected}
    actual = Counter(
        (fqn, _trx_label(display)) for fqn, display in cases.values()
        if fqn in methods or fqn.rpartition(".")[0] in LOGIN_CASES
    )
    if actual != expected:
        raise ValueError("Auth discovery does not match the required scenarios")


@dataclass(frozen=True)
class Plan:
    cases: dict[str, tuple[str, str]]
    parts: tuple[frozenset[str], ...]

    def _selected(self, part: int) -> dict[str, tuple[str, str]]:
        if not 0 <= part < len(self.parts):
            raise ValueError("Invalid Auth part")
        return {test_id: self.cases[test_id] for test_id in self.parts[part]}

    def test_filter(self, part: int) -> str:
        methods = {fqn for fqn, _ in self._selected(part).values()}
        if part < WEB_PARTS:
            return "|".join(f"FullyQualifiedName={fqn}" for fqn in sorted(methods))
        classes = {fqn.rpartition(".")[0] for fqn in methods}
        return "|".join(f"FullyQualifiedName~{name}." for name in sorted(classes))

    def verify(self, part: int, path: Path) -> None:
        selected = self._selected(part)
        methods = {fqn for fqn, _ in selected.values()}
        classes = {fqn.rpartition(".")[0] for fqn in methods}
        required_cases = {
            name: tuple(case for case in PRODUCT_CASES[name] if f"{name}.{_method(case)}" in methods)
            for name in classes.intersection(PRODUCT_CASES)
        }
        expected = {key: (fqn, _trx_label(display)) for key, (fqn, display) in selected.items()}
        check_trx(path, classes, required_cases=required_cases, discovered=expected)


def make_plan(rows: list[dict]) -> Plan:
    required = {f"{AUTH_PROJECT}.{name}" for name in SUITES[AUTH_PROJECT]}
    # Compare the exact class selection with the original VSTest contains
    # filter. A similarly named class must not disappear when changing to
    # exact method filters for the web parts.
    filters = tuple(name.casefold() + "." for name in required)
    original = set()
    cases = {}
    seen = set()
    web = defaultdict(set)
    other = set()
    for row in rows:
        if not isinstance(row, dict) or not all(
            isinstance(row.get(field), str) and row[field].strip()
            for field in ("Id", "FullyQualifiedName", "DisplayName")
        ):
            raise ValueError("Incomplete Auth discovery row")
        test_id, fqn, display = row["Id"], row["FullyQualifiedName"], row["DisplayName"]
        if test_id in seen:
            raise ValueError("Duplicate Auth discovery ID")
        seen.add(test_id)
        folded = fqn.casefold()
        if any(fragment in folded for fragment in filters):
            original.add(test_id)
        name, _, method = fqn.rpartition(".")
        if name not in required:
            continue
        if not method.isidentifier() or display.partition("(")[0] != fqn:
            raise ValueError("Inconsistent Auth discovery identity")
        cases[test_id] = (fqn, display)
        if name == PILOT_WEB_CLASS:
            web[fqn].add(test_id)
        else:
            other.add(test_id)

    if {fqn.rpartition(".")[0] for fqn, _ in cases.values()} != required:
        raise ValueError("Auth discovery is missing a required class")
    _check_manifest(cases)
    if len({fqn.casefold() for fqn in web}) != len(web):
        raise ValueError("Auth methods are ambiguous in a case-insensitive VSTest filter")

    # Largest groups first. Break ties by FQN and part index so separate
    # runners agree even when the adapter enumerates rows in a different order.
    parts = [set() for _ in range(WEB_PARTS)]
    for fqn in sorted(web, key=lambda key: (-len(web[key]), key)):
        min(parts, key=len).update(web[fqn])
    parts.append(other)
    if not all(parts) or Counter(i for part in parts for i in part) != Counter(original):
        raise ValueError("Auth parts must cover the full selection exactly once")
    return Plan(cases, tuple(frozenset(part) for part in parts))
