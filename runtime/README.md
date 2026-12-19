# runtime/

エミュレータの実行に使うサードパーティ製ソフトウェアの配置先です。本ファイル以外は Git の
管理対象外です。入手先と手順は [docs/setup.md](../docs/setup.md) を参照してください。

```
runtime/
├─ qemu/qemu-system-aarch64.exe          必須
├─ netsimd/netsimd.exe (+ DLL)           仮想 Bluetooth を使う場合
├─ frida15/frida-server                  通信傍受を使う場合
├─ frida15/frida-gadget.so               通信傍受を使う場合
├─ frida15-venv/                         通信傍受を使う場合 (python -m venv で作成)
├─ phone/sdk/system-images/android-34/google_apis/x86_64/   ペアリング検証を使う場合
└─ <NAVER CLOVA>.xapk                    ペアリング検証を使う場合
```

`phone/avd/` と `phone/apk/` は `clovaphone.ps1` が実行時に作成します。
