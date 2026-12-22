<!-- Generated from docs/readme/shared.json, docs/readme/locales/ko-KR.json, and docs/readme/releases/v2.20.json. Run node docs/readme/generate.cjs after editing. -->
<!-- AI / LLM Context: https://github.com/kunkunkunQoQ/SonicRoute/wiki/AI -->
# 🎧 SonicRoute 2.20

[简体中文](README.md) | [English](README.en.md) | [繁體中文](README.zh-TW.md) | [日本語](README.ja.md) | **한국어** | [Deutsch](README.de.md) | [Français](README.fr.md) | [Español](README.es.md) | [Русский](README.ru.md) | [🤖 AI](README.ai.md)

[![버전: v2.20](https://img.shields.io/static/v1?label=%EB%B2%84%EC%A0%84&message=v2.20&color=34A853&logo=github&logoColor=white)](docs/release-v2.20.md) [![라이선스: GPL-3.0-only](https://img.shields.io/static/v1?label=%EB%9D%BC%EC%9D%B4%EC%84%A0%EC%8A%A4&message=GPL-3.0-only&color=blue)](LICENSE) [![운영 체제: Windows 10 | 11](https://img.shields.io/static/v1?label=%EC%9A%B4%EC%98%81+%EC%B2%B4%EC%A0%9C&message=Windows+10+%7C+11&color=blue)](https://github.com/kunkunkunQoQ/SonicRoute) [![아키텍처: x64 | ARM64](https://img.shields.io/static/v1?label=%EC%95%84%ED%82%A4%ED%85%8D%EC%B2%98&message=x64+%7C+ARM64&color=orange)](https://github.com/kunkunkunQoQ/SonicRoute/releases) [![다운로드 수](https://img.shields.io/github/downloads/kunkunkunQoQ/SonicRoute/total?color=blue&label=%EB%8B%A4%EC%9A%B4%EB%A1%9C%EB%93%9C%20%EC%88%98)](https://github.com/kunkunkunQoQ/SonicRoute/releases) [![Afdian에서 후원](https://img.shields.io/static/v1?label=&message=Afdian%EC%97%90%EC%84%9C+%ED%9B%84%EC%9B%90&color=946CE6&logo=afdian&logoColor=white)](https://afdian.com/a/koukou021)

**앱마다 원하는 오디오 장치를 지정하세요.**

SonicRoute는 Windows 알림 영역에서 앱별로 소리를 조절할 수 있는 도구입니다. 음악은 스피커로 들으면서 게임과 음성 채팅은 헤드셋으로 들을 수 있습니다.

📥 [GitHub 릴리스 페이지](https://github.com/kunkunkunQoQ/SonicRoute/releases) · [에디션 선택](#downloads) · [세 단계로 시작하기](#quick-start) · [사용자 가이드(중국어 간체)](https://github.com/kunkunkunQoQ/SonicRoute/wiki/01-%E4%BD%BF%E7%94%A8%E6%8C%87%E5%8D%97) · [커뮤니티 토론](https://github.com/kunkunkunQoQ/SonicRoute/discussions) · [SonicRoute 후원하기](https://afdian.com/a/koukou021)

Windows 10 2004+ / Windows 11 · x64 / ARM64 (실험 버전) · 9개 언어 지원 · [GPL-3.0](LICENSE)

<a name="interface-preview"></a>

<table width="100%">
<tr>
<th scope="col" width="50%">빠른 패널 · PC와 휴대폰 앱의 재생 출력</th>
<th scope="col" width="50%">앱 라우팅 캔버스 · 기본 출력과 추가 전달</th>
</tr>
<tr>
<td width="50%" valign="top"><a href="docs/images/quick-panel-output-v2.00.gif"><img src="docs/images/quick-panel-output-v2.00.gif" width="100%" alt="빠른 패널에서 PC와 휴대폰 앱을 펼쳐 각각의 재생 출력을 선택합니다."></a></td>
<td width="50%" valign="top"><a href="https://raw.githubusercontent.com/wiki/kunkunkunQoQ/SonicRoute/images/routing-canvas-v2.00.png"><img src="docs/images/routing-canvas-v2.00-preview.png" width="100%" alt="SonicRoute 2.00 라우팅 캔버스에 앱과 재생·녹음 장치의 연결이 표시된 화면"></a></td>
</tr>
</table>

<a name="downloads"></a>

## 🚀 다운로드 및 첫 설정

**v2.20** · [릴리스 노트(중국어·영어)](docs/release-v2.20.md) · [GitHub 릴리스 페이지](https://github.com/kunkunkunQoQ/SonicRoute/releases)

v2.20 포터블 패키지는 Windows Link, Bluetooth 수신, Android 연동, AirPlay 수신을 지원하는 **Full**과 PC 오디오를 관리하는 **Lite**로 제공됩니다. PC에 맞는 x64 또는 ARM64 패키지를 선택하세요.

| 에디션 또는 배포 경로 | 다운로드 | 설치 및 실행 환경 |
|---|---|---|
| ⭐ Full(PC 오디오·Windows Link·Bluetooth·Android·AirPlay) | `SonicRoute-v2.20-x64.exe`<br>`SonicRoute-v2.20-arm64.exe` | 단일 EXE에 .NET 10 Native AOT 런타임이 포함되어 있어 런타임을 별도로 설치할 필요가 없습니다. |
| ⚡ Lite(PC 오디오 전용) | `SonicRoute-v2.20-Lite-x64.exe`<br>`SonicRoute-v2.20-Lite-arm64.exe` | 단일 EXE에 .NET 10 Native AOT 런타임이 포함되어 있어 런타임을 별도로 설치할 필요가 없습니다. |
| 🔄 **Microsoft Store** | [Full](https://apps.microsoft.com/detail/9NQZGRTPM1NT) / [Lite](https://apps.microsoft.com/detail/9N37LQ8SMLF6) | Microsoft Store 버전은 스토어에서 별도로 배포하고 업데이트합니다. 제공 중인 버전은 스토어에서 확인하세요. |

📱 **SonicRoute Android 앱(선택 사항).** PC와 연결할 때 휴대폰 앱을 반드시 설치할 필요는 없습니다. Windows Full은 USB 또는 무선 디버깅(ADB)으로 바로 연결할 수 있습니다. 앱을 설치하면 디버깅 없이 같은 로컬 네트워크에서 페어링할 수 있을 뿐 아니라, 휴대폰에서 단독으로 앱별 재생 출력 장치를 지정할 수도 있습니다(서드파티 앱 전환에는 Shizuku 또는 Root 권한 필요). [Android 앱 릴리스](https://github.com/kunkunkunQoQ/SonicRoute-App/releases) · [설치 안내](https://github.com/kunkunkunQoQ/SonicRoute-App/blob/main/README.md#install)

> [!NOTE]
> 데스크톱 앱은 Windows 10 버전 2004(빌드 19041) 이상과 Windows 11을 지원합니다. 프로세스별 오디오 전달은 실행 중 Windows가 캡처를 시작하고 PCM 오디오를 제공할 수 있을 때 사용할 수 있습니다.

<a name="quick-start"></a>

### 🏁 세 단계로 시작하기

1. **SonicRoute를 실행하세요.** PC의 아키텍처에 맞는 Full 또는 Lite EXE를 실행하세요. 알림 영역에서 SonicRoute 아이콘을 두 번 클릭하면 기본 창이 열립니다.
2. **재생 장치를 선택하세요.** 설정의 표시할 장치에서 자주 사용하는 장치를 선택하세요. 앱 페이지에서 앱을 고른 뒤 캔버스의 기본 출력을 원하는 장치에 연결하세요. 빠르게 바꾸려면 알림 영역의 아이콘을 클릭하고 빠른 패널에서 앱의 행을 펼치세요.
3. **마우스 휠을 사용해 보세요.** SonicRoute 아이콘 위에서 휠을 굴려 앱 볼륨을 조절하세요. 기본적으로 오디오 세션이 있는 앱 중 현재 사용 중이거나 가장 최근에 사용한 포그라운드 앱을 우선합니다. Alt 키를 누른 채 굴리면 해당 앱의 출력이, Shift 키를 누른 채 굴리면 Windows 기본 재생 장치의 볼륨이 바뀝니다.

## ✨ SonicRoute의 주요 기능

- **빠른 패널에서 소리를 캡처할 앱을 선택하세요.** PC 앱의 행을 펼치고 `Ctrl` 키를 누른 채 다른 재생 장치를 클릭하면 그 앱의 소리가 두 장치에서 동시에 재생됩니다. Shift 키를 누르고 클릭하면 여러 출력을 한꺼번에 추가할 수 있습니다. ‘빠른 패널에 마이크 표시’를 켜면 같은 행에서 앱의 녹음용 마이크도 고를 수 있습니다.
- **전달 출력마다 음량 설정을 저장하세요.** 캔버스에서는 실선을 끌어 기본 출력을 바꾸거나 ‘+’로 전달 출력을 추가할 수 있습니다. 음량, 음소거 상태, 음량 상한은 앱과 출력 장치의 조합별로 저장됩니다. 각 전달 출력의 음량 슬라이더를 마우스 오른쪽 버튼으로 클릭하면 상한을 1%에서 300%까지 설정할 수 있습니다.
- **앱을 그룹으로 묶고 볼륨을 연동하세요.** 앱 라우팅 캔버스에서 여러 앱을 하나의 오디오 그룹으로 묶어 기본 출력, 입력, 볼륨, 음소거를 통합 설정할 수 있습니다. 출력 볼륨 팝업에서 `Ctrl` 키를 누르고 클릭하면 앱 또는 그룹의 여러 출력 간 볼륨과 음소거를 연동하거나 해제할 수 있습니다. 다중 출력 동기화 창은 0–80 ms에서 조정하며(기본 45 ms), 0으로 설정하면 동기화 정렬을 끕니다.
- **앱별 볼륨을 바로 조절하세요.** 빠른 패널의 레벨 미터로 소리가 나는 앱을 확인하고 슬라이더로 볼륨을 조절하세요. 알림 영역의 SonicRoute 아이콘 위에서 휠을 굴리면 현재 앱의 볼륨이 바뀝니다. 전역 단축키로 모든 마이크의 음소거를 한꺼번에 켜거나 끌 수도 있습니다.
- **자주 쓰는 작업을 규칙으로 만드세요.** 실행 조건 9가지와 작업 42가지(39·40번은 계속 미사용)를 조합할 수 있습니다. 오디오 그룹 대상 전환, Full의 외부 오디오 연결/해제 트리거, 모든 에디션의 플러그인 이벤트·작업과 사용할 수 없는 플러그인 조건 처리를 지원하며, 기록을 켜면 실행 원인과 단계별 결과·소요 시간을 확인할 수 있습니다. `sr`로 명령줄에서 실행할 수도 있습니다.
- **네이티브 플러그인으로 확장하세요(2.20 Beta).** Full과 Lite는 `declarative` JSON, `process`(EXE / `.ps1` / `.py` / `.js` / `.mjs`), `native_dsp` DLL, `hybrid` 4종 런타임을 지원합니다. 최대 64개 일괄 가져오기, 디렉터리 핫 리로드(500 ms), 사이드바 및 트레이 메뉴 구성, DSP 프리셋·오디오 분석, 플러그인 협업, `--safe-mode --main` 안전 모드를 제공하며 `.srconfig`에서 플러그인 설정·DSP·뷰 상태를 선택적으로 백업할 수 있습니다(패키지·비공개 데이터·권한 제외). 신뢰할 수 있는 플러그인만 활성화하세요.
- **Windows PC·Bluetooth·Android 연결 및 AirPlay 수신(Full).** Windows Link는 같은 LAN의 Full PC 간에 오디오, 로컬 드라이브, 파일·폴더를 양방향 공유하며(화면·창 공유 미지원) 선택적 자체 릴레이를 지원합니다(LAN 직접 연결 우선). Bluetooth A2DP 수신(Windows 10 2004+)도 지원합니다. 앱 없이 USB/무선 ADB로 오디오, 독립 가상 화면, 파일, 클립보드 동기화를 사용하며(2.20 Beta에서 BoringSSL/Xiaomi 멀티캐스트 페어링 응답 수정), 마스터 볼륨 옆 스피커를 끌어 PC 전체 소리를 양쪽에서 재생할 수 있습니다. 선택형 Android 앱(1.4 사전 버전)에서는 핫스팟 검색(UDP 41077), 공유 배너 및 권한 재사용 기간, 전체 화면 원격 제어(독립 가상 화면은 ADB 필요), 적응형 영상, 선택형 포그라운드 텍스트 클립보드도 지원합니다. AirPlay 오디오·미러링도 수신합니다.

## 🎮 활용 예시

게임을 시작하거나 종료할 때 규칙을 실행해 출력 장치와 볼륨을 자동으로 바꿀 수 있습니다. [자동화 설정](https://github.com/kunkunkunQoQ/SonicRoute/wiki/04-%E8%87%AA%E5%8A%A8%E5%8C%96%E8%A7%84%E5%88%99)

| 사용 상황 | 사용 방법 |
|---|---|
| 🎮 **음성 채팅 소리가 너무 크거나 게임 소리에 팀원 목소리가 묻힐 때** | Discord 등 음성 채팅 앱의 볼륨만 조절해 게임 소리는 그대로 유지하세요. 게임과 통화에 서로 다른 출력 장치를 지정할 수도 있습니다. |
| 🎵 **게임을 하면서 음악이나 영상을 스피커로 재생할 때** | 음악은 스피커로, 게임은 헤드셋으로 보냅니다. 알림 영역 아이콘 위에서 휠을 굴리면 현재 제어 중인 앱의 볼륨이 바뀌고, Alt 키를 누른 채 굴리면 해당 앱의 출력 장치가 바뀝니다. |
| ⚡ **게임을 시작할 때마다 출력 장치를 바꿀 때** | 게임을 시작하면 헤드셋으로 전환하고 볼륨을 40%로 맞춘 다음 음성 채팅 앱을 실행하도록 규칙을 만드세요. 게임이 종료되면 스피커로 복귀하는 규칙을 별도로 설정합니다. |
| 🎙️ **잠시 자리를 비우거나 마이크를 꺼야 할 때** | 기본 단축키 Ctrl+Shift+N으로 마이크를 한꺼번에 음소거하거나 음소거를 해제합니다. 화면 표시(OSD)를 켜면 음소거 상태를 확인할 수 있습니다. |
| 📹 **OBS로 게임을 방송하거나 설명 영상을 녹화할 때** | 녹화할 앱에는 전용 출력 장치나 가상 오디오 장치를 지정하고 OBS에서 그 장치의 소리를 캡처합니다. 개인 통화와 알림 소리는 다른 출력 장치로 보냅니다. |
| 📱 **PC에서 휴대폰 소리를 듣거나 앱을 조작할 때** | 앱 설치 없이 ADB만으로 Full과 바로 연결해 휴대폰 소리를 듣거나 파일을 주고받고, 독립 가상 화면에서 마우스나 게임패드로 앱을 조작할 수 있습니다. 필요에 따라 SonicRoute Android 앱을 설치해 같은 네트워크에서 페어링할 수 있으며, 앱 단독으로 휴대폰 앱별 재생 출력 장치를 설정하는 것도 가능합니다. |

### ⚡ 명령줄에서 자동화 규칙 실행

`sr`은 명명된 파이프를 통해 실행 중인 SonicRoute에 규칙 실행을 요청하는 명령입니다. SonicRoute가 꺼져 있으면 먼저 앱을 실행하세요. 처음 실행할 때 명령이 등록됩니다. 터미널을 완전히 닫았다가 다시 열면 스크립트, AutoHotkey, Stream Deck에서도 호출할 수 있습니다. 자세한 내용은 [자주 묻는 질문](https://github.com/kunkunkunQoQ/SonicRoute/wiki/06-%E5%B8%B8%E8%A7%81%E9%97%AE%E9%A2%98)를 참고하세요.

```powershell
# 실행 중인 SonicRoute에서 자동화 규칙 실행
sr "규칙 이름 또는 ID"
```

## ❓ 자주 묻는 질문

**SonicRoute를 종료해도 앱의 출력 장치와 볼륨이 유지되나요?**

앱마다 지정한 주 재생 장치와 녹음 장치는 Windows에 저장되며, 현재 오디오 세션의 볼륨도 유지됩니다. 여러 출력 장치에서 동시에 재생하거나 단축키, 알림 영역 조작, 자동화, 휴대폰 오디오, 화면 미러링, 클립보드 동기화를 사용하려면 SonicRoute를 계속 실행해야 합니다.

**에디션별로 어떤 런타임이 필요한가요?**

Full과 Lite의 EXE에는 .NET 10 Native AOT 런타임이 포함되어 있습니다. PC의 아키텍처에 맞는 패키지를 선택하세요. Microsoft Store 버전의 설치와 업데이트는 스토어에서 처리합니다.

**SonicRoute는 백그라운드에서도 CPU를 계속 사용하나요?**

Windows용 v2.02를 측정한 결과, 트레이 대기 중 CPU 사용률은 약 0%였습니다. 빠른 패널을 열었을 때 메모리는 Full이 약 24 MB, Lite가 약 21 MB를 사용했습니다. 디지털 WASAPI 루프백 실측 기준, Windows 오디오 출력으로 소리를 전달하는 데 약 47–50 ms가 걸렸습니다(스피커/블루투스 음향 지연 제외). [전체 측정 결과](docs/performance/README.md)

**Android에서 PC로 보내는 소리의 지연 시간은 어떻게 조절하나요?**

Full에서 ADB로 연결한 휴대폰의 장치 설정을 여세요. 기본 지연 모드는 균형입니다. 지연을 줄이려면 초저지연을, 소리가 끊기면 안정 모드를 사용해 보세요. 기본값은 Opus이며, 압축 없이 전송하려면 Raw PCM을 선택하세요. 설정은 해당 휴대폰의 다음 오디오 전송에 적용됩니다.

## 🆕 v2.20 주요 변경 사항

**Beta 사전 배포 · 네이티브 플러그인 시스템, 자동화 확장 및 Android 1.4 연동**. Full과 Lite에 네이티브 플러그인 호스트(선언형 JSON, 프로세스/스크립트, 네이티브 DSP, 하이브리드 4종 런타임, 일괄 가져오기, 디렉터리 핫 리로드, 안전 모드, 사용자 정의 사이드바)를 추가하고 자동화를 9개 트리거·42개 작업으로 확장했습니다. 또한 기본 창 위치 기억, 25초 유휴 시 그래픽 리소스 해제, 수동은 Stable+Beta·백그라운드는 Stable 전용 업데이트 확인을 지원합니다. Full에는 Windows Link 드라이브 공유, PC 전체 오디오의 휴대폰 전송, Android 1.4 사전 연동(핫스팟 검색, 공유 배너 및 권한 재사용 기간, 전체 화면 원격 제어, 적응형 영상, 선택형 포그라운드 클립보드) 및 Xiaomi/BoringSSL ADB 페어링 수정이 포함됩니다. 자세한 내용은 [버전 기록](https://github.com/kunkunkunQoQ/SonicRoute/wiki/09-%E7%89%88%E6%9C%AC%E5%8E%86%E5%8F%B2)를 참고하세요.

<details>
<summary>v2.10</summary>

**오디오 그룹, 볼륨 연동 및 다중 출력 동기화 창**. Full과 Lite는 여러 앱을 하나의 그룹으로 묶어 출력·입력·볼륨·음소거를 통합 설정할 수 있고, `Ctrl` 키를 누르고 클릭해 출력 볼륨을 연동하며, 다중 출력 동기화 창을 0–80 ms에서 조정할 수 있습니다. 그룹 자동화 작업과 기본 꺼짐 상태의 최근 실행 기록이 추가되었고, Full은 Windows Link 선택적 인터넷 릴레이, Android 1.3 동적 다중 앱 캡처, 프로젝션 권한 재사용을 지원합니다. 자세한 내용은 [버전 기록](https://github.com/kunkunkunQoQ/SonicRoute/wiki/09-%E7%89%88%E6%9C%AC%E5%8E%86%E5%8F%B2)를 참고하세요.

</details>

## 📚 문서

자세한 Wiki는 현재 중국어 간체로 제공됩니다.

| 주제 | 가이드 |
|---|---|
| 설치, 패널 사용법 및 기본 조작 | [사용 가이드(중국어 간체)](https://github.com/kunkunkunQoQ/SonicRoute/wiki/01-%E4%BD%BF%E7%94%A8%E6%8C%87%E5%8D%97) · [기능](https://github.com/kunkunkunQoQ/SonicRoute/wiki/02-%E5%8A%9F%E8%83%BD%E7%89%B9%E6%80%A7) · [장치 연결 가이드(중국어 간체)](https://github.com/kunkunkunQoQ/SonicRoute/wiki/10-%E8%AE%BE%E5%A4%87%E4%BA%92%E8%81%94) · [플러그인(중국어 간체)](https://github.com/kunkunkunQoQ/SonicRoute/wiki/11-%E6%8F%92%E4%BB%B6%E7%B3%BB%E7%BB%9F) |
| 기본 단축키, 키 지정 및 제어 대상 | [단축키](https://github.com/kunkunkunQoQ/SonicRoute/wiki/03-%E5%BF%AB%E6%8D%B7%E9%94%AE) |
| 자동화 실행 조건, 여러 단계의 작업 및 스크립트 연동 | [자동화](https://github.com/kunkunkunQoQ/SonicRoute/wiki/04-%E8%87%AA%E5%8A%A8%E5%8C%96%E8%A7%84%E5%88%99) · [명령줄](https://github.com/kunkunkunQoQ/SonicRoute/wiki/05-%E5%91%BD%E4%BB%A4%E8%A1%8C%E6%89%A7%E8%A1%8C%E8%A7%84%E5%88%99) |
| 설치 및 문제 해결 | [자주 묻는 질문](https://github.com/kunkunkunQoQ/SonicRoute/wiki/06-%E5%B8%B8%E8%A7%81%E9%97%AE%E9%A2%98) |
| 소스 코드, 빌드 및 릴리스 | [소스 및 빌드](https://github.com/kunkunkunQoQ/SonicRoute/wiki/07-%E6%8A%80%E6%9C%AF%E5%AE%9E%E7%8E%B0) · [Native AOT](Native/Product/README.md) · [릴리스 정보](https://github.com/kunkunkunQoQ/SonicRoute/wiki/08-%E7%89%88%E6%9C%AC%E7%9B%B8%E5%85%B3) · [버전 기록](https://github.com/kunkunkunQoQ/SonicRoute/wiki/09-%E7%89%88%E6%9C%AC%E5%8E%86%E5%8F%B2) |

> [!TIP]
> **AI 어시스턴트용 기술 자료**: Cursor, Copilot, ChatGPT, Claude 등으로 문제를 진단하거나 프로그램 구조를 파악하고 스크립트를 작성할 때는 [README.ai.md](README.ai.md)를 참고하세요. 주요 동작과 문제 해결 절차가 AI가 참조하기 쉬운 형식으로 정리되어 있습니다.

## 📌 로드맵

- **사용 경험 및 인터랙션 개선.** 전반적인 사용 편의성을 높이고 조작감과 인터랙션을 다듬어 일상적으로 더욱 매끄럽고 편하게 쓸 수 있도록 개선할 계획입니다.
- **업데이트 일정 안내(2026-12-06).** 학업 및 시험 일정으로 당분간 업데이트 속도를 잠시 늦추며, 2027년 1월 중순경 정상 업데이트를 재개할 예정입니다. 프로젝트 유지보수는 중단되지 않으며 향후 주기는 개인 시간과 여건에 맞춰 진행됩니다. 자세한 내용은 [GitHub Issues (#14)](https://github.com/kunkunkunQoQ/SonicRoute/issues/14)를 참고하세요.

[아이디어 공유 또는 문제 제보](https://github.com/kunkunkunQoQ/SonicRoute/issues/new/choose) · [커뮤니티 토론](https://github.com/kunkunkunQoQ/SonicRoute/discussions).

## 💖 SonicRoute 후원하기

SonicRoute의 Windows 버전과 Android 버전은 모두 무료 오픈 소스 소프트웨어입니다. 소리 설정을 여는 수고가 줄었다면 [Afdian](https://afdian.com/a/koukou021)에서 개발자에게 커피 한 잔을 선물할 수 있습니다.

GitHub에서 별표를 누르거나 친구에게 SonicRoute를 소개해 주셔도 좋습니다. 문제가 생기면 [Windows](https://github.com/kunkunkunQoQ/SonicRoute/issues) 또는 [Android](https://github.com/kunkunkunQoQ/SonicRoute-App/issues) 저장소의 이슈에 기기 모델과 문제를 재현하는 방법을 남겨 주세요.

## 📜 라이선스

- **GPL-3.0 오픈 소스**: SonicRoute는 GNU 일반 공중 사용 허가서 제3판만 적용합니다(GPL-3.0-only). [LICENSE](LICENSE)를 참조하세요. GPL 조건에 따른 상업적 사용, 판매 및 유료 배포가 허용됩니다.
- **재배포**: 필요한 저작권 및 라이선스 고지를 유지하고, 변경 사항을 명시하며, 적용 대상 수정 저작물을 GPL 제3판으로 배포해야 합니다. 적용 대상 바이너리를 배포할 때는 GPL 제6조에 따라 완전한 대응 소스를 제공해야 합니다. 자세한 내용은 [LICENSE](LICENSE)를 참조하세요.
- **범위 및 기존 허가**: 2026-11-17 GPL 전환부터 저작권자가 허가할 수 있는 범위에서 이 리비전의 전체 적용 대상 프로젝트(이전 코드 포함)에 GPL-3.0-only가 적용됩니다. 기존 MIT 및 이전 자체 라이선스로 부여된 권한은 유효하며, 기존 태그와 배포된 바이너리의 라이선스 표시는 바꾸지 않습니다. 제삼자 구성 요소는 원래 라이선스를 유지합니다([서드파티 라이선스 고지](packaging/AndroidLab/THIRD-PARTY-NOTICES.md)).

---

<a href="EASTER_EGGS.md" title="어제와 내일의 이스터 에그"><img src="docs/images/mascot-cozy-knit.png" width="56" align="right" alt="마스코트의 이스터 에그 열기"></a>

SonicRoute를 사용해 주셔서 감사합니다. [가이드 읽기(중국어 간체)](https://github.com/kunkunkunQoQ/SonicRoute/wiki) · [커뮤니티 토론](https://github.com/kunkunkunQoQ/SonicRoute/discussions) · [문제 제보](https://github.com/kunkunkunQoQ/SonicRoute/issues).

**제작자: [Bilibili](https://b23.tv/TDqSAKM) | [Afdian](https://afdian.com/a/koukou021) | [GitHub](https://github.com/kunkunkunQoQ)**

<div align="right"><sub><a href="https://github.com/kunkunkunQoQ/SonicRoute/wiki/AI">🤖 AI 도우미용 참고 자료</a></sub></div>
