#Requires -Version 7
<#
.SYNOPSIS
Publishes the NetWasm builds of the VT engine and tests them.

.DESCRIPTION
Builds dt-vt (a WASI 0.3 command) and dt-vt-module (a JavaScript module) with
the NetWasm SDK, runs dt-vt through NetWasm's Node.js launcher, and runs the
module's node:test suite. Both use the Node.js pinned by NetWasm.HostTools,
which NuGet restores with the SDK; nothing else needs to be installed.
#>
param(
    [string]$Configuration = "Release",
    [string]$Output = "artifacts/netwasm"
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
Set-Location $repoRoot

$commandProject = Join-Path $repoRoot "src/Devolutions.Terminal.NetWasm/Devolutions.Terminal.NetWasm.csproj"
$moduleProject = Join-Path $repoRoot "src/Devolutions.Terminal.NetWasm.Js/Devolutions.Terminal.NetWasm.Js.csproj"
$commandOutput = Join-Path $Output "dt-vt"
$moduleOutput = Join-Path $Output "dt-vt-module"
$fixtures = Join-Path $repoRoot "tests/Devolutions.Terminal.NetWasm.Tests/fixtures"

dotnet publish $commandProject -c $Configuration -o $commandOutput
if ($LASTEXITCODE -ne 0) { throw "dt-vt publish failed." }
dotnet publish $moduleProject -c $Configuration -o $moduleOutput
if ($LASTEXITCODE -ne 0) { throw "dt-vt-module publish failed." }

# The build records the Node.js it runs programs with; reuse it.
$execution = Join-Path $repoRoot "src/Devolutions.Terminal.NetWasm/bin/$Configuration/net10.0-netwasm/dt-vt.netwasm.execution.json"
$node = (Get-Content -Raw $execution | ConvertFrom-Json).hostExecutablePath
if (-not (Test-Path $node)) { throw "NetWasm Node.js not found at '$node'." }
Write-Host "Using $node ($(& $node --version))"

$launcher = Join-Path $commandOutput "netwasm.host.mjs"
$failures = 0

function Invoke-DtVt {
    param([byte[]]$InputBytes, [string[]]$Arguments)

    $psi = [System.Diagnostics.ProcessStartInfo]::new($node)
    $psi.ArgumentList.Add($launcher)
    foreach ($argument in $Arguments) { $psi.ArgumentList.Add($argument) }
    $psi.RedirectStandardInput = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.StandardOutputEncoding = [System.Text.Encoding]::UTF8
    $process = [System.Diagnostics.Process]::Start($psi)
    $stderrTask = $process.StandardError.ReadToEndAsync()
    $stdoutTask = $process.StandardOutput.ReadToEndAsync()
    $process.StandardInput.BaseStream.Write($InputBytes, 0, $InputBytes.Length)
    $process.StandardInput.Close()
    $process.WaitForExit()
    [pscustomobject]@{
        ExitCode = $process.ExitCode
        Stdout = $stdoutTask.Result -replace "`r`n", "`n"
        Stderr = $stderrTask.Result
    }
}

function Assert-DtVt {
    param([string]$Name, [byte[]]$InputBytes, [string[]]$Arguments, [int]$ExitCode = 0, [scriptblock]$Check)

    $result = Invoke-DtVt -InputBytes $InputBytes -Arguments $Arguments
    $problem = $null
    if ($result.ExitCode -ne $ExitCode) {
        $problem = "exit code $($result.ExitCode), expected $ExitCode"
    }
    elseif ($Check -and -not (& $Check $result)) {
        $problem = "unexpected output"
    }

    if ($problem) {
        Write-Host "FAIL $Name ($problem)" -ForegroundColor Red
        Write-Host "  stdout: $($result.Stdout)"
        Write-Host "  stderr: $($result.Stderr)"
        $script:failures++
    }
    else {
        Write-Host "PASS $Name"
    }
}

$utf8 = [System.Text.Encoding]::UTF8
$esc = [char]27
$bel = [char]7

Assert-DtVt "plain text render" `
    $utf8.GetBytes("one`r`ntwo") @("--cols", "10", "--rows", "3") `
    -Check { param($r) $r.Stdout -eq "one`ntwo`n`n" }

Assert-DtVt "json snapshot with title, SGR and cursor" `
    $utf8.GetBytes("hello $esc[31mworld$esc[0m`r`n$esc]0;my title${bel}abc$esc[2;2Hxy") `
    @("--cols", "20", "--rows", "4", "--format", "json") `
    -Check {
        param($r)
        $s = $r.Stdout | ConvertFrom-Json
        $s.title -eq "my title" -and $s.columns -eq 20 -and $s.rows -eq 4 -and
            $s.lines[0].text -eq "hello world" -and $s.lines[1].text -eq "axy" -and
            $s.cursor.row -eq 1 -and $s.cursor.column -eq 3
    }

Assert-DtVt "wide glyphs and scrollback" `
    $utf8.GetBytes("a`r`nb`r`n日本`r`nc") @("--cols", "6", "--rows", "2", "--scrollback") `
    -Check { param($r) $r.Stdout -eq "a`nb`n日本`nc`n" }

Assert-DtVt "asciicast replay from stdin" `
    ([System.IO.File]::ReadAllBytes((Join-Path $fixtures "sample.cast"))) @("--cast") `
    -Check { param($r) $r.Stdout -eq "record`nline2`n`n" }

Assert-DtVt "invalid asciicast is rejected" `
    $utf8.GetBytes("not json") @("--cast") -ExitCode 1 `
    -Check { param($r) $r.Stderr -match "invalid asciicast recording" }

Assert-DtVt "unknown option is rejected" `
    $utf8.GetBytes("") @("--bogus") -ExitCode 2 `
    -Check { param($r) $r.Stderr -match "unknown option '--bogus'" }

# NetWasm 0.15.2's Windows launcher maps granted directories to /c/... guest
# paths and then denies every open, so file input is only exercised elsewhere.
if (-not $IsWindows) {
    Assert-DtVt "asciicast replay from a granted file" `
        $utf8.GetBytes("") @("--dir", "$fixtures::/in", "--cast", "/in/sample.cast") `
        -Check { param($r) $r.Stdout -eq "record`nline2`n`n" }
}

$env:DTERM_NETWASM_MODULE = (Resolve-Path (Join-Path $moduleOutput "browser/dt-vt-module.node.mjs")).Path
& $node --test (Join-Path $repoRoot "tests/Devolutions.Terminal.NetWasm.Tests/vt-module.test.mjs")
if ($LASTEXITCODE -ne 0) { $failures++ }

if ($failures -gt 0) {
    throw "$failures NetWasm test group(s) failed."
}

Write-Host "NetWasm tests passed."
