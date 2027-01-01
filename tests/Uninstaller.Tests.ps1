$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.IO.Compression.FileSystem

$root = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path.TrimEnd('\')
$artifactRoot = Join-Path $PSScriptRoot "artifacts"
$workRoot = Join-Path $artifactRoot "uninstaller-tests"
$logRoot = Join-Path $workRoot "logs"
$newZip = Join-Path $root "dist\OC2SakuraRelay-v0.6.0.zip"
$oldZip = Join-Path $root "dist\OC2SakuraRelay-v0.3.1.zip"
$uninstallerZip = Join-Path $root "dist\OC2SakuraRelay-Uninstaller.zip"
$vendor = Join-Path $root "vendor\bepinex\x86-5.4.23.5"
$windowsPowerShell = Join-Path $env:SystemRoot "System32\WindowsPowerShell\v1.0\powershell.exe"
$secret = "Uninstaller-Test-Secret-12345"
$utf8 = New-Object System.Text.UTF8Encoding($false)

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
    [System.IO.File]::WriteAllText($path, $text, $utf8)
}

function Get-Hash([string]$path) { return (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant() }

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

function Save-Result([string]$name, $result) {
    $file = Join-Path $logRoot ($name + ".log")
    [System.IO.File]::WriteAllText($file, $result.Text + "`r`nEXIT=" + $result.ExitCode + "`r`n", (New-Object System.Text.UTF8Encoding($false)))
}

function Invoke-Child([string]$scriptPath, [string[]]$arguments) {
    $argv = @("-NoProfile", "-ExecutionPolicy", "Bypass", "-File", $scriptPath) + $arguments
    $lines = @(& $windowsPowerShell @argv 2>&1 | ForEach-Object { $_.ToString() })
    return [pscustomobject]@{ ExitCode = $LASTEXITCODE; Text = ($lines -join "`n") }
}

function New-Fixture([string]$name, [bool]$withNativeChangelog = $true) {
    $dir = Join-Path $workRoot $name
    [void](New-Item -ItemType Directory -Path (Join-Path $dir "Overcooked2_Data\Managed") -Force)
    Copy-Item -LiteralPath (Join-Path $vendor "winhttp.dll") -Destination (Join-Path $dir "Overcooked2.exe") -Force
    Write-Text (Join-Path $dir "Overcooked2_Data\Managed\Assembly-CSharp.dll") "NATIVE-GAME-ASSEMBLY-DO-NOT-TOUCH"
    Write-Text (Join-Path $dir "Overcooked2_Data\resources.assets") "NATIVE-GAME-ASSETS-DO-NOT-TOUCH"
    Write-Text (Join-Path $dir "UnityPlayer.dll") "NATIVE-UNITY-PLAYER"
    Write-Text (Join-Path $dir "steam_api.dll") "NATIVE-STEAM-API"
    Write-Text (Join-Path $dir "native-data\profile.bin") "NATIVE-SAVE-DATA"
    if ($withNativeChangelog) { Write-Text (Join-Path $dir "changelog.txt") "ORIGINAL GAME-OWNED CHANGELOG - MUST SURVIVE INSTALL" }
    return $dir
}

function Assert-NoPath([string]$path, [string]$name) {
    Check (-not (Test-Path -LiteralPath $path)) $name
}

try {
    # Safety: only ever recreate our own test workspace.
    if (Test-Path -LiteralPath $workRoot) {
        $resolvedArtifact = (Resolve-Path -LiteralPath $artifactRoot).Path.TrimEnd('\')
        $resolvedWork = (Resolve-Path -LiteralPath $workRoot).Path
        if (-not $resolvedWork.StartsWith($resolvedArtifact + "\", [System.StringComparison]::OrdinalIgnoreCase)) { throw "Refusing to clear unexpected test path: $resolvedWork" }
        Remove-Item -LiteralPath $resolvedWork -Recurse -Force
    }
    [void](New-Item -ItemType Directory -Path $logRoot -Force)
    foreach ($zip in @($newZip, $oldZip, $uninstallerZip)) { if (-not (Test-Path -LiteralPath $zip -PathType Leaf)) { throw "Missing package: $zip" } }

    $newRoot = Join-Path $workRoot "new-package"
    $oldRoot = Join-Path $workRoot "old-package"
    $standaloneRoot = Join-Path $workRoot "standalone-uninstaller"
    [System.IO.Compression.ZipFile]::ExtractToDirectory($newZip, $newRoot)
    [System.IO.Compression.ZipFile]::ExtractToDirectory($oldZip, $oldRoot)
    [System.IO.Compression.ZipFile]::ExtractToDirectory($uninstallerZip, $standaloneRoot)
    $newInstall = Join-Path $newRoot "install.ps1"
    $newUninstall = Join-Path $newRoot "uninstall.ps1"
    $oldInstall = Join-Path $oldRoot "install.ps1"
    $standaloneUninstall = Join-Path $standaloneRoot "uninstall.ps1"

    Write-Host "`n=== A: new install -> ownership record -> full native restore ==="
    $a = New-Fixture "A-new-clean"
    $aBase = Get-TreeFingerprint $a
    $r = Invoke-Child $newInstall @("-GameDir", $a)
    Save-Result "A-install" $r
    Check ($r.ExitCode -eq 0) "A install exits 0"
    $cfgA = Get-Content -LiteralPath (Join-Path $a "BepInEx\config\com.xike.oc2sakurarelay.cfg") -Raw -Encoding UTF8
    $secretA = [regex]::Match($cfgA, '(?m)^Secret\s*=\s*([a-z2-9]{24})\s*$').Groups[1].Value
    Check ($secretA.Length -eq 24) "A installer auto-generates one 24-character secret without prompting"
    Check ($cfgA -match '(?m)^TunnelAddress\s*=\s*$' -and $cfgA -match '(?m)^LocalPort\s*=\s*24820\s*$') "A default install is configured as host on port 24820"
    Check ($cfgA -match '(?m)^AutoSelect\s*=\s*true\s*$' -and $cfgA -match '(?m)^MeasureSeconds\s*=\s*20\s*$') "A default install keeps automatic 20-second measurement"
    Check ($r.Text.Contains($secretA)) "A installer prints the generated secret for the host to share"
    $markerA = Join-Path $a "BepInEx\OC2SakuraRelay.bepinex-owned.json"
    Check (Test-Path -LiteralPath $markerA -PathType Leaf) "A ownership record written"
    $markerData = Get-Content -LiteralPath $markerA -Raw -Encoding UTF8 | ConvertFrom-Json
    $ownedA = @($markerData.ownedFiles.PSObject.Properties)
    Check ([int]$markerData.schema -eq 1 -and [string]$markerData.component -eq "OC2SakuraRelay-bundled-BepInEx") "A record identity is valid"
    Check ($ownedA.Count -eq 21) "A records 21 copied loader files excluding MOD and changelog"
    Check (@($ownedA.Name) -notcontains "changelog.txt") "A does not claim game-owned changelog"
    $allOwnedMatch = $true
    foreach ($p in $ownedA) {
        $fp = Join-Path $a ([string]$p.Name)
        if (-not (Test-Path -LiteralPath $fp -PathType Leaf) -or (Get-Hash $fp) -ne [string]$p.Value) { $allOwnedMatch = $false }
    }
    Check $allOwnedMatch "A every recorded hash matches installed file"
    Check ((Get-Content -LiteralPath (Join-Path $a "changelog.txt") -Raw) -eq "ORIGINAL GAME-OWNED CHANGELOG - MUST SURVIVE INSTALL") "A pre-existing native changelog was not overwritten"
    Check (Test-Path -LiteralPath (Join-Path $a "BepInEx\plugins\OC2SakuraRelay\OC2SakuraRelay.dll") -PathType Leaf) "A MOD installed"
    $aFull1 = Get-TreeFingerprint $a
    $r = Invoke-Child $newUninstall @("-GameDir", $a, "-DryRun")
    Save-Result "A-dryrun" $r
    Check ($r.ExitCode -eq 0 -and $r.Text.Contains("DryRun")) "A dry-run reports success"
    Check ((Get-TreeFingerprint $a) -eq $aFull1) "A dry-run changes zero files or folders"
    $r = Invoke-Child $newUninstall @("-GameDir", $a)
    Save-Result "A-uninstall" $r
    Check ($r.ExitCode -eq 0) "A uninstall exits 0"
    Assert-NoPath (Join-Path $a "BepInEx") "A BepInEx directory removed"
    Assert-NoPath (Join-Path $a "winhttp.dll") "A winhttp.dll removed"
    Assert-NoPath (Join-Path $a "doorstop_config.ini") "A doorstop_config.ini removed"
    Assert-NoPath (Join-Path $a ".doorstop_version") "A .doorstop_version removed"
    Check ((Get-TreeFingerprint $a) -eq $aBase) "A entire fixture returns byte-for-byte to native baseline"
    $r = Invoke-Child $newUninstall @("-GameDir", $a)
    Save-Result "A-idempotent" $r
    Check ($r.ExitCode -eq 0) "A second uninstall exits 0"
    Check ((Get-TreeFingerprint $a) -eq $aBase) "A second uninstall is a no-op"

    Write-Host "`n=== B: pre-existing shared BepInEx + other MOD -> keep loader, remove only this MOD ==="
    $b = New-Fixture "B-preexisting-bepinex"
    $bNative = Get-TreeFingerprint $b
    $r = Invoke-Child $newInstall @("-GameDir", $b)
    Check ($r.ExitCode -eq 0) "B setup install exits 0"
    $cfgB = Get-Content -LiteralPath (Join-Path $b "BepInEx\config\com.xike.oc2sakurarelay.cfg") -Raw -Encoding UTF8
    $secretB = [regex]::Match($cfgB, '(?m)^Secret\s*=\s*([a-z2-9]{24})\s*$').Groups[1].Value
    Check ($secretB.Length -eq 24 -and $secretB -ne $secretA) "B a second install generates a different random secret"
    Remove-Item -LiteralPath (Join-Path $b "BepInEx\plugins\OC2SakuraRelay") -Recurse -Force
    Remove-Item -LiteralPath (Join-Path $b "BepInEx\config\com.xike.oc2sakurarelay.cfg") -Force
    Remove-Item -LiteralPath (Join-Path $b "BepInEx\OC2SakuraRelay.bepinex-owned.json") -Force
    $otherB = Join-Path $b "BepInEx\plugins\OtherMod\OtherMod.dll"
    Write-Text $otherB "OTHER-MOD-MUST-SURVIVE"
    $otherBHash = Get-Hash $otherB
    $coreB = Join-Path $b "BepInEx\core\BepInEx.dll"
    $coreBHash = Get-Hash $coreB
    $r = Invoke-Child $newInstall @("-GameDir", $b)
    Save-Result "B-install-over-existing" $r
    Check ($r.ExitCode -eq 0) "B install over existing BepInEx exits 0"
    Check (-not (Test-Path -LiteralPath (Join-Path $b "BepInEx\OC2SakuraRelay.bepinex-owned.json"))) "B installer does not claim pre-existing BepInEx"
    Check ((Test-Path -LiteralPath $otherB -PathType Leaf) -and (Get-Hash $otherB) -eq $otherBHash) "B other MOD remains intact before uninstall"
    $r = Invoke-Child $newUninstall @("-GameDir", $b)
    Save-Result "B-uninstall-shared" $r
    Check ($r.ExitCode -eq 0) "B uninstall exits 0"
    Assert-NoPath (Join-Path $b "BepInEx\plugins\OC2SakuraRelay") "B own plugin removed"
    Assert-NoPath (Join-Path $b "BepInEx\config\com.xike.oc2sakurarelay.cfg") "B own config removed"
    Check ((Test-Path -LiteralPath $otherB -PathType Leaf) -and (Get-Content -LiteralPath $otherB -Raw) -eq "OTHER-MOD-MUST-SURVIVE") "B other MOD intact"
    Check ((Test-Path -LiteralPath $coreB -PathType Leaf) -and (Get-Hash $coreB) -eq $coreBHash) "B shared BepInEx core intact"
    Check (Test-Path -LiteralPath (Join-Path $b "winhttp.dll") -PathType Leaf) "B shared loader remains"
    Check ((Get-Content -LiteralPath (Join-Path $b "changelog.txt") -Raw) -eq "ORIGINAL GAME-OWNED CHANGELOG - MUST SURVIVE INSTALL") "B native files unchanged"
    $r = Invoke-Child $newUninstall @("-GameDir", $b)
    Save-Result "B-uninstall-shared-again" $r
    Check ($r.ExitCode -eq 0 -and (Test-Path -LiteralPath (Join-Path $b "winhttp.dll"))) "B pre-existing shared loader is never auto-deleted"

    Write-Host "`n=== C: new owned install + another MOD -> partial safe cleanup; rerun after other MOD removed ==="
    $c = New-Fixture "C-owned-plus-other"
    $cBase = Get-TreeFingerprint $c
    $r = Invoke-Child $newInstall @("-GameDir", $c)
    Check ($r.ExitCode -eq 0) "C setup install exits 0"
    $otherC = Join-Path $c "BepInEx\plugins\OtherMod\OtherMod.dll"
    $otherCfgC = Join-Path $c "BepInEx\config\com.other.mod.cfg"
    Write-Text $otherC "OTHER-MOD-C"
    Write-Text $otherCfgC "other-config-C"
    $otherCHash = Get-Hash $otherC
    $r = Invoke-Child $newUninstall @("-GameDir", $c)
    Save-Result "C-uninstall-with-other" $r
    Check ($r.ExitCode -eq 0) "C first uninstall exits 0"
    Assert-NoPath (Join-Path $c "BepInEx\plugins\OC2SakuraRelay") "C own plugin removed"
    Assert-NoPath (Join-Path $c "BepInEx\config\com.xike.oc2sakurarelay.cfg") "C own config removed"
    Check ((Test-Path -LiteralPath $otherC) -and (Get-Hash $otherC) -eq $otherCHash) "C other MOD intact"
    Check (Test-Path -LiteralPath $otherCfgC) "C other config intact"
    Check (Test-Path -LiteralPath (Join-Path $c "winhttp.dll")) "C loader kept while other MOD uses it"
    Check (Test-Path -LiteralPath (Join-Path $c "BepInEx\OC2SakuraRelay.bepinex-owned.json")) "C ownership record kept for later retry"
    Remove-Item -LiteralPath (Split-Path -Parent $otherC) -Recurse -Force
    Remove-Item -LiteralPath $otherCfgC -Force
    $r = Invoke-Child $newUninstall @("-GameDir", $c)
    Save-Result "C-retry-after-other-removed" $r
    Check ($r.ExitCode -eq 0) "C retry after other MOD removed exits 0"
    Assert-NoPath (Join-Path $c "BepInEx") "C owned BepInEx removed on retry"
    Assert-NoPath (Join-Path $c "winhttp.dll") "C loader removed on retry"
    Check ((Get-TreeFingerprint $c) -eq $cBase) "C native baseline restored on retry"

    Write-Host "`n=== D: legacy v0.3.1 clean install (no ownership record) -> strict inference -> full cleanup ==="
    $d = New-Fixture "D-legacy-clean" $false
    $dBase = Get-TreeFingerprint $d
    $r = Invoke-Child $oldInstall @("-GameDir", $d, "-Role", "host", "-Secret", $secret)
    Save-Result "D-old-installer" $r
    Check ($r.ExitCode -eq 0) "D old installer fixture setup exits 0"
    Check (-not (Test-Path -LiteralPath (Join-Path $d "BepInEx\OC2SakuraRelay.bepinex-owned.json"))) "D legacy install has no ownership record"
    Check ((Get-Hash (Join-Path $d "changelog.txt")) -eq (Get-Hash (Join-Path $vendor "changelog.txt"))) "D legacy installer copied vendor changelog"
    Write-Text (Join-Path $d "BepInEx\cache\chainloader_0.dat") "generated cache"
    Write-Text (Join-Path $d "BepInEx\config\BepInEx.cfg") "generated config"
    Write-Text (Join-Path $d "BepInEx\LogOutput.log") "generated log"
    Write-Text (Join-Path $d "BepInEx\LogOutput.log.1") "generated rotated log"
    Write-Text (Join-Path $d "BepInEx\LogOutput.log.2") "generated older rotated log"
    Write-Text (Join-Path $d "BepInEx\LogOutput.pre-v030-live.log") "our archived diagnostic log"
    Write-Text (Join-Path $d "BepInEx\LogOutput.v030-prev.log") "our archived diagnostic log 2"
    Write-Text (Join-Path $d "BepInEx\OC2SakuraRelay-status.log") "generated status"
    Write-Text (Join-Path $d "BepInEx\OC2SakuraRelay-status.prev.log") "our archived status"
    Write-Text (Join-Path $d "BepInEx\config\com.xike.oc2sakurarelay.cfg.bak-20261231-120000") "generated backup"
    [void](New-Item -ItemType Directory -Path (Join-Path $d "BepInEx\patchers") -Force)
    $r = Invoke-Child $newUninstall @("-GameDir", $d)
    Save-Result "D-new-uninstaller" $r
    Check ($r.ExitCode -eq 0) "D new uninstaller exits 0 on legacy clean tree"
    Assert-NoPath (Join-Path $d "BepInEx") "D legacy bundled BepInEx removed"
    Assert-NoPath (Join-Path $d "winhttp.dll") "D legacy loader removed"
    Assert-NoPath (Join-Path $d "changelog.txt") "D vendor-hash changelog removed"
    Check ((Get-TreeFingerprint $d) -eq $dBase) "D legacy install restored to native baseline"

    Write-Host "`n=== E: legacy v0.3.1 + other MOD -> keep loader and other MOD, remove only this MOD ==="
    $e = New-Fixture "E-legacy-with-other" $false
    $eNative = Get-TreeFingerprint $e
    $r = Invoke-Child $oldInstall @("-GameDir", $e, "-Role", "host", "-Secret", $secret)
    Check ($r.ExitCode -eq 0) "E old installer fixture setup exits 0"
    $otherE = Join-Path $e "BepInEx\plugins\OtherMod\OtherMod.dll"
    Write-Text $otherE "OTHER-MOD-LEGACY-CASE"
    $otherEHash = Get-Hash $otherE
    $r = Invoke-Child $newUninstall @("-GameDir", $e)
    Save-Result "E-uninstall-legacy-shared" $r
    Check ($r.ExitCode -eq 0) "E uninstall exits 0"
    Assert-NoPath (Join-Path $e "BepInEx\plugins\OC2SakuraRelay") "E own plugin removed"
    Assert-NoPath (Join-Path $e "BepInEx\config\com.xike.oc2sakurarelay.cfg") "E own config removed"
    Check ((Test-Path -LiteralPath $otherE) -and (Get-Hash $otherE) -eq $otherEHash) "E other MOD remains intact"
    Check ((Test-Path -LiteralPath (Join-Path $e "BepInEx\core\BepInEx.dll")) -and (Test-Path -LiteralPath (Join-Path $e "winhttp.dll"))) "E legacy shared loader kept"
    Check ((Test-Path -LiteralPath (Join-Path $e "changelog.txt")) -and (Get-Hash (Join-Path $e "changelog.txt")) -eq (Get-Hash (Join-Path $vendor "changelog.txt"))) "E loader-owned changelog kept with loader"
    Check ((Get-Content -LiteralPath (Join-Path $e "Overcooked2_Data\Managed\Assembly-CSharp.dll") -Raw) -eq "NATIVE-GAME-ASSEMBLY-DO-NOT-TOUCH") "E native files intact"

    Write-Host "`n=== F: modified or incomplete BepInEx -> conservative keep ==="
    $f = New-Fixture "F-tampered-core"
    $r = Invoke-Child $newInstall @("-GameDir", $f)
    Check ($r.ExitCode -eq 0) "F install exits 0"
    $tamper = Join-Path $f "BepInEx\core\0Harmony20.dll"
    [System.IO.File]::AppendAllText($tamper, "TAMPERED-BY-TEST")
    $tamperHash = Get-Hash $tamper
    $r = Invoke-Child $newUninstall @("-GameDir", $f)
    Save-Result "F-uninstall-tampered" $r
    Check ($r.ExitCode -eq 0) "F uninstall exits 0"
    Assert-NoPath (Join-Path $f "BepInEx\plugins\OC2SakuraRelay") "F own plugin removed"
    Assert-NoPath (Join-Path $f "BepInEx\config\com.xike.oc2sakurarelay.cfg") "F own config removed"
    Check ((Test-Path -LiteralPath $tamper) -and (Get-Hash $tamper) -eq $tamperHash) "F modified core file left untouched"
    Check (Test-Path -LiteralPath (Join-Path $f "winhttp.dll")) "F loader kept when core differs"
    $f2 = New-Fixture "F2-missing-core-file"
    $r = Invoke-Child $newInstall @("-GameDir", $f2)
    Check ($r.ExitCode -eq 0) "F2 install exits 0"
    Remove-Item -LiteralPath (Join-Path $f2 "BepInEx\core\0Harmony.xml") -Force
    $r = Invoke-Child $newUninstall @("-GameDir", $f2)
    Save-Result "F2-uninstall-incomplete" $r
    Check ($r.ExitCode -eq 0) "F2 uninstall exits 0"
    Assert-NoPath (Join-Path $f2 "BepInEx\plugins\OC2SakuraRelay") "F2 own plugin removed"
    Check (Test-Path -LiteralPath (Join-Path $f2 "winhttp.dll")) "F2 loader kept when core is incomplete"
    Check (Test-Path -LiteralPath (Join-Path $f2 "BepInEx\core\BepInEx.dll")) "F2 remaining core left untouched"
    $f3 = New-Fixture "F3-unrecognized-root-log"
    $r = Invoke-Child $newInstall @("-GameDir", $f3)
    Check ($r.ExitCode -eq 0) "F3 install exits 0"
    $foreignLog = Join-Path $f3 "BepInEx\LogOutput.unrelated.log"
    Write-Text $foreignLog "DO-NOT-TREAT-AS-BEPINEX-OWNED-LOG"
    $r = Invoke-Child $newUninstall @("-GameDir", $f3)
    Save-Result "F3-uninstall-unknown-log" $r
    Check ($r.ExitCode -eq 0) "F3 uninstall exits 0"
    Assert-NoPath (Join-Path $f3 "BepInEx\plugins\OC2SakuraRelay") "F3 own plugin removed"
    Check ((Test-Path -LiteralPath $foreignLog) -and (Get-Content -LiteralPath $foreignLog -Raw) -eq "DO-NOT-TREAT-AS-BEPINEX-OWNED-LOG") "F3 unrecognized log-like file left untouched"
    Check (Test-Path -LiteralPath (Join-Path $f3 "winhttp.dll")) "F3 loader retained because content was not recognized"

    Write-Host "`n=== G: explicit KeepBepInEx then normal retry ==="
    $g = New-Fixture "G-keep-loader"
    $gBase = Get-TreeFingerprint $g
    $r = Invoke-Child $newInstall @("-GameDir", $g)
    Check ($r.ExitCode -eq 0) "G install exits 0"
    $r = Invoke-Child $newUninstall @("-GameDir", $g, "-KeepBepInEx")
    Save-Result "G-uninstall-keep" $r
    Check ($r.ExitCode -eq 0 -and $r.Text.Contains("KeepBepInEx")) "G KeepBepInEx mode reports success"
    Assert-NoPath (Join-Path $g "BepInEx\plugins\OC2SakuraRelay") "G own plugin removed"
    Assert-NoPath (Join-Path $g "BepInEx\config\com.xike.oc2sakurarelay.cfg") "G own config removed"
    Check (Test-Path -LiteralPath (Join-Path $g "winhttp.dll")) "G loader kept by explicit request"
    Check (Test-Path -LiteralPath (Join-Path $g "BepInEx\core\BepInEx.dll")) "G core kept by explicit request"
    Check (Test-Path -LiteralPath (Join-Path $g "BepInEx\OC2SakuraRelay.bepinex-owned.json")) "G ownership record preserved for later cleanup"
    $r = Invoke-Child $newUninstall @("-GameDir", $g)
    Save-Result "G-uninstall-after-keep" $r
    Check ($r.ExitCode -eq 0) "G later normal uninstall exits 0"
    Assert-NoPath (Join-Path $g "BepInEx") "G kept loader later removed automatically"
    Assert-NoPath (Join-Path $g "winhttp.dll") "G entry DLL later removed"
    Check ((Get-TreeFingerprint $g) -eq $gBase) "G native baseline restored after retry"

    Write-Host "`n=== H: standalone uninstaller zip with relative GameDir ==="
    $h = New-Fixture "H-standalone-relative"
    $hBase = Get-TreeFingerprint $h
    $r = Invoke-Child $newInstall @("-GameDir", $h)
    Check ($r.ExitCode -eq 0) "H install exits 0"
    Check (Test-Path -LiteralPath (Join-Path $standaloneRoot "uninstall.ps1")) "H standalone contains uninstall.ps1"
    Check (-not (Test-Path -LiteralPath (Join-Path $standaloneRoot "payload"))) "H standalone has no install payload"
    $relativeH = $h.Substring($root.Length + 1)
    Push-Location $root
    try { $r = Invoke-Child $standaloneUninstall @("-GameDir", $relativeH) } finally { Pop-Location }
    Save-Result "H-standalone-uninstall-relative" $r
    Check ($r.ExitCode -eq 0) "H standalone uninstaller accepts relative GameDir"
    Assert-NoPath (Join-Path $h "BepInEx") "H standalone removed BepInEx"
    Assert-NoPath (Join-Path $h "winhttp.dll") "H standalone removed loader"
    Check ((Get-TreeFingerprint $h) -eq $hBase) "H native baseline restored by standalone tool"
} catch {
    Write-Host ("TEST HARNESS ERROR: " + $_.Exception.Message) -ForegroundColor Red
    Write-Host $_.ScriptStackTrace
    exit 2
}

Write-Host ""
Write-Host ("TOTAL CHECKS=" + $script:checks + " FAILURES=" + $script:failures.Count)
if ($script:failures.Count -gt 0) {
    foreach ($failure in $script:failures) { Write-Host ("FAILED: " + $failure) }
    exit 1
}
exit 0
