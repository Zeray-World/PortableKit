# PortableKit (便携工坊)

**Language**: English | [简体中文](README.md)

Turn Windows installers into **portable, double-click-ready folders** you can copy anywhere:
drop an installer → structural feasibility analysis → multi-strategy unpacking → a portable launcher with registry transaction rollback.

![Platform](https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011-2563eb?logo=windows&logoColor=white)
![.NET](https://img.shields.io/badge/.NET%20Framework-4.x-512bd4?logo=dotnet&logoColor=white)
![UI](https://img.shields.io/badge/UI-WinForms-blue)
![License](https://img.shields.io/badge/License-MIT-green)

- Full documentation (Chinese) → [`docs/使用说明.md`](./docs/使用说明.md)
- Build → run [`build.bat`](./build.bat). Uses the .NET Framework 4.x compiler already built into Windows — no Visual Studio required.

---

## How it works

1. **No app-name blacklists or whitelists** — detection is based on structural evidence: kernel/driver API imports, WFP network filter imports, shell-extension exports, autorun strings, embedded archive signatures (7z, RAR, ZIP, CAB, NSIS, Inno), and manifest execution level. Unrecognized targets are marked "for reference only" instead of getting a blind 100/100 score.
2. **Multi-strategy unpacking with fallback** — `innoextract` for Inno Setup (also parses `install_script.iss` for registry entries and main executable hints), `7za` for 7z / NSIS / RAR / CAB (with loop-safe nested `.7z` and `.msi` extraction), `msiexec /a` (with UAC retry) and 7-Zip fallback for MSI, and a built-in zip-slip-safe extractor for MSIX / APPX.
3. **Three-tier registry handling**
   - `HKCU` entries are pre-written by the launcher after taking a snapshot and **rolled back on exit**, including deleting newly created empty key chains.
   - `HKLM` / `HKCR` entries go into a `注册表补丁.reg` file (**UTF-16 LE with BOM**, directly importable by `regedit` / `reg import`) plus an elevated import `.bat` and a matching cleanup `.reg`.
   - Kernel drivers and services are flagged honestly as structural obstacles.
4. **Environment redirection** — redirects `APPDATA`, `LOCALAPPDATA`, `USERPROFILE` and `TEMP`/`TMP` into `Data\` for child processes. The launcher waits for remaining child processes in the app directory before rolling back the registry journal.

## Build & layout

Put `7za.exe` and `innoextract.exe` (plus their DLL dependencies) into `bin\`, then run `build.bat`. Output goes to `dist\` (`PortableKit.exe` GUI and `dist\bin\PortableLauncher.exe`).

```
src/
├─ Common/       Win32 P/Invoke and process runner
├─ Analyzer/     Hand-written PE parser, structural rules, scoring, report
├─ Launcher/     Portable launcher & registry journal (snapshot / rollback)
├─ Packer/       Unpacker engine, .reg / .bat generator, packing pipeline
└─ UI/           Pure WinForms custom-drawn UI
```

## License

Source code is licensed under the **MIT License**.
7-Zip (`7za.exe`, LGPL) and innoextract (zlib/libpng) belong to their respective authors and are not bundled in this repository.
