<!-- Generated from docs/readme/shared.json, docs/readme/locales/de-DE.json, and docs/readme/releases/v2.02.json. Run node docs/readme/generate.cjs after editing. -->
<!-- AI / LLM Context: https://github.com/kunkunkunQoQ/SonicRoute/wiki/AI -->
# 🎧 SonicRoute 2.02

[简体中文](README.md) | [English](README.en.md) | [繁體中文](README.zh-TW.md) | [日本語](README.ja.md) | [한국어](README.ko.md) | **Deutsch** | [Français](README.fr.md) | [Español](README.es.md) | [Русский](README.ru.md) | [🤖 AI](README.ai.md)

[![Version: v2.02](https://img.shields.io/static/v1?label=Version&message=v2.02&color=34A853&logo=github&logoColor=white)](docs/release-v2.02.md) [![Lizenz: GPL-3.0-only](https://img.shields.io/static/v1?label=Lizenz&message=GPL-3.0-only&color=blue)](LICENSE) [![Plattform: Windows 10 | 11](https://img.shields.io/static/v1?label=Plattform&message=Windows+10+%7C+11&color=blue)](https://github.com/kunkunkunQoQ/SonicRoute) [![Architektur: x64 | ARM64](https://img.shields.io/static/v1?label=Architektur&message=x64+%7C+ARM64&color=orange)](https://github.com/kunkunkunQoQ/SonicRoute/releases) [![Downloads](https://img.shields.io/github/downloads/kunkunkunQoQ/SonicRoute/total?color=blue&label=Downloads)](https://github.com/kunkunkunQoQ/SonicRoute/releases) [![Auf Afdian unterstützen](https://img.shields.io/static/v1?label=&message=Auf+Afdian+unterst%C3%BCtzen&color=946CE6&logo=afdian&logoColor=white)](https://afdian.com/a/koukou021) [![Speicher im Infobereich (Full / Lite)](docs/performance/generated/tray-memory.svg)](docs/performance/README.md) [![CPU-Last im Infobereich (Full / Lite)](docs/performance/generated/tray-cpu.svg)](docs/performance/README.md)

**Legen Sie für jede App fest, wo ihr Ton zu hören ist.**

Hören Sie Musik über die Lautsprecher und nutzen Sie das Headset für Spiele und Anrufe. Über das SonicRoute-Symbol im Infobereich von Windows wählen Sie für jede App ein Wiedergabe- und ein Aufnahmegerät und regeln die Lautstärke.

📥 [GitHub-Releases öffnen](https://github.com/kunkunkunQoQ/SonicRoute/releases) · [Editionen vergleichen](#downloads) · [Schnellstart in 3 Schritten](#quick-start) · [Benutzerhandbuch (Chinesisch)](https://github.com/kunkunkunQoQ/SonicRoute/wiki/01-%E4%BD%BF%E7%94%A8%E6%8C%87%E5%8D%97) · [SonicRoute unterstützen](https://afdian.com/a/koukou021)

Windows 10 2004+ / Windows 11 · x64 / ARM64 (experimentell) · Neun Sprachen · [GPL-3.0](LICENSE)

<a name="interface-preview"></a>

<table width="100%">
<tr>
<th scope="col" width="50%">Schnellpanel · Wiedergabeausgänge für PC- und Handy-Apps</th>
<th scope="col" width="50%">Routing-Ansicht · Hauptausgang und zusätzliche Weiterleitungen</th>
</tr>
<tr>
<td width="50%" valign="top"><a href="docs/images/quick-panel-output-v2.00.gif"><img src="docs/images/quick-panel-output-v2.00.gif" width="100%" alt="Das Schnellpanel zeigt die auswählbaren Wiedergabeausgänge für eine PC-App und eine Handy-App."></a></td>
<td width="50%" valign="top"><a href="https://raw.githubusercontent.com/wiki/kunkunkunQoQ/SonicRoute/images/routing-canvas-v2.00.png"><img src="docs/images/routing-canvas-v2.00-preview.png" width="100%" alt="SonicRoute 2.00 zeigt eine App mit durchgezogener Verbindung zur Hauptausgabe und gestrichelter Weiterleitung zu einem zweiten Gerät."></a></td>
</tr>
</table>

## Gemessene Leistung

Unter Windows x64 belegt v2.02 Full / Lite im Infobereich rund 5.4 MiB / 5.0 MiB und startet in etwa 75 ms / 100 ms. Die digitale Weiterleitung an einen Windows-Audioausgang dauerte etwa 60 ms / 66 ms. [Audiolatenz und vollständige Messwerte](docs/performance/README.md)

<a name="downloads"></a>

## 🚀 Herunterladen und loslegen

**v2.02** · [Versionshinweise (auf Englisch und Chinesisch)](docs/release-v2.02.md) · [GitHub-Releases öffnen](https://github.com/kunkunkunQoQ/SonicRoute/releases)

SonicRoute v2.02 gibt es in zwei Editionen. **Full** ergänzt PC-Audio um Windows Link, Bluetooth-Empfang, Android und AirPlay. **Lite** bietet die Audiofunktionen für den PC. Wählen Sie die zu Ihrem Rechner passende Architektur, x64 oder ARM64.

| Edition oder Bezugsquelle | Download | Installation und Voraussetzungen |
|---|---|---|
| ⭐ Full (PC, Windows Link, Bluetooth, Android und AirPlay) | [`SonicRoute-v2.02-x64.exe`](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.02/SonicRoute-v2.02-x64.exe)<br>[`SonicRoute-v2.02-arm64.exe`](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.02/SonicRoute-v2.02-arm64.exe) | Portable EXE mit integrierter .NET 10 Native AOT-Laufzeit. Eine separate Laufzeitinstallation ist nicht nötig. |
| ⚡ Lite (PC-Audio) | [`SonicRoute-v2.02-Lite-x64.exe`](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.02/SonicRoute-v2.02-Lite-x64.exe)<br>[`SonicRoute-v2.02-Lite-arm64.exe`](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.02/SonicRoute-v2.02-Lite-arm64.exe) | Portable EXE mit integrierter .NET 10 Native AOT-Laufzeit. Eine separate Laufzeitinstallation ist nicht nötig. |
| 🔄 **Microsoft Store** | [Full](https://apps.microsoft.com/detail/9NQZGRTPM1NT) / [Lite](https://apps.microsoft.com/detail/9N37LQ8SMLF6) | Die Verteilung und Aktualisierung laufen getrennt über den Microsoft Store. Die dort verfügbare Version steht auf der Produktseite. |

📱 **SonicRoute Android-App (optional).** Für die Verbindung zwischen PC und Android ist keine App-Installation nötig – Windows Full verbindet sich auch direkt über USB- oder drahtloses Debugging (ADB). Wenn Sie die App installieren, koppelt sie ohne Debugging im lokalen Netzwerk und lässt sich zudem eigenständig auf dem Smartphone nutzen, um einzelnen Apps ein Wiedergabegerät zuzuweisen (für Drittanbieter-Apps sind Shizuku oder Root erforderlich). [Releases der Android-App](https://github.com/kunkunkunQoQ/SonicRoute-App/releases) · [Installationsanleitung](https://github.com/kunkunkunQoQ/SonicRoute-App/blob/main/README.md#install)

> [!NOTE]
> Die Desktop-App unterstützt Windows 10 ab Version 2004 (Build 19041) und Windows 11. Die prozessbezogene Audioweiterleitung setzt voraus, dass Windows zur Laufzeit die Aufnahme starten und PCM-Audio liefern kann.

<a name="quick-start"></a>

### 🏁 Schnellstart in 3 Schritten

1. **SonicRoute starten.** Öffnen Sie die portable EXE. Ein Doppelklick auf das SonicRoute-Symbol im Infobereich öffnet das Hauptfenster.
2. **Ausgabe für eine App wählen.** Öffnen Sie im Hauptfenster „Apps“ und wählen Sie die App aus. Ziehen Sie den Anschluss ihrer Hauptausgabe auf das gewünschte Gerät. Für eine schnelle Änderung öffnen Sie mit einem Klick auf das Symbol im Infobereich das Schnellpanel und klappen dort die App-Zeile auf.
3. **Das Mausrad ausprobieren.** Drehen Sie das Mausrad über dem SonicRoute-Symbol, um die Lautstärke der aktuellen App zu ändern. Standardmäßig hat die App im Vordergrund Vorrang, sofern sie eine Audiositzung hat. Sonst sucht SonicRoute nach der zuletzt im Vordergrund verwendeten App mit Audiositzung. Mit Alt wechseln Sie beim Scrollen den Ausgang der App, mit der Umschalttaste regeln Sie die Lautstärke des Standardwiedergabegeräts.

## ✨ Das bietet SonicRoute

- **Im Schnellpanel auswählen, welche App ihren Ton an ein zweites Gerät sendet.** Klappen Sie die Zeile der PC-App auf und klicken Sie bei gedrückter `Strg`-Taste auf ein weiteres Wiedergabegerät. Der Ton dieser App ist auf beiden Geräten zu hören. Mit Umschalt+Klick fügen Sie mehrere Ausgänge auf einmal hinzu. Aktivieren Sie „Mikrofon im Schnellpanel anzeigen“, um in derselben Zeile das Aufnahmemikrofon zu wählen.
- **Lautstärke für jede Weiterleitung getrennt speichern.** Auf der Arbeitsfläche wechseln Sie den Hauptausgang durch Ziehen der durchgezogenen Linie. Mit + fügen Sie eine Weiterleitung hinzu. SonicRoute speichert Lautstärke, Stummschaltung und Lautstärkeobergrenze für jede Kombination aus App und Ausgabegerät. Klicken Sie mit der rechten Maustaste auf den Lautstärkeregler der Weiterleitung, um die Obergrenze von 1 % bis 300 % einzustellen.
- **Die Lautstärke einzelner Apps regeln.** Im Schnellpanel sehen Sie an den Pegelanzeigen, welche Apps gerade Ton ausgeben. Jede App hat einen eigenen Lautstärkeregler. Mit dem Mausrad über dem Symbol im Infobereich ändern Sie die Lautstärke der aktuellen App. Per Tastenkürzel können Sie alle Mikrofone stummschalten und die Stummschaltung wieder aufheben.
- **Wiederkehrende Aufgaben automatisieren.** Für Regeln stehen 6 Auslöser und 39 Aktionen zur Verfügung. Beim Start eines Spiels kann eine Regel zum Headset wechseln und den Sprachchat öffnen. Gespeicherte Regeln lassen sich mit `sr` auch im Terminal oder aus einem Skript ausführen.
- **Windows-PCs, Bluetooth, Android oder AirPlay verbinden (Full).** Windows Link koppelt zwei Full-PCs im selben LAN für App- oder Systemaudio sowie beidseitige Datei- und Ordnerübertragung (ohne Fenster- oder Bildschirmfreigabe). Über den Bluetooth-A2DP-Empfang (Windows 10 Version 2004+) spielt Ihr PC Audio von gekoppelten Smartphones oder Audioquellen ab. Auch ohne installierte Smartphone-App verbindet sich Full direkt über autorisiertes USB- oder drahtloses Debugging (ADB) für Smartphone-Audio, eigenständige virtuelle Bildschirme mit Eingabesteuerung, Dateiübertragung und Zwischenablagesynchronisierung; optional koppelt sich im selben lokalen Netzwerk die SonicRoute Android-App per achtstelligem Code (und weist auf dem Telefon Apps eigenständig Ausgabegeräte zu, bei Drittanbieter-Apps mit Shizuku oder Root). Full empfängt außerdem AirPlay-Audio und Bildschirmspiegelungen von Apple-Geräten.

## 🎮 Für den Alltag

Eine Regel kann mit dem Spiel auch den Sprachchat starten und die Audioausgabe auf das Headset umstellen. [Automatisierung einrichten](https://github.com/kunkunkunQoQ/SonicRoute/wiki/04-%E8%87%AA%E5%8A%A8%E5%8C%96%E8%A7%84%E5%88%99)

| Alltagsszenario | So hilft SonicRoute |
|---|---|
| 🎮 **Der Sprachchat ist zu laut oder geht im Spielton unter** | Regeln Sie Discord unabhängig vom Spiel. Bei Bedarf können Spiel und Sprachchat auch auf unterschiedlichen Geräten wiedergegeben werden. |
| 🎵 **Beim Spielen Musik hören oder Videos ansehen** | Leiten Sie Musik auf die Lautsprecher und den Spielton auf das Headset. Das Mausrad über dem SonicRoute-Symbol regelt die aktuelle App. Mit Alt und Mausrad wechseln Sie ihre Ausgabe. |
| ⚡ **Bei jedem Spielstart das Headset und den Sprachchat einrichten** | Lassen Sie beim Spielstart das Headset auswählen, die Lautstärke auf 40 % setzen und den Sprachchat starten. Eine zweite Regel schaltet bei Spielende auf die Lautsprecher zurück. |
| 🎙️ **Kurz den Platz verlassen oder ein privates Gespräch führen** | Mit Strg+Umschalt+N schalten Sie standardmäßig alle Mikrofone stumm oder wieder ein. Die Bildschirmanzeige zeigt den neuen Zustand. |
| 📹 **Mit OBS streamen oder ein Tutorial aufnehmen** | Leiten Sie Spiel und Sprachchat auf getrennte physische oder virtuelle Ausgabegeräte. Wählen Sie in OBS die Ausgabe, die aufgezeichnet werden soll. |
| 📱 **Smartphone-Audio am PC hören oder Android-Apps vom PC aus bedienen** | Verbinden Sie das Smartphone auch ohne App direkt über ADB mit Full, um Audio zu übertragen, Dateien zu teilen oder Android-Apps in einem eigenen virtuellen Bildschirm per Maus und Gamepad zu steuern. Optional koppeln Sie die SonicRoute Android-App im lokalen Netzwerk – auf dem Smartphone kann sie zudem eigenständig die Wiedergabeausgabe einzelner Apps festlegen. |

### ⚡ Automatisierungsregeln über die Befehlszeile ausführen

Beim ersten regulären Start richtet SonicRoute den Befehl `sr` für Ihr Benutzerkonto ein. Schließen Sie danach das Terminal und öffnen Sie es erneut. `sr` führt eine Regel über eine Named Pipe in der bereits laufenden App aus. So können Sie Regeln etwa aus Skripten, AutoHotkey oder über ein Stream Deck aufrufen. Weitere Hinweise finden Sie unter [Häufige Fragen](https://github.com/kunkunkunQoQ/SonicRoute/wiki/06-%E5%B8%B8%E8%A7%81%E9%97%AE%E9%A2%98).

```powershell
# Automatisierungsregel ausführen (SonicRoute muss bereits laufen)
sr "Regelname oder ID"
```

## ❓ Häufige Fragen

**Was bleibt erhalten, wenn ich SonicRoute beende?**

Windows behält für jede App den primären PC-Ausgang und das Aufnahmegerät bei. Die Lautstärke bestehender Audiositzungen bleibt ebenfalls erhalten. Die Wiedergabe auf zusätzlichen Ausgängen endet, wenn Sie SonicRoute beenden. Tastenkürzel, die Steuerung im Infobereich, Automatisierung, Smartphone-Audio, Bildschirmspiegelung und der Abgleich der Zwischenablage setzen voraus, dass SonicRoute läuft.

**Welche Laufzeitumgebung benötigt meine Ausgabe?**

Die portablen Full- und Lite-EXE-Dateien enthalten die .NET 10 Native AOT-Laufzeit. Wählen Sie x64 oder ARM64 passend zu Ihrem Windows-System.

**Wie stark belastet SonicRoute im Hintergrund den Prozessor oder den Akku?**

SonicRoute reagiert vor allem auf Windows-Ereignisse. Nur wenn nötig, prüft es den Zustand zusätzlich einmal pro Sekunde. Es gibt nicht mehr benötigte Daten bei Bedarf frei. Die tatsächliche CPU-Auslastung hängt vom System und seiner Nutzung ab.

**Wie stelle ich die Latenz ein, wenn ich Android-Audio am PC höre?**

Öffnen Sie in Full die Einstellungen des über ADB verbundenen Smartphones. Im Audiobereich stehen „Ausgewogen“, „Sehr geringe Latenz“ und „Stabil“ zur Wahl. Bei Tonaussetzern probieren Sie „Stabil“. Für unkomprimierten Ton wählen Sie „Raw PCM“ anstelle von Opus. Die Einstellungen gelten ab der nächsten Audioübertragung von diesem Gerät.

## 🆕 Neu in v2.02

**Windows Link, Bluetooth-Empfang und portable Sicherungen.** Full unterstützt die PC-Verbindung im LAN und den Empfang per Bluetooth A2DP. Full und Lite bieten Hintergrundzuschnitt, Animationen und Konfigurationssicherungen mit Hintergrundbildern. Siehe [Versionsverlauf](https://github.com/kunkunkunQoQ/SonicRoute/wiki/09-%E7%89%88%E6%9C%AC%E5%8E%86%E5%8F%B2).

<details>
<summary>v2.01</summary>

**Verbesserte Audio-Weiterleitung, Loopback-Kompatibilität und vereinte Android-Kanäle**

Full und Lite überarbeiten die gemeinsame WASAPI-Weiterleitung samt Taktwiederherstellung: Wo unterstützt, handelt SonicRoute `IAudioClient3`-Perioden aus und weicht bei Bedarf auf reguläre Shared-Streams aus. Gepoolte PCM-Warteschlangen, Gleitkomma-Stereo-Resampling sowie Driftkorrektur über QPC, `IAudioClock` und Füllstände erlauben zudem die unabhängige Wiederherstellung einzelner gestörter Ausgänge. Die prozessbezogene Loopback-Aufnahme startet Initialisierungsversuche nun bereits ab Windows 10 Version 2004 (Build 19041) anhand der tatsächlichen Aktivierung und PCM-Ausgabe statt einer Sperre bei Build 20348, deaktiviert die engine-seitige Autokonvertierung für virtuelle Loopback-Clients und fällt bei abgelehntem 16-Bit-PCM auf 32-Bit-Float-Stereo zurück.

Full vereint die Verwaltung von ADB und optionaler SonicRoute-Android-App für dasselbe Gerät mit Moduswechsel, Gerätefunktions-Übersicht, kooperativer Audiofreigabe über die App bei eingeschränkter ADB-Audioaufnahme (ADB-Anzeige und Eingabe bleiben aktiv) sowie dynamischer Aktualisierung der Verfügbarkeit von „PC-Ton auf Smartphone“. Ergänzt werden erweiterte Helper-Fallbacks für Bild, Ton und USB-/Kabelausgabe, sauberer H.264/HEVC-Reset, präzise Touch-Zuordnung, Tastenfreigabe bei Fokusverlust, Erhalt von App-Symbolen beim Kanalwechsel sowie ein optionaler Kompatibilitätsbericht. Details finden Sie unter [Versionsverlauf](https://github.com/kunkunkunQoQ/SonicRoute/wiki/09-%E7%89%88%E6%9C%AC%E5%8E%86%E5%8F%B2).

</details>

## 📚 Dokumentation

Das Wiki ist derzeit auf vereinfachtem Chinesisch.

| Thema | Anleitungen |
|---|---|
| Installation, Schnellpanel und tägliche Bedienung | [Benutzerhandbuch (auf Chinesisch)](https://github.com/kunkunkunQoQ/SonicRoute/wiki/01-%E4%BD%BF%E7%94%A8%E6%8C%87%E5%8D%97) · [Funktionen](https://github.com/kunkunkunQoQ/SonicRoute/wiki/02-%E5%8A%9F%E8%83%BD%E7%89%B9%E6%80%A7) · [Geräte verbinden](https://github.com/kunkunkunQoQ/SonicRoute/wiki/10-%E8%AE%BE%E5%A4%87%E4%BA%92%E8%81%94) |
| Standardtastenkürzel, eigene Belegungen und gesteuerte Geräte oder Apps | [Tastenkürzel](https://github.com/kunkunkunQoQ/SonicRoute/wiki/03-%E5%BF%AB%E6%8D%B7%E9%94%AE) |
| Auslöser, Aktionen und Skripte | [Automatisierung](https://github.com/kunkunkunQoQ/SonicRoute/wiki/04-%E8%87%AA%E5%8A%A8%E5%8C%96%E8%A7%84%E5%88%99) · [Befehlszeile](https://github.com/kunkunkunQoQ/SonicRoute/wiki/05-%E5%91%BD%E4%BB%A4%E8%A1%8C%E6%89%A7%E8%A1%8C%E8%A7%84%E5%88%99) |
| Installation und Fehlerbehebung | [Häufige Fragen](https://github.com/kunkunkunQoQ/SonicRoute/wiki/06-%E5%B8%B8%E8%A7%81%E9%97%AE%E9%A2%98) |
| Quellcode, Builds und Versionen | [Technische Umsetzung](https://github.com/kunkunkunQoQ/SonicRoute/wiki/07-%E6%8A%80%E6%9C%AF%E5%AE%9E%E7%8E%B0) · [Informationen zur Version](https://github.com/kunkunkunQoQ/SonicRoute/wiki/08-%E7%89%88%E6%9C%AC%E7%9B%B8%E5%85%B3) · [Versionsverlauf](https://github.com/kunkunkunQoQ/SonicRoute/wiki/09-%E7%89%88%E6%9C%AC%E5%8E%86%E5%8F%B2) |

> [!TIP]
> **Referenz für KI-Assistenten**: [README.ai.md](README.ai.md) fasst Architektur, Befehle und Hinweise zur Fehlersuche in strukturierter Form zusammen. Sie können die Datei einem KI-Assistenten wie Cursor, Copilot, ChatGPT oder Claude für die Diagnose oder zum Schreiben von Skripten mitgeben.

## 📌 Roadmap

- **Nutzungserlebnis und Interaktion.** Geplant sind Verbesserungen an Bedienkomfort und Interaktionen, damit sich SonicRoute im Alltag noch flüssiger und intuitiver steuern lässt.
- **Hinweis zum Entwicklungsrhythmus (06.12.2026).** Wegen Studium und Prüfungen erscheinen neue Updates vorübergehend langsamer; eine Rückkehr zum regulären Rhythmus wird für Mitte Januar 2027 erwartet. Die Pflege wird fortgesetzt und richtet sich nach verfügbarer Zeit und Energie; Details unter [GitHub Issues (#14)](https://github.com/kunkunkunQoQ/SonicRoute/issues/14).

[Idee teilen oder Problem melden](https://github.com/kunkunkunQoQ/SonicRoute/issues/new/choose).

## 💖 SonicRoute unterstützen

SonicRoute ist für Windows und Android kostenlos und quelloffen. Wenn Sie dank SonicRoute seltener die Audioeinstellungen öffnen müssen, können Sie dem Entwickler über [Afdian](https://afdian.com/a/koukou021) einen Kaffee spendieren.

Mit einem Stern auf GitHub oder einer Empfehlung im Freundeskreis helfen Sie anderen, SonicRoute zu entdecken. Probleme können Sie im jeweiligen Issue-Tracker für [Windows](https://github.com/kunkunkunQoQ/SonicRoute/issues) oder [Android](https://github.com/kunkunkunQoQ/SonicRoute-App/issues) melden. Nennen Sie dabei bitte Ihr Gerätemodell und die Schritte, mit denen sich der Fehler reproduzieren lässt.

## 📜 Lizenz

- **Lizenz.** Für SonicRoute gilt ausschließlich Version 3 der GNU General Public License (GPL-3.0-only). Kommerzielle Nutzung, Verkauf und entgeltliche Weitergabe sind unter den Bedingungen der GPL gestattet. Siehe [LICENSE](LICENSE).
- **Weitergabe.** Behalten Sie die erforderlichen Urheberrechts- und Lizenzhinweise bei, kennzeichnen Sie Änderungen und geben Sie geänderte, von der Lizenz erfasste Werke unter GPL Version 3 weiter. Bei der Weitergabe erfasster Binärdateien müssen Sie den vollständigen zugehörigen Quellcode gemäß Abschnitt 6 der GPL bereitstellen. Siehe [LICENSE](LICENSE).
- **Geltungsbereich und frühere Lizenzen.** Seit dem 17. November 2026 gilt GPL-3.0-only für das von der Lizenz erfasste Projekt in dieser Fassung, einschließlich älteren Codes, soweit der Rechteinhaber die Lizenz erteilen kann. Bereits erteilte Rechte aus der MIT-Lizenz und der früheren projektspezifischen Lizenz bleiben bestehen. Frühere Tags und veröffentlichte Binärdateien behalten ihre damalige Lizenzkennzeichnung. Für Komponenten Dritter gelten die jeweiligen Lizenzen (siehe [Hinweise zu Drittanbietern](packaging/AndroidLab/THIRD-PARTY-NOTICES.md)).

---

<a href="EASTER_EGGS.md" title="Ein Easter Egg: gestern und morgen"><img src="docs/images/mascot-cozy-knit.png" width="56" align="right" alt="Ein Klick auf das Maskottchen öffnet das Easter Egg."></a>

Vielen Dank, dass Sie SonicRoute verwenden. [Anleitungen lesen (Chinesisch)](https://github.com/kunkunkunQoQ/SonicRoute/wiki) · [Problem melden](https://github.com/kunkunkunQoQ/SonicRoute/issues).

**Autor: [Bilibili](https://b23.tv/TDqSAKM) | [Afdian](https://afdian.com/a/koukou021) | [GitHub](https://github.com/kunkunkunQoQ)**

<div align="right"><sub><a href="https://github.com/kunkunkunQoQ/SonicRoute/wiki/AI">🤖 Referenz für KI-Assistenten</a></sub></div>
