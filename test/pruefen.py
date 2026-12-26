"""Vergleicht die wiederhergestellten Dateien mit der Soll-Liste (Pfad und SHA1).
Aufruf: python pruefen.py <soll.json> <zielordner>"""
import hashlib, json, os, sys

soll, ziel = json.load(open(sys.argv[1], encoding="utf-8")), sys.argv[2]
liste = {}
for z in open(ziel + ".liste.txt", encoding="utf-8"):
    t = z.rstrip("\n").split("\t"); liste.setdefault(t[5].lstrip("\\"), []).append(t)
da = {}
for d, _, fs in os.walk("\\\\?\\" + os.path.abspath(ziel)):
    for f in fs:
        p = os.path.join(d, f); b = open(p, "rb").read(); k = b.rstrip(b"\0")
        # ohne Fuellnullen am Ende vergleichen, wenn nur der Inhalt erkannt wurde
        for h in {hashlib.sha1(b).hexdigest(), hashlib.sha1(k).hexdigest()}: da.setdefault(h, []).append(os.path.relpath(p, "\\\\?\\" + os.path.abspath(ziel)))
name_ok = inhalt_ok = 0; fehler = []
for s in soll:
    treffer = da.get(s["sha"], [])
    if s["expect"] == "schlecht":
        q = [t[1] for t in liste.get(s["path"], [])]
        if treffer or "Gut" in q or not q: fehler.append((s["path"], "sollte als beschaedigt erkannt werden", q))
        else: name_ok += 1; inhalt_ok += 1
        continue
    if treffer: inhalt_ok += 1
    else: fehler.append((s["path"], s["size"], "Inhalt fehlt", [(t[1], t[3], t[6]) for t in liste.get(s["path"], [])][:2])); continue
    if s["expect"] == "spur": name_ok += any(os.path.splitext(t)[1].lower().replace("webm", "mkv") == os.path.splitext(s["path"])[1].lower().replace("webm", "mkv") for t in treffer) or bool(fehler.append((s["path"], "andere Endung", treffer[:2])))
    elif s["path"] in treffer:
        name_ok += 1
        g = [t[1] for t in liste.get(s["path"], [])]
        if "Gut" not in g: fehler.append((s["path"], "richtig gerettet, aber nicht als gut bewertet", g, liste.get(s["path"])[0][6]))
    else: fehler.append((s["path"], "falscher Name", treffer[:2]))
print(f"Soll {len(soll)} | Inhalt richtig {inhalt_ok} | Name/Pfad richtig {name_ok}")
extra = [k for k in liste if k not in {s["path"] for s in soll} and liste[k][0][0] == "verloren"]
print("zusaetzlich gemeldet:", len(extra), extra[:8])
for f in fehler[:12]: print("  !", *f)
