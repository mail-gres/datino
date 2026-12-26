"""Erzeugt Beispieldateien fuer abbilder.py (gemalte Landschaften, Dokumente, Ton, Video).
Aufruf: python beispiele.py <ordner>      braucht Pillow; Ton und Video nur mit imageio-ffmpeg"""
import io, math, os, random, struct, subprocess, sys, zipfile
from PIL import Image, ImageDraw, ImageFilter


def landschaft(nr, w=1600, h=1066):
    """Einfache Landschaft mit Himmel, Sonne und Huegeln; jede Nummer sieht anders aus."""
    z = random.Random(nr); oben, unten = z.choice([((38, 84, 140), (244, 190, 140)), ((90, 160, 215), (222, 238, 246)), ((60, 40, 92), (246, 138, 104)), ((22, 98, 122), (200, 232, 214))])
    b = Image.new("RGB", (1, h)); [b.putpixel((0, y), tuple(int(a + (c - a) * min(1, y / h * 1.4)) for a, c in zip(oben, unten))) for y in range(h)]
    b = b.resize((w, h)); d = ImageDraw.Draw(b); x, y, r = z.randint(300, w - 300), z.randint(180, 420), z.randint(50, 95); d.ellipse((x - r, y - r, x + r, y + r), fill=(255, 244, 214))
    grund = z.choice([(28, 70, 66), (44, 62, 92), (70, 60, 48)])
    for lage in range(5):
        p = [z.uniform(0, 6.3) for _ in range(4)]; f = lage / 4; farbe = tuple(int(u * (1 - f) + g * f) for u, g in zip(unten, grund))
        k = [(i, h * (0.5 + 0.11 * lage) + 70 * math.sin(i / 260 + p[0]) + 34 * math.sin(i / 97 + p[1]) + 9 * math.sin(i / 23 + p[2])) for i in range(0, w + 8, 8)]
        d.polygon(k + [(w, h), (0, h)], fill=farbe)
    return Image.blend(b, Image.effect_noise((w, h), 60).convert("RGB"), 0.05)


def pdf(text):
    s = f"BT /F1 18 Tf 60 760 Td ({text}) Tj ET".encode(); o = [b"<</Type/Catalog/Pages 2 0 R>>", b"<</Type/Pages/Kids[3 0 R]/Count 1>>", b"<</Type/Page/Parent 2 0 R/MediaBox[0 0 595 842]/Contents 4 0 R/Resources<</Font<</F1 5 0 R>>>>>>",
        b"<</Length %d>>stream\n" % len(s) + s + b"\nendstream", b"<</Type/Font/Subtype/Type1/BaseFont/Helvetica>>"]
    b = b"%PDF-1.4\n"; pos = []
    for i, x in enumerate(o, 1): pos.append(len(b)); b += b"%d 0 obj" % i + x + b"endobj\n"
    q = len(b); return b + b"xref\n0 6\n0000000000 65535 f \n" + b"".join(b"%010d 00000 n \n" % p for p in pos) + b"trailer<</Size 6/Root 1 0 R>>\nstartxref\n%d\n%%%%EOF\n" % q


def docx(text):
    m = io.BytesIO()
    with zipfile.ZipFile(m, "w", zipfile.ZIP_DEFLATED) as z:
        z.writestr("[Content_Types].xml", '<?xml version="1.0"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/></Types>')
        z.writestr("_rels/.rels", '<?xml version="1.0"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="r1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/></Relationships>')
        z.writestr("word/document.xml", f'<?xml version="1.0"?><w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body><w:p><w:r><w:t>{text}</w:t></w:r></w:p></w:body></w:document>')
    return m.getvalue()


def bild(im, fmt, **k): m = io.BytesIO(); im.save(m, fmt, **k); return m.getvalue()
def exif(nr): e = Image.Exif(); e[0x0132] = e[0x9003] = f"2021:07:{1 + nr % 28:02d} 1{nr % 9}:2{nr % 9}:0{nr % 9}"; return e


def alle(ordner):
    os.makedirs(ordner, exist_ok=True); D = {}
    for i in range(8): D[f"foto{i + 1}.jpg"] = bild(landschaft(i), "JPEG", quality=88, exif=exif(i))
    k = landschaft(20, 640, 426)
    D.update({"bild.png": bild(k, "PNG"), "bild.gif": bild(k.convert("P", palette=Image.ADAPTIVE), "GIF"), "bild.bmp": bild(k, "BMP"), "bild.webp": bild(k, "WEBP"), "bild.tif": bild(k, "TIFF")})
    D["dokument.pdf"] = pdf("Datino test document"); D["brief.docx"] = docx("Datino test letter " * 200)
    m = io.BytesIO()
    with zipfile.ZipFile(m, "w") as z: z.writestr("notiz.txt", "Test " * 5000); z.writestr("bild.png", D["bild.png"])
    D["archiv.zip"] = m.getvalue()
    n = 44100 * 2; ton = b"".join(struct.pack("<h", int(9000 * math.sin(i * 0.06))) for i in range(n)); D["ton.wav"] = b"RIFF" + struct.pack("<I", 36 + len(ton)) + b"WAVEfmt " + struct.pack("<IHHIIHH", 16, 1, 1, 44100, 88200, 2, 16) + b"data" + struct.pack("<I", len(ton)) + ton
    for x, d in D.items(): open(os.path.join(ordner, x), "wb").write(d)
    try: import imageio_ffmpeg
    except ImportError: print("ohne Ton und Video (imageio-ffmpeg fehlt)"); return
    ff = imageio_ffmpeg.get_ffmpeg_exe(); q = ["-f", "lavfi", "-i", "testsrc2=size=640x360:rate=25:duration=6", "-f", "lavfi", "-i", "sine=duration=6"]
    for n, a in (("film.mp4", q + ["-c:v", "mpeg4", "-b:v", "2M"]), ("film.mkv", q + ["-c:v", "mpeg4", "-b:v", "2M"]), ("film.avi", q + ["-c:v", "mpeg4", "-b:v", "2M"]), ("ton.mp3", q[4:]), ("ton.flac", q[4:])):
        subprocess.run([ff, "-v", "error", "-y"] + a + [os.path.join(ordner, n)], check=True)


if __name__ == "__main__": alle(sys.argv[1]); print(len(os.listdir(sys.argv[1])), "Beispieldateien")
