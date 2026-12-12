<#
.SYNOPSIS
  WorkFunny 波次硬门禁校验脚本（防偷懒静态扫描 + 台账签字校验 + 全量单测/构建验收）。
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File scripts/verify-wave.ps1
  powershell -ExecutionPolicy Bypass -File scripts/verify-wave.ps1 -Scope all
  powershell -ExecutionPolicy Bypass -File scripts/verify-wave.ps1 -Scope desktop -SkipReleaseBuild
#>
[CmdletBinding()]
param(
    [ValidateSet('auto', 'all', 'desktop', 'ui', 'api')]
    [string]$Scope = 'auto',
    [switch]$SkipReleaseBuild
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
Push-Location $RepoRoot

$Failures = [System.Collections.Generic.List[string]]::new()
$Results = [System.Collections.Generic.List[object]]::new()

function Add-CheckResult {
    param([string]$Name, [bool]$Passed, [string]$Detail)
    $Results.Add([PSCustomObject]@{
        Check  = $Name
        Status = if ($Passed) { 'PASS' } else { 'FAIL' }
        Detail = $Detail
    })
    if (-not $Passed) {
        $Failures.Add("[$Name] $Detail")
    }
    $color = if ($Passed) { 'Green' } else { 'Red' }
    Write-Host ("[{0}] {1} - {2}" -f $(if ($Passed) { 'PASS' } else { 'FAIL' }), $Name, $Detail) -ForegroundColor $color
}

function Invoke-Native {
    param([string]$FilePath, [string[]]$Arguments, [string]$WorkingDir = $RepoRoot)
    $prev = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        Push-Location $WorkingDir
        $output = & $FilePath @Arguments 2>&1 | Out-String
        $code = $LASTEXITCODE
        return @{ ExitCode = $code; Output = $output }
    }
    finally {
        Pop-Location
        $ErrorActionPreference = $prev
    }
}

try {
    Write-Host "=== WorkFunny Wave Verification Gate ===" -ForegroundColor Cyan
    Write-Host "RepoRoot: $RepoRoot | Scope: $Scope" -ForegroundColor DarkGray

    # 1. Check EXECUTION_LEDGER.md verifier sign-off consistency
    $ledgerPath = Join-Path $RepoRoot 'docs\EXECUTION_LEDGER.md'
    $ledgerIssues = [System.Collections.Generic.List[string]]::new()
    if (Test-Path $ledgerPath) {
        $rowRegex = '^\|\s*`(T\d+-\d+)`\s*\|[^|]*\|[^|]*\|[^|]*\|\s*`?([^|`]+?)`?\s*\|\s*`?([^|`]+?)`?\s*\|'
        $doneCount = 0
        $todoCount = 0
        foreach ($line in (Get-Content -Path $ledgerPath -Encoding UTF8)) {
            if ($line.Trim() -match $rowRegex) {
                $ticketId = $Matches[1]
                $status = $Matches[2].Trim().ToUpperInvariant()
                $signoff = $Matches[3].Trim()
                if ($status -eq 'DONE') {
                    $doneCount++
                    if ($signoff -notmatch 'VERIFIED' -or $signoff -match '\bPENDING\b') {
                        $ledgerIssues.Add("$ticketId 标为 DONE 但未获 VERIFIED 签字 ($signoff)")
                    }
                }
                else {
                    $todoCount++
                }
            }
        }
        if ($ledgerIssues.Count -eq 0) {
            Add-CheckResult -Name 'LedgerSignOff' -Passed $true -Detail "台账一致 (DONE=$doneCount, 待完成=$todoCount)"
        }
        else {
            Add-CheckResult -Name 'LedgerSignOff' -Passed $false -Detail ($ledgerIssues -join '; ')
        }
    }
    else {
        Add-CheckResult -Name 'LedgerSignOff' -Passed $false -Detail '缺少 docs/EXECUTION_LEDGER.md'
    }

    # 2. Diff-level anti-slacking static scan across working tree changes & untracked source files
    $statusRes = Invoke-Native -FilePath 'git' -Arguments @('status', '--porcelain', '--untracked-files=all')
    $changedFiles = [System.Collections.Generic.List[string]]::new()
    $untrackedSet = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($rawLine in ($statusRes.Output -split "`r?`n")) {
        if ([string]::IsNullOrWhiteSpace($rawLine) -or $rawLine.Length -lt 4) { continue }
        $xy = $rawLine.Substring(0, 2)
        $rel = $rawLine.Substring(3).Trim().Trim('"')
        if ($rel -match ' -> ') { $rel = ($rel -split ' -> ')[-1].Trim('"') }
        $rel = $rel -replace '\\', '/'
        $changedFiles.Add($rel)
        if ($xy -eq '??') { [void]$untrackedSet.Add($rel) }
    }

    $sourceTargets = @($changedFiles | Where-Object {
        ($_ -match '^(desktop/src/|desktop/tests/|desktop/ui/src/|api/src/|api/tests/)') -and
        ($_ -match '\.(cs|ts|tsx|vue)$') -and
        ($_ -notmatch '/Datasets/')
    })

    $antiSlackPatterns = @(
        @{ Id = 'NOT_IMPLEMENTED'; Regex = '\bthrow\s+new\s+NotImplementedException\b' },
        @{ Id = 'TODO_PLACEHOLDER'; Regex = '(^|[^:])//\s*(TODO|FIXME)\b|/\*\s*(TODO|FIXME)\b' },
        @{ Id = 'SKIPPED_TEST'; Regex = '\[(Fact|Theory)\s*\([^\]]*\bSkip\s*=|\b(it|test|describe)\.skip\s*\(' },
        @{ Id = 'FAKE_ASSERTION'; Regex = '\bAssert\.True\s*\(\s*true\s*\)|\bexpect\s*\(\s*true\s*\)\s*\.toBe\s*\(\s*true\s*\)' }
    )

    $slackFindings = [System.Collections.Generic.List[string]]::new()
    foreach ($rel in $sourceTargets) {
        $isTracked = -not $untrackedSet.Contains($rel)
        $linesToScan = [System.Collections.Generic.List[object]]::new()

        if ($isTracked) {
            $diffOut = (Invoke-Native -FilePath 'git' -Arguments @('diff', 'HEAD', '--unified=0', '--', $rel)).Output
            $curLine = 0
            foreach ($dl in ($diffOut -split "`r?`n")) {
                if ($dl -match '^@@ -\d+(?:,\d+)? \+(\d+)(?:,\d+)? @@') {
                    $curLine = [int]$Matches[1]
                    continue
                }
                if ($dl.StartsWith('+') -and -not $dl.StartsWith('+++')) {
                    $linesToScan.Add(@{ Line = $curLine; Text = $dl.Substring(1) })
                    $curLine++
                }
            }
        }
        else {
            $abs = Join-Path $RepoRoot ($rel -replace '/', '\')
            if (Test-Path $abs) {
                $idx = 1
                foreach ($fl in (Get-Content -Path $abs -Encoding UTF8)) {
                    $linesToScan.Add(@{ Line = $idx; Text = $fl })
                    $idx++
                }
            }
        }

        foreach ($item in $linesToScan) {
            if ($item.Text -match '@allow-stub') { continue }
            $codeOnly = $item.Text -replace '"(\\.|[^"\\])*"', '""' -replace "'(\\.|[^'\\])*'", "''"
            foreach ($rule in $antiSlackPatterns) {
                if ($codeOnly -imatch $rule.Regex) {
                    $slackFindings.Add("$($rule.Id) ${rel}:$($item.Line)")
                }
            }
        }
    }

    if ($slackFindings.Count -eq 0) {
        Add-CheckResult -Name 'AntiSlackScan' -Passed $true -Detail "已扫描 $($sourceTargets.Count) 个变更源码文件，0 处偷懒占位/跳测/假断言"
    }
    else {
        Add-CheckResult -Name 'AntiSlackScan' -Passed $false -Detail ($slackFindings -join '; ')
    }

    # Resolve effective scopes ('auto' validates Desktop + UI; pass -Scope all or -Scope api to also test WrokAdmin PostgreSQL integration suite)
    $runDesktop = ($Scope -in @('all', 'desktop', 'auto'))
    $runUi = ($Scope -in @('all', 'ui', 'auto'))
    $runApi = ($Scope -in @('all', 'api'))

    # 3. Desktop .NET unit tests (0 failed, 0 skipped)
    if ($runDesktop) {
        $testRes = Invoke-Native -FilePath 'dotnet' -Arguments @('test', 'desktop/WorkFunny.Desktop.sln', '--no-restore', '-m:1', '--verbosity', 'minimal')
        if ($testRes.ExitCode -ne 0 -and $testRes.Output -match 'NETSDK1004|project\.assets\.json') {
            $testRes = Invoke-Native -FilePath 'dotnet' -Arguments @('test', 'desktop/WorkFunny.Desktop.sln', '-m:1', '--verbosity', 'minimal')
        }
        $passedMatches = [regex]::Matches($testRes.Output, '(?:Passed|已通过|通过)\s*:\s*(\d+)')
        $failedMatches = [regex]::Matches($testRes.Output, '(?:Failed|失败)\s*:\s*(\d+)')
        $skippedMatches = [regex]::Matches($testRes.Output, '(?:Skipped|已跳过|跳过)\s*:\s*(\d+)')

        $passedNum = if ($passedMatches.Count -gt 0) {
            $sum = 0
            foreach ($m in $passedMatches) { $sum += [int]$m.Groups[1].Value }
            $sum
        } else { -1 }
        $failedNum = 0
        foreach ($m in $failedMatches) { $failedNum += [int]$m.Groups[1].Value }
        $skippedNum = 0
        foreach ($m in $skippedMatches) { $skippedNum += [int]$m.Groups[1].Value }

        if ($testRes.ExitCode -eq 0 -and $failedNum -eq 0 -and $skippedNum -eq 0) {
            Add-CheckResult -Name 'DesktopDotnetTest' -Passed $true -Detail "全部通过 (Passed=$passedNum, Failed=0, Skipped=0)"
        }
        else {
            $allLines = @($testRes.Output -split "`r?`n" | Where-Object { $_.Trim() })
            $focused = [System.Collections.Generic.List[string]]::new()
            for ($i = 0; $i -lt $allLines.Count; $i++) {
                $line = $allLines[$i]
                if ($line -match '\[FAIL\]|^\s*(?:失败|Failed)\s+|错误消息:|Error Message:|(?:Failed!|失败!)\s*-|error\s+[A-Z]{2,}\d+') {
                    $focused.Add($line)
                    if ($line -match '\[FAIL\]|^\s*(?:失败|Failed)\s+|错误消息:|Error Message:') {
                        for ($k = 1; $k -le 2 -and ($i + 1) -lt $allLines.Count; $k++) {
                            $nextLine = $allLines[$i + 1]
                            if ($nextLine -match '^\s*(?:堆栈跟踪|Stack Trace):') { break }
                            if ($focused.Count -ge 35) { break }
                            $focused.Add($nextLine)
                            $i++
                        }
                    }
                    if ($focused.Count -ge 35) { break }
                }
            }
            $tail = if ($focused.Count -gt 0) {
                ($focused | Select-Object -First 35) -join "`n"
            } else {
                ($allLines | Select-Object -Last 35) -join "`n"
            }
            Add-CheckResult -Name 'DesktopDotnetTest' -Passed $false -Detail "exit=$($testRes.ExitCode), Passed=$passedNum, Failed=$failedNum, Skipped=$skippedNum`n$tail"
        }

        if (-not $SkipReleaseBuild) {
            $buildRes = Invoke-Native -FilePath 'dotnet' -Arguments @('build', 'desktop/src/WorkFunny.Host/WorkFunny.Host.csproj', '-c', 'Release', '--no-restore', '-v', 'minimal')
            if ($buildRes.ExitCode -ne 0 -and $buildRes.Output -match 'NETSDK1004|project\.assets\.json') {
                $buildRes = Invoke-Native -FilePath 'dotnet' -Arguments @('build', 'desktop/src/WorkFunny.Host/WorkFunny.Host.csproj', '-c', 'Release', '-v', 'minimal')
            }
            if ($buildRes.ExitCode -eq 0) {
                Add-CheckResult -Name 'DesktopHostReleaseBuild' -Passed $true -Detail 'WorkFunny.Host Release 编译 0 错误'
            }
            else {
                $tail = (($buildRes.Output -split "`r?`n") | Where-Object { $_.Trim() } | Select-Object -Last 12) -join "`n"
                Add-CheckResult -Name 'DesktopHostReleaseBuild' -Passed $false -Detail "exit=$($buildRes.ExitCode)`n$tail"
            }
        }
    }

    # 4. Desktop UI tests, typecheck & production build
    if ($runUi) {
        $uiDir = Join-Path $RepoRoot 'desktop\ui'
        $uiTestRes = Invoke-Native -FilePath 'pnpm' -Arguments @('test') -WorkingDir $uiDir
        if ($uiTestRes.ExitCode -eq 0) {
            Add-CheckResult -Name 'DesktopUiTest' -Passed $true -Detail 'pnpm test 通过'
        }
        else {
            $tail = (($uiTestRes.Output -split "`r?`n") | Where-Object { $_.Trim() } | Select-Object -Last 12) -join "`n"
            Add-CheckResult -Name 'DesktopUiTest' -Passed $false -Detail "exit=$($uiTestRes.ExitCode)`n$tail"
        }

        $tcRes = Invoke-Native -FilePath 'pnpm' -Arguments @('typecheck') -WorkingDir $uiDir
        if ($tcRes.ExitCode -eq 0) {
            Add-CheckResult -Name 'DesktopUiTypecheck' -Passed $true -Detail 'vue-tsc 0 错误'
        }
        else {
            $tail = (($tcRes.Output -split "`r?`n") | Where-Object { $_.Trim() } | Select-Object -Last 12) -join "`n"
            Add-CheckResult -Name 'DesktopUiTypecheck' -Passed $false -Detail "exit=$($tcRes.ExitCode)`n$tail"
        }

        if (-not $SkipReleaseBuild) {
            $uiBuildRes = Invoke-Native -FilePath 'pnpm' -Arguments @('build') -WorkingDir $uiDir
            if ($uiBuildRes.ExitCode -eq 0) {
                Add-CheckResult -Name 'DesktopUiBuild' -Passed $true -Detail 'Vite 生产构建 0 错误'
            }
            else {
                $tail = (($uiBuildRes.Output -split "`r?`n") | Where-Object { $_.Trim() } | Select-Object -Last 12) -join "`n"
                Add-CheckResult -Name 'DesktopUiBuild' -Passed $false -Detail "exit=$($uiBuildRes.ExitCode)`n$tail"
            }
        }
    }

    # 5. Backend API build & tests (when -Scope all or -Scope api)
    if ($runApi) {
        $apiBuildRes = Invoke-Native -FilePath 'dotnet' -Arguments @('build', 'api/WrokAdmin.sln', '--no-restore', '-v', 'minimal')
        if ($apiBuildRes.ExitCode -ne 0 -and $apiBuildRes.Output -match 'NETSDK1004|project\.assets\.json') {
            $apiBuildRes = Invoke-Native -FilePath 'dotnet' -Arguments @('build', 'api/WrokAdmin.sln', '-v', 'minimal')
        }
        if ($apiBuildRes.ExitCode -eq 0) {
            Add-CheckResult -Name 'ApiDotnetBuild' -Passed $true -Detail 'api/WrokAdmin.sln 编译 0 错误'
        }
        else {
            $tail = (($apiBuildRes.Output -split "`r?`n") | Where-Object { $_.Trim() } | Select-Object -Last 12) -join "`n"
            Add-CheckResult -Name 'ApiDotnetBuild' -Passed $false -Detail "exit=$($apiBuildRes.ExitCode)`n$tail"
        }

        $apiRes = Invoke-Native -FilePath 'dotnet' -Arguments @('test', 'api/WrokAdmin.sln', '--no-build', '--blame-hang-timeout', '60s', '--verbosity', 'minimal')
        if ($apiRes.ExitCode -eq 0) {
            Add-CheckResult -Name 'ApiDotnetTest' -Passed $true -Detail 'api/WrokAdmin.sln 集成测试全部通过'
        }
        else {
            $tail = (($apiRes.Output -split "`r?`n") | Where-Object { $_.Trim() } | Select-Object -Last 12) -join "`n"
            Add-CheckResult -Name 'ApiDotnetTest' -Passed $false -Detail "exit=$($apiRes.ExitCode) (需本机 PostgreSQL 测试库就绪)`n$tail"
        }
    }

    Write-Host ""
    Write-Host "=== Summary ===" -ForegroundColor Cyan
    $Results | Format-Table -AutoSize

    if ($Failures.Count -gt 0) {
        Write-Host "GATE FAILED ($($Failures.Count) issue(s))." -ForegroundColor Red
        exit 1
    }

    Write-Host "ALL GATES PASSED." -ForegroundColor Green
    exit 0
}
finally {
    Pop-Location
}
