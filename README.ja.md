<!-- Generated from docs/readme/shared.json, docs/readme/locales/ja-JP.json, and docs/readme/releases/v2.20.json. Run node docs/readme/generate.cjs after editing. -->
<!-- AI / LLM Context: https://github.com/kunkunkunQoQ/SonicRoute/wiki/AI -->
# 🎧 SonicRoute 2.20

[简体中文](README.md) | [English](README.en.md) | [繁體中文](README.zh-TW.md) | **日本語** | [한국어](README.ko.md) | [Deutsch](README.de.md) | [Français](README.fr.md) | [Español](README.es.md) | [Русский](README.ru.md) | [🤖 AI](README.ai.md)

[![バージョン：v2.20](https://img.shields.io/static/v1?label=%E3%83%90%E3%83%BC%E3%82%B8%E3%83%A7%E3%83%B3&message=v2.20&color=34A853&logo=github&logoColor=white)](docs/release-v2.20.md) [![ライセンス：GPL-3.0-only](https://img.shields.io/static/v1?label=%E3%83%A9%E3%82%A4%E3%82%BB%E3%83%B3%E3%82%B9&message=GPL-3.0-only&color=blue)](LICENSE) [![対応 OS：Windows 10 | 11](https://img.shields.io/static/v1?label=%E5%AF%BE%E5%BF%9C+OS&message=Windows+10+%7C+11&color=blue)](https://github.com/kunkunkunQoQ/SonicRoute) [![アーキテクチャ：x64 | ARM64](https://img.shields.io/static/v1?label=%E3%82%A2%E3%83%BC%E3%82%AD%E3%83%86%E3%82%AF%E3%83%81%E3%83%A3&message=x64+%7C+ARM64&color=orange)](https://github.com/kunkunkunQoQ/SonicRoute/releases) [![ダウンロード数](https://img.shields.io/github/downloads/kunkunkunQoQ/SonicRoute/total?color=blue&label=%E3%83%80%E3%82%A6%E3%83%B3%E3%83%AD%E3%83%BC%E3%83%89%E6%95%B0)](https://github.com/kunkunkunQoQ/SonicRoute/releases) [![Afdian で開発を応援する](https://img.shields.io/static/v1?label=&message=Afdian+%E3%81%A7%E9%96%8B%E7%99%BA%E3%82%92%E5%BF%9C%E6%8F%B4%E3%81%99%E3%82%8B&color=946CE6&logo=afdian&logoColor=white)](https://afdian.com/a/koukou021)

**音楽はスピーカーへ、ゲームはヘッドセットへ。**

SonicRoute は Windows の通知領域に常駐するオーディオツールです。アプリごとに再生先とマイクを選べるほか、同じアプリの音声を複数の機器で同時に再生できます。

📥 [GitHub のリリース一覧](https://github.com/kunkunkunQoQ/SonicRoute/releases) · [エディションを選ぶ](#downloads) · [初めて使う方へ](#quick-start) · [ユーザーガイド（簡体字中国語）](https://github.com/kunkunkunQoQ/SonicRoute/wiki/01-%E4%BD%BF%E7%94%A8%E6%8C%87%E5%8D%97) · [ディスカッション](https://github.com/kunkunkunQoQ/SonicRoute/discussions) · [SonicRoute を応援する](https://afdian.com/a/koukou021)

Windows 10 2004+ / Windows 11 · x64 / ARM64（試験提供） · 9 言語に対応 · [GPL-3.0](LICENSE)

<a name="interface-preview"></a>

<table width="100%">
<tr>
<th scope="col" width="50%">クイックパネル · PC とスマートフォンのアプリの再生先</th>
<th scope="col" width="50%">アプリのルーティングキャンバス · 主出力と追加の転送先</th>
</tr>
<tr>
<td width="50%" valign="top"><a href="docs/images/quick-panel-output-v2.00.gif"><img src="docs/images/quick-panel-output-v2.00.gif" width="100%" alt="クイックパネルで PC とスマートフォンのアプリを展開し、それぞれの再生先を選択します。"></a></td>
<td width="50%" valign="top"><a href="https://raw.githubusercontent.com/wiki/kunkunkunQoQ/SonicRoute/images/routing-canvas-v2.00.png"><img src="docs/images/routing-canvas-v2.00-preview.png" width="100%" alt="SonicRoute 2.00 のルーティングキャンバス。アプリ、再生デバイス、録音デバイスを接続線で表示"></a></td>
</tr>
</table>

<a name="downloads"></a>

## 🚀 ダウンロードと初期設定

**v2.20** · [リリースノート（簡体字中国語・英語）](docs/release-v2.20.md) · [GitHub のリリース一覧](https://github.com/kunkunkunQoQ/SonicRoute/releases)

v2.20 のポータブル版は、Windows Link・Bluetooth 受信・Android 連携・AirPlay 受信に対応する **Full** と、PC の音声を管理する **Lite** の 2 種類です。お使いの PC に合わせて x64 または ARM64 を選んでください。

| エディション・配布元 | ダウンロード | インストールと動作要件 |
|---|---|---|
| ⭐ Full（PC 音声・Windows Link・Bluetooth・Android・AirPlay） | `SonicRoute-v2.20-x64.exe`<br>`SonicRoute-v2.20-arm64.exe` | 単体の EXE に .NET 10 Native AOT のランタイムを内蔵しています。ランタイムの別途インストールは不要です。 |
| ⚡ Lite（PC の音声のみ） | `SonicRoute-v2.20-Lite-x64.exe`<br>`SonicRoute-v2.20-Lite-arm64.exe` | 単体の EXE に .NET 10 Native AOT のランタイムを内蔵しています。ランタイムの別途インストールは不要です。 |
| 🔄 **Microsoft Store** | [Full](https://apps.microsoft.com/detail/9NQZGRTPM1NT) / [Lite](https://apps.microsoft.com/detail/9N37LQ8SMLF6) | Microsoft Store 版はストアから配布され、ストアで更新されます。提供中のバージョンはストアでご確認ください。 |

📱 **SonicRoute Android アプリ（任意）。** PC との連携にスマートフォン側アプリのインストールは必須ではありません。Windows Full は USB デバッグまたはワイヤレス デバッグ（ADB）で直接接続できます。アプリをインストールすると、デバッグ不要の LAN ペア設定に加えて、スマートフォン単体でもアプリごとに再生先の出力デバイスを設定できます（他社製アプリの切り替えには Shizuku または Root 権限が必要）。 [Android アプリのリリース](https://github.com/kunkunkunQoQ/SonicRoute-App/releases) · [インストール手順](https://github.com/kunkunkunQoQ/SonicRoute-App/blob/main/README.md#install)

> [!NOTE]
> デスクトップ版は Windows 10 バージョン 2004（ビルド 19041）以降と Windows 11 に対応しています。プロセス単位の音声転送は、実行時に Windows のキャプチャを開始して PCM 音声を取得できる環境で利用できます。

<a name="quick-start"></a>

### 🏁 初めて使う方へ

1. **起動する。** PC のアーキテクチャに合った Full または Lite の EXE を実行します。通知領域の SonicRoute アイコンをダブルクリックすると、メインウィンドウが開きます。
2. **再生先を選ぶ。** 「設定」の「表示するデバイス」でよく使う機器を選びます。「アプリ」ページでアプリを選び、キャンバスの主出力を目的の機器に接続します。手早く切り替えるには、通知領域のアイコンをクリックし、クイックパネルのアプリ行を展開します。
3. **ホイールで操作する。** 通知領域のアイコンにポインターを合わせ、ホイールを回すと操作対象のアプリの音量が変わります。Alt キーを押しながら回すとそのアプリの出力先を切り替え、Shift キーを押しながら回すと Windows の既定の再生デバイスの音量を調整できます。既定では、オーディオセッションがあるアプリのうち、直近にフォアグラウンドで使ったものが優先されます。

## ✨ SonicRoute の主な機能

- **クイックパネルでキャプチャするアプリの音声を選ぶ。** PC アプリの行を展開し、`Ctrl` を押しながら別の再生デバイスをクリックすると、そのアプリの音声を両方で再生できます。Shift＋クリックで複数の出力先をまとめて追加できます。「クイックパネルにマイクを表示」を有効にすると、同じ行で録音に使うマイクも選べます。
- **転送先ごとに音量設定を保存する。** キャンバスでは実線をドラッグして主出力を切り替え、「＋」で転送先を追加できます。音量、ミュート状態、音量の上限は、アプリと出力デバイスの組み合わせごとに保存されます。転送先の音量スライダーを右クリックすると、上限を 1%～300% の範囲で設定できます。
- **アプリをグループ化して音量を連動する。** アプリルーティングキャンバスで複数のアプリを 1 つの音声グループにまとめ、主出力・入力・音量・ミュートを一括設定できます。出力音量ポップアップで `Ctrl` を押しながらクリックすると、アプリまたはグループの複数出力の音量とミュートを連動・解除できます。マルチ出力同期ウィンドウは 0～80 ms で調整可能（既定 45 ms）で、0 にすると同期揃えを無効にします。
- **アプリごとの音量調整。** クイックパネルのレベルメーターで音が出ているアプリを確認し、スライダーで音量を調整できます。通知領域のアイコン上でホイールを回すと、操作対象のアプリの音量が変わります。ショートカットキーで、すべてのマイクをまとめてミュートしたり解除したりできます。
- **よく使う操作を自動化。** 9 種類のトリガーと 42 種類のアクション（番号 39・40 は廃止のまま）を組み合わせてルールを作成できます。音声グループを対象にしたデバイス切り替えや、Full での外部音源接続・切断トリガー、全エディションでのプラグインイベント・アクションに対応し、利用できないプラグイン条件も安全に扱います。履歴を有効にするとトリガー元・結果・所要時間を確認でき、コマンドラインから `sr` で実行できます。
- **ネイティブプラグインで拡張（2.20 Beta）。** Full と Lite は `declarative` JSON、`process`（EXE / `.ps1` / `.py` / `.js` / `.mjs`）、`native_dsp` DLL、`hybrid` の 4 ランタイムに対応します。最大 64 件の一括インポート、ディレクトリホットリロード（500 ms）、サイドバーとトレイメニューのカスタマイズ、DSP プリセット・音声解析、プラグイン間連携、`--safe-mode --main` セーフモードを備え、`.srconfig` ではプラグイン設定・DSP 状態・永続ビュー状態を任意でバックアップできます（パッケージ本体・個別データ・認可は対象外）。信頼できるソースのプラグインのみ有効にしてください。
- **Windows PC・Bluetooth・Android 連携と AirPlay 受信（Full）。** Windows Link は同一 LAN の Full PC 同士で音声、ローカルドライブ、ファイル・フォルダを双方向共有でき（画面・ウィンドウ共有非対応）、任意の自前リレーにも対応します（LAN 直接接続優先）。Bluetooth A2DP 受信（Windows 10 2004+）にも対応。アプリ不要の ADB 接続で音声・独立仮想ディスプレイ・ファイル・クリップボード同期が利用でき（2.20 Beta で BoringSSL/Xiaomi マルチキャストペアリング応答を修正）、主音量横のスピーカーをドラッグして PC 全体の音声を両端末で同時再生できます。任意の Android アプリ（1.4 先行版）ではホットスポット検出（UDP 41077）、共有バナーと認可再利用期間、画面全体のリモート操作（独立仮想画面は ADB が必要）、適応型映像、任意の前景テキストクリップボードにも対応します。AirPlay 音声とミラーリングも受信できます。

## 🎮 日常での使い方

ゲームの起動や終了に合わせて、出力先や音量を自動で切り替えられます。 [自動化を設定](https://github.com/kunkunkunQoQ/SonicRoute/wiki/04-%E8%87%AA%E5%8A%A8%E5%8C%96%E8%A7%84%E5%88%99)

| こんなときに | 使い方 |
|---|---|
| 🎮 **ゲーム音とボイスチャットの音量が合わない** | Discord などの通話アプリだけ音量を調整できます。ゲームと通話に別々の出力デバイスを選ぶこともできます。 |
| 🎵 **ゲーム中に音楽や動画を別のスピーカーで流したい** | 音楽はスピーカー、ゲームはヘッドセットに割り当てます。操作対象のアプリは、通知領域のアイコン上でホイールを回すと音量を、Alt キーを押しながら回すと出力先を変更できます。 |
| ⚡ **ゲームを起動するたびに出力先を変えている** | ゲームの起動時にヘッドセットに切り替え、音量を 40% に設定して通話アプリを起動するルールを作ります。ゲームの終了時は別のルールでスピーカーに戻します。 |
| 🎙️ **席を外すときにマイクを切りたい** | 既定のショートカットキー Ctrl+Shift+N を押すと、すべてのマイクをミュートできます。もう一度押すと解除されます。ミュート中の画面表示（OSD）を有効にしておけば、その間は画面上で状態を確認できます。 |
| 📹 **OBS でゲーム配信や解説動画の収録をしたい** | 録音したいアプリを専用の出力デバイスや仮想オーディオデバイスに割り当てます。OBS でその出力を取り込み、通話や通知音は別の出力に分けます。 |
| 📱 **PC でスマートフォンの音声を再生したり、アプリを操作したい** | アプリをインストールしなくても、ADB で Full と直接つなげば、音声の取り込み、ファイル転送、独立した仮想ディスプレイでのマウスやゲームパッド操作が行えます。任意の SonicRoute Android アプリで LAN ペア設定を行うこともでき、Android アプリ単体でスマートフォン側のアプリごとの出力デバイスも設定できます。 |

### ⚡ コマンドラインから自動化ルールを実行

`sr` は、起動中の SonicRoute に名前付きパイプ経由でルールの実行を指示するコマンドです。SonicRoute が起動していない場合はエラーを返します。初めて使うときは、SonicRoute を一度起動してからターミナルを開き直してください。スクリプトや AutoHotkey、Stream Deck からも呼び出せます。詳しくは [よくある質問](https://github.com/kunkunkunQoQ/SonicRoute/wiki/06-%E5%B8%B8%E8%A7%81%E9%97%AE%E9%A2%98) をご覧ください。

```powershell
# 起動中の SonicRoute で自動化ルールを実行
sr "ルール名または ID"
```

## ❓ よくある質問

**SonicRoute を終了しても、アプリの出力先や音量は変わりませんか？**

アプリの主な再生先と録音デバイスの設定、および現在のオーディオセッションの音量は Windows に保持されます。複数のデバイスでの同時再生、ショートカットキー、通知領域での操作、自動化、スマートフォンとの音声転送、画面ミラーリング、クリップボードの同期を使うには、SonicRoute を起動したままにしてください。

**各エディションにはどのランタイムが必要ですか？**

Full と Lite の EXE には .NET 10 Native AOT のランタイムが含まれています。PC のアーキテクチャに合った版を選んでください。Microsoft Store 版はストアから入手・更新できます。

**SonicRoute は常駐中も CPU を使い続けますか？**

Windows 版 v2.02 の実測では、タスクトレイでの待機中に CPU 使用率は約 0%でした。クイックパネル表示中のメモリ使用量は Full が約 24 MB、Lite が約 21 MB でした。デジタルループバック実測では、Windows の出力先への音声転送は約 47–50 ミリ秒でした（スピーカーや Bluetooth の音響遅延は除く）。 [測定結果の詳細](docs/performance/README.md)

**Android 端末から PC に送る音声の遅延はどこで調整できますか？**

Full で ADB 接続を選び、対象の端末の設定を開きます。音声の遅延モードは「バランス」が既定です。遅れを抑えたいときは「超低遅延」、音が途切れるときは「安定優先」をお試しください。既定では Opus を使用します。非圧縮で転送したい場合は Raw PCM を選びます。設定は次回の音声転送から反映されます。

## 🆕 v2.20 の主な変更点

**Beta 先行版 · ネイティブプラグイン基盤、自動化の拡張、Android 1.4 連携**。Full と Lite にネイティブプラグインホスト（宣言型 JSON・プロセス/スクリプト・ネイティブ DSP・ハイブリッドの 4 ランタイム、一括インポート、ディレクトリホットリロード、セーフモード、カスタマイズ可能なサイドバー）を追加し、自動化を 9 トリガー・42 アクションへ拡張しました。さらにメインウィンドウ位置の記憶、25 秒アイドル時の描画リソース解放、手動は Stable+Beta・バックグラウンドは Stable のみの更新確認に対応。Full では Windows Link のドライブ共有、PC 全体の音声のスマートフォン送信、Android 1.4 先行連携（ホットスポット検出、共有バナーと認可再利用期間、画面全体のリモート操作、適応型映像、任意の前景クリップボード）、Xiaomi/BoringSSL の ADB ペア設定修正を含みます。詳しくは[バージョン履歴](https://github.com/kunkunkunQoQ/SonicRoute/wiki/09-%E7%89%88%E6%9C%AC%E5%8E%86%E5%8F%B2)をご覧ください。

<details>
<summary>v2.10</summary>

**音声グループ、音量リンク、マルチ出力同期ウィンドウ**。Full と Lite では複数のアプリを 1 つのグループにまとめて出力・入力・音量・ミュートを一括設定でき、`Ctrl` を押しながらクリックすると出力音量を連動でき、マルチ出力同期ウィンドウも 0～80 ms で調整できます。グループ向けの自動化アクションと既定でオフの最近の実行履歴を追加し、Full は Windows Link の任意のインターネットリレー、Android 1.3 の動的マルチアプリキャプチャ、投影認可の再利用に対応します。詳しくは[バージョン履歴](https://github.com/kunkunkunQoQ/SonicRoute/wiki/09-%E7%89%88%E6%9C%AC%E5%8E%86%E5%8F%B2)をご覧ください。

</details>

## 📚 ドキュメント

詳細な Wiki は現在、簡体字中国語で公開されています。

| トピック | ガイド |
|---|---|
| インストール、パネル、日常の操作 | [ユーザーガイド（簡体字中国語）](https://github.com/kunkunkunQoQ/SonicRoute/wiki/01-%E4%BD%BF%E7%94%A8%E6%8C%87%E5%8D%97) · [機能](https://github.com/kunkunkunQoQ/SonicRoute/wiki/02-%E5%8A%9F%E8%83%BD%E7%89%B9%E6%80%A7) · [デバイス連携ガイド（簡体字中国語）](https://github.com/kunkunkunQoQ/SonicRoute/wiki/10-%E8%AE%BE%E5%A4%87%E4%BA%92%E8%81%94) · [プラグイン（簡体字中国語）](https://github.com/kunkunkunQoQ/SonicRoute/wiki/11-%E6%8F%92%E4%BB%B6%E7%B3%BB%E7%BB%9F) |
| 既定のキー、割り当て、操作対象 | [ショートカットキー](https://github.com/kunkunkunQoQ/SonicRoute/wiki/03-%E5%BF%AB%E6%8D%B7%E9%94%AE) |
| トリガー、アクション、スクリプト連携 | [自動化](https://github.com/kunkunkunQoQ/SonicRoute/wiki/04-%E8%87%AA%E5%8A%A8%E5%8C%96%E8%A7%84%E5%88%99) · [コマンドライン](https://github.com/kunkunkunQoQ/SonicRoute/wiki/05-%E5%91%BD%E4%BB%A4%E8%A1%8C%E6%89%A7%E8%A1%8C%E8%A7%84%E5%88%99) |
| インストールとトラブルシューティング | [よくある質問](https://github.com/kunkunkunQoQ/SonicRoute/wiki/06-%E5%B8%B8%E8%A7%81%E9%97%AE%E9%A2%98) |
| ソース、ビルド、リリース | [技術解説](https://github.com/kunkunkunQoQ/SonicRoute/wiki/07-%E6%8A%80%E6%9C%AF%E5%AE%9E%E7%8E%B0) · [Native AOT](Native/Product/README.md) · [リリース情報](https://github.com/kunkunkunQoQ/SonicRoute/wiki/08-%E7%89%88%E6%9C%AC%E7%9B%B8%E5%85%B3) · [バージョン履歴](https://github.com/kunkunkunQoQ/SonicRoute/wiki/09-%E7%89%88%E6%9C%AC%E5%8E%86%E5%8F%B2) |

> [!TIP]
> **AI アシスタント向けの技術資料**：Cursor、Copilot、ChatGPT、Claude などで設定の確認やトラブルの調査、スクリプトの作成を行うときは、[README.ai.md](README.ai.md) を参照してください。実装の概要と問題の切り分け方を、AI が参照しやすい形式でまとめています。

## 📌 ロードマップ

- **使用体験とインタラクション。** 全体的な使い心地を見直し、操作感やインタラクションを改善して、日常的により快適でスムーズに使えるようにする予定です。
- **開発ペースのお知らせ（2026-12-06）。** 学業および試験のため、当面の更新を一時的に緩やかにしており、2027 年 1 月中旬ごろの再開を予定しています。メンテナンスは継続し、今後の更新頻度は時間と余力に応じて調整します（詳細は [GitHub Issues (#14)](https://github.com/kunkunkunQoQ/SonicRoute/issues/14)）。

[アイデアの共有・問題の報告](https://github.com/kunkunkunQoQ/SonicRoute/issues/new/choose) · [ディスカッション](https://github.com/kunkunkunQoQ/SonicRoute/discussions)。

## 💖 SonicRoute を応援する

Windows 版も Android 版も、SonicRoute は無料のオープンソースソフトウェアです。サウンド設定を開く手間が減ったら、[Afdian](https://afdian.com/a/koukou021) で開発者にコーヒーを一杯おごる形で応援できます。

GitHub でスターを付けたり、友人に紹介したりするのも応援になります。不具合は [Windows](https://github.com/kunkunkunQoQ/SonicRoute/issues) 版または [Android](https://github.com/kunkunkunQoQ/SonicRoute-App/issues) 版の Issues に、機種名と再現手順を添えてお知らせください。

## 📜 ライセンス

- **GPL-3.0 オープンソース**：SonicRoute は GNU General Public License 第 3 版のみ（GPL-3.0-only）で提供されます。[LICENSE](LICENSE) を参照してください。GPL の条件に従う商用利用、販売、有償配布が可能です。
- **再配布**：必要な著作権表示とライセンス表記を保持し、変更を明記し、対象となる改変作品を GPL 第 3 版で配布してください。対象のバイナリを配布する場合は GPL 第 6 条に従い完全な対応ソースを提供してください。詳細は [LICENSE](LICENSE) を参照してください。
- **適用範囲と従来の許諾**：2026-11-17 の GPL 移行から、著作権者が許諾できる範囲で、本リビジョンの対象プロジェクト全体（以前のコードを含む）を GPL-3.0-only で提供します。既存の MIT および旧独自ライセンスによる許諾は有効で、既存タグや公開済みバイナリの表示は変更しません。第三者コンポーネントは元のライセンスを保持します（[サードパーティ製コンポーネントのライセンス](packaging/AndroidLab/THIRD-PARTY-NOTICES.md)）。

---

<a href="EASTER_EGGS.md" title="昨日と明日のイースターエッグ"><img src="docs/images/mascot-cozy-knit.png" width="56" align="right" alt="マスコットの隠しページを開く"></a>

SonicRoute をご利用いただきありがとうございます。 [ガイドを読む（簡体字中国語）](https://github.com/kunkunkunQoQ/SonicRoute/wiki) · [ディスカッション](https://github.com/kunkunkunQoQ/SonicRoute/discussions) · [問題を報告](https://github.com/kunkunkunQoQ/SonicRoute/issues)。

**作者：[Bilibili](https://b23.tv/TDqSAKM) | [Afdian](https://afdian.com/a/koukou021) | [GitHub](https://github.com/kunkunkunQoQ)**

<div align="right"><sub><a href="https://github.com/kunkunkunQoQ/SonicRoute/wiki/AI">🤖 AI アシスタント向け資料</a></sub></div>
