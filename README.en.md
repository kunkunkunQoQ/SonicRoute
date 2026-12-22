<!-- Generated from docs/readme/shared.json, docs/readme/locales/en-US.json, and docs/readme/releases/v2.20.json. Run node docs/readme/generate.cjs after editing. -->
<!-- AI / LLM Context: https://github.com/kunkunkunQoQ/SonicRoute/wiki/AI -->
# 🎧 SonicRoute 2.20

[简体中文](README.md) | **English** | [繁體中文](README.zh-TW.md) | [日本語](README.ja.md) | [한국어](README.ko.md) | [Deutsch](README.de.md) | [Français](README.fr.md) | [Español](README.es.md) | [Русский](README.ru.md) | [🤖 AI](README.ai.md)

[![Version: v2.20](https://img.shields.io/static/v1?label=Version&message=v2.20&color=34A853&logo=github&logoColor=white)](docs/release-v2.20.md) [![License: GPL-3.0-only](https://img.shields.io/static/v1?label=License&message=GPL-3.0-only&color=blue)](LICENSE) [![Platform: Windows 10 | 11](https://img.shields.io/static/v1?label=Platform&message=Windows+10+%7C+11&color=blue)](https://github.com/kunkunkunQoQ/SonicRoute) [![Architecture: x64 | ARM64](https://img.shields.io/static/v1?label=Architecture&message=x64+%7C+ARM64&color=orange)](https://github.com/kunkunkunQoQ/SonicRoute/releases) [![Downloads](https://img.shields.io/github/downloads/kunkunkunQoQ/SonicRoute/total?color=blue&label=Downloads)](https://github.com/kunkunkunQoQ/SonicRoute/releases) [![Support on Afdian](https://img.shields.io/static/v1?label=&message=Support+on+Afdian&color=946CE6&logo=afdian&logoColor=white)](https://afdian.com/a/koukou021)

**Send each app's audio to the device you choose.**

Play music through your speakers while games and calls use your headset. From the Windows system tray, SonicRoute lets you choose a playback device and microphone for each app and adjust its volume.

📥 [GitHub releases](https://github.com/kunkunkunQoQ/SonicRoute/releases) · [Compare editions](#downloads) · [Quick start](#quick-start) · [User guide (Chinese)](https://github.com/kunkunkunQoQ/SonicRoute/wiki/01-%E4%BD%BF%E7%94%A8%E6%8C%87%E5%8D%97) · [Discussions](https://github.com/kunkunkunQoQ/SonicRoute/discussions) · [Support SonicRoute](https://afdian.com/a/koukou021)

Windows 10 2004+ / Windows 11 · x64 / ARM64 (experimental) · Nine languages · [GPL-3.0](LICENSE)

<a name="interface-preview"></a>

<table width="100%">
<tr>
<th scope="col" width="50%">Quick Panel · PC and phone app outputs</th>
<th scope="col" width="50%">Routing canvas · Primary output and forwards</th>
</tr>
<tr>
<td width="50%" valign="top"><a href="docs/images/quick-panel-output-v2.00.gif"><img src="docs/images/quick-panel-output-v2.00.gif" width="100%" alt="Quick Panel showing playback output choices for a PC app and a phone app."></a></td>
<td width="50%" valign="top"><a href="https://raw.githubusercontent.com/wiki/kunkunkunQoQ/SonicRoute/images/routing-canvas-v2.00.png"><img src="docs/images/routing-canvas-v2.00-preview.png" width="100%" alt="SonicRoute 2.00 routing canvas with a solid line to the primary playback device and dashed lines to additional outputs."></a></td>
</tr>
</table>

<a name="downloads"></a>

## 🚀 Download and get started

**v2.20** · [Release notes (English and Chinese)](docs/release-v2.20.md) · [GitHub releases](https://github.com/kunkunkunQoQ/SonicRoute/releases)

v2.20 comes in two portable editions. Choose **Full** for Windows audio, Windows Link, Bluetooth reception, Android, and AirPlay, or **Lite** for Windows audio. Pick x64 or ARM64 to match your PC.

| Edition or channel | Download | Installation and requirements |
|---|---|---|
| ⭐ Full (PC, Windows Link, Bluetooth, Android & AirPlay) | `SonicRoute-v2.20-x64.exe`<br>`SonicRoute-v2.20-arm64.exe` | Single EXE with the .NET 10 Native AOT runtime built in. No separate .NET installation required. |
| ⚡ Lite (PC audio) | `SonicRoute-v2.20-Lite-x64.exe`<br>`SonicRoute-v2.20-Lite-arm64.exe` | Single EXE with the .NET 10 Native AOT runtime built in. No separate .NET installation required. |
| 🔄 **Microsoft Store** | [Full](https://apps.microsoft.com/detail/9NQZGRTPM1NT) / [Lite](https://apps.microsoft.com/detail/9N37LQ8SMLF6) | Install and update through the Microsoft Store. See the Store listing for the available version. |

📱 **SonicRoute Android app (optional).** You don’t need to install a phone app to connect Android to your PC—Windows Full works directly over USB or wireless debugging (ADB). Installing the app adds debugging-free local network pairing and also lets you use it standalone on Android 10+ to set playback outputs per app (routing third-party apps requires Shizuku or direct Root). [Android app releases](https://github.com/kunkunkunQoQ/SonicRoute-App/releases) · [Installation instructions](https://github.com/kunkunkunQoQ/SonicRoute-App/blob/main/README.md#install)

> [!NOTE]
> The desktop app runs on Windows 10 version 2004 (build 19041) or later, including Windows 11. Per-process audio forwarding depends on whether Windows can open the capture client and deliver PCM audio at runtime.

<a name="quick-start"></a>

### 🏁 Quick start

1. **Open SonicRoute.** Run the EXE that matches your PC’s architecture. Double-click the SonicRoute icon in the system tray to open the main window.
2. **Route an app.** On the Apps page, select an app that’s playing audio. Drag the solid line to the device you want as the primary output. Click + to add a forwarded output, then adjust its volume or mute it independently.
3. **Try the mouse wheel.** Scroll over the tray icon to adjust the current app’s volume. By default, SonicRoute looks for an audio session in the foreground app first, then in the last foreground app that had one. Hold Alt and scroll to switch the app’s output, or hold Shift and scroll to adjust the volume of the system’s default playback device.

## ✨ What SonicRoute offers

- **Choose which app’s audio to capture in the quick panel.** Expand a PC app and `Ctrl`-click a second playback device to send that app’s sound to both outputs. In Microphone options, turn on “Show microphone in quick panel” to choose the app’s recording input in the same row.
- **Save volume settings for each forwarded output.** On the Apps canvas, drag the solid line to change the primary output or click + to add a forwarded output. SonicRoute saves the volume, mute state and volume limit for each combination of app and output device. Right-click a forwarded output’s volume slider to set its limit from 1% to 300%.
- **Group apps and link their volume.** Group several apps into one audio group on the routing canvas to set a shared primary output, input, volume, and mute state. In the Output Volumes popup, Ctrl+click to link or unlink volume and mute across outputs for an app or group. The Multi-output sync window is adjustable from 0–80 ms (default 45 ms); set it to 0 to disable alignment.
- **See what’s playing and adjust its volume.** Live level meters show which apps are playing, each with its own volume slider. Scroll over the tray icon to adjust the current app’s volume, or use a hotkey to mute and unmute your microphones.
- **Automate routine changes.** Choose from 9 triggers and 42 available actions (IDs 39 and 40 remain retired). Audio groups can be rule targets and cycle their playback device or microphone; Full adds external audio connect/disconnect triggers, all editions add plugin events and actions with safer editor handling for unavailable plugin conditions, and optional history records trigger sources, step results, and durations. You can also run saved rules from a terminal or script with `sr`.
- **Extend with native plugins (2.20 Beta).** Full and Lite support four runtimes (`declarative` JSON, `process` EXE / `.ps1` / `.py` / `.js` / `.mjs`, `native_dsp` DLL, and `hybrid`). Import up to 64 packages or folders in a batch, enable opt-in directory hot reload (500 ms debounce), customize sidebar pages and tray menus, run DSP presets and audio analysis, connect plugins (`plugins.connect`), or recover with `--safe-mode --main`. `.srconfig` can optionally export plugin settings, DSP state, and persistent view state (excluding packages, private data, and grants). Only enable trusted plugins—process plugins and DLLs are not OS-sandboxed.
- **Connect Windows PCs, Bluetooth, Android, or AirPlay (Full).** Windows Link pairs two Full PCs on the same LAN to share per-app or system audio, local drives, and files/folders both ways (no window or screen sharing), with an optional self-hosted Internet relay (LAN direct remains preferred). Bluetooth A2DP reception (Windows 10 2004+) routes paired sources to PC or phone outputs. With no phone app required, Full connects over USB or wireless ADB for audio, app virtual displays, files, and clipboard sync (2.20 Beta fixes BoringSSL/Xiaomi multicast pairing replies), and dragging the speaker icon next to master volume streams whole-PC audio to both devices. With the optional SonicRoute Android app, pair without debugging and route phone apps standalone (Shizuku or Root for third-party apps); with Android 1.4 prerelease, also gain hotspot discovery (UDP 41077), sharing consent banners and reusable-grant duration, opt-in whole-screen remote control (`display.virtual` still requires ADB), adaptive video, and opt-in foreground plain-text clipboard. Full also receives AirPlay audio and mirroring.

## 🎮 Everyday uses

For example, one rule can switch to your headset and open voice chat when you launch a game. [Set up automation](https://github.com/kunkunkunQoQ/SonicRoute/wiki/04-%E8%87%AA%E5%8A%A8%E5%8C%96%E8%A7%84%E5%88%99)

| Everyday scenario | How SonicRoute helps |
|---|---|
| 🎮 **Game audio drowns out voice chat** | Adjust voice chat (such as Discord) without changing the game’s volume. You can also send the game and the chat to different outputs. |
| 🎵 **Listen to music or watch a video while gaming** | Send music to your speakers and keep the game in your headset. Scroll over the SonicRoute icon to adjust the target app’s volume, or hold Alt and scroll to switch its output. |
| ⚡ **Switch to a headset when a game starts** | Create a rule that switches to the headset, sets the volume to 40% and opens voice chat when the game starts. Use an exit rule to switch back to the speakers. |
| 🎙️ **Step away from a call or speak privately** | The default shortcut, Ctrl+Shift+N, toggles mute for all microphones. Enable the persistent on-screen indicator to see when they’re muted. |
| 📹 **Stream with OBS or record a tutorial** | Send the apps you want to record to a separate physical or virtual output, then select that output in your recording software. Leave chats and notifications on another output. |
| 📱 **Listen to a phone or use its apps on your PC** | Connect directly over ADB—no phone app required—to route phone audio, transfer files, or control an Android app in its own virtual display with a mouse or gamepad. Or pair over your local network with the optional SonicRoute Android app for two-way audio and shared screen viewing; the Android app also runs standalone to choose playback outputs per app on the phone. |

### ⚡ Run an automation rule from the command line

The `sr` command sends a rule name or ID to a running copy of SonicRoute over a named pipe. Start SonicRoute once to register the command, then close and reopen your terminal. You can now call `sr` from a script, AutoHotkey or Stream Deck. If SonicRoute is closed, `sr` returns an error. See [FAQ](https://github.com/kunkunkunQoQ/SonicRoute/wiki/06-%E5%B8%B8%E8%A7%81%E9%97%AE%E9%A2%98).

```powershell
# Trigger an automation rule (SonicRoute must be running)
sr "Rule name or ID"
```

## ❓ Common questions

**What happens to app routing and volume when I exit SonicRoute?**

Windows keeps each app’s primary PC playback device, recording device and the volume of existing audio sessions. Playback on additional outputs stops when you exit SonicRoute. Keep SonicRoute running to use hotkeys, tray controls, automation, phone audio, screen mirroring or clipboard sync.

**Which runtime do I need?**

The Full and Lite portable executables include the .NET 10 Native AOT runtime. The Microsoft Store handles installation and updates separately.

**Does SonicRoute keep using CPU in the background?**

In our Windows test of v2.02, CPU use was about 0% while idle in the tray. With the Quick Panel open, Full used about 24 MB of memory and Lite used 21 MB. Digital WASAPI loopback forwarding to a Windows output took about 47–50 ms (excluding speaker/Bluetooth acoustic delay). [Full test results](docs/performance/README.md)

**How do I adjust Android audio latency when connected over ADB?**

In Full, connect the phone over ADB and open its audio settings. The default latency mode is Balanced. Try Ultra-low latency for a shorter delay or Stable if you hear dropouts. Opus is the default. Choose Raw PCM for uncompressed audio. Settings are saved per phone and apply the next time you start an audio stream.

## 🆕 What’s new in v2.20

**Beta prerelease · Native plugin system, expanded automation, and Android 1.4 integration.** Full and Lite add a native plugin host (declarative JSON, process/script, native DSP, and hybrid runtimes; batch import, directory hot reload, safe mode, and customizable sidebar pages), expand automation to 9 triggers and 42 actions, persist main-window placement, release idle graphics after 25 seconds, and check both channels manually while keeping background checks Stable-only. Full adds Windows Link drive sharing, whole-PC audio streaming to phones, Android 1.4 prerelease integration (hotspot discovery, sharing alerts and reusable-grant duration, whole-screen remote control, adaptive video, and opt-in foreground clipboard), and Xiaomi/BoringSSL ADB pairing fixes. See [Version history](https://github.com/kunkunkunQoQ/SonicRoute/wiki/09-%E7%89%88%E6%9C%AC%E5%8E%86%E5%8F%B2).

<details>
<summary>v2.10</summary>

**Audio groups, volume links, and a multi-output sync window.** Full and Lite can group apps for shared output, input, volume, and mute settings, Ctrl+click outputs to link volume and mute, and tune multi-output sync from 0–80 ms. Rules gain group actions and a default-off execution history; Full adds an optional Windows Link Internet relay plus Android 1.3 dynamic multi-app capture and reusable projection grants. See [Version history](https://github.com/kunkunkunQoQ/SonicRoute/wiki/09-%E7%89%88%E6%9C%AC%E5%8E%86%E5%8F%B2).

</details>

## 📚 Documentation

The Wiki is currently in Chinese.

| Topic | Guides |
|---|---|
| Installation, panels and everyday controls | [User guide (Chinese)](https://github.com/kunkunkunQoQ/SonicRoute/wiki/01-%E4%BD%BF%E7%94%A8%E6%8C%87%E5%8D%97) · [Features](https://github.com/kunkunkunQoQ/SonicRoute/wiki/02-%E5%8A%9F%E8%83%BD%E7%89%B9%E6%80%A7) · [Device connections (Chinese)](https://github.com/kunkunkunQoQ/SonicRoute/wiki/10-%E8%AE%BE%E5%A4%87%E4%BA%92%E8%81%94) · [Plugins (Chinese)](https://github.com/kunkunkunQoQ/SonicRoute/wiki/11-%E6%8F%92%E4%BB%B6%E7%B3%BB%E7%BB%9F) |
| Default keys, bindings and control targets | [Hotkeys](https://github.com/kunkunkunQoQ/SonicRoute/wiki/03-%E5%BF%AB%E6%8D%B7%E9%94%AE) |
| Triggers, actions and script integration | [Automation](https://github.com/kunkunkunQoQ/SonicRoute/wiki/04-%E8%87%AA%E5%8A%A8%E5%8C%96%E8%A7%84%E5%88%99) · [Command line](https://github.com/kunkunkunQoQ/SonicRoute/wiki/05-%E5%91%BD%E4%BB%A4%E8%A1%8C%E6%89%A7%E8%A1%8C%E8%A7%84%E5%88%99) |
| Installation and troubleshooting | [FAQ](https://github.com/kunkunkunQoQ/SonicRoute/wiki/06-%E5%B8%B8%E8%A7%81%E9%97%AE%E9%A2%98) |
| Source, builds and releases | [Technical implementation](https://github.com/kunkunkunQoQ/SonicRoute/wiki/07-%E6%8A%80%E6%9C%AF%E5%AE%9E%E7%8E%B0) · [Native AOT](Native/Product/README.md) · [Release information](https://github.com/kunkunkunQoQ/SonicRoute/wiki/08-%E7%89%88%E6%9C%AC%E7%9B%B8%E5%85%B3) · [Version history](https://github.com/kunkunkunQoQ/SonicRoute/wiki/09-%E7%89%88%E6%9C%AC%E5%8E%86%E5%8F%B2) |

> [!TIP]
> **Using an AI assistant**: For help with a script or a technical issue, give your assistant [README.ai.md](README.ai.md). It summarizes the architecture, commands and troubleshooting steps in a compact format for tools such as Cursor, Copilot, ChatGPT and Claude.

## 📌 Roadmap

- **User experience and interactions.** Planned work focuses on improving overall usability and refining interactions for a smoother, more intuitive everyday experience.
- **Update cadence notice (2026-12-06).** Updates are temporarily slowed due to studies and exams and are expected to resume around mid-January 2027. Maintenance will not stop, with future updates paced by available time and energy; see [GitHub Issues (#14)](https://github.com/kunkunkunQoQ/SonicRoute/issues/14).

[Share an idea or report an issue](https://github.com/kunkunkunQoQ/SonicRoute/issues/new/choose) · [Discussions](https://github.com/kunkunkunQoQ/SonicRoute/discussions).

## 💖 Support SonicRoute

SonicRoute is free and open source on Windows and Android. If it saves you a few trips to the sound settings, you can buy the developer a coffee on [Afdian](https://afdian.com/a/koukou021).

A GitHub star or a recommendation to a friend helps others find SonicRoute. If something goes wrong, report it in the [Windows](https://github.com/kunkunkunQoQ/SonicRoute/issues) or [Android](https://github.com/kunkunkunQoQ/SonicRoute-App/issues) issue tracker with your device model and the steps to reproduce it.

## 📜 License

- **License.** SonicRoute is licensed under the GNU General Public License version 3 only (GPL-3.0-only). Commercial use, sale and paid distribution are allowed under its terms. See [LICENSE](LICENSE).
- **Redistribution.** Keep the required copyright and license notices, identify your changes, and distribute covered modified works under GPL version 3. If you distribute covered binaries, provide the complete Corresponding Source as required by section 6. See [LICENSE](LICENSE).
- **Scope and earlier licenses.** As of November 17, 2026, GPL-3.0-only covers this revision of the project, including earlier code, to the extent the copyright holder can license it. Permissions already granted under the MIT license and the former custom license remain valid. Existing tags and previously released binaries retain their original licensing. Third-party components retain their own licenses (see [third-party notices](packaging/AndroidLab/THIRD-PARTY-NOTICES.md)).

---

<a href="EASTER_EGGS.md" title="An Easter egg: yesterday and tomorrow"><img src="docs/images/mascot-cozy-knit.png" width="56" align="right" alt="Click the resting mascot to discover an Easter egg"></a>

Thanks for using SonicRoute. [Read the guides (Chinese)](https://github.com/kunkunkunQoQ/SonicRoute/wiki) · [Discussions](https://github.com/kunkunkunQoQ/SonicRoute/discussions) · [Report an issue](https://github.com/kunkunkunQoQ/SonicRoute/issues).

**Author: [Bilibili](https://b23.tv/TDqSAKM) | [Afdian](https://afdian.com/a/koukou021) | [GitHub](https://github.com/kunkunkunQoQ)**

<div align="right"><sub><a href="https://github.com/kunkunkunQoQ/SonicRoute/wiki/AI">🤖 Reference for AI assistants</a></sub></div>
