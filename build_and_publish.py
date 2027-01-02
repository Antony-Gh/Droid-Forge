#!/usr/bin/env python3
"""
One-click Build, Packaging, and GitHub Release Publishing Orchestrator for DroidForge.

Compiles:
  - C# .NET 10 Avalonia Desktop Workstation (`DroidForge`) & Automation CLI (`droidforge-cli`)
    as self-contained binaries for Windows (x64), Linux (x64), and macOS (ARM64 & x64)
  - Android Companion Application (`DroidForgeCompanion` Kotlin/Material XML R8 Release APK)

Packages (Ultra LZMA2 .7z Compression):
  - DroidForge-v<version>-windows-x64.7z
  - DroidForge-v<version>-windows-setup-x64.7z   (when WiX Toolset v5 is available)
  - DroidForge-v<version>-linux-x64.7z
  - DroidForge-v<version>-macos-arm64.7z
  - DroidForge-v<version>-macos-x64.7z
  - DroidForge-v<version>-android-companion.7z
  - SHA256SUMS.txt

Publishes:
  - Creates git release tag and pushes to GitHub
  - Publishes/updates a full GitHub Release via `gh` CLI (with per-asset retry) or GitHub REST API
"""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import platform
import re
import shutil
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.request
from pathlib import Path
from typing import Dict, List, Optional, Tuple

ROOT_DIR = Path(__file__).resolve().parent
RELEASES_DIR = ROOT_DIR / "releases"
BUILD_TMP_DIR = ROOT_DIR / "build_temp"

SOLUTION_FILE = ROOT_DIR / "DroidForge.sln"
DIRECTORY_BUILD_PROPS = ROOT_DIR / "Directory.Build.props"
DESKTOP_CSPROJ = ROOT_DIR / "src" / "DroidForge.Desktop" / "DroidForge.Desktop.csproj"
CLI_CSPROJ = ROOT_DIR / "src" / "DroidForge.Cli" / "DroidForge.Cli.csproj"
ANDROID_ROOT = ROOT_DIR / "android" / "DroidForgeCompanion"
ANDROID_APP_GRADLE = ANDROID_ROOT / "app" / "build.gradle.kts"
WIX_PACKAGE_WXS = ROOT_DIR / "tools" / "packaging" / "windows" / "Package.wxs"
ICON_ICO_PATH = ROOT_DIR / "tools" / "packaging" / "icons" / "droidforge.ico"


class Colors:
    CYAN = "\033[96m"
    GREEN = "\033[92m"
    YELLOW = "\033[93m"
    RED = "\033[91m"
    BOLD = "\033[1m"
    RESET = "\033[0m"


def print_step(title: str) -> None:
    print(f"\n{Colors.BOLD}{Colors.CYAN}==> {title}{Colors.RESET}")


def print_success(msg: str) -> None:
    print(f"{Colors.GREEN}[✓] {msg}{Colors.RESET}")


def print_warning(msg: str) -> None:
    print(f"{Colors.YELLOW}[!] {msg}{Colors.RESET}")


def print_error(msg: str) -> None:
    print(f"{Colors.RED}[✗] {msg}{Colors.RESET}")


def dotnet_env() -> Dict[str, str]:
    env = os.environ.copy()
    env["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1"
    env["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1"
    env["DOTNET_NOLOGO"] = "1"
    return env


def run_command(
    cmd: List[str],
    cwd: Optional[Path] = None,
    check: bool = True,
    capture_output: bool = False,
    env: Optional[Dict[str, str]] = None,
) -> subprocess.CompletedProcess:
    """Execute a system command and stream or capture output."""
    cmd_str = subprocess.list2cmdline(cmd) if sys.platform.startswith("win") else " ".join(cmd)
    print(f"  {Colors.BOLD}$ {cmd_str}{Colors.RESET}")
    proc = subprocess.run(
        cmd,
        cwd=str(cwd or ROOT_DIR),
        text=True,
        capture_output=capture_output,
        env=env or os.environ.copy(),
    )
    if check and proc.returncode != 0:
        raise RuntimeError(f"Command failed with exit code {proc.returncode}: {cmd_str}")
    return proc


def find_dotnet() -> Path:
    """Locate repo-local .dotnet SDK first, then DOTNET_ROOT, then system PATH."""
    exe_name = "dotnet.exe" if sys.platform.startswith("win") else "dotnet"
    local = ROOT_DIR / ".dotnet" / exe_name
    if local.is_file():
        return local

    env_root = os.environ.get("DOTNET_ROOT")
    if env_root:
        candidate = Path(env_root) / exe_name
        if candidate.is_file():
            return candidate

    which = shutil.which("dotnet")
    if which:
        return Path(which)

    raise FileNotFoundError(
        "Unable to locate .NET SDK (`dotnet`). Install .NET 10 SDK or run `scripts/bootstrap-dotnet.ps1` / `scripts/bootstrap-dotnet.sh`."
    )


def find_wix() -> Optional[Path]:
    """Locate WiX Toolset v5 (`wix`) on PATH, .NET tool directories, or Windows PATH registry."""
    which = shutil.which("wix")
    if which:
        return Path(which)

    exe_name = "wix.exe" if sys.platform.startswith("win") else "wix"
    candidates: List[Path] = [
        ROOT_DIR / ".dotnet" / "tools" / exe_name,
        Path.home() / ".dotnet" / "tools" / exe_name,
    ]
    user_profile = os.environ.get("USERPROFILE")
    if user_profile:
        candidates.append(Path(user_profile) / ".dotnet" / "tools" / exe_name)
    dotnet_cli_home = os.environ.get("DOTNET_CLI_HOME")
    if dotnet_cli_home:
        candidates.append(Path(dotnet_cli_home) / ".dotnet" / "tools" / exe_name)
    dotnet_root = os.environ.get("DOTNET_ROOT")
    if dotnet_root:
        candidates.append(Path(dotnet_root) / "tools" / exe_name)

    if sys.platform.startswith("win"):
        try:
            import winreg

            for root_key, subkey in (
                (winreg.HKEY_CURRENT_USER, r"Environment"),
                (winreg.HKEY_LOCAL_MACHINE, r"SYSTEM\CurrentControlSet\Control\Session Manager\Environment"),
            ):
                try:
                    with winreg.OpenKey(root_key, subkey) as key:
                        raw_path, _ = winreg.QueryValueEx(key, "Path")
                        for entry in str(raw_path).split(";"):
                            expanded = os.path.expandvars(entry.strip().strip('"'))
                            if expanded:
                                candidates.append(Path(expanded) / exe_name)
                except OSError:
                    pass
        except Exception:
            pass

    for candidate in candidates:
        if candidate.is_file():
            return candidate

    return None


def get_default_version() -> str:
    """Read default semantic version from Directory.Build.props, falling back to Android build.gradle.kts."""
    if DIRECTORY_BUILD_PROPS.exists():
        text = DIRECTORY_BUILD_PROPS.read_text(encoding="utf-8")
        match = re.search(r"<Version>([^<]+)</Version>", text)
        if match:
            return match.group(1).strip().lstrip("v")

    if ANDROID_APP_GRADLE.exists():
        text = ANDROID_APP_GRADLE.read_text(encoding="utf-8")
        match = re.search(r'versionName\s*=\s*"([^"]+)"', text)
        if match:
            return match.group(1).strip().lstrip("v")

    return "8.5.0"


def _compute_numeric_four_part(version: str) -> str:
    core = version.lstrip("v").split("-", 1)[0].split("+", 1)[0]
    parts = [int(p) if p.isdigit() else 0 for p in core.split(".")]
    while len(parts) < 4:
        parts.append(0)
    return ".".join(str(p) for p in parts[:4])


def _compute_android_version_code(version: str) -> int:
    core = version.lstrip("v").split("-", 1)[0].split("+", 1)[0]
    parts = [int(p) if p.isdigit() else 0 for p in core.split(".")]
    major = parts[0] if len(parts) > 0 else 1
    minor = parts[1] if len(parts) > 1 else 0
    patch = parts[2] if len(parts) > 2 else 0
    return major * 10000 + minor * 100 + patch


def sync_project_versions(version: str, version_code: Optional[int] = None) -> None:
    """Keep Directory.Build.props and android/DroidForgeCompanion/app/build.gradle.kts in sync when version changes."""
    clean_ver = version.lstrip("v")
    four_part = _compute_numeric_four_part(clean_ver)

    if DIRECTORY_BUILD_PROPS.exists():
        orig = DIRECTORY_BUILD_PROPS.read_text(encoding="utf-8")
        cur_match = re.search(r"<Version>([^<]+)</Version>", orig)
        if not cur_match or cur_match.group(1).strip() != clean_ver:
            updated = orig
            updated = re.sub(r"<Version>[^<]+</Version>", f"<Version>{clean_ver}</Version>", updated)
            updated = re.sub(r"<AssemblyVersion>[^<]+</AssemblyVersion>", f"<AssemblyVersion>{four_part}</AssemblyVersion>", updated)
            updated = re.sub(r"<FileVersion>[^<]+</FileVersion>", f"<FileVersion>{four_part}</FileVersion>", updated)
            updated = re.sub(r"<InformationalVersion>[^<]+</InformationalVersion>", f"<InformationalVersion>{clean_ver}</InformationalVersion>", updated)
            if updated != orig:
                DIRECTORY_BUILD_PROPS.write_text(updated, encoding="utf-8")
                print_success(f"Synced Directory.Build.props -> Version={clean_ver} ({four_part})")

    if ANDROID_APP_GRADLE.exists():
        orig_gradle = ANDROID_APP_GRADLE.read_text(encoding="utf-8")
        name_match = re.search(r'versionName\s*=\s*"([^"]+)"', orig_gradle)
        current_name = name_match.group(1).strip() if name_match else None
        if current_name != clean_ver or version_code is not None:
            new_code = version_code if version_code is not None else max(3, _compute_android_version_code(clean_ver))
            updated_gradle = re.sub(r'versionName\s*=\s*"[^"]+"', f'versionName = "{clean_ver}"', orig_gradle)
            if version_code is not None or current_name != clean_ver:
                updated_gradle = re.sub(r"versionCode\s*=\s*\d+", f"versionCode = {new_code}", updated_gradle)
            if updated_gradle != orig_gradle:
                ANDROID_APP_GRADLE.write_text(updated_gradle, encoding="utf-8")
                print_success(f"Synced Android build.gradle.kts -> versionName={clean_ver}, versionCode={new_code}")


def detect_repo_info() -> Tuple[str, str]:
    """Detect GitHub owner/repo from git remote origin."""
    try:
        proc = subprocess.run(
            ["git", "remote", "get-url", "origin"],
            cwd=str(ROOT_DIR),
            capture_output=True,
            text=True,
            check=True,
        )
        url = proc.stdout.strip()
        match = re.search(r"github\.com[/:](?P<owner>[^/]+)/(?P<repo>[^/.]+?)(?:\.git)?$", url)
        if match:
            return match.group("owner"), match.group("repo")
    except Exception as exc:
        print_warning(f"Could not automatically detect git remote origin: {exc}")
    return "Antony-Gh", "Droid-Forge"


def compute_sha256(filepath: Path) -> str:
    """Compute SHA-256 hash of a file."""
    h = hashlib.sha256()
    with open(filepath, "rb") as f:
        while chunk := f.read(1024 * 1024):
            h.update(chunk)
    return h.hexdigest()


def _format_size(path: Path) -> str:
    size = path.stat().st_size
    if size >= 1024 * 1024:
        return f"{size / (1024 * 1024):.1f} MB"
    if size >= 1024:
        return f"{size / 1024:.1f} KB"
    return f"{size} B"


def _compute_source_size(source: Path) -> int:
    if source.is_file():
        return source.stat().st_size
    total = 0
    for root, _, files in os.walk(source):
        for fname in files:
            fpath = Path(root) / fname
            try:
                total += fpath.stat().st_size
            except OSError:
                pass
    return total


def find_7zip_binary() -> Optional[str]:
    """Locate native 7-Zip CLI executable for maximum LZMA2 ultra compression."""
    for exe_name in ("7z", "7zz", "7za"):
        found = shutil.which(exe_name)
        if found:
            return found

    if sys.platform.startswith("win"):
        for candidate in (
            Path(r"C:\Program Files\7-Zip\7z.exe"),
            Path(r"C:\Program Files (x86)\7-Zip\7z.exe"),
        ):
            if candidate.exists():
                return str(candidate)
    return None


def compress_to_7z(
    source: Path,
    dest_7z: Path,
    preserve_root_dir: bool = False,
) -> Path:
    """Compress a file or directory into a maximum-compression LZMA2 .7z archive."""
    dest_7z.parent.mkdir(parents=True, exist_ok=True)
    if dest_7z.exists():
        dest_7z.unlink()

    orig_size = _compute_source_size(source)
    seven_zip = find_7zip_binary()

    if seven_zip:
        if source.is_dir():
            if preserve_root_dir:
                cwd = source.parent
                target_arg = source.name
            else:
                cwd = source
                target_arg = "*"
        else:
            cwd = source.parent
            target_arg = source.name

        cmd = [
            seven_zip,
            "a",
            "-t7z",
            "-m0=lzma2",
            "-mx=9",
            "-mfb=64",
            "-md=64m",
            "-ms=on",
            "-mmt=on",
            "-y",
            str(dest_7z.resolve()),
            target_arg,
        ]
        proc = subprocess.run(cmd, cwd=str(cwd), capture_output=True, text=True)
        if proc.returncode != 0 or not dest_7z.exists():
            print_warning(
                f"Native 7-Zip failed ({proc.returncode}): {proc.stderr.strip() or proc.stdout.strip()}. Falling back to py7zr..."
            )
            if dest_7z.exists():
                dest_7z.unlink()
            seven_zip = None

    if not seven_zip:
        try:
            import py7zr
        except ImportError as exc:
            raise RuntimeError(
                "Neither 7-Zip CLI (7z) nor Python 'py7zr' is installed. "
                "Install 7-Zip or run 'pip install py7zr' to create .7z release archives."
            ) from exc

        filters = [{"id": py7zr.FILTER_LZMA2, "preset": 9}]
        with py7zr.SevenZipFile(dest_7z, "w", filters=filters) as archive:
            if source.is_dir():
                arc_prefix = source.name if preserve_root_dir else ""
                archive.writeall(source, arcname=arc_prefix)
            else:
                archive.write(source, arcname=source.name)

    comp_size = dest_7z.stat().st_size
    if orig_size > 0:
        savings = (1.0 - (comp_size / orig_size)) * 100.0
        print_success(
            f"Created {dest_7z.name} ({_format_size(dest_7z)} — "
            f"{savings:.1f}% smaller than {orig_size / (1024 * 1024):.1f} MB)"
        )
    else:
        print_success(f"Created {dest_7z.name} ({_format_size(dest_7z)})")
    return dest_7z


def ensure_release_assets() -> None:
    """Keep branding icon assets synchronized across packaging and desktop application."""
    print_step("Synchronizing Branding & Packaging Assets")
    desktop_ico = ROOT_DIR / "src" / "DroidForge.Desktop" / "Assets" / "droidforge.ico"
    if ICON_ICO_PATH.is_file():
        desktop_ico.parent.mkdir(parents=True, exist_ok=True)
        if not desktop_ico.exists() or compute_sha256(ICON_ICO_PATH) != compute_sha256(desktop_ico):
            shutil.copy2(ICON_ICO_PATH, desktop_ico)
            print_success("Synchronized droidforge.ico into Desktop Assets.")
        else:
            print_success("Branding icons are up to date.")
    else:
        print_warning(f"Source icon not found at {ICON_ICO_PATH}; keeping existing assets.")


def detect_android_sdk() -> Optional[Path]:
    """Locate an installed Android SDK directory across Windows, Linux, and macOS."""
    for env_key in ("ANDROID_HOME", "ANDROID_SDK_ROOT"):
        val = os.environ.get(env_key)
        if val and Path(val).exists():
            return Path(val)

    local_props = ANDROID_ROOT / "local.properties"
    if local_props.exists():
        for line in local_props.read_text(encoding="utf-8", errors="ignore").splitlines():
            if line.strip().startswith("sdk.dir="):
                raw_path = line.split("=", 1)[1].strip().replace("\\:", ":").replace("\\\\", "\\")
                if Path(raw_path).exists():
                    return Path(raw_path)

    candidates = [
        Path.home() / "AppData" / "Local" / "Android" / "Sdk",
        Path.home() / "Android" / "Sdk",
        Path.home() / "Library" / "Android" / "sdk",
    ]
    for cand in candidates:
        try:
            if cand.exists():
                return cand
        except OSError:
            continue
    return None


def _resolve_gradle_cmd() -> Optional[List[str]]:
    wrapper_name = "gradlew.bat" if sys.platform.startswith("win") else "gradlew"
    wrapper_path = ANDROID_ROOT / wrapper_name
    wrapper_jar = ANDROID_ROOT / "gradle" / "wrapper" / "gradle-wrapper.jar"
    if wrapper_path.exists() and wrapper_jar.exists():
        return [str(wrapper_path)]
    which = shutil.which("gradle")
    return [which] if which else None


def run_preflight_checks(dotnet: Path, skip_android: bool = False) -> bool:
    """Run the full .NET solution test suite and Android unit tests before packaging/publishing."""
    print_step("Running Pre-flight Quality & Test Suite")
    env = dotnet_env()

    if SOLUTION_FILE.exists():
        print("  Restoring NuGet dependencies...")
        run_command([str(dotnet), "restore", str(SOLUTION_FILE), "--nologo"], env=env)
        print("  Running full .NET Release test suite across all projects...")
        proc = run_command(
            [str(dotnet), "test", str(SOLUTION_FILE), "-c", "Release", "--no-restore", "--nologo"],
            check=False,
            env=env,
        )
        if proc.returncode != 0:
            print_error(".NET test suite failed! Aborting release build to prevent broken binaries.")
            return False
        print_success("Full .NET solution test suite passed.")
    else:
        print_warning(f"Solution file not found at {SOLUTION_FILE}; skipping .NET tests.")

    if not skip_android and ANDROID_ROOT.exists():
        sdk_dir = detect_android_sdk()
        gradle_cmd = _resolve_gradle_cmd()
        if sdk_dir and gradle_cmd:
            print("  Running Android Companion release unit tests...")
            a_env = os.environ.copy()
            a_env["ANDROID_HOME"] = str(sdk_dir)
            a_env["ANDROID_SDK_ROOT"] = str(sdk_dir)
            proc = run_command(
                gradle_cmd + ["testReleaseUnitTest", "--no-daemon"],
                cwd=ANDROID_ROOT,
                check=False,
                env=a_env,
            )
            if proc.returncode != 0:
                print_error("Android Companion unit tests failed! Aborting release build.")
                return False
            print_success("Android Companion unit tests passed.")
        else:
            print_warning("Android SDK or Gradle wrapper not found locally; skipping Android unit tests.")

    return True


def _clear_locked_windows_binary(target_exe: Path) -> None:
    """Stop any running DroidForge instance locking target_exe on Windows."""
    if not sys.platform.startswith("win") or not target_exe.exists():
        return

    try:
        target_exe.unlink()
        return
    except PermissionError:
        pass

    resolved = str(target_exe.resolve()).replace("'", "''")
    ps_cmd = (
        f"Get-CimInstance Win32_Process | "
        f"Where-Object {{ $_.ExecutablePath -eq '{resolved}' }} | "
        f"ForEach-Object {{ Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }}"
    )
    subprocess.run(["powershell", "-NoProfile", "-Command", ps_cmd], check=False, capture_output=True)
    time.sleep(0.4)

    try:
        if target_exe.exists():
            target_exe.unlink()
        return
    except PermissionError:
        fallback_old = target_exe.with_name(f"{target_exe.stem}.old.{os.getpid()}{target_exe.suffix}")
        try:
            target_exe.replace(fallback_old)
            print_warning(f"Moved locked previous binary aside -> {fallback_old.name}")
        except OSError as exc:
            print_warning(f"Could not clear existing {target_exe}: {exc}")


def publish_dotnet_pair(
    dotnet: Path,
    rid: str,
    version: str,
    output_dir: Path,
    single_file: bool = True,
    compress_inner_single_file: bool = False,
) -> bool:
    """Publish self-contained Desktop (`DroidForge`) + CLI (`droidforge-cli`) for a target RID."""
    print(f"  Publishing DroidForge + droidforge-cli ({version}) for [{rid}]...")
    env = dotnet_env()

    if output_dir.exists():
        shutil.rmtree(output_dir, ignore_errors=True)
    output_dir.mkdir(parents=True, exist_ok=True)

    common_props = [
        f"-p:Version={version}",
        "-p:PublishTrimmed=false",
        "-p:DebugType=None",
        "-p:DebugSymbols=false",
    ]
    if single_file:
        common_props.extend(
            [
                "-p:PublishSingleFile=true",
                "-p:IncludeNativeLibrariesForSelfExtract=true",
                f"-p:EnableCompressionInSingleFile={'true' if compress_inner_single_file else 'false'}",
            ]
        )
    else:
        common_props.append("-p:PublishSingleFile=false")

    desktop_cmd = [
        str(dotnet),
        "publish",
        str(DESKTOP_CSPROJ),
        "-c", "Release",
        "-r", rid,
        "--self-contained", "true",
        "--nologo",
        *common_props,
        "-o", str(output_dir),
    ]
    proc_desktop = run_command(desktop_cmd, check=False, env=env)
    if proc_desktop.returncode != 0:
        print_warning(f"Desktop self-contained publish failed for [{rid}] (cross-OS native assets may require GitHub Actions runners).")
        return False

    if CLI_CSPROJ.exists():
        cli_cmd = [
            str(dotnet),
            "publish",
            str(CLI_CSPROJ),
            "-c", "Release",
            "-r", rid,
            "--self-contained", "true",
            "-p:ErrorOnDuplicatePublishOutputFiles=false",
            "--nologo",
            *common_props,
            "-o", str(output_dir),
        ]
        proc_cli = run_command(cli_cmd, check=False, env=env)
        if proc_cli.returncode != 0:
            print_warning(f"CLI publish failed for [{rid}]; Desktop executable was built.")

    # Add license & third-party attribution notices
    for notice_name in ("LICENSE", "THIRD-PARTY-NOTICES.md", "README.md"):
        src_notice = ROOT_DIR / notice_name
        if src_notice.is_file():
            shutil.copy2(src_notice, output_dir / notice_name)

    print_success(f"Published DroidForge [{rid}] -> {output_dir}")
    return True


def build_and_run_windows_exe(dotnet: Path, version: str, skip_cli: bool = False, launch: bool = True) -> Path:
    """Build only the Windows DroidForge.exe (no tests, packaging, or publishing) and run it directly."""
    ensure_release_assets()

    machine = platform.machine().lower()
    rid = "win-arm64" if machine in {"arm64", "aarch64"} else "win-x64"

    env = dotnet_env()
    if SOLUTION_FILE.exists():
        run_command([str(dotnet), "restore", str(SOLUTION_FILE), "--nologo"], env=env)

    print_step(f"Building Self-Contained Windows .exe ({rid})")
    win_out_dir = ROOT_DIR / "artifacts" / "publish" / rid
    if win_out_dir.exists():
        shutil.rmtree(win_out_dir, ignore_errors=True)
    win_out_dir.mkdir(parents=True, exist_ok=True)

    desktop_cmd = [
        str(dotnet),
        "publish",
        str(DESKTOP_CSPROJ),
        "-c", "Release",
        "-r", rid,
        "--self-contained", "true",
        "--nologo",
        f"-p:Version={version}",
        "-p:PublishTrimmed=false",
        "-p:DebugType=None",
        "-p:DebugSymbols=false",
        "-p:PublishSingleFile=true",
        "-p:IncludeNativeLibrariesForSelfExtract=true",
        "-p:EnableCompressionInSingleFile=true",
        "-o", str(win_out_dir),
    ]
    run_command(desktop_cmd, env=env)

    if not skip_cli and CLI_CSPROJ.exists():
        run_command(
            [
                str(dotnet),
                "publish",
                str(CLI_CSPROJ),
                "-c", "Release",
                "-r", rid,
                "--self-contained", "true",
                "-p:ErrorOnDuplicatePublishOutputFiles=false",
                "--nologo",
                f"-p:Version={version}",
                "-p:PublishTrimmed=false",
                "-p:DebugType=None",
                "-p:DebugSymbols=false",
                "-p:PublishSingleFile=true",
                "-p:IncludeNativeLibrariesForSelfExtract=true",
                "-p:EnableCompressionInSingleFile=true",
                "-o", str(win_out_dir),
            ],
            env=env,
        )

    built_exe = win_out_dir / "DroidForge.exe"
    if not built_exe.is_file():
        raise RuntimeError(f"Compiled DroidForge.exe not found under {win_out_dir}")

    root_exe = ROOT_DIR / "DroidForge.exe"
    _clear_locked_windows_binary(root_exe)
    try:
        shutil.copy2(built_exe, root_exe)
        print_success(f"Synchronized root executable: {root_exe.name} ({_format_size(root_exe)})")
        final_exe = root_exe
    except Exception as exc:
        print_warning(f"Could not copy to root {root_exe.name}: {exc}")
        final_exe = built_exe

    if launch:
        print_step(f"Launching {final_exe.name} directly")
        print(f"  {Colors.BOLD}$ {final_exe}{Colors.RESET}")
        subprocess.Popen([str(final_exe)], cwd=str(final_exe.parent))
    return final_exe


def _resolve_msi_product_version(semver: str) -> str:
    m = re.match(r"^(\d+)\.(\d+)\.(\d+)-(alpha|beta|rc)\.(\d+)$", semver, re.IGNORECASE)
    if m:
        maj, minor, pat = int(m.group(1)), int(m.group(2)), int(m.group(3))
        kind = m.group(4).lower()
        pre_num = int(m.group(5))
        offset = {"alpha": 700, "beta": 800, "rc": 900}[kind]
        if pat > 0:
            return f"{maj}.{minor}.{pat - 1}.{offset + pre_num}"
        if minor > 0:
            return f"{maj}.{minor - 1}.{offset + pre_num}"
        if maj > 0:
            return f"{maj - 1}.99.{offset + pre_num}"
        return f"0.0.{pre_num}"
    m2 = re.match(r"^(\d+\.\d+\.\d+)", semver)
    if m2:
        return m2.group(1)
    raise ValueError(f"Unsupported version format for MSI ProductVersion: {semver}")


def _stage_companion_apk(staging_dir: Path, companion_apk: Optional[Path], version: str) -> None:
    """Place Companion APK into tools/companion/ so CompanionApkLocator auto-detects it next to DroidForge."""
    if companion_apk and companion_apk.is_file():
        dest_dir = staging_dir / "tools" / "companion"
        dest_dir.mkdir(parents=True, exist_ok=True)
        shutil.copy2(companion_apk, dest_dir / f"DroidForgeCompanion-{version}-release.apk")


def build_and_package_android_release(
    version: str,
    include_raw: bool = False,
) -> Tuple[List[Path], Optional[Path]]:
    """Compile DroidForgeCompanion Release APK via Gradle and package into .7z."""
    print_step("Building & Packaging DroidForge Companion (Android APK)")
    RELEASES_DIR.mkdir(parents=True, exist_ok=True)
    if not ANDROID_ROOT.exists():
        print_warning(f"Android project directory not found: {ANDROID_ROOT}; skipping Android build.")
        return [], None

    gradle_cmd = _resolve_gradle_cmd()
    sdk_dir = detect_android_sdk()

    if gradle_cmd and sdk_dir:
        print(f"  Using Android SDK: {sdk_dir}")
        env = os.environ.copy()
        env["ANDROID_HOME"] = str(sdk_dir)
        env["ANDROID_SDK_ROOT"] = str(sdk_dir)
        proc = run_command(
            gradle_cmd + ["assembleRelease", "--no-daemon"],
            cwd=ANDROID_ROOT,
            check=False,
            env=env,
        )
        if proc.returncode == 0:
            print_success("Android Gradle assembleRelease succeeded!")
        else:
            print_warning(f"Android Gradle assembleRelease exited with code {proc.returncode}.")
    else:
        missing = []
        if not sdk_dir:
            missing.append("Android SDK (ANDROID_HOME)")
        if not gradle_cmd:
            missing.append("Gradle wrapper/CLI")
        print_warning(
            f"Local Android build skipped (missing {', '.join(missing)}). "
            "GitHub Actions release workflow will build the Companion APK when a tag is pushed."
        )

    apk_dir = ANDROID_ROOT / "app" / "build" / "outputs" / "apk" / "release"
    results: List[Path] = []
    built_apk: Optional[Path] = None
    if apk_dir.exists():
        apks = sorted(apk_dir.glob("*.apk"))
        if apks:
            release_apks = [p for p in apks if "unsigned" not in p.name.lower()]
            built_apk = release_apks[0] if release_apks else apks[0]
            staged_apk_name = f"DroidForgeCompanion-{version}-release.apk"
            stage_target = (RELEASES_DIR if include_raw else BUILD_TMP_DIR) / staged_apk_name
            stage_target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(built_apk, stage_target)

            apk_7z = RELEASES_DIR / f"DroidForge-v{version}-android-companion.7z"
            compress_to_7z(stage_target, apk_7z, preserve_root_dir=False)
            results.append(apk_7z)
            if include_raw:
                results.append(stage_target)

    return results, built_apk


def package_windows_release(
    rid: str,
    version: str,
    companion_apk: Optional[Path] = None,
    include_raw: bool = False,
) -> List[Path]:
    """Package Windows standalone .7z (plus optional WiX v5 MSI in .7z and raw .exe/.msi)."""
    print_step(f"Packaging Windows ({rid}) Release Distribution")
    RELEASES_DIR.mkdir(parents=True, exist_ok=True)
    BUILD_TMP_DIR.mkdir(parents=True, exist_ok=True)

    publish_dir = BUILD_TMP_DIR / rid
    exe_file = publish_dir / "DroidForge.exe"
    if not exe_file.is_file():
        print_warning(f"No compiled {exe_file.name} found under {publish_dir}.")
        return []

    pkg_name = f"DroidForge-v{version}-windows-{rid.removeprefix('win-')}"
    staging = BUILD_TMP_DIR / pkg_name
    if staging.exists():
        shutil.rmtree(staging, ignore_errors=True)
    shutil.copytree(publish_dir, staging)
    _stage_companion_apk(staging, companion_apk, version)

    results: List[Path] = []
    # Sync convenience root executable for x64
    if rid == "win-x64":
        root_exe = ROOT_DIR / "DroidForge.exe"
        _clear_locked_windows_binary(root_exe)
        try:
            shutil.copy2(exe_file, root_exe)
        except Exception as exc:
            print_warning(f"Could not sync root DroidForge.exe: {exc}")

    if include_raw:
        direct_exe = RELEASES_DIR / f"DroidForge-{rid}.exe"
        shutil.copy2(exe_file, direct_exe)
        results.append(direct_exe)

    archive_7z = RELEASES_DIR / f"{pkg_name}.7z"
    compress_to_7z(staging, archive_7z, preserve_root_dir=False)
    results.append(archive_7z)

    # Optional WiX Toolset v5 MSI installer
    if not WIX_PACKAGE_WXS.is_file() or not ICON_ICO_PATH.is_file():
        print_warning("WiX packaging template or icon is missing; skipping .msi installer creation.")
    elif (wix_exe := find_wix()) is not None:
        print_step(f"Building Windows MSI Installer ({rid}) via WiX Toolset ({wix_exe})")
        msi_version = _resolve_msi_product_version(version)
        wix_arch = "arm64" if rid == "win-arm64" else "x64"
        ext_list_proc = run_command([str(wix_exe), "extension", "list", "-g"], check=False)
        installed_exts = ext_list_proc.stdout if hasattr(ext_list_proc, "stdout") and ext_list_proc.stdout else ""
        for ext_id, ext_spec in [
            ("WixToolset.UI.wixext", "WixToolset.UI.wixext/5.0.2"),
            ("WixToolset.Util.wixext", "WixToolset.Util.wixext/5.0.2"),
        ]:
            if ext_id not in installed_exts:
                run_command([str(wix_exe), "extension", "add", "-g", ext_spec], check=False)

        msi_name = f"DroidForge-Setup-{version}-{rid}.msi"
        msi_out = (RELEASES_DIR if include_raw else BUILD_TMP_DIR) / msi_name
        if msi_out.exists():
            msi_out.unlink()

        wix_cmd = [
            str(wix_exe),
            "build",
            str(WIX_PACKAGE_WXS),
            "-arch", wix_arch,
            "-ext", "WixToolset.UI.wixext",
            "-ext", "WixToolset.Util.wixext",
            "-d", f"ProductVersion={msi_version}",
            "-d", f"PublishDir={staging.resolve()}",
            "-d", f"IconPath={ICON_ICO_PATH.resolve()}",
            "-o", str(msi_out.resolve()),
        ]
        proc = run_command(wix_cmd, check=False)
        if proc.returncode == 0 and msi_out.is_file():
            print_success(f"Built Windows MSI: {msi_out.name} ({_format_size(msi_out)})")
            setup_7z = RELEASES_DIR / f"DroidForge-v{version}-windows-setup-{rid.removeprefix('win-')}.7z"
            compress_to_7z(msi_out, setup_7z, preserve_root_dir=False)
            results.append(setup_7z)
            if include_raw:
                results.append(msi_out)
        else:
            print_warning("WiX MSI build failed; continuing with portable .7z release archive.")
    else:
        print_warning("WiX Toolset v5 (`wix`) not found on PATH or in .dotnet/tools; skipping .msi installer creation.")

    return results


def _create_linux_launcher(dest_path: Path) -> None:
    content = """#!/usr/bin/env bash
# DroidForge Linux Launcher
set -e
DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
chmod +x "$DIR/DroidForge" 2>/dev/null || true
if [ -f "$DIR/droidforge-cli" ]; then
    chmod +x "$DIR/droidforge-cli" 2>/dev/null || true
fi
exec "$DIR/DroidForge" "$@"
"""
    dest_path.write_text(content, encoding="utf-8", newline="\n")
    try:
        dest_path.chmod(0o755)
    except Exception:
        pass


def package_unix_release(
    platform_label: str,
    rid: str,
    version: str,
    companion_apk: Optional[Path] = None,
    include_raw: bool = False,
) -> List[Path]:
    """Package Linux or macOS DroidForge distribution into ultra-compressed .7z."""
    print_step(f"Packaging {platform_label} ({rid}) Distribution")
    RELEASES_DIR.mkdir(parents=True, exist_ok=True)
    BUILD_TMP_DIR.mkdir(parents=True, exist_ok=True)

    publish_dir = BUILD_TMP_DIR / rid
    gui_bin = publish_dir / "DroidForge"
    if not gui_bin.is_file():
        print_warning(f"No compiled DroidForge binary found under {publish_dir}.")
        return []

    pkg_name = f"DroidForge-v{version}-{platform_label}"
    staging = BUILD_TMP_DIR / pkg_name
    if staging.exists():
        shutil.rmtree(staging, ignore_errors=True)
    staging.mkdir(parents=True, exist_ok=True)

    if rid.startswith("osx"):
        # Wrap inside a proper macOS .app bundle layout
        app_bundle = staging / "DroidForge.app"
        macos_dir = app_bundle / "Contents" / "MacOS"
        res_dir = app_bundle / "Contents" / "Resources"
        macos_dir.mkdir(parents=True, exist_ok=True)
        res_dir.mkdir(parents=True, exist_ok=True)

        shutil.copytree(publish_dir, macos_dir, dirs_exist_ok=True)
        for pdb_file in macos_dir.rglob("*.pdb"):
            pdb_file.unlink(missing_ok=True)
        _stage_companion_apk(res_dir, companion_apk, version)

        info_tpl = ROOT_DIR / "tools" / "packaging" / "macos" / "Info.plist.template"
        if info_tpl.is_file():
            plist_text = info_tpl.read_text(encoding="utf-8").replace("__VERSION__", version)
            (app_bundle / "Contents" / "Info.plist").write_text(plist_text, encoding="utf-8")

        mac_icon = ROOT_DIR / "tools" / "packaging" / "icons" / "droidforge-512.png"
        if mac_icon.is_file():
            shutil.copy2(mac_icon, res_dir / "droidforge.png")

        for doc in ("LICENSE", "THIRD-PARTY-NOTICES.md"):
            if (ROOT_DIR / doc).is_file():
                shutil.copy2(ROOT_DIR / doc, res_dir / doc)

        for exe_name in ("DroidForge", "droidforge-cli"):
            candidate = macos_dir / exe_name
            if candidate.is_file():
                try:
                    candidate.chmod(0o755)
                except Exception:
                    pass
    else:
        shutil.copytree(publish_dir, staging, dirs_exist_ok=True)
        _stage_companion_apk(staging, companion_apk, version)
        _create_linux_launcher(staging / "run.sh")
        for exe_name in ("DroidForge", "droidforge-cli"):
            candidate = staging / exe_name
            if candidate.is_file():
                try:
                    candidate.chmod(0o755)
                except Exception:
                    pass

    results: List[Path] = []
    if include_raw and rid.startswith("linux"):
        raw_bin = RELEASES_DIR / f"DroidForge-{platform_label}"
        shutil.copy2(gui_bin, raw_bin)
        try:
            raw_bin.chmod(0o755)
        except Exception:
            pass
        results.append(raw_bin)

    archive_7z = RELEASES_DIR / f"{pkg_name}.7z"
    compress_to_7z(staging, archive_7z, preserve_root_dir=True)
    results.append(archive_7z)
    return results


def generate_checksums(archives: List[Path]) -> Path:
    """Generate releases/SHA256SUMS.txt covering all release artifacts."""
    print_step("Generating SHA-256 Checksums")
    RELEASES_DIR.mkdir(parents=True, exist_ok=True)
    checksum_file = RELEASES_DIR / "SHA256SUMS.txt"
    lines: List[str] = []
    for archive in archives:
        if archive.exists() and archive.is_file():
            h = compute_sha256(archive)
            lines.append(f"{h}  {archive.name}")
            print(f"  {h[:16]}...  {archive.name}")

    checksum_file.write_text("\n".join(lines) + "\n", encoding="utf-8")
    print_success(f"Wrote checksums to: {checksum_file}")
    return checksum_file


def verify_release_archives(archives: List[Path], checksum_file: Path) -> None:
    """Verify every archive's SHA-256 digest and run 7-Zip/py7zr archive integrity checks."""
    print_step("Verifying Release Archive Integrity & Checksums")
    seven_zip = find_7zip_binary()

    expected_hashes: Dict[str, str] = {}
    if checksum_file.exists():
        for line in checksum_file.read_text(encoding="utf-8").splitlines():
            parts = line.strip().split(None, 1)
            if len(parts) == 2:
                expected_hashes[parts[1].strip()] = parts[0].strip().lower()

    for item in archives:
        if not item.exists() or not item.is_file():
            raise RuntimeError(f"Missing release asset for verification: {item}")

        actual_hash = compute_sha256(item).lower()
        exp_hash = expected_hashes.get(item.name)
        if not exp_hash or actual_hash != exp_hash:
            raise RuntimeError(f"Checksum mismatch for {item.name}: expected {exp_hash}, got {actual_hash}")

        if item.suffix.lower() == ".7z":
            if seven_zip:
                proc = subprocess.run([seven_zip, "t", str(item)], capture_output=True, text=True)
                if proc.returncode != 0:
                    raise RuntimeError(f"7z integrity test failed for {item.name}: {proc.stderr or proc.stdout}")
            else:
                import py7zr

                with py7zr.SevenZipFile(item, "r") as zf:
                    bad_member = zf.testzip()
                    if bad_member is not None or zf.test() is False:
                        raise RuntimeError(f"py7zr integrity test failed for {item.name}: {bad_member or 'CRC mismatch'}")

        print_success(f"Verified {item.name} ({_format_size(item)}, SHA-256 OK)")


def _upload_asset_via_gh_with_retry(
    tag: str,
    file_path: Path,
    index: int,
    total: int,
    max_attempts: int = 3,
) -> None:
    size_str = _format_size(file_path)
    for attempt in range(1, max_attempts + 1):
        suffix = f" (retry {attempt}/{max_attempts})" if attempt > 1 else ""
        print(f"  [{index}/{total}] Uploading {Colors.BOLD}{file_path.name}{Colors.RESET} ({size_str}){suffix}...")
        proc = subprocess.run(
            ["gh", "release", "upload", tag, str(file_path), "--clobber"],
            cwd=str(ROOT_DIR),
            text=True,
        )
        if proc.returncode == 0:
            print_success(f"Uploaded [{index}/{total}] {file_path.name} ({size_str})")
            return
        if attempt < max_attempts:
            wait_sec = attempt * 3
            print_warning(f"Upload failed for {file_path.name} (exit {proc.returncode}); retrying in {wait_sec}s...")
            time.sleep(wait_sec)

    raise RuntimeError(f"Failed to upload {file_path.name} after {max_attempts} attempts.")


def publish_github_release(
    owner: str,
    repo: str,
    tag: str,
    release_name: str,
    notes: str,
    files: List[Path],
    token: Optional[str] = None,
    draft: bool = False,
    prerelease: bool = False,
) -> bool:
    """Create/push tag and publish or update the GitHub release via `gh` CLI or GitHub REST API."""
    print_step(f"Publishing Release to GitHub ({owner}/{repo} @ {tag})")

    # 1. Create local annotated tag if missing and push to origin
    try:
        tag_check = subprocess.run(
            ["git", "rev-parse", "-q", "--verify", f"refs/tags/{tag}"],
            cwd=str(ROOT_DIR),
            capture_output=True,
            text=True,
        )
        if tag_check.returncode != 0:
            run_command(["git", "tag", "-a", tag, "-m", release_name], check=False)
        else:
            print(f"  Git tag '{tag}' already exists locally; keeping existing tag.")
        print("  Pushing git tag to remote origin...")
        run_command(["git", "push", "origin", tag], check=False)
    except Exception as exc:
        print_warning(f"Git tag push skipped or warning: {exc}")

    valid_files = [f for f in files if f.exists() and f.is_file()]

    # 2. Prefer authenticated GitHub CLI (`gh`)
    if shutil.which("gh"):
        gh_auth = subprocess.run(["gh", "auth", "status"], capture_output=True, text=True)
        if gh_auth.returncode == 0:
            print("  Using authenticated GitHub CLI (gh)...")
            notes_path: Optional[Path] = None
            try:
                with tempfile.NamedTemporaryFile(
                    mode="w",
                    encoding="utf-8",
                    suffix=".md",
                    prefix="df_release_notes_",
                    delete=False,
                ) as tf:
                    tf.write(notes)
                    notes_path = Path(tf.name)

                view_proc = subprocess.run(
                    ["gh", "release", "view", tag],
                    cwd=str(ROOT_DIR),
                    capture_output=True,
                    text=True,
                )
                if view_proc.returncode == 0:
                    print(f"  Release '{tag}' already exists — updating notes & assets...")
                    edit_cmd = ["gh", "release", "edit", tag, "--title", release_name, "--notes-file", str(notes_path)]
                    if draft:
                        edit_cmd.append("--draft")
                    if prerelease:
                        edit_cmd.append("--prerelease")
                    run_command(edit_cmd, check=False)
                else:
                    create_cmd = ["gh", "release", "create", tag, "--title", release_name, "--notes-file", str(notes_path)]
                    if draft:
                        create_cmd.append("--draft")
                    if prerelease:
                        create_cmd.append("--prerelease")
                    run_command(create_cmd)
                    print_success(f"Created release container {tag}")

                total_mb = sum(f.stat().st_size for f in valid_files) / (1024 * 1024)
                print(f"  Uploading {len(valid_files)} asset(s) ({total_mb:.1f} MB total)...")
                for idx, file_path in enumerate(valid_files, start=1):
                    _upload_asset_via_gh_with_retry(tag, file_path, idx, len(valid_files))

                print_success(f"Successfully published release {tag} via GitHub CLI!")
                print(f"  View online: https://github.com/{owner}/{repo}/releases/tag/{tag}")
                return True
            except Exception as exc:
                print_warning(f"gh CLI release publish encountered an issue: {exc}")
            finally:
                if notes_path and notes_path.exists():
                    try:
                        notes_path.unlink()
                    except Exception:
                        pass

    # 3. Fallback to GitHub REST API with Token
    auth_token = token or os.environ.get("GITHUB_TOKEN")
    if auth_token:
        print("  Using GitHub REST API with authorization token...")
        api_url = f"https://api.github.com/repos/{owner}/{repo}/releases"
        payload = {
            "tag_name": tag,
            "name": release_name,
            "body": notes,
            "draft": draft,
            "prerelease": prerelease,
        }

        req = urllib.request.Request(
            api_url,
            data=json.dumps(payload).encode("utf-8"),
            headers={
                "Authorization": f"Bearer {auth_token}",
                "Accept": "application/vnd.github+json",
                "User-Agent": "DroidForge-Release-Bot",
            },
            method="POST",
        )

        try:
            with urllib.request.urlopen(req) as resp:
                res_data = json.loads(resp.read().decode("utf-8"))
                upload_url = res_data["upload_url"].split("{")[0]
                release_html = res_data.get("html_url", f"https://github.com/{owner}/{repo}/releases/tag/{tag}")
                print_success(f"Created release container at {release_html}")

            for f in valid_files:
                print(f"  Uploading asset: {f.name}...")
                upload_endpoint = f"{upload_url}?name={f.name}"
                with open(f, "rb") as asset_data:
                    upload_req = urllib.request.Request(
                        upload_endpoint,
                        data=asset_data.read(),
                        headers={
                            "Authorization": f"Bearer {auth_token}",
                            "Content-Type": "application/octet-stream",
                            "User-Agent": "DroidForge-Release-Bot",
                        },
                        method="POST",
                    )
                    with urllib.request.urlopen(upload_req):
                        print_success(f"Uploaded {f.name}")

            print_success(f"All assets uploaded! Release live at: {release_html}")
            return True
        except urllib.error.HTTPError as http_err:
            print_error(f"GitHub API Error ({http_err.code}): {http_err.read().decode('utf-8')}")
        except Exception as exc:
            print_error(f"Failed to publish via GitHub API: {exc}")

    # 4. Manual Fallback Instructions
    print_warning("Could not automatically upload release due to missing GitHub authentication.")
    print(f"\n{Colors.BOLD}You can publish the release manually in seconds:{Colors.RESET}")
    print(f"1. Open: {Colors.CYAN}https://github.com/{owner}/{repo}/releases/new?tag={tag}{Colors.RESET}")
    print(f"2. Set Title: {Colors.BOLD}{release_name}{Colors.RESET}")
    print(f"3. Drag & Drop the built archives from:")
    for f in valid_files:
        print(f"   - {f.resolve()}")
    return False


def main() -> None:
    parser = argparse.ArgumentParser(
        description="One-click Build, Packaging, and GitHub Release Publisher for DroidForge"
    )
    parser.add_argument("-v", "--version", default=None, help="Release version (e.g. 8.5.0 or v8.5.0)")
    parser.add_argument("--no-publish", action="store_true", help="Build local packages without publishing to GitHub")
    parser.add_argument("--publish-only", action="store_true", help="Skip building and publish existing files from releases/")
    parser.add_argument("--token", default=None, help="GitHub Personal Access Token for REST API publishing")
    parser.add_argument("--draft", action="store_true", help="Publish release as a draft")
    parser.add_argument("--prerelease", action="store_true", help="Mark release as a pre-release")
    parser.add_argument("--skip-android", action="store_true", help="Skip Android Companion APK build and packaging")
    parser.add_argument("--skip-tests", action="store_true", help="Skip pre-flight test suites")
    parser.add_argument("--include-raw", action="store_true", help="Also include uncompressed raw .exe/.msi/.apk alongside .7z archives")
    parser.add_argument(
        "--targets",
        nargs="+",
        default=["win-x64", "linux-x64", "osx-arm64", "osx-x64"],
        choices=["win-x64", "win-arm64", "linux-x64", "linux-arm64", "osx-arm64", "osx-x64"],
        help="Desktop RID targets to build and package (default: win-x64 linux-x64 osx-arm64 osx-x64)",
    )
    parser.add_argument(
        "--exe-only",
        action="store_true",
        help="Build only the Windows DroidForge.exe (+ CLI) and run it directly without testing, publishing, or building other targets",
    )
    parser.add_argument(
        "--skip-cli",
        action="store_true",
        help="When used with --exe-only, skip rebuilding droidforge-cli.exe",
    )
    parser.add_argument(
        "--no-launch",
        action="store_true",
        help="When used with --exe-only, do not launch DroidForge.exe after building",
    )
    args = parser.parse_args()

    version = (args.version or get_default_version()).lstrip("v")
    sync_project_versions(version)
    tag = f"v{version}"
    owner, repo = detect_repo_info()

    print(f"{Colors.BOLD}{Colors.GREEN}")
    print("=" * 70)
    print("  DroidForge — Build, Packaging & Release Orchestrator")
    print(f"  Target Version: {tag} | Repository: {owner}/{repo}")
    print("=" * 70)
    print(f"{Colors.RESET}")

    dotnet = find_dotnet()

    if args.exe_only:
        exe_path = build_and_run_windows_exe(
            dotnet=dotnet,
            version=version,
            skip_cli=args.skip_cli,
            launch=not args.no_launch,
        )
        action_verb = "Built" if args.no_launch else "Built and launched"
        print_success(f"Done! {action_verb} {exe_path.name} cleanly.")
        return

    BUILD_TMP_DIR.mkdir(parents=True, exist_ok=True)
    RELEASES_DIR.mkdir(parents=True, exist_ok=True)

    archives: List[Path] = []
    if args.publish_only:
        expected_names = [
            f"DroidForge-v{version}-windows-x64.7z",
            f"DroidForge-v{version}-windows-setup-x64.7z",
            f"DroidForge-v{version}-windows-arm64.7z",
            f"DroidForge-v{version}-windows-setup-arm64.7z",
            f"DroidForge-v{version}-linux-x64.7z",
            f"DroidForge-v{version}-linux-arm64.7z",
            f"DroidForge-v{version}-macos-arm64.7z",
            f"DroidForge-v{version}-macos-x64.7z",
            f"DroidForge-v{version}-android-companion.7z",
        ]
        if args.include_raw:
            expected_names.extend([
                "DroidForge-win-x64.exe",
                f"DroidForge-Setup-{version}-win-x64.msi",
                "DroidForge-linux-x64",
                f"DroidForgeCompanion-{version}-release.apk",
            ])
        for name in expected_names:
            candidate = RELEASES_DIR / name
            if candidate.exists() and candidate.is_file():
                archives.append(candidate)
        if not archives:
            print_error(f"No built release files found in {RELEASES_DIR} for {tag}. Run without --publish-only first.")
            sys.exit(1)
    else:
        if not args.skip_tests:
            if not run_preflight_checks(dotnet=dotnet, skip_android=args.skip_android):
                sys.exit(1)
        else:
            run_command([str(dotnet), "restore", str(SOLUTION_FILE), "--nologo"], env=dotnet_env())

        ensure_release_assets()

        # 1. Build Android Companion APK first so desktop archives can bundle tools/companion/
        built_apk: Optional[Path] = None
        if not args.skip_android:
            android_archives, built_apk = build_and_package_android_release(
                version=version,
                include_raw=args.include_raw,
            )
            archives.extend(android_archives)

        # 2. Publish .NET 10 Desktop & CLI across requested RIDs
        print_step("Publishing Self-Contained .NET 10 Desktop + CLI Targets")
        built_rids: set[str] = set()
        for rid in args.targets:
            if publish_dotnet_pair(
                dotnet=dotnet,
                rid=rid,
                version=version,
                output_dir=BUILD_TMP_DIR / rid,
                single_file=True,
                compress_inner_single_file=False,
            ):
                built_rids.add(rid)

        # 3. Package ultra-compressed .7z distribution archives
        for rid in args.targets:
            if rid not in built_rids:
                continue
            if rid.startswith("win-"):
                archives.extend(
                    package_windows_release(
                        rid=rid,
                        version=version,
                        companion_apk=built_apk,
                        include_raw=args.include_raw,
                    )
                )
            elif rid == "linux-x64":
                archives.extend(package_unix_release("linux-x64", rid, version, built_apk, args.include_raw))
            elif rid == "linux-arm64":
                archives.extend(package_unix_release("linux-arm64", rid, version, built_apk, args.include_raw))
            elif rid == "osx-arm64":
                archives.extend(package_unix_release("macos-arm64", rid, version, built_apk, args.include_raw))
            elif rid == "osx-x64":
                archives.extend(package_unix_release("macos-x64", rid, version, built_apk, args.include_raw))

    if not archives:
        print_error("No release archives were generated.")
        sys.exit(1)

    # 4. Generate & verify SHA-256 Checksums + archive integrity
    checksum_file = generate_checksums(archives)
    verify_release_archives(archives, checksum_file)
    all_release_files = archives + [checksum_file]

    print_step("Build Summary & Generated Release Files")
    for f in all_release_files:
        print(f"  • {Colors.BOLD}{f.name:<48}{Colors.RESET} ({_format_size(f)})")

    # 5. Publish to GitHub
    if not args.no_publish:
        release_notes = (
            f"## DroidForge {tag}\n\n"
            f"Cross-platform Android device management, diagnostics, file transfer, maintenance, and engineering workstation.\n"
            f"All release packages are compressed with **7-Zip Ultra LZMA2 (`.7z`)** and verified against `SHA256SUMS.txt`.\n\n"
            f"### Downloads\n"
            f"- **Windows (x64 Portable `.7z`)**: [`DroidForge-v{version}-windows-x64.7z`](https://github.com/{owner}/{repo}/releases/download/{tag}/DroidForge-v{version}-windows-x64.7z)\n"
            f"- **Windows Setup Installer (`.msi` in `.7z`, if built)**: [`DroidForge-v{version}-windows-setup-x64.7z`](https://github.com/{owner}/{repo}/releases/download/{tag}/DroidForge-v{version}-windows-setup-x64.7z)\n"
            f"- **Android Companion APK (`.7z`)**: [`DroidForge-v{version}-android-companion.7z`](https://github.com/{owner}/{repo}/releases/download/{tag}/DroidForge-v{version}-android-companion.7z)\n"
            f"- **Linux (x64 `.7z`)**: [`DroidForge-v{version}-linux-x64.7z`](https://github.com/{owner}/{repo}/releases/download/{tag}/DroidForge-v{version}-linux-x64.7z)\n"
            f"- **macOS (Apple Silicon `.7z`)**: [`DroidForge-v{version}-macos-arm64.7z`](https://github.com/{owner}/{repo}/releases/download/{tag}/DroidForge-v{version}-macos-arm64.7z)\n"
            f"- **macOS (Intel x64 `.7z`)**: [`DroidForge-v{version}-macos-x64.7z`](https://github.com/{owner}/{repo}/releases/download/{tag}/DroidForge-v{version}-macos-x64.7z)\n\n"
            f"### Highlights\n"
            f"- **Hidden Folder & Transfer Queue Batching**: Reliable dot-prefixed folder selection (`.AME`), collapsible destination-folder batch grouping, and aggregate byte/file progress\n"
            f"- **Pop-Out Screen Mirroring & Telemetry HUD**: Standalone resizable `MirrorPopoutWindow`, live FPS/codec/resolution overlay, and direct View Logs error recovery\n"
            f"- **DFCP Hardening & Dynamic Diagnostics**: Separated DFCP accept/client executors with idle timeout, `companion.logs` diagnostics pull, live verbose Debug log toggle, and filterable log viewer\n"
            f"- **Android Companion v5.0.0 (`versionCode = 50000`)**: Persisted SAF folder backup access (`ACTION_OPEN_DOCUMENT_TREE`), battery-optimization readiness status, and filterable DFCP session logs\n"
        )
        publish_github_release(
            owner=owner,
            repo=repo,
            tag=tag,
            release_name=f"DroidForge {tag}",
            notes=release_notes,
            files=all_release_files,
            token=args.token,
            draft=args.draft,
            prerelease=args.prerelease,
        )
    else:
        print_success("Built and verified release packages locally (--no-publish specified).")


if __name__ == "__main__":
    main()
