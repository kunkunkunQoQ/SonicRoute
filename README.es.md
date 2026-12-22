<!-- Generated from docs/readme/shared.json, docs/readme/locales/es-ES.json, and docs/readme/releases/v2.20.json. Run node docs/readme/generate.cjs after editing. -->
<!-- AI / LLM Context: https://github.com/kunkunkunQoQ/SonicRoute/wiki/AI -->
# 🎧 SonicRoute 2.20

[简体中文](README.md) | [English](README.en.md) | [繁體中文](README.zh-TW.md) | [日本語](README.ja.md) | [한국어](README.ko.md) | [Deutsch](README.de.md) | [Français](README.fr.md) | **Español** | [Русский](README.ru.md) | [🤖 AI](README.ai.md)

[![Versión: v2.20](https://img.shields.io/static/v1?label=Versi%C3%B3n&message=v2.20&color=34A853&logo=github&logoColor=white)](docs/release-v2.20.md) [![Licencia: GPL-3.0-only](https://img.shields.io/static/v1?label=Licencia&message=GPL-3.0-only&color=blue)](LICENSE) [![Sistema: Windows 10 | 11](https://img.shields.io/static/v1?label=Sistema&message=Windows+10+%7C+11&color=blue)](https://github.com/kunkunkunQoQ/SonicRoute) [![Arquitectura: x64 | ARM64](https://img.shields.io/static/v1?label=Arquitectura&message=x64+%7C+ARM64&color=orange)](https://github.com/kunkunkunQoQ/SonicRoute/releases) [![Descargas](https://img.shields.io/github/downloads/kunkunkunQoQ/SonicRoute/total?color=blue&label=Descargas)](https://github.com/kunkunkunQoQ/SonicRoute/releases) [![Apoyar en Afdian](https://img.shields.io/static/v1?label=&message=Apoyar+en+Afdian&color=946CE6&logo=afdian&logoColor=white)](https://afdian.com/a/koukou021)

**Envía el audio de cada aplicación al dispositivo que elijas.**

SonicRoute te permite controlar el audio de cada aplicación desde el área de notificación de Windows. Puedes escuchar música por los altavoces mientras el juego y el chat de voz suenan por los auriculares.

📥 [Ver versiones en GitHub](https://github.com/kunkunkunQoQ/SonicRoute/releases) · [Comparar ediciones](#downloads) · [Primeros pasos](#quick-start) · [Guía de usuario (en chino)](https://github.com/kunkunkunQoQ/SonicRoute/wiki/01-%E4%BD%BF%E7%94%A8%E6%8C%87%E5%8D%97) · [Debates](https://github.com/kunkunkunQoQ/SonicRoute/discussions) · [Apoya SonicRoute](https://afdian.com/a/koukou021)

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

<a name="downloads"></a>

## 🚀 Descarga y primeros pasos

**v2.20** · [Notas de la versión (en chino e inglés)](docs/release-v2.20.md) · [Ver versiones en GitHub](https://github.com/kunkunkunQoQ/SonicRoute/releases)

SonicRoute v2.20 tiene dos ediciones. Elige **Full** para usar el audio del PC, Windows Link, recepción Bluetooth, Android y AirPlay, o **Lite** para gestionar el audio del PC. Selecciona x64 o ARM64 según la arquitectura de tu equipo.

| Edición o canal | Descarga | Instalación y requisitos |
|---|---|---|
| ⭐ Full (PC, Windows Link, Bluetooth, Android y AirPlay) | `SonicRoute-v2.20-x64.exe`<br>`SonicRoute-v2.20-arm64.exe` | EXE portátil con .NET 10 Native AOT integrado. No requiere instalar un entorno de ejecución aparte. |
| ⚡ Lite (solo audio de PC) | `SonicRoute-v2.20-Lite-x64.exe`<br>`SonicRoute-v2.20-Lite-arm64.exe` | EXE portátil con .NET 10 Native AOT integrado. No requiere instalar un entorno de ejecución aparte. |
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
- **Agrupa aplicaciones y vincula su volumen.** Reúne varias aplicaciones en un grupo de audio del lienzo de enrutamiento para definir juntos la salida principal, la entrada, el volumen y el silencio. En la ventana de volumen de salidas, Ctrl+clic vincula o desvincula el volumen y el silencio de las salidas de una aplicación o grupo. La ventana de sincronización multisalida se ajusta entre 0 y 80 ms (45 ms por defecto); con 0 se desactiva la alineación.
- **Ajusta el volumen sin salir del juego o de la llamada.** Los medidores del panel rápido muestran qué aplicaciones están sonando. Ajusta cada una con su control deslizante o usa la rueda sobre el icono de SonicRoute para regular la aplicación actual. Un atajo global permite silenciar o reactivar todos los micrófonos.
- **Automatiza los cambios de audio.** Combina 9 disparadores con 42 acciones (los ID 39 y 40 siguen retirados). Los grupos de audio pueden ser destino de una regla; Full añade disparadores de audio externo y todas las ediciones admiten eventos y acciones de complementos con protección ante condiciones no disponibles. El historial opcional muestra el origen, el resultado de cada paso y la duración; `sr` ejecuta reglas guardadas desde la consola.
- **Amplía funciones con complementos nativos (2.20 Beta).** Full y Lite admiten cuatro entornos (`declarative` JSON, `process` EXE / `.ps1` / `.py` / `.js` / `.mjs`, `native_dsp` DLL e `hybrid`), importación por lotes (hasta 64 elementos), recarga en caliente de carpetas (500 ms), barra lateral y menús de bandeja personalizables, preajustes DSP y análisis de audio, colaboración entre complementos y `--safe-mode --main`. `.srconfig` exporta opcionalmente ajustes, estado DSP y vistas persistentes (sin paquetes, datos privados ni permisos). Activa solo fuentes de confianza.
- **Conecta equipos Windows, Bluetooth, Android o AirPlay (Full).** Windows Link empareja dos PC Full en LAN para compartir audio, unidades locales, archivos y carpetas (sin pantalla ni ventanas), con relé autoalojado opcional (prioridad LAN). Incluye recepción Bluetooth A2DP (Windows 10 2004+). Sin instalar app en el móvil, Full se conecta por ADB USB o inalámbrico (correcciones BoringSSL/multidifusión Xiaomi en 2.20 Beta); arrastra el altavoz junto al volumen principal para reproducir todo el audio del PC en ambos dispositivos. Con la versión preliminar Android 1.4 se añaden detección de punto de acceso (UDP 41077), avisos y reutilización de permisos, control remoto de pantalla completa opcional (la pantalla virtual independiente sigue usando ADB), vídeo adaptativo y portapapeles de primer plano opcional. Full también recibe AirPlay.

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

**¿SonicRoute usa CPU continuamente en segundo plano?**

En la prueba de v2.02 en Windows, el uso de CPU en reposo fue de aproximadamente 0%. Con el panel rápido abierto, Full usó unos 24 MB de memoria y Lite unos 21 MB. En bucle digital WASAPI, el reenvío de audio a una salida de Windows tardó unos 47–50 ms (sin contar la latencia acústica de altavoces/Bluetooth). [Resultados completos](docs/performance/README.md)

**¿Cómo ajusto la latencia del audio que llega al PC desde Android?**

En Full, abre los ajustes del móvil conectado por ADB. En «Audio» puedes elegir «Equilibrado», «Latencia ultrabaja» o «Estable». Si oyes cortes, prueba «Estable». Para transmitir sin compresión, elige «Raw PCM» en lugar de Opus. Los cambios se aplican en la siguiente transmisión desde ese móvil.

## 🆕 Aspectos destacados de la versión v2.20

**Prelanzamiento Beta · Sistema nativo de complementos, automatización ampliada e integración con Android 1.4.** Full y Lite incorporan un host nativo de complementos (JSON declarativo, proceso/script, DSP nativo e híbrido; importación por lotes, recarga en caliente de carpetas, modo seguro y barra lateral personalizable), amplían la automatización a 9 disparadores y 42 acciones, guardan la ubicación de la ventana principal, liberan recursos gráficos inactivos tras 25 segundos y comprueban manualmente ambos canales (solo Stable en segundo plano). Full añade uso compartido de unidades en Windows Link, envío de todo el audio del PC al móvil, integración preliminar con Android 1.4 (detección de punto de acceso, avisos de uso compartido y duración de reutilización, control remoto de pantalla completa, vídeo adaptativo y portapapeles en primer plano opcional) y correcciones de emparejamiento ADB para Xiaomi/BoringSSL. Consulta [Historial de versiones](https://github.com/kunkunkunQoQ/SonicRoute/wiki/09-%E7%89%88%E6%9C%AC%E5%8E%86%E5%8F%B2).

<details>
<summary>v2.10</summary>

**Grupos de audio, vínculo de volumen y ventana de sincronización multisalida.** Full y Lite permiten agrupar varias aplicaciones para ajustar salida, entrada, volumen y silencio en conjunto, vincular el volumen de las salidas con Ctrl+clic y regular la sincronización multisalida entre 0 y 80 ms. Las reglas incorporan acciones de grupo y un historial de ejecución desactivado por defecto; Full añade un relé de Internet opcional para Windows Link, captura dinámica de varias aplicaciones y reutilización de autorizaciones de proyección con Android 1.3. Consulta [Historial de versiones](https://github.com/kunkunkunQoQ/SonicRoute/wiki/09-%E7%89%88%E6%9C%AC%E5%8E%86%E5%8F%B2).

</details>

## 📚 Documentación

La documentación de la wiki está en chino simplificado.

| Tema | Guías |
|---|---|
| Instalación, paneles y controles habituales | [Guía de uso (en chino)](https://github.com/kunkunkunQoQ/SonicRoute/wiki/01-%E4%BD%BF%E7%94%A8%E6%8C%87%E5%8D%97) · [Funciones](https://github.com/kunkunkunQoQ/SonicRoute/wiki/02-%E5%8A%9F%E8%83%BD%E7%89%B9%E6%80%A7) · [Conexión de dispositivos](https://github.com/kunkunkunQoQ/SonicRoute/wiki/10-%E8%AE%BE%E5%A4%87%E4%BA%92%E8%81%94) · [Complementos (en chino)](https://github.com/kunkunkunQoQ/SonicRoute/wiki/11-%E6%8F%92%E4%BB%B6%E7%B3%BB%E7%BB%9F) |
| Atajos predeterminados, asignación de teclas y elementos que controlan | [Atajos de teclado](https://github.com/kunkunkunQoQ/SonicRoute/wiki/03-%E5%BF%AB%E6%8D%B7%E9%94%AE) |
| Disparadores, acciones y scripts | [Automatización](https://github.com/kunkunkunQoQ/SonicRoute/wiki/04-%E8%87%AA%E5%8A%A8%E5%8C%96%E8%A7%84%E5%88%99) · [Línea de comandos](https://github.com/kunkunkunQoQ/SonicRoute/wiki/05-%E5%91%BD%E4%BB%A4%E8%A1%8C%E6%89%A7%E8%A1%8C%E8%A7%84%E5%88%99) |
| Instalación y solución de problemas | [Preguntas frecuentes](https://github.com/kunkunkunQoQ/SonicRoute/wiki/06-%E5%B8%B8%E8%A7%81%E9%97%AE%E9%A2%98) |
| Código fuente, compilaciones y versiones | [Implementación técnica](https://github.com/kunkunkunQoQ/SonicRoute/wiki/07-%E6%8A%80%E6%9C%AF%E5%AE%9E%E7%8E%B0) · [Native AOT](Native/Product/README.md) · [Información de la versión](https://github.com/kunkunkunQoQ/SonicRoute/wiki/08-%E7%89%88%E6%9C%AC%E7%9B%B8%E5%85%B3) · [Historial de versiones](https://github.com/kunkunkunQoQ/SonicRoute/wiki/09-%E7%89%88%E6%9C%AC%E5%8E%86%E5%8F%B2) |

> [!TIP]
> **Referencia para asistentes de IA**: [README.ai.md](README.ai.md) reúne en un formato estructurado la arquitectura, los comandos y las pautas de diagnóstico. Puedes usarlo como referencia con Cursor, Copilot, ChatGPT o Claude para investigar un fallo o escribir un script.

## 📌 Hoja de ruta

- **Experiencia de uso e interacción.** Está previsto mejorar la experiencia general y pulir las interacciones para que el manejo diario resulte más fluido e intuitivo.
- **Aviso sobre el ritmo de actualizaciones (06/12/2026).** Debido a estudios y exámenes, las actualizaciones se ralentizan temporalmente y se prevé retomarlas a mediados de enero de 2027. El proyecto no dejará de mantenerse; el ritmo dependerá del tiempo y la energía disponibles. Más detalles en [GitHub Issues (#14)](https://github.com/kunkunkunQoQ/SonicRoute/issues/14).

[Comparte una idea o informa de un problema](https://github.com/kunkunkunQoQ/SonicRoute/issues/new/choose) · [Debates](https://github.com/kunkunkunQoQ/SonicRoute/discussions).

## 💖 Apoya SonicRoute

SonicRoute es gratuito y de código abierto en Windows y Android. Si te ahorra unas cuantas visitas a los ajustes de sonido, puedes invitar al autor a un café en [Afdian](https://afdian.com/a/koukou021).

Una estrella en GitHub o una recomendación a un amigo ayuda a que más gente descubra SonicRoute. Si algo falla, cuéntanoslo en la sección de incidencias de [Windows](https://github.com/kunkunkunQoQ/SonicRoute/issues) o de [Android](https://github.com/kunkunkunQoQ/SonicRoute-App/issues). Incluye el modelo de tu dispositivo y los pasos para reproducir el problema.

## 📜 Licencia

- **Licencia.** SonicRoute se distribuye bajo la versión 3, exclusivamente, de la Licencia Pública General de GNU (GPL-3.0-only). La licencia permite el uso comercial, la venta y la distribución de pago con arreglo a sus condiciones. Consulta [LICENSE](LICENSE).
- **Redistribución.** Conserva los avisos obligatorios de derechos de autor y de licencia, señala los cambios y distribuye las obras modificadas cubiertas por la licencia bajo la versión 3 de la GPL. Si distribuyes binarios cubiertos, debes proporcionar el código fuente correspondiente completo en las condiciones de la sección 6 de la GPL. Consulta [LICENSE](LICENSE).
- **Alcance y licencias anteriores.** Desde el 17 de noviembre de 2026, la GPL-3.0-only se aplica a todo el proyecto cubierto en esta revisión, incluido el código anterior, en la medida en que el titular de los derechos pueda otorgar esa licencia. Los permisos ya concedidos bajo la licencia MIT y la anterior licencia propia del proyecto siguen vigentes. Las etiquetas y los binarios ya publicados conservan su indicación de licencia original. Los componentes de terceros conservan sus propias licencias (véanse los [avisos de terceros](packaging/AndroidLab/THIRD-PARTY-NOTICES.md)).

---

<a href="EASTER_EGGS.md" title="Un huevo de Pascua: ayer y mañana"><img src="docs/images/mascot-cozy-knit.png" width="56" align="right" alt="Haz clic en la mascota para descubrir una sorpresa."></a>

Gracias por usar SonicRoute. [Leer las guías (en chino)](https://github.com/kunkunkunQoQ/SonicRoute/wiki) · [Debates](https://github.com/kunkunkunQoQ/SonicRoute/discussions) · [Informar de un problema](https://github.com/kunkunkunQoQ/SonicRoute/issues).

**Autor: [Bilibili](https://b23.tv/TDqSAKM) | [Afdian](https://afdian.com/a/koukou021) | [GitHub](https://github.com/kunkunkunQoQ)**

<div align="right"><sub><a href="https://github.com/kunkunkunQoQ/SonicRoute/wiki/AI">🤖 Referencia para asistentes de IA</a></sub></div>
