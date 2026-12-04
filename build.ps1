# Builds VN Hook Translator into .\dist
#   powershell -ExecutionPolicy Bypass -File build.ps1 [-Out <folder>] [-Zip] [-LunaDir <LunaTranslator_x64 folder>]
# Needs: Visual Studio or the VS Build Tools (for the Roslyn C# compiler). The text-hook binaries are in lib\luna;
# pass -LunaDir to take them from a LunaTranslator_x64 install instead. The result runs on any Windows 10/11 PC
# (.NET Framework 4.8 and the Edge WebView2 Runtime). -Zip also writes VNHookTranslator.zip next to the output folder.
# The Learning page needs the UniDic dictionary: it is downloaded once into deps\unidic (46 MB) and shipped in unidic\.
param(
    [string]$LunaDir = "",
    [string]$Out = "",
    [switch]$Zip
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$dist = if ($Out) { $Out } else { Join-Path $root 'dist' }
$fw = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
$wv2 = Join-Path $root 'lib\webview2'

# Find the Roslyn C# compiler: vswhere first, then a folder search.
$csc = $null
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
if (Test-Path $vswhere) {
    $csc = & $vswhere -latest -products * -requires Microsoft.Component.MSBuild -find 'MSBuild\**\Roslyn\csc.exe' | Select-Object -First 1
}
if (-not $csc) {
    $csc = Get-ChildItem "C:\Program Files\Microsoft Visual Studio", "C:\Program Files (x86)\Microsoft Visual Studio" -Recurse -Filter csc.exe -ErrorAction SilentlyContinue |
           Where-Object { $_.FullName -like '*\Roslyn\csc.exe' } | Select-Object -First 1 -ExpandProperty FullName
}
if (-not $csc) { throw "Roslyn csc.exe not found - install Visual Studio or the VS Build Tools." }

New-Item -ItemType Directory -Force $dist | Out-Null
$sources = Get-ChildItem (Join-Path $root 'src') -Filter *.cs | ForEach-Object { $_.FullName }
$refs = ('System.dll', 'System.Core.dll', 'System.Drawing.dll', 'System.Windows.Forms.dll' | ForEach-Object { "-r:$fw\$_" }) +
        ('Microsoft.Web.WebView2.Core.dll', 'Microsoft.Web.WebView2.WinForms.dll' | ForEach-Object { "-r:$wv2\$_" })

& $csc -nologo -noconfig -target:winexe -platform:x64 -optimize+ -unsafe+ -langversion:latest -warn:4 -nowarn:1591 `
    "-out:$dist\VNHookTranslator.exe" "-win32manifest:$root\app.manifest" "-win32icon:$root\app.ico" "-resource:$root\app.ico,VNHook.app.ico" @refs @sources
if ($LASTEXITCODE -ne 0) { throw "Compile failed" }

# Edge WebView2 SDK: the window's interface is a web page.
Copy-Item "$wv2\Microsoft.Web.WebView2.Core.dll", "$wv2\Microsoft.Web.WebView2.WinForms.dll", "$wv2\WebView2Loader.dll" $dist -Force

# The interface itself (HTML, CSS, JS, fonts). Replaced as a whole so removed files don't linger.
$ui = Join-Path $dist 'ui'
if (Test-Path $ui) { Remove-Item $ui -Recurse -Force }
Copy-Item (Join-Path $root 'src\ui') $ui -Recurse -Force

# Text-hook binaries from LunaTranslator, plus the MSVC runtime LunaHost64.dll needs.
$luna = Join-Path $dist 'luna'
New-Item -ItemType Directory -Force $luna | Out-Null
if ($LunaDir) {
    $copy = @(
        "files\LunaHook\LunaHost64.dll", "files\LunaHook\LunaHook32.dll", "files\LunaHook\LunaHook64.dll",
        "files\LunaHook\LunaTmpFontLoader.dll", "files\LunaSubprocess32.exe", "files\LunaSubprocess64.exe",
        "files\runtime3.13-64\msvcp140.dll", "files\runtime3.13-64\vcruntime140.dll", "files\runtime3.13-64\vcruntime140_1.dll",
        "files\lang\en.json"
    )
    foreach ($f in $copy) {
        $src = Join-Path $LunaDir $f
        if (-not (Test-Path $src)) { throw "Missing $src - point -LunaDir at your LunaTranslator_x64 folder." }
        Copy-Item $src $luna -Force
    }
} else {
    Copy-Item (Join-Path $root 'lib\luna\*') $luna -Recurse -Force
}
# UniDic (a MeCab dictionary) for the Learning page: readings and word types, offline.
$dic = Join-Path $root 'deps\unidic'
$dicFiles = 'sys.dic', 'matrix.bin', 'char.bin', 'unk.dic', 'dicrc', 'COPYING', 'BSD'
if (-not (Test-Path (Join-Path $dic 'sys.dic'))) {
    $dl = Join-Path $root 'deps\download'
    New-Item -ItemType Directory -Force $dl, $dic | Out-Null
    $zipFile = Join-Path $dl 'unidic-mecab-2.1.2_bin.zip'
    if (-not (Test-Path $zipFile)) {
        Write-Host "Downloading UniDic 2.1.2 (46 MB)..."
        [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
        Invoke-WebRequest 'https://clrd.ninjal.ac.jp/unidic_archive/cwj/2.1.2/unidic-mecab-2.1.2_bin.zip' -OutFile $zipFile -UseBasicParsing
    }
    $unz = Join-Path $dl 'unz'
    if (Test-Path $unz) { Remove-Item $unz -Recurse -Force }
    Expand-Archive $zipFile -DestinationPath $unz -Force
    $inner = Get-ChildItem $unz -Recurse -Filter sys.dic | Select-Object -First 1
    if (-not $inner) { throw "The UniDic download has no sys.dic" }
    foreach ($f in $dicFiles) { Copy-Item (Join-Path $inner.DirectoryName $f) $dic -Force }
    Remove-Item $unz -Recurse -Force
}
$dicOut = Join-Path $dist 'unidic'
New-Item -ItemType Directory -Force $dicOut | Out-Null
foreach ($f in $dicFiles) {
    $src = Get-Item (Join-Path $dic $f)
    $dst = Join-Path $dicOut $f
    # 260 MB in all: copied only when it changed
    if (-not (Test-Path $dst) -or (Get-Item $dst).Length -ne $src.Length) { Copy-Item $src.FullName $dst -Force }
}

Write-Host "Built $dist\VNHookTranslator.exe"

if ($Zip) {
    $zipPath = Join-Path (Split-Path -Parent $dist) 'VNHookTranslator.zip'
    if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
    # Only the program files: never a local data\ or exports\ folder (settings, translations).
    $items = Get-ChildItem $dist | Where-Object { $_.Name -notin 'data', 'exports' } | ForEach-Object { $_.FullName }
    Compress-Archive -Path $items -DestinationPath $zipPath
    Write-Host "Zipped $zipPath"
}
