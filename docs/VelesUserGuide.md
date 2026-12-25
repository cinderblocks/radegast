# Veles User Guide

**Radegast Veles** ("Veles") is the cross-platform rewrite of the Radegast
metaverse client, built on Avalonia. It runs on Windows, macOS, and Linux,
alongside **Radegast** ("Legacy"), the original Windows-only WinForms
client. This guide covers installing, updating, and getting around Veles.
For writing plugins, see the
[Plugin Creator's Guide](PluginCreatorsGuide.md); for what the bundled
plugins do, see the [Plugin Catalog](PluginCatalog.md).

> **Veles is in beta.** Every Veles release so far is a prerelease
> (version numbers like `3.0.0-beta.7`). Expect rough edges and missing
> pieces, and please [report anything that breaks](#getting-help). If you
> need a mature client on Windows today, Radegast (Legacy) is still
> available.

---

## Installing

Builds are published from [GitHub Releases](https://github.com/cinderblocks/Radegast/releases)
(look for tags starting with `Veles/`), and from
[radegast.life/downloads](https://radegast.life/downloads/). Because
Veles is in beta, releases are marked as prereleases on GitHub.

The macOS and Linux builds are self-contained: they bundle the .NET
runtime, so there's nothing else to install first. The Windows builds are
not; they need the
[.NET 10 runtime](https://dotnet.microsoft.com/download/dotnet/10.0),
which the Bundle installer below sets up for you.

### Windows

Three install options, each for x86, x64, and ARM64. Pick the one that
matches your Windows (Settings → System → About → System type):

- **`RadegastVelesBundle_<arch>_<version>.exe`** — the Bundle
  (recommended if you're not sure). It checks for the .NET 10 runtime,
  downloads and installs it if it's missing, and then installs Veles.
- **`RadegastVelesSetup_<arch>_<version>.msi`** — the standard installer
  on its own. Installs Veles under Program Files and registers it for
  auto-update, but does **not** install .NET 10, so install that first.
- **`RadegastVeles_<arch>_<version>.tbz`** — a portable archive. Extract
  anywhere and run `RadegastVeles.exe` directly; no install step, no
  registry changes. It also needs .NET 10 installed first.

If you use the MSI or the portable archive, get the plain **.NET Runtime
10** for your architecture (not the SDK). The separate Desktop Runtime
isn't required.

### macOS

Downloads are **per-architecture** — pick the DMG matching your Mac's chip
(Apple menu → About This Mac → Chip): `-osx-arm64` for Apple Silicon,
`-osx-x64` for Intel. A single DMG that runs on both isn't possible for a
self-contained .NET build (the runtime libraries are compiled per
architecture), so grabbing the wrong one will fail to launch.

It's ad-hoc signed — there's no Apple Developer ID certificate for this
project yet — so macOS treats it as coming from an unidentified developer.
To run it the first time:

1. Open the DMG and drag Radegast Veles to Applications (or wherever you
   like).
2. In Finder, right-click (or Control-click) the app, choose **Open**, and
   confirm in the dialog that appears.
3. If the app instead quits immediately (or prints "Permission denied" when
   run from a terminal), Gatekeeper's quarantine flag is blocking it
   outright, which happens on some macOS versions. In Terminal, run:
   `xattr -dr com.apple.quarantine /Applications/RadegastVeles.app`
   (adjust the path if you installed it elsewhere), then launch normally
   from Finder or `open`.

You only need to do this once per download — subsequent launches work
normally. If you'd rather avoid quarantine entirely, the `.tbz` archive
attached to the same release runs without this step as long as you extract
it with the command-line `tar`, not by double-clicking.

### Linux

Veles ships as a **`.flatpak`** bundle attached to each GitHub Release.
It's not yet published to Flathub, so install it from the downloaded file:

```bash
flatpak install --user RadegastVeles-<version>-x86_64.flatpak
flatpak run life.radegast.RadegastVeles
```

---

## Updating

Windows and macOS builds check for updates automatically in the background
and offer to install them in-app. Linux does not: Flatpak sandboxing means
Veles can't self-replace, so until it's on Flathub (where `flatpak update`
would handle it), Linux users need to grab new versions manually from
Releases.

---

## Getting Around

Veles covers the same ground as Legacy, reorganized around Avalonia
windows and panels:

- **Chat & messaging** — nearby chat, instant messages, group chat
- **Social** — friends list, group profiles and notices
- **Inventory** — inventory tree, item picker, filtering
- **Appearance** — outfits, wearables, gestures, avatar editor
- **Voice** — WebRTC voice calls, plus built-in text-to-speech (Piper) for
  voice synthesis
- **World** — 3D scene viewer, map, land/region and estate info,
  object/prim editing
- **Content creation** — script editor, mesh/image/sound/animation upload
- **Marketplace** browsing

### Preferences

**Preferences** is organized into nine tabs: **General**, **Chat**,
**Accessibility**, **Notifications**, **Voice**, **Audio**, **Graphics**,
**Grids**, and **Advanced**. General covers chat logging, auto-reconnect,
look-at privacy, and radar history. Accessibility controls whether
incoming nearby chat, personal IMs, group and conference IMs, and
notifications are read out through your screen reader, and letters,
words and lines as you move through a text box (this needs the
[Screen Reader plugin](PluginCatalog.md#screen-reader)). The rest are
scoped to what their name suggests. Plugins can add tabs of their own
after these nine.

---

## Plugins

Veles supports runtime-loadable plugins — small .NET assemblies that add
commands, menu items, preference tabs, and event hooks without needing a
full rebuild.

- Open **Plugins → Plugin Manager** to see what's loaded, start/stop or
  reload a plugin, and rescan the plugins folder after adding new files.
- The plugins folder lives next to the application itself:
  - **Windows**: next to `RadegastVeles.exe`
  - **macOS**: inside the app bundle, at
    `RadegastVeles.app/Contents/MacOS/plugins`
  - **Linux (Flatpak)**: next to the executable inside the sandbox
  - Use the Plugin Manager's **Open Folder** button rather than hunting
    for it manually, especially on macOS.
- Some plugins add their own tab to the main **Preferences** window, or
  their own **Settings** window reachable from their entry in the
  **Plugins** menu.

Veles ships with several plugins out of the box: client automation
(AutoSit/PseudoHome/LSL Helper/rule engine), chat bridges to Discord and
IRC, an email digest, a local-LLM chatbot, a content import/export
toolkit, a macro recorder, and a screen reader bridge — plus a demo plugin
as a coding reference.
The chat bridges, email digest, and chatbot all relay chat/IM content to
an external service once configured, so check each one's privacy note
before enabling it. See the [Plugin Catalog](PluginCatalog.md) for the
full rundown, or the [Plugin Creator's Guide](PluginCreatorsGuide.md) to
write your own.

---

## Getting Help

Report issues or request features at
[github.com/cinderblocks/Radegast/issues](https://github.com/cinderblocks/Radegast/issues).
