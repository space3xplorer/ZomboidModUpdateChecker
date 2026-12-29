# Zomboid Mod Update Checker
*Workshop Update Monitor & Local Mod Explorer*

<p>
<img width="500" alt="programImageShowcase1" src="https://github.com/user-attachments/assets/a3ef69b5-2af6-49de-b183-074eed989ed6" />
<img width="500" alt="programImageShowcase2" src="https://github.com/user-attachments/assets/151914ea-8dcf-45a7-9c05-2c25412ff1fa" />
</p>

A lightweight, single-file Windows desktop utility that lives in your system tray to **monitor and explore** your installed **Project Zomboid** Steam Workshop mods (built for **Build 42**; works with **Build 41** too).

**[Download Latest Release](https://github.com/space3xplorer/ZomboidModUpdateChecker/releases/latest)**

Built in plain C# 5 / `.NET Framework 4.8` WinForms with zero external dependencies, no installer, no config files, and no disk writes. Everything stays in memory and disappears when you close it.

> **Disclaimer:** Unofficial community tool. Not affiliated with The Indie Stone or Valve.

---

## Features

- **Live update notifications** — Watches Steam in the background and pops up a Windows notification whenever a mod installs or updates.
- **Three-tab Mod Explorer:**
  - **Update History** — Everything installed or updated since launch, newest first. Warns you if a mod switches from Lua to Java, changes its loader settings, or ships with files worth checking.
  - **Recent on Disk (Offline)** — Opens by default. Shows when each installed mod was last updated by its author using local Steam data (works offline).
  - **Pending (Steam)** — Checks if Steam has newer versions waiting, and lists mods that were removed or hidden from the Workshop.
- **Build 42 & Build 41 mod checks** — Groups multi-mod packs, tags `[LUA]` vs. `[JAVA]` mods, and flags unexpected scripts or executables (including loose files sitting outside sub-mod folders). *(Reads Build 41 root `mod.info` too, though `41\` subfolders aren't parsed.)*
- **Quick links & browser fallback** — Click a blue Workshop ID or `[Show Changelog]` to open the mod page or changelog notes in Steam. If Steam isn't running, click again to open them in your selected or default browser (choose one via **Pick Browser**). Click `[Open Local Folder]` to jump straight to that mod in File Explorer, or right-click any mod for browser links and copy options.
- **Filter, copy & Dark Mode** — Type to filter mods, toggle **Java / CHECK only**, switch between Dark and Light Mode, and copy the filtered list cleanly to your clipboard (without the inline button labels).
- **Lightweight tray utility** — Closing the window hides it to the system tray, and launching it again just brings the open window back to the front.

---

## Requirements

- **64-bit Windows** with **.NET Framework 4.8** (pre-installed on modern Windows 10/11; change `/platform:x64` to `/platform:anycpu` when compiling if you need 32-bit Windows support)
- **Steam** with Project Zomboid Workshop content (`AppID 108600`, `appworkshop_108600.acf`)

---

## Usage

Run `Zomboid.Mod.Update.Checker.exe` *(or `Zomboid Mod Update Checker.exe` if compiled locally)*. On launch it automatically:

1. Finds your Steam library (via Steam registry keys, `libraryfolders.vdf`, and fallback to `C:\Program Files (x86)\Steam`).
2. Opens on **Recent on Disk (Offline)** and starts a single Steam check in the background.
3. Watches `appworkshop_108600.acf` while running in the system tray.

> [!NOTE]
> **Network Usage:** The only network usage is through Steam's public API to fetch latest update timestamps, item availability, and Workshop titles (since `mod.info` and Workshop titles can differ). Read the privacy policy below for more details.

**Window & tray shortcuts:**
- Closing the window (or pressing `Esc`) hides it to the tray.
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

- **Read-only local access:** Does **not** create config files, logs, caches, or registry entries on disk. Only reads Steam's install path, `libraryfolders.vdf`, `appworkshop_108600.acf`, `mod.info` files, and installed Workshop folder file names/extensions (never runs, loads, or uploads mod files, and skips symlinks/junctions). Opening **Pick Browser** reads your installed browsers from Windows so you can choose one.
- **In-memory only:** Update history, fetched Steam titles, mod tags, your selected browser, and the Dark/Light Mode toggle all reset when it exits.
- **Clipboard access:** Only writes to the clipboard when you explicitly click a Copy button or menu item.
- **External links & folders:** Checks whether Steam is running to open Workshop pages and changelogs inside Steam (`steam://`), or falls back to your chosen/default browser when Steam is closed (or via right-click). Only Steam Workshop links are allowed — it does **not** fetch or scrape those pages itself. Folder links open directly in File Explorer.
- **Network requests (no API key required):**
  - **Steam Web API** (`POST https://api.steampowered.com/ISteamRemoteStorage/GetPublishedFileDetails/v1/`): Runs once on launch + manual **Check Steam Updates** only (**zero background polling**). Sends only your installed Workshop mod IDs — no account info, API key, file paths, or mod contents.
  - Sequential batches of 100 IDs (250 ms delay), 60 s cooldown, 5 min backoff on HTTP 403/429, 10 s timeout, redirects disabled, and response size capped.
  - Uses OS default TLS (Windows Schannel) with TLS 1.2 fallback.

---

## Building from Source

No Visual Studio or SDK required — run `build.bat`, or compile directly with the `.NET Framework 4.8` compiler built into Windows:

```bat
C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /noconfig /optimize+ /debug- /warn:4 /warnaserror+ /platform:x64 /highentropyva+ /subsystemversion:6.00 /codepage:65001 /target:winexe /win32icon:app.ico /resource:app.ico,ZomboidModUpdateChecker.app.ico /r:System.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll /out:"Zomboid Mod Update Checker.exe" ZomboidModUpdateChecker.cs
```

- **No custom icon?** Remove `/win32icon:app.ico` and `/resource:app.ico,ZomboidModUpdateChecker.app.ico`; it falls back to the standard Windows information icon.
- **32-bit Windows:** Change `/platform:x64` to `/platform:anycpu`.
- **Roslyn / newer SDK compiler:** Add `/langversion:5` if you want to enforce C# 5 compatibility explicitly.

> **SmartScreen / Antivirus note:** Because the prebuilt `.exe` is an unsigned single-file binary, Windows SmartScreen or heuristic AV scanners may occasionally flag it. If you prefer not to run prebuilt binaries, the entire program is a single readable `.cs` file you can inspect and compile yourself with the command above.

---

## Limitations

- Windows and Steam Workshop only (Project Zomboid AppID `108600`; tuned for Build 42 folder layout — Build 41 root `mod.info` also works, though `41\` subfolders aren't parsed).
- Monitors changes reported by Steam; does not download or manage mod updates itself. It just presents what you have downloaded in a clean and easy way to check already installed mods, and see if there are any pending updates so you can know in advance what will update.
- Does not inspect inside `.jar`, `.class`, archive, or `.lua` files.
- All session history, cached titles/mod tags, selected browser, and theme state reset when it exits.

---

## License

Licensed under the [MIT License](LICENSE).
