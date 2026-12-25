param(
    [switch]$SkipCopy
)

$ErrorActionPreference = 'Stop'

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = Split-Path -Parent $scriptDir
$outDir = Join-Path $scriptDir 'bin\x64\Release'
$objDir = Join-Path $scriptDir 'obj\x64\Release'

New-Item -ItemType Directory -Force -Path $outDir | Out-Null
New-Item -ItemType Directory -Force -Path $objDir | Out-Null

# Locate vcvars64.bat
$vcvars = $null
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
if (Test-Path $vswhere) {
    $vsPath = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath 2>$null
    if ($vsPath) {
        $candidate = Join-Path $vsPath 'VC\Auxiliary\Build\vcvars64.bat'
        if (Test-Path $candidate) { $vcvars = $candidate }
    }
}
if (-not $vcvars) {
    $fallback = "C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\VC\Auxiliary\Build\vcvars64.bat"
    if (Test-Path $fallback) { $vcvars = $fallback }
}
if (-not $vcvars) {
    throw "未找到 MSVC x64 编译环境 (vcvars64.bat)。请安装 Microsoft.VisualStudio.Component.VC.Tools.x86.x64。"
}

Write-Host "Using vcvars64: $vcvars"

$tapSrc = Join-Path $scriptDir 'ToneLux.TaskbarTap\TaskbarTap.cpp'
$tapDef = Join-Path $scriptDir 'ToneLux.TaskbarTap\TaskbarTap.def'
$tapOut = Join-Path $outDir 'ToneLux.TaskbarTap.x64.dll'
$tapObj = Join-Path $objDir 'TaskbarTap.obj'
$tapInc = Join-Path $scriptDir 'Common'
$tapSelfInc = Join-Path $scriptDir 'ToneLux.TaskbarTap'

$hostSrc = Join-Path $scriptDir 'ToneLux.TaskbarHost\TaskbarHost.cpp'
$hostOut = Join-Path $outDir 'ToneLux.TaskbarHost.x64.exe'
$hostObj = Join-Path $objDir 'TaskbarHost.obj'

$buildCmd = @"
@echo off
call "$vcvars" >nul
if errorlevel 1 exit /b 1

echo [1/2] Compiling ToneLux.TaskbarTap.x64.dll ...
cl.exe /nologo /utf-8 /std:c++20 /O2 /MT /EHsc /W3 /DUNICODE /D_UNICODE /DWIN32_LEAN_AND_MEAN /DNOMINMAX /bigobj /I"$tapInc" /I"$tapSelfInc" /Fo"$tapObj" /c "$tapSrc"
if errorlevel 1 exit /b 2

link.exe /nologo /DLL /DEF:"$tapDef" /OUT:"$tapOut" /IMPLIB:"$objDir\ToneLux.TaskbarTap.x64.lib" /MACHINE:X64 "$tapObj" windowsapp.lib dxguid.lib ole32.lib oleaut32.lib user32.lib advapi32.lib dwmapi.lib
if errorlevel 1 exit /b 3

echo [2/2] Compiling ToneLux.TaskbarHost.x64.exe ...
cl.exe /nologo /utf-8 /std:c++20 /O2 /MT /EHsc /W3 /DUNICODE /D_UNICODE /DWIN32_LEAN_AND_MEAN /DNOMINMAX /I"$tapInc" /Fo"$hostObj" /c "$hostSrc"
if errorlevel 1 exit /b 4

link.exe /nologo /SUBSYSTEM:WINDOWS /OUT:"$hostOut" /MACHINE:X64 "$hostObj" shell32.lib user32.lib ole32.lib kernel32.lib advapi32.lib
if errorlevel 1 exit /b 5

echo Native x64 build succeeded.
"@

$cmdFile = Join-Path $objDir 'build_native.cmd'
Set-Content -Path $cmdFile -Value $buildCmd -Encoding ASCII

cmd.exe /c "`"$cmdFile`""
if ($LASTEXITCODE -ne 0) {
    throw "原生 x64 模块编译失败 (ExitCode=$LASTEXITCODE)"
}

if (-not $SkipCopy) {
    foreach ($cfg in @('Debug', 'Release')) {
        $dstDir = Join-Path $repoRoot "Build\$cfg\TaskbarTap"
        if (Test-Path (Join-Path $repoRoot "Build\$cfg")) {
            New-Item -ItemType Directory -Force -Path $dstDir | Out-Null
            foreach ($file in @($tapOut, $hostOut)) {
                $name = Split-Path -Leaf $file
                $dst = Join-Path $dstDir $name
                try {
                    Copy-Item -Path $file -Destination $dst -Force -ErrorAction Stop
                    Write-Host "Copied -> $dst"
                } catch {
                    Write-Warning "无法覆盖 $dst（可能正在被运行中的进程占用）: $($_.Exception.Message)"
                }
            }
        }
    }
}
