<!-- Generated from docs/readme/shared.json, docs/readme/locales/fr-FR.json, and docs/readme/releases/v2.02.json. Run node docs/readme/generate.cjs after editing. -->
<!-- AI / LLM Context: https://github.com/kunkunkunQoQ/SonicRoute/wiki/AI -->
# 🎧 SonicRoute 2.02

[简体中文](README.md) | [English](README.en.md) | [繁體中文](README.zh-TW.md) | [日本語](README.ja.md) | [한국어](README.ko.md) | [Deutsch](README.de.md) | **Français** | [Español](README.es.md) | [Русский](README.ru.md) | [🤖 AI](README.ai.md)

[![Version : v2.02](https://img.shields.io/static/v1?label=Version&message=v2.02&color=34A853&logo=github&logoColor=white)](docs/release-v2.02.md) [![Licence : GPL-3.0-only](https://img.shields.io/static/v1?label=Licence&message=GPL-3.0-only&color=blue)](LICENSE) [![Système : Windows 10 | 11](https://img.shields.io/static/v1?label=Syst%C3%A8me&message=Windows+10+%7C+11&color=blue)](https://github.com/kunkunkunQoQ/SonicRoute) [![Architecture : x64 | ARM64](https://img.shields.io/static/v1?label=Architecture&message=x64+%7C+ARM64&color=orange)](https://github.com/kunkunkunQoQ/SonicRoute/releases) [![Téléchargements](https://img.shields.io/github/downloads/kunkunkunQoQ/SonicRoute/total?color=blue&label=T%C3%A9l%C3%A9chargements)](https://github.com/kunkunkunQoQ/SonicRoute/releases) [![Soutenir SonicRoute sur Afdian](https://img.shields.io/static/v1?label=&message=Soutenir+SonicRoute+sur+Afdian&color=946CE6&logo=afdian&logoColor=white)](https://afdian.com/a/koukou021) [![Mémoire au repos dans la zone de notification (Full / Lite)](docs/performance/generated/tray-memory.svg)](docs/performance/README.md) [![CPU au repos dans la zone de notification (Full / Lite)](docs/performance/generated/tray-cpu.svg)](docs/performance/README.md)

**Envoyez le son de chaque application vers l’appareil de votre choix.**

Écoutez la musique sur vos enceintes et gardez le casque pour les jeux et les appels. Depuis la zone de notification de Windows, SonicRoute permet de choisir la sortie et le micro de chaque application et d’en régler le volume.

📥 [Voir les versions sur GitHub](https://github.com/kunkunkunQoQ/SonicRoute/releases) · [Comparer les éditions](#downloads) · [Premiers pas en trois étapes](#quick-start) · [Guide d’utilisation (en chinois)](https://github.com/kunkunkunQoQ/SonicRoute/wiki/01-%E4%BD%BF%E7%94%A8%E6%8C%87%E5%8D%97) · [Soutenir SonicRoute](https://afdian.com/a/koukou021)

Windows 10 2004+ / Windows 11 · x64 / ARM64 (expérimental) · Interface disponible en neuf langues · [GPL-3.0](LICENSE)

<a name="interface-preview"></a>

<table width="100%">
<tr>
<th scope="col" width="50%">Panneau rapide · Sorties des applications PC et téléphone</th>
<th scope="col" width="50%">Canevas de routage · Sortie principale et relais supplémentaires</th>
</tr>
<tr>
<td width="50%" valign="top"><a href="docs/images/quick-panel-output-v2.00.gif"><img src="docs/images/quick-panel-output-v2.00.gif" width="100%" alt="Le panneau rapide affiche les sorties audio disponibles pour une application du PC et une du téléphone."></a></td>
<td width="50%" valign="top"><a href="https://raw.githubusercontent.com/wiki/kunkunkunQoQ/SonicRoute/images/routing-canvas-v2.00.png"><img src="docs/images/routing-canvas-v2.00-preview.png" width="100%" alt="Fenêtre de SonicRoute 2.00 avec un trait plein entre une application et sa sortie principale, et une redirection en pointillés vers un deuxième périphérique."></a></td>
</tr>
</table>

## Performances mesurées

Sous Windows x64, v2.02 Full / Lite occupent environ 5.4 MiB / 5.0 MiB au repos dans la zone de notification et démarrent en 75 ms / 100 ms environ. Le transfert numérique vers une sortie audio Windows a pris environ 60 ms / 66 ms. [Latence audio et mesures complètes](docs/performance/README.md)

<a name="downloads"></a>

## 🚀 Télécharger et commencer

**v2.02** · [Notes de version (en anglais et en chinois)](docs/release-v2.02.md) · [Voir les versions sur GitHub](https://github.com/kunkunkunQoQ/SonicRoute/releases)

SonicRoute v2.02 se décline en deux éditions. Choisissez **Full** pour l’audio du PC, Windows Link, la réception Bluetooth, Android et AirPlay, ou **Lite** pour l’audio du PC. Sélectionnez l’architecture qui correspond à votre machine, x64 ou ARM64.

| Édition ou canal | Téléchargement | Installation et prérequis |
|---|---|---|
| ⭐ Full (PC, Windows Link, Bluetooth, Android et AirPlay) | [`SonicRoute-v2.02-x64.exe`](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.02/SonicRoute-v2.02-x64.exe)<br>[`SonicRoute-v2.02-arm64.exe`](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.02/SonicRoute-v2.02-arm64.exe) | Exécutable portable avec .NET 10 Native AOT intégré, sans installation d’un environnement d’exécution séparé. |
| ⚡ Lite (audio du PC) | [`SonicRoute-v2.02-Lite-x64.exe`](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.02/SonicRoute-v2.02-Lite-x64.exe)<br>[`SonicRoute-v2.02-Lite-arm64.exe`](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.02/SonicRoute-v2.02-Lite-arm64.exe) | Exécutable portable avec .NET 10 Native AOT intégré, sans installation d’un environnement d’exécution séparé. |
| 🔄 **Microsoft Store** | [Full](https://apps.microsoft.com/detail/9NQZGRTPM1NT) / [Lite](https://apps.microsoft.com/detail/9N37LQ8SMLF6) | La distribution et les mises à jour passent séparément par le Microsoft Store. La version disponible figure sur sa fiche. |

📱 **Application Android SonicRoute (facultative).** Aucune application mobile n’est requise pour relier votre téléphone au PC : Windows Full se connecte aussi directement par débogage USB ou sans fil (ADB). Si vous l’installez, elle s’associe sur le réseau local sans débogage et s’utilise également de façon autonome sur le téléphone pour choisir le périphérique de lecture de chaque application (Shizuku ou Root requis pour les applications tierces). [Versions de l’application Android](https://github.com/kunkunkunQoQ/SonicRoute-App/releases) · [Instructions d’installation](https://github.com/kunkunkunQoQ/SonicRoute-App/blob/main/README.md#install)

> [!NOTE]
> L’application fonctionne à partir de Windows 10 version 2004 (build 19041), y compris sous Windows 11. Le transfert audio par processus dépend de la capacité de Windows à démarrer la capture et à fournir de l’audio PCM lors de l’exécution.

<a name="quick-start"></a>

### 🏁 Premiers pas en trois étapes

1. **Lancez SonicRoute.** Ouvrez l’exécutable portable. Un double-clic sur l’icône de SonicRoute dans la zone de notification ouvre la fenêtre principale.
2. **Choisissez la sortie d’une application.** Dans la fenêtre principale, ouvrez « Applications », sélectionnez votre application et faites glisser le connecteur de sa sortie principale vers le périphérique voulu. Pour changer de sortie rapidement, cliquez sur l’icône de notification et dépliez la ligne de l’application dans le panneau rapide.
3. **Essayez la molette.** Tournez la molette sur l’icône de SonicRoute pour régler le volume de l’application ciblée. Par défaut, SonicRoute privilégie l’application au premier plan si elle a une session audio, puis la dernière application au premier plan qui en avait une. Maintenez Alt pour changer sa sortie, ou Maj pour régler le volume du périphérique de lecture par défaut de Windows.

## ✨ Ce que propose SonicRoute

- **Choisissez dans le panneau rapide l’application dont vous voulez capturer le son.** Dépliez sa ligne et cliquez sur un deuxième périphérique de lecture tout en maintenant la touche `Ctrl` enfoncée pour entendre l’application sur les deux sorties. Maj+clic ajoute une plage de sorties. Activez « Afficher le micro dans le panneau rapide » pour choisir aussi son micro sur la même ligne.
- **Mémorisez les réglages de volume de chaque sortie redirigée.** Sur le canevas, faites glisser le trait plein pour changer la sortie principale ou cliquez sur « + » pour ajouter un relais. SonicRoute mémorise le volume, l’état de sourdine et la limite de volume pour chaque combinaison d’application et de périphérique de sortie. Faites un clic droit sur le curseur de volume du relais pour régler sa limite de 1 % à 300 %.
- **Réglez le volume de chaque application.** Les indicateurs de niveau du panneau rapide montrent quelles applications émettent du son. Chacune a son propre curseur de volume. Utilisez la molette sur l’icône de notification pour régler l’application ciblée. Un raccourci clavier permet de couper puis de réactiver tous les micros.
- **Automatisez les réglages courants.** Vous disposez de 6 déclencheurs et de 39 actions pour créer vos règles. À l’ouverture d’un jeu, une règle peut sélectionner le casque et lancer votre application de discussion vocale. La commande `sr` permet aussi d’exécuter une règle depuis un terminal ou un script.
- **Connectez des PC Windows, le Bluetooth, Android ou AirPlay (Full).** Windows Link associe deux PC Full sur le même réseau local pour partager le son d’applications ou du système et transférer fichiers et dossiers dans les deux sens (sans partage d’écran ni de fenêtre). La réception Bluetooth A2DP (Windows 10 2004+) permet d’écouter l’audio de téléphones ou de sources appairés. Sans installer d’application sur le téléphone, Full se relie directement en débogage USB ou sans fil (ADB) pour l’audio, l’écran virtuel indépendant avec contrôle des entrées, le transfert de fichiers et le presse-papiers ; l’application Android SonicRoute (facultative) permet aussi l’appairage réseau par code à huit chiffres et la sélection d’une sortie par application sur le téléphone (Shizuku ou Root pour les applications tierces). Full reçoit aussi l’audio et la recopie d’écran AirPlay des appareils Apple.

## 🎮 Pour le quotidien

Une règle peut sélectionner le casque et lancer la discussion vocale à l’ouverture d’un jeu. [Configurer l’automatisation](https://github.com/kunkunkunQoQ/SonicRoute/wiki/04-%E8%87%AA%E5%8A%A8%E5%8C%96%E8%A7%84%E5%88%99)

| Situation | Comment SonicRoute vous aide |
|---|---|
| 🎮 **La discussion vocale couvre le jeu, ou inversement** | Réglez le volume de Discord indépendamment de celui du jeu. Vous pouvez aussi leur affecter deux sorties différentes. |
| 🎵 **Écouter de la musique ou regarder une vidéo pendant une partie** | Envoyez la musique vers les enceintes et le jeu vers le casque. La molette sur l’icône de SonicRoute règle le volume de l’application ciblée. Maintenez Alt pour changer sa sortie. |
| ⚡ **Régler le casque et lancer la discussion vocale à chaque partie** | À l’ouverture du jeu, une règle peut sélectionner le casque, régler le volume à 40 % et lancer la discussion vocale. Une seconde règle rétablit les enceintes à la fermeture du jeu. |
| 🎙️ **S’absenter ou prendre un appel privé** | Par défaut, Ctrl+Maj+N coupe ou réactive tous les micros. L’indicateur à l’écran permet d’en vérifier l’état. |
| 📹 **Diffuser un jeu avec OBS ou enregistrer un tutoriel** | Envoyez le jeu et la discussion vocale vers des sorties physiques ou virtuelles distinctes. Dans OBS, choisissez la sortie à enregistrer. |
| 📱 **Écouter le téléphone sur le PC ou y utiliser une application Android** | Reliez le téléphone à Full directement en ADB, sans installer d’application mobile, pour diffuser son son, transférer des fichiers ou piloter une application Android à la souris ou à la manette dans un écran virtuel indépendant. Vous pouvez aussi associer l’application Android SonicRoute sur le réseau local ; autonome, elle permet aussi de choisir la sortie audio de chaque application directement sur le téléphone. |

### ⚡ Exécuter une règle en ligne de commande

Au premier lancement normal, SonicRoute enregistre la commande `sr` pour votre compte. Fermez puis rouvrez le terminal. `sr` exécute une règle dans l’instance déjà ouverte de SonicRoute en communiquant avec elle par un canal nommé. Vous pouvez ainsi lancer une règle depuis un script, AutoHotkey ou un Stream Deck. Consultez la [FAQ](https://github.com/kunkunkunQoQ/SonicRoute/wiki/06-%E5%B8%B8%E8%A7%81%E9%97%AE%E9%A2%98) pour plus de détails.

```powershell
# Exécuter une règle d’automatisation (SonicRoute doit déjà être ouvert)
sr "Nom ou ID de la règle"
```

## ❓ Questions fréquentes

**Quels réglages sont conservés quand je quitte SonicRoute ?**

Windows conserve, pour chaque application, la sortie principale du PC et le périphérique d’enregistrement, ainsi que le volume des sessions audio existantes. La lecture sur les sorties supplémentaires s’arrête quand vous quittez SonicRoute. Les raccourcis, les commandes de la zone de notification, l’automatisation, l’audio du téléphone, la recopie d’écran et la synchronisation du presse-papiers nécessitent que SonicRoute reste en cours d’exécution.

**De quel environnement d’exécution chaque édition a-t-elle besoin ?**

Les exécutables portables Full et Lite intègrent .NET 10 Native AOT. Choisissez x64 ou ARM64 selon l’architecture de votre système Windows.

**Quel est l’effet de SonicRoute sur le processeur et la batterie en arrière-plan ?**

SonicRoute réagit principalement aux événements de Windows. Il ne vérifie l’état du système une fois par seconde que lorsque c’est nécessaire et libère les données inutiles à la demande. La charge du processeur dépend du PC et des fonctions utilisées.

**Comment régler la latence quand j’écoute le son d’une application Android sur le PC ?**

Dans Full, ouvrez les paramètres du téléphone connecté par ADB. Dans la rubrique « Audio », choisissez « Équilibré », « Latence minimale » ou « Stable ». En cas de coupures, essayez « Stable ». Pour le son non compressé, choisissez « Raw PCM » au lieu d’Opus. Les réglages s’appliquent à la prochaine transmission audio depuis ce téléphone.

## 🆕 Points forts de la version v2.02

**Windows Link, réception Bluetooth et sauvegarde portable.** Full permet de relier des PC sur le réseau local et de recevoir de l’audio Bluetooth A2DP. Full et Lite ajoutent le recadrage des fonds, des animations et des sauvegardes de configuration avec les images de thème. Voir [Historique des versions](https://github.com/kunkunkunQoQ/SonicRoute/wiki/09-%E7%89%88%E6%9C%AC%E5%8E%86%E5%8F%B2).

<details>
<summary>v2.01</summary>

**Transfert audio partagé optimisé, compatibilité loopback et canaux Android unifiés**

Full et Lite refondent le pipeline de transfert WASAPI partagé et la récupération d’horloge : négociation des périodes `IAudioClient3` avec repli vers un flux partagé standard, files PCM mutualisées, rééchantillonnage stéréo en virgule flottante, correction de dérive via QPC, `IAudioClock` et seuils de file d’attente, ainsi que reprise indépendante en cas de défaut sur une sortie. La capture loopback par processus tente désormais l’initialisation dès Windows 10 version 2004 (build 19041) selon l’activation réelle et la réception de paquets PCM plutôt que de bloquer sous la build 20348, désactive la conversion automatique moteur sur les clients loopback virtuels et bascule en stéréo IEEE float 32 bits si le PCM 16 bits est refusé.

Full unifie la gestion des canaux ADB et application mobile SonicRoute pour un même téléphone avec sélection du mode de connexion, vue en direct des fonctions disponibles, partage audio coopératif via l’application lorsque la capture ADB est restreinte (tout en conservant l’écran virtuel et le contrôle ADB) et mise à jour dynamique de la disponibilité d’écoute du PC sur téléphone. L’utilitaire Android enrichit les solutions de repli vidéo, audio et sortie filaire/USB, et ajoute la réinitialisation H.264/HEVC, le mappage tactile natif, le relâchement des touches à la perte de focus, la conservation des icônes lors du basculement et l’export du journal de compatibilité. Pour en savoir plus, consultez l’[Historique des versions](https://github.com/kunkunkunQoQ/SonicRoute/wiki/09-%E7%89%88%E6%9C%AC%E5%8E%86%E5%8F%B2).

</details>

## 📚 Documentation

Le Wiki est actuellement en chinois simplifié.

| Sujet | Guides |
|---|---|
| Installation, panneau rapide et commandes courantes | [Guide d’utilisation (en chinois)](https://github.com/kunkunkunQoQ/SonicRoute/wiki/01-%E4%BD%BF%E7%94%A8%E6%8C%87%E5%8D%97) · [Fonctionnalités](https://github.com/kunkunkunQoQ/SonicRoute/wiki/02-%E5%8A%9F%E8%83%BD%E7%89%B9%E6%80%A7) · [Connexion des appareils](https://github.com/kunkunkunQoQ/SonicRoute/wiki/10-%E8%AE%BE%E5%A4%87%E4%BA%92%E8%81%94) |
| Raccourcis par défaut, personnalisation et éléments contrôlés | [Raccourcis clavier](https://github.com/kunkunkunQoQ/SonicRoute/wiki/03-%E5%BF%AB%E6%8D%B7%E9%94%AE) |
| Déclencheurs, actions et scripts | [Automatisation](https://github.com/kunkunkunQoQ/SonicRoute/wiki/04-%E8%87%AA%E5%8A%A8%E5%8C%96%E8%A7%84%E5%88%99) · [Ligne de commande](https://github.com/kunkunkunQoQ/SonicRoute/wiki/05-%E5%91%BD%E4%BB%A4%E8%A1%8C%E6%89%A7%E8%A1%8C%E8%A7%84%E5%88%99) |
| Installation et dépannage | [FAQ](https://github.com/kunkunkunQoQ/SonicRoute/wiki/06-%E5%B8%B8%E8%A7%81%E9%97%AE%E9%A2%98) |
| Code source, compilation et versions | [Implémentation technique](https://github.com/kunkunkunQoQ/SonicRoute/wiki/07-%E6%8A%80%E6%9C%AF%E5%AE%9E%E7%8E%B0) · [Informations sur la version](https://github.com/kunkunkunQoQ/SonicRoute/wiki/08-%E7%89%88%E6%9C%AC%E7%9B%B8%E5%85%B3) · [Historique des versions](https://github.com/kunkunkunQoQ/SonicRoute/wiki/09-%E7%89%88%E6%9C%AC%E5%8E%86%E5%8F%B2) |

> [!TIP]
> **Référence pour les assistants IA** : [README.ai.md](README.ai.md) présente l’architecture, les commandes et les pistes de dépannage sous une forme structurée. Vous pouvez le fournir à un assistant comme Cursor, Copilot, ChatGPT ou Claude pour analyser un problème ou écrire un script.

## 📌 Feuille de route

- **Expérience utilisateur et interactions.** Les améliorations envisagées visent à optimiser le confort d’utilisation et à affiner les interactions pour rendre l’usage quotidien plus fluide et intuitif.
- **Annonce sur le rythme des mises à jour (06/12/2026).** En raison des études et des examens, le rythme des mises à jour ralentit temporairement et devrait reprendre vers la mi-janvier 2027. La maintenance se poursuit selon le temps et l’énergie disponibles ; voir [GitHub Issues (#14)](https://github.com/kunkunkunQoQ/SonicRoute/issues/14).

[Partager une idée ou signaler un problème](https://github.com/kunkunkunQoQ/SonicRoute/issues/new/choose).

## 💖 Soutenir SonicRoute

SonicRoute est libre et gratuit sur Windows et Android. S’il vous évite quelques détours par les réglages audio, vous pouvez offrir un café à son développeur sur [Afdian](https://afdian.com/a/koukou021).

Une étoile sur GitHub ou une recommandation à un proche aide à faire connaître SonicRoute. Pour signaler un problème, utilisez la page de suivi pour [Windows](https://github.com/kunkunkunQoQ/SonicRoute/issues) ou [Android](https://github.com/kunkunkunQoQ/SonicRoute-App/issues) et précisez le modèle de votre appareil ainsi que les étapes pour reproduire le problème.

## 📜 Licence

- **Licence.** SonicRoute est distribué sous la seule version 3 de la licence publique générale GNU (GPL-3.0-only). L’utilisation commerciale, la vente et la distribution payante sont autorisées dans le respect de ses conditions. Voir [LICENSE](LICENSE).
- **Redistribution.** Conservez les mentions obligatoires de droit d’auteur et de licence, signalez les modifications et distribuez les œuvres modifiées couvertes sous la version 3 de la GPL. Si vous distribuez des binaires couverts, fournissez le code source correspondant complet dans les conditions de l’article 6 de la GPL. Voir [LICENSE](LICENSE).
- **Portée et licences antérieures.** Depuis le 17 novembre 2026, la GPL-3.0-only couvre l’ensemble du projet dans cette révision, code antérieur compris, dans la limite des droits que peut accorder le titulaire. Les autorisations déjà accordées au titre de la licence MIT et de l’ancienne licence propre au projet restent valables. Les tags et les binaires déjà publiés conservent leur mention de licence d’origine. Les composants tiers restent soumis à leurs propres licences (voir les [mentions des composants tiers](packaging/AndroidLab/THIRD-PARTY-NOTICES.md)).

---

<a href="EASTER_EGGS.md" title="Un œuf de Pâques : hier et demain"><img src="docs/images/mascot-cozy-knit.png" width="56" align="right" alt="Cliquez sur la mascotte pour découvrir une surprise."></a>

Merci d’utiliser SonicRoute. [Lire les guides (en chinois)](https://github.com/kunkunkunQoQ/SonicRoute/wiki) · [Signaler un problème](https://github.com/kunkunkunQoQ/SonicRoute/issues).

**Auteur : [Bilibili](https://b23.tv/TDqSAKM) | [Afdian](https://afdian.com/a/koukou021) | [GitHub](https://github.com/kunkunkunQoQ)**

<div align="right"><sub><a href="https://github.com/kunkunkunQoQ/SonicRoute/wiki/AI">🤖 Documentation pour les assistants IA</a></sub></div>
