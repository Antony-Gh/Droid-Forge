# Licensing & Intellectual Property Audit

> **Mandatory Disclaimer:** This audit is a technical engineering review based on inspected license files, manifests, and repository notices on 2026-12-01. **It does NOT constitute legal advice or definitive legal clearance.** Any plan to reuse third-party source code, binaries, or visual assets — or to select a commercial/dual-license distribution model for DroidForge — MUST be reviewed by qualified legal counsel.

---

## 1. Core IP & Clean-Room Rules for DroidForge

We strictly distinguish five levels of interaction with reference repositories:

| Level | Description | Policy for DroidForge |
|---|---|---|
| **1. Learning from a general engineering idea** | Understanding Android OS behavior (e.g., `pm list packages -f -U -i` flag order, `/sdcard/` symlink behavior, ADB Sync v2 protocol, bounded ring buffers) | **PERMITTED** across all repositories (ideas, protocols, and OS command semantics are not copyrightable source code). |
| **2. Independently implementing a similar feature** | Writing original C#/.NET/Avalonia code inside DroidForge's own architecture without copying competitor code | **DEFAULT RECOMMENDED APPROACH** for every Phase 2+ capability. |
| **3. Copying source code** | Direct copy-paste of files or functions | **PROHIBITED** for GPL-3.0 (`ADBKit`) and unlicensed artifacts (`ACBridge`), and **AVOIDED BY DEFAULT** even for MIT repos to preserve clean IP provenance. |
| **4. Adapting / translating source code** | Line-by-line porting (e.g., Rust/Go/WPF -> C#/Avalonia) | **TREATED AS DERIVATIVE WORK** — prohibited for GPL-3.0 (`ADBKit`) and avoided for all reference repos. |
| **5. Reusing icons, images, fonts, or branding** | Copying `.png`, `.svg`, `.ico`, themes, or trademarks | **STRICTLY PROHIBITED** — several MIT repos embed separately licensed or attribution-restricted icons (`CC BY-SA 3.0`, `Icons8`, `Vecteezy`, Google Android Robot `CC BY 3.0`). DroidForge uses 100% original artwork. |

---

## 2. Reference Repository License Compatibility Matrix

| Repository | Declared Repo License | Commercial Use | Modification | Redistribution | Attribution Required | Copyleft / Source Disclosure | Derivative Works Inherit License? | Third-Party Dependency / Asset Traps Discovered | Clean-Room Idea Study | Code/Asset Reuse Verdict |
|---|---|---|---|---|---|---|---|---|---|---|
| **ADBKit** (`3ed6c8e`) | **GPL-3.0** (`LICENSE`) | Yes *(under GPL-3.0)* | Yes *(under GPL-3.0)* | Yes *(under GPL-3.0)* | Yes (copyright + GPLv3 notice) | **YES — Strong Copyleft** (entire combined work must be GPL-3.0) | **YES (GPL-3.0)** | Frontend uses `@astryxdesign/core`, Tabler icons (MIT), Google Sans Flex; Go deps MIT/BSD (`wails`, `androidbinary`, `pty`) | Allowed (concepts only) | **DO NOT COPY OR ADAPT ANY CODE OR ASSETS** |
| **Droidsmith** (`a56496c`) | **MIT** (`LICENSE`) | Yes | Yes | Yes | Yes (copyright + MIT notice) | No | No | Very clean! `deny.toml` blocks GPL/LGPL/AGPL crates; explicit `third-party-notices.json` lists MIT/Apache-2.0/BSD/ISC/MPL-2.0 crates; `packs/` & `quirks/` YAML are MIT | Allowed | **Independent implementation preferred** (zero code copying needed; Rust->C# mismatch anyway) |
| **QADB** (`c80a11b`) | **MIT** (`LICENSE`) | Yes *(for Kotlin code)* | Yes *(for Kotlin code)* | **RESTRICTED for bundled binaries!** | Yes + **separate notices for bundled tools** | **YES for bundled FFmpeg/libusb DLLs!** | Depends on FFmpeg build flags (LGPL-2.1+ / GPL) | **CRITICAL TRAP:** Commits precompiled `scrcpy` (Apache-2.0), `adb` (Apache-2.0 / Android SDK terms), `SDL2.dll` (zlib), **FFmpeg `avcodec-61`/`avformat-61`/`avutil-59`/`swresample-5` (LGPL/GPL)**, and **`libusb-1.0.dll` (LGPL-2.1)** in `appResources/`! | Allowed | **DO NOT COPY BUNDLED BINARIES**; independent C# implementation only |
| **AndroidDeviceToolkit.NET** (`7f2957d`) | **MIT** (`LICENSE`) | Yes | Yes | Yes | Yes (copyright + MIT notice) | No | No | No external NuGet deps (`net8.0` BCL only); design closely mirrors Xamarin `AndroidSdk.NET` (MIT) | Allowed | **No value in copying** (inferior to DroidForge's `SafeProcessRunner`) |
| **adb-manager** (`c72fe85`) | **MIT** (`LICENSE`) | Yes *(Python scripts only)* | Yes *(Python scripts only)* | **NO for `acbridge.apk`!** | Yes | No *(for `.py`)* | No *(for `.py`)* | **CRITICAL TRAP:** Bundles `tools/ACBridge/acbridge.apk` with **NO license and NO source code** (all rights reserved by default) + 80 `.png` icons of unverified origin! | Allowed | **DO NOT COPY CODE, ICONS, OR `acbridge.apk`** |
| **DroidLink** (`a517f24`) | **MIT** (`LICENSE`) | Yes | Yes | Yes | Yes (copyright + MIT notice) | No | No | Uses `rusqlite` (MIT), `tauri` (MIT/Apache-2.0), Radix UI / Lucide (MIT/ISC); **commits `android/droidlink-companion.p12` keystore** (security issue, not IP reuse target) | Allowed | **Independent implementation preferred** (Phase 3+ only) |
| **ADB-Explorer** (`93d0ec4`) | **MIT** (`LICENSE`) | Yes *(C# core)* | Yes *(C# core)* | **MIXED for assets/libs!** | Yes + **multi-license asset attributions** | **YES for LGPLv3 & CC BY-SA 3.0 assets/libs!** | **YES for CC BY-SA 3.0 / LGPLv3 components** | **CRITICAL TRAP:** `licences/` includes `LGPLv3.txt`, `CC BY-SA 3.0.txt`, `Apache License.txt`, `Android_icon_license.txt` (CC-BY 3.0), `Fluent System Icons` (MIT), `icons8.com` (mandatory About link), `vecteezy.com` (attribution link); also commits forked `AdvancedSharpAdbClient.dll` (MIT/Apache fork) and `Emoji.Wpf.dll` | Allowed | **DO NOT COPY ASSETS OR FORKED DLLs**; independently implement protocols & algorithms in clean C# |

---

## 3. DroidForge's Own Dependency & External-Tool Licensing Posture

### 3.1 Current NuGet Dependencies (All Permissive)
Inspecting DroidForge's `.csproj` files, every current runtime and test dependency is permissive:
- **Avalonia UI (`11.3.*`)** — MIT
- **CommunityToolkit.Mvvm** — MIT
- **Microsoft.Extensions.DependencyInjection / Logging** — MIT
- **Microsoft.Data.Sqlite / SQLitePCLRaw** — MIT / Apache-2.0
- **Dapper** — Apache-2.0
- **Serilog / Sinks.File** — Apache-2.0
- **xUnit / Microsoft.NET.Test.Sdk** — Apache-2.0 / MIT

### 3.2 Candidate Future Dependencies (Evaluated Before Adoption)
Per Section 15 of the engineering rules, **zero new dependencies are required for Phase 2 File Manager + App Manager** (`.NET 10` BCL already provides `System.IO.Compression.ZipArchive`, `System.Net.Sockets`, `System.Security.Cryptography`, and `System.Text.Json`).

Two optional future dependencies are flagged for review before adoption:
1. **QR Code Generation (Optional Phase 2.1 for Wireless QR Pairing):** `Net.Codecrete.QrCodeGenerator` (MIT, zero native deps, actively maintained, cross-platform `.NET`) — clean permissive license, minimal attack surface.
2. **Direct ADB Sync Protocol Client (Optional Phase 2.1 optimization):** Recommend writing a **tiny (~400-line) clean-room C# ADB daemon loopback client** directly on `System.Net.Sockets.TcpClient` (zero external NuGet dependency, zero forked DLL risk, full `.NET 10` `CancellationToken` & `stat_v2` support) rather than taking an external dependency on `AdvancedSharpAdbClient` (whose upstream had the `stat_v2` time-offset bug that forced ADB-Explorer to maintain a private fork!).

### 3.3 External Tools (`adb`, `fastboot`, `scrcpy`) Distribution Strategy
- **Never bundle `adb`, `fastboot`, `scrcpy`, FFmpeg, or `libusb` binaries directly inside the DroidForge repository or default installer.**
  - *Why:* Official Google Android Platform-Tools are distributed under the **Android SDK License Agreement** (which includes click-through terms and redistribution restrictions), and `scrcpy` portable Windows builds ship **FFmpeg** (`LGPL-2.1+`/`GPL`) and **`libusb-1.0`** (`LGPL-2.1`).
  - *Recommended Policy:* Discover user-installed tools cleanly (`ToolLocator`), and if an optional guided downloader is added in Phase 3+, present the official upstream license agreement explicitly and verify exact SHA-256 checksums against upstream releases (mirroring `ADBKit`'s pin verification discipline without copying its GPL code).

---

## 4. Items Requiring Legal Review Prior to Commercial Release

1. **DroidForge License Selection:** Confirm DroidForge's own license (e.g., MIT, Apache-2.0, BSL, or Proprietary Commercial) and add a top-level `LICENSE` and `THIRD-PARTY-NOTICES.md` file (inspired by Droidsmith's `third-party-notices.json` + license-gate CI discipline).
2. **Trademark & Naming Clearance:** Verify "DroidForge" brand clearance and ensure all references to "Android", "Google", "Pixel", "Samsung", etc. follow nominative fair-use / trademark guidelines (never using Google's Android Robot logo or OEM logos).
3. **Guided Platform-Tools / `scrcpy` Download UX (Phase 3+):** Confirm legal compliance with Google's Android SDK License Agreement before implementing any automated download of `platform-tools-*.zip`.
4. **Clean-Room Documentation:** Keep DroidForge's Phase 2 implementation strictly authored from these architectural specifications and official AOSP/Android documentation, ensuring zero inadvertent copying from `ADBKit` (GPL-3.0) or third-party assets from `ADB-Explorer`/`QADB`/`adb-manager`.
