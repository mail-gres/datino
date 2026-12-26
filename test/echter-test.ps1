# Prueft Datino an virtuellen Festplatten, die Windows selbst formatiert (braucht Administratorrechte).
# Echte Laufwerke bleiben unberuehrt: formatiert wird nur, wenn der Datentraeger nachweislich die hier angelegte Datei ist.
#   .vhd  verhaelt sich wie eine Magnetplatte, .vhdx wie eine SSD (leert Bereiche beim Formatieren, TRIM)
# Danach wertet echt-auswerten.py die Abbilder aus.
param([string]$Exe, [string]$Samples, [string]$Work, [string]$App)
$ErrorActionPreference = 'Stop'; $ProgressPreference = 'SilentlyContinue'
New-Item -ItemType Directory -Force $Work | Out-Null
$log = "$Work\echter-test.log"; Set-Content $log '' -Encoding UTF8
function Log($t) { Add-Content $log $t -Encoding UTF8; Write-Host $t }
Add-Type -TypeDefinition @'
using System; using System.IO; using System.Runtime.InteropServices; using Microsoft.Win32.SafeHandles;
public static class Roh {
  [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern SafeFileHandle CreateFile(string n, uint a, uint s, IntPtr p, uint c, uint f, IntPtr t);
  [DllImport("kernel32.dll", SetLastError = true)] static extern bool DeviceIoControl(SafeFileHandle h, uint c, IntPtr i, int il, IntPtr o, int ol, out int r, IntPtr ov);
  // Kopiert ein Laufwerk in eine Abbilddatei, ohne leere Bereiche zu speichern (unabhaengig vom Lesecode des Programms)
  public static long Abbild(string laufwerk, long laenge, string ziel) {
    long belegt = 0; int r; byte[] b = new byte[1 << 20];
    using (var h = CreateFile("\\\\.\\" + laufwerk, 0x80000000, 7, IntPtr.Zero, 3, 0, IntPtr.Zero)) {
      if (h.IsInvalid) throw new IOException("Fehler " + Marshal.GetLastWin32Error());
      using (var q = new FileStream(h, FileAccess.Read, 1 << 20)) using (var z = new FileStream(ziel, FileMode.CreateNew)) {
        DeviceIoControl(z.SafeFileHandle, 0x900C4, IntPtr.Zero, 0, IntPtr.Zero, 0, out r, IntPtr.Zero); z.SetLength(laenge);
        for (long p = 0; p < laenge; p += b.Length) {
          int n = q.Read(b, 0, (int)Math.Min(b.Length, laenge - p)); if (n <= 0) break; bool leer = true;
          for (int i = 0; i < n; i++) if (b[i] != 0) { leer = false; break; }
          if (!leer) { z.Position = p; z.Write(b, 0, n); belegt += n; }
        } } }
    return belegt;
  }
}
'@
function Formatieren($part, $fs, $name) {
    $nr = (Get-DiskImage -ImagePath $script:vhd).Number; $d = Get-Disk -Number $part.DiskNumber
    if ($null -eq $nr -or $part.DiskNumber -ne $nr -or $d.Location -ne $script:vhd -or $d.BusType -ne 'File Backed Virtual' -or $d.Size -gt 5GB) { throw 'Sicherheitspruefung: das ist nicht die Testplatte' }
    $part | Format-Volume -FileSystem $fs -NewFileSystemLabel $name -Force -Confirm:$false | Out-Null
}
function Runde($typ, $alt, $neu) {
    $id = "$typ-$alt-$neu"; $script:vhd = "$Work\drtest-$id." + $(if ($typ -eq 'HDD') { 'vhd' } else { 'vhdx' }); $angelegt = $false
    try {
        if (Test-Path $vhd) { throw "$vhd gibt es schon" }
        Set-Content "$Work\dp.txt" "create vdisk file=`"$vhd`" maximum=4608 type=expandable" -Encoding Default
        $o = diskpart /s "$Work\dp.txt"; if ($LASTEXITCODE) { throw "diskpart: $($o -join ' ')" }; $angelegt = $true
        Mount-DiskImage -ImagePath $vhd -NoDriveLetter | Out-Null
        $nr = (Get-DiskImage -ImagePath $vhd).Number; $d = Get-Disk -Number $nr
        if ($d.Location -ne $vhd -or $d.PartitionStyle -ne 'RAW') { throw 'Sicherheitspruefung: neue Testplatte nicht eindeutig erkannt' }
        Initialize-Disk -Number $nr -PartitionStyle MBR
        $part = New-Partition -DiskNumber $nr -UseMaximumSize
        Formatieren $part $alt 'DRALT'
        $belegt = [IO.DriveInfo]::GetDrives().Name | ForEach-Object { $_.Substring(0, 1) }
        $l = 'R', 'T', 'V', 'W', 'Y' | Where-Object { $belegt -notcontains $_ } | Select-Object -First 1
        $part | Set-Partition -NewDriveLetter $l; $part = Get-Partition -DriveLetter $l
        foreach ($x in 'Fotos\Urlaub 2021', 'Dokumente & Verträge', 'Videos\Größe') { New-Item -ItemType Directory -Force "${l}:\$x" | Out-Null }
        1..300 | ForEach-Object { [IO.File]::WriteAllText("${l}:\Dokumente & Verträge\Notiz $_.txt", "Notiz Nummer $_ aus Runde $id") }
        foreach ($k in 1..4) { foreach ($s in Get-ChildItem $Samples -File) {
            $x = if ($s.Extension -eq '.jpg') { 'Fotos\Urlaub 2021' } elseif ($s.Extension -in '.mp4', '.mkv', '.webm') { 'Videos\Größe' } else { 'Dokumente & Verträge' }
            Copy-Item $s.FullName "${l}:\$x\$k $($s.Name)" } }
        $soll = Get-ChildItem "${l}:\" -Recurse -File | ForEach-Object { [pscustomobject]@{ path = $_.FullName.Substring(3); size = $_.Length; sha = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA1).Hash.ToLower() } }
        [IO.File]::WriteAllText("$Work\$id.soll.json", (ConvertTo-Json @($soll)), (New-Object Text.UTF8Encoding $false))
        Write-VolumeCache -DriveLetter $l
        Formatieren $part $neu 'DRNEU'
        Log "=== $id"; & $Exe test "laufwerk:$l" "$Work\$id" deep | ForEach-Object { Log "    $_" }
        Log ('    Abbild: {0:N0} MB mit Inhalt' -f ([Roh]::Abbild("${l}:", $part.Size, "$Work\$id.img") / 1MB))
    } catch { Log "FEHLER in ${id}: $_ (Zeile $($_.InvocationInfo.ScriptLineNumber))" }
    finally {
        if ($angelegt) {
            try { Dismount-DiskImage -ImagePath $vhd | Out-Null } catch { Log "Abhaengen: $_" }
            Start-Sleep -Milliseconds 500; try { Remove-Item $vhd -Force } catch { Log "Loeschen: $_" }
        }
    }
}
try {
    [Console]::OutputEncoding = [Text.Encoding]::UTF8
    & $Exe drives | ForEach-Object { Log $_ }
    if ($App) {
        $p = Start-Process $App -PassThru; $n = 0
        while ($n++ -lt 50 -and -not $p.HasExited -and $p.MainWindowTitle -eq '') { Start-Sleep -Milliseconds 200; $p.Refresh() }
        Start-Sleep 2; $p.Refresh(); Log "Programm mit Administratorrechten: Fenster '$($p.MainWindowTitle)', reagiert: $($p.Responding)"
        $null = $p.CloseMainWindow(); if (-not $p.WaitForExit(5000)) { $p.Kill(); Log 'Programm musste beendet werden' }
    }
    foreach ($typ in 'HDD', 'SSD') { foreach ($r in @(@('NTFS', 'NTFS'), @('NTFS', 'exFAT'), @('exFAT', 'exFAT'), @('FAT32', 'FAT32'))) { Runde $typ $r[0] $r[1] } }
} catch { Log "FEHLER: $_ (Zeile $($_.InvocationInfo.ScriptLineNumber))" }
Log 'FERTIG'
