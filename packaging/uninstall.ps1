param(
    [string]$GameDir = "",
    [switch]$DryRun,
    [switch]$KeepBepInEx
)

$ErrorActionPreference = "Stop"
$configName = "com.xike.oc2sakurarelay.cfg"
$pluginName = "OC2SakuraRelay"
$markerName = "OC2SakuraRelay.bepinex-owned.json"
$markerComponent = "OC2SakuraRelay-bundled-BepInEx"

# SHA-256 of the official BepInEx 5.4.23.5 x86 files shipped by this project.
# They are used to validate files before the uninstaller agrees to remove the
# bundled loader. They are not a list of files to delete blindly.
$script:BundleHashes = @{
    '.doorstop_version' = '75a2f501000d4fe28f74bc7ee66dae5581959d28b6c44f0c1b0c05cd5ba261e6'
    'changelog.txt' = 'b184d858cb0ff6614ca8ce0247fb0d186cabc91ed7e4d4d9d57ea3d744ce98b5'
    'doorstop_config.ini' = '4d5c6dfa0f771c6a5b1b0c559aca0bd0ece7d08b08fff894708dc3b73ce73cfc'
    'winhttp.dll' = 'cc643b54484f694a8e0e6641cac79d74141009afc9e24d826f6fd7fd48fd182a'
    'BepInEx\core\0Harmony.dll' = '1a21cc03424fc82c3dd1346905d16494536b9595ae4162228d99fb7c285c1031'
    'BepInEx\core\0Harmony.xml' = 'd1f02fc3ada3a13da307de421225bfe56ebe24064370980979391c4be021672f'
    'BepInEx\core\0Harmony20.dll' = 'c755a5ab2712915a32f9a850d580a8c1b70ff1653bc76600f2767aa8ffccc663'
    'BepInEx\core\BepInEx.dll' = '8255b28902886085c578b9e427d3073c97002db85176d2090cdeda90ef14ce70'
    'BepInEx\core\BepInEx.Harmony.dll' = '00c8f2ac48593e4d45ce4eb26ce4e68b18113c5c489b38b8bf0850f65830d601'
    'BepInEx\core\BepInEx.Harmony.xml' = 'a04fedf08f7c81f5d01aba6f2840a7ffce50b79bbd24587d8dbe69ab73971d29'
    'BepInEx\core\BepInEx.Preloader.dll' = '55d3895351a9d16b63b6f35f1c01b44ac650979e853d0bd3a442b92a082af64f'
    'BepInEx\core\BepInEx.Preloader.xml' = '33275b2783b7b99495a02c098ee86d6a9a2783e884a5c9369021f20c94cf99e7'
    'BepInEx\core\BepInEx.xml' = '7ba2266061b9f8a9f146218a312bfdd0d7f2b53a99a7e66c957215c6b66ca0d7'
    'BepInEx\core\HarmonyXInterop.dll' = '7ce1342d3afa0334b59a3e38c0aed15e162b9abe9d46f95f34be44af47f3b493'
    'BepInEx\core\Mono.Cecil.dll' = '7ae470288fff4a402899c254d0a76cefef55877f5c54f96e83c797cc5bb6e2f6'
    'BepInEx\core\Mono.Cecil.Mdb.dll' = '5896d1898f616701fff18f3b2c71e6b844d2390ef9f41e1c5fccce8cb27c698e'
    'BepInEx\core\Mono.Cecil.Pdb.dll' = '174db44a067f58561510af746f3caeb032037762c57a31c8d9ee32db25174984'
    'BepInEx\core\Mono.Cecil.Rocks.dll' = '54ac539fb5ddc8b44c0e9acd0fcb7324f89d1a072edf8ebc1b06dd691e3d3927'
    'BepInEx\core\MonoMod.RuntimeDetour.dll' = '40e49bb314391cd7bddc2644f8553eeba92c194b940836b103df16955c464e0c'
    'BepInEx\core\MonoMod.RuntimeDetour.xml' = '54887808960d156550b37d602d08847607aa9e908d039f2765fb0b5e79394aa4'
    'BepInEx\core\MonoMod.Utils.dll' = '9d1495f147ac93c4f81f84538c1a326e8f8a6aefc78d6289d798f3ce1162c5e9'
    'BepInEx\core\MonoMod.Utils.xml' = '0577b362023a3432d6e8d7934c5eddc3e08fdbb19e191af083e341562c5ede38'
}

function Test-GameDir([string]$path) {
    if ([string]::IsNullOrWhiteSpace($path)) { return $false }
    try {
        return (Test-Path -LiteralPath (Join-Path $path "Overcooked2.exe") -PathType Leaf) -and
               (Test-Path -LiteralPath (Join-Path $path "Overcooked2_Data\Managed\Assembly-CSharp.dll") -PathType Leaf)
    } catch { return $false }
}

function Add-Candidate([System.Collections.ArrayList]$list, [string]$path) {
    if ([string]::IsNullOrWhiteSpace($path)) { return }
    $path = $path.Trim().TrimEnd('\')
    if ($list -notcontains $path) { [void]$list.Add($path) }
}

function Find-GameDirs {
    $candidates = New-Object System.Collections.ArrayList
    $steamRoots = New-Object System.Collections.ArrayList
    foreach ($key in @("HKCU:\Software\Valve\Steam", "HKLM:\SOFTWARE\WOW6432Node\Valve\Steam", "HKLM:\SOFTWARE\Valve\Steam")) {
        if (Test-Path -LiteralPath $key) {
            try {
                $props = Get-ItemProperty -LiteralPath $key
                Add-Candidate $steamRoots ([string]$props.SteamPath)
                Add-Candidate $steamRoots ([string]$props.InstallPath)
            } catch { }
        }
    }
    if (${env:ProgramFiles(x86)}) { Add-Candidate $steamRoots (Join-Path ${env:ProgramFiles(x86)} "Steam") }
    if ($env:ProgramFiles) { Add-Candidate $steamRoots (Join-Path $env:ProgramFiles "Steam") }
    foreach ($drive in Get-PSDrive -PSProvider FileSystem) {
        if ($drive.Root) {
            Add-Candidate $steamRoots (Join-Path $drive.Root "SteamLibrary")
            Add-Candidate $steamRoots (Join-Path $drive.Root "Steam")
        }
    }
    foreach ($root in $steamRoots) {
        Add-Candidate $candidates (Join-Path $root "steamapps\common\Overcooked! 2")
        $vdf = Join-Path $root "steamapps\libraryfolders.vdf"
        if (Test-Path -LiteralPath $vdf -PathType Leaf) {
            try {
                $text = Get-Content -LiteralPath $vdf -Raw -Encoding UTF8
                foreach ($match in [regex]::Matches($text, '(?m)^\s*"(?:path|[0-9]+)"\s+"([^"]+)"')) {
                    $libraryPath = $match.Groups[1].Value.Replace('\\', '\')
                    Add-Candidate $candidates (Join-Path $libraryPath "steamapps\common\Overcooked! 2")
                }
            } catch { }
        }
    }
    $found = New-Object System.Collections.ArrayList
    foreach ($candidate in $candidates) {
        if ((Test-GameDir $candidate) -and ($found -notcontains $candidate)) { [void]$found.Add($candidate) }
    }
    return @($found)
}

function Test-IsReparse([string]$path) {
    $item = Get-Item -LiteralPath $path -Force -ErrorAction SilentlyContinue
    if ($null -eq $item) { return $false }
    return (($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0)
}

function Test-RegularFile([string]$path) {
    $item = Get-Item -LiteralPath $path -Force -ErrorAction SilentlyContinue
    return ($null -ne $item) -and (-not $item.PSIsContainer) -and (-not (($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0))
}

function Get-Sha256([string]$path) {
    return (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Get-FileMatch([string]$path, [string]$expectedHash) {
    if (-not (Test-RegularFile $path)) { return $false }
    try { return ((Get-Sha256 $path) -eq $expectedHash) } catch { return $false }
}

function Test-ValidOwnershipMarker([string]$path) {
    if (-not (Test-RegularFile $path)) { return $false }
    try {
        $marker = Get-Content -LiteralPath $path -Raw -Encoding UTF8 | ConvertFrom-Json
        if ([int]$marker.schema -ne 1) { return $false }
        if ([string]$marker.component -ne $markerComponent) { return $false }
        if ($null -eq $marker.ownedFiles) { return $false }
        if ($null -eq $marker.ownedFiles.PSObject.Properties['winhttp.dll']) { return $false }
        if ($null -eq $marker.ownedFiles.PSObject.Properties['BepInEx\core\BepInEx.dll']) { return $false }
        return $true
    } catch { return $false }
}

# Returns $true only when the bundled BepInEx appears to be dedicated to this
# project and every file that the uninstaller would remove is accounted for.
function Test-CanRemoveBundledBepInEx([string]$root, [string]$bepDir, [string]$pluginDir, [string]$configDir, [bool]$markerValid, [ref]$whyNot) {
    $whyNot.Value = ""
    $loaderFiles = @("winhttp.dll", "doorstop_config.ini", ".doorstop_version")
    foreach ($name in $loaderFiles) {
        $target = Join-Path $root $name
        if (-not (Get-FileMatch $target $script:BundleHashes[$name])) {
            $whyNot.Value = ("加载器文件缺失或哈希不匹配：" + $name)
            return $false
        }
    }
    if (-not (Test-Path -LiteralPath $bepDir -PathType Container)) {
        $whyNot.Value = "找不到 BepInEx 目录"
        return $false
    }
    # Do not recurse through a junction/symlink when reasoning about deletion.
    $entries = @()
    try { $entries = @(Get-ChildItem -LiteralPath $bepDir -Recurse -Force -ErrorAction Stop) } catch {
        $whyNot.Value = "无法安全检查 BepInEx 目录"
        return $false
    }
    $foreign = New-Object System.Collections.ArrayList
    foreach ($entry in $entries) {
        if (($entry.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
            $whyNot.Value = "BepInEx 内存在符号链接/目录联接，拒绝自动删除"
            return $false
        }
        $rel = $entry.FullName.Substring($bepDir.Length + 1)
        $isDir = $entry.PSIsContainer

        # Files that belong to this MOD and will be removed first.
        $ownPlugin = "plugins\" + $pluginName
        if (($rel -eq $ownPlugin) -or $rel.StartsWith($ownPlugin + "\", [System.StringComparison]::OrdinalIgnoreCase)) { continue }
        if (-not $isDir -and $rel.StartsWith("config\", [System.StringComparison]::OrdinalIgnoreCase)) {
            $leaf = $rel.Substring(7)
            if (-not $leaf.Contains("\")) {
                if (($leaf -eq $configName) -or $leaf.StartsWith($configName + ".bak-", [System.StringComparison]::OrdinalIgnoreCase)) { continue }
            }
        }
        if (-not $isDir -and (-not $rel.Contains("\")) -and $rel.StartsWith("OC2SakuraRelay-status", [System.StringComparison]::OrdinalIgnoreCase) -and $rel.EndsWith(".log", [System.StringComparison]::OrdinalIgnoreCase)) { continue }

        if ($markerValid -and -not $isDir -and $rel -eq $markerName) { continue }
        if ($isDir -and $rel -in @("cache", "config", "core", "patchers", "plugins")) { continue }
        if ($rel.StartsWith("cache\", [System.StringComparison]::OrdinalIgnoreCase)) { continue }

        if (-not $isDir -and $rel -eq "config\BepInEx.cfg") { continue }
        if (-not $isDir -and (-not $rel.Contains("\")) -and $rel -match '^LogOutput\.(?:log(?:\.\d+)?|pre-v030-live\.log|v030-prev\.log)$') { continue }

        if (-not $isDir -and $rel.StartsWith("core\", [System.StringComparison]::OrdinalIgnoreCase)) {
            $mapKey = "BepInEx\" + $rel
            if ($script:BundleHashes.ContainsKey($mapKey)) {
                if ((Get-Sha256 $entry.FullName) -eq $script:BundleHashes[$mapKey]) { continue }
                $whyNot.Value = ("随包 BepInEx 文件被修改：" + $rel)
                return $false
            }
        }
        [void]$foreign.Add($rel)
    }
    # Every immutable file known to come with the bundled loader must still be
    # present with the expected content. Missing files are not silently ignored.
    foreach ($key in @($script:BundleHashes.Keys)) {
        if (-not $key.StartsWith("BepInEx\core\", [System.StringComparison]::OrdinalIgnoreCase)) { continue }
        $rel = $key.Substring(8)
        $target = Join-Path $bepDir $rel
        if (-not (Get-FileMatch $target $script:BundleHashes[$key])) {
            $whyNot.Value = ("随包 BepInEx 文件缺失或哈希不匹配：" + $rel)
            return $false
        }
    }
    if ($foreign.Count -gt 0) {
        $sample = @($foreign | Select-Object -First 4) -join "、"
        if ($foreign.Count -gt 4) { $sample += " 等" }
        $whyNot.Value = ("检测到其他插件、配置或无法确认的内容：" + $sample)
        return $false
    }
    return $true
}

try {
    Write-Host "========================================================"
    Write-Host "  《胡闹厨房2》樱花中继 MOD 一键卸载/恢复原生工具"
    Write-Host "========================================================"
    if ([string]::IsNullOrWhiteSpace($GameDir)) {
        $foundDirs = @(Find-GameDirs)
        if ($foundDirs.Count -eq 0) {
            $GameDir = (Read-Host "未自动找到游戏，请粘贴游戏文件夹").Trim().Trim('"')
        } elseif ($foundDirs.Count -eq 1) {
            $GameDir = $foundDirs[0]
        } else {
            Write-Host "找到多个游戏文件夹，请输入序号："
            for ($i = 0; $i -lt $foundDirs.Count; $i++) { Write-Host ("  [" + ($i + 1) + "] " + $foundDirs[$i]) }
            $choice = 0
            while ($choice -lt 1 -or $choice -gt $foundDirs.Count) { [void][int]::TryParse((Read-Host "序号"), [ref]$choice) }
            $GameDir = $foundDirs[$choice - 1]
        }
    }
    $GameDir = $GameDir.Trim().Trim('"').TrimEnd('\')
    if (-not (Test-GameDir $GameDir)) { throw "游戏文件夹无效：$GameDir" }
    $GameDir = (Resolve-Path -LiteralPath $GameDir).Path.TrimEnd('\')
    if (Get-Process -Name "Overcooked2" -ErrorAction SilentlyContinue) { throw "请先保存并完全退出《胡闹厨房2》，再运行卸载。" }

    $bepDir = Join-Path $GameDir "BepInEx"
    $pluginsDir = Join-Path $bepDir "plugins"
    $pluginDir = Join-Path $pluginsDir $pluginName
    $configDir = Join-Path $bepDir "config"
    $markerPath = Join-Path $bepDir $markerName
    $configFiles = @()
    $statusFiles = @()
    $pluginExists = Test-Path -LiteralPath $pluginDir

    # Refuse to follow an unexpected reparse point out of the game directory.
    foreach ($guard in @($bepDir, $pluginsDir, $pluginDir, $configDir)) {
        if ((Test-Path -LiteralPath $guard) -and (Test-IsReparse $guard)) {
            throw ("检测到符号链接/目录联接，拒绝自动删除：" + $guard)
        }
    }
    if (Test-Path -LiteralPath $configDir -PathType Container) {
        $configFiles = @(Get-ChildItem -LiteralPath $configDir -Force -File -ErrorAction SilentlyContinue | Where-Object {
            $_.Name -eq $configName -or $_.Name.StartsWith($configName + ".bak-", [System.StringComparison]::OrdinalIgnoreCase)
        })
    }
    if (Test-Path -LiteralPath $bepDir -PathType Container) {
        $statusFiles = @(Get-ChildItem -LiteralPath $bepDir -Force -File -ErrorAction SilentlyContinue | Where-Object {
            $_.Name.StartsWith("OC2SakuraRelay-status", [System.StringComparison]::OrdinalIgnoreCase) -and $_.Name.EndsWith(".log", [System.StringComparison]::OrdinalIgnoreCase)
        })
    }
    $markerValid = Test-ValidOwnershipMarker $markerPath
    $modPresent = $pluginExists -or ($configFiles.Count -gt 0) -or ($statusFiles.Count -gt 0)

    $removeBepInEx = $false
    $removeReason = ""
    $keepReason = ""
    if ($KeepBepInEx) {
        $keepReason = "已指定 -KeepBepInEx，只删除本 MOD"
    } elseif ($markerValid) {
        $why = ""
        if (Test-CanRemoveBundledBepInEx $GameDir $bepDir $pluginDir $configDir $true ([ref]$why)) {
            $removeBepInEx = $true
            $removeReason = "安装器的 BepInEx 所有权记录有效，且没有其他插件或未确认内容"
        } else { $keepReason = $why }
    } elseif ($modPresent -and (Test-Path -LiteralPath $bepDir -PathType Container)) {
        # v0.1–v0.3.1 installers did not write an ownership record. Accept a
        # strictly pristine bundled tree only; never guess when anything differs.
        $why = ""
        if (Test-CanRemoveBundledBepInEx $GameDir $bepDir $pluginDir $configDir $false ([ref]$why)) {
            $removeBepInEx = $true
            $removeReason = "旧版安装器的目录特征与随包 BepInEx 5.4.23.5 完全一致，且没有其他插件或未确认内容"
        } else { $keepReason = $why }
    } elseif (Test-Path -LiteralPath $bepDir -PathType Container) {
        $keepReason = "未找到本 MOD，也没有可验证的随包 BepInEx 所有权记录"
    } else {
        $keepReason = "未找到 BepInEx 目录"
    }

    $modPaths = New-Object System.Collections.ArrayList
    if ($pluginExists) { [void]$modPaths.Add($pluginDir) }
    foreach ($file in $configFiles) { [void]$modPaths.Add($file.FullName) }
    foreach ($file in $statusFiles) { [void]$modPaths.Add($file.FullName) }

    if (($modPaths.Count -eq 0) -and (-not $removeBepInEx)) {
        Write-Host ($keepReason + "。")
        Write-Host "没有在这款游戏中找到本 MOD 或可清理的随包加载器；无需卸载。"
        exit 0
    }

    $ownedChangelog = $false
    if ($removeBepInEx) {
        $changelog = Join-Path $GameDir "changelog.txt"
        if (Get-FileMatch $changelog $script:BundleHashes["changelog.txt"]) { $ownedChangelog = $true }
    }

    if ($DryRun) {
        Write-Host "DryRun：只显示计划，不删除或改动任何文件。"
        Write-Host "游戏目录：$GameDir"
        if ($modPaths.Count -gt 0) {
            Write-Host "将删除本 MOD 的文件："
            foreach ($target in $modPaths) { Write-Host ("  " + $target) }
        }
        if ($removeBepInEx) {
            Write-Host ("将恢复原生启动方式（" + $removeReason + "）：")
            foreach ($name in @("winhttp.dll", "doorstop_config.ini", ".doorstop_version")) { Write-Host ("  " + (Join-Path $GameDir $name)) }
            if ($ownedChangelog) { Write-Host ("  " + (Join-Path $GameDir "changelog.txt")) }
            Write-Host ("  " + $bepDir)
        } else {
            Write-Host ("将保留 BepInEx（" + $keepReason + "）。本 MOD 文件移除后，其他插件仍可正常使用。")
        }
        exit 0
    }

    foreach ($target in $modPaths) {
        Remove-Item -LiteralPath $target -Recurse -Force -ErrorAction Stop
        Write-Host ("已移除：" + $target)
    }

    if ($removeBepInEx) {
        # Remove the actual injection entry first. Once winhttp.dll is gone the
        # game boots natively even if removing a later file were interrupted.
        foreach ($name in @("winhttp.dll", "doorstop_config.ini", ".doorstop_version")) {
            $target = Join-Path $GameDir $name
            if (Test-Path -LiteralPath $target -PathType Leaf) {
                Remove-Item -LiteralPath $target -Force -ErrorAction Stop
                Write-Host ("已移除随包加载器文件：" + $target)
            }
        }
        if ($ownedChangelog) {
            $target = Join-Path $GameDir "changelog.txt"
            Remove-Item -LiteralPath $target -Force -ErrorAction Stop
            Write-Host ("已移除随包文档：" + $target)
        }
        if (Test-Path -LiteralPath $bepDir) {
            Remove-Item -LiteralPath $bepDir -Recurse -Force -ErrorAction Stop
            Write-Host ("已移除随包 BepInEx 目录：" + $bepDir)
        }
        foreach ($name in @("winhttp.dll", "doorstop_config.ini", ".doorstop_version")) {
            if (Test-Path -LiteralPath (Join-Path $GameDir $name)) { throw ("清理后仍存在：" + $name) }
        }
        Write-Host ""
        Write-Host "完成：本 MOD 已卸载，随包且未被其他 MOD 使用的 BepInEx 也已自动移除。游戏恢复原生启动方式；未改动游戏本体文件。"
    } else {
        Write-Host ""
        Write-Host "完成：本 MOD 的插件、配置/备份和状态日志已删除。"
        if ($keepReason -ne "未找到 BepInEx 目录") {
            Write-Host ("BepInEx 加载器已保留：" + $keepReason + "。")
            Write-Host "删除的只有本 MOD 的命名空间文件；其他 MOD、共享 BepInEx 文件和原生游戏文件均未改动。"
        }
    }
} catch {
    Write-Host ""
    Write-Host ("卸载失败：" + $_.Exception.Message) -ForegroundColor Red
    exit 1
}
