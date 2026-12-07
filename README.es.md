<!-- Generated from docs/readme/shared.json, docs/readme/locales/es-ES.json, and docs/readme/releases/v2.02.json. Run node docs/readme/generate.cjs after editing. -->
<!-- AI / LLM Context: https://github.com/kunkunkunQoQ/SonicRoute/wiki/AI -->
# 🎧 SonicRoute 2.02

[简体中文](README.md) | [English](README.en.md) | [繁體中文](README.zh-TW.md) | [日本語](README.ja.md) | [한국어](README.ko.md) | [Deutsch](README.de.md) | [Français](README.fr.md) | **Español** | [Русский](README.ru.md) | [🤖 AI](README.ai.md)

[![Versión: v2.02](https://img.shields.io/static/v1?label=Versi%C3%B3n&message=v2.02&color=34A853&logo=github&logoColor=white)](docs/release-v2.02.md) [![Licencia: GPL-3.0-only](https://img.shields.io/static/v1?label=Licencia&message=GPL-3.0-only&color=blue)](LICENSE) [![Sistema: Windows 10 | 11](https://img.shields.io/static/v1?label=Sistema&message=Windows+10+%7C+11&color=blue)](https://github.com/kunkunkunQoQ/SonicRoute) [![Arquitectura: x64 | ARM64](https://img.shields.io/static/v1?label=Arquitectura&message=x64+%7C+ARM64&color=orange)](https://github.com/kunkunkunQoQ/SonicRoute/releases) [![Descargas](https://img.shields.io/github/downloads/kunkunkunQoQ/SonicRoute/total?color=blue&label=Descargas)](https://github.com/kunkunkunQoQ/SonicRoute/releases) [![Apoyar en Afdian](https://img.shields.io/static/v1?label=&message=Apoyar+en+Afdian&color=946CE6&logo=afdian&logoColor=white)](https://afdian.com/a/koukou021) [![Memoria en reposo en la bandeja (Full / Lite)](docs/performance/generated/tray-memory.svg)](docs/performance/README.md) [![CPU en reposo en la bandeja (Full / Lite)](docs/performance/generated/tray-cpu.svg)](docs/performance/README.md)

**Envía el audio de cada aplicación al dispositivo que elijas.**

SonicRoute te permite controlar el audio de cada aplicación desde el área de notificación de Windows. Puedes escuchar música por los altavoces mientras el juego y el chat de voz suenan por los auriculares.

📥 [Ver versiones en GitHub](https://github.com/kunkunkunQoQ/SonicRoute/releases) · [Comparar ediciones](#downloads) · [Primeros pasos](#quick-start) · [Guía de usuario (en chino)](https://github.com/kunkunkunQoQ/SonicRoute/wiki/01-%E4%BD%BF%E7%94%A8%E6%8C%87%E5%8D%97) · [Apoya SonicRoute](https://afdian.com/a/koukou021)

Windows 10 2004+ / Windows 11 · x64 / ARM64 (experimental) · Interfaz en nueve idiomas · [GPL-3.0](LICENSE)

<a name="interface-preview"></a>

<table width="100%">
<tr>
<th scope="col" width="50%">Panel rápido · Salidas de apps del PC y del móvil</th>
<th scope="col" width="50%">Lienzo de enrutamiento · Salida principal y reenvíos adicionales</th>
</tr>
<tr>
<td width="50%" valign="top"><a href="docs/images/quick-panel-output-v2.00.gif"><img src="docs/images/quick-panel-output-v2.00.gif" width="100%" alt="El panel rápido muestra las salidas de reproducción disponibles para una aplicación del PC y otra del móvil."></a></td>
<td width="50%" valign="top"><a href="https://raw.githubusercontent.com/wiki/kunkunkunQoQ/SonicRoute/images/routing-canvas-v2.00.png"><img src="docs/images/routing-canvas-v2.00-preview.png" width="100%" alt="Ventana de SonicRoute 2.00 con una línea continua hasta la salida principal de una aplicación y una línea discontinua de reenvío hacia otro dispositivo."></a></td>
</tr>
</table>

## Rendimiento medido

En Windows x64, v2.02 Full / Lite usan unos 5.4 MiB / 5.0 MiB en reposo en la bandeja del sistema y arrancan en unos 75 ms / 100 ms. El reenvío digital a una salida de audio de Windows tardó unos 60 ms / 66 ms. [Latencia de audio y mediciones completas](docs/performance/README.md)

<a name="downloads"></a>

## 🚀 Descarga y primeros pasos

**v2.02** · [Notas de la versión (en chino e inglés)](docs/release-v2.02.md) · [Ver versiones en GitHub](https://github.com/kunkunkunQoQ/SonicRoute/releases)

SonicRoute v2.02 tiene dos ediciones. Elige **Full** para usar el audio del PC, Windows Link, recepción Bluetooth, Android y AirPlay, o **Lite** para gestionar el audio del PC. Selecciona x64 o ARM64 según la arquitectura de tu equipo.

| Edición o canal | Descarga | Instalación y requisitos |
|---|---|---|
| ⭐ Full (PC, Windows Link, Bluetooth, Android y AirPlay) | [`SonicRoute-v2.02-x64.exe`](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.02/SonicRoute-v2.02-x64.exe)<br>[`SonicRoute-v2.02-arm64.exe`](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.02/SonicRoute-v2.02-arm64.exe) | EXE portátil con .NET 10 Native AOT integrado. No requiere instalar un entorno de ejecución aparte. |
| ⚡ Lite (.NET 10, solo audio de PC) | [`SonicRoute-v2.02-Lite-x64.exe`](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.02/SonicRoute-v2.02-Lite-x64.exe)<br>[`SonicRoute-v2.02-Lite-arm64.exe`](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.02/SonicRoute-v2.02-Lite-arm64.exe) | EXE portátil con .NET 10 Native AOT integrado. No requiere instalar un entorno de ejecución aparte. |
| 🔄 **Microsoft Store** | [Full](https://apps.microsoft.com/detail/9NQZGRTPM1NT) / [Lite](https://apps.microsoft.com/detail/9N37LQ8SMLF6) | La distribución y las actualizaciones se gestionan por separado en Microsoft Store. Consulta la versión disponible en la ficha de la tienda. |

📱 **Aplicación Android SonicRoute (opcional).** No es obligatorio instalar ninguna app en el móvil para conectarlo al PC: Windows Full también se conecta directamente mediante depuración USB o inalámbrica (ADB). Si la instalas, además de emparejarse en la red local sin depuración, funciona de forma independiente en el teléfono para asignar el dispositivo de reproducción de cada aplicación (cambiar la salida de apps de terceros requiere Shizuku o Root). [Versiones de la aplicación Android](https://github.com/kunkunkunQoQ/SonicRoute-App/releases) · [Instrucciones de instalación](https://github.com/kunkunkunQoQ/SonicRoute-App/blob/main/README.md#install)

> [!NOTE]
> La aplicación funciona a partir de Windows 10 versión 2004 (compilación 19041), incluido Windows 11. El reenvío de audio por proceso depende de que Windows pueda iniciar la captura y entregar audio PCM durante la ejecución.

<a name="quick-start"></a>

### 🏁 Primeros pasos

1. **Abre SonicRoute.** Ejecuta el EXE portátil. Haz doble clic en el icono de SonicRoute del área de notificación para abrir la ventana principal.
2. **Elige la salida de una aplicación.** En la ventana principal, abre «Aplicaciones» y selecciona una aplicación. Arrastra el conector de su salida principal hasta el dispositivo que quieras usar. Para cambiar de salida rápidamente, haz clic en el icono del área de notificación y despliega la fila de la aplicación en el panel rápido.
3. **Prueba la rueda.** Gírala sobre el icono de SonicRoute para ajustar el volumen. Por defecto, entre las aplicaciones con una sesión de audio, SonicRoute da prioridad a la que está en primer plano o, en su defecto, a la última que lo estuvo. Con Alt cambias su salida y con Mayús ajustas el volumen del dispositivo de reproducción predeterminado de Windows.

## ✨ Qué ofrece SonicRoute

- **Elige en el panel rápido de qué aplicación capturar el audio.** Despliega la fila de la aplicación y haz clic en otro dispositivo de reproducción mientras pulsas `Ctrl` para que suene en ambos. Con Mayús+clic puedes añadir un rango de salidas. Activa «Mostrar micrófono en el panel rápido» para elegir también el micrófono de esa aplicación en la misma fila.
- **Guarda los ajustes de volumen de cada reenvío.** En el lienzo, arrastra la línea continua para cambiar la salida principal o pulsa «+» para añadir un reenvío. SonicRoute guarda el volumen, el estado de silencio y el límite de volumen para cada combinación de aplicación y dispositivo de salida. Haz clic derecho en el control de volumen del reenvío para fijar el límite entre el 1 % y el 300 %.
- **Ajusta el volumen sin salir del juego o de la llamada.** Los medidores del panel rápido muestran qué aplicaciones están sonando. Ajusta cada una con su control deslizante o usa la rueda sobre el icono de SonicRoute para regular la aplicación actual. Un atajo global permite silenciar o reactivar todos los micrófonos.
- **Automatiza los cambios de audio.** Combina 6 disparadores con 39 acciones para cambiar de dispositivo, ajustar el volumen o abrir un programa. También puedes ejecutar una regla guardada desde la línea de comandos con `sr`.
- **Conecta equipos Windows, Bluetooth, Android o recibe AirPlay (Full).** Windows Link empareja dos PC con edición Full en la misma red local para compartir audio de aplicaciones o del sistema y transferir archivos y carpetas en ambos sentidos (sin compartir ventanas ni pantalla). La recepción Bluetooth A2DP (Windows 10 2004+) permite reproducir audio de teléfonos o fuentes emparejadas. Sin instalar app en el móvil, Full se conecta directamente por depuración USB o inalámbrica autorizada (ADB) para audio, pantallas virtuales independientes con control de entrada, archivos y portapapeles; opcionalmente, la app SonicRoute para Android permite emparejar en red local con código de ocho dígitos y elegir la salida de cada app en el teléfono (requiere Shizuku o Root para apps de terceros). Full también recibe audio y duplicación de pantalla por AirPlay desde dispositivos Apple.

## 🎮 Para el día a día

Con una regla puedes seleccionar los auriculares y abrir el chat de voz al iniciar un juego. [Configurar automatización](https://github.com/kunkunkunQoQ/SonicRoute/wiki/04-%E8%87%AA%E5%8A%A8%E5%8C%96%E8%A7%84%E5%88%99)

| Situación | Cómo te ayuda SonicRoute |
|---|---|
| 🎮 **El chat de voz tapa el sonido del juego o apenas oyes a tus compañeros** | Ajusta el volumen de Discord por separado del juego. Si lo prefieres, envía cada uno a una salida distinta. |
| 🎵 **Escuchar música o ver vídeos mientras juegas** | Envía la música a los altavoces y el juego a los auriculares. Gira la rueda sobre el icono de SonicRoute para ajustar el volumen de la aplicación que estás controlando o mantén pulsada Alt para cambiar su salida. |
| ⚡ **Configurar los auriculares y abrir el chat en cada partida** | Al abrir el juego, una regla puede seleccionar los auriculares, poner el volumen al 40 % y abrir el chat de voz. Otra regla restaura los altavoces al salir del juego. |
| 🎙️ **Apartarte del PC o atender una llamada privada** | De forma predeterminada, Ctrl+Mayús+N silencia o reactiva todos los micrófonos. El aviso en pantalla te permite comprobar su estado. |
| 📹 **Emitir con OBS o grabar un tutorial** | Envía el juego y el chat de voz a salidas físicas o virtuales distintas. En OBS, selecciona la salida que quieres grabar. |
| 📱 **Escuchar el móvil en el PC o usar en él una aplicación Android** | Conecta el móvil directamente a Full por ADB, sin instalar ninguna app móvil, para escuchar su audio, transferir archivos o usar aplicaciones Android en una pantalla virtual independiente con ratón o mando. También puedes emparejar la app opcional SonicRoute en la red local, que además permite elegir de forma independiente el dispositivo de reproducción de cada app en el propio móvil. |

### ⚡ Ejecutar reglas desde la línea de comandos

La primera vez que inicias SonicRoute de la forma habitual, se registra el comando `sr` para tu cuenta. Cierra el terminal y vuelve a abrirlo. El comando se comunica mediante una canalización con nombre con la instancia de SonicRoute que ya está en ejecución. Así puedes ejecutar tus reglas desde un script, AutoHotkey o un Stream Deck. Encontrarás más información en [Preguntas frecuentes](https://github.com/kunkunkunQoQ/SonicRoute/wiki/06-%E5%B8%B8%E8%A7%81%E9%97%AE%E9%A2%98).

```powershell
# Ejecutar una regla de automatización (SonicRoute debe estar en ejecución)
sr "Nombre o ID de la regla"
```

## ❓ Preguntas frecuentes

**¿Qué ajustes se conservan al salir de SonicRoute?**

Windows conserva la salida principal y el dispositivo de grabación que elijas para cada aplicación, así como el volumen de las sesiones de audio existentes. Para reproducir el sonido por varias salidas a la vez, usar los atajos, los controles del área de notificación o la automatización, transmitir audio al móvil o desde él, duplicar la pantalla o sincronizar el portapapeles, SonicRoute debe seguir en ejecución.

**¿Qué entorno de ejecución necesita cada edición?**

Los ejecutables portátiles de Full y Lite incluyen .NET 10 Native AOT. Elige x64 o ARM64 según la arquitectura de tu sistema Windows.

**¿Cuál es el consumo de procesador y batería en segundo plano?**

SonicRoute responde principalmente a eventos de Windows. Cuando es necesario, comprueba el estado una vez por segundo y libera los datos que ya no se utilizan. El uso de CPU depende del equipo y de las funciones que utilices.

**¿Cómo ajusto la latencia del audio que llega al PC desde Android?**

En Full, abre los ajustes del móvil conectado por ADB. En «Audio» puedes elegir «Equilibrado», «Latencia ultrabaja» o «Estable». Si oyes cortes, prueba «Estable». Para transmitir sin compresión, elige «Raw PCM» en lugar de Opus. Los cambios se aplican en la siguiente transmisión desde ese móvil.

## 🆕 Aspectos destacados de la versión v2.02

**Windows Link, recepción Bluetooth y copias portátiles.** Full incorpora conexiones entre PC en la red local y recepción Bluetooth A2DP. Full y Lite añaden recorte de fondos, animaciones y copias de configuración con imágenes de tema. Consulta [Historial de versiones](https://github.com/kunkunkunQoQ/SonicRoute/wiki/09-%E7%89%88%E6%9C%AC%E5%8E%86%E5%8F%B2).

<details>
<summary>v2.01</summary>

**Mejoras en el reenvío de audio, compatibilidad loopback y canales Android unificados**

Full y Lite renuevan la canalización de reenvío WASAPI y la recuperación de sincronización: negocian periodos compartidos mediante `IAudioClient3` con respaldo a flujo compartido estándar, usan colas de PCM reutilizadas, remuestreo estéreo en coma flotante, corrección de deriva con QPC, `IAudioClock` y niveles de cola, y recuperan de forma independiente cualquier salida que falle. La captura loopback por proceso también intenta iniciarse desde Windows 10 versión 2004 (compilación 19041) según la activación real y el audio PCM recibido en lugar de bloquear por debajo de la compilación 20348, desactiva la conversión automática del motor en clientes virtuales y recurre a estéreo en coma flotante de 32 bits si se rechaza el PCM de 16 bits.

Full unifica la gestión de ADB y de la app opcional de SonicRoute en el mismo teléfono con cambio de modo de conexión, vista en tiempo real de capacidades del dispositivo, uso compartido cooperativo del audio mediante la app cuando la captura ADB está restringida (manteniendo activos la pantalla virtual y el control ADB) y actualización dinámica de la disponibilidad de escucha del PC en el teléfono. Además, amplía los respaldos de captura de pantalla, audio y salida por cable/USB del asistente Android, mejora el reinicio de H.264/HEVC, el mapeo táctil nativo, la liberación de teclas al perder el foco, la conservación de iconos entre cambios de canal y la exportación del registro de compatibilidad. Consulta el [Historial de versiones](https://github.com/kunkunkunQoQ/SonicRoute/wiki/09-%E7%89%88%E6%9C%AC%E5%8E%86%E5%8F%B2) para más detalles.

</details>

## 📚 Documentación

La documentación de la wiki está en chino simplificado.

| Tema | Guías |
|---|---|
| Instalación, paneles y controles habituales | [Guía de uso (en chino)](https://github.com/kunkunkunQoQ/SonicRoute/wiki/01-%E4%BD%BF%E7%94%A8%E6%8C%87%E5%8D%97) · [Funciones](https://github.com/kunkunkunQoQ/SonicRoute/wiki/02-%E5%8A%9F%E8%83%BD%E7%89%B9%E6%80%A7) · [Conexión de dispositivos](https://github.com/kunkunkunQoQ/SonicRoute/wiki/10-%E8%AE%BE%E5%A4%87%E4%BA%92%E8%81%94) |
| Atajos predeterminados, asignación de teclas y elementos que controlan | [Atajos de teclado](https://github.com/kunkunkunQoQ/SonicRoute/wiki/03-%E5%BF%AB%E6%8D%B7%E9%94%AE) |
| Disparadores, acciones y scripts | [Automatización](https://github.com/kunkunkunQoQ/SonicRoute/wiki/04-%E8%87%AA%E5%8A%A8%E5%8C%96%E8%A7%84%E5%88%99) · [Línea de comandos](https://github.com/kunkunkunQoQ/SonicRoute/wiki/05-%E5%91%BD%E4%BB%A4%E8%A1%8C%E6%89%A7%E8%A1%8C%E8%A7%84%E5%88%99) |
| Instalación y solución de problemas | [Preguntas frecuentes](https://github.com/kunkunkunQoQ/SonicRoute/wiki/06-%E5%B8%B8%E8%A7%81%E9%97%AE%E9%A2%98) |
| Código fuente, compilaciones y versiones | [Implementación técnica](https://github.com/kunkunkunQoQ/SonicRoute/wiki/07-%E6%8A%80%E6%9C%AF%E5%AE%9E%E7%8E%B0) · [Información de la versión](https://github.com/kunkunkunQoQ/SonicRoute/wiki/08-%E7%89%88%E6%9C%AC%E7%9B%B8%E5%85%B3) · [Historial de versiones](https://github.com/kunkunkunQoQ/SonicRoute/wiki/09-%E7%89%88%E6%9C%AC%E5%8E%86%E5%8F%B2) |

> [!TIP]
> **Referencia para asistentes de IA**: [README.ai.md](README.ai.md) reúne en un formato estructurado la arquitectura, los comandos y las pautas de diagnóstico. Puedes usarlo como referencia con Cursor, Copilot, ChatGPT o Claude para investigar un fallo o escribir un script.

## 📌 Hoja de ruta

- **Experiencia de uso e interacción.** Está previsto mejorar la experiencia general y pulir las interacciones para que el manejo diario resulte más fluido e intuitivo.
- **Aviso sobre el ritmo de actualizaciones (06/12/2026).** Debido a estudios y exámenes, las actualizaciones se ralentizan temporalmente y se prevé retomarlas a mediados de enero de 2027. El proyecto no dejará de mantenerse; el ritmo dependerá del tiempo y la energía disponibles. Más detalles en [GitHub Issues (#14)](https://github.com/kunkunkunQoQ/SonicRoute/issues/14).

[Comparte una idea o informa de un problema](https://github.com/kunkunkunQoQ/SonicRoute/issues/new/choose).

## 💖 Apoya SonicRoute

SonicRoute es gratuito y de código abierto en Windows y Android. Si te ahorra unas cuantas visitas a los ajustes de sonido, puedes invitar al autor a un café en [Afdian](https://afdian.com/a/koukou021).

Una estrella en GitHub o una recomendación a un amigo ayuda a que más gente descubra SonicRoute. Si algo falla, cuéntanoslo en la sección de incidencias de [Windows](https://github.com/kunkunkunQoQ/SonicRoute/issues) o de [Android](https://github.com/kunkunkunQoQ/SonicRoute-App/issues). Incluye el modelo de tu dispositivo y los pasos para reproducir el problema.

## 📜 Licencia

- **Licencia.** SonicRoute se distribuye bajo la versión 3, exclusivamente, de la Licencia Pública General de GNU (GPL-3.0-only). La licencia permite el uso comercial, la venta y la distribución de pago con arreglo a sus condiciones. Consulta [LICENSE](LICENSE).
- **Redistribución.** Conserva los avisos obligatorios de derechos de autor y de licencia, señala los cambios y distribuye las obras modificadas cubiertas por la licencia bajo la versión 3 de la GPL. Si distribuyes binarios cubiertos, debes proporcionar el código fuente correspondiente completo en las condiciones de la sección 6 de la GPL. Consulta [LICENSE](LICENSE).
- **Alcance y licencias anteriores.** Desde el 17 de noviembre de 2026, la GPL-3.0-only se aplica a todo el proyecto cubierto en esta revisión, incluido el código anterior, en la medida en que el titular de los derechos pueda otorgar esa licencia. Los permisos ya concedidos bajo la licencia MIT y la anterior licencia propia del proyecto siguen vigentes. Las etiquetas y los binarios ya publicados conservan su indicación de licencia original. Los componentes de terceros conservan sus propias licencias (véanse los [avisos de terceros](packaging/AndroidLab/THIRD-PARTY-NOTICES.md)).

---

<a href="EASTER_EGGS.md" title="Un huevo de Pascua: ayer y mañana"><img src="docs/images/mascot-cozy-knit.png" width="56" align="right" alt="Haz clic en la mascota para descubrir una sorpresa."></a>

Gracias por usar SonicRoute. [Leer las guías (en chino)](https://github.com/kunkunkunQoQ/SonicRoute/wiki) · [Informar de un problema](https://github.com/kunkunkunQoQ/SonicRoute/issues).

**Autor: [Bilibili](https://b23.tv/TDqSAKM) | [Afdian](https://afdian.com/a/koukou021) | [GitHub](https://github.com/kunkunkunQoQ)**

<div align="right"><sub><a href="https://github.com/kunkunkunQoQ/SonicRoute/wiki/AI">🤖 Referencia para asistentes de IA</a></sub></div>
