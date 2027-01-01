$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.IO.Compression.FileSystem

$root = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path.TrimEnd('\')
$artifactRoot = Join-Path $PSScriptRoot "artifacts"
$workRoot = Join-Path $artifactRoot "launcher-tests"
$logRoot = Join-Path $workRoot "logs"
$dist = Join-Path $root "dist"
$version = "0.6.0"
$mainZip = Join-Path $dist "OC2SakuraRelay-v$version.zip"
$friendZip = Join-Path $dist "OC2SakuraRelay-好友一键包-v$version.zip"
$setupExe = Join-Path $dist "OC2SakuraRelay-Setup-v$version.exe"
$uninstallerExe = Join-Path $dist "OC2SakuraRelay-Uninstaller-v$version.exe"
$vendor = Join-Path $root "vendor\bepinex\x86-5.4.23.5"
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$gbk = [System.Text.Encoding]::GetEncoding(936)

$script:checks = 0
$script:failures = New-Object System.Collections.ArrayList

function Check([bool]$condition, [string]$name) {
    $script:checks++
    if ($condition) {
        Write-Host ("PASS " + $name)
    } else {
        Write-Host ("FAIL " + $name) -ForegroundColor Red
        [void]$script:failures.Add($name)
    }
}

function Write-Text([string]$path, [string]$text) {
    $parent = Split-Path -Parent $path
    if (-not (Test-Path -LiteralPath $parent)) { [void](New-Item -ItemType Directory -Path $parent -Force) }
    [System.IO.File]::WriteAllText($path, $text, $utf8NoBom)
}

function Get-Hash([string]$path) {
    return (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Get-TreeFingerprint([string]$base) {
    $baseFull = (Resolve-Path -LiteralPath $base).Path.TrimEnd('\')
    $items = @(Get-ChildItem -LiteralPath $baseFull -Recurse -Force | Sort-Object FullName)
    $lines = New-Object System.Collections.ArrayList
    foreach ($item in $items) {
        $rel = $item.FullName.Substring($baseFull.Length + 1)
        if ($item.PSIsContainer) { [void]$lines.Add("D|" + $rel) }
        else { [void]$lines.Add("F|" + $rel + "|" + (Get-Hash $item.FullName)) }
    }
    return ($lines -join "`n")
}

function Read-TextFile([string]$path) {
    $bytes = [System.IO.File]::ReadAllBytes($path)
    try {
        $strict = New-Object System.Text.UTF8Encoding($false, $true)
        return $strict.GetString($bytes)
    } catch {
        return $gbk.GetString($bytes)
    }
}

function Save-Result([string]$name, $result) {
    $file = Join-Path $logRoot ($name + ".log")
    $text = $result.Stdout + "`r`n--- STDERR ---`r`n" + $result.Stderr + "`r`nEXIT=" + $result.ExitCode + "`r`n"
    [System.IO.File]::WriteAllText($file, $text, $utf8NoBom)
}

function Quote-Arg([string]$value) {
    if ($value -notmatch '[\s"]') { return $value }
    return '"' + ($value -replace '"', '\"') + '"'
}

function Invoke-Captured([string]$filePath, [string[]]$arguments, [string]$name) {
    $outFile = Join-Path $logRoot ($name + ".stdout.bin")
    $errFile = Join-Path $logRoot ($name + ".stderr.bin")
    $argLine = (@($arguments | ForEach-Object { Quote-Arg $_ }) -join " ")
    $params = @{
        FilePath = $filePath
        PassThru = $true
        Wait = $true
        WindowStyle = "Hidden"
        RedirectStandardOutput = $outFile
        RedirectStandardError = $errFile
    }
    if ($argLine.Length -gt 0) { $params.ArgumentList = $argLine }
    $p = Start-Process @params
    $stdout = Read-TextFile $outFile
    $stderr = Read-TextFile $errFile
    $result = [pscustomobject]@{ ExitCode = $p.ExitCode; Stdout = $stdout; Stderr = $stderr; Text = ($stdout + "`n" + $stderr) }
    Save-Result $name $result
    return $result
}

function New-Fixture([string]$name) {
    $dir = Join-Path $workRoot $name
    [void](New-Item -ItemType Directory -Path (Join-Path $dir "Overcooked2_Data\Managed") -Force)
    Copy-Item -LiteralPath (Join-Path $vendor "winhttp.dll") -Destination (Join-Path $dir "Overcooked2.exe") -Force
    Write-Text (Join-Path $dir "Overcooked2_Data\Managed\Assembly-CSharp.dll") "NATIVE-GAME-ASSEMBLY-DO-NOT-TOUCH"
    Write-Text (Join-Path $dir "Overcooked2_Data\resources.assets") "NATIVE-GAME-ASSETS-DO-NOT-TOUCH"
    Write-Text (Join-Path $dir "UnityPlayer.dll") "NATIVE-UNITY-PLAYER"
    Write-Text (Join-Path $dir "steam_api.dll") "NATIVE-STEAM-API"
    Write-Text (Join-Path $dir "native-data\profile.bin") "NATIVE-SAVE-DATA"
    Write-Text (Join-Path $dir "changelog.txt") "ORIGINAL GAME-OWNED CHANGELOG - MUST SURVIVE INSTALL"
    return $dir
}

function Get-TempChildren([string]$tempRoot) {
    return @(Get-ChildItem -LiteralPath $tempRoot -Force -ErrorAction SilentlyContinue)
}

function Invoke-WithTestTemp([string]$tempRoot, [string]$exe, [string[]]$arguments, [string]$name, [bool]$useEnvPauseBypass) {
    $oldTemp = $env:TEMP
    $oldTmp = $env:TMP
    $oldBypass = $env:OC2_RELAY_NO_PAUSE
    $env:TEMP = $tempRoot
    $env:TMP = $tempRoot
    if ($useEnvPauseBypass) { $env:OC2_RELAY_NO_PAUSE = "1" } else { Remove-Item Env:OC2_RELAY_NO_PAUSE -ErrorAction SilentlyContinue }
    try {
        return Invoke-Captured $exe $arguments $name
    } finally {
        $env:TEMP = $oldTemp
        $env:TMP = $oldTmp
        if ($null -eq $oldBypass) { Remove-Item Env:OC2_RELAY_NO_PAUSE -ErrorAction SilentlyContinue } else { $env:OC2_RELAY_NO_PAUSE = $oldBypass }
    }
}

try {
    if (Test-Path -LiteralPath $workRoot) {
        $resolvedArtifact = (Resolve-Path -LiteralPath $artifactRoot).Path.TrimEnd('\')
        $resolvedWork = (Resolve-Path -LiteralPath $workRoot).Path
        if (-not $resolvedWork.StartsWith($resolvedArtifact + "\", [System.StringComparison]::OrdinalIgnoreCase)) { throw "Refusing to clear unexpected test path: $resolvedWork" }
        Remove-Item -LiteralPath $resolvedWork -Recurse -Force
    }
    [void](New-Item -ItemType Directory -Path $logRoot -Force)
    if (@(Get-Process -Name "Overcooked2" -ErrorAction SilentlyContinue).Count -gt 0) {
        throw "Close Overcooked2 completely before running installer tests."
    }
    foreach ($artifact in @($mainZip, $friendZip, $setupExe, $uninstallerExe)) {
        if (-not (Test-Path -LiteralPath $artifact -PathType Leaf)) { throw "Missing build artifact: $artifact" }
    }

    Write-Host "`n=== A: friend package contents and isolated executables ==="
    $friendRoot = Join-Path $workRoot "friend-extracted"
    [System.IO.Compression.ZipFile]::ExtractToDirectory($friendZip, $friendRoot)
    $friendNames = @(Get-ChildItem -LiteralPath $friendRoot -Force | ForEach-Object { $_.Name } | Sort-Object)
    Check ($friendNames.Count -eq 3) "A friend zip has exactly three top-level files"
    Check ($friendNames -contains "1-安装MOD.exe" -and $friendNames -contains "2-删除MOD.exe" -and $friendNames -contains "先看我-使用说明.txt") "A friend zip contains both EXEs and its short guide"
    $isolatedExes = Join-Path $workRoot "only-exes"
    [void](New-Item -ItemType Directory -Path $isolatedExes -Force)
    Copy-Item -LiteralPath (Join-Path $friendRoot "1-安装MOD.exe") -Destination (Join-Path $isolatedExes "1-安装MOD.exe")
    Copy-Item -LiteralPath (Join-Path $friendRoot "2-删除MOD.exe") -Destination (Join-Path $isolatedExes "2-删除MOD.exe")
    $setupCopy = Join-Path $isolatedExes "1-安装MOD.exe"
    $uninstallCopy = Join-Path $isolatedExes "2-删除MOD.exe"
    Check ((Get-Hash $setupCopy) -eq (Get-Hash $setupExe)) "A friend zip installer is byte-identical to the standalone installer"
    Check ((Get-Hash $uninstallCopy) -eq (Get-Hash $uninstallerExe)) "A friend zip uninstaller is byte-identical to the standalone uninstaller"
    $friendlyText = [System.IO.File]::ReadAllText((Join-Path $friendRoot "先看我-使用说明.txt"), [System.Text.Encoding]::UTF8)
    Check ($friendlyText.Contains("0.6.0") -and $friendlyText.Contains("1-安装MOD.exe") -and $friendlyText.Contains("2-删除MOD.exe")) "A friend guide names this version and both EXEs"
    $isolationBefore = (Get-ChildItem -LiteralPath $isolatedExes -Force | ForEach-Object { $_.Name } | Sort-Object) -join "|"

    $tempA = Join-Path $workRoot "temp-A"
    [void](New-Item -ItemType Directory -Path $tempA -Force)
    Write-Host "`n=== B: only the two EXEs can install and uninstall a fake game with spaces/Unicode ==="
    $gameA = New-Fixture "胡闹厨房 测试 游戏 (A)"
    $beforeA = Get-TreeFingerprint $gameA
    $installA = Invoke-WithTestTemp $tempA $setupCopy @("-GameDir", $gameA, "--no-pause") "B-install" $false
    Check ($installA.ExitCode -eq 0) "B isolated Setup EXE exits 0"
    Check ($installA.Stdout.Contains("v0.6.0")) "B Setup output identifies v0.6.0"
    Check ($installA.Text -match '默认约\s*20\s*秒') "B Setup prints the 20-second measurement sentence cleanly"
    Check (-not $installA.Text.Contains("+ 20 +")) "B Setup output has no PowerShell string-concatenation artifacts"
    $pluginA = Join-Path $gameA "BepInEx\plugins\OC2SakuraRelay\OC2SakuraRelay.dll"
    Check (Test-Path -LiteralPath $pluginA -PathType Leaf) "B Setup installed the MOD from its embedded payload"
    Check (Test-Path -LiteralPath (Join-Path $gameA "winhttp.dll") -PathType Leaf) "B Setup installed the bundled BepInEx loader"
    Check (Test-Path -LiteralPath (Join-Path $gameA "BepInEx\OC2SakuraRelay.bepinex-owned.json") -PathType Leaf) "B Setup wrote BepInEx ownership metadata"
    $cfgA = Get-Content -LiteralPath (Join-Path $gameA "BepInEx\config\com.xike.oc2sakurarelay.cfg") -Raw -Encoding UTF8
    $secretA = [regex]::Match($cfgA, '(?m)^Secret\s*=\s*([a-z2-9]{24})\s*$').Groups[1].Value
    Check ($secretA.Length -eq 24) "B fresh install generated a 24-character secret"
    Check ($cfgA -match '(?m)^TunnelAddress\s*=\s*$' -and $cfgA -match '(?m)^LocalPort\s*=\s*24820\s*$') "B fresh install defaults to host without a prompt"
    Check ($cfgA -match '(?m)^AutoSelect\s*=\s*true\s*$' -and $cfgA -match '(?m)^MeasureSeconds\s*=\s*20\s*$') "B fresh install keeps auto-select and 20 seconds"
    Check ($installA.Stdout.Contains($secretA)) "B Setup prints the generated secret for sharing"
    Check ((Get-TempChildren $tempA).Count -eq 0) "B Setup removes its temporary self-extraction folder"
    $isolationAfterInstall = (Get-ChildItem -LiteralPath $isolatedExes -Force | ForEach-Object { $_.Name } | Sort-Object) -join "|"
    Check ($isolationBefore -eq $isolationAfterInstall) "B running an EXE does not leave extracted payload files beside it"

    $uninstallA = Invoke-WithTestTemp $tempA $uninstallCopy @("-GameDir", $gameA, "--no-pause") "B-uninstall" $false
    Check ($uninstallA.ExitCode -eq 0) "B isolated Uninstaller EXE exits 0"
    Check ((Get-TreeFingerprint $gameA) -eq $beforeA) "B uninstall restores the complete original fixture tree byte-for-byte"
    Check (-not (Test-Path -LiteralPath (Join-Path $gameA "BepInEx"))) "B uninstall removes bundled BepInEx completely"
    Check ((Get-TempChildren $tempA).Count -eq 0) "B Uninstaller removes its temporary self-extraction folder"
    $uninstallAgain = Invoke-WithTestTemp $tempA $uninstallCopy @("-GameDir", $gameA, "--no-pause") "B-uninstall-again" $false
    Check ($uninstallAgain.ExitCode -eq 0 -and (Get-TreeFingerprint $gameA) -eq $beforeA) "B uninstall is safe to run twice"
    Check ((Get-TempChildren $tempA).Count -eq 0) "B repeat Uninstaller also leaves no temporary folder"

    Write-Host "`n=== C: standalone EXEs, environment pause bypass, error exit code ==="
    $tempC = Join-Path $workRoot "temp-C"
    [void](New-Item -ItemType Directory -Path $tempC -Force)
    $gameC = New-Fixture "standalone (C)"
    $beforeC = Get-TreeFingerprint $gameC
    $installC = Invoke-WithTestTemp $tempC $setupExe @("-GameDir", $gameC) "C-standalone-install" $true
    Check ($installC.ExitCode -eq 0 -and (Test-Path -LiteralPath (Join-Path $gameC "BepInEx\plugins\OC2SakuraRelay\OC2SakuraRelay.dll"))) "C standalone installer succeeds with OC2_RELAY_NO_PAUSE"
    $uninstallC = Invoke-WithTestTemp $tempC $uninstallerExe @("-GameDir", $gameC) "C-standalone-uninstall" $true
    Check ($uninstallC.ExitCode -eq 0 -and (Get-TreeFingerprint $gameC) -eq $beforeC) "C standalone uninstaller restores fixture and cleans temp"
    Check ((Get-TempChildren $tempC).Count -eq 0) "C standalone EXEs leave test temp empty"

    $missingGame = Join-Path $workRoot "definitely-not-a-game"
    $badInstall = Invoke-WithTestTemp $tempC $setupCopy @("-GameDir", $missingGame, "--no-pause") "C-bad-game" $false
    Check ($badInstall.ExitCode -eq 1) "C setup returns the child PowerShell failure code (1)"
    Check (-not (Test-Path -LiteralPath $missingGame)) "C failed setup does not create a game folder"
    Check ((Get-TempChildren $tempC).Count -eq 0) "C failed setup still cleans its temporary folder"

    Write-Host "`n=== D: packaged CMD guards and normal script path ==="
    $mainRoot = Join-Path $workRoot "main-extracted"
    [System.IO.Compression.ZipFile]::ExtractToDirectory($mainZip, $mainRoot)
    foreach ($kind in @("install", "uninstall")) {
        $guardDir = Join-Path $workRoot ("guard-only-" + $kind)
        [void](New-Item -ItemType Directory -Path $guardDir -Force)
        $guardCmd = Join-Path $guardDir ($kind + ".cmd")
        Copy-Item -LiteralPath (Join-Path $mainRoot ($kind + ".cmd")) -Destination $guardCmd
        $oldBypass = $env:OC2_RELAY_NO_PAUSE
        $env:OC2_RELAY_NO_PAUSE = "1"
        try {
            $outBin = Join-Path $logRoot ("D-missing-" + $kind + ".stdout.bin")
            $errBin = Join-Path $logRoot ("D-missing-" + $kind + ".stderr.bin")
            $p = Start-Process -FilePath "cmd.exe" -ArgumentList @("/d", "/c", ('"' + $guardCmd + '"')) -PassThru -Wait -WindowStyle Hidden -RedirectStandardOutput $outBin -RedirectStandardError $errBin
            $text = $gbk.GetString([System.IO.File]::ReadAllBytes($outBin))
            Save-Result ("D-missing-" + $kind) ([pscustomobject]@{ ExitCode = $p.ExitCode; Stdout = $text; Stderr = $gbk.GetString([System.IO.File]::ReadAllBytes($errBin)) })
        } finally {
            if ($null -eq $oldBypass) { Remove-Item Env:OC2_RELAY_NO_PAUSE -ErrorAction SilentlyContinue } else { $env:OC2_RELAY_NO_PAUSE = $oldBypass }
        }
        Check ($p.ExitCode -eq 1) ("D missing-script " + $kind + ".cmd exits 1")
        Check ($text.Contains("[MISSING_SCRIPT]") -and $text.Contains($kind + ".ps1")) ("D missing-script " + $kind + ".cmd explains the missing sibling script")
        $recommendedExe = "1-安装MOD.exe"
        if ($kind -eq "uninstall") { $recommendedExe = "2-删除MOD.exe" }
        Check ($text.Contains("预览") -and $text.Contains($recommendedExe) -and -not $text.Contains("not recognized") -and -not $text.Contains([string][char]0xFFFD)) ("D missing-script " + $kind + ".cmd shows intact friendly Chinese guidance")
    }

    $gameD = New-Fixture "cmd normal game"
    $beforeD = Get-TreeFingerprint $gameD
    $oldBypass = $env:OC2_RELAY_NO_PAUSE
    $env:OC2_RELAY_NO_PAUSE = "1"
    try {
        $cmdInstall = Invoke-Captured "cmd.exe" @("/d", "/c", (Join-Path $mainRoot "install.cmd"), "-GameDir", $gameD) "D-cmd-install"
        Check ($cmdInstall.ExitCode -eq 0 -and (Test-Path -LiteralPath (Join-Path $gameD "BepInEx\plugins\OC2SakuraRelay\OC2SakuraRelay.dll"))) "D extracted install.cmd still installs normally"
        $cmdUninstall = Invoke-Captured "cmd.exe" @("/d", "/c", (Join-Path $mainRoot "uninstall.cmd"), "-GameDir", $gameD) "D-cmd-uninstall"
        Check ($cmdUninstall.ExitCode -eq 0 -and (Get-TreeFingerprint $gameD) -eq $beforeD) "D extracted uninstall.cmd still restores normally"
    } finally {
        if ($null -eq $oldBypass) { Remove-Item Env:OC2_RELAY_NO_PAUSE -ErrorAction SilentlyContinue } else { $env:OC2_RELAY_NO_PAUSE = $oldBypass }
    }
} catch {
    Write-Host ("ERROR: " + $_.Exception.Message) -ForegroundColor Red
    [void]$script:failures.Add("Unhandled test error")
} finally {
    Write-Host ("`nCHECKS=" + $script:checks + " FAILURES=" + $script:failures.Count)
    if ($script:failures.Count -gt 0) { exit 1 }
    exit 0
}
