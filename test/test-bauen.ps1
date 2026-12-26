# Baut das Konsolen-Testprogramm in einen Ausgabeordner
param([string]$Out)
$root = Split-Path $PSScriptRoot
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$src = 'Native','Sources','Model','Ntfs','Fat','Carver','Scanner','Results','FastWriter','Recovery','Session' | ForEach-Object { "$root\src\$_.cs" }
& $csc /nologo /unsafe /optimize+ /platform:x64 /target:exe /codepage:65001 "/out:$Out\test.exe" "/win32manifest:$root\test\test.manifest" @src "$root\test\TestMain.cs" "$root\src\AssemblyInfo.cs"
exit $LASTEXITCODE
