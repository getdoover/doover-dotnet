#!/usr/bin/env python3
"""Re-vendor the .proto files from pydoover.

The protos are copied verbatim except for one added line — `option
csharp_namespace` — which protoc has no command-line equivalent for and which
keeps the generated types out of bare top-level namespaces. Run this whenever
pydoover's protos change, then diff to confirm nothing else moved:

    scripts/vendor-protos.py ../pydoover
    git diff protos/
"""

from __future__ import annotations

import re
import sys
from pathlib import Path

NAMESPACES = {
    "device_agent.proto": "Doover.Protocol.Dda",
    "platform_iface.proto": "Doover.Protocol.Platform",
    "modbus_iface.proto": "Doover.Protocol.Modbus",
    "health.proto": "Doover.Protocol.Health",
}

BANNER = (
    "// The one line added when vendoring: protoc has no command-line equivalent,\n"
    "// and the namespace derived from `package` would be a bare top-level one.\n"
    "// Everything else in this file is verbatim from pydoover/protos/{name}.\n"
    'option csharp_namespace = "{ns}";\n'
)


def main(argv: list[str]) -> int:
    here = Path(__file__).resolve().parent.parent
    source = Path(argv[1] if len(argv) > 1 else here.parent / "pydoover")
    protos = source / "protos"
    if not protos.is_dir():
        print(f"no protos/ under {source}", file=sys.stderr)
        return 1

    for name, ns in NAMESPACES.items():
        text = (protos / name).read_text()
        match = re.search(r"^package [^;]+;$", text, re.M)
        if not match:
            print(f"{name}: no package declaration", file=sys.stderr)
            return 1
        end = match.end()
        banner = BANNER.format(name=name, ns=ns)
        stamped = text[:end] + "\n\n" + banner + text[end:]
        (here / "protos" / name).write_text(stamped)
        print(f"vendored {name} -> {ns}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main(sys.argv))
