《胡闹厨房2》樱花中继 MOD 一键卸载 / 恢复原生工具
====================================================

最简单的用法（推荐）
--------------------
1. 完全退出《胡闹厨房2》（卸载器拒绝操作正在运行的游戏）。
2. 直接双击“2-删除MOD.exe”（好友一键包内），或单独发送给朋友的单文件
   OC2SakuraRelay-Uninstaller-v0.6.0.exe。无需先手动解压，也不用运行脚本。
   这个 EXE 内含官方校验数据和卸载脚本，只在系统临时目录释放自己的文件，
   运行结束后自动清理；不联网、不下载，也不会修改注册表。
3. 它会自动在 Steam 库中查找游戏；有多个库时按提示输入序号。一般不需要管理员权限。
4. 看窗口最后的“完成”或“卸载失败”。看到结果后按任意键关闭。

备用用法（命令行 / 电脑不允许运行 EXE 时）
------------------------------------------
1. 先把整个压缩包“全部解压缩”到普通文件夹，不要在压缩包预览中直接双击。
2. 完全退出游戏。
3. 双击 uninstall.cmd，之后同上。

它会自动做什么
--------------
一、删除这个 MOD 自己的文件：
   - BepInEx\plugins\OC2SakuraRelay\ 整个独立插件目录（DLL 和随包说明）
   - BepInEx\config\com.xike.oc2sakurarelay.cfg
   - 同名的 .bak-* 配置备份（里面有共享口令，也会一起清掉）
   - BepInEx\OC2SakuraRelay-status*.log 状态日志

二、如果确认 BepInEx 是本安装包安装、只服务这个 MOD，并且没有其他依赖，还会自动删除：
   - 游戏目录的 winhttp.dll、doorstop_config.ini、.doorstop_version
   - 旧版安装器曾复制的 BepInEx 发行说明 changelog.txt（仅当内容哈希精确匹配随包文件）
   - 随包安装的 BepInEx 目录（官方核心、这个 MOD 的配置和日志）
   这样不仅 MOD 被移除，游戏的启动方式也会恢复到安装 BepInEx 之前的原生状态。

怎样避免误删原生游戏或其他 MOD
-------------------------------
- 工具绝不写入、替换或删除 Overcooked2.exe、Overcooked2_Data、Unity 资源、Steam 文件等游戏本体内容。
- 只清理上面列出的本 MOD 命名空间文件。配置备份和状态日志属于本 MOD，即使决定保留 BepInEx 也会移除。
- 新安装器在本包首次安装 BepInEx 时会写入 BepInEx\OC2SakuraRelay.bepinex-owned.json 所有权记录。卸载器只有在记录有效、随包核心文件哈希全部吻合、且目录中没有其他插件/配置/未确认内容时，才会自动移除 BepInEx。
- v0.1–v0.3.1 的旧安装器没有写所有权记录。卸载器会按随包 BepInEx 5.4.23.5 x86 的已知文件哈希做严格识别：全部吻合、目录没有多余内容时才会自动清理；只要不吻合或存在其他东西，就保留 BepInEx，不猜测、不强行覆盖。
- 如果你原本就装了 BepInEx 或其他 MOD，工具只删本 MOD 的目录、配置与状态日志；共享加载器和其他插件保持不动。
- 对于 v0.4.0 起的新安装（含 v0.6.0）且带有有效所有权记录的目录，如果后来你又添加了其他 BepInEx MOD，工具会保留 BepInEx 和其他 MOD；之后若移除了其他 MOD，可再运行一次本工具，它会重新检查并清理剩余的随包加载器。旧版安装没有所有权记录：若当时还检测到其他插件或未确认文件，工具会保守保留共享加载器，之后重跑也不会把它认作本工具独有；确认不再需要后请自行备份并清理。
- 遇到符号链接/目录联接、文件被占用、哈希被改动或路径异常时会拒绝危险的自动删除并报告原因；不会用通配符扫盘。

可选参数（给愿意用命令行的用户）
--------------------------------
在解压目录打开终端，可运行：

  powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\uninstall.ps1 -GameDir "游戏路径"

只预览，不删任何东西：

  powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\uninstall.ps1 -GameDir "游戏路径" -DryRun

只删除本 MOD，明确保留 BepInEx：

  powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\uninstall.ps1 -GameDir "游戏路径" -KeepBepInEx

退出码 0 表示成功或无需卸载；1 表示被安全检查阻止或发生错误。工具不联网、不下载任何东西、不修改注册表。
