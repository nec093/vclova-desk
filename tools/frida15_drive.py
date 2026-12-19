#!/usr/bin/env python3
# frida 15.2.2 (host, venv) からゲストの frida-server へネットワーク接続し、
# アプリを spawn または attach してピン留め回避スクリプトを注入する。
#   runtime\frida15-venv\Scripts\python.exe tools\frida15_drive.py <target> [spawn|attach] [seconds] [host:port]
import sys, time, os

target = sys.argv[1] if len(sys.argv) > 1 else 'ai.clova.cdk.service'
mode   = sys.argv[2] if len(sys.argv) > 2 else 'attach'
secs   = float(sys.argv[3]) if len(sys.argv) > 3 else 12.0
host   = sys.argv[4] if len(sys.argv) > 4 else '127.0.0.1:27042'

import frida

here = os.path.dirname(os.path.abspath(__file__))
js = open(os.path.join(here, 'frida_bypass.js'), 'r', encoding='utf-8').read()

def on_message(msg, data):
    if msg.get('type') == 'send':
        p = msg['payload']
        print('[agent]', p.get('m') if isinstance(p, dict) else p, flush=True)
    elif msg.get('type') == 'error':
        print('[error]', msg.get('stack') or msg.get('description'), flush=True)

print('connecting to frida-server at', host, '...', flush=True)
dev = frida.get_device_manager().add_remote_device(host)
print('device:', dev, flush=True)

try:
    if mode == 'spawn':
        print('spawn', target, flush=True)
        pid = dev.spawn([target])
        print('spawned pid', pid, '-> attach', flush=True)
        sess = dev.attach(pid)
        sc = sess.create_script(js); sc.on('message', on_message); sc.load()
        dev.resume(pid)
        print('resumed', flush=True)
    else:
        tgt = target
        if not str(target).isdigit():
            pid = None
            for a in dev.enumerate_applications():
                if a.identifier == target and a.pid:
                    pid = a.pid; break
            if pid is None:
                for p in dev.enumerate_processes():
                    if p.name == target or target in p.name:
                        pid = p.pid; break
            if pid is None:
                raise RuntimeError('target not running: ' + target)
            tgt = pid
        else:
            tgt = int(target)
        print('attach pid', tgt, flush=True)
        sess = dev.attach(tgt)
        sc = sess.create_script(js); sc.on('message', on_message); sc.load()
    print('script loaded; waiting %gs' % secs, flush=True)
    time.sleep(secs)
    print('done', flush=True)
except Exception as e:
    print('DRIVE ERROR:', repr(e), flush=True)
    sys.exit(1)
