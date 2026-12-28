# Zomboid Mod Update Checker

A lightweight, single-file Windows system tray utility for monitoring **Project Zomboid (Build 42)** Steam Workshop mods.

Built in plain C# 5 / `.NET Framework 4.8` WinForms with zero external dependencies, no installer, no config files, and no disk writes. Everything stays in memory and disappears when you close it.

> **Disclaimer:** Unofficial community tool. Not affiliated with The Indie Stone or Valve.

---

## Features

- **Real-time update & install watcher** — Watches Steam's `appworkshop_108600.acf` via `FileSystemWatcher` (500 ms debounce) and pops up tray notifications when mods install or update.
- **Three-tab Mod Explorer:**
  - **Update History** — Updates and installs caught during the current session (newest batch first, alphabetical within each batch). Shows warning toasts and `[ALERT: ...]` lines when a mod shifts from `[LUA]` to `[JAVA]` or `[CHECK: ...]`, when Java/loader entries in `mod.info` change, or when a newly installed mod has flagged files.
  - **Recent on Disk (Offline)** — Default tab on launch. Lists installed mods sorted by the author's last `timeupdated` timestamp from `appworkshop_108600.acf` (no Steam connection required; uses Steam titles once fetched, otherwise local `mod.info` names or `Workshop #<id>`).
  - **Pending (Steam)** — Compares local timestamps against Steam's latest Workshop metadata and separates pending updates from removed, hidden, or unavailable items.
- **Build 42 metadata & file inspection (also works with Build 41)** — Parses `42.x.y` / `42.x` / `42` / `common` / root `mod.info` files (prioritizing `42*` and merging Java/loader keys across versions; also reads Build 41 root `mod.info`, though `41\` subfolders aren't parsed), groups multi-submod packs, scans loose files outside sub-mod folders (reported as `(Workshop root / outside sub-mods)` in packs), and runs lightweight static checks for Java loaders and unexpected binaries/scripts.
- **Inline links, Changelog viewer & right-click menu** — Click any blue Workshop ID to open it in Steam, `[Show Changelog]` to open a dedicated changelog window (up to the 10 latest entries in UTC, with **Mod Page (Steam)**, **Mod Page (Browser)**, **Full Changelog**, **Copy Notes**, and **Close** buttons), or `[Open Local Folder]` to jump straight to it in Explorer. Right-click any entry for browser links, **Copy Workshop ID**, **Copy Selected**, and **Copy to Clipboard**.
- **Fast filtering, copying & theming** — Debounced text search (150 ms), `Java / CHECK only` toggle, and Dark/Light Mode (starts in Dark Mode with native Windows dark title bar and scrollbar styling). **Copy to Clipboard** copies the currently filtered view and automatically strips inline `[Show Changelog]` / `[Open Local Folder]` link text.
- **Single-instance tray app** — Launching it a second time brings the existing window to the foreground instead of spawning a duplicate process.

---

## Requirements

- **64-bit Windows** with **.NET Framework 4.8** (pre-installed on modern Windows 10/11; change `/platform:x64` to `/platform:anycpu` when compiling if you need 32-bit Windows support)
- **Steam** with Project Zomboid Workshop content (`AppID 108600`, `appworkshop_108600.acf`)

---

## Usage

Run `Zomboid Mod Update Checker.exe`. On launch it automatically:

1. Finds your Steam library (via Steam registry keys, `libraryfolders.vdf`, and fallback to `C:\Program Files (x86)\Steam`).
2. Opens on **Recent on Disk (Offline)** and starts a single Steam check in the background.
3. Watches `appworkshop_108600.acf` while running in the system tray.

**Window & tray shortcuts:**
- Closing the window (or pressing `Esc`) hides it to the tray; pressing `Esc` in the Changelog window closes it.
- Double-clicking the tray icon or clicking a tray notification opens **Update History**.
- Use **Exit** in the window or tray menu to quit completely.

### Custom Steam Library Path (Optional)

If your library isn't detected automatically, pass one of the following as the first command-line argument:

```bat
"Zomboid Mod Update Checker.exe" "D:\SteamLibrary"
"Zomboid Mod Update Checker.exe" "D:\SteamLibrary\steamapps\workshop"
"Zomboid Mod Update Checker.exe" "D:\SteamLibrary\steamapps\workshop\appworkshop_108600.acf"
```

### System Tray Menu

- Status readout (installed mod count; notes if the file watcher is off)
- **View Update History** (shows session event count when non-zero)
- **Recent Updates on Disk (Offline)**
- **Check Pending Updates (Steam)** (displays cooldown countdown when active)
- **Test Notification**
- **Open Workshop Folder**
- **Exit**

---

## Tag Guide

| Tag | Meaning |
| --- | --- |
| `[LUA]` | Standard Lua mod (runs inside Project Zomboid's Lua sandbox). |
| `[JAVA]`, `[JAVA / ZombieBuddy]`, `[JAVA / FJL]` | Declares Java loader keys (`javaJarFile*`, `javaPkgName*`, `javaPreload*`, `ZBVersionMin`/`Max`) or a `ZombieBuddy` / `FadedJavaLoader` (`FJL`) dependency with local/declared binaries. Runs compiled Java outside the Lua sandbox. |
| `[LUA + JAVA]`, `[LUA + JAVA/ZB]`, `[LUA + JAVA/FJL]` | Multi-submod Workshop pack containing both Lua and Java sub-mods. |
| `[JAVA Framework]` | The official **ZombieBuddy** Workshop item (`3619862853` with `id=ZombieBuddy`), which is exempted from native/stray binary warnings. |
| `[CHECK: Uses ZombieBuddy / FJL (no JAR in this folder)]` | Declares a Java loader dependency without a local JAR/binary in that Workshop folder (may live in a companion mod). |
| `[CHECK: Contains unlisted .jar/.class file]` | Found `.jar` or `.class` files without matching Java/loader declarations in `mod.info` (appends `, partial scan` if scan limits were also hit). |
| `[CHECK: Includes program/library file (...)]` | Found `.exe`, `.dll`, `.so`, `.dylib`, `.com`, `.drv`, `.msi`, `.pif`, `.scr`, or `.sys` (appends `, partial scan` if scan limits were also hit). |
| `[CHECK: Includes script file (...)]` | Found `.bat`, `.cmd`, `.hta`, `.js`, `.jse`, `.ps1`, `.psm1`, `.vbs`, `.vbe`, or `.wsf` (appends `, partial scan` if scan limits were also hit). |
| `[CHECK: mod.info JAR path points outside mod folder]` | A `javaJarFile*` entry is rooted, contains `:`, traverses outside the mod folder, or crosses a reparse point. |
| `[CHECK: Unusually large mod.info (>256 KB)]` | Skipped parsing a `mod.info` larger than 256 KB. |
| `[CHECK: Contains linked folder/shortcut]` | Detected a symlink, junction, or reparse point inside the item. |
| `[CHECK: Could not read part of folder]` | Filesystem error or permissions issue while enumerating/reading. |
| `[CHECK: Partial scan - ...]` | Folder hit safety scan limits (>16,384 folders or depth >24). |
| `[CHECK: N sub-mod(s) to review]` | Multi-submod pack where one or more sub-mods (or stray files in `(Workshop root / outside sub-mods)`) triggered a `[CHECK: ...]` flag. |

> **Important:** `[CHECK: ...]` flags are **automated extension and metadata checks — not virus alerts or malware scans.** Legitimate mods sometimes include helper scripts (`.js`, `.bat`, etc.) or split loader dependencies across separate Workshop items. Click `[Open Local Folder]` to inspect flagged files yourself.

---

## Privacy, Disk & Network Policy

- **Read-only local access:** Reads Steam's install path from the Windows registry (read-only), reads `libraryfolders.vdf` (capped at 4 MB), `appworkshop_108600.acf` (capped at 32 MB), and installed Workshop folders (read-only Win32 enumeration). Does **not** create config files, logs, caches, or registry entries on disk.
- **In-memory only:** Update history (capped at 512 KB), fetched Steam titles, changelog cache, and the Dark/Light Mode toggle reset when the app exits.
- **Clipboard access:** Only writes to the clipboard when you explicitly click a Copy button or menu item.
- **Network requests (no API key required):**
  - **Steam Web API** (`POST https://api.steampowered.com/ISteamRemoteStorage/GetPublishedFileDetails/v1/`): Runs once on launch + manual **Check Steam Updates** only (**zero background polling**). Sequential batches of 100 IDs (250 ms delay), 60 s cooldown, 5 min backoff on HTTP 403/429, 10 s timeout, redirects disabled, 16 MB response cap.
  - **Steam Workshop Changelog** (`GET https://steamcommunity.com/sharedfiles/filedetails/changelog/<id>`): Fetched **only** when you click `[Show Changelog]` or choose **View Changelog**. Displays up to 10 recent entries (UTC), cached in memory for 10 min (up to 20 mods), 4 s cooldown, 5 min backoff on HTTP 403/429, 10 s timeout, redirects disabled, 2 MB response cap.
  - Uses OS default TLS (Windows Schannel) with TLS 1.2 fallback.

---

## Building from Source

No Visual Studio or SDK required — run `build.bat`, or compile directly with the `.NET Framework 4.8` compiler built into Windows:

```bat
C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /noconfig /optimize+ /debug- /warn:4 /platform:x64 /highentropyva+ /subsystemversion:6.00 /codepage:65001 /target:winexe /win32icon:app.ico /resource:app.ico,ZomboidModUpdateChecker.app.ico /r:System.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll /out:"Zomboid Mod Update Checker.exe" ZomboidModUpdateChecker.cs
```

- **No custom icon?** Remove `/win32icon:app.ico` and `/resource:app.ico,ZomboidModUpdateChecker.app.ico`; the app falls back to the standard Windows information icon.
- **32-bit Windows:** Change `/platform:x64` to `/platform:anycpu`.
- **Roslyn / newer SDK compiler:** Add `/langversion:5` if you want to enforce C# 5 compatibility explicitly.

> **SmartScreen / Antivirus note:** Because the prebuilt `.exe` is an unsigned single-file binary, Windows SmartScreen or heuristic AV scanners may occasionally flag it. If you prefer not to run prebuilt binaries, the entire program is a single readable `.cs` file you can inspect and compile yourself with the command above.

---

## Verification (`v1.0.0.0` Prebuilt Release)

```text
b5f7b642166a7c19ee70a384bd464f204e299e421baebb6d2644b3d3e0a54289  Zomboid.Mod.Update.Checker.exe
```

Verify a downloaded release binary:

```bat
certutil -hashfile "Zomboid.Mod.Update.Checker.exe" SHA256
```

or in PowerShell:

```powershell
Get-FileHash ".\Zomboid.Mod.Update.Checker.exe" -Algorithm SHA256
```

> *Note: This checksum verifies the `v1.0.0.0` prebuilt release `.exe` only. Compiling `ZomboidModUpdateChecker.cs` yourself with `.NET Framework` `csc.exe` embeds a fresh timestamp and module ID (MVID), so your local hash will not match.*

---

## Limitations

- Windows and Steam Workshop only (Project Zomboid AppID `108600`, Build 42 folder layout).
- Monitors changes reported by Steam; does not download or manage mod updates itself.
- Does not inspect inside `.jar`, `.class`, archive, or `.lua` files.
- Changelog parsing relies on Steam Community's HTML layout and may return empty/redirect notices for hidden, removed, or age-gated items (use **Full Changelog** / **Mod Page (Browser)** in those cases).
- All session history, cached titles/changelogs, and theme state reset when the app exits.

---

## License

Licensed under the [MIT License](LICENSE).
