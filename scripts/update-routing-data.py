#!/usr/bin/env python3
"""Build Tsubasa Desk's offline whitelist from v2fly geosite/geoip files.

The wire formats are deliberately decoded with a tiny protobuf reader so the
release build has no third-party dependencies.  Only the categories used by
v2rayN's whitelist policy are shipped with the desktop app.

Usage:
    python scripts/update-routing-data.py \
        --geosite D:/v2rayN-windows-64/bin/geosite.dat \
        --geoip D:/v2rayN-windows-64/bin/geoip-only-cn-private.dat
"""
from __future__ import annotations

import argparse
import gzip
import ipaddress
import pathlib


def read_varint(data: bytes, offset: int) -> tuple[int, int]:
    value = 0
    shift = 0
    while True:
        byte = data[offset]
        offset += 1
        value |= (byte & 0x7F) << shift
        if byte < 0x80:
            return value, offset
        shift += 7
        if shift > 70:
            raise ValueError("invalid protobuf varint")


def fields(data: bytes):
    offset = 0
    while offset < len(data):
        key, offset = read_varint(data, offset)
        number, wire = key >> 3, key & 7
        if wire == 0:
            value, offset = read_varint(data, offset)
        elif wire == 1:
            value, offset = data[offset : offset + 8], offset + 8
        elif wire == 2:
            length, offset = read_varint(data, offset)
            value, offset = data[offset : offset + length], offset + length
        elif wire == 5:
            value, offset = data[offset : offset + 4], offset + 4
        else:
            raise ValueError(f"unsupported protobuf wire type {wire}")
        yield number, wire, value


def load_geosite(path: pathlib.Path, wanted: set[str]):
    categories = {}
    for number, wire, entry in fields(path.read_bytes()):
        if number != 1 or wire != 2:
            continue
        code = ""
        domains = []
        for n, w, value in fields(entry):
            if n == 1 and w == 2:
                code = value.decode("ascii")
            elif n == 2 and w == 2:
                kind, text = 0, ""
                for dn, dw, dv in fields(value):
                    if dn == 1 and dw == 0:
                        kind = dv
                    elif dn == 2 and dw == 2:
                        text = dv.decode("utf-8")
                domains.append((kind, text))
        if code in wanted:
            categories[code] = domains
    missing = wanted - categories.keys()
    if missing:
        raise ValueError(f"categories missing from geosite.dat: {sorted(missing)}")
    return categories


def merge_ranges(ranges: list[tuple[int, int]]) -> list[tuple[int, int]]:
    merged: list[list[int]] = []
    for start, end in sorted(ranges):
        if merged and start <= merged[-1][1] + 1:
            merged[-1][1] = max(merged[-1][1], end)
        else:
            merged.append([start, end])
    return [(a, b) for a, b in merged]


def load_geoip(path: pathlib.Path, wanted: set[str]):
    result = {}
    for number, wire, entry in fields(path.read_bytes()):
        if number != 1 or wire != 2:
            continue
        code = ""
        v4, v6 = [], []
        for n, w, value in fields(entry):
            if n == 1 and w == 2:
                code = value.decode("ascii")
            elif n == 2 and w == 2:
                raw_ip, prefix = b"", 0
                for cn, cw, cv in fields(value):
                    if cn == 1 and cw == 2:
                        raw_ip = cv
                    elif cn == 2 and cw == 0:
                        prefix = cv
                if len(raw_ip) == 4:
                    base = int.from_bytes(raw_ip, "big")
                    end = base | ((1 << (32 - prefix)) - 1)
                    v4.append((base, end))
                elif len(raw_ip) == 16:
                    base = int.from_bytes(raw_ip, "big")
                    end = base | ((1 << (128 - prefix)) - 1)
                    v6.append((base, end))
        if code in wanted:
            result[code] = (merge_ranges(v4), merge_ranges(v6))
    missing = wanted - result.keys()
    if missing:
        raise ValueError(f"categories missing from geoip.dat: {sorted(missing)}")
    return result


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--geosite", type=pathlib.Path, required=True)
    parser.add_argument("--geoip", type=pathlib.Path, required=True)
    parser.add_argument(
        "--output",
        type=pathlib.Path,
        default=pathlib.Path("src/TsubasaDesk.Core/Routing/routing-data.tsv.gz"),
    )
    args = parser.parse_args()
    sites = load_geosite(args.geosite, {"CN", "GOOGLE", "PRIVATE"})
    geo = load_geoip(args.geoip, {"CN", "PRIVATE"})
    lines = ["TSUBASA-ROUTE-V1"]
    # Domain priority follows v2rayN's generated routing: Google is sent to
    # the proxy before the China/private direct rules are considered.
    for action, codes in (("proxy", ("GOOGLE",)), ("direct", ("PRIVATE", "CN"))):
        for code in codes:
            for kind, raw in sites[code]:
                value = raw if kind == 1 else raw.strip().lower().rstrip(".")
                if not value or any(c in value for c in "\t\r\n"):
                    continue
                lines.append(f"D\t{action}\t{kind}\t{value}")
    for action, code in (("direct", "PRIVATE"), ("direct", "CN")):
        v4, v6 = geo[code]
        lines.extend(f"G4\t{action}\t{a:08x}-{b:08x}" for a, b in v4)
        lines.extend(f"G6\t{action}\t{a:032x}-{b:032x}" for a, b in v6)
    # Explicit DNS endpoints in the selected v2rayN ruleset.  Keeping these
    # singletons makes the whitelist match even when a resolver IP is not in
    # the local GeoIP snapshot.
    for address in (
        "223.5.5.5", "223.6.6.6", "119.29.29.29", "1.12.12.12",
        "120.53.53.53", "180.76.76.76", "114.114.114.114", "114.114.115.115",
        "114.114.114.119", "114.114.115.119", "114.114.114.110", "114.114.115.110",
        "180.184.1.1", "180.184.2.2", "101.226.4.6", "218.30.118.6",
        "123.125.81.6", "140.207.198.6", "1.2.4.8", "210.2.4.8",
        "52.80.66.66", "117.50.22.22", "117.50.10.10", "52.80.52.52",
        "117.50.60.30", "52.80.60.30",
        "2400:3200::1", "2400:3200:baba::1", "2402:4e00::", "2402:4e00:1::",
        "2400:da00::6666", "2400:7fc0:849e:200::4", "2404:c2c0:85d8:901::4",
        "2400:7fc0:849e:200::8", "2404:c2c0:85d8:901::8",
    ):
        ip = ipaddress.ip_address(address)
        width = 32 if ip.version == 4 else 128
        tag = "G4" if ip.version == 4 else "G6"
        number = int(ip)
        lines.append(f"{tag}\tdirect\t{number:0{width//4}x}-{number:0{width//4}x}")
    # v2rayN's selected ruleset also explicitly direct-routes its DoH names.
    for domain in ("alidns.com", "doh.pub", "dot.pub", "360.cn", "onedns.net"):
        lines.append(f"D\tdirect\t2\t{domain}")
    payload = ("\n".join(lines) + "\n").encode("utf-8")
    args.output.parent.mkdir(parents=True, exist_ok=True)
    # mtime=0 keeps reviewed data changes reproducible in source control.
    with args.output.open("wb") as raw:
        with gzip.GzipFile(fileobj=raw, mode="wb", compresslevel=9, mtime=0) as zipped:
            zipped.write(payload)
    counts = {tag: sum(1 for line in lines[1:] if line.startswith(tag + "\t")) for tag in ("D", "G4", "G6")}
    print(f"{args.output}: {len(payload)} bytes -> {args.output.stat().st_size} bytes; {counts}")


if __name__ == "__main__":
    main()
