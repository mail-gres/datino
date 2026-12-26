"""Wertet echter-test.ps1 aus: Was steht nach dem Formatieren wirklich noch auf der Platte, und was davon wurde gerettet?
Aufruf: py echt-auswerten.py <arbeitsordner> <proben> [name]   (braucht keine Administratorrechte)"""
import collections, glob, hashlib, json, os, re, sys

arbeit, proben = sys.argv[1:3]
B = 4096
inhalt = {hashlib.sha1(open(p, "rb").read()).hexdigest(): open(p, "rb").read() for p in glob.glob(proben + "/*")}

for img in sorted(glob.glob(arbeit + "/" + (sys.argv[3] if len(sys.argv) > 3 else "*") + ".img")):
    name = os.path.basename(img)[:-4]; soll = json.load(open(arbeit + f"/{name}.soll.json", encoding="utf-8-sig"))
    ntfs = name.split("-")[1] == "NTFS"
    f = open(img, "rb"); laenge = os.path.getsize(img)
    anfang = collections.defaultdict(list)
    for h, b in inhalt.items(): anfang[b[:512]].append(h)
    kopien = collections.Counter(); notizen = set(); pos = 0
    while pos < laenge:
        f.seek(pos); c = f.read(1 << 20)
        if c.count(0) != len(c):
            for o in range(0, len(c), 512):
                for h in anfang.get(c[o:o + 512], ()):
                    f.seek(pos + o)
                    if f.read(len(inhalt[h])) == inhalt[h]: kopien[h] += 1
            for m in re.finditer(rb"Notiz Nummer (\d+) aus Runde " + name.encode(), c):
                # NTFS: nur ganze MFT-Eintraege zaehlen, nicht das Protokoll; sonst nur Clusteranfaenge
                if (c[m.start() // 1024 * 1024:][:4] == b"FILE") if ntfs else m.start() % 512 == 0: notizen.add(int(m[1]))
        pos += 1 << 20
    da = collections.defaultdict(list); z = "\\\\?\\" + os.path.abspath(arbeit + "/" + name)
    for d, _, fs in os.walk(z):
        for x in fs: p = os.path.join(d, x); da[hashlib.sha1(open(p, "rb").read()).hexdigest()].append(os.path.relpath(p, z))
    roh = ger = nam = pfad = falsch = 0; fehlt = []
    liste = collections.defaultdict(list)
    for t in (l.rstrip("\n").split("\t") for l in open(arbeit + f"/{name}.liste.txt", encoding="utf-8")): liste[os.path.basename(t[5]), int(t[3])].append(t)
    for s in soll:
        n = os.path.basename(s["path"]); m = re.match(r"Notiz (\d+)\.txt", n)
        vorhanden = int(m[1]) in notizen if m else int(n.split()[0]) <= kopien[s["sha"]]
        treffer = da.get(s["sha"], [])
        roh += vorhanden; ger += bool(treffer)
        if vorhanden and not treffer: fehlt.append(s["path"])
        if any(os.path.basename(t) == n for t in treffer): nam += 1; pfad += s["path"] in treffer
        elif any(t[1] == "Gut" and t[0] == "verloren" for t in liste[n, s["size"]]): falsch += 1; fehlt.append("FAELSCHLICH GUT " + s["path"])
    print(f"{name:16} Dateien {len(soll)} | roh noch da {roh} | Inhalt gerettet {ger} | mit Namen {nam} | ganzer Pfad {pfad} | faelschlich gut {falsch}")
    for x in fehlt[:6]: print("      !", x)
