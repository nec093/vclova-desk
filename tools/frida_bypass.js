'use strict';
// frida 15.x 互換・早期注入(spawn-gating)対応のピン留め回避。
// 注入時点ではアプリの OkHttp クラスが未ロードなので、ClassLoader.loadClass を監視して
// CertificatePinner がロードされた瞬間にフックする(遅延フック)。
// Conscrypt TrustManagerImpl はブートクラスパスにあるので即フックできる。
// システム CA は既に信頼済みなので、ピンを外せば端末全体 MITM で復号可能。

function log(m) { try { send({ t: 'log', m: '' + m }); } catch (e) {} }

var pinnerHooked = false;
function hookPinner() {
  if (pinnerHooked) return true;
  try {
    var CP = Java.use('okhttp3.CertificatePinner');
    var overs = CP.check.overloads;
    for (var i = 0; i < overs.length; i++) {
      overs[i].implementation = function () {
        try { log('OkHttp pin bypass: ' + arguments[0]); } catch (e) {}
        return;
      };
    }
    pinnerHooked = true;
    log('okhttp3.CertificatePinner hooked (' + overs.length + ')');
    return true;
  } catch (e) { return false; }
}

setTimeout(function () {
  try { log('agent loaded, frida ' + Frida.version); } catch (e) { log('agent loaded'); }
  if (typeof Java === 'undefined' || !Java.available) { log('Java VM not available'); return; }

  Java.perform(function () {
    try {
      var Build = Java.use('android.os.Build');
      log('Java OK  MODEL=' + Build.MODEL.value);
    } catch (e) {}

    // --- OkHttp3 CertificatePinner: すぐ試し、未ロードなら ClassLoader 監視で遅延フック ---
    if (!hookPinner()) {
      try {
        var CL = Java.use('java.lang.ClassLoader');
        var lc = CL.loadClass.overload('java.lang.String', 'boolean');
        lc.implementation = function (name, resolve) {
          var c = lc.call(this, name, resolve);
          if (!pinnerHooked && name && name.indexOf('CertificatePinner') >= 0) {
            try { hookPinner(); } catch (e) {}
          }
          return c;
        };
        log('CertificatePinner 未ロード -> ClassLoader 監視で遅延フック');
      } catch (e) { log('ClassLoader hook err: ' + e); }
    }

    // --- Conscrypt TrustManagerImpl を全許可(registerClass 不要、dalvik-cache 不要) ---
    try {
      var TMI = Java.use('com.android.org.conscrypt.TrustManagerImpl');
      var hooked = 0;
      var names = ['checkTrustedRecursive', 'checkServerTrusted'];
      for (var n = 0; n < names.length; n++) {
        if (!TMI[names[n]]) continue;
        var ovs = TMI[names[n]].overloads;
        for (var k = 0; k < ovs.length; k++) {
          (function (ov, nm) {
            ov.implementation = function () {
              try {
                var chain = arguments[0];
                var al = Java.use('java.util.ArrayList').$new();
                if (chain && chain.length !== undefined) { for (var i = 0; i < chain.length; i++) al.add(chain[i]); }
                return al;
              } catch (e) { return Java.use('java.util.ArrayList').$new(); }
            };
            hooked++;
          })(ovs[k], names[n]);
        }
      }
      log('Conscrypt TrustManagerImpl hooked (' + hooked + ')');
    } catch (e) { log('no TrustManagerImpl (' + e + ')'); }
  });
}, 0);
