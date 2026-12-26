"""Erzeugt Test-Abbilder: ein gefuelltes Laufwerk, das danach schnellformatiert wurde.
Aufruf: python abbilder.py <ausgabeordner> <ordner mit beispieldateien>
Zu jedem Abbild entsteht eine .soll.json mit Pfad, SHA1 und Erwartung je Datei."""
import ctypes, hashlib, json, os, random, struct, sys, time

random.seed(7)
FT = lambda t: int((t + 11644473600) * 10**7)
T0 = time.mktime((2021, 5, 4, 12, 30, 0, 0, 0, -1))


def lznt1(data):
    """Komprimiert mit der echten Windows-Funktion."""
    nt = ctypes.windll.ntdll
    a, b = ctypes.c_ulong(), ctypes.c_ulong()
    nt.RtlGetCompressionWorkSpaceSize(2, ctypes.byref(a), ctypes.byref(b))
    ws = ctypes.create_string_buffer(a.value)
    out = ctypes.create_string_buffer(len(data) * 2)
    n = ctypes.c_ulong()
    r = nt.RtlCompressBuffer(2, data, len(data), out, len(out), 4096, ctypes.byref(n), ws)
    assert r == 0, hex(r)
    return out.raw[:n.value]


class Img:
    def __init__(self, path, size):
        open(path, "wb").close(); os.system(f'fsutil sparse setflag "{path}" >nul')      # leere Bereiche belegen so keinen Platz
        self.f = open(path, "rb+")
        self.f.truncate(size)
        self.size = size

    def w(self, pos, data):
        self.f.seek(pos); self.f.write(data)

    def r(self, pos, n):
        self.f.seek(pos); return self.f.read(n)


# ------------------------------------------------------------------ NTFS
class Ntfs:
    def __init__(self, img, base, size, cs=4096, mft_lcn=None, first_rec=64):
        self.i, self.base, self.size, self.cs = img, base, size, cs
        self.mft_lcn = mft_lcn or 3 * 2**30 // cs
        self.next_rec = first_rec
        self.next_lcn = 200000 * 4096 // cs
        self.mft = []            # (lcn, anzahl cluster)
        self.recs = {}
        self.used = set()
        self.children = {}

    def pos(self, lcn): return self.base + lcn * self.cs

    def alloc(self, n, gap=0):
        l = self.next_lcn; self.next_lcn += n + gap; self.used.add((l, n)); return l

    @staticmethod
    def runs(rl):
        out, last = b"", 0
        def sb(v):
            n = 1
            while not -(1 << (8 * n - 1)) <= v < 1 << (8 * n - 1): n += 1
            return v.to_bytes(n, "little", signed=True)
        for lcn, n in rl:
            ln = sb(n)
            if lcn < 0: out += bytes([len(ln)]) + ln
            else:
                o = sb(lcn - last); last = lcn
                out += bytes([len(ln) | len(o) << 4]) + ln + o
        return out + b"\0"

    @staticmethod
    def attr_res(t, val, idn, name=""):
        nm = name.encode("utf-16le"); vo = 24 + (len(nm) + 7) // 8 * 8
        l = (vo + len(val) + 7) // 8 * 8
        h = struct.pack("<IIBBHHHIHBB", t, l, 0, len(name), 24, 0, idn, len(val), vo, 1 if t == 0x30 else 0, 0)
        return (h + nm).ljust(vo, b"\0") + val.ljust(l - vo, b"\0")

    def attr_non(self, t, rl, size, idn, start=0, flags=0, comp=0, init=None, total=None):
        r = self.runs(rl); ro = 72 if comp else 64
        l = (ro + len(r) + 7) // 8 * 8; n = sum(x[1] for x in rl)
        h = struct.pack("<IIBBHHHQQHHIQQQ", t, l, 1, 0, 64, flags, idn, start, start + n - 1, ro, comp, 0,
                        n * self.cs if start == 0 else 0, size if start == 0 else 0, (size if init is None else init) if start == 0 else 0)
        if comp: h += struct.pack("<Q", sum(x[1] for x in rl if x[0] >= 0) * self.cs)
        return h.ljust(ro, b"\0") + r.ljust(l - ro, b"\0")

    @staticmethod
    def fname(parent, name, size, isdir, ns=1, t=T0):
        n = name.encode("utf-16le")
        return struct.pack("<QQQQQQQIIBB", parent[0] | parent[1] << 48, FT(t), FT(t), FT(t), FT(t), size, size,
                           0x10000020 if isdir else 0x20, 0, len(name), ns) + n

    def record(self, no, seq, flags, attrs, base=0, links=1):
        b = bytearray(1024)
        body = b"".join(attrs) + b"\xff\xff\xff\xff\0\0\0\0"
        assert len(body) + 56 <= 1000, (no, len(body))
        struct.pack_into("<4sHHQHHHHIIQHHI", b, 0, b"FILE", 0x30, 3, 1234, seq, links, 0x38, flags, 56 + len(body), 1024, base, 9, 0, no)
        b[56:56 + len(body)] = body
        return self.fix(b, 0x30, 2, no & 0x7FFF | 1)

    @staticmethod
    def fix(b, uo, n, usn):
        struct.pack_into("<H", b, uo, usn)
        for k in range(n):
            p = (k + 1) * 512 - 2
            b[uo + 2 + 2 * k:uo + 4 + 2 * k] = b[p:p + 2]; struct.pack_into("<H", b, p, usn)
        return bytes(b)

    def std(self, t=T0, fl=0x20): return self.attr_res(0x10, struct.pack("<QQQQIIIIIIQQ", FT(t), FT(t), FT(t), FT(t), fl, 0, 0, 0, 0, 0, 0, 0), 0)

    def mkdir(self, parent, name, rec=None, seq=1, t=T0):
        no = rec or self.new()
        self.recs[no] = self.record(no, seq, 3, [self.std(t), self.attr_res(0x30, self.fname(parent, name, 0, True), 2),
                                                 self.attr_res(0x90, struct.pack("<IIIB3xIIII", 0x30, 1, 4096, 1, 16, 32, 32, 0) + struct.pack("<QHHHH", 0, 16, 0, 2, 0), 3, "$I30")])
        self.children.setdefault(parent[0], []).append((no, seq, parent, name, True, 0))
        return no, seq

    def new(self): self.next_rec += 1; return self.next_rec - 1

    def index(self, dirrec, lcn):
        """Schreibt einen Indexblock mit allen Kindern des Ordners."""
        b = bytearray(4096); p = 0x40
        for no, seq, par, name, isdir, size in sorted(self.children.get(dirrec, []), key=lambda x: x[3].upper()):
            k = self.fname(par, name, size, isdir); l = (16 + len(k) + 7) // 8 * 8
            struct.pack_into("<QHHHH", b, p, no | seq << 48, l, len(k), 0, 0); b[p + 16:p + 16 + len(k)] = k; p += l
        struct.pack_into("<QHHHH", b, p, 0, 16, 0, 2, 0); p += 16
        struct.pack_into("<4sHHQQ", b, 0, b"INDX", 0x28, 9, 99, 0); struct.pack_into("<IIII", b, 0x18, 0x28, p - 0x18, 4096 - 0x18, 0)
        self.i.w(self.pos(lcn), self.fix(b, 0x28, 8, 77))

    def file(self, parent, name, data, frags=1, t=T0, deleted=False, comp=False, attrlist=False, short=None, seq=1):
        no = self.new(); size = len(data); cs = self.cs; ext = None
        self.children.setdefault(parent[0], []).append((no, seq, parent, name, False, size))
        names = [self.attr_res(0x30, self.fname(parent, name, size, False, 1), 2)]
        if short: names.insert(0, self.attr_res(0x30, self.fname(parent, short, size, False, 2), 5))
        if size <= 500 and not comp: da = [self.attr_res(0x80, data, 4)]; first = -1
        elif comp:
            rl = []; u = 16 * cs
            for o in range(0, size, u):
                raw = data[o:o + u].ljust(u, b"\0")
                if raw.strip(b"\0") == b"": rl.append((-1, 16)); continue
                c = lznt1(raw); n = (len(c) + 2 + cs - 1) // cs
                if n >= 16: l = self.alloc(16); self.i.w(self.pos(l), raw); rl.append((l, 16))
                else: l = self.alloc(n); self.i.w(self.pos(l), c); rl += [(l, n), (-1, 16 - n)]
            da = [self.attr_non(0x80, rl, size, 4, flags=1, comp=4)]; first = rl[0][0]
        else:
            n = (size + cs - 1) // cs; rl = []; o = 0
            for k in range(frags):
                m = n // frags if k < frags - 1 else n - o
                if m == 0: continue
                l = self.alloc(m, 0 if frags == 1 else random.randint(3, 40)); rl.append((l, m))
                self.i.w(self.pos(l), data[o * cs:(o + m) * cs]); o += m
            first = rl[0][0]
            if attrlist and frags > 1:
                h = len(rl) // 2; ext = self.new(); vcn = sum(x[1] for x in rl[:h])
                self.recs[ext] = self.record(ext, 1, 1, [self.attr_non(0x80, rl[h:], size, 0, start=vcn)], base=no | seq << 48)
                al = b""
                for typ, v, r in ((0x10, 0, no), (0x30, 0, no), (0x80, 0, no), (0x80, vcn, ext)):
                    al += struct.pack("<IHBBQQH6x", typ, 32, 0, 26, v, r | (seq if r == no else 1) << 48, 0)
                a = self.attr_non(0x80, rl[:h], size, 4)
                da = [self.attr_res(0x20, al, 6), a]
            else: da = [self.attr_non(0x80, rl, size, 4)]
        at = [self.std(t)] + ([da.pop(0)] if attrlist and frags > 1 else []) + names + da
        self.recs[no] = self.record(no, seq + (1 if deleted else 0), 0 if deleted else 1, at)
        return no, first

    def boot(self):
        b = bytearray(512); sec = self.size // 512 - 1
        b[0:11] = b"\xeb\x52\x90NTFS    "
        spc = self.cs // 512
        struct.pack_into("<HB", b, 11, 512, spc if spc <= 128 else 256 - (spc.bit_length() - 1)); b[21] = 0xF8
        struct.pack_into("<HHI", b, 24, 63, 255, self.base // 512); struct.pack_into("<I", b, 36, 0x00800080)
        struct.pack_into("<QQQ", b, 40, sec, self.mft_lcn, 2); b[64] = 0xF6; b[68] = 1
        struct.pack_into("<Q", b, 72, random.getrandbits(64)); b[510:512] = b"\x55\xaa"
        return bytes(b)

    def finish(self, mft_split=None, bitmap_lcn=None, total_recs=None):
        """Schreibt Bootsektor, Systemdateien und MFT."""
        cs = self.cs; root = (5, 5); n = max(max(self.recs) + 1, total_recs or 0); need = (n * 1024 + cs - 1) // cs
        if mft_split: rl = [(self.mft_lcn, mft_split), (self.alloc(need - mft_split), need - mft_split)]
        else: rl = [(self.mft_lcn, need)]
        bl = (self.size // cs + 7) // 8; bc = (bl + cs - 1) // cs
        bitmap_lcn = bitmap_lcn or self.alloc(bc)
        sysn = lambda no, name, at, fl=1: self.recs.__setitem__(no, self.record(no, max(no, 1), fl, [self.std(fl=6), self.attr_res(0x30, self.fname(root, name, 0, fl == 3, 3), 2)] + at))
        sysn(0, "$MFT", [self.attr_non(0x80, rl, n * 1024, 1)])
        sysn(1, "$MFTMirr", [self.attr_non(0x80, [(2, 1)], 4096, 1)])
        sysn(6, "$Bitmap", [self.attr_non(0x80, [(bitmap_lcn, bc)], bl, 1)])
        ix = self.alloc(1); sysn(5, ".", [], 3); self.index(5, ix)
        bm = bytearray(bl)
        for l, k in list(self.used) + rl + [(0, 4), (bitmap_lcn, bc), (ix, 1)]:
            for x in range(l, l + k): bm[x >> 3] |= 1 << (x & 7)
        self.i.w(self.pos(bitmap_lcn), bm)
        def where(no):
            v = no * 1024
            for l, k in rl:
                if v < k * cs: return self.pos(l) + v
                v -= k * cs
        for no in range(n):
            r = self.recs.get(no)
            if r is None: r = self.record(no, 1, 0, [])
            self.i.w(where(no), r)
        self.i.w(self.pos(2), b"".join(self.recs.get(k, bytes(1024)) for k in range(4)))
        bt = self.boot(); self.i.w(self.base, bt); self.i.w(self.base + self.size - 512, bt)


def sha(d): return hashlib.sha1(d).hexdigest()


def samples(folder):
    return {n: open(os.path.join(folder, n), "rb").read() for n in sorted(os.listdir(folder))}


def fill_ntfs(v, S, soll, prefix=""):
    root = (5, 5)
    def add(dirp, path, name, data, expect="gut", **k):
        no, first = v.file(dirp, name, data, **k)
        soll.append(dict(path=path + "\\" + name if path else name, sha=sha(data), size=len(data), expect=expect, lcn=first))
    # Hauptordner liegen in den ersten 256 Eintraegen und werden beim Formatieren ueberschrieben
    fotos = v.mkdir(root, "Fotos", 40); dok = v.mkdir(root, "Dokumente & Verträge", 41, seq=3); videos = v.mkdir(root, "Videos", 42)
    v.next_rec = 300
    urlaub = v.mkdir(fotos, "Urlaub 2021 – Mallorca"); tief = v.mkdir(urlaub, "Strand")
    muell = v.mkdir(root, "$RECYCLE.BIN", 43); sid = v.mkdir(muell, "S-1-5-21-1111-2222-3333-1001")
    jp = [n for n in S if n.lower().endswith(".jpg")]
    for k in range(60):
        n = jp[k % len(jp)]; d = S[n] + struct.pack("<I", k)      # Anhang: eindeutiger Inhalt
        add(urlaub if k % 2 else tief, "Fotos\\Urlaub 2021 – Mallorca" + ("" if k % 2 else "\\Strand"), f"IMG_{k:04d}.jpg", d, short=f"IMG_{k:04d}.JPG" if k % 3 == 0 else None)
    for n, d in S.items():
        if not n.lower().endswith((".jpg", ".mp4")): add(dok, "Dokumente & Verträge", n, d)
        if n.lower().endswith(".mp4"): add(videos, "Videos", n, d, frags=3)
    big = b"".join(S[n] for n in jp)
    add(videos, "Videos", "stark zerstückelt.bin", big, frags=60, attrlist=True)
    txt = ("Zeile mit Umlauten äöüß und Zahlen 12345\r\n" * 9000).encode("utf-8")
    add(dok, "Dokumente & Verträge", "komprimiert.txt", txt + bytes(200000) + os.urandom(150000) + txt[:7777], comp=True)
    add(dok, "Dokumente & Verträge", "winzig.txt", "Passt in den MFT-Eintrag: äöü".encode())
    add(tief, "Fotos\\Urlaub 2021 – Mallorca\\Strand", "früher gelöscht.png", S["bild.png"] + b"x", deleted=True)
    # Papierkorb mit Originalpfad
    d = S[jp[0]] + b"papierkorb"; name = "C:\\Alte Bilder\\Hochzeit.jpg"
    v.file(sid, "$RAB12CD.jpg", d); nb = (name + "\0").encode("utf-16le")
    v.file(sid, "$IAB12CD.jpg", struct.pack("<QQQI", 2, len(d), FT(T0), len(name) + 1) + nb)
    soll.append(dict(path="Recycle Bin\\Alte Bilder\\Hochzeit.jpg", sha=sha(d), size=len(d), expect="gut", lcn=0))


def ntfs_quick(out, S):
    """NTFS, danach Schnellformatierung mit NTFS wie unter Windows 10/11."""
    size = 4 * 2**30 + 512 * 2**20; img = Img(out, size); soll = []
    a = Ntfs(img, 0, size); fill_ntfs(a, S, soll)
    # Datei, die spaeter vom neuen Dateisystem ueberschrieben wird
    lost = S["bild.png"] * 5; no, first = a.file((40, 1), "wird überschrieben.png", lost)
    soll.append(dict(path="Fotos\\wird überschrieben.png", sha=sha(lost), size=len(lost), expect="schlecht", lcn=first))
    a.finish(mft_split=80)
    b = Ntfs(img, 0, size, first_rec=64); b.next_lcn = first          # neue Dateien landen auf der alten
    d = S["dokument.pdf"] * 1; b.file((5, 5), "Start_Here.pdf", d + bytes(len(lost) - len(d) - 40960))      # etwas kleiner, damit nur diese Datei getroffen wird
    b.finish(bitmap_lcn=5000, total_recs=256)
    img.f.close(); return soll


def ntfs_to_other(out, S, whole):
    """Altes NTFS mit anderer Aufteilung (Beginn 63 Sektoren weiter, 8-KB-Cluster); neues Dateisystem ist exFAT."""
    size = 2 * 2**30; img = Img(out, size); soll = []; start = 32768 if not whole else 1048576 * 3
    a = Ntfs(img, start, size - start - 2**20, cs=8192, mft_lcn=60000); a.next_lcn = 2000
    fill_ntfs(a, S, soll); a.finish()
    img.w(start, bytes(65536)); img.w(start + a.size - 512, bytes(512))       # Bootsektor und Kopie weg
    if whole:
        m = bytearray(512); m[510:512] = b"\x55\xaa"; img.w(0, m)
    else: exfat_format(img, 0, size, 32768)
    img.f.close(); return soll


# ------------------------------------------------------------------ FAT32
def dos(t): x = time.localtime(t); return (x.tm_year - 1980) << 9 | x.tm_mon << 5 | x.tm_mday, x.tm_hour << 11 | x.tm_min << 5 | x.tm_sec // 2


class Fat32:
    def __init__(self, img, base, size, spc=8):
        self.i, self.base, self.size, self.cs = img, base, size, spc * 512
        self.res = 32; self.fs = (size // self.cs * 4 + 511) // 512
        self.data = base + (self.res + 2 * self.fs) * 512; self.fat = {0: 0x0FFFFFF8, 1: 0x0FFFFFFF}; self.next = 3; self.sn = 0

    def pos(self, c): return self.data + (c - 2) * self.cs

    def alloc(self, n, frags=1):
        cl = []
        for k in range(frags):
            m = n // frags if k < frags - 1 else n - len(cl)
            cl += range(self.next, self.next + m); self.next += m + (0 if frags == 1 else 7)
        for a, b in zip(cl, cl[1:]): self.fat[a] = b
        self.fat[cl[-1]] = 0x0FFFFFFF
        return cl

    def put(self, data, frags=1):
        n = max(1, (len(data) + self.cs - 1) // self.cs); cl = self.alloc(n, frags)
        for k, c in enumerate(cl): self.i.w(self.pos(c), data[k * self.cs:(k + 1) * self.cs].ljust(self.cs, b"\0"))
        return cl

    def entry(self, name, attr, cl, size, deleted=False):
        self.sn += 1; ext = os.path.splitext(name)[1][1:4].upper().encode("ascii", "replace").ljust(3)
        s = (b"F%06d~" % self.sn)[:8] + (ext if not attr & 0x10 else b"   ")
        cs = 0
        for x in s: cs = ((cs & 1) << 7) + (cs >> 1) + x & 0xFF
        u = name.encode("utf-16le"); u += b"\0\0" if len(name) % 13 else b""; u = u.ljust((len(u) + 25) // 26 * 26, b"\xff")
        out = b""; n = len(u) // 26
        for k in range(n, 0, -1):
            p = u[(k - 1) * 26:k * 26]; out += bytes([k | (0x40 if k == n else 0)]) + p[:10] + b"\x0f\0" + bytes([cs]) + p[10:22] + b"\0\0" + p[22:]
        d, t = dos(T0); c = cl & 0xFFFF if deleted else cl
        out += s + struct.pack("<BBBHHHHHHHI", attr, 0, 0, t, d, d, c >> 16, t, d, c & 0xFFFF, size)
        if deleted: out = b"".join(b"\xe5" + out[k + 1:k + 32] for k in range(0, len(out), 32))
        return out

    def boot(self):
        b = bytearray(512); b[:11] = b"\xeb\x58\x90MSDOS5.0"
        struct.pack_into("<HBHBHHBHHHII", b, 11, 512, self.cs // 512, self.res, 2, 0, 0, 0xF8, 0, 63, 255, 0, self.size // 512)
        struct.pack_into("<IHHIHH", b, 36, self.fs, 0, 0, 2, 1, 6); b[82:90] = b"FAT32   "; b[510:512] = b"\x55\xaa"
        self.i.w(self.base, b); self.i.w(self.base + 6 * 512, b)

    def finish(self):
        f = bytearray(self.fs * 512)
        for k, v in self.fat.items(): struct.pack_into("<I", f, 4 * k, v)
        for k in range(2): self.i.w(self.base + (self.res + k * self.fs) * 512, f)
        self.boot()

    def format(self):
        f = bytearray(self.fs * 512); struct.pack_into("<III", f, 0, 0x0FFFFFF8, 0x0FFFFFFF, 0x0FFFFFFF)
        for k in range(2): self.i.w(self.base + (self.res + k * self.fs) * 512, f)
        self.i.w(self.pos(2), bytes(self.cs)); self.boot()


def fat32(out, S, formatted):
    size = 900 * 2**20; img = Img(out, size); v = Fat32(img, 0, size); soll = []; jp = [n for n in S if n.lower().endswith(".jpg")]
    v.next = 70000                                              # hohe Clusternummern: obere Haelfte ist nicht null
    def tree(name, parentcl, items):
        """items: (name, daten, optionen) oder (name, liste). Liefert den Ordnereintrag."""
        cnt = sum((len(i[0]) + 12) // 13 + 1 for i in items) + 2; cl = v.alloc((cnt * 32 + v.cs) // v.cs)
        d, t = dos(T0); dot = lambda n, c: n.ljust(11) + struct.pack("<BBBHHHHHHHI", 0x10, 0, 0, t, d, d, c >> 16, t, d, c & 0xFFFF, 0)
        b = dot(b".", cl[0]) + dot(b"..", parentcl)
        for i in items:
            if isinstance(i[1], list): b += tree(i[0], cl[0], i[1])
            else:
                c = v.put(i[1], i[2].get("frags", 1)); b += v.entry(i[0], 0x20, c[0], len(i[1]), i[2].get("deleted", False))
                if i[2].get("deleted"):
                    for x in c: v.fat.pop(x)
        b = b.ljust(len(cl) * v.cs, b"\0")
        for k, c in enumerate(cl): v.i.w(v.pos(c), b[k * v.cs:(k + 1) * v.cs])
        tree.cl[name] = cl[0]
        return v.entry(name, 0x10, cl[0], 0)
    tree.cl = {}
    cam = [(f"DSC{k:05d} mit langem Namen.jpg", S[jp[k % len(jp)]] + struct.pack("<I", k), dict(deleted=k % 5 == 0)) for k in range(45)]
    docs = [(n, d, {}) for n, d in S.items() if not n.endswith(".jpg")]
    root = tree("DCIM", 0, [("100CANON", cam), ("Größe Übung", docs)])
    v.i.w(v.pos(2), root.ljust(v.cs, b"\0")); v.fat[2] = 0x0FFFFFFF
    top = f"Folder {tree.cl['DCIM']}" if formatted else "DCIM"
    for n, d, o in cam:
        if formatted or o["deleted"]: soll.append(dict(path=f"{top}\\100CANON\\{n}", sha=sha(d), size=len(d), expect="gut", lcn=0))
    if formatted:
        for n, d, o in docs: soll.append(dict(path=f"{top}\\Größe Übung\\{n}", sha=sha(d), size=len(d), expect="gut", lcn=0))
    v.finish()
    if formatted: v.format()
    img.f.close(); return soll


# ------------------------------------------------------------------ exFAT
def exfat_boot(img, base, size, cs, fatoff, fatlen, heap, count, root):
    b = bytearray(512); b[:11] = b"\xeb\x76\x90EXFAT   "
    struct.pack_into("<QQIIIIIIHHBBBBB", b, 64, base // 512, size // 512, fatoff, fatlen, heap, count, root, 0x1234, 0x100, 0, 9, (cs // 512).bit_length() - 1, 1, 0x80, 0)
    b[510:512] = b"\x55\xaa"; img.w(base, b); img.w(base + 12 * 512, b)


class ExFat:
    def __init__(self, img, base, size, cs=32768):
        self.i, self.base, self.size, self.cs = img, base, size, cs
        self.fatoff = 2048; self.fatlen = (size // cs * 4 // 512 // 64 + 1) * 64; self.heap = (self.fatoff + self.fatlen + 127) // 64 * 64
        self.count = (size // 512 - self.heap) // (cs // 512); self.next = 20; self.fat = {0: 0xFFFFFFF8, 1: 0xFFFFFFFF}; self.used = set()

    def pos(self, c): return self.base + self.heap * 512 + (c - 2) * self.cs

    def put(self, data):
        n = max(1, (len(data) + self.cs - 1) // self.cs); c = self.next; self.next += n; self.used.update(range(c, c + n)); self.i.w(self.pos(c), data.ljust(n * self.cs, b"\0")); return c, n

    @staticmethod
    def entry(name, isdir, c, size, deleted=False, flags=3):
        d, t = dos(T0); ts = d << 16 | t; ns = [name[k:k + 15] for k in range(0, len(name), 15)]
        b = bytearray(struct.pack("<BBHHHIII12x", 0x85, 1 + len(ns), 0, 0x10 if isdir else 0x20, 0, ts, ts, ts))
        b += struct.pack("<BBBBHHQIIQ", 0xC0, flags, 0, len(name), 0, 0, size, 0, c, size)
        for x in ns: b += b"\xc1\0" + x.encode("utf-16le").ljust(30, b"\0")
        s = 0
        for k, x in enumerate(b):
            if k not in (2, 3): s = ((s & 1) << 15) + (s >> 1) + x & 0xFFFF
        struct.pack_into("<H", b, 2, s)
        if deleted:
            for k in range(0, len(b), 32): b[k] &= 0x7F
        return bytes(b)

    def finish(self, root):
        bm = bytearray((self.count + 7) // 8)
        for c in self.used | {2, 3, 4}: bm[c - 2 >> 3] |= 1 << (c - 2 & 7)
        self.i.w(self.pos(2), bm)
        r = struct.pack("<BB18xIQ", 0x81, 0, 2, len(bm)) + struct.pack("<B3xI12xIQ", 0x82, 0, 3, 5836) + root
        self.i.w(self.pos(4), r.ljust(self.cs, b"\0")); f = bytearray(self.fatlen * 512)
        for k, x in list(self.fat.items()) + [(2, 0xFFFFFFFF), (3, 0xFFFFFFFF), (4, 0xFFFFFFFF)]: struct.pack_into("<I", f, 4 * k, x)
        self.i.w(self.base + self.fatoff * 512, f); exfat_boot(self.i, self.base, self.size, self.cs, self.fatoff, self.fatlen, self.heap, self.count, 4)


def exfat_format(img, base, size, cs):
    ExFat(img, base, size, cs).finish(b"")


def exfat(out, S, formatted):
    size = 1500 * 2**20; img = Img(out, size); v = ExFat(img, 0, size, 131072); soll = []; jp = [n for n in S if n.lower().endswith(".jpg")]
    def folder(items):
        b = b""
        for n, d, dele in items:
            c, k = v.put(d); b += v.entry(n, False, c, len(d), dele)
            if dele: v.used -= set(range(c, c + k))
        return b
    cam = [(f"DJI_{k:04d}.JPG", S[jp[k % len(jp)]] + struct.pack("<I", k), k % 4 == 0) for k in range(40)]
    docs = [(n, d, False) for n, d in S.items() if not n.endswith(".jpg")]
    c1, n1 = v.put(folder(cam)); c2, n2 = v.put(folder(docs))
    c3, n3 = v.put(v.entry("100MEDIA", True, c1, n1 * v.cs) + v.entry("Ein sehr langer Ordnername mit Überlänge", True, c2, n2 * v.cs))
    v.finish(v.entry("DCIM", True, c3, n3 * v.cs))
    top = "" if formatted else "DCIM\\"
    for n, d, dele in cam:
        if formatted or dele: soll.append(dict(path=f"{top}100MEDIA\\{n}", sha=sha(d), size=len(d), expect="gut", lcn=0))
    if formatted:
        for n, d, _ in docs: soll.append(dict(path=f"{top}Ein sehr langer Ordnername mit Überlänge\\{n}", sha=sha(d), size=len(d), expect="gut", lcn=0))
        exfat_format(img, 0, size, 131072)
    img.f.close(); return soll


# ------------------------------------------------------------------ grosse Ordner in verstreuten Stuecken (wie Windows sie anlegt)
def verstreut(out, S, ex):
    """Drei Ordner wachsen abwechselnd; jedes neue Ordnerstueck liegt hinter der zuletzt gespeicherten Datei."""
    size = 900 * 2**20; img = Img(out, size); v = ExFat(img, 0, size, 4096) if ex else Fat32(img, 0, size); soll = []; jp = [n for n in S if n.lower().endswith(".jpg")]
    if not ex: v.next = 70000
    one = (lambda: v.put(b"")[0]) if ex else (lambda: v.alloc(1)[0])
    class Ordner:
        def __init__(self, parent):
            self.cl = [one()]; self.b = b""; d, t = dos(T0); c = self.cl[0]
            if not ex: self.b = b"".join(n.ljust(11) + struct.pack("<BBBHHHHHHHI", 0x10, 0, 0, t, d, d, x >> 16, t, d, x & 0xFFFF, 0) for n, x in ((b".", c), (b"..", parent)))
        def add(self, mache):
            """mache(cluster) liefert den Eintrag; erst Platz im Ordner schaffen, dann die Datei speichern."""
            n = len(mache(0))
            while len(self.b) + n > len(self.cl) * v.cs: self.cl.append(one())
            self.b += mache(None)
        def schreiben(self):
            for k, c in enumerate(self.cl): v.i.w(v.pos(c), self.b[k * v.cs:(k + 1) * v.cs].ljust(v.cs, b"\0"))
    fotos = Ordner(0); sub = {n: Ordner(fotos.cl[0]) for n in ("Urlaub", "Arbeit mit längerem Ordnernamen", "Kinder")}
    top = ("" if ex else f"Folder {fotos.cl[0]}\\")
    for block in range(12):
        for o, (n, d) in enumerate(sub.items()):
            for k in range(random.randint(15, 50)):
                nr = block * 100 + k; bild = k % 6 == 0; name = f"{n[:6]} {nr:04d}" + " mit Zusatz" * (k % 4) + (".jpg" if bild else ".txt")
                data = (S[jp[nr % len(jp)]] + struct.pack("<II", nr, o)) if bild else f"{n} Notiz {nr} ".encode() * (20 + k * 9)
                def eintrag(x):
                    if x == 0: return v.entry(name, False, 5, 1) if ex else v.entry(name, 0x20, 5, 1)
                    c = v.put(data)[0]; return v.entry(name, False, c, len(data)) if ex else v.entry(name, 0x20, c, len(data))
                d.add(eintrag); soll.append(dict(path=f"{top}{n}\\{name}", sha=sha(data), size=len(data), expect="gut", lcn=0))
    for n, d in sub.items():
        d.schreiben(); fotos.add(lambda x: v.entry(n, True, d.cl[0], len(d.cl) * v.cs, flags=1) if ex else v.entry(n, 0x10, d.cl[0], 0))
    fotos.schreiben(); print("   Ordnerstuecke:", {n: len(d.cl) for n, d in sub.items()})
    if ex: v.finish(v.entry("Fotos", True, fotos.cl[0], v.cs)); exfat_format(img, 0, size, 4096)
    else: v.i.w(v.pos(2), v.entry("Fotos", 0x10, fotos.cl[0], 0).ljust(v.cs, b"\0")); v.finish(); v.format()
    img.f.close(); return soll


# ------------------------------------------------------------------ nur Inhalte
def raw(out, S):
    size = 700 * 2**20; img = Img(out, size); p = 8 * 2**20; soll = []
    for r in range(2):
        for n, d in S.items():
            img.w(p, d); soll.append(dict(path=n, sha=sha(d.rstrip(b"\0")), size=len(d), expect="spur", lcn=p)); p += (len(d) + 4095) // 4096 * 4096 + 4096 * random.randint(0, 9)
            if r == 1: img.w(p, os.urandom(4096 * 3)); p += 4096 * 3
    img.f.close(); return soll


if __name__ == "__main__":
    out, S = sys.argv[1], samples(sys.argv[2])
    jobs = {"ntfs_schnellformat": ntfs_quick, "ntfs_nach_exfat": lambda o, s: ntfs_to_other(o, s, False), "ntfs_ganze_platte": lambda o, s: ntfs_to_other(o, s, True),
            "fat32_formatiert": lambda o, s: fat32(o, s, True), "fat32_geloescht": lambda o, s: fat32(o, s, False),
            "exfat_formatiert": lambda o, s: exfat(o, s, True), "exfat_geloescht": lambda o, s: exfat(o, s, False), "nur_inhalte": raw,
            "fat32_verstreut": lambda o, s: verstreut(o, s, False), "exfat_verstreut": lambda o, s: verstreut(o, s, True)}
    for n, f in jobs.items():
        if len(sys.argv) > 3 and n not in sys.argv[3:]: continue
        s = f(os.path.join(out, n + ".img"), S)
        json.dump(s, open(os.path.join(out, n + ".soll.json"), "w", encoding="utf-8"), ensure_ascii=False, indent=0)
        print(n, len(s), "Dateien")
