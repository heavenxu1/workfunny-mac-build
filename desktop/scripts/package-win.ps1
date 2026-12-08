[CmdletBinding()]
param(
    [string]$Version = "3.2.10",
    [switch]$SkipUiBuild,
    [switch]$SkipPublish,
    [switch]$IncludeSymbols,
    [switch]$SelfContained
)

$ErrorActionPreference = "Stop"

$DesktopRoot = Split-Path -Parent $PSScriptRoot
$UiDir = Join-Path $DesktopRoot "ui"
$HostCsproj = Join-Path $DesktopRoot "src\WorkFunny.Host\WorkFunny.Host.csproj"
$DistRoot = Join-Path $DesktopRoot "dist"
$TargetTag = if ($SelfContained) { "win-x64-standalone" } else { "win-x64" }
$PublishDir = Join-Path $DistRoot $TargetTag
$ZipPath = Join-Path $DistRoot ("WorkFunny-Next-{0}.zip" -f $TargetTag)
$NsiScript = Join-Path $PSScriptRoot "installer.nsi"
$SetupShellCs = Join-Path $PSScriptRoot "SetupShell.cs"
$SetupManifest = Join-Path $PSScriptRoot "setup-shell.manifest"
$AppIcon = Join-Path $DesktopRoot "assets\app-icon.ico"
$PayloadNsh = Join-Path $DistRoot ("install-payload-{0}.nsh" -f $TargetTag)
$CoreSetupExe = Join-Path $DistRoot ("WorkFunny-Core-Setup{0}.exe" -f $(if ($SelfContained) { "-standalone" } else { "" }))
$ShellExe = Join-Path $DistRoot ("WorkFunny-SetupShell{0}.exe" -f $(if ($SelfContained) { "-standalone" } else { "" }))
$SetupExe = Join-Path $DistRoot ("WorkFunny-Next-Setup{0}.exe" -f $(if ($SelfContained) { "-standalone" } else { "" }))

Write-Host "==> Packaging WorkFunny Desktop Next v$Version ($TargetTag, ReadyToRun)" -ForegroundColor Cyan

if (-not $SkipUiBuild -and -not $SkipPublish) {
    Write-Host "==> Building Vue 3 UI (desktop/ui)..." -ForegroundColor Cyan
    Push-Location $UiDir
    try {
        pnpm build
        if ($LASTEXITCODE -ne 0) { throw "pnpm build failed with exit code $LASTEXITCODE" }
    }
    finally {
        Pop-Location
    }
}

New-Item -ItemType Directory -Force -Path $DistRoot | Out-Null

if (-not $SkipPublish) {
    if (Test-Path $PublishDir) {
        Remove-Item -Recurse -Force $PublishDir
    }

    $SelfContainedArg = if ($SelfContained) { "true" } else { "false" }
    Write-Host "==> Publishing WorkFunny.Host (Release win-x64 ReadyToRun, self-contained=$SelfContainedArg)..." -ForegroundColor Cyan
    dotnet publish $HostCsproj `
        -c Release `
        -r win-x64 `
        --self-contained $SelfContainedArg `
        -p:Version=$Version `
        -p:PublishReadyToRun=true `
        -p:PublishTrimmed=false `
        -o $PublishDir

    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed with exit code $LASTEXITCODE"
    }

    if (-not $IncludeSymbols) {
        Get-ChildItem -Path $PublishDir -Filter "*.pdb" -Recurse | Remove-Item -Force
    }
}
elseif (-not (Test-Path $PublishDir)) {
    throw "SkipPublish was specified, but publish directory does not exist: $PublishDir"
}

$WwwRoot = Join-Path $PublishDir "wwwroot"
$IndexHtml = Join-Path $WwwRoot "index.html"
$RgExe = Join-Path $PublishDir "tools\rg.exe"
$RgNativeExe = Join-Path $PublishDir "runtimes\win-x64\native\rg.exe"

if (-not (Test-Path $IndexHtml)) {
    throw "Missing wwwroot/index.html in publish output: $IndexHtml"
}
if (-not (Test-Path $RgExe) -and -not (Test-Path $RgNativeExe)) {
    throw "Missing rg.exe in publish output: $RgExe"
}

# Bundle official Microsoft Edge WebView2 Evergreen Bootstrapper (~1.7 MB) into prereqs/
# so SetupShell.exe can auto-install or upgrade legacy WebView2 Runtimes (< 126.0.0.0) without extra lookup.
$PrereqCacheDir = Join-Path $DistRoot "cache"
$CachedWebView2 = Join-Path $PrereqCacheDir "MicrosoftEdgeWebview2Setup.exe"
$WebView2Url = "https://go.microsoft.com/fwlink/p/?LinkId=2124703"
if (-not (Test-Path $CachedWebView2) -or (Get-Item $CachedWebView2).Length -lt 100000) {
    New-Item -ItemType Directory -Force -Path $PrereqCacheDir | Out-Null
    Write-Host "==> Caching official Microsoft Edge WebView2 Evergreen Bootstrapper..." -ForegroundColor Cyan
    try {
        [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
        Invoke-WebRequest -Uri $WebView2Url -OutFile $CachedWebView2 -UseBasicParsing -TimeoutSec 30
    }
    catch {
        Write-Warning "Could not pre-cache MicrosoftEdgeWebview2Setup.exe ($($_.Exception.Message)); SetupShell will download on demand at install time."
        Remove-Item -Force $CachedWebView2 -ErrorAction SilentlyContinue
    }
}
if ((Test-Path $CachedWebView2) -and (Get-Item $CachedWebView2).Length -ge 100000) {
    $PrereqDestDir = Join-Path $PublishDir "prereqs"
    New-Item -ItemType Directory -Force -Path $PrereqDestDir | Out-Null
    Copy-Item -Path $CachedWebView2 -Destination (Join-Path $PrereqDestDir "MicrosoftEdgeWebview2Setup.exe") -Force
    Write-Host ("==> Bundled prereqs\MicrosoftEdgeWebview2Setup.exe ({0:N2} MB)" -f ((Get-Item $CachedWebView2).Length / 1MB)) -ForegroundColor Green
}

$ManifestPath = Join-Path $WwwRoot "ui-manifest.json"
if (-not (Test-Path $ManifestPath)) {
    $manifest = @{
        uiVersion      = $Version
        minHostVersion = $Version
    } | ConvertTo-Json -Depth 2
    [System.IO.File]::WriteAllText($ManifestPath, $manifest, [System.Text.UTF8Encoding]::new($false))
}

if (-not $SkipPublish) {
    if (Test-Path $ZipPath) {
        Remove-Item -Force $ZipPath
    }

    Write-Host "==> Creating ZIP archive: $ZipPath" -ForegroundColor Cyan
    Compress-Archive -Path (Join-Path $PublishDir "*") -DestinationPath $ZipPath -CompressionLevel Optimal
}

$allFiles = Get-ChildItem -Path $PublishDir -Recurse -File | Sort-Object FullName
$uncompressedBytes = ($allFiles | Measure-Object -Property Length -Sum).Sum
$totalMbVal = [Math]::Max(0.1, ($uncompressedBytes / 1MB))
$totalMbStr = "{0:F1} MB" -f $totalMbVal
$fileCount = $allFiles.Count
$zipBytes = if (Test-Path $ZipPath) { (Get-Item $ZipPath).Length } else { 0 }

Write-Host ("==> Publish files: {0}, Uncompressed: {1:N2} MB, ZIP: {2:N2} MB" -f $fileCount, $totalMbVal, ($zipBytes / 1MB)) -ForegroundColor Green

# Generate byte-weighted staged NSIS payload with real-time progress telemetry
$milestones = @(
    @{ Pct = 12; Stage = "核心运行环境与基础服务"; Emitted = $false },
    @{ Pct = 30; Stage = "办公文档与表格处理组件"; Emitted = $false },
    @{ Pct = 50; Stage = "语音识别与网络连接组件"; Emitted = $false },
    @{ Pct = 70; Stage = "代码编辑器与工作台界面"; Emitted = $false },
    @{ Pct = 88; Stage = "行业专家库与本地检索引擎"; Emitted = $false }
)

$publishRootNorm = (Resolve-Path $PublishDir).Path.TrimEnd('\')
$sb = New-Object System.Text.StringBuilder
[void]$sb.AppendLine("; Auto-generated by package-win.ps1 — byte-weighted progress telemetry")
[void]$sb.AppendLine("SetDetailsPrint none")

$currentOutRel = "__UNSET__"
$cumBytes = [int64]0
$lastReportedPct = 2
$activeStageName = "核心运行环境与基础服务"

foreach ($f in $allFiles) {
    $full = $f.FullName
    $dirFull = $f.DirectoryName
    $relDir = if ($dirFull.Length -gt $publishRootNorm.Length) {
        $dirFull.Substring($publishRootNorm.Length + 1)
    } else {
        ""
    }

    if ($relDir -ne $currentOutRel) {
        $currentOutRel = $relDir
        $targetOut = if ([string]::IsNullOrEmpty($relDir)) { '$INSTDIR' } else { "`$INSTDIR\$relDir" }
        [void]$sb.AppendLine("SetOutPath `"$targetOut`"")
    }

    [void]$sb.AppendLine("File `"$full`"")
    $cumBytes += $f.Length

    $pct = [int][Math]::Min(96, [Math]::Max(3, [Math]::Round(2 + ($cumBytes * 94.0) / [Math]::Max(1, $uncompressedBytes))))
    $cumMbStr = "{0:F1} / {1:F1} MB" -f ($cumBytes / 1MB), $totalMbVal

    $hitMilestone = $false
    foreach ($ms in $milestones) {
        if (-not $ms.Emitted -and $pct -ge $ms.Pct) {
            $ms.Emitted = $true
            $activeStageName = $ms.Stage
            $hitMilestone = $true
            [void]$sb.AppendLine("!insertmacro WF_UPDATE_PROGRESS `"$pct`" `"$cumMbStr`" `"$activeStageName`"")
            $lastReportedPct = $pct
        }
    }

    if (-not $hitMilestone -and ($pct - $lastReportedPct) -ge 3) {
        [void]$sb.AppendLine("!insertmacro WF_UPDATE_PROGRESS `"$pct`" `"$cumMbStr`" `"$activeStageName`"")
        $lastReportedPct = $pct
    }
}

[void]$sb.AppendLine("SetOutPath `"`$INSTDIR`"")
[System.IO.File]::WriteAllText($PayloadNsh, $sb.ToString(), [System.Text.UTF8Encoding]::new($false))

# Locate makensis.exe
$makensis = Get-Command makensis -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source
if (-not $makensis) {
    $candidates = @(
        "${env:ProgramFiles(x86)}\NSIS\makensis.exe",
        "${env:ProgramFiles}\NSIS\makensis.exe"
    )
    $makensis = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
}
if (-not $makensis -and (Test-Path "$env:LOCALAPPDATA\electron-builder\Cache")) {
    $makensis = Get-ChildItem -Path "$env:LOCALAPPDATA\electron-builder\Cache\nsis*" -Filter "makensis.exe" -Recurse -ErrorAction SilentlyContinue |
        Sort-Object FullName -Descending |
        Select-Object -First 1 -ExpandProperty FullName
}

if ($makensis -and (Test-Path $NsiScript)) {
    Write-Host "==> Building solid-LZMA NSIS core payload ($makensis)..." -ForegroundColor Cyan
    $nsiArgs = @(
        "/INPUTCHARSET", "UTF8",
        "/DAPP_VERSION=$Version",
        "/DPUBLISH_DIR=$PublishDir",
        "/DOUT_FILE=$CoreSetupExe",
        "/DTOTAL_MB_TEXT=$totalMbStr",
        "/DPAYLOAD_NSH=$PayloadNsh"
    )
    if ($SelfContained) {
        $nsiArgs += "/DSELF_CONTAINED=1"
    }
    $nsiArgs += $NsiScript
    & $makensis @nsiArgs
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path $CoreSetupExe)) {
        throw "makensis failed with exit code $LASTEXITCODE"
    }

    # Compile spacious Quiet-Luxury WPF Setup Shell (.NET Framework 4.8 built into Windows 10/11)
    $csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
    $wpfDir = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\WPF"
    if ((Test-Path $csc) -and (Test-Path $SetupShellCs)) {
        Write-Host "==> Compiling Quiet-Luxury WPF Setup UI Shell..." -ForegroundColor Cyan
        & $csc /nologo /target:winexe /platform:x64 /optimize+ `
            "/out:$ShellExe" `
            "/win32icon:$AppIcon" `
            "/win32manifest:$SetupManifest" `
            "/resource:$AppIcon,app-icon.ico" `
            "/r:$wpfDir\PresentationFramework.dll" `
            "/r:$wpfDir\PresentationCore.dll" `
            "/r:$wpfDir\WindowsBase.dll" `
            "/r:System.Xaml.dll" `
            "/r:System.Windows.Forms.dll" `
            $SetupShellCs
        if ($LASTEXITCODE -ne 0 -or -not (Test-Path $ShellExe)) {
            throw "csc.exe failed compiling SetupShell.cs with exit code $LASTEXITCODE"
        }

        Write-Host "==> Assembling single-file Quiet-Luxury SFX Installer: $SetupExe" -ForegroundColor Cyan
        $shellBytes = [System.IO.File]::ReadAllBytes($ShellExe)
        $payloadOffset = [int64]$shellBytes.Length
        $payloadLength = [int64](Get-Item $CoreSetupExe).Length

        $outStream = [System.IO.File]::Open($SetupExe, [System.IO.FileMode]::Create, [System.IO.FileAccess]::Write, [System.IO.FileShare]::None)
        try {
            $outStream.Write($shellBytes, 0, $shellBytes.Length)
            $inStream = [System.IO.File]::OpenRead($CoreSetupExe)
            try {
                $inStream.CopyTo($outStream, 1048576)
            }
            finally {
                $inStream.Dispose()
            }

            $offsetBytes = [System.BitConverter]::GetBytes($payloadOffset)
            $lenBytes = [System.BitConverter]::GetBytes($payloadLength)
            $magicBytes = [System.Text.Encoding]::ASCII.GetBytes("WFSFX320")
            $outStream.Write($offsetBytes, 0, 8)
            $outStream.Write($lenBytes, 0, 8)
            $outStream.Write($magicBytes, 0, 8)
        }
        finally {
            $outStream.Dispose()
        }

        Remove-Item -Force $ShellExe -ErrorAction SilentlyContinue
        Remove-Item -Force $CoreSetupExe -ErrorAction SilentlyContinue

        $verifyOut = & $SetupExe --verify-payload
        if ($LASTEXITCODE -ne 0) {
            throw "SFX payload self-verification failed: $verifyOut"
        }

        $setupBytes = (Get-Item $SetupExe).Length
        Write-Host ("==> Quiet-Luxury Installer Ready: {0} ({1:N2} MB, {2})" -f $SetupExe, ($setupBytes / 1MB), $verifyOut) -ForegroundColor Green
    }
    else {
        Move-Item -Force $CoreSetupExe $SetupExe
        $setupBytes = (Get-Item $SetupExe).Length
        Write-Host ("==> NSIS Installer: {0} ({1:N2} MB)" -f $SetupExe, ($setupBytes / 1MB)) -ForegroundColor Green
    }
}
else {
    Write-Host "==> makensis.exe not found; skipped NSIS .exe (ZIP archive ready)." -ForegroundColor Yellow
}
