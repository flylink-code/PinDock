param(
    [string]$OutputDir = ""
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
$SrcDir = Join-Path $RepoRoot "src\PinDock.ShellExtension"
$CppFile = Join-Path $SrcDir "PinDock.ShellExtension.cpp"
$DefFile = Join-Path $SrcDir "PinDock.ShellExtension.def"

if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $RepoRoot "artifacts\shell-extension"
}
New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null
$OutDll = Join-Path $OutputDir "PinDock.ShellExtension.dll"
$ObjFile = Join-Path $OutputDir "PinDock.ShellExtension.obj"

$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
if (-not (Test-Path $vswhere)) {
    throw "vswhere.exe not found. Visual Studio C++ build tools are required to compile PinDock.ShellExtension.dll."
}
$vsPath = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if ([string]::IsNullOrWhiteSpace($vsPath)) {
    throw "Visual Studio C++ x64 build tools (VC.Tools.x86.x64) not found."
}
$vcvars = Join-Path $vsPath "VC\Auxiliary\Build\vcvars64.bat"
if (-not (Test-Path $vcvars)) {
    throw "vcvars64.bat not found at $vcvars"
}

$cmd = "`"$vcvars`" >nul && cl.exe /nologo /utf-8 /std:c++17 /O2 /MT /EHsc /DUNICODE /D_UNICODE /LD `"$CppFile`" /Fo`"$ObjFile`" /Fe`"$OutDll`" /link /DEF:`"$DefFile`" /OPT:REF /OPT:ICF"
cmd.exe /c $cmd
if ($LASTEXITCODE -ne 0 -or -not (Test-Path $OutDll)) {
    throw "Failed to compile PinDock.ShellExtension.dll (exit code $LASTEXITCODE)."
}

# 清理中间产物，只保留 DLL
Get-ChildItem -Path $OutputDir -Include "*.obj","*.exp","*.lib" -Recurse | Remove-Item -Force -ErrorAction SilentlyContinue
$sizeKb = [Math]::Round((Get-Item $OutDll).Length / 1KB, 1)
Write-Host "==> Built PinDock.ShellExtension.dll ($sizeKb KB) -> $OutDll" -ForegroundColor Green
