# GLES 2.0 / 3.x のソフトウェアレンダラ (Mesa softpipe)

Android 7.1.2 に最初から入っているソフトウェアレンダラ (`/system/lib*/egl/libGLES_android.so`、通称 libagl) は
**GLES 1.x だけ**です。この機種の WebView (Chromium 52) は描画に GLES 2.0 のコンテキストを必要とするため、
そのままでは WebView を使う画面が白いままになります。そこで Mesa 19.3.5 の softpipe (GPU も LLVM も不要な
ソフトウェアラスタライザ) を、この機種の Android 7.1.2 向けにクロスビルドして差し込みます。

`img` (system パーティションのダンプ) とカーネルには手を入れません。起動時に ramdisk から overlayfs で
`/system/lib/egl` と `/system/lib64/egl` に重ねるだけです (WebView の APK を書き換える以前の対策は、
Mesa を使うときは不要になり実行されません)。

```powershell
.\scripts\run.ps1                 # 既定は Mesa (-Gles mesa)
.\scripts\run.ps1 -Gles stock     # Mesa を使わず、元の GLES 1.x の libagl のみ (WebView の中身は白いまま)
```

## しくみ

Android の EGL ローダ (`libEGL.so`) は、`qemu.gles=0` (GPU なしのエミュレータ) のとき
`/system/lib/egl/libGLES_android.so` **だけ**を開き、その中から `eglGetProcAddress` を見つけ、
ほかの `eglXxx` / `glXxx` を `dlsym` か `eglGetProcAddress` で引きます。

```
libEGL.so (Android)  ──dlopen──>  libGLES_android.so  (= gles/shim の小さなシム。eglGetProcAddress だけを公開)
                                        │  プロセスごとに 1 度だけ選ぶ
                    ┌───────────────────┴──────────────────────────┐
              Mesa: libEGL_mesa.so.1 ─ libglapi.so.0 ─ swrast_dri.so     従来: libGLES_agl.so (元の libagl のコピー)
              (surfaceless: pbuffer と surfaceless コンテキスト)         (SurfaceFlinger、ブートアニメーション、
                                                                         プロパティ emu.gles=agl のプロセス)
```

- zygote が起動時に EGL ドライバを先読みし、全アプリがそれを引き継ぐので、差し込みは **ramdisk の起動時 (post-fs)** に
  行います (起動後に重ねても、すでに zygote から分かれたアプリには届きません)。
- SurfaceFlinger とブートアニメーションは画面 (ウィンドウ) に描くので、従来の libagl のままにしています。
  Mesa 側のウィンドウ面 (`eglCreateWindowSurface`) は、ネイティブウィンドウと同じ大きさの**画面外バッファ**で
  代用しています (描画はできますが、スワップは何もせず、画面には出ません)。Chromium 52 (WebView) が
  `EGL_SURFACE_TYPE = WINDOW_BIT | PBUFFER_BIT` で設定を選ぶため、設定に WINDOW を載せる必要がありました
  (`patch_mesa.sh` の 4 番)。GLSurfaceView などウィンドウに GL で描くアプリの映像は Mesa モードでは表示されません。
- Mesa の EGL は DRM デバイスの代わりに `surfaceless` プラットフォーム (環境変数 `EGL_PLATFORM`。シムが設定) と、
  DRM を使わない `swrast` ドライバを使います。ゲストに DRM は無いので、libdrm は何も見つからない
  スタブ (`stubs/`) に置き換えてあります。

## ファイル

| 場所 | 内容 |
|---|---|
| `gles/build_mesa.sh <arm\|arm64>` | Mesa のクロスビルド (WSL。NDK r21e の clang、meson)。`patch_mesa.sh` でソースを修正してから |
| `gles/patch_mesa.sh` | Mesa 19.3.5 を今の Python / Android 7.1.2 のヘッダで通すための修正 (`getchildren()`、画素形式、SysV 共有メモリ) |
| `gles/stubs/` | libdrm のスタブ (`xf86drm.h`、`libdrm_stub.c`)、`libsync.h` |
| `gles/shim/libGLES_android_shim.c` | `libGLES_android.so` の代わりになるシム |
| `gles/package_gles.sh <abi>` | ビルド結果を `ramdisk_overlay/emu/gles/<lib\|lib64>/` に集める (ramdisk に入る) |
| `gles/test/egltest.c`, `gles/build_test.sh` | 単体の EGL / GLES 2.0 確認プログラム (ゲストの root シェルで実行) |
| `gles/01_extract.sh` | ダウンロードした NDK / Mesa / AOSP ヘッダの展開 |
| `ramdisk_overlay/emu_fixup.sh` | 起動時に overlayfs で差し込む処理 (`androidboot.emu_gles=mesa` のとき) |

ビルドに使ったもの (`downloads\` に取得。いずれも公式の配布元):

- Android NDK r21e (Linux x86_64) … ツールチェインと sysroot
- Mesa 19.3.5 (19.3.5 / 21.3.9 / 22.3.7 を取得したが、Android 7.1.2 の旧 API で動くのは 19.3.5 のみ)
- AOSP android-7.1.2_r36 のヘッダ (`system/core`、`hardware/libhardware`、`external/expat`、`external/libdrm`)
- リンク先の `libcutils` などは、system イメージのダンプから読み取り専用で取り出したコピー (`work/gles/devlibs`)

ビルド成果物 (`ramdisk_overlay/emu/gles/`) は 1 ABI あたり約 8 MB (`swrast_dri.so` が大半) です。

## 確認 (ゲストの root シェルから)

```
./egltest64        # 64 ビット。32 ビットは egltest32
```

`GL_RENDERER=softpipe`、`GL_VERSION=OpenGL ES 3.1 Mesa 19.3.5`、シェーダのコンパイルと描画結果の読み戻しが
期待どおりであることを確認します。`setprop emu.gles agl` のあとに実行すると、従来の libagl (GLES 1.x のみ) になります。
`EGLTEST_MAPS=1 ./egltest64` は、読み込まれた GL ライブラリのパスも表示します。

ゲストに EGL 呼び出しのトレースが要るときは、アプリを起動する前に `setprop emu.gles.trace 1` を実行すると、
`eglCreateContext` / `eglMakeCurrent` の引数と結果が logcat のタグ `emu-gles` に出ます (アプリのプロセスから
プロパティを読めない場合は出ません)。

**確認の注意**: 動作中のゲストに `mount --bind` でライブラリを後付けする方法は使えません。アプリごとのマウント名前空間で
古いファイルと新しいファイルが混ざり (例: `libglapi.so.0` が二重に読み込まれ、`glGetString` が NULL を返して WebView が
落ちる)、結果を信用できないためです。ライブラリを変えたら、ramdisk を作り直して `-Gles mesa` で起動し直してください。

確認結果 (起動時に差し込み、`-Gles mesa`): 64 / 32 ビットの `egltest` はどちらも GLES 3.1 softpipe で成功し、内蔵ブラウザで
`test.html` (日本語・韓国語の文字、緑のボックス、JavaScript) が表示されます。SurfaceFlinger は元の libagl のままです。

## 制限

- **速度**: softpipe は CPU で動く素朴な実装で、ゲストは TCG エミュレーション上です。WebView の合成のように
  大きな面を何度も描く場面ではかなり遅くなります。
- **ウィンドウ面は画面外** (上記)。
- GLSL のシェーダキャッシュは無効 (`-Dshader-cache=false`)。
