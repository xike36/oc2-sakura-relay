# OC2 Sakura Relay v0.6.0

首个公开版本：给《胡闹厨房2》Steam PC 版增加一条可选的樱花 UDP 中继，并用「丢包率优先、平均 RTT 次之」的双路径探测量化该走哪条路。

## 亮点

- 双击 EXE 安装 / 卸载（不再要求用户打开 PowerShell 手工执行脚本）
- 默认主机模式，首次安装随机生成 24 位共享口令
- F8 面板直接查看口令，可「复制口令」或「复制全部内容」
- 自动 20 秒对比樱花中转与原生 Steam P2P，丢包优先；证据不足或交接失败时留在中转
- 卸载器保守清理，只删除能确认属于本包的 BepInEx/MOD 文件，不删除其他 MOD、备份或游戏存档
- 附带给朋友的一键包：`1-安装MOD.exe`、`2-删除MOD.exe`、中文说明

## 下载

- `OC2SakuraRelay-Setup-v0.6.0.exe` — 主安装器
- `OC2SakuraRelay-Uninstaller-v0.6.0.exe` — 卸载器
- `OC2SakuraRelay-FriendPack-v0.6.0.zip` — 好友一键包，发给朋友（GitHub Release 附件使用 ASCII 文件名）
- `OC2SakuraRelay-v0.6.0.zip` — 脚本安装/排错用的完整包
- `SHA256SUMS-v0.6.0.txt` — 校验值

安装前请退出游戏。主机需要一条 UDP 樱花隧道指向 `127.0.0.1:24820`；加入者只需要安装 MOD，然后在 F8 中使用 `/oc2r join 节点域名:端口 共享口令`。详细步骤见仓库 README。

## SHA-256

```text
e12b584ea9cc891ef7554ffdc2386d5665dde3592ec687e82172b3bae4296d45  OC2SakuraRelay-Setup-v0.6.0.exe
8e7a8e699237a12a1b7afcb791a591696f81ae059aa0ad2f223868a84eb5172a  OC2SakuraRelay-Uninstaller-v0.6.0.exe
c1679ce49a4438476a8dba28c2291a7718614877dc67cb5b92246d46b7c293bc  OC2SakuraRelay-FriendPack-v0.6.0.zip
f3e7e12a818bf1469f29eb35396e3ea8926b3c37866473e01f05cd061d0acfaf  OC2SakuraRelay-v0.6.0.zip
```

## 验证范围

- 在开发机 Windows 上使用真实 Steam 版《胡闹厨房2》进程、BepInEx x86 和樱花 UDP 隧道验证了安装、加载、F8 命令、探索性路径统计与卸载恢复。
- 中转链路的实机验证使用合成诊断对端，不等同于完整的两名 Steam 玩家全流程基准；不能保证每种宽带组合都降延迟。
- 自动测试覆盖核心转发/认证/可靠性、F8 命令解析、丢包优先与安全切换，以及安装卸载的隔离文件系统场景。
- 这是非官方社区项目，与 Team17、Overcooked! 2、SakuraFrp/樱花联机无关联。AI 协助披露见 README。

## Thunderstore / r2modman

当前 Thunderstore 没有《胡闹厨房2》社区，所以本版本只能先从 GitHub Releases 下载，不能声称已上架 r2modman。申请新游戏社区的资料见 `docs/THUNDERSTORE.md`。
