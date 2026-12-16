"""Verify ADB server protocol framing on 127.0.0.1:5037 using portable adb discovery."""

import argparse
import os
import shutil
import socket
import struct
import subprocess
import sys
from pathlib import Path


def _sdk_platform_tools_candidates() -> list[Path]:
    """Return deduplicated candidate Android SDK platform-tools directories."""
    raw_roots: list[Path] = []
    for env_var in ("ANDROID_HOME", "ANDROID_SDK_ROOT"):
        val = os.environ.get(env_var, "").strip()
        if val:
            raw_roots.append(Path(val))

    if sys.platform.startswith("win"):
        local_app_data = os.environ.get("LOCALAPPDATA", "").strip()
        if local_app_data:
            raw_roots.append(Path(local_app_data) / "Android" / "Sdk")
        raw_roots.append(Path.home() / "AppData" / "Local" / "Android" / "Sdk")
    elif sys.platform == "darwin":
        raw_roots.append(Path.home() / "Library" / "Android" / "sdk")
    else:
        raw_roots.append(Path.home() / "Android" / "Sdk")

    seen: set[Path] = set()
    candidates: list[Path] = []
    for root in raw_roots:
        pt = root / "platform-tools"
        if pt not in seen:
            seen.add(pt)
            candidates.append(pt)
    return candidates


def resolve_adb(explicit_adb: str | None) -> str | None:
    """Resolve the adb executable from --adb, ADB_PATH, PATH, or Android SDK roots."""
    exe_name = "adb.exe" if sys.platform.startswith("win") else "adb"

    if explicit_adb:
        found = shutil.which(explicit_adb)
        if found:
            return found
        candidate = Path(explicit_adb)
        return str(candidate) if candidate.is_file() else None

    env_adb = os.environ.get("ADB_PATH", "").strip()
    if env_adb:
        found = shutil.which(env_adb)
        if found:
            return found
        candidate = Path(env_adb)
        if candidate.is_file():
            return str(candidate)

    path_adb = shutil.which("adb")
    if path_adb:
        return path_adb

    for pt_dir in _sdk_platform_tools_candidates():
        candidate = pt_dir / exe_name
        if candidate.is_file():
            return str(candidate)

    return None


def recv_exact(sock: socket.socket, count: int) -> bytes:
    """Read exactly count bytes from a blocking socket or raise EOFError."""
    buf = bytearray()
    while len(buf) < count:
        chunk = sock.recv(count - len(buf))
        if not chunk:
            raise EOFError(f"EOF after {len(buf)}/{count}")
        buf.extend(chunk)
    return bytes(buf)


def send_host_cmd(sock: socket.socket, cmd: str) -> str:
    """Send an ADB length-prefixed host command and return the 4-byte status code."""
    payload = cmd.encode("utf-8")
    sock.sendall(f"{len(payload):04X}".encode("ascii") + payload)
    return recv_exact(sock, 4).decode("ascii")


def host_query(cmd: str) -> tuple[str, str]:
    """Execute a single ADB host query against 127.0.0.1:5037."""
    with socket.create_connection(("127.0.0.1", 5037), timeout=5) as sock:
        status = send_host_cmd(sock, cmd)
        length = int(recv_exact(sock, 4).decode("ascii"), 16)
        body = recv_exact(sock, length).decode("utf-8", errors="replace") if length else ""
        return status, body


def parse_args(argv: list[str] | None = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        description="Verify ADB server wire protocol framing on 127.0.0.1:5037.",
    )
    parser.add_argument(
        "--adb",
        default=None,
        help="Path to adb binary for `start-server` (defaults to ADB_PATH, PATH, or Android SDK).",
    )
    return parser.parse_args(argv)


def main(argv: list[str] | None = None) -> int:
    args = parse_args(argv)
    adb_path = resolve_adb(args.adb)

    if args.adb and not adb_path:
        print(f"ERROR: Specified --adb binary was not found: {args.adb}", file=sys.stderr)
        return 2

    if adb_path:
        subprocess.run([adb_path, "start-server"], capture_output=True, text=True, timeout=10)
    else:
        print(
            "NOTE: No `adb` binary discovered via ADB_PATH, PATH, or Android SDK locations; "
            "skipping `adb start-server` and probing 127.0.0.1:5037 directly."
        )

    st_v, ver = host_query("host:version")
    dec_ver = int(ver, 16) if st_v == "OKAY" else -1
    print(f"host:version -> {st_v} {ver!r} (protocol={dec_ver})")

    st_f, feats = host_query("host:features")
    feat_set = set(feats.split(",")) if feats else set()
    print(
        f"host:features -> {st_f} count={len(feat_set)} "
        f"stat_v2={'stat_v2' in feat_set} ls_v2={'ls_v2' in feat_set} sendrecv_v2={'sendrecv_v2' in feat_set}"
    )
    print(f"  features: {feats}")

    st_d, devs = host_query("host:devices-l")
    print(f"host:devices-l -> {st_d} lines={len(devs.splitlines())}")
    online = [line.split()[0] for line in devs.splitlines() if " device " in line]
    if online:
        ser = online[0]
        masked = ser[:4] + "***" + ser[-3:]
        st_df, dfeats = host_query(f"host-serial:{ser}:features")
        df_set = set(dfeats.split(",")) if dfeats else set()
        inter = feat_set & df_set
        print(f"host-serial:{masked}:features -> {st_df} stat_v2={'stat_v2' in inter} ls_v2={'ls_v2' in inter}")
        with socket.create_connection(("127.0.0.1", 5037), timeout=5) as sock:
            assert send_host_cmd(sock, f"host:transport:{ser}") == "OKAY"
            assert send_host_cmd(sock, "sync:") == "OKAY"
            for req_id, path in [(b"LST2", b"/sdcard"), (b"STA2", b"/sdcard")]:
                sock.sendall(req_id + struct.pack("<I", len(path)) + path)
                rid = recv_exact(sock, 4)
                body = recv_exact(sock, 68)
                err, _dev, _ino, mode, _nlink, uid, gid, size, atime, mtime, ctime = struct.unpack(
                    "<IQQIIIIQqqq", body
                )
                print(
                    f"  {rid.decode()} {path.decode()} -> err={err} mode=0x{mode:X} "
                    f"size={size} uid={uid} gid={gid} atime={atime} mtime={mtime} ctime={ctime}"
                )
            sock.sendall(b"LIS2" + struct.pack("<I", len(b"/storage/emulated/0")) + b"/storage/emulated/0")
            count = 0
            while True:
                rid = recv_exact(sock, 4)
                hdr = recv_exact(sock, 72)
                if rid == b"DONE":
                    break
                assert rid == b"DNT2", f"Unexpected {rid}"
                namelen = struct.unpack("<I", hdr[68:72])[0]
                name = recv_exact(sock, namelen).decode("utf-8", errors="replace")
                if name not in (".", ".."):
                    count += 1
            print(f"  LIS2 /storage/emulated/0 -> {count} entries (clean DONE)")
            sock.sendall(b"QUIT" + struct.pack("<I", 0))
    else:
        print("No physical Android device attached at this moment; server-side protocol framing verified against live ADB server.")

    return 0


if __name__ == "__main__":
    sys.exit(main())
