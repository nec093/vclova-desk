/*
 * frida_tls.js - Clova Desk エミュレータの TLS 平文/鍵のキャプチャと証明書ピンニング無効化
 *
 * frida-gadget が各 Clova アプリの起動時に読み込み、スクリプトモードでこれを実行する
 * (/emu/frida-gadget.config の interaction.type = "script")。frida-server のような外部からの
 * 注入(ptrace)を使わないので、エミュレーション(TCG)でもタイムアウトしない。
 *
 * スクリプトモードにはホストとの frida 接続が無いため、自分でホストの収集サーバ
 * (10.0.3.2:9000 = PC の 127.0.0.1:9000。QEMU の user network 越し)へ TCP でつなぎ、平文を流す。
 *   - SSL_write / SSL_read (BoringSSL / Conscrypt) をフックして暗号化前後の平文を取得
 *   - TLS1.2 のセッション鍵を書き出し(SSLKEYLOGFILE 形式) → pcap を Wireshark で復号できる
 *   - OkHttp / TrustManager / Conscrypt の証明書検証・ピンニングを無効化
 *
 * カーネルや system イメージは触らない。
 */
'use strict';

var HOST = '10.0.3.2', PORT = 9000;

/* ---- このプロセス(アプリ)の名前 ---- */
function selfName() {
    try {
        var b = new Uint8Array(File.readAllBytes('/proc/self/cmdline'));
        var s = '';
        for (var i = 0; i < b.length && b[i] !== 0; i++) s += String.fromCharCode(b[i]);
        if (s) return s;
    } catch (e) { }
    try { return Process.enumerateModules()[0].name; } catch (e) { }
    return 'pid' + Process.id;
}
var APP = selfName();

/* ---- ホストへの送信路 ---- */
var conn = null, connecting = false, writeChain = null, queue = [], QMAX = 4000, dropped = 0;

function connect() {
    if (conn || connecting) return;
    connecting = true;
    Socket.connect({ host: HOST, port: PORT }).then(function (c) {
        conn = c; connecting = false; writeChain = Promise.resolve();
        frame(0, strBytes(APP));          // hello: アプリ名
        var q = queue; queue = [];
        for (var i = 0; i < q.length; i++) rawWrite(q[i]);
    }, function () {
        connecting = false;
        setTimeout(connect, 3000);         // ホストがまだ待ち受けていない: 後で再試行
    });
}

function rawWrite(buf) {
    if (!conn) { enqueue(buf); return; }
    writeChain = writeChain.then(function () { return conn.output.write(buf); }).then(null, function () {
        try { conn.close(); } catch (e) { }
        conn = null; enqueue(buf); setTimeout(connect, 2000);
    });
}

function enqueue(buf) {
    if (queue.length >= QMAX) { queue.shift(); dropped++; }
    queue.push(buf);
}

function strBytes(s) {
    return new Uint8Array(stringToUtf8(s)).buffer;
}

function stringToUtf8(s) {
    var out = [];
    for (var i = 0; i < s.length; i++) {
        var c = s.charCodeAt(i);
        if (c < 0x80) out.push(c);
        else if (c < 0x800) { out.push(0xc0 | c >> 6, 0x80 | c & 0x3f); }
        else if (c < 0xd800 || c >= 0xe000) { out.push(0xe0 | c >> 12, 0x80 | c >> 6 & 0x3f, 0x80 | c & 0x3f); }
        else {
            i++; var c2 = s.charCodeAt(i); var u = 0x10000 + ((c & 0x3ff) << 10) + (c2 & 0x3ff);
            out.push(0xf0 | u >> 18, 0x80 | u >> 12 & 0x3f, 0x80 | u >> 6 & 0x3f, 0x80 | u & 0x3f);
        }
    }
    return out;
}

/* フレーム: [4バイトBE 長さ(type+payload)][1バイト type][payload] */
function frame(type, payloadBuf) {
    var pl = new Uint8Array(payloadBuf);
    var all = new Uint8Array(5 + pl.length);
    var n = 1 + pl.length;
    all[0] = n >>> 24 & 0xff; all[1] = n >>> 16 & 0xff; all[2] = n >>> 8 & 0xff; all[3] = n & 0xff;
    all[4] = type;
    all.set(pl, 5);
    rawWrite(all.buffer);
}

function emitLog(msg) {
    frame(2, strBytes(msg));
}

function emitKey(line) {
    frame(3, strBytes(line));
}

/* data payload: [1バイト dir][2バイトBE metalen][meta json utf8][raw bytes] */
function emitData(dir, meta, bytesBuf) {
    var metaU = new Uint8Array(stringToUtf8(JSON.stringify(meta)));
    var raw = new Uint8Array(bytesBuf);
    var pl = new Uint8Array(1 + 2 + metaU.length + raw.length);
    pl[0] = dir;
    pl[1] = metaU.length >>> 8 & 0xff; pl[2] = metaU.length & 0xff;
    pl.set(metaU, 3);
    pl.set(raw, 3 + metaU.length);
    frame(1, pl.buffer);
}

/* ---- ソケットの相手先(ssl -> fd -> getpeername) ---- */
var getpeername = null, inet_ntop = null, ntohs = null;
try {
    getpeername = new NativeFunction(Module.getGlobalExportByName('getpeername'), 'int', ['int', 'pointer', 'pointer']);
    inet_ntop = new NativeFunction(Module.getGlobalExportByName('inet_ntop'), 'pointer', ['int', 'pointer', 'pointer', 'int']);
    ntohs = new NativeFunction(Module.getGlobalExportByName('ntohs'), 'uint16', ['uint16']);
} catch (e) { }

function peerOf(fd) {
    if (fd < 0 || !getpeername) return null;
    try {
        var len = Memory.alloc(4); len.writeU32(128);
        var sa = Memory.alloc(128);
        if (getpeername(fd, sa, len) !== 0) return null;
        var family = sa.readU16(), buf = Memory.alloc(64), port, host;
        if (family === 2) { port = ntohs(sa.add(2).readU16()); inet_ntop(2, sa.add(4), buf, 64); host = buf.readUtf8String(); }
        else if (family === 10) { port = ntohs(sa.add(2).readU16()); inet_ntop(10, sa.add(8), buf, 64); host = buf.readUtf8String(); }
        else return null;
        return host + ':' + port;
    } catch (e) { return null; }
}

/* ---- ネイティブ TLS フック ---- */
function findExport(name) {
    try { return Module.findGlobalExportByName(name); } catch (e) { return null; }
}

var SSL_get_fd, SSL_version, SSL_get_session, SSL_SESSION_get_master_key, SSL_get_client_random;
var keylogSeen = {};

function hex(ptr, n) {
    var u = new Uint8Array(ptr.readByteArray(n)), s = '';
    for (var i = 0; i < u.length; i++) s += (u[i] < 16 ? '0' : '') + u[i].toString(16);
    return s;
}

function dumpKey(ssl) {
    if (!SSL_get_session) return;
    try {
        if (SSL_version && (SSL_version(ssl) & 0xffff) >= 0x0304) return;   // TLS1.3 はこの軽量フックでは鍵を出さない(平文は取得済み)
        var sess = SSL_get_session(ssl);
        if (sess.isNull()) return;
        var mk = Memory.alloc(48);
        if (SSL_SESSION_get_master_key(sess, mk, 48).toInt32() !== 48) return;
        var cr = Memory.alloc(32); SSL_get_client_random(ssl, cr, 32);
        var crHex = hex(cr, 32);
        if (keylogSeen[crHex]) return;
        keylogSeen[crHex] = 1;
        emitKey('CLIENT_RANDOM ' + crHex + ' ' + hex(mk, 48));
    } catch (e) { }
}

function onPlain(ssl, dir, buf, n) {
    if (n <= 0) return;
    var fd = -1; try { fd = SSL_get_fd ? SSL_get_fd(ssl) : -1; } catch (e) { }
    var ver = 0; try { ver = SSL_version ? (SSL_version(ssl) & 0xffff) : 0; } catch (e) { }
    dumpKey(ssl);
    emitData(dir, { id: ssl.toString(), peer: peerOf(fd), ver: ver }, buf.readByteArray(n));
}

function hookNative() {
    var pWrite = findExport('SSL_write'), pRead = findExport('SSL_read');
    if (!pWrite || !pRead) { emitLog(APP + ': SSL_write/SSL_read が見つかりません'); return; }
    try {
        var pFd = findExport('SSL_get_fd'); if (pFd) SSL_get_fd = new NativeFunction(pFd, 'int', ['pointer']);
        var pVer = findExport('SSL_version'); if (pVer) SSL_version = new NativeFunction(pVer, 'int', ['pointer']);
        var pS = findExport('SSL_get_session'), pM = findExport('SSL_SESSION_get_master_key'), pC = findExport('SSL_get_client_random');
        if (pS && pM && pC) {
            SSL_get_session = new NativeFunction(pS, 'pointer', ['pointer']);
            SSL_SESSION_get_master_key = new NativeFunction(pM, 'size_t', ['pointer', 'pointer', 'size_t']);
            SSL_get_client_random = new NativeFunction(pC, 'size_t', ['pointer', 'pointer', 'size_t']);
        }
    } catch (e) { }
    Interceptor.attach(pWrite, {
        onEnter: function (a) { this.ssl = a[0]; this.buf = a[1]; },
        onLeave: function (r) { var n = r.toInt32(); if (n > 0) onPlain(this.ssl, 0, this.buf, n); }
    });
    Interceptor.attach(pRead, {
        onEnter: function (a) { this.ssl = a[0]; this.buf = a[1]; },
        onLeave: function (r) { var n = r.toInt32(); if (n > 0) onPlain(this.ssl, 1, this.buf, n); }
    });
    emitLog(APP + ': TLS フック設置 (SSL_write/SSL_read' + (SSL_get_session ? ' + 鍵書き出し' : '') + ')');
}

/* ---- Java 層: 証明書検証 / ピンニングの無効化 ---- */
function bypassPinning() {
    if (typeof Java === 'undefined' || !Java.available) return;
    Java.perform(function () {
        var done = [];
        function tryHook(name, fn) { try { fn(); done.push(name); } catch (e) { } }

        tryHook('okhttp3.CertificatePinner', function () {
            var ov = Java.use('okhttp3.CertificatePinner').check.overloads;
            for (var i = 0; i < ov.length; i++) ov[i].implementation = function () { return; };
        });
        tryHook('com.squareup.okhttp.CertificatePinner', function () {
            var ov = Java.use('com.squareup.okhttp.CertificatePinner').check.overloads;
            for (var i = 0; i < ov.length; i++) ov[i].implementation = function () { return; };
        });
        tryHook('com.android.org.conscrypt.TrustManagerImpl', function () {
            var TM = Java.use('com.android.org.conscrypt.TrustManagerImpl'), List = Java.use('java.util.ArrayList');
            if (TM.checkTrustedRecursive) {
                var ov = TM.checkTrustedRecursive.overloads;
                for (var i = 0; i < ov.length; i++) ov[i].implementation = function () { return List.$new(); };
            }
            if (TM.verifyChain) TM.verifyChain.implementation = function (chain) { return chain; };
        });
        tryHook('SSLContext.init', function () {
            var TrustManager = Java.use('javax.net.ssl.X509TrustManager');
            var TMClass = Java.registerClass({
                name: 'ai.clova.emu.TrustAll', implements: [TrustManager],
                methods: { checkClientTrusted: function () { }, checkServerTrusted: function () { }, getAcceptedIssuers: function () { return []; } }
            });
            var init = Java.use('javax.net.ssl.SSLContext').init.overload(
                '[Ljavax.net.ssl.KeyManager;', '[Ljavax.net.ssl.TrustManager;', 'java.security.SecureRandom');
            init.implementation = function (km, tm, sr) { init.call(this, km, [TMClass.$new()], sr); };
        });
        tryHook('HostnameVerifier', function () {
            var Verifier = Java.use('javax.net.ssl.HostnameVerifier');
            var V = Java.registerClass({ name: 'ai.clova.emu.AllowAllHostnames', implements: [Verifier], methods: { verify: function () { return true; } } });
            Java.use('javax.net.ssl.HttpsURLConnection').setDefaultHostnameVerifier(V.$new());
        });

        emitLog(APP + ': ピンニング無効化 ' + (done.length ? done.join(', ') : '(該当クラス未ロード)'));
    });
}

/* ---- 開始 ---- */
connect();
hookNative();
if (typeof Java !== 'undefined' && Java.available) { bypassPinning(); setTimeout(bypassPinning, 3000); }
emitLog(APP + ': frida_tls.js 開始');
