param(
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64",
    [string]$Version = ""
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
$AppProj = Join-Path $RepoRoot "src\PinDock\PinDock.csproj"
$SetupProj = Join-Path $RepoRoot "installer\PinDock.Setup\PinDock.Setup.csproj"

if ([string]::IsNullOrWhiteSpace($Version)) {
    [xml]$csprojXml = Get-Content $AppProj
    $Version = ($csprojXml.Project.PropertyGroup.Version | Select-Object -First 1)
    if ([string]::IsNullOrWhiteSpace($Version)) { $Version = "0.1.0" }
}

Write-Host "==> [1/4] Publishing PinDock v$Version ($Configuration / $Runtime)..." -ForegroundColor Cyan
$PublishDir = Join-Path $RepoRoot "artifacts\publish"
if (Test-Path $PublishDir) { Remove-Item -Recurse -Force $PublishDir }

dotnet publish $AppProj `
    -c $Configuration `
    -r $Runtime `
    --self-contained false `
    -p:Version=$Version `
    -p:DebugType=none `
    -p:DebugSymbols=false `
    -o $PublishDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for PinDock." }

Write-Host "==> [1.5/4] Building Win11 Shell Extension DLL & Sparse MSIX..." -ForegroundColor Cyan
$ShellExtScript = Join-Path $PSScriptRoot "build-shell-extension.ps1"
& $ShellExtScript -OutputDir $PublishDir
if ($LASTEXITCODE -ne 0) { throw "Failed to build PinDock.ShellExtension.dll." }

$FourPartVersion = if ($Version.Split('.').Count -eq 3) { "$Version.0" } else { $Version }
$SparseTemplate = Join-Path $RepoRoot "installer\msix\SparsePackage.appxmanifest"
$AssetsDir = Join-Path $RepoRoot "installer\msix\Assets"
$PublishAssets = Join-Path $PublishDir "Assets"
New-Item -ItemType Directory -Force -Path $PublishAssets | Out-Null
Copy-Item -Path (Join-Path $AssetsDir "*.png") -Destination $PublishAssets -Force

$sparseXml = Get-Content $SparseTemplate -Raw -Encoding UTF8
$sparseXml = $sparseXml.Replace("__PUBLISHER_ID__", "CN=flylink")
$sparseXml = $sparseXml.Replace("__PUBLISHER_DISPLAY_NAME__", "flylink")
$sparseXml = $sparseXml.Replace("__VERSION__", $FourPartVersion)

$ShellMenuDir = Join-Path $PublishDir "ShellMenu"
New-Item -ItemType Directory -Force -Path $ShellMenuDir | Out-Null
New-Item -ItemType Directory -Force -Path (Join-Path $ShellMenuDir "Assets") | Out-Null
Copy-Item -Path (Join-Path $AssetsDir "*.png") -Destination (Join-Path $ShellMenuDir "Assets") -Force
Set-Content -Path (Join-Path $ShellMenuDir "AppxManifest.xml") -Value $sparseXml -Encoding UTF8

$MakeAppx = Get-ChildItem "C:\Program Files (x86)\Windows Kits\10\bin\*\x64\makeappx.exe" -ErrorAction SilentlyContinue |
    Sort-Object FullName -Descending |
    Select-Object -First 1
$SignTool = Get-ChildItem "C:\Program Files (x86)\Windows Kits\10\bin\*\x64\signtool.exe" -ErrorAction SilentlyContinue |
    Sort-Object FullName -Descending |
    Select-Object -First 1

if ($MakeAppx) {
    $SparseMsix = Join-Path $PublishDir "PinDock.Sparse.msix"
    & $MakeAppx.FullName pack /d $ShellMenuDir /p $SparseMsix /nv /o | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "makeappx.exe failed to pack PinDock.Sparse.msix." }

    if ($SignTool) {
        $CertDir = Join-Path $RepoRoot "artifacts\cert"
        New-Item -ItemType Directory -Force -Path $CertDir | Out-Null
        $PfxPath = Join-Path $CertDir "PinDockShellMenu.pfx"
        $CerOutPath = Join-Path $PublishDir "PinDock.ShellMenu.cer"
        $CertPassPlain = "PinDock-Sparse-Local-Sign"
        $CertPassSecure = ConvertTo-SecureString -String $CertPassPlain -Force -AsPlainText

        if (-not (Test-Path $PfxPath)) {
            $cert = New-SelfSignedCertificate `
                -Type Custom `
                -Subject "CN=flylink" `
                -KeyUsage DigitalSignature `
                -FriendlyName "PinDock Shell Menu Signing" `
                -CertStoreLocation "Cert:\CurrentUser\My" `
                -TextExtension @("2.5.29.37={text}1.3.6.1.5.5.7.3.3", "2.5.29.19={text}") `
                -NotAfter (Get-Date).AddYears(10)
            Export-PfxCertificate -Cert $cert -FilePath $PfxPath -Password $CertPassSecure | Out-Null
            Export-Certificate -Cert $cert -FilePath (Join-Path $CertDir "PinDock.ShellMenu.cer") | Out-Null
        }
        elseif (-not (Test-Path (Join-Path $CertDir "PinDock.ShellMenu.cer"))) {
            $loaded = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2($PfxPath, $CertPassPlain)
            [System.IO.File]::WriteAllBytes((Join-Path $CertDir "PinDock.ShellMenu.cer"), $loaded.Export([System.Security.Cryptography.X509Certificates.X509ContentType]::Cert))
        }

        Copy-Item -Path (Join-Path $CertDir "PinDock.ShellMenu.cer") -Destination $CerOutPath -Force
        & $SignTool.FullName sign /fd SHA256 /f $PfxPath /p $CertPassPlain $SparseMsix | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "signtool.exe failed to sign PinDock.Sparse.msix." }
        Write-Host "==> Signed PinDock.Sparse.msix with CN=flylink certificate" -ForegroundColor Green
    }
}

Write-Host "==> [2/4] Packing payload archive..." -ForegroundColor Cyan
$PayloadZip = Join-Path $RepoRoot "installer\PinDock.Setup\payload.zip"
if (Test-Path $PayloadZip) { Remove-Item -Force $PayloadZip }
Compress-Archive -Path (Join-Path $PublishDir "*") -DestinationPath $PayloadZip -CompressionLevel Optimal

Write-Host "==> [3/4] Compiling installer package PinDock-Setup-$Version.exe..." -ForegroundColor Cyan
$DistDir = Join-Path $RepoRoot "dist"
New-Item -ItemType Directory -Force -Path $DistDir | Out-Null
$SetupStaging = Join-Path $RepoRoot "artifacts\setup-publish"
if (Test-Path $SetupStaging) { Remove-Item -Recurse -Force $SetupStaging }

dotnet publish $SetupProj `
    -c $Configuration `
    -r $Runtime `
    --self-contained false `
    -p:PublishSingleFile=true `
    -p:Version=$Version `
    -p:DebugType=none `
    -p:DebugSymbols=false `
    -o $SetupStaging
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for PinDock.Setup." }

$SourceSetupExe = Join-Path $SetupStaging "PinDock-Setup.exe"
$TargetInstaller = Join-Path $DistDir "PinDock-Setup-$Version.exe"
Copy-Item -Force $SourceSetupExe $TargetInstaller

$Sha256 = [System.Security.Cryptography.SHA256]::Create()
$InstallerStream = [System.IO.File]::OpenRead($TargetInstaller)
try {
    $HashBytes = $Sha256.ComputeHash($InstallerStream)
} finally {
    $InstallerStream.Dispose()
    $Sha256.Dispose()
}
$InstallerHash = (-join ($HashBytes | ForEach-Object { $_.ToString("x2") })).ToUpperInvariant()
$HashFile = "$TargetInstaller.sha256"
Set-Content -Path $HashFile -Value "$InstallerHash  $(Split-Path -Leaf $TargetInstaller)" -Encoding ASCII

# Clean up temporary payload.zip
if (Test-Path $PayloadZip) { Remove-Item -Force $PayloadZip }

$FileInfo = Get-Item $TargetInstaller
$SizeMB = [Math]::Round($FileInfo.Length / 1MB, 2)
Write-Host "==> [4/4] Installer built successfully: $TargetInstaller ($SizeMB MB)" -ForegroundColor Green
Write-Host "==> SHA256: $InstallerHash ($HashFile)" -ForegroundColor Green
