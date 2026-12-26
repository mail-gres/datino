<p align="center"><img src="docs/logo.png" width="180" alt="Datino logo: a smiling document in a lifebuoy"></p>

# Datino File Recovery (Beta)

Datino File Recovery finds files on formatted or damaged drives and copies them to another drive. It runs on Windows, is a single small EXE and needs no installation.

> **Beta version, use at your own risk.** Datino may contain errors. There is no guarantee that files will be found or that recovered files are complete. To the extent permitted by law, the author accepts no liability for lost data or any other damage. If your data is irreplaceable, contact a professional data recovery service first.

![Scan results with folders, files and a preview](docs/results.png)

## Features

- **Brings back names and folders** from NTFS, FAT32 and exFAT drives after a quick format, as far as the old file lists still exist
- **Finds files by their content** when the file list is gone: photos including RAW, videos, music, documents and archives
- **Never writes to the scanned drive** and refuses to save there
- **Shows the condition** of every file (good, uncertain or damaged) and a preview of pictures and text files
- **Can be interrupted:** results can be viewed during the scan, and a scan can be continued later
- **Works offline:** nothing is sent over the internet

## Download and use

1. Download the ZIP file from the [**Releases** page](../../releases) and extract it.
2. Start `Datino.exe` and confirm the Windows prompt. Reading a drive directly requires administrator rights.
3. Choose the drive, scan it, select your files and save them to **another** drive.

The "How it works" tab in the program explains each step. The ZIP file also contains a guide (`Guide.html`).

![The “How it works” tab with the four steps](docs/how-it-works.png)

**Don't save anything else to the drive you want to recover.** Every new file can overwrite an old one for good.

### Windows shows a warning

The EXE isn't digitally signed, so Windows SmartScreen or your antivirus program may warn you. You can compare the SHA-256 checksum with the one on the release page, or build the program yourself from the source code.

## Requirements

- 64-bit Windows 11, or Windows 10 version 1903 or later
- .NET Framework 4.8 (included in these versions)
- A second drive with enough free space

So far, Datino has only been tested on Windows 11.

## What it can't do

- Recover drives that were fully formatted (without "Quick Format"): Windows has overwritten everything with zeros.
- Recover much from many SSDs, because they often erase formatted areas by themselves (TRIM).
- Put files back together that were stored in several pieces if their file list entry is gone.
- Restore names and folders from Mac and Linux drives. Files on them are found by content only.

## Support this project

Datino is free and has no paid features. If it helped you, you can [support the project via PayPal](https://www.paypal.biz/datinofilerecover) with a voluntary payment.

## Build it yourself

You don't need Visual Studio or any downloads. The C# compiler that comes with Windows is enough:

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

The result is `build\Datino.exe`.

## Tests

The tests create disk images, format them, recover the files and compare every file with the original. They need Python 3 with Pillow (and `imageio-ffmpeg` for audio and video samples) and about 20 GB of free space.

```powershell
mkdir $env:TEMP\dr\img, $env:TEMP\dr\out
py test\beispiele.py $env:TEMP\dr\samples
py test\abbilder.py $env:TEMP\dr\img $env:TEMP\dr\samples
powershell -ExecutionPolicy Bypass -File test\test-bauen.ps1 -Out $env:TEMP\dr
powershell -ExecutionPolicy Bypass -File test\alle-tests.ps1 -Exe $env:TEMP\dr\test.exe -Img $env:TEMP\dr\img -Out $env:TEMP\dr\out
```

Comments in the source code and the test tools are in German.

## License

© 2026 Alexander Gresbek. Released under the [MIT License](LICENSE).

This project isn't affiliated with other apps or services named Datino.
