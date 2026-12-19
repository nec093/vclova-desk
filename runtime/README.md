# runtime/

エミュレータの実行に使うサードパーティ製ソフトウェアの配置先です。本ファイル以外は Git の
管理対象外です。初回セットアップ (VClovaDesk.exe) が公式の配布元から取得して配置します。
入手先と手動で配置する手順は [docs/setup.md](../docs/setup.md) を参照してください。

```
runtime/
├─ qemu/qemu-system-aarch64.exe          必須
├─ netsimd/netsimd.exe (+ DLL)           仮想 Bluetooth を使う場合
├─ frida15/frida-server                  通信傍受を使う場合
├─ frida15/frida-gadget.so               通信傍受を使う場合
├─ python/                              通信傍受用の Python 3.10 (埋め込み用) と frida 15.2.2
├─ phone/sdk/system-images/android-34/google_apis/x86_64/   ペアリング検証を使う場合
└─ <NAVER CLOVA>.xapk                    ペアリング検証を使う場合
```

`phone/avd/` と `phone/apk/` は `scripts\clovaphone.ps1` が実行時に作成します。`.cache/` には
ダウンロードしたファイルを残し、再取得のときに再利用します。
