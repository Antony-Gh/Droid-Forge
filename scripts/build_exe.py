#!/usr/bin/env python3
"""Restore, publish, and optionally launch a self-contained DroidForge Windows executable."""

from __future__ import annotations

import argparse
import os
import platform
import shutil
import subprocess
import sys
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parent.parent
DESKTOP_PROJECT = REPO_ROOT / "src" / "DroidForge.Desktop" / "DroidForge.Desktop.csproj"
SOLUTION = REPO_ROOT / "DroidForge.sln"
DEFAULT_OUTPUT = REPO_ROOT / "artifacts" / "publish"
EXE_NAME = "DroidForge.exe"


def detect_rid() -> str:
    machine = platform.machine().lower()
    if sys.platform != "win32":
        raise SystemExit(
            "This script publishes a Windows .exe. Run it on Windows "
            f"(current platform: {sys.platform})."
        )
    if machine in {"arm64", "aarch64"}:
        return "win-arm64"
    return "win-x64"


def find_dotnet() -> Path | None:
    local = REPO_ROOT / ".dotnet" / "dotnet.exe"
    if local.is_file():
        return local

    env_root = os.environ.get("DOTNET_ROOT")
    if env_root:
        candidate = Path(env_root) / "dotnet.exe"
        if candidate.is_file():
            return candidate

    which = shutil.which("dotnet")
    return Path(which) if which else None


def bootstrap_local_sdk() -> Path:
    bootstrap = REPO_ROOT / "scripts" / "bootstrap-dotnet.ps1"
    if not bootstrap.is_file():
        raise SystemExit(f"Missing .NET bootstrap script: {bootstrap}")

    print("No .NET SDK found on PATH. Installing a repo-local SDK via bootstrap-dotnet.ps1...")
    run(
        [
            "powershell.exe",
            "-NoProfile",
            "-ExecutionPolicy",
            "Bypass",
            "-File",
            str(bootstrap),
        ]
    )
    local = REPO_ROOT / ".dotnet" / "dotnet.exe"
    if not local.is_file():
        raise SystemExit("SDK bootstrap finished but .dotnet/dotnet.exe was not created.")
    return local


def run(args: list[str], env: dict[str, str] | None = None) -> None:
    print("+", subprocess.list2cmdline(args), flush=True)
    completed = subprocess.run(args, cwd=REPO_ROOT, env=env, check=False)
    if completed.returncode != 0:
        raise SystemExit(completed.returncode)


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        description="Fully restore, publish, and launch DroidForge as a Windows .exe."
    )
    parser.add_argument(
        "--rid",
        default=detect_rid(),
        help="Runtime identifier (default: host architecture, e.g. win-x64).",
    )
    parser.add_argument(
        "-c",
        "--configuration",
        default="Release",
        help="Build configuration (default: Release).",
    )
    parser.add_argument(
        "-o",
        "--output",
        type=Path,
        default=None,
        help="Publish directory (default: artifacts/publish/<rid>).",
    )
    parser.add_argument(
        "--framework-dependent",
        action="store_true",
        help="Publish a framework-dependent exe instead of a self-contained one.",
    )
    parser.add_argument(
        "--no-single-file",
        action="store_true",
        help="Keep native binaries extracted next to the exe instead of a single file.",
    )
    parser.add_argument(
        "--no-run",
        action="store_true",
        help="Publish only; do not launch the exe.",
    )
    parser.add_argument(
        "--wait",
        action="store_true",
        help="Wait until the launched application exits.",
    )
    return parser.parse_args()


def publish_properties(single_file: bool, self_contained: bool) -> list[str]:
    props = [
        f"SelfContained={'true' if self_contained else 'false'}",
        "PublishTrimmed=false",
        "DebugType=None",
        "DebugSymbols=false",
    ]
    if single_file:
        props.extend(
            [
                "PublishSingleFile=true",
                "IncludeNativeLibrariesForSelfExtract=true",
                "EnableCompressionInSingleFile=true",
            ]
        )
    return [f"-p:{name}" for name in props]


def main() -> None:
    args = parse_args()
    if not DESKTOP_PROJECT.is_file():
        raise SystemExit(f"Desktop project not found: {DESKTOP_PROJECT}")

    dotnet = find_dotnet() or bootstrap_local_sdk()
    output = args.output or (DEFAULT_OUTPUT / args.rid)
    output = output.resolve()
    self_contained = not args.framework_dependent
    single_file = not args.no_single_file

    env = os.environ.copy()
    env["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1"
    env["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1"
    env["DOTNET_NOLOGO"] = "1"

    print(f"Using SDK: {dotnet}")
    run([str(dotnet), "--info"], env=env)

    if SOLUTION.is_file():
        run(
            [
                str(dotnet),
                "restore",
                str(SOLUTION),
                "--nologo",
            ],
            env=env,
        )

    publish_cmd = [
        str(dotnet),
        "publish",
        str(DESKTOP_PROJECT),
        "--configuration",
        args.configuration,
        "--runtime",
        args.rid,
        "--output",
        str(output),
        "--nologo",
        *publish_properties(single_file=single_file, self_contained=self_contained),
    ]
    if self_contained:
        publish_cmd.append("--self-contained")
    else:
        publish_cmd.extend(["--self-contained", "false"])

    run(publish_cmd, env=env)

    exe = output / EXE_NAME
    if not exe.is_file():
        raise SystemExit(f"Publish succeeded but {EXE_NAME} was not found in {output}")

    print(f"Published: {exe}")

    if args.no_run:
        return

    print(f"Launching {exe}...")
    process = subprocess.Popen([str(exe)], cwd=output)
    print(f"Started PID {process.pid}")
    if args.wait:
        raise SystemExit(process.wait())


if __name__ == "__main__":
    main()
