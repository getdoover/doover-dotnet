#!/usr/bin/env python3
"""Regenerate the CPython float-repr fixture.

`PythonJson.PythonFloat` has to reproduce CPython's `repr` of a float, because
that is what `json.dumps` emits and the exported `doover_config.json` is compared
byte for byte against pydoover's. .NET's shortest round-trip format agrees on the
digits but not on when to switch to an exponent, so the rule is ported rather than
delegated — and this fixture is what proves the port.

Each case carries the value as its IEEE-754 bits, so the C# side compares against
the exact double CPython printed rather than one a decimal literal rounded to.

    scripts/gen-float-repr-fixture.py
"""

from __future__ import annotations

import json
import math
import pathlib
import random
import struct

SEED = 20260825
TARGET = "tests/Doover.Tests/Fixtures/Compat/float_reprs.json"

# The values that actually turn up in a Doover config or tag, plus the boundaries
# of CPython's formatting rule (exponential when decpt <= -4 or decpt > 16).
INTERESTING = [
    0.0, -0.0, 1.0, -1.0, 0.5, -0.5, 0.1, 0.2, 0.3, 2.5, 4.0, 20.0, 100.0,
    0.615, 4.0816, 100000.0, 1e15, 1e16, 1e17, 1e-4, 1e-5, 1e-6, 1e-300,
    1.5e30, -1.5e-30, 123456789.0, 1234567890123456.0, 12345678901234567.0,
    math.pi, math.e, 1 / 3, 2 / 3, 1e308, 5e-324,
    0.15 * 100.0, 0.15 * 600.0,
]


def main() -> int:
    random.seed(SEED)
    values = list(INTERESTING)

    # Random bit patterns cover the whole exponent range, which is where a
    # formatting rule breaks if it was guessed instead of ported.
    while len(values) < 400:
        candidate = struct.unpack("<d", struct.pack("<Q", random.getrandbits(64)))[0]
        if math.isfinite(candidate):
            values.append(candidate)

    # Plus the ordinary magnitudes and rounded decimals a real config holds.
    values.extend(random.uniform(-1e6, 1e6) for _ in range(100))
    values.extend(round(random.uniform(0, 100), random.randint(0, 6)) for _ in range(50))

    cases = [
        {"bits": struct.unpack("<Q", struct.pack("<d", value))[0], "repr": repr(value)}
        for value in values
    ]

    target = pathlib.Path(__file__).resolve().parent.parent / TARGET
    target.write_text(json.dumps(cases, indent=2))
    print(f"{len(cases)} float repr cases -> {target}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
