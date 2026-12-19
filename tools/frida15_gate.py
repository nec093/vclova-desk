#!/usr/bin/env python3
# frida 15.2.2 spawn-gating 常駐ドライバ。
# 全アプリの起動を捕捉し、Clova アプリ(ai.clova.*)だけ「起動時(=最初の通信より前)」に
# ピン留め回避スクリプトを注入してから resume する。それ以外のアプリは即 resume(遅延最小)。
# 起動中の Clova アプリにも起動直後に装着する。常駐し続ける(Ctrl-C / kill で終了)。
#   runtime\frida15-venv\Scripts\python.exe tools\frida15_gate.py [host:port] [prefix]
import sys, time, os, threading

host   = sys.argv[1] if len(sys.argv) > 1 else '127.0.0.1:27042'
prefix = sys.argv[2] if len(sys.argv) > 2 else 'ai.clova'

import frida, socket

# 二重起動防止(マーカーポート 27099)。既に稼働していれば即終了。
try:
    _lock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    _lock.bind(('127.0.0.1', 27099)); _lock.listen(16)
except OSError:
    print('別の gate ドライバが稼働中のため終了します', flush=True); sys.exit(0)

# 管理 GUI は稼働確認のため 2 秒ごとに接続してくる。受け取らないと待ち行列が埋まり、拒否される。
def accept_probes():
    while True:
        try:
            _lock.accept()[0].close()
        except OSError:
            time.sleep(1)
threading.Thread(target=accept_probes, daemon=True).start()

here = os.path.dirname(os.path.abspath(__file__))
js = open(os.path.join(here, 'frida_bypass.js'), 'r', encoding='utf-8').read()
try:
    with open(os.path.join(here, '..', 'work', 'frida_gate.pid'), 'w') as _pf:
        _pf.write(str(os.getpid()))
except Exception:
    pass

sessions = {}   # pid -> script (参照保持)
hooked = set()  # ピン留め回避まで済んだ pid
lock = threading.Lock()

def is_target(ident):
    return bool(ident) and ident.startswith(prefix)

def on_msg(label, msg, data, pid=0):
    if msg.get('type') == 'send':
        p = msg['payload']
        if 'TrustManagerImpl hooked' in str(p):
            hooked.add(pid)
        print('[%s] %s' % (label, p.get('m') if isinstance(p, dict) else p), flush=True)
    elif msg.get('type') == 'error':
        print('[%s][error] %s' % (label, msg.get('description')), flush=True)

def inject(pid, label):
    try:
        sess = dev.attach(pid)
        sc = sess.create_script(js)
        sc.on('message', lambda m, d, L=label: on_msg(L, m, d, pid))
        sc.load()
        with lock:
            sessions[pid] = sc
        print('[inject] %s pid=%s OK' % (label, pid), flush=True)
        return True
    except Exception as e:
        print('[inject-err] %s pid=%s %r' % (label, pid, e), flush=True)
        return False

def on_spawn(spawn):
    pid = spawn.pid
    ident = spawn.identifier
    try:
        if is_target(ident):
            print('[spawn] 対象 %s pid=%s -> 注入' % (ident, pid), flush=True)
            inject(pid, ident)
    finally:
        try:
            dev.resume(pid)
        except Exception as e:
            print('[resume-err] pid=%s %r' % (pid, e), flush=True)

print('connecting to frida-server at', host, '...', flush=True)
dev = frida.get_device_manager().add_remote_device(host)
print('device:', dev.name, flush=True)

dev.on('spawn-added', on_spawn)
dev.enable_spawn_gating()
print('spawn-gating 有効 (prefix=%s)' % prefix, flush=True)

# 保留中の spawn があれば処理
try:
    for s in dev.enumerate_pending_spawn():
        on_spawn(s)
except Exception:
    pass

# 既に起動中の Clova アプリにも装着(別スレッド best-effort、常駐をブロックしない)
def running_targets():
    # プロセス名は表示名 (「CDK service」など) になるので、アプリはパッケージ名で探す。
    # アプリとして載らないもの (persistent のサブプロセスなど) はプロセス名で拾う。
    found = {a.pid: a.identifier for a in dev.enumerate_applications() if a.pid and is_target(a.identifier)}
    for p in dev.enumerate_processes():
        if is_target(p.name):
            found.setdefault(p.pid, p.name)
    return found

def inject_running():
    deadline = time.time() + 240
    while time.time() < deadline:
        try:
            todo = running_targets()
            for pid, name in todo.items():
                if pid not in sessions:
                    inject(pid, name + '(running)')
            # 途中で終了 / 再起動したアプリは数えず、今いるものが全部フック済みになるのを待つ
            if todo and all(pid in hooked for pid in running_targets()):
                print('[ready] %d' % len(todo), flush=True)     # 管理 GUI はこの行を待ってから転送を ON にする
                return
        except Exception as e:
            print('enum-running retry: %r' % e, flush=True)
        time.sleep(1)
    print('[not ready] %s' % [n for p, n in running_targets().items() if p not in hooked], flush=True)
threading.Thread(target=inject_running, daemon=True).start()

print('常駐開始。Clova アプリは起動時にバイパスされます。', flush=True)
try:
    while True:
        time.sleep(1)
except KeyboardInterrupt:
    print('終了', flush=True)
