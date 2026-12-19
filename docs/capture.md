# 端末全体の通信傍受 (MITM + Frida)

ダミーサーバ宛て以外も含め、端末が送受信する HTTPS を復号して記録できます。透過型 MITM プロキシ
と、証明書ピン留めを回避する Frida を組み合わせます。

## 準備

初回セットアップは既定で Frida 15.2.2 (端末側の frida-server / gadget と、PC 側で動かす Python と
frida) を取得します。Python は公式の埋め込み用 (展開するだけで使えるもの) を `runtime/python/` に
置くため、PC への Python のインストールは不要です。後から「起動時に傍受」を ON にした場合や Frida を
消した場合も、VClovaDesk.exe を開くと管理画面の前に自動で取得し、ramdisk に入れます。CA とサーバ証明書は初回
セットアップが作成し、CA を端末の信頼ストアに入れます。

## 有効化

管理 GUI を使う場合、端末の起動が済むと自動で有効になります (設定「起動時に傍受」、既定は ON)。
手動で切り替えるときは「ログ」→「Frida」の「傍受を開始 / 停止」を使用します。

`scripts\run.ps1` を単体で使う場合は、以下を順に実行します。順序が重要です (下記参照)。

```
# PC 側 (別ターミナルで常駐)
VClovaDesk.exe --mitm
runtime\python\python.exe -I tools\frida15_gate.py

# ゲスト側 (シリアルの root シェル)
sh /emu/frida_srv.sh on
sh /emu/mitm_ctl.sh on
```

## 仕組み

- PC 側の MITM プロキシ (`VClovaDesk.exe --mitm`、TLS 9443 / HTTP 9080) が TLS の ClientHello から接続先
  ホスト名 (SNI) を読み、ダミーサーバ用の CA でそのホスト用のサーバ証明書を動的に生成して TLS を
  終端し、本物のサーバへ中継しながら全文を記録します。
- TLS は Windows の Schannel を直接使います (`src/manager/schannel.cs`、TLS 1.2)。先に本物のサーバと
  接続し、端末が ALPN で申し出たプロトコルのうちサーバが選んだものに端末側も合わせます。HTTP/2 に
  決まった接続 (Clova の会話サーバ `prod-ni-cic.clova.ai` など) は、フレームをそのまま中継しながら
  HPACK を解読して記録します (`src/manager/h2.cs`)。開いたままの `/v1/directives` は、指示が届くたびに
  記録します。CA は端末の信頼ストアに入っているため、
  system を信頼するアプリは透過的に復号できます。
- ゲストの `/emu/mitm_ctl.sh on` が iptables で、`10.0.3.2` 以外あての 443 / 80 を
  `10.0.3.2:9443 / :9080` へ DNAT します。
- ピン留めするアプリ (OkHttp の `CertificatePinner` を使用) には、Frida で起動時にピン留め回避を
  注入します。TCG 上の安定性のため Frida 15.2.2 を使用します。`tools/frida15_gate.py` が
  spawn-gating で全アプリの起動を捕捉し、Clova アプリにだけ `tools/frida_bypass.js` を注入します。

## 順序

必ず「ピン留め回避の常駐 → 転送 ON」の順にします。逆順では、ピン留めが証明書を拒否し続けて
再接続が殺到し、負荷で system_server が Watchdog 再起動します。管理 GUI はこの順序を守り、動作中の
Clova アプリすべてでピン留め回避の準備が完了してから転送を ON にします。準備できなかった場合は
転送を ON にせず、理由を表示します。

## 記録先

| 対象 | 場所 |
|---|---|
| 全リクエスト / レスポンス | `work/http.log` |
| バイナリ・zip | `work/captures/` |
| ピン留め回避の動作ログ | `work/frida_gate.log` |

## 注意

- `work/http.log` には認可コードやアクセストークンも記録されます。共有する際は内容を確認して
  ください。`work/` はリポジトリに含めない設定です (`.gitignore` 済み)。
- 自動開始の場合、転送が有効になるまで (起動完了後、数分) の通信は記録されません。
- 傍受の準備中は各アプリへの注入で端末の負荷が一時的に高くなります。
