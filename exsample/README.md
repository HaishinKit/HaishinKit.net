# HaishinKit

.NET 10 と Avalonia 12 の共通アプリです。`HaishinKit.net` リポジトリのルートで起動します。

| OS | 起動 | 録画 |
| --- | --- | --- |
| Windows | `dotnet run -c Release --project exsample` | MP4（H.264、音声を含める場合は AAC） |
| macOS | `bash exsample/run-macos.sh` | MP4（H.264、音声を含める場合は AAC） |
| Linux / WSLg | [依存ライブラリ](#linux-setup)を用意し `bash exsample/run.sh` | MPEG-TS（H.264 / Opus、音声オフの場合は無音） |

## 🍎 macOS の配信・受信

macOS 27.2 以降の Apple Silicon、.NET 10 SDK、Xcode 27.2 以降（macOS SDK 27）、libopus、libvpx、libaom、CMake、libsrt、OpenSSL が必要です。リポジトリのルートで起動します。

```sh
brew install opus pkg-config libvpx aom cmake srt openssl@3
bash exsample/run-macos.sh
```

既存の「配信」画面で URL を入力し、「配信開始」「配信停止」を操作します。macOS の既定は
H.264 と AAC-LC です。H.264・HEVC の映像は VideoToolbox、AAC 音声は AVAudioConverter で変換し、
ライブラリーの既存 RTMP 送信を使います。FFmpeg は送信には不要です。

localhost で試す場合は、別のターミナルで `mediamtx exsample/mediamtx.yml` を起動し、
配信先を `rtmp://127.0.0.1:21935/live/debug` にします。「詳細」で音声コーデックを変更できます。

H.264・HEVC は VideoToolbox、VP8・VP9・AV1 はソフトウェアで配信・受信できます。
AAC-LC のデコードにも対応し、既定の H.264/AAC でローカル送受信できます。

既存の入力選択からカメラ・マイク・ディスプレイ・ウィンドウを選び、音声モニターと
受信音声をスピーカーへ出力できます。カメラ・マイク・画面収録の許可は macOS が管理します。
起動スクリプトは権限説明付きの `exsample/build/macos/HaishinKit.app` を作成します。
初回は固定版 libdatachannel をダウンロードしてビルドします。
録画は H.264/AAC の MP4 です。音声オフでは映像トラックのみを保存します。[録画APIと検証](../docs/macos-mp4.md)を参照してください。SRT と WHIP/WHEP のネイティブ依存も用意します。

[macOS のビルド・権限・検証範囲](../docs/macos-platform.md)を参照してください。

## 最初の動作確認

1. 「配信」でカラーバーとステレオのテスト音を確認します。機器は選択時に開きます。音声モニターにはヘッドホンを使ってください。
2. 「録画開始」から数秒後に「録画停止」を押します。「保存先」でユーザーのローカルデータフォルダー内の `HaishinKit/Recordings` を開けます。録画中に終了してもファイルを確定します。
3. 「配信」の「ローカルで送受信」を押します。先頭の配信先のコーデックと画質を使い、この端末内のみに送信します。自動で「視聴」に切り替わり、ミュートで再生します。「送受信を停止」で終了すると、元の配信先 URL と視聴設定に戻ります。
4. MediaMTX を使う場合は待ち受けを停止し、「設定」でプロトコルを選んで「配信と視聴に適用」を押します。配信を開始し、「視聴」で「URL から視聴」を使います。外部 RTMP サーバーへの配信は RTMPS を使います。画面共有時に URL 内の配信キーが映らないように注意してください。

配信・視聴・録画は画面を切り替えても継続します。ローカルテストは配信・視聴の停止中に開始できます。ポート 1935 が使用中なら、「視聴」で「RTMP ローカル待ち受け」を選び、別の受信ポートを指定してから「配信」に戻ります。

送信と受信を別々に試すには、「視聴」で待ち受けを開始し、「配信」で同じポートに送信します。ローカルテスト中に「配信停止」で送信だけを止めた場合も、受信側は次の接続を待ちます。

## 構成

アプリアイコンは [HaishinKit.swift の macOS サンプル](https://github.com/HaishinKit/HaishinKit.swift/blob/f09220b7b37491adffe8c9d570be711eaf90df70/Examples/macOS/Assets.xcassets/AppIcon.appiconset/AppIcon.png) を使用しています。[ライセンス](Assets/HaishinKit.swift.LICENSE.txt)

画面内のアイコンには [Material.Icons.Avalonia](https://www.nuget.org/packages/Material.Icons.Avalonia/3.0.2) を使用しています。[ライセンス](Assets/Material.Icons.LICENSE.txt) はアプリの「ライセンス」でも確認できます。

`StudioViewModel` がプレビューと録画、`SceneViewModel` が入力と編集、`OutputViewModel` が各配信、
`PlaybackViewModel` が視聴、`SettingsViewModel` が設定と診断を担当します。
ビューはコンパイル済みバインディングを使い、ファイル選択、ポインター操作、映像表示を扱います。

[PlaybackReceiver](Viewing/PlaybackReceiver.cs) は 3 OS とも `StreamSessionFactory` を使います。
RTMP（S）・SRT（待ち受け URL を含む）・WHEP は `CreatePlaybackSession`、ローカル RTMP 待ち受けは `CreateRtmpListenerSession` で開始します。
NVDEC の優先設定は視聴セッションごとの `VideoCodecRegistry` に登録し、他の接続には影響しません。

## macOS 版からの移植計画と対応状況

移植元は [HaishinKit.swift の macOS サンプル](https://github.com/HaishinKit/HaishinKit.swift/tree/f09220b7b37491adffe8c9d570be711eaf90df70/Examples/macOS) です。配信元と受信結果を同じプロセスで比較できるように、各画面と接続の寿命を分けています。

| 段階 | 対応状況 | 確認方法 |
| --- | --- | --- |
| 1. 画面とプレビュー | 実装済み | 視聴、配信、設定、ログ、コーデック、ライセンスを切り替えます。配信と視聴は別窓表示もできます。 |
| 2. 入力と編集 | 一部実装 | カメラ・マイクを各1台選択できます。シーンにテキスト、画像、映像、テスト信号を追加し、ドラッグ移動、右下でリサイズ、数値編集、重ね順変更ができます。選択枠は出力に入りません。 |
| 3. 配信と録画 | 実装済みの範囲は SDR | 「配信先」欄の「＋ 追加」で独立した出力を追加します。各行で映像コーデック、映像ビットレート、「詳細」からサイズ・fps・音声ビットレートを指定できます。「すべて停止」は録画や視聴を止めません。 |
| 4. 視聴と検査 | 実装済み | RTMP(S)、SRT、WHEP の再生、受信量・速度の表示、SRT 待ち受け、MediaMTX プリセット、ログ、コーデック初期化、テーマ切替に対応します。 |
| 5. 入力の拡張 | 今後 | Windows の画面・ウィンドウ選択、複数の実機トラック、複雑なシーンの相互運用を追加し、デバイスの抜き差しを実機確認します。 |
| 6. 高度な検証 | 今後 | HDR、ハードウェア・低遅延制御、画質測定、MCP 制御、英語 UI を個別に検証して追加します。 |

「設定」の値はプレビューを停止し、再度開始した時点で反映されます。再起動時に設定は初期化されます。シーンは選択中の1件を保存します。読込は左上基準の平坦なレイヤー、映像トラック 0 が対象です。入れ子や権利情報付きのシーンは取り込めません。入力デバイスの選択内容は保存しません。

カメラ映像は縦横比を保って枠内に収める `resizeAspect` に対応しています。切り抜きや引き伸ばしを指定したシーンは読み込めません。

## 🎛️ 配信コーデック

「コーデック」を開くと、現在の設定で `CodecCapabilities.ProbeVideoProviders` と `ProbeAudioProviders` を実行します。映像と音声の表で、プロバイダー・形式・区分ごとにエンコードとデコードの初期化結果を確認できます。「自動」は実行時に経路が選ばれ、「—」はそのプロバイダーで検査しない方向を示します。

全 OS の「配信」で H.264・HEVC・AV1・VP8・VP9 と AAC-LC・Opus を選べます。
映像を変更しても音声の選択は保持します。対応するネイティブライブラリーと配信先が必要です。
付属サンプルの配信には全 OS で `MediaMixerOutput.StartPublishing` を使います。配信先ごとの `StreamSession` を閉じてもプレビューは継続します。WHIP は H.264 / Opus、SRT は H.264 または HEVC と AAC-LC または Opus の組み合わせです。
AV1・VP8・VP9 と Opus の RTMP 配信には Enhanced RTMP 対応の受信側が必要です。
録画形式は配信コーデックの選択とは独立しています。
[ProgramMixer](Publishing/ProgramMixer.cs) は 3 OS とも [QueuedMediaRecording](../docs/queued-media-recording.md) へ合成済みの映像と音声を渡します。Windows と macOS は `NativeMp4` を使います。Linux は AAC エンコーダーを追加せずに録画できるよう、Opus 音声の `MpegTransportStream` を使います。

## Windows の追加ライブラリ

Windows x64 の RTMP（S）視聴と RTMP 待ち受けでは「NVDEC を優先」または `--nvdec` で H.264・HEVC・AV1 の 8 ビット SDR 4:2:0 映像に NVDEC を優先できます。[Windows 用 NVIDIA ブリッジ](../docs/sdk-guide.md#nvidia-on-windows-x64) の `hkvideo_hw.dll` を実行ファイルの隣に配置してください。初期化の事前確認で利用できない場合は標準デコーダーを使用します。`--smoke --nvdec --av1` は AV1 の配信と NVDEC による視聴を確認します。

RTMP の H.264 / AAC と MP4 録画には Windows Media Foundation を使います。SRT には `srt.dll`、WHIP / WHEP には `datachannel.dll` と `libopus.dll` が必要です。対応するアーキテクチャの DLL とその依存ファイルを実行ファイルの隣に置きます。WHIP 配信は H.264 / Opus、SRT で Opus を使う場合にも `libopus.dll` が必要です。AV1 配信には Enhanced RTMP 対応サーバーと `hkaom.dll` が必要です。「コーデック」の確認はローカルの初期化結果であり、接続先での対応を保証しません。

VP8 / VP9 の Enhanced RTMP 配信や WHEP 視聴には `hkvpx.dll` と `libvpx.dll` も必要です。RTMP(S) と SRT の視聴では、映像と音声が両方そろうまで再生が始まりません。受信待ちが続くときは配信元のトラック構成を確認してください。

## Linux の追加ライブラリ

SRT は libsrt、WHIP / WHEP は libdatachannel と libopus、AAC は libfdk-aac2 が必要です。WHEP の VP8 / VP9 は libvpx と `libhkvpx.so` も必要です。[Linux の手順](#optional-linux-modules)に追加ビルド方法を記載しています。

## 回帰テスト

対話可能なデスクトップで実行します。実機のカメラとマイクは開きません。画像と録画は一時ディレクトリに残ります。

| 検証内容 | Windows | Linux |
| --- | --- | --- |
| シーン操作、録画、ローカル送受信（TCP 21936） | `dotnet run -c Release --project exsample -- --studio-smoke` | `bash exsample/run.sh --studio-smoke` |
| ローカル RTMP 送受信（TCP 19358） | `dotnet run -c Release --project exsample -- --smoke` | `bash exsample/run.sh --smoke` |

2 系統の RTMP 配信と視聴には別のターミナルで `mediamtx exsample/mediamtx.yml` を起動し、
`--studio-smoke` の後に `--loopback` を追加します。3 OS ともネイティブライブラリーを用意して
`--native` も追加すると、WHIP / WHEP と SRT の待ち受け・途中参加も検証します。
WHEP はセッション専用の `VideoCodecRegistry` を経由して H.264 映像をデコードすることも確認します。
macOS では `bash exsample/run-macos.sh --studio-smoke --loopback --native` を使います。
MediaMTX で MoQ が標準で有効な場合は、起動時に環境変数 `MTX_MOQ=no` を設定してテスト用の RTMP・WebRTC・SRT だけを起動します。

## Linux setup

Install the .NET 10 SDK and these dependencies on Ubuntu 24.04.

```sh
sudo apt install build-essential linux-libc-dev cmake pkg-config libopenh264-dev libopus-dev \
  libx11-6 libxrandr2 libxi6 libice6 libsm6 libfontconfig1 libpulse0 fonts-noto-cjk
```

From the repository root, run the following command. The script builds the portable SDK and the V4L2 and OpenH264 bridges for real-time NV12 encoding. The sample does not require GStreamer or FFmpeg. The desktop build restores Avalonia from NuGet.

```sh
bash exsample/run.sh
```

## Optional Linux modules

For VP8/VP9 publishing or WHEP playback, install `libvpx-dev` in addition to
libdatachannel and libopus. The launcher builds the VPX bridge automatically when the development package is available. For a separate build:

```sh
cmake -S Codecs/Vpx/native -B exsample/build/codecs/vpx -DCMAKE_BUILD_TYPE=Release
cmake --build exsample/build/codecs/vpx --parallel
LD_LIBRARY_PATH="$PWD/exsample/build/codecs/vpx${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}" bash exsample/run.sh
```

Install `libaom-dev` for AV1 and `libde265-dev` for HEVC playback. HEVC publishing requires a supported GPU and its native bridge. Install
`libportal-dev libpipewire-0.3-dev libxcb1-dev` for screen capture. The launch script
builds each module when its development packages are available. For local tests
add `--hevc` or `--av1` to `--smoke`. H.264 remains the default.

For HEVC publishing, the script builds NVENC when the detected `ffnvcodec` 12.1+
directory contains `nvEncodeAPI.h`. Set `NVENC_INCLUDE_DIR` to a separate
Video Codec SDK 12.1+ Interface directory if needed. For VA-API or Vulkan Video,
build [the corresponding bridge](../docs/linux-media.md#hardware-encoding)
and add its directory to `LD_LIBRARY_PATH` before launching the sample.

Select **NVDEC** before starting playback to prefer hardware decoding. The resolution label shows the decoder used for the displayed RTMP frame. The launch script automatically builds the hardware module when pkg-config detects `ffnvcodec` 12.1 or later. To require NVDEC during a loopback test, run the following command with the standalone nv-codec-headers directory. Add `--hevc` or `--av1` to change the test stream.

```sh
NVDEC_INCLUDE_DIR=/path/to/include/ffnvcodec bash exsample/run.sh --smoke --nvdec
```

Select a desktop source under **映像入力** to send the screen while publishing.
X11 shares the entire root window. Wayland asks you to select a monitor or window
in the system portal. WSLg may lack a ScreenCast portal backend.
See [Linux media modules](../docs/linux-media.md) for runtime requirements.

## 🧪 Local RTMP tests

Use **配信 → ローカルで送受信** to send the current scene to a listener on this computer.
The receiver starts before the publisher. The test keeps the first destination's settings and
temporarily displays the loopback URL. **視聴** opens automatically with playback muted.
Use **送受信を停止** to stop both sides, or **配信停止** on the first output to keep listening.
Set a different port under **視聴 → RTMP ローカル待ち受け** before starting if 1935 is in use.

The legacy `--monitor` option opens **視聴** with the RTMP listener mode selected. It does
not connect or publish on launch. Codec options select the first output in **配信**.
The default is H.264 with AAC-LC on macOS and Windows or Opus on Linux.

### Devices

Install `libpipewire-0.3-dev` (0.3.64 or newer) for PipeWire capture and playback on a Linux desktop. When PipeWire reports no endpoints, the SDK uses PulseAudio via `libpulse0`, including the WSLg server. A camera must be visible inside Linux as an accessible `/dev/videoN` node supporting single-planar MMAP with NV12, YUYV, UYVY or baseline MJPEG. Install `libjpeg-dev` before building for MJPEG. A Windows camera may be absent inside WSL.

- **配信** starts with a test pattern and stereo tone. Choose **映像入力** and **音声入力** to use a camera, desktop or microphone.
- In **視聴**, select **音声出力** on macOS or Linux. The refresh button rescans devices. Windows uses the default output.
- Clear **ミュート** to hear playback. Use headphones when testing microphone loopback.
- **受信状況** shows throughput, decoded video frames, audio units and the audio level. The preview is for diagnostics and does not measure latency.

### Tests

Run `bash exsample/run.sh --smoke` on a graphical session to test local publishing, decoded pixels and audio recovery after an approximately 100 ms gap and a three-second playback stall on port 19358. It saves the UI to a temporary directory (the screenshot path is printed) and exits. Use `--hevc`, `--av1`, `--vp8` or `--vp9` for video, and `--aac` or `--opus` for audio.
For example, `bash exsample/run-macos.sh --smoke --vp9 --opus` exercises the VP9/Opus path.
The test checks the bound codec selectors, occupied ports, decoded video and audio, independent stops, cancellation and restoration of the previous settings.
