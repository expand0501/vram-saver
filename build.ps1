<#
  Builds VRAM Saver with the C# compiler that ships with Windows (.NET Framework 4.8). Nothing to install.
  texconv.exe (the encoder ATAK ships, see third_party\atak\README.md), the window layout and the license texts are
  embedded, so the exe is the whole program.

  Usage (from this folder):
    powershell -ExecutionPolicy Bypass -File build.ps1            # VRAM Saver.exe
    powershell -ExecutionPolicy Bypass -File build.ps1 -Test -Mods "<MO2 mods folder>"   # engine tests on copies of real mods
    ... build.ps1 -Findings             # every bug of the reviews once more; needs no GAMMA, under a minute
    ... build.ps1 -Fuzz 60              # random tests (tests\Fuzz*.cs), this many seconds, several at once
    ... build.ps1 -UiTestExe <path>     # builds the window test (tests\UiTest.cs says how to run it)
#>
param([switch]$Test, [switch]$Findings, [int]$Fuzz, [string]$UiTestExe, [string]$OutFile, [string]$Mods)
$ErrorActionPreference = 'Stop'
# Inside Expand's modding workspace test files go to its reports\ and the mods folder is known; a lone clone uses its own.
$ws = Join-Path $PSScriptRoot '..\..\workspace.paths.json'
$reports = if (Test-Path $ws) { Join-Path $PSScriptRoot '..\..\reports' } else { Join-Path $PSScriptRoot 'reports' }
$fw = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$csc = Join-Path $fw 'csc.exe'
if (-not (Test-Path $csc)) { throw ".NET Framework 4 C# compiler not found ($csc)." }
$src = Join-Path $PSScriptRoot 'src'
$atak = Join-Path $PSScriptRoot 'third_party\atak'
$files = @(Get-ChildItem -LiteralPath $src -Filter '*.cs' | ForEach-Object { $_.FullName })
$opt = @('/nologo', '/optimize+', '/platform:x64', '/codepage:65001', '/utf8output', '/warn:4',
    '/r:System.Web.Extensions.dll', '/r:System.Management.dll', '/r:System.Core.dll', "/lib:$fw,$fw\WPF",
    '/r:PresentationCore.dll', '/r:PresentationFramework.dll', '/r:WindowsBase.dll', '/r:System.Xaml.dll', '/r:System.Windows.Forms.dll',
    "/resource:$atak\bin\texconv.exe,texconv.exe", "/resource:$atak\licenses\texconv-LICENSES.txt,licenses.txt",
    "/resource:$src\Ui.xaml,Ui.xaml", "/resource:$src\Theme.xaml,Theme.xaml", '/r:System.Drawing.dll')
if ($Test -or $Findings -or $Fuzz) {
    $dir = Join-Path $reports ('vram-saver-test\' + (Get-Date -Format 'yyyyMMdd-HHmmss-fff'))
    New-Item -ItemType Directory -Force $dir | Out-Null
    $dir = (Resolve-Path $dir).Path
}
function Build-Test([string]$Name) {
    & $csc $opt /target:exe "/main:VramSaver.$Name" "/out:$dir\$Name.exe" $files (Join-Path $PSScriptRoot "tests\$Name.cs") (Join-Path $PSScriptRoot 'tests\FuzzGen.cs') | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
}
if ($Findings) {
    Build-Test 'Findings'
    [Console]::OutputEncoding = [Text.Encoding]::UTF8
    & "$dir\Findings.exe" "$dir\f"
    exit $LASTEXITCODE
}
if ($Fuzz) {
    'FuzzEngine', 'FuzzPacks', 'FuzzWindow' | ForEach-Object { Build-Test $_ }
    $first = Get-Random -Maximum 100000
    $run = @([pscustomobject]@{ Name = 'FuzzEngine'; Dir = "$dir\e"; Rest = "$Fuzz $first" })
    foreach ($k in 0..2) { foreach ($t in 'FuzzPacks', 'FuzzWindow') { $run += [pscustomobject]@{ Name = $t; Dir = "$dir\$t$k"; Rest = "$($first + $k * 1000) $Fuzz" } } }
    $n = 0
    $jobs = foreach ($r in $run) {
        $n++; New-Item -ItemType Directory -Force $r.Dir | Out-Null
        $p = Start-Process "$dir\$($r.Name).exe" "`"$($r.Dir)`" $($r.Rest)" -NoNewWindow -PassThru -RedirectStandardOutput "$dir\$n-$($r.Name).txt"; $null = $p.Handle; $p
    }
    $jobs | Wait-Process
    [Console]::OutputEncoding = [Text.Encoding]::UTF8
    Get-ChildItem $dir -Filter '*.txt' | ForEach-Object { "== $($_.Name)"; Get-Content $_.FullName -Encoding UTF8 | Where-Object { $_ -notmatch '^\d+ (did|log) ' } }
    exit @($jobs | Where-Object { $_.ExitCode -ne 0 }).Count
}
if ($Test) {
    if (-not $Mods) {
        if (-not (Test-Path $ws)) { throw 'Say which mods folder to copy from: -Mods "<MO2 mods folder>"' }
        $Mods = Join-Path (Get-Content -LiteralPath $ws -Raw | ConvertFrom-Json).mo2 'mods'
    }
    $exe = Join-Path $dir 'Test.exe'
    $engine = @($files | Where-Object { (Split-Path $_ -Leaf) -notin 'Ui.cs' })
    & $csc $opt /target:exe "/out:$exe" $engine (Join-Path $PSScriptRoot 'tests\Test.cs')
    if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
    [Console]::OutputEncoding = [Text.Encoding]::UTF8
    & $exe (Join-Path $dir 'mo2') $Mods
    exit $LASTEXITCODE
}
if ($UiTestExe) {
    & $csc $opt /target:exe /main:VramSaver.UiTest "/out:$UiTestExe" $files (Join-Path $PSScriptRoot 'tests\UiTest.cs')
    if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
    exit 0
}
$out = if ($OutFile) { [IO.Path]::GetFullPath($OutFile) } else { Join-Path $PSScriptRoot 'VRAM Saver.exe' }
& $csc $opt /target:winexe "/out:$out" "/win32manifest:$src\app.manifest" "/win32icon:$src\app.ico" $files
if ($LASTEXITCODE -ne 0) { throw "Build failed (csc exit code $LASTEXITCODE)." }
Write-Host "Built $out"
