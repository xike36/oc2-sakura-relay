param(
    [string]$GameDir = "",
    [int]$LocalPort = 24820,
    [ValidateRange(20, 600)]
    [int]$MeasureSeconds = 20,
    [switch]$NoAutoSelect,
    [switch]$DryRun
)

$ErrorActionPreference = "Stop"
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$payloadDir = Join-Path $scriptDir "payload"
$configName = "com.xike.oc2sakurarelay.cfg"
$pluginName = "OC2SakuraRelay"
$bundleOwnerMarkerName = "OC2SakuraRelay.bepinex-owned.json"
$bundleOwnerMarkerComponent = "OC2SakuraRelay-bundled-BepInEx"

function Write-Step([string]$text) {
    Write-Host ""
    Write-Host ("== " + $text)
}

function Test-GameDir([string]$path) {
    if ([string]::IsNullOrWhiteSpace($path)) { return $false }
    try {
        return (Test-Path -LiteralPath (Join-Path $path "Overcooked2.exe") -PathType Leaf) -and
               (Test-Path -LiteralPath (Join-Path $path "Overcooked2_Data\Managed\Assembly-CSharp.dll") -PathType Leaf)
    } catch {
        return $false
    }
}

function Get-PeMachine([string]$path) {
    $stream = [System.IO.File]::OpenRead($path)
    try {
        $reader = New-Object System.IO.BinaryReader($stream)
        try {
            $stream.Position = 0x3c
            $peOffset = $reader.ReadInt32()
            $stream.Position = $peOffset + 4
            return $reader.ReadUInt16()
        } finally { $reader.Dispose() }
    } finally { $stream.Dispose() }
}

function Add-Candidate([System.Collections.ArrayList]$list, [string]$path) {
    if ([string]::IsNullOrWhiteSpace($path)) { return }
    $path = $path.Trim().TrimEnd('\')
    if ($list -notcontains $path) { [void]$list.Add($path) }
}

function Find-GameDirs {
    $candidates = New-Object System.Collections.ArrayList
    $steamRoots = New-Object System.Collections.ArrayList

    $registryKeys = @(
        "HKCU:\Software\Valve\Steam",
        "HKLM:\SOFTWARE\WOW6432Node\Valve\Steam",
        "HKLM:\SOFTWARE\Valve\Steam"
    )
    foreach ($key in $registryKeys) {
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

function New-RelaySecret {
    $alphabet = "abcdefghjkmnpqrstuvwxyz23456789"
    $bytes = New-Object byte[] 24
    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    try { $rng.GetBytes($bytes) } finally { $rng.Dispose() }
    $builder = New-Object System.Text.StringBuilder
    foreach ($value in $bytes) { [void]$builder.Append($alphabet[$value % $alphabet.Length]) }
    return $builder.ToString()
}

function Test-RelaySecret([string]$value) {
    return (-not [string]::IsNullOrEmpty($value)) -and ($value.Length -ge 12) -and ($value.Length -le 128) -and ($value -cmatch '^[A-Za-z0-9_-]+$')
}

function Test-TunnelEndpoint([string]$value) {
    if ([string]::IsNullOrWhiteSpace($value)) { return $false }
    $colon = $value.LastIndexOf(':')
    if ($colon -le 0 -or $colon -ge ($value.Length - 1)) { return $false }
    $hostPart = $value.Substring(0, $colon).Trim()
    $portPart = $value.Substring($colon + 1).Trim()
    if ($hostPart -notmatch '^[A-Za-z0-9](?:[A-Za-z0-9.-]*[A-Za-z0-9])?$') { return $false }
    $port = 0
    if (-not [int]::TryParse($portPart, [ref]$port)) { return $false }
    return ($port -ge 1) -and ($port -le 65535)
}

function Write-ConfigText([string]$roleName, [string]$endpoint, [int]$port, [string]$sharedSecret, [bool]$autoSelect, [int]$measureSeconds) {
    $addressValue = ""
    if ($roleName -eq "guest") { $addressValue = $endpoint }
    $autoValue = if ($autoSelect) { "true" } else { "false" }
    return "[Relay]`r`nEnabled = true`r`nTunnelAddress = $addressValue`r`nLocalPort = $port`r`nSecret = $sharedSecret`r`nAutoSelect = $autoValue`r`nMeasureSeconds = $measureSeconds`r`n"
}

try {
    Write-Host "========================================================"
    Write-Host "  《胡闹厨房2》樱花中继 MOD 一键安装（v0.6.0）"
    Write-Host "========================================================"

    if (-not (Test-Path -LiteralPath (Join-Path $payloadDir "BepInEx\core\BepInEx.dll") -PathType Leaf) -or
        -not (Test-Path -LiteralPath (Join-Path $payloadDir "winhttp.dll") -PathType Leaf) -or
        -not (Test-Path -LiteralPath (Join-Path $payloadDir "BepInEx\plugins\$pluginName\$pluginName.dll") -PathType Leaf)) {
        throw "安装包不完整：payload 里缺少 BepInEx 或 MOD 文件。请重新完整解压整个压缩包后再运行。"
    }

    if ([string]::IsNullOrWhiteSpace($GameDir)) {
        Write-Step "查找《胡闹厨房2》"
        $foundDirs = @(Find-GameDirs)
        if ($foundDirs.Count -eq 0) {
            Write-Host "没有自动找到游戏。请粘贴包含 Overcooked2.exe 的游戏文件夹路径。"
            $GameDir = (Read-Host "游戏文件夹").Trim().Trim('"')
        } elseif ($foundDirs.Count -eq 1) {
            $GameDir = $foundDirs[0]
            Write-Host ("已找到游戏：" + $GameDir)
        } else {
            Write-Host "找到多个游戏文件夹，请输入序号："
            for ($i = 0; $i -lt $foundDirs.Count; $i++) { Write-Host ("  [" + ($i + 1) + "] " + $foundDirs[$i]) }
            $choice = 0
            while ($choice -lt 1 -or $choice -gt $foundDirs.Count) {
                $raw = Read-Host "序号"
                [void][int]::TryParse($raw, [ref]$choice)
            }
            $GameDir = $foundDirs[$choice - 1]
        }
    }
    $GameDir = $GameDir.Trim().Trim('"').TrimEnd('\')
    if (-not (Test-GameDir $GameDir)) {
        throw "这不是有效的《胡闹厨房2》游戏文件夹（应包含 Overcooked2.exe 和 Overcooked2_Data\Managed\Assembly-CSharp.dll）：$GameDir"
    }
    Write-Host ("游戏目录：" + $GameDir)

    if (Get-Process -Name "Overcooked2" -ErrorAction SilentlyContinue) {
        throw "检测到《胡闹厨房2》正在运行。请先保存并完全退出游戏，再重新运行安装。"
    }

    $gameMachine = Get-PeMachine (Join-Path $GameDir "Overcooked2.exe")
    $payloadMachine = Get-PeMachine (Join-Path $payloadDir "winhttp.dll")
    if ($gameMachine -ne 0x14c -or $payloadMachine -ne 0x14c) {
        throw "本安装包附带的是 32 位（x86）BepInEx，只适用于 32 位的 Overcooked2.exe。检测到游戏或安装包架构不匹配，已停止安装。"
    }

    $hasLoader = Test-Path -LiteralPath (Join-Path $GameDir "winhttp.dll") -PathType Leaf
    $hasCore = Test-Path -LiteralPath (Join-Path $GameDir "BepInEx\core\BepInEx.dll") -PathType Leaf
    $hasLoaderLeftover = $false
    foreach ($loaderMarker in @("doorstop_config.ini", ".doorstop_version")) {
        if (Test-Path -LiteralPath (Join-Path $GameDir $loaderMarker)) { $hasLoaderLeftover = $true }
    }
    $hasAnyLoaderMarker = $hasLoader -or $hasLoaderLeftover
    $bepInExDirExists = Test-Path -LiteralPath (Join-Path $GameDir "BepInEx")
    $bepInExEmpty = $false
    if ($bepInExDirExists) {
        $bepInExEmpty = (@(Get-ChildItem -LiteralPath (Join-Path $GameDir "BepInEx") -Force -ErrorAction SilentlyContinue).Count -eq 0)
    }
    $installBepInEx = $false
    if ($hasLoader -and $hasCore) {
        if ((Get-PeMachine (Join-Path $GameDir "winhttp.dll")) -ne $gameMachine) {
            throw "检测到已安装的 BepInEx 加载器与游戏架构不一致（可能是误装的 x64 版）。请先卸载/移除原有 x64 版 winhttp.dll、doorstop_config.ini、.doorstop_version 和 BepInEx 目录，再重新运行本安装程序。"
        }
        Write-Host "检测到游戏已安装 BepInEx：将保留其原有文件与插件，仅安装/更新本 MOD。"
    } elseif ((-not $hasAnyLoaderMarker) -and (-not $hasCore) -and ((-not $bepInExDirExists) -or $bepInExEmpty)) {
        $installBepInEx = $true
        Write-Host "未检测到 BepInEx：安装包会一并安装官方 BepInEx 5.4.23.5（win x86）。"
    } else {
        throw "检测到不完整的加载器或 BepInEx 目录（加载器痕迹 / BepInEx\core 不一致）。为避免破坏已有 MOD，已停止安装。请先恢复原来的 BepInEx 再安装。"
    }

    # Normal installs are always hosts. Guests switch to the join configuration
    # in-game from the F8 console (/oc2r join ...), so the installer has no role
    # or password questions.
    $Role = "host"
    $TunnelAddress = ""
    Write-Host "本机角色：主机（默认，无需选择）"
    if ($LocalPort -lt 1024 -or $LocalPort -gt 65535) { throw "LocalPort 必须在 1024–65535 之间，推荐 24820。" }
    if ($NoAutoSelect) {
        Write-Host "自动选路：已关闭（始终优先走樱花中转）。"
    } else {
        Write-Host ("自动选路：开启。联机后先测速约 " + $MeasureSeconds + " 秒，丢包率优先、延迟其次；游戏中按 F8 可查看结果、共享口令或手动选路。")
    }

    Write-Step "共享口令"
    $Secret = New-RelaySecret
    if (-not (Test-RelaySecret $Secret) -or $Secret.Length -ne 24) { throw "随机共享口令生成失败：应为 24 位安全字符。" }
    Write-Host "已自动生成 24 位随机共享口令；安装完成后会显示，也可随时在游戏内按 F8 查看。"

    $pluginDir = Join-Path $GameDir "BepInEx\plugins\$pluginName"
    $configDir = Join-Path $GameDir "BepInEx\config"
    $configPath = Join-Path $configDir $configName
    $configText = Write-ConfigText $Role $TunnelAddress $LocalPort $Secret (-not $NoAutoSelect) $MeasureSeconds

    if ($DryRun) {
        Write-Step "DryRun：没有改动任何文件"
        Write-Host ("将安装 BepInEx：" + $installBepInEx)
        Write-Host ("将复制插件到：" + $pluginDir)
        Write-Host ("将写入配置：" + $configPath)
        Write-Host "配置预览（上面的 24 位随机口令仅用于预览，本次未写入任何文件）："
        Write-Host $configText
        exit 0
    }

    Write-Step "安装文件"
    # Files extracted from a downloaded ZIP may carry Mark-of-the-Web. Remove it from the
    # bundled binaries so Windows / .NET will not refuse to load the plugin on first launch.
    try {
        Get-ChildItem -LiteralPath $payloadDir -Recurse -File | ForEach-Object {
            Unblock-File -LiteralPath $_.FullName -ErrorAction SilentlyContinue
        }
    } catch { }
    if ($installBepInEx) {
        # changelog.txt is BepInEx's top-level release note. Never copy it over
        # a game file that might already have that name; it is not needed at runtime.
        $pluginSourceDir = (Join-Path $payloadDir "BepInEx\plugins\$pluginName").TrimEnd('\')
        $ownedBundleHashes = [ordered]@{}
        $bundleEntries = @(Get-ChildItem -LiteralPath $payloadDir -Force | Where-Object { $_.Name -ne "changelog.txt" })
        foreach ($entry in $bundleEntries) {
            Copy-Item -LiteralPath $entry.FullName -Destination $GameDir -Recurse -Force
            $sourceFiles = @()
            if ($entry.PSIsContainer) {
                $sourceFiles = @(Get-ChildItem -LiteralPath $entry.FullName -Recurse -File -Force)
            } else {
                $sourceFiles = @($entry)
            }
            foreach ($file in $sourceFiles) {
                if ($file.FullName.StartsWith($pluginSourceDir + "\", [System.StringComparison]::OrdinalIgnoreCase)) { continue }
                $rel = $file.FullName.Substring($payloadDir.Length + 1)
                $ownedBundleHashes[$rel] = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
            }
        }
        $ownerRecord = [ordered]@{
            schema = 1
            component = $bundleOwnerMarkerComponent
            bepinexVersion = "5.4.23.5"
            installedUtc = (Get-Date).ToUniversalTime().ToString("o")
            ownedFiles = $ownedBundleHashes
        }
        $ownerRecordPath = Join-Path $GameDir ("BepInEx\" + $bundleOwnerMarkerName)
        [System.IO.File]::WriteAllText($ownerRecordPath, ($ownerRecord | ConvertTo-Json -Depth 5), (New-Object System.Text.UTF8Encoding($false)))
        Write-Host "已复制官方 BepInEx 5.4.23.5（x86）和本 MOD，并记录随包加载器的所有权，便于以后安全一键卸载。"
    } else {
        if (-not (Test-Path -LiteralPath $pluginDir)) { [void](New-Item -ItemType Directory -Path $pluginDir -Force) }
        $sourceDll = Join-Path $payloadDir "BepInEx\plugins\$pluginName\$pluginName.dll"
        $sourceReadme = Join-Path $payloadDir "BepInEx\plugins\$pluginName\README.txt"
        Copy-Item -LiteralPath $sourceDll -Destination (Join-Path $pluginDir "$pluginName.dll") -Force
        if (Test-Path -LiteralPath $sourceReadme -PathType Leaf) {
            Copy-Item -LiteralPath $sourceReadme -Destination (Join-Path $pluginDir "README.txt") -Force
        }
        Write-Host "已安装/更新本 MOD（未改动原有 BepInEx 文件和其他插件）。"
    }

    if (-not (Test-Path -LiteralPath $configDir)) { [void](New-Item -ItemType Directory -Path $configDir -Force) }
    if (Test-Path -LiteralPath $configPath -PathType Leaf) {
        $backupPath = $configPath + ".bak-" + (Get-Date -Format "yyyyMMdd-HHmmss")
        Copy-Item -LiteralPath $configPath -Destination $backupPath -Force
        Write-Host ("已备份旧配置到：" + $backupPath)
    }
    [System.IO.File]::WriteAllText($configPath, $configText, (New-Object System.Text.UTF8Encoding($false)))
    Write-Host ("已写入配置：" + $configPath)

    Write-Host ""
    Write-Host "==================== 安装完成 ===================="
    Write-Host ("已安装到：" + $GameDir)
    Write-Host "本机角色：主机（默认安装）"
    Write-Host ("共享口令（24 位随机生成，发给队友）：" + $Secret)
    Write-Host ("主机本地 UDP 监听端口：" + $LocalPort)
    Write-Host ""
    Write-Host "接下来："
    Write-Host ("  1. 在樱花客户端创建【UDP】隧道，本地地址 127.0.0.1、本地端口 " + $LocalPort + "。启动后复制樱花的公网连接地址。")
    Write-Host "  2. 把樱花公网连接地址和上面的共享口令私下发给队友（不要发到公开群）。"
    Write-Host "  3. 队友同样安装 v0.6.0 并正常启动游戏（不用选择角色，默认也是主机）。"
    Write-Host "     队友到主菜单后按 F8，在输入框执行下面这行切换成加入者；看到成功后再接受你的邀请："
    Write-Host ("       /oc2r join 樱花公网地址:端口 " + $Secret)
    Write-Host ("  4. 你正常开房间邀请队友。进入联机并收到游戏数据后，默认约 " + $MeasureSeconds + " 秒自动对比两条路径。")
    Write-Host ""
    Write-Host "以后在游戏内按 F8，即可查看本机角色、当前共享口令、连接状态、测速进度、延迟和丢包率；点“复制口令”可把共享口令复制到剪贴板。"
    Write-Host "输入 /oc2r status 刷新，/oc2r test 30 可由主机重新测速，/oc2r help 查看全部命令。"
    Write-Host "共享口令只在本机 F8 面板明文显示，不会写入状态日志或 LogOutput.log；请勿公开分享面板截图。"
    Write-Host "完整说明、常见问题和卸载方法请看随包的 README.txt。"
} catch {
    Write-Host ""
    Write-Host ("安装失败：" + $_.Exception.Message) -ForegroundColor Red
    exit 1
}
