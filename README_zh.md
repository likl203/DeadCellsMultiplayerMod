# Dead Cells Multiplayer Mod（死亡细胞多人联机模组）

**DeadCellsMultiplayerMod** 是《死亡细胞》（Dead Cells）的多人 / 合作联机模组，基于 **Dead Cells Core Modding API（DCCM）** 开发。

模组通过**本地网络或虚拟局域网 / Steam P2P** 实现多人合作：一名玩家作为主机开房，另一名玩家加入，两人即可**实时一起闯关**。

> 本文件为英文 [README.md](README.md) 的中文版说明；修复详情另见 [docs/RELEASE_NOTES_2026-12-17_COOP_FIXES.md](docs/RELEASE_NOTES_2026-12-17_COOP_FIXES.md)。

---

## 🛠️ 最近修复（2026-12-17）

本次更新修复了两个联机协作中的进度 / 过关问题：

- **队友倒地且没有血瓶时无法进入下一关**
  - 两人都存活时：保持原规则，需要两名玩家都到达出口并按下交互键，才能一起进入下一关。
  - 一人存活、另一人倒地且没人有血瓶时：存活的玩家一个人按出口即可，不再等待倒地队友；系统会在结算倒地过门惩罚后把倒地队友自动扶起（血量补到至少 50%），并一起带进下一关。
  - 倒地的是主机时：客户端按出口后，主机会在约 15 秒后自动执行倒地跟随并一起过门。
  - 相关文件：`ModEntry/ModEntry.ReviveDowned.cs`

- **全员死亡后，非主机玩家丢失用细胞解锁的物品**
  - 联机记录 `MSave/coop_unlocks_{slot}.json` 现在会记录本地**全部** `permanentItems` 新增项（血瓶 `Flask1..4`、金币回收 `Money1..4`、物品回收 `Recycling1..2`、商店重掷 `ShopRerolls`、随机武器/盾/颜色、背包、图纸解锁等），不再只记录符石与钥匙。
  - 同时记录收藏家进度 `itemProgress`（新图纸发现、已投入细胞数、是否已解锁）。
  - 来自主机快照的借用符石仍不会写入本地记录，退出会话时照旧移除。
  - 记录文件升级为 v2 对象格式，兼容旧版纯字符串数组格式。
  - 相关文件：`AdvancedCoop/CoopAdvancedHardening.cs`、`AdvancedCoop/RuneProgress.cs`

### 测试状态

| 验证项 | 状态 |
| --- | --- |
| Release 编译（`dotnet build -c Release`） | ✅ 通过，0 警告 / 0 错误 |
| 单元测试（`ProtocolReplay.Tests`：RuneProgress / Revival / SaveIdentity 共 22 项，含新增用例） | ✅ 全部通过 |
| 真人双人联机实测 | ⚠️ 尚未测试，欢迎实际体验后通过 Issue 反馈结果 |

---

## 🎮 主要功能

- ✅ 两名玩家之间的实时同步
- ✅ 支持本地 TCP 或 Steam P2P 联机
- ✅ 主机 / 客户端架构
- ✅ 客户端自动开始游戏
- ✅ 镜头观战：使用 `,` / `.` 键或手柄在玩家之间切换视角（倒地时自动跟随队友）
- ✅ Boss 血量缩放与 Boss 符石同步
- ✅ 客户端怪物攻击同步与打断
- ✅ 幽灵武器、头部、外观同步
- ✅ 死亡 / 复活处理与重开同步
- ✅ 关卡图重新加载同步（Boss 细胞门、关卡切换）
- ✅ 多人存档槽位
- ✅ 同一台 Windows 电脑上的本地双人（Play multiplayer → Create local lobby，玩家 2 自动加入主机窗口右半屏）

> 说明：英文 README 中的“Shrine guardians share health and death（神龛守护者共享血量与死亡）”等特性同样适用。

---

## 🧰 环境要求

- **Dead Cells（PC）**（Update 35 / “The End is Near”）
- **Dead Cells Core Modding API（DCCM）**
- **[.NET 10 Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/10.0)**
- **[Microsoft Visual C++ Redistributable 2015–2022 (x64)](https://aka.ms/vs/17/release/vc_redist.x64.exe)**
- 联机所需的局域网、Steam，或虚拟局域网软件
- 联机双方需要使用**同一版本**的模组（当前协议版本：31）

---

## 📦 安装方法

### 方法 A：Steam 创意工坊用户

1. 订阅 **[DCCM Core Modding API](https://steamcommunity.com/sharedfiles/filedetails/?id=3633185550)**。
2. 订阅 **[DeadCellsMultiplayerMod](https://steamcommunity.com/sharedfiles/filedetails/?id=3657857836)**。
3. 找到创意工坊文件缓存目录 `<Steam>/steamapps/workshop/content/588650/`，启用 DCCM：
   - 进入游戏根目录 `steamapps/common/Dead Cells/`。
   - 把 `<Steam>/steamapps/workshop/content/588650/3633185550/win-x64/content/` 中的 `core`、`plugins`、`ModCoreVersion.txt` 复制到游戏根目录下名为 **`coremod`** 的文件夹。
   - 把 `<Steam>/steamapps/workshop/content/588650/3657857836/` 中的所有文件复制到 `<DeadCellsGameRoot>/coremod/mods/DeadCellsMultiplayerMod/`。
4. 通过 `<DeadCellsGameRoot>/coremod/core/host/startup/DeadCellsModding.exe` 启动游戏。

### 方法 B：手动 / 非 Steam 安装

1. 先安装 DCCM，使游戏根目录下存在 `<DeadCellsGameRoot>/coremod/`。
2. 若目录不存在，创建 `<DeadCellsGameRoot>/coremod/mods/DeadCellsMultiplayerMod/`。
3. 将本模组的构建产物（`bin\Release\net11.0\win-x64\output\DeadCellsMultiplayerMod\` 下的全部文件）或 Release 压缩包内容解压到该文件夹，确保 `modinfo.json` 直接位于该文件夹内。
4. 通过 `<DeadCellsGameRoot>/coremod/core/host/startup/DeadCellsModding.exe` 启动游戏。

> ⚠️ **文件夹命名必须严格为 `coremod`**（小写、单数）。写成 `coremods` 会导致启动器无报错直接退出。
>
> ⚠️ 覆盖安装前建议先备份你原有的 `<DeadCellsGameRoot>/coremod/mods/DeadCellsMultiplayerMod/` 文件夹；如果旧版本包含本仓库之外的自定义修改，覆盖后会丢失。

---

## 🔨 从源码构建

需要 .NET 11 SDK、Dead Cells（含 DCCM）以及游戏目录下的 MDK：

```powershell
$env:DCCM_MDK_ROOT = "<Dead Cells 游戏目录>\coremod\core\mdk"
dotnet build -c Release
```

构建产物输出到 `bin\Release\net11.0\win-x64\output\DeadCellsMultiplayerMod\`。

也可以直接安装到游戏目录：

```powershell
dotnet build -c Release -p:AutoInstallMod=true
```

运行单元测试（`ProtocolReplay.Tests`）：

```powershell
$env:DCCM_MDK_ROOT = "<Dead Cells 游戏目录>\coremod\core\mdk"
$env:DCCM_MDK_BIN_ROOT = "<Dead Cells 游戏目录>\coremod\core\host"
dotnet test -c Release
```

---

## 🕹️ 联机玩法

### Steam P2P（推荐，最简单）

1. 双方都通过 `DeadCellsModding.exe` 启动游戏。
2. 主机点击 **Play Multiplayer** → **Host (Steam P2P)**。
3. 大厅界面出现房间码后，打开 Steam 覆盖层（`Shift + Tab`），在好友列表中右键好友选择“邀请加入游戏”（或把房间码发给好友）。
4. 好友接受邀请后加入大厅。
5. 双方都进入大厅后，主机选择多人存档槽位并点击 **Start Game**，两人会一起出生在“被囚者牢房”。

### 局域网 / 直连 TCP

1. 双方连接到同一局域网，或使用虚拟局域网软件（如 **Radmin VPN**、**ZeroTier**、**Hamachi**）。
2. 主机点击 **Play Multiplayer** → **Host (TCP)**（默认端口 `1234`）。
3. 客户端点击 **Play Multiplayer** → **Join (TCP)**：
   - 输入主机的虚拟局域网 IP（除非在同一台电脑上测试两个客户端，否则不要用 `127.0.0.1`）。
   - 输入端口 `1234` 并点击连接。
4. 选择存档槽位并开始游戏。

> 💡 如果连接不上，请在 Windows Defender 防火墙中允许 `DeadCellsModding.exe` 和 `deadcells_gl.exe` 的入站连接（端口 `1234`）。

### 同一台电脑双人

打开 **Play multiplayer → Create local lobby**，填写两名玩家的名称、选择两个不同的多人存档槽位和操作方式，然后创建大厅；玩家 2 会自动加入主机窗口右半屏。详细操作见 [local-play/LOCAL-COOP.md](local-play/LOCAL-COOP.md)（俄文）。

---

## 🧪 开发状态 / TODO

- [x] 第二名玩家幽灵
- [x] 世界数据同步
- [x] 幽灵动画
- [x] 关卡生成同步
- [x] 敌人同步
- [x] Boss 同步、血量缩放、Boss 符石同步
- [x] 死亡处理与重开同步
- [x] 玩家幽灵武器、头部、外观同步
- [x] 关卡图重新加载（Boss 细胞、关卡切换）
- [x] 多人存档槽位与继续游戏
- [x] 镜头观战模式
- [x] 自定义模式（Custom mode）
- [x] Steam P2P 连接

**说明**：敌人同步使用主机分配的 NetId，而不是原生游戏实体 ID。`AdvancedCoop` 只负责大厅心跳和永久解锁进度同步，不负责敌人同步。

---

## 🔍 日志与排查

游戏日志位于 `<DeadCellsGameRoot>/coremod/logs/`。排查本次修复相关问题时，可以在最新日志中搜索：

- `[CoopAdvanced] Recorded ... local unlock(s) and ... collector progress change(s)`：本地新获得的解锁 / 收藏家进度已被记录。
- `[CoopAdvanced] Restored ... unlock(s) recorded in earlier co-op sessions`：加载存档时，记录中的解锁已被补回。
- `[ExitSync] Applying host transition commit`：客户端（包括倒地被扶起的玩家）跟随主机执行了关卡切换。

更多常见问题见 [docs/TROUBLESHOOTING.md](docs/TROUBLESHOOTING.md)。

---

## 📜 致谢

- **Dead Cells Core Modding API（DCCM）**
  https://github.com/dead-cells-core-modding/core

---

<!--
关键词：死亡细胞联机模组、死亡细胞多人、Dead Cells co-op、Dead Cells multiplayer、DCCM 模组、死亡细胞 Steam 联机
-->
