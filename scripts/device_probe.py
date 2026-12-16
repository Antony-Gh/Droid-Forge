"""Read-only Android device capability probe using portable ADB and serial discovery."""

import argparse
import os
import re
import shutil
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


def resolve_serial(adb_path: str, explicit_serial: str | None) -> str:
    """Resolve target device serial from --serial, ANDROID_SERIAL, or single online device."""
    if explicit_serial:
        return explicit_serial.strip()

    env_serial = os.environ.get("ANDROID_SERIAL", "").strip()
    if env_serial:
        return env_serial

    result = subprocess.run(
        [adb_path, "devices"],
        capture_output=True,
        text=True,
        timeout=12,
        errors="replace",
    )
    if result.returncode != 0:
        print(
            f"ERROR: `adb devices` failed (exit={result.returncode}): {result.stderr.strip()}",
            file=sys.stderr,
        )
        sys.exit(2)

    online: list[str] = []
    for line in result.stdout.splitlines():
        stripped = line.strip()
        if not stripped or stripped.startswith("List of devices"):
            continue
        parts = stripped.split()
        if len(parts) >= 2 and parts[1] == "device":
            online.append(parts[0])

    if len(online) == 1:
        return online[0]

    if not online:
        print(
            "ERROR: No online Android device found via `adb devices`. "
            "Connect an authorized device or pass `--serial <SERIAL>` / set `ANDROID_SERIAL`.",
            file=sys.stderr,
        )
        sys.exit(2)

    print(
        f"ERROR: Multiple ({len(online)}) online Android devices detected. "
        "Pass `--serial <SERIAL>` or set `ANDROID_SERIAL` to select one target device.",
        file=sys.stderr,
    )
    sys.exit(2)


def run_adb(adb_path: str, serial: str, args: list[str], timeout: int = 12) -> tuple[int, str, str]:
    """Execute a read-only adb command scoped explicitly to the target serial."""
    proc = subprocess.run(
        [adb_path, "-s", serial, *args],
        capture_output=True,
        text=True,
        timeout=timeout,
        errors="replace",
    )
    return proc.returncode, proc.stdout, proc.stderr


def parse_args(argv: list[str] | None = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        description="Probe read-only Android device properties, storage mounts, packages, and logcat.",
    )
    parser.add_argument(
        "--adb",
        default=None,
        help="Path to adb binary (defaults to ADB_PATH, PATH, or Android SDK platform-tools).",
    )
    parser.add_argument(
        "--serial",
        default=None,
        help="Target Android device serial (defaults to ANDROID_SERIAL or sole online device).",
    )
    return parser.parse_args(argv)


def main(argv: list[str] | None = None) -> int:
    args = parse_args(argv)
    adb_path = resolve_adb(args.adb)
    if not adb_path:
        print(
            "ERROR: Could not locate `adb`. Pass `--adb <path>`, set `ADB_PATH`, "
            "add platform-tools to PATH, or set `ANDROID_HOME` / `ANDROID_SDK_ROOT`.",
            file=sys.stderr,
        )
        return 2

    serial = resolve_serial(adb_path, args.serial)

    print("--- 1. Selected non-PII getprop keys (telemetry validation) ---")
    keys = [
        "ro.product.model", "ro.product.manufacturer", "ro.product.brand", "ro.product.device",
        "ro.build.version.release", "ro.build.version.sdk", "ro.build.version.security_patch",
        "ro.boot.flash.locked", "ro.boot.verifiedbootstate", "ro.oem_unlock_supported",
        "ro.boot.slot_suffix", "gsm.version.baseband", "ro.product.cpu.abi", "ro.hardware",
    ]
    for key in keys:
        rc, out, _ = run_adb(adb_path, serial, ["shell", "getprop", key])
        print(f"  {key} = {out.strip()!r} (rc={rc})")

    print("\n--- 2. Kernel, Uptime, Battery & Storage df -k checks ---")
    for cmd in (
        ["shell", "uname", "-r"],
        ["shell", "cat", "/proc/uptime"],
        ["shell", "df", "-k", "/data"],
        ["shell", "df", "-k", "/storage/emulated"],
        ["shell", "df", "-k", "/storage/emulated/0"],
        ["shell", "df", "-k", "/sdcard"],
    ):
        rc, out, err = run_adb(adb_path, serial, cmd)
        label = " ".join(cmd)
        print(f"  {label} -> rc={rc} | out={out.strip()[:200]!r} | err={err.strip()[:120]!r}")

    print("\n--- 3. File Manager Read-Only Proof (ls -la & scoped storage check) ---")
    for path in ("/sdcard", "/storage/emulated/0/Android/data", "/data/data"):
        rc, out, err = run_adb(adb_path, serial, ["shell", "ls", "-la", path])
        lines = [line for line in out.splitlines() if line.strip()]
        sample = [line[:70] for line in lines[:3]]
        print(f"  ls -la {path} -> rc={rc} | lines={len(lines)} | first3={sample} | err={err.strip()[:120]!r}")

    print("\n--- 4. App Manager Read-Only Proof (pm list packages -e/-d -f -U -i) ---")
    pm_re = re.compile(r"^package:(?P<body>\S+)(?:\s+uid:(?P<uid>\d+))?(?:\s+installer=(?P<inst>\S+))?$")
    for flag in ("-e", "-d"):
        rc, out, _ = run_adb(adb_path, serial, ["shell", "pm", "list", "packages", flag, "-f", "-U", "-i"])
        lines = [line for line in out.splitlines() if line.strip()]
        parsed_ok = sum(1 for line in lines if pm_re.match(line))
        eq_multi = sum(1 for line in lines if line.count("=") > 2)
        sample_sys = [line for line in lines if "/system/" in line or "/product/" in line][:2]
        print(f"  pm list packages {flag} -f -U -i -> rc={rc} | total={len(lines)} | parsed_ok={parsed_ok} | multi_equals={eq_multi}")
        for sample in sample_sys:
            print(f"    sample: {sample}")

    print("\n--- 5. Logcat Read-Only Proof (logcat -d -t 5 -v threadtime) ---")
    log_re = re.compile(r"^(\d{2}-\d{2})\s+(\d{2}:\d{2}:\d{2}\.\d{3})\s+(\d+)\s+(\d+)\s+([VDIWEF])\s+(.+?):\s?(.*)$")
    rc, out, _ = run_adb(adb_path, serial, ["logcat", "-d", "-t", "5", "-v", "threadtime"])
    lines = [line for line in out.splitlines() if line.strip() and not line.startswith("---------")]
    matched = sum(1 for line in lines if log_re.match(line))
    print(f"  logcat -d -t 5 -v threadtime -> rc={rc} | lines={len(lines)} | regex_matched={matched}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
