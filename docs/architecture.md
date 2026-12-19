# 内部構成と実機との差分

system パーティションは変更していません。実機との差分はすべてカーネルと ramdisk 側にあり、
system 内のファイルを置き換える必要がある箇所は、起動時の bind マウントで対応しています。

## カーネル (kernel/emu/)

- 構成は、実機用の MSM 専用 defconfig ではなく、同一ソースツリーの汎用 arm64 defconfig に
  `android-base` / `android-recommended` と `emu.config` を重ねたものです。MSM 固有ドライバは
  含みません。
- 追加ドライバ: `emufb` (画面)、`virtio_input` (タッチ / キー)、`emusnd` (音声)、
  `emuhwsim` + `emuwlan` (Wi-Fi)、`emubt` (Bluetooth)。
- `mac80211_hwsim` を 2 か所だけ変更して使用します (起動時に無線機を作らない / スキャン結果の
  時刻を Android が期待する形式にする)。
- `virtio_blk` のパーティション上限を 15 から 63 に拡張しています (実機 eMMC は 55 パーティション)。
- `emu_selinux_permissive` ブートパラメータで SELinux を permissive に固定します。実機用ポリシーが
  エミュレータ用のデバイスやマウントを許可していないためです。

## ramdisk (ramdisk_overlay/)

- `fstab.qcom`: system の dm-verity と userdata の強制暗号化を解除します。
- `default.prop`: `ro.debuggable=1`、HAL の default 実装への固定、dex2oat のウォッチドッグ無効化。
- `init.emu.rc` / `emu_fixup.sh`:
  - MSM8953 実機が必要とする HAL (`hwcomposer`、`sensors`、`gatekeeper`) を無効化します。
  - Adreno 用の EGL をソフトウェア GL に差し替えます。
  - TrustZone / DSP が無いと再起動を繰り返す Qualcomm デーモンを停止します。
  - logcat を仮想コンソール経由でホストの `work/logcat.log` へ出力します。

## 音声

`emusnd` は S16LE / 48 kHz / ステレオ固定の ALSA カードです。再生データはホストへ中継され、
`VClovaDesk.exe --audio-bridge` (`scripts\run.ps1` が起動) が Windows の既定の再生デバイスで鳴らします。`-Mic` を付けると逆向きに
PC のマイクを取り込みます。Android 側は AOSP の USB オーディオ HAL (tinyalsa) を primary HAL として
bind マウントします。

## Wi-Fi

`mac80211_hwsim` でカーネル内に仮想の無線機を 2 台作ります。スキャン、認証、アソシエーション、
WPA2 の 4 ウェイハンドシェイクと暗号化まで本物と同じ手順で動作します。

- AP 側 (`emuap0`): system 同梱の `wpa_supplicant` を AP モードで動かし、受信フレームを QEMU の
  NAT (10.0.3.0/24) 経由で PC へ中継します。
- 局側 (`wlan0`): Android が Wi-Fi を ON にして `wlan.ko` を insmod したときに現れます。

SSID とパスワードは `run.ps1 -ApSsid` / `-ApPassword`、または管理 GUI の「AP 設定」で指定します。

## Bluetooth

- `emubt.c` が実機の HCI 経路 (`/dev/smd3`、`/dev/smd2`) を提供し、HCI を PC 上の netsimd
  (RootCanal 内蔵) へ TCP で中継します。
- 同じ netsimd につないだ機器どうしが BLE / Classic で相互に見えます。他の仮想機器は
  `127.0.0.1:6402` に H4 over TCP で接続します。
- `ro.kernel.qemu` が文字列 "1" のとき Android は Bluetooth サービスを起動しないため、数値としては
  1 でありつつ文字列比較を回避する `qemu=01` をカーネルコマンドラインに渡しています。

## 初期設定の完走 (ダミーサーバ)

Clova Desk の初期設定は、スマートフォンアプリが BLE で Wi-Fi 情報と認可コードを渡し、デバイスが
認可サーバからトークンを取得する流れです。既定では本物の NAVER CLOVA のサーバ (韓国) と通信します。
サーバに頼らずに初期設定を完走させるため、同じ形で応答するダミーサーバ (`VClovaDesk.exe --server`、
HTTPS、`10.0.3.2:8443`) も同梱しています。既定では使いません。設定の「起動時にダミーサーバ」を
ON にすると、起動時にダミーサーバを動かし、Desk の認可 / CIC の接続先もダミーサーバに向けます
(`scripts\run.ps1 -DummyServerUrl https://10.0.3.2:8443/`)。

- 認可: 任意の認可コードでアクセストークンを発行します。
- CIC (会話サーバ): `/ping`、`/v1/capabilities`、`/v1/events` は 204、`/v1/directives` は
  開いたままのストリームで応答します。音声認識・会話の応答は実装していません。
- TLS: 初回セットアップ (`src/manager/setup.cs` の `Certs`) が専用の CA とサーバ証明書を作成し、CA を起動時に端末の信頼ストアへ
  overlayfs で重ねます。system パーティションは無改造のままです。

## ホスト側のポート (すべて 127.0.0.1)

| ポート | 用途 |
|---|---|
| 4556 | シリアル (root シェル) |
| 4557 | QMP (QEMU 制御) |
| 4558 / 4559 | 音声 (再生 / マイク) |
| 5555 | adb |
| 6402 | netsimd の HCI (H4 over TCP) |
| 7681 | netsimd の HTTP API |
| 8443 | ダミーの認可 / CIC サーバ |
| 9443 / 9080 | MITM プロキシ (TLS / HTTP) |
| 27042 | frida-server |

## VClovaDesk.exe (src/manager/)

WPF (C# + XAML) 実装です。`scripts\build.ps1` が Windows 標準の C# コンパイラで 1 つの exe に
まとめます。引数なしで管理画面 (必要なものが無ければ先に初回セットアップ)、引数ありで
コマンド (`--setup`、`--fetch`、`--audio-bridge` など。`app.cs` の先頭を参照) として動きます。端末の画面を埋め込み表示し、起動・停止・
再起動、Wi-Fi / Bluetooth の操作、シリアルシェル、ログ表示、通信傍受、初期設定の実行を行います。

- `core.cs`: QMP・シリアル・ログファイル経由の QEMU とのやり取り
- `phone.cs`: スマホ役の BLE セントラル
- `clovasetup.cs`: 初期設定の手順 (Curve25519、セッション暗号、各特性のやり取り)
- `server.cs`: ダミーの認可 / CIC サーバ
- `mitm.cs`: 透過型 MITM プロキシ (HTTP/1.1)
- `schannel.cs`: Schannel を直接使う TLS (ALPN 対応。.NET Framework の SslStream は ALPN に非対応)
- `h2.cs`: HTTP/2 のフレーム中継と HPACK の解読 (MITM の記録用)
- `ui.cs` / `ui_panels.cs` / `ui_log.cs`: 画面と操作
- `setup.cs`: 初回セットアップ (boot.img の展開、ramdisk、GPT ディスク、ext4、証明書)
- `fetch.cs`: サードパーティ製ソフトウェアの取得 (版とハッシュ値を固定)
- `audio.cs`: 音声ブリッジと、SDL 表示時の起動補助 (`--qemu-kick`)
- `setupwin.cs`: 初回セットアップの画面
- `app.cs`: exe の入口とコマンド
