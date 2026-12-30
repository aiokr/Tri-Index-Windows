# Build only by default: never stop an existing tray during development.
param([switch]$Install, [switch]$Test)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { throw 'Windows .NET Framework C# compiler missing' }
$outDir = Join-Path $root 'bin'
New-Item -ItemType Directory -Force -Path $outDir | Out-Null
$exe = Join-Path $outDir 'TriPressWin.exe'
$icon = Join-Path $root 'TriIndex.ico'
$sources = @((Join-Path $root 'TriPressWin.cs'))
$refs = @('/reference:System.Windows.Forms.dll','/reference:System.Drawing.dll','/reference:System.Net.Http.dll','/reference:System.Security.dll','/reference:System.Web.Extensions.dll')
& $csc /nologo /langversion:5 /target:winexe /optimize+ /warn:4 "/win32icon:$icon" "/resource:$icon,TriPressWin.TriIndex.ico" "/out:$exe" @refs @sources
if ($LASTEXITCODE -ne 0) { throw 'Application compilation failed' }
Write-Host "Built: $exe"
if ($Test) {
    $testExe = Join-Path $outDir 'TriPressTests.exe'
    & $csc /nologo /langversion:5 /target:exe /main:TriPressWin.TriPressTests "/resource:$icon,TriPressWin.TriIndex.ico" "/out:$testExe" @refs @sources (Join-Path $root 'TriPressTests.cs')
    if ($LASTEXITCODE -ne 0) { throw 'Test compilation failed' }
    & $testExe
    if ($LASTEXITCODE -ne 0) { throw 'Offline tests failed' }
}
if ($Install) {
    # Restore the real TriPress product identity. Never kill apps, remove old installs, or touch data.
    $installDir = Join-Path $env:LOCALAPPDATA 'Programs\TriPress'
    $installed = Join-Path $installDir 'TriPressWin.exe'
    if (Get-Process TriPressWin,MemoTray -ErrorAction SilentlyContinue) { throw 'Exit the existing TriPress or Memos tray from its menu before installing; this script never kills it.' }
    New-Item -ItemType Directory -Force -Path $installDir | Out-Null
    if (Test-Path -LiteralPath $installed) { Copy-Item -LiteralPath $installed -Destination ($installed + '.before-' + [guid]::NewGuid().ToString('N') + '.bak') }
    Copy-Item -LiteralPath $exe -Destination $installed -Force
    $startMenu = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs'
    $productName = 'TriPress ' + [char]0x5c0f + [char]0x5de5 + [char]0x5177 + ' for Win'
    $lnk = Join-Path $startMenu ($productName + '.lnk')
    $shell = New-Object -ComObject WScript.Shell
    $shortcut = $shell.CreateShortcut($lnk)
    $shortcut.TargetPath = $installed
    $shortcut.WorkingDirectory = $installDir
    $shortcut.Description = 'TriPress: notes and tag completion'
    $shortcut.Save()
    Write-Host "Installed: $installed (not started)"
}
