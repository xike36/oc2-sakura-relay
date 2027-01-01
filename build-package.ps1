param(
    [string]$Version = "0.6.0"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$srcProject = Join-Path $root "src\OC2SakuraRelay.csproj"
$srcDll = Join-Path $root "src\bin\Release\OC2SakuraRelay.dll"
$bepRoot = Join-Path $root "vendor\bepinex\x86-5.4.23.5"
$packaging = Join-Path $root "packaging"
$dist = Join-Path $root "dist"
$packageName = "OC2SakuraRelay-v$Version"
$stage = Join-Path $dist $packageName
$zip = Join-Path $dist ($packageName + ".zip")

Write-Host "[1/8] 编译 MOD"
& dotnet build $srcProject -c Release --nologo -v:minimal
if ($LASTEXITCODE -ne 0) { throw "dotnet build 失败，退出码 $LASTEXITCODE" }
if (-not (Test-Path -LiteralPath $srcDll -PathType Leaf)) { throw "找不到编译输出：$srcDll" }
$builtVersion = [System.Reflection.AssemblyName]::GetAssemblyName($srcDll).Version.ToString()
$builtSemver = ($builtVersion -split '\.')[0..2] -join '.'; if ($builtSemver -ne $Version) { throw "程序集版本是 $builtVersion，但打包版本是 $Version；请同步修改 src\OC2SakuraRelay.csproj。" }

Write-Host "[2/8] 准备发布目录"
if (-not (Test-Path -LiteralPath $bepRoot -PathType Leaf -ErrorAction SilentlyContinue)) {
    if (-not (Test-Path -LiteralPath (Join-Path $bepRoot "winhttp.dll") -PathType Leaf)) { throw "缺少官方 BepInEx 目录：$bepRoot" }
}
if (-not (Test-Path -LiteralPath $dist)) { [void](New-Item -ItemType Directory -Path $dist -Force) }
if (Test-Path -LiteralPath $stage) {
    $resolvedDist = (Resolve-Path -LiteralPath $dist).Path.TrimEnd('\')
    $resolvedStage = (Resolve-Path -LiteralPath $stage).Path
    if (-not $resolvedStage.StartsWith($resolvedDist + '\', [System.StringComparison]::OrdinalIgnoreCase)) { throw "拒绝清理异常的暂存路径：$resolvedStage" }
    Remove-Item -LiteralPath $resolvedStage -Recurse -Force
}
[void](New-Item -ItemType Directory -Path $stage -Force)
$payload = Join-Path $stage "payload"
[void](New-Item -ItemType Directory -Path $payload -Force)

Write-Host "[3/8] 组装 BepInEx 与插件"
Get-ChildItem -LiteralPath $bepRoot -Force | ForEach-Object {
    Copy-Item -LiteralPath $_.FullName -Destination $payload -Recurse -Force
}
$pluginRel = "BepInEx\plugins\OC2SakuraRelay"
$pluginDir = Join-Path $payload $pluginRel
[void](New-Item -ItemType Directory -Path $pluginDir -Force)
Copy-Item -LiteralPath $srcDll -Destination (Join-Path $pluginDir "OC2SakuraRelay.dll") -Force
Copy-Item -LiteralPath (Join-Path $packaging "README.txt") -Destination (Join-Path $pluginDir "README.txt") -Force

foreach ($file in @("install.ps1", "install.cmd", "uninstall.ps1", "uninstall.cmd", "README.txt", "README-UNINSTALL.txt", "THIRD-PARTY-NOTICES.txt")) {
    Copy-Item -LiteralPath (Join-Path $packaging $file) -Destination (Join-Path $stage $file) -Force
}
Copy-Item -LiteralPath (Join-Path $root "licenses\BepInEx-LICENSE.txt") -Destination (Join-Path $stage "BepInEx-LICENSE.txt") -Force

Write-Host "[4/8] 打包 ZIP"
if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip -Force }
Compress-Archive -Path (Join-Path $stage "*") -DestinationPath $zip -CompressionLevel Optimal -Force

Write-Host "[5/8] 校验归档并生成独立卸载器 ZIP"
$hash = Get-FileHash -LiteralPath $zip -Algorithm SHA256
$hashText = $hash.Hash.ToLowerInvariant() + "  " + [System.IO.Path]::GetFileName($zip) + "`r`n"
[System.IO.File]::WriteAllText((Join-Path $dist ($packageName + ".sha256.txt")), $hashText, (New-Object System.Text.UTF8Encoding($false)))
$archive = [System.IO.Compression.ZipFile]::OpenRead($zip)
try {
    $entries = @($archive.Entries | ForEach-Object { $_.FullName.Replace('\', '/') })
} finally {
    $archive.Dispose()
}
$required = @(
    "install.cmd", "install.ps1", "uninstall.cmd", "uninstall.ps1", "README.txt", "README-UNINSTALL.txt", "BepInEx-LICENSE.txt",
    "payload/winhttp.dll", "payload/doorstop_config.ini",
    "payload/BepInEx/core/BepInEx.dll",
    "payload/BepInEx/plugins/OC2SakuraRelay/OC2SakuraRelay.dll"
)
foreach ($name in $required) {
    if ($entries -notcontains $name) { throw "ZIP 缺少必要条目：$name" }
}
Write-Host ("ZIP 条目数：" + $entries.Count)
Write-Host ("ZIP 大小：" + (Get-Item -LiteralPath $zip).Length + " 字节")
Write-Host ("SHA256：" + $hash.Hash)
Write-Host ("完成：" + $zip)

# The uninstaller is also shipped as a small standalone download. It does not
# need the install payload or the Internet: all integrity checks are embedded.
$uninstallerName = "OC2SakuraRelay-Uninstaller"
$uninstallerStage = Join-Path $dist $uninstallerName
$uninstallerZip = Join-Path $dist ($uninstallerName + ".zip")
if (Test-Path -LiteralPath $uninstallerStage) {
    $resolvedDist2 = (Resolve-Path -LiteralPath $dist).Path.TrimEnd('\')
    $resolvedUninstallerStage = (Resolve-Path -LiteralPath $uninstallerStage).Path
    if (-not $resolvedUninstallerStage.StartsWith($resolvedDist2 + '\', [System.StringComparison]::OrdinalIgnoreCase)) { throw "拒绝清理异常的卸载器暂存路径：$resolvedUninstallerStage" }
    Remove-Item -LiteralPath $resolvedUninstallerStage -Recurse -Force
}
[void](New-Item -ItemType Directory -Path $uninstallerStage -Force)
foreach ($file in @("uninstall.ps1", "uninstall.cmd", "README-UNINSTALL.txt")) {
    Copy-Item -LiteralPath (Join-Path $packaging $file) -Destination $uninstallerStage -Force
}
if (Test-Path -LiteralPath $uninstallerZip) { Remove-Item -LiteralPath $uninstallerZip -Force }
Compress-Archive -Path (Join-Path $uninstallerStage "*") -DestinationPath $uninstallerZip -CompressionLevel Optimal -Force
$uninstallerHash = Get-FileHash -LiteralPath $uninstallerZip -Algorithm SHA256
$uninstallerHashText = $uninstallerHash.Hash.ToLowerInvariant() + "  " + [System.IO.Path]::GetFileName($uninstallerZip) + "`r`n"
[System.IO.File]::WriteAllText((Join-Path $dist ($uninstallerName + ".sha256.txt")), $uninstallerHashText, (New-Object System.Text.UTF8Encoding($false)))
Write-Host ""
Write-Host ("独立卸载工具：" + $uninstallerZip)
Write-Host ("SHA256：" + $uninstallerHash.Hash)

# Build two self-extracting single-file launchers. Each EXE embeds one of the
# already-tested ZIPs and extracts it to a fresh temporary folder at runtime.
# They therefore still work when Windows Explorer runs just the EXE from inside
# a ZIP preview and leaves the other archive entries behind.
Write-Host "[6/8] 编译单文件一键安装 / 一键卸载 EXE"
$launcherSource = Join-Path $packaging "launcher\Bootstrap.cs"
if (-not (Test-Path -LiteralPath $launcherSource -PathType Leaf)) { throw "找不到启动器源代码：$launcherSource" }
$framework = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319"
if (-not (Test-Path -LiteralPath (Join-Path $framework "csc.exe") -PathType Leaf)) {
    $framework = Join-Path $env:WINDIR "Microsoft.NET\Framework\v4.0.30319"
}
$csc = Join-Path $framework "csc.exe"
$compressionDll = Join-Path $framework "System.IO.Compression.dll"
$compressionFsDll = Join-Path $framework "System.IO.Compression.FileSystem.dll"
foreach ($requiredTool in @($csc, $compressionDll, $compressionFsDll)) {
    if (-not (Test-Path -LiteralPath $requiredTool -PathType Leaf)) { throw "缺少构建单文件启动器所需的 .NET Framework 4.8 组件：$requiredTool" }
}
$setupExe = Join-Path $dist ("OC2SakuraRelay-Setup-v$Version.exe")
$uninstallerExe = Join-Path $dist ("OC2SakuraRelay-Uninstaller-v$Version.exe")
foreach ($exePath in @($setupExe, $uninstallerExe)) { if (Test-Path -LiteralPath $exePath) { Remove-Item -LiteralPath $exePath -Force } }

& $csc /nologo /target:exe /optimize+ /platform:anycpu "/out:$setupExe" "/reference:$compressionDll" "/reference:$compressionFsDll" "/resource:$zip,OC2Launcher.install.zip" $launcherSource
if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $setupExe -PathType Leaf)) { throw "单文件安装器编译失败，退出码 $LASTEXITCODE" }
& $csc /nologo /target:exe /optimize+ /platform:anycpu /define:UNINSTALL_LAUNCHER "/out:$uninstallerExe" "/reference:$compressionDll" "/reference:$compressionFsDll" "/resource:$uninstallerZip,OC2Launcher.uninstaller.zip" $launcherSource
if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $uninstallerExe -PathType Leaf)) { throw "单文件卸载器编译失败，退出码 $LASTEXITCODE" }
foreach ($exePath in @($setupExe, $uninstallerExe)) {
    $fileVersion = (Get-Item -LiteralPath $exePath).VersionInfo.FileVersion
    if ($fileVersion -notlike "$Version.*") { throw "启动器版本与打包版本不一致：$exePath 是 $fileVersion，不是 $Version" }
}

Write-Host "[7/8] 组装给朋友的一键包"
$friendStage = Join-Path $dist "OC2SakuraRelay-FriendPack-v$Version"
$friendZip = Join-Path $dist ("OC2SakuraRelay-好友一键包-v$Version.zip")
if (Test-Path -LiteralPath $friendStage) {
    $resolvedDist3 = (Resolve-Path -LiteralPath $dist).Path.TrimEnd('\')
    $resolvedFriendStage = (Resolve-Path -LiteralPath $friendStage).Path
    if (-not $resolvedFriendStage.StartsWith($resolvedDist3 + '\', [System.StringComparison]::OrdinalIgnoreCase)) { throw "拒绝清理异常的 friend 暂存路径：$resolvedFriendStage" }
    Remove-Item -LiteralPath $resolvedFriendStage -Recurse -Force
}
[void](New-Item -ItemType Directory -Path $friendStage -Force)
Copy-Item -LiteralPath $setupExe -Destination (Join-Path $friendStage "1-安装MOD.exe") -Force
Copy-Item -LiteralPath $uninstallerExe -Destination (Join-Path $friendStage "2-删除MOD.exe") -Force
Copy-Item -LiteralPath (Join-Path $packaging "README-FRIEND.txt") -Destination (Join-Path $friendStage "先看我-使用说明.txt") -Force
if (Test-Path -LiteralPath $friendZip) { Remove-Item -LiteralPath $friendZip -Force }
Compress-Archive -Path (Join-Path $friendStage "*") -DestinationPath $friendZip -CompressionLevel Optimal -Force

Write-Host "[8/8] 输出校验值与清单"
function Write-Sha256Sidecar([string]$filePath) {
    $hashValue = (Get-FileHash -LiteralPath $filePath -Algorithm SHA256).Hash.ToLowerInvariant()
    $name = [System.IO.Path]::GetFileName($filePath)
    [System.IO.File]::WriteAllText((Join-Path (Split-Path -Parent $filePath) ($name + ".sha256.txt")), ($hashValue + "  " + $name + "`r`n"), (New-Object System.Text.UTF8Encoding($false)))
    return $hashValue
}
$setupHash = Write-Sha256Sidecar $setupExe
$uninstallerExeHash = Write-Sha256Sidecar $uninstallerExe
$friendHash = Write-Sha256Sidecar $friendZip
$friendArchive = [System.IO.Compression.ZipFile]::OpenRead($friendZip)
try {
    $friendEntries = @($friendArchive.Entries | ForEach-Object { $_.FullName.Replace('\', '/') })
} finally {
    $friendArchive.Dispose()
}
foreach ($name in @("1-安装MOD.exe", "2-删除MOD.exe", "先看我-使用说明.txt")) {
    if ($friendEntries -notcontains $name) { throw "好友一键包缺少条目：$name" }
}
Write-Host ""
Write-Host ("单文件安装器：" + $setupExe)
Write-Host ("SHA256：" + $setupHash)
Write-Host ("单文件卸载器：" + $uninstallerExe)
Write-Host ("SHA256：" + $uninstallerExeHash)
Write-Host ("好友一键包（直接发这个）：" + $friendZip)
Write-Host ("SHA256：" + $friendHash)
