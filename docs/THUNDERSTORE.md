# Thunderstore / r2modman 发布状态

**截至 2027-01-01，本 MOD 尚未在 Thunderstore 或 r2modman 的在线列表发布。**

核对结果：

- Thunderstore 公共社区 API 返回的 409 个社区中没有《胡闹厨房2》/ Overcooked! 2。
- Thunderstore 的具体社区地址 `overcooked-2` 返回 404。
- r2modman 的在线 MOD 来源是 Thunderstore；平台没有对应游戏社区，就没有可直接提交上传的目标。

因此当前推荐从本仓库的 GitHub Releases 下载。发布到 r2modman 之前需要 Thunderstore 先新增游戏社区：

1. 在 [Thunderstore Discord](https://discord.thunderstore.io/) 的 `#game-requests` 按版块指南申请。
   Thunderstore 明确要求已有 MOD 开发意向，最好已有可上传的 MOD；本仓库和已构建的发布包可以作为材料。
2. Thunderstore 团队维护 ecosystem schema，并在平台为新游戏配置社区和图片。
3. 对应游戏需要被 thunderstore-io/ecosystem-schema 收录，并由 r2modmanPlus 更新支持后才可在 r2modman 中直接安装。流程参考官方 [Adding a new game](https://wiki.thunderstore.io/ecosystem/adding-a-new-game.md)。
4. 社区获批后，用 Thunderstore 账号、团队和该社区上传；包内容应包含 `manifest.json`、256×256 的 `icon.png`、`README.md` 和可选的 `CHANGELOG.md`。

## 已准备好的素材

- `assets/icon.png`：256×256 原创图标。
- `README.md`：可同时用作 Thunderstore 说明的基础。
- `CHANGELOG.md`：版本记录。

**不要现在就宣称已上架 r2modman/Thunderstore。** 本文不是已提交或已获批的证明。可编辑的申请帖草稿见 [THUNDERSTORE-REQUEST.md](THUNDERSTORE-REQUEST.md)；需要维护者使用自己的 Discord 账号发送。

