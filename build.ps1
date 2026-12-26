# Builds Datino.exe with the C# compiler that is part of Windows (.NET Framework 4.8). No downloads needed.
#   .\build.ps1                      -> build\Datino.exe
#   .\build.ps1 -Out folder          -> folder\Datino.exe
#   .\build.ps1 -UiTest -Out folder  -> folder\uitest.exe, a test build that clicks through all pages by itself
param([switch]$UiTest, [string]$Out = "$PSScriptRoot\build")
$fw = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
$src = Get-ChildItem "$PSScriptRoot\src\*.cs" | ForEach-Object FullName
New-Item -ItemType Directory -Force $Out | Out-Null
$a = '/nologo', '/unsafe', '/optimize+', '/platform:x64', '/codepage:65001', "/lib:$fw\WPF", '/r:WindowsBase.dll', '/r:PresentationCore.dll', '/r:PresentationFramework.dll', '/r:System.Xaml.dll',
     "/win32icon:$PSScriptRoot\src\app.ico", "/win32manifest:$PSScriptRoot\src\app.manifest", "/resource:$PSScriptRoot\src\MainWindow.xaml,MainWindow.xaml", "/resource:$PSScriptRoot\src\app.ico,app.ico", "/resource:$PSScriptRoot\src\logo.png,logo.png"
if ($UiTest) { $src += "$PSScriptRoot\test\UiTest.cs"; $a += '/define:UITEST', '/target:exe', "/out:$Out\uitest.exe" }
else { $a += '/target:winexe', "/out:$Out\Datino.exe" }
& "$fw\csc.exe" @a @src
exit $LASTEXITCODE
