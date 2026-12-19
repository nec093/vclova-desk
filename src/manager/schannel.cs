// TLS over Schannel (SSPI) with ALPN, for the MITM proxy.
//
// SslStream of .NET Framework cannot negotiate ALPN, so HTTP/2 clients (the Clova CIC connection) fall back to
// HTTP/1.1, which the real server refuses.  This wraps Schannel directly: server or client side, an ALPN offer,
// the negotiated protocol, then a plain Stream.  TLS 1.2 only (the Desk runs Android 7; it also keeps TLS 1.3's
// post-handshake messages out of the picture).  One reader and one writer may use it at the same time.
//
// ui.ps1 / scripts\build.ps1 compile it after core.cs (its using lines, C# 5).
namespace ClovaEmu
{
    public class SchannelStream : Stream
    {
        [StructLayout(LayoutKind.Sequential)] struct SecHandle { public IntPtr Lower, Upper; }
        [StructLayout(LayoutKind.Sequential)] struct SecBuffer { public int Size, Type; public IntPtr Ptr; }
        [StructLayout(LayoutKind.Sequential)] struct SecBufferDesc { public int Version, Count; public IntPtr Buffers; }
        [StructLayout(LayoutKind.Sequential)]
        struct SchannelCred
        {
            public int Version, CredCount;
            public IntPtr Creds, RootStore;
            public int MapperCount;
            public IntPtr Mappers;
            public int AlgCount;
            public IntPtr Algs;
            public int Protocols, MinCipher, MaxCipher, SessionLifespan, Flags, CredFormat;
        }
        [StructLayout(LayoutKind.Sequential)] struct StreamSizes { public int Header, Trailer, MaxMessage, Buffers, BlockSize; }

        [DllImport("secur32.dll", CharSet = CharSet.Unicode)]
        static extern int AcquireCredentialsHandleW(string principal, string package, int use, IntPtr logonId, ref SchannelCred data,
            IntPtr getKey, IntPtr getKeyArg, ref SecHandle cred, out long expiry);
        [DllImport("secur32.dll")]
        static extern int AcceptSecurityContext(ref SecHandle cred, IntPtr ctx, ref SecBufferDesc input, int req, int rep,
            IntPtr newCtx, ref SecBufferDesc output, out int attr, out long expiry);
        [DllImport("secur32.dll", CharSet = CharSet.Unicode)]
        static extern int InitializeSecurityContextW(ref SecHandle cred, IntPtr ctx, string target, int req, int r1, int rep,
            ref SecBufferDesc input, int r2, IntPtr newCtx, ref SecBufferDesc output, out int attr, out long expiry);
        [DllImport("secur32.dll")] static extern int QueryContextAttributesW(IntPtr ctx, int attr, IntPtr buf);
        [DllImport("secur32.dll")] static extern int EncryptMessage(IntPtr ctx, int qop, ref SecBufferDesc msg, int seq);
        [DllImport("secur32.dll")] static extern int DecryptMessage(IntPtr ctx, ref SecBufferDesc msg, int seq, out int qop);
        [DllImport("secur32.dll")] static extern int FreeContextBuffer(IntPtr p);
        [DllImport("secur32.dll")] static extern int DeleteSecurityContext(IntPtr ctx);
        [DllImport("secur32.dll")] static extern int FreeCredentialsHandle(ref SecHandle cred);

        const string Unisp = "Microsoft Unified Security Protocol Provider";
        const int BufEmpty = 0, BufData = 1, BufToken = 2, BufExtra = 5, BufTrailer = 6, BufHeader = 7, BufAlert = 17, BufAlpn = 18;
        const int SecOk = 0, ContinueNeeded = 0x00090312, ContextExpired = 0x00090317, IncompleteCreds = 0x00090320, Renegotiate = 0x00090321;
        static readonly int IncompleteMessage = unchecked((int)0x80090318);
        const int AscFlags = 0x8 | 0x4 | 0x10 | 0x100 | 0x8000 | 0x10000;               // sequence, replay, confidentiality, alloc, ext error, stream
        const int IscFlags = 0x8 | 0x4 | 0x10 | 0x100 | 0x4000 | 0x8000 | 0x80000 | 0x80; // + manual cred validation, use supplied creds

        readonly Stream inner;
        SecHandle cred;
        bool haveCred;
        IntPtr ctx = IntPtr.Zero;          // SecHandle in unmanaged memory (SSPI writes it)
        bool haveCtx;
        StreamSizes sizes;
        readonly object readLock = new object(), writeLock = new object();
        byte[] enc = new byte[65536];      // received, not yet decrypted
        int encLen;
        byte[] plain = new byte[0];        // decrypted, not yet returned
        int plainPos;
        bool eof, disposed;

        /// <summary>ALPN で決まったプロトコル ("h2"、"http/1.1")。決まらなかったら null。</summary>
        public string Protocol { get; private set; }

        SchannelStream(Stream inner) { this.inner = inner; }

        /// <summary>サーバとしてハンドシェイクする。alpn は受け入れるプロトコル (null なら ALPN なし)。</summary>
        public static SchannelStream Server(Stream inner, X509Certificate2 cert, string[] alpn)
        {
            SchannelStream s = new SchannelStream(inner);
            try
            {
                IntPtr certs = Marshal.AllocHGlobal(IntPtr.Size);
                try
                {
                    Marshal.WriteIntPtr(certs, cert.Handle);
                    SchannelCred c = new SchannelCred();
                    c.Version = 4;
                    c.CredCount = 1;
                    c.Creds = certs;
                    c.Protocols = 0x400;                       // SP_PROT_TLS1_2_SERVER
                    s.Acquire(1, ref c);                        // SECPKG_CRED_INBOUND
                }
                finally { Marshal.FreeHGlobal(certs); }
                s.Handshake(true, null, alpn);
                return s;
            }
            catch { s.Dispose(); throw; }
        }

        /// <summary>クライアントとしてハンドシェイクする (host は SNI)。サーバ証明書は確かめない (MITM)。</summary>
        public static SchannelStream Client(Stream inner, string host, string[] alpn)
        {
            SchannelStream s = new SchannelStream(inner);
            try
            {
                SchannelCred c = new SchannelCred();
                c.Version = 4;
                c.Protocols = 0x800;                           // SP_PROT_TLS1_2_CLIENT
                c.Flags = 0x10 | 0x8;                          // no default creds, manual cred validation
                s.Acquire(2, ref c);                            // SECPKG_CRED_OUTBOUND
                s.Handshake(false, host, alpn);
                return s;
            }
            catch { s.Dispose(); throw; }
        }

        void Acquire(int use, ref SchannelCred c)
        {
            long exp;
            int st = AcquireCredentialsHandleW(null, Unisp, use, IntPtr.Zero, ref c, IntPtr.Zero, IntPtr.Zero, ref cred, out exp);
            if (st != SecOk) throw new IOException("AcquireCredentialsHandle 0x" + st.ToString("x8"));
            haveCred = true;
            ctx = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(SecHandle)));
        }

        /// <summary>RFC 7301 の形の ALPN 一覧を SEC_APPLICATION_PROTOCOLS に包む。</summary>
        static byte[] AlpnBuffer(string[] protos)
        {
            MemoryStream list = new MemoryStream();
            foreach (string p in protos)
            {
                byte[] b = Encoding.ASCII.GetBytes(p);
                list.WriteByte((byte)b.Length);
                list.Write(b, 0, b.Length);
            }
            byte[] l = list.ToArray();
            byte[] r = new byte[4 + 4 + 2 + l.Length];
            Bin.Put32(r, 0, (uint)(4 + 2 + l.Length));      // ProtocolListsSize
            Bin.Put32(r, 4, 2);                             // SecApplicationProtocolNegotiationExt_ALPN
            Bin.Put16(r, 8, l.Length);                      // ProtocolListSize
            Buffer.BlockCopy(l, 0, r, 10, l.Length);
            return r;
        }

        static IntPtr At(GCHandle h, int off) { return new IntPtr(h.AddrOfPinnedObject().ToInt64() + off); }

        void Handshake(bool server, string host, string[] alpn)
        {
            byte[] alpnBuf = alpn != null && alpn.Length > 0 ? AlpnBuffer(alpn) : null;
            byte[] inBuf = new byte[32768];
            int inLen = 0;
            bool first = true, needRead = server;
            while (true)
            {
                if (needRead)
                {
                    if (inLen == inBuf.Length) Array.Resize(ref inBuf, inBuf.Length * 2);
                    int n = inner.Read(inBuf, inLen, inBuf.Length - inLen);
                    if (n <= 0) throw new IOException("TLS handshake: connection closed");
                    inLen += n;
                }
                SecBuffer[] ib = new SecBuffer[3];
                SecBuffer[] ob = new SecBuffer[2];
                GCHandle hIn = GCHandle.Alloc(inBuf, GCHandleType.Pinned);
                GCHandle hAlpn = alpnBuf != null ? GCHandle.Alloc(alpnBuf, GCHandleType.Pinned) : default(GCHandle);
                GCHandle hIb = GCHandle.Alloc(ib, GCHandleType.Pinned), hOb = GCHandle.Alloc(ob, GCHandleType.Pinned);
                int st, inCount = 0;
                try
                {
                    if (inLen > 0)
                    {
                        ib[inCount].Size = inLen; ib[inCount].Type = BufToken; ib[inCount].Ptr = hIn.AddrOfPinnedObject(); inCount++;
                        ib[inCount].Type = BufEmpty; inCount++;
                    }
                    if (first && alpnBuf != null) { ib[inCount].Size = alpnBuf.Length; ib[inCount].Type = BufAlpn; ib[inCount].Ptr = hAlpn.AddrOfPinnedObject(); inCount++; }
                    ob[0].Type = BufToken;
                    ob[1].Type = BufAlert;
                    SecBufferDesc id = new SecBufferDesc { Count = inCount, Buffers = hIb.AddrOfPinnedObject() };
                    SecBufferDesc od = new SecBufferDesc { Count = 2, Buffers = hOb.AddrOfPinnedObject() };
                    int attr; long exp;
                    if (server) st = AcceptSecurityContext(ref cred, haveCtx ? ctx : IntPtr.Zero, ref id, AscFlags, 0, ctx, ref od, out attr, out exp);
                    else st = InitializeSecurityContextW(ref cred, haveCtx ? ctx : IntPtr.Zero, host, IscFlags, 0, 0, ref id, 0, ctx, ref od, out attr, out exp);
                }
                finally
                {
                    hIn.Free(); hIb.Free(); hOb.Free();
                    if (alpnBuf != null) hAlpn.Free();
                }
                if (st == IncompleteMessage) { needRead = true; continue; }
                for (int i = 0; i < 2; i++)
                {
                    if (ob[i].Ptr == IntPtr.Zero) continue;
                    if (ob[i].Type == BufToken && ob[i].Size > 0)
                    {
                        byte[] tok = new byte[ob[i].Size];
                        Marshal.Copy(ob[i].Ptr, tok, 0, tok.Length);
                        inner.Write(tok, 0, tok.Length);
                        inner.Flush();
                    }
                    FreeContextBuffer(ob[i].Ptr);
                }
                if (st < 0) throw new IOException("TLS handshake failed: 0x" + st.ToString("x8"));
                haveCtx = true;
                first = false;
                // the unprocessed rest (next handshake record, or application data after the last one)
                int extra = 0;
                for (int i = 0; i < inCount; i++) if (ib[i].Type == BufExtra) extra = ib[i].Size;
                if (extra > 0) Buffer.BlockCopy(inBuf, inLen - extra, inBuf, 0, extra);
                inLen = extra;
                if (st == SecOk)
                {
                    if (inLen > enc.Length) enc = new byte[inLen];
                    Buffer.BlockCopy(inBuf, 0, enc, 0, inLen);
                    encLen = inLen;
                    break;
                }
                if (st == IncompleteCreds) { needRead = false; continue; }
                needRead = inLen == 0;
            }
            IntPtr sz = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(StreamSizes)));
            try
            {
                int st = QueryContextAttributesW(ctx, 4, sz);       // SECPKG_ATTR_STREAM_SIZES
                if (st != SecOk) throw new IOException("QueryContextAttributes(STREAM_SIZES) 0x" + st.ToString("x8"));
                sizes = (StreamSizes)Marshal.PtrToStructure(sz, typeof(StreamSizes));
            }
            finally { Marshal.FreeHGlobal(sz); }
            if (alpnBuf != null)
            {
                IntPtr ap = Marshal.AllocHGlobal(264);
                try
                {
                    // SecPkgContext_ApplicationProtocol: status (1 = success), ext, id size, id
                    if (QueryContextAttributesW(ctx, 35, ap) == SecOk && Marshal.ReadInt32(ap, 0) == 1)
                    {
                        int n = Marshal.ReadByte(ap, 8);
                        byte[] id = new byte[n];
                        Marshal.Copy(new IntPtr(ap.ToInt64() + 9), id, 0, n);
                        Protocol = Encoding.ASCII.GetString(id);
                    }
                }
                finally { Marshal.FreeHGlobal(ap); }
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            lock (readLock)
            {
                while (true)
                {
                    if (plainPos < plain.Length)
                    {
                        int n = Math.Min(count, plain.Length - plainPos);
                        Buffer.BlockCopy(plain, plainPos, buffer, offset, n);
                        plainPos += n;
                        return n;
                    }
                    if (eof) return 0;
                    if (encLen > 0 && Decrypt()) continue;
                    if (encLen == enc.Length) Array.Resize(ref enc, enc.Length * 2);
                    int r = inner.Read(enc, encLen, enc.Length - encLen);
                    if (r <= 0) { eof = true; return 0; }
                    encLen += r;
                }
            }
        }

        /// <summary>1 レコードを復号する。足りなければ false (続きを読む)。</summary>
        bool Decrypt()
        {
            SecBuffer[] b = new SecBuffer[4];
            GCHandle he = GCHandle.Alloc(enc, GCHandleType.Pinned), hb = GCHandle.Alloc(b, GCHandleType.Pinned);
            int st;
            try
            {
                b[0].Size = encLen; b[0].Type = BufData; b[0].Ptr = he.AddrOfPinnedObject();
                b[1].Type = b[2].Type = b[3].Type = BufEmpty;
                SecBufferDesc d = new SecBufferDesc { Count = 4, Buffers = hb.AddrOfPinnedObject() };
                int qop;
                st = DecryptMessage(ctx, ref d, 0, out qop);
                if (st == IncompleteMessage) return false;
                if (st == ContextExpired) { eof = true; encLen = 0; return true; }     // close_notify
                if (st == Renegotiate) throw new IOException("TLS renegotiation is not supported");
                if (st != SecOk) throw new IOException("DecryptMessage 0x" + st.ToString("x8"));
                long basePtr = he.AddrOfPinnedObject().ToInt64();
                byte[] got = new byte[0];
                int extra = 0;
                for (int i = 1; i < 4; i++)
                {
                    if (b[i].Type == BufData && b[i].Size > 0)
                    {
                        got = new byte[b[i].Size];
                        Buffer.BlockCopy(enc, (int)(b[i].Ptr.ToInt64() - basePtr), got, 0, got.Length);
                    }
                    else if (b[i].Type == BufExtra) extra = b[i].Size;
                }
                if (extra > 0) Buffer.BlockCopy(enc, encLen - extra, enc, 0, extra);
                encLen = extra;
                plain = got;
                plainPos = 0;
                return true;
            }
            finally { he.Free(); hb.Free(); }
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            lock (writeLock)
            {
                while (count > 0)
                {
                    int n = Math.Min(count, sizes.MaxMessage);
                    byte[] msg = new byte[sizes.Header + n + sizes.Trailer];
                    Buffer.BlockCopy(buffer, offset, msg, sizes.Header, n);
                    SecBuffer[] b = new SecBuffer[4];
                    GCHandle hm = GCHandle.Alloc(msg, GCHandleType.Pinned), hb = GCHandle.Alloc(b, GCHandleType.Pinned);
                    int total;
                    try
                    {
                        b[0].Size = sizes.Header; b[0].Type = BufHeader; b[0].Ptr = hm.AddrOfPinnedObject();
                        b[1].Size = n; b[1].Type = BufData; b[1].Ptr = At(hm, sizes.Header);
                        b[2].Size = sizes.Trailer; b[2].Type = BufTrailer; b[2].Ptr = At(hm, sizes.Header + n);
                        b[3].Type = BufEmpty;
                        SecBufferDesc d = new SecBufferDesc { Count = 4, Buffers = hb.AddrOfPinnedObject() };
                        int st = EncryptMessage(ctx, 0, ref d, 0);
                        if (st != SecOk) throw new IOException("EncryptMessage 0x" + st.ToString("x8"));
                        total = b[0].Size + b[1].Size + b[2].Size;
                    }
                    finally { hm.Free(); hb.Free(); }
                    inner.Write(msg, 0, total);
                    offset += n;
                    count -= n;
                }
                inner.Flush();
            }
        }

        public override bool CanRead { get { return true; } }
        public override bool CanWrite { get { return true; } }
        public override bool CanSeek { get { return false; } }
        public override long Length { get { throw new NotSupportedException(); } }
        public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
        public override void Flush() { }
        public override long Seek(long o, SeekOrigin r) { throw new NotSupportedException(); }
        public override void SetLength(long v) { throw new NotSupportedException(); }

        protected override void Dispose(bool disposing)
        {
            if (!disposed)
            {
                disposed = true;
                try { inner.Dispose(); } catch (Exception) { }
                lock (readLock) lock (writeLock)
                {
                    if (haveCtx) DeleteSecurityContext(ctx);
                    if (ctx != IntPtr.Zero) Marshal.FreeHGlobal(ctx);
                    ctx = IntPtr.Zero;
                    haveCtx = false;
                    if (haveCred) FreeCredentialsHandle(ref cred);
                    haveCred = false;
                }
            }
            base.Dispose(disposing);
        }
    }
}
