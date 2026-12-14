# End-to-end harness. It never runs the real codex.exe or touches the real data dir.
# It launches the final EXE with isolated --data-dir folders and a mock codex.exe.
param([string]$App = (Join-Path $PSScriptRoot 'CodexQuotaResume.exe'))

$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$artifactDir = Join-Path $here 'test-artifacts'
$runtime = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$csc = Join-Path $runtime 'csc.exe'
$mockExe = Join-Path $artifactDir 'mock-codex.exe'
$mockLog = Join-Path $artifactDir 'mock-call.txt'
$workDir = Join-Path $artifactDir 'work dir'
$utf8 = New-Object System.Text.UTF8Encoding($false)
$testPids = New-Object System.Collections.Generic.List[int]
$results = New-Object System.Collections.Generic.List[string]
$threadId = '11111111-2222-3333-4444-555555555555'
$prompt = 'Continue task "A" with C:\temp\path and spaces.'

function Assert-True([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw ("ASSERT FAILED: " + $Message) }
    $script:results.Add("PASS  " + $Message)
}

function Write-Utf8([string]$Path, [string]$Text) {
    [System.IO.File]::WriteAllText($Path, $Text, $utf8)
}

function Write-TestConfig([string]$DataDir, [string]$ResetAt) {
    New-Item -ItemType Directory -Force -Path $DataDir | Out-Null
    $cfg = [ordered]@{
        resetAtLocal = $ResetAt
        bufferMinutes = 0
        threadId = $threadId
        threadTitle = 'Mock Codex task'
        prompt = $prompt
        cwd = $workDir
        codexPath = $mockExe
        armed = $true
        preventSleep = $false
        bypassApprovals = $true
        closeCodexBeforeResume = $false
    }
    Write-Utf8 (Join-Path $DataDir 'config.json') ($cfg | ConvertTo-Json -Depth 6)
}

function Start-TestApp([string]$DataDir) {
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $App
    $psi.Arguments = '--data-dir "' + $DataDir + '"'
    $psi.WorkingDirectory = $here
    $psi.UseShellExecute = $false
    $process = [System.Diagnostics.Process]::Start($psi)
    if ($null -eq $process) { throw 'Process.Start returned null' }
    $script:testPids.Add($process.Id)
    return $process
}

function Stop-TestApp($Process) {
    if ($null -eq $Process) { return }
    try {
        if (-not $Process.HasExited) {
            $Process.Kill()
            [void]$Process.WaitForExit(4000)
        }
    } catch { }
}

function Wait-Until([scriptblock]$Condition, [int]$TimeoutMs) {
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    while ($sw.ElapsedMilliseconds -lt $TimeoutMs) {
        if (& $Condition) { return $true }
        Start-Sleep -Milliseconds 120
    }
    return $false
}

function Get-State([string]$DataDir) {
    $path = Join-Path $DataDir 'state.json'
    if (-not (Test-Path -LiteralPath $path)) { return $null }
    return (Get-Content -LiteralPath $path -Raw -Encoding UTF8 | ConvertFrom-Json)
}

function Get-MockCallCount {
    if (-not (Test-Path -LiteralPath $mockLog)) { return 0 }
    $text = Get-Content -LiteralPath $mockLog -Raw -Encoding UTF8
    return ([regex]::Matches($text, '(?m)^BEGIN ')).Count
}

$exitCode = 1
try {
    if (-not (Test-Path -LiteralPath $App)) { throw "App not found: $App" }
    if (-not (Test-Path -LiteralPath $csc)) { throw "csc not found: $csc" }

    # Recreate only our own test-artifacts folder.
    $expectedArtifactDir = [System.IO.Path]::GetFullPath((Join-Path $here 'test-artifacts'))
    if ([System.IO.Path]::GetFullPath($artifactDir) -ne $expectedArtifactDir) { throw 'Unexpected artifact path' }
    if (Test-Path -LiteralPath $artifactDir) { Remove-Item -LiteralPath $artifactDir -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $artifactDir | Out-Null
    New-Item -ItemType Directory -Force -Path $workDir | Out-Null

    & $csc /nologo /target:exe /codepage:65001 "/out:$mockExe" (Join-Path $here 'mock-codex.cs')
    if ($LASTEXITCODE -ne 0) { throw 'mock-codex.cs compile failed' }

    # --- Test 1: future schedule fires exactly once with the expected argv/cwd ---
    $data1 = Join-Path $artifactDir 'data-scheduled'
    $reset1 = (Get-Date).AddSeconds(4).ToString('yyyy-MM-dd HH:mm:ss')
    Write-TestConfig $data1 $reset1
    $p1 = Start-TestApp $data1
    $fired = Wait-Until { (Get-MockCallCount) -ge 1 } 15000
    Assert-True $fired 'scheduled run starts within the timeout'
    $finished = Wait-Until { $s = Get-State $data1; ($null -ne $s) -and ($s.lastResult -eq 'success') } 5000
    Assert-True $finished 'scheduled run records lastResult=success'
    Start-Sleep -Milliseconds 1700
    Assert-True ((Get-MockCallCount) -eq 1) 'scheduled run is triggered exactly once'

    $raw = Get-Content -LiteralPath $mockLog -Raw -Encoding UTF8
    $lines = $raw -split "`r?`n"
    Assert-True ($lines -contains ('CWD=' + $workDir)) 'child working directory is the configured cwd'
    Assert-True ($lines -contains 'ARGC=6') 'exactly six codex arguments are passed'
    Assert-True ($lines -contains 'ARG[0]=exec') 'arg 0 is exec'
    Assert-True ($lines -contains 'ARG[1]=resume') 'arg 1 is resume'
    Assert-True ($lines -contains 'ARG[2]=--skip-git-repo-check') 'arg 2 is --skip-git-repo-check'
    Assert-True ($lines -contains 'ARG[3]=--dangerously-bypass-approvals-and-sandbox') 'arg 3 preserves full access'
    Assert-True ($lines -contains ('ARG[4]=' + $threadId)) 'arg 4 is the configured thread UUID'
    Assert-True ($lines -contains ('ARG[5]=' + $prompt)) 'arg 5 round-trips spaces, quotes and backslashes'
    $s1 = Get-State $data1
    Assert-True ($s1.fired -eq $true) 'state.fired is true after scheduled run'
    Assert-True ($s1.lastExitCode -eq 0) 'state.lastExitCode is 0'
    Assert-True ($s1.lastRunSource -eq 'scheduled') 'state.lastRunSource is scheduled'
    $log1File = Get-ChildItem -LiteralPath (Join-Path $data1 'logs') -Filter 'resume-*.log' | Select-Object -First 1
    $log1 = Get-Content -LiteralPath $log1File.FullName -Raw -Encoding UTF8
    Assert-True ($log1 -match '退出码 0') 'UI log file records the exit code'
    Stop-TestApp $p1

    # Restart after the scheduled time: fired is true, so it must not run again.
    $p1b = Start-TestApp $data1
    Start-Sleep -Milliseconds 2600
    Assert-True (-not $p1b.HasExited) 'reopened instance stays running'
    Assert-True ((Get-MockCallCount) -eq 1) 'restarting after the run does not repeat it'
    Stop-TestApp $p1b

    # --- Test 2: overdue armed schedule with no fired marker catches up once ---
    Remove-Item -LiteralPath $mockLog -Force -ErrorAction SilentlyContinue
    $data2 = Join-Path $artifactDir 'data-overdue'
    $reset2 = (Get-Date).AddMinutes(-5).ToString('yyyy-MM-dd HH:mm:ss')
    Write-TestConfig $data2 $reset2
    $p2 = Start-TestApp $data2
    $fired2 = Wait-Until { (Get-MockCallCount) -ge 1 } 6000
    Assert-True $fired2 'an overdue but unfired schedule catches up on startup'
    $finished2 = Wait-Until { $s = Get-State $data2; ($null -ne $s) -and ($s.lastResult -eq 'success') } 5000
    Assert-True $finished2 'catch-up run records success'
    Start-Sleep -Milliseconds 1400
    Assert-True ((Get-MockCallCount) -eq 1) 'catch-up run is triggered only once'
    Assert-True (((Get-State $data2).fired) -eq $true) 'catch-up marks state.fired=true'
    Stop-TestApp $p2

    # --- Test 3: non-zero Codex exit is surfaced and is not auto-retried ---
    Remove-Item -LiteralPath $mockLog -Force -ErrorAction SilentlyContinue
    $data3 = Join-Path $artifactDir 'data-failure'
    $reset3 = (Get-Date).AddSeconds(3).ToString('yyyy-MM-dd HH:mm:ss')
    Write-TestConfig $data3 $reset3
    $previousMockExit = $env:MOCK_CODEX_EXIT
    $env:MOCK_CODEX_EXIT = '7'
    try {
        $p3 = Start-TestApp $data3
        $fired3 = Wait-Until { (Get-MockCallCount) -ge 1 } 12000
        Assert-True $fired3 'failing mock run starts'
        $failed = Wait-Until { $s = Get-State $data3; ($null -ne $s) -and ($s.lastResult -eq 'failed') } 5000
        Assert-True $failed 'non-zero codex exit records lastResult=failed'
        Start-Sleep -Milliseconds 1500
        $s3 = Get-State $data3
        Assert-True ($s3.lastExitCode -eq 7) 'state.lastExitCode captures exit code 7'
        Assert-True ((Get-MockCallCount) -eq 1) 'failed run is not auto-retried'
        Assert-True ($s3.fired -eq $true) 'failed run remains marked fired to avoid loops'
        $log3File = Get-ChildItem -LiteralPath (Join-Path $data3 'logs') -Filter 'resume-*.log' | Select-Object -First 1
        $log3 = Get-Content -LiteralPath $log3File.FullName -Raw -Encoding UTF8
        Assert-True ($log3 -match '退出码 7') 'failure exit code is written to the log'
        Stop-TestApp $p3
    } finally {
        if ($null -eq $previousMockExit) { Remove-Item Env:MOCK_CODEX_EXIT -ErrorAction SilentlyContinue }
        else { $env:MOCK_CODEX_EXIT = $previousMockExit }
    }

    $results.Add('')
    $results.Add('RESULT: PASS (' + @($results | Where-Object { $_ -like 'PASS*' }).Count + ' checks)')
    $reportPath = Join-Path $artifactDir 'test-report.txt'
    Write-Utf8 $reportPath ($results -join "`r`n")
    $results | ForEach-Object { Write-Output $_ }
    $exitCode = 0
} catch {
    $results.Add('FAIL: ' + $_.Exception.Message)
    if (Test-Path -LiteralPath $artifactDir) {
        try { Write-Utf8 (Join-Path $artifactDir 'test-report.txt') ($results -join "`r`n") } catch { }
    }
    $results | ForEach-Object { Write-Output $_ }
    Write-Error $_.Exception.Message
} finally {
    foreach ($id in $testPids) {
        try {
            $proc = Get-Process -Id $id -ErrorAction SilentlyContinue
            if ($null -ne $proc) { $proc.Kill() }
        } catch { }
    }
}
exit $exitCode
