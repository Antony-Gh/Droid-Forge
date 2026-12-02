# Third-Party Software Notices and Licenses

DroidForge is licensed under the MIT License (see `LICENSE`).
Self-contained desktop builds of DroidForge include the following open-source managed packages, native libraries, and bundled assets (verified from the `DroidForge.Desktop` resolved dependency graph, 65 packages total, zero copyleft dependencies).

---

## 1. External Tools Not Bundled (Android Platform-Tools)

- **Android Debug Bridge (`adb`) and `fastboot`** are **not** bundled or redistributed inside DroidForge installers or portable archives.
- DroidForge invokes user-installed or host-configured Android SDK Platform-Tools (distributed separately by Google under the Apache License 2.0 and the Android SDK Terms and Conditions).

---

## 2. Managed NuGet Packages (Direct & Transitive)

| Component / Package Group | Version | License |
| :--- | :--- | :--- |
| **Avalonia UI** (`Avalonia`, `Avalonia.Desktop`, `Avalonia.Themes.Fluent`, `Avalonia.Skia`, `Avalonia.Win32`, `Avalonia.X11`, `Avalonia.FreeDesktop`, `Avalonia.Native`, `Avalonia.Remote.Protocol`, `Avalonia.BuildServices`) | `11.3.23` (`BuildServices` `11.3.2`) | MIT |
| **Avalonia.Fonts.Inter** (package wrapper + Inter typeface) | `11.3.23` | MIT (package) / SIL OFL-1.1 (Inter font by Rasmus Andersson) |
| **CommunityToolkit.Mvvm** | `8.4.2` | MIT |
| **Dapper** | `2.1.100` | Apache-2.0 |
| **MicroCom.Runtime** | `0.11.0` | MIT |
| **Microsoft.Data.Sqlite** & `Microsoft.Data.Sqlite.Core` | `10.0.15` | MIT |
| **Microsoft.Extensions.*** (`Configuration`, `DependencyInjection`, `Diagnostics`, `FileProviders`, `FileSystemGlobbing`, `Hosting`, `Logging`, `Options`, `Primitives`, and `.Abstractions` packages) | `10.0.15` | MIT |
| **Microsoft.NET.ILLink.Tasks** *(build-time only)* | `10.0.15` | MIT |
| **Serilog** (`Serilog` `4.4.1`, `Serilog.Extensions.Hosting` `10.0.0`, `Serilog.Extensions.Logging` `10.0.0`, `Serilog.Sinks.File` `7.0.0`) | `4.4.1`–`10.0.0` | Apache-2.0 |
| **SkiaSharp** & **HarfBuzzSharp** (managed bindings) | `2.88.9` / `8.3.1.1` | MIT |
| **SQLitePCLRaw** (`bundle_e_sqlite3`, `core`, `provider.e_sqlite3`) | `2.1.13` | Apache-2.0 |
| **System.Diagnostics.EventLog** | `10.0.15` | MIT |
| **Tmds.DBus.Protocol** | `0.21.3` | MIT |
| **.NET 10 Runtime** (included in self-contained builds) | `10.0.x` | MIT |

---

## 3. Native Platform Libraries Shipped in Self-Contained Builds

| Native Component | Package & Version | Platform(s) | License / Attribution |
| :--- | :--- | :--- | :--- |
| **ANGLE (`libEGL`, `libGLESv2`)** | `Avalonia.Angle.Windows.Natives` `2.1.25547.20250602` | Windows | BSD-3-Clause — Copyright 2018 The ANGLE Project Authors |
| **Avalonia Native (`libAvaloniaNative`)** | `Avalonia.Native` `11.3.23` | macOS | MIT — Copyright (c) AvaloniaUI OÜ |
| **Skia (`libSkiaSharp`)** | `SkiaSharp.NativeAssets.{Win32,macOS,Linux}` `2.88.9` | Windows, macOS, Linux | MIT (SkiaSharp) / BSD-3-Clause (Google Skia Graphics Engine) |
| **HarfBuzz (`libHarfBuzzSharp`)** | `HarfBuzzSharp.NativeAssets.{Win32,macOS,Linux}` `8.3.1.1` | Windows, macOS, Linux | MIT (HarfBuzzSharp) / Old MIT (The HarfBuzz Project) |
| **SQLite (`e_sqlite3`)** | `SQLitePCLRaw.lib.e_sqlite3` `2.1.13` | Windows, macOS, Linux | Apache-2.0 (packaging) / Public Domain (SQLite) |

---

## 4. BSD-3-Clause Notice (ANGLE & Skia)

Redistribution and use in source and binary forms, with or without modification, are permitted provided that the following conditions are met:

1. Redistributions of source code must retain the copyright notice, this list of conditions and the following disclaimer.
2. Redistributions in binary form must reproduce the copyright notice, this list of conditions and the following disclaimer in the documentation and/or other materials provided with the distribution.
3. Neither the name of the copyright holder nor the names of its contributors may be used to endorse or promote products derived from this software without specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS" AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE DISCLAIMED.
