# Durchsucht die Test-Abbilder gleichzeitig (hoechstens 4) und vergleicht die Ergebnisse mit den Soll-Listen
param([string]$Exe, [string]$Img, [string]$Out, [string[]]$Only, [int]$Parallel = 4)
$env:PYTHONUTF8 = '1'
$names = Get-ChildItem $Img -Filter *.img | ForEach-Object BaseName | Where-Object { -not $Only -or $Only -contains $_ }
$run = @(); $queue = [Collections.Queue]::new([string[]]$names)
while ($queue.Count -or ($run | Where-Object { -not $_.P.HasExited })) {
    while ($queue.Count -and @($run | Where-Object { -not $_.P.HasExited }).Count -lt $Parallel) {
        $n = $queue.Dequeue(); $z = "$Out\$n"
        if (Test-Path -LiteralPath "\\?\$z") { cmd /c rmdir /s /q "\\?\$z" }
        $mode = if ($n -like '*geloescht') { 'quick' } else { 'deep' }
        $p = Start-Process $Exe -ArgumentList 'test', "`"$Img\$n.img`"", "`"$z`"", $mode -RedirectStandardOutput "$Out\$n.log" -NoNewWindow -PassThru
        $null = $p.Handle; $run += [pscustomobject]@{ N = $n; P = $p }
    }
    Start-Sleep -Milliseconds 200
}
foreach ($r in $run) {
    "=== $($r.N)  (Code $($r.P.ExitCode))"
    Get-Content "$Out\$($r.N).log" -Encoding UTF8
    if (Test-Path "$Out\$($r.N).liste.txt") { py "$PSScriptRoot\pruefen.py" "$Img\$($r.N).soll.json" "$Out\$($r.N)" }
}
