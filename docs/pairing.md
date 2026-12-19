# 実物の CLOVA アプリによるペアリング (Android Emulator 連携)

`scripts\clovaphone.ps1` は、Android Emulator の仮想スマートフォン (AVD) を Clova Desk と同じ netsimd に
つなぎ、本物の NAVER CLOVA アプリ (`com.naver.nozzle`) を無改造で導入して、実機と同じ手順で
Clova Desk の初期設定を進めます。

初期設定は BLE と Classic Bluetooth を使うスマートフォンアプリとの連携で進む方式です。本リポジトリ
同梱のダミーサーバ (`VClovaDesk.exe --server`) を併用します。ダミーサーバは既定では起動しません。

## 前提

- ダミーサーバが起動していること。管理画面の「セットアップ」で「ダミーサーバを起動」を押します。
  毎回起動しておく場合は、設定の「起動時にダミーサーバ」を ON にします。起動していないと、Desk が
  トークンを受け取れずにペアリングが失敗します (`-Pair` は警告を表示します)。
- Clova Desk が起動していること (Bluetooth は netsim、Wi-Fi は ON)。
- Android SDK (emulator, platform-tools)、システムイメージ、`.xapk` が配置済みであること
  ([setup.md](setup.md) の「ペアリング検証に必要なもの」)。システムイメージは初回セットアップで
  「スマートフォン」を選ぶと取得します。

## 手順

1. Clova Desk を起動し、設定画面が出る状態にします。
2. 仮想スマートフォンを起動し、Desk をペアリング待ちにします。

   ```powershell
   .\scripts\clovaphone.ps1 -Pair
   ```

   初回はシステムイメージの起動とアプリの導入を行います。`-Pair` は Desk をペアリング待ち
   (初期設定画面) に切り替えます。再起動は伴いません。設定済みの Desk は設定し直しになります。

3. 仮想スマートフォンの画面で NAVER アカウントにログインします。
4. アプリの機器追加で `CLOVA-DESK-xxx` を選択します。
5. Bluetooth のペアリング要求で「ペアリング」を選びます (連絡先へのアクセスは不要)。
6. 接続する Wi-Fi (現在の仮想 AP) を選び、パスワードを入力します。
7. 規約への同意を求められた場合は、内容を確認のうえ同意します。
8. 「DESK 연결 끝!」(接続完了) まで進むと、Desk はホーム画面に戻ります。

停止は `-Stop`、ログイン情報ごと消去して始める場合は `-Wipe` を指定します。ログは
`work/phone.log` に出力されます。

## 仕組み

- アプリは Desk に Classic Bluetooth (SPP) で接続します。新しい Android は Desk の BLE 広告
  (ランダムアドレス) を別の両対応機器とみなし、そのアドレスへ SPP で接続して失敗します。
  これを避けるため、`kernel/emu/emubt.c` が広告のアドレス種別を公開アドレスに書き換え、
  BLE と Classic を 1 台の機器として見せます。
- 設定ウィザードは `clovasetup://launch_app?status=0` で開いたときにのみペアリング待ちになります。
  `-Pair` はこの呼び出しを行います。
- アプリは、Desk が BLE で知らせる client_id の名義で本物の NAVER 認可サーバから認可コードを取得
  します。そのため `-Pair` は、ダミーサーバ用の仮の client_id を Desk 本来の値に置き換えます。
  認可コードを受け取った Desk の接続先はダミーサーバのままのため、NAVER 側に機器は登録されません。
- Desk に同名の Wi-Fi が保存済みだと設定処理が失敗するため、`-Pair` は現在の AP を保存済みから
  先に削除します。

## 注意

- ホーム画面に遷移する直前、真っ黒な起動用画面が前面に残り、固まったように見える場合があります。
  `am start -n ai.clova.display.app/.views.CDCActivity` で復帰します。
- アプリの機器一覧に Desk は現れない想定です (接続先がダミーサーバのため)。

## アプリの解析について

ペアリングの手順は、設定ウィザード (`ai.clova.app.friendssetupwizard`) と認可処理
(`ai.clova.cdk.service`) の逆コンパイル結果から確定しています。`.xapk` 内の APK を調べる場合は、
jadx を `work/jadx` に展開し、次を実行します。

```bash
bash tools/run_jadx.sh <apk name>
```
