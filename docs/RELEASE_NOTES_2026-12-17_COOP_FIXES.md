# Co-op 修复说明（2026-12-17）

本次提交修复了两个多人联机协作模式下的进度/过关问题。

## 修复内容

### 1. 队友倒地且没有血瓶时无法进入下一关

**现象**：一名玩家倒地（假死）后，如果另一名玩家没有血瓶充能、无法将其复活，队伍就无法一起通过出口进入下一关；倒地玩家（主机或客户端）会卡在旧关卡里。

**根因**：`ModEntry.PrepareDownedExit` 之前只停止了尸体动画并恢复了物理，却仍让角色保持假死状态（`_localFakeDead = true`）。此时角色控制被锁、物理冻结、`_targetable = false`，并且 `MaintainLocalFakeDeath` 每帧都会把角色拉回倒地坐标，原生 `Exit.onActivate` 因此拒绝/撤销过关，只能等 12 秒超时后重试，形成死循环。

**修复**（`ModEntry/ModEntry.ReviveDowned.cs`）：

- 先结算倒地过门惩罚（`ApplyLocalDownedExitPenaltyIfNeededCore`）。
- 调用 `ResetFakeDeathState(unlockLocalHero: true, sendNetworkUpState: true, ...)` 彻底解除假死：解锁控制、恢复物理、停止并释放尸体动画、恢复可见性与可选中状态，并向对端广播“已站起”。
- 取消速度、把角色移动到出口坐标，并把生命补到至少 50%（与正常复活一致），再交给原生出口逻辑执行过关。
- 若原生出口仍拒绝，玩家此时已是可操作的正常状态，可以直接再次按交互键重试，不会永久卡死。

**修复后的过关规则**：

- 两名玩家都存活时：保持原规则，两人都到出口处按下交互键，才能一起进入下一关。
- 一名玩家存活、另一名玩家倒地且无人有血瓶时：存活的玩家**一个人按出口即可**，不再等待已经无法行动的倒地队友；系统按上面的流程把倒地队友自动扶起（照常结算倒地过门惩罚，血量补到至少 50%）并一起带进下一关。
- 倒地的是主机、存活的是客户端时：客户端按出口后，主机会在约 15 秒（`DownedExitFollowDelaySeconds`）后自动执行倒地跟随并一起过门，界面会提示“队友已到出口，15 秒后跟随”。

### 2. 全员死亡后，非主机玩家丢失用细胞解锁的物品

**现象**：全员倒地触发同局重开后，客户端（非主机）在本局用细胞购买/解锁的内容（血瓶 `Flask1..4`、金币回收 `Money1..4`、物品回收 `Recycling1..2`、商店重掷 `ShopRerolls`、随机武器/盾/颜色 `RandomBow/RandomShield/RandomCC`、背包、图纸解锁及收藏家的投入进度等）不会保存。

**根因**：

1. 客户端联机期间的 `Save.save` 被存档保护拦截（客户端不拥有权威世界），进度只能靠合作记录 `MSave/coop_unlocks_{slot}.json` 在下次加载存档时补回。
2. `CoopAdvancedHardening.IsProgressPermanentItem` 的白名单只覆盖符石、钥匙、传送、背包、回收、商店分类等关键词，不包含血瓶、金币回收、重掷、随机装备、图纸等细胞解锁项。
3. 完全没有记录 `ItemMetaManager.itemProgress`（图纸发现、已投入细胞数、是否已解锁）。

**修复**（`AdvancedCoop/CoopAdvancedHardening.cs`、`AdvancedCoop/RuneProgress.cs`）：

- 主机 → 客户端的 `RUNEPROG` 符石借用同步保持原样，继续使用原白名单过滤；该白名单不再用于本地合作记录。
- 本地合作记录改为跟踪**全部** `permanentItems` 新增项（不再过滤），并新增 `itemProgress` 变化记录（`itemId` / `investedCells` / `unlocked`）。
- 借来的符石（来自主机快照）不会被写入本地合作记录，退出会话时仍按原逻辑移除。
- 记录文件升级为 v2 对象格式，同时兼容读取旧版纯字符串数组格式。
- 恢复记录时：永久解锁调用 `addPermanentItem`；已解锁图纸优先调用原生 `unlockItem`，并补齐/更新 `itemProgress` 条目与投入细胞数；恢复的内容被标记为已知，不会再次被当作新获得项上报。

## 测试情况

| 项目 | 状态 |
| --- | --- |
| Release 编译（`dotnet build -c Release`） | ✅ 通过，0 警告 / 0 错误 |
| 单元测试（`ProtocolReplay.Tests` 中 RuneProgress / Revival / SaveIdentity，共 22 项，含新增用例） | ✅ 全部通过 |
| 真人双人联机实测（倒地无血瓶过关、全员死亡后客户端解锁保留） | ⚠️ 未测试（当前环境只能单机编译和跑单元测试），欢迎反馈结果 |

新增的单元测试覆盖：

- 细胞解锁项（血瓶、回收、重掷、背包、图纸等）会被识别为本地新增并上报；
- 借用的符石不会被当作本地所得记录；
- 收藏家进度能识别新图纸、细胞投入增加与解锁状态变化，且不会重复上报。

## 构建与安装

### 从源码构建

需要 Dead Cells（PC，Update 35）、DCCM 以及 .NET 11 SDK。

```powershell
$env:DCCM_MDK_ROOT = "<Dead Cells 游戏目录>\coremod\core\mdk"
dotnet build -c Release
```

构建产物位于 `bin\Release\net11.0\win-x64\output\DeadCellsMultiplayerMod\`（包含 `DeadCellsMultiplayerMod.dll`、`modinfo.json`、`res.pak` 等）。

### 安装到游戏

1. 确保游戏目录下存在 `<DeadCellsGameRoot>/coremod/`（已安装 DCCM）。
2. 将构建产物（或仓库 Release 附件）中的全部文件复制到 `<DeadCellsGameRoot>/coremod/mods/DeadCellsMultiplayerMod/`，确保 `modinfo.json` 直接位于该文件夹内。
3. 通过 `<DeadCellsGameRoot>/coremod/core/host/startup/DeadCellsModding.exe` 启动游戏。
4. 联机双方都需要使用同一版本的 mod。

也可以在本地构建时给 Release 配置加上 `-p:AutoInstallMod=true`，直接把新版本安装到游戏目录。

> 注意：部署前建议先备份你当前使用的 `<DeadCellsGameRoot>/coremod/mods/DeadCellsMultiplayerMod/` 文件夹；如果该文件夹里的旧版本包含本仓库之外的自定义修改，覆盖后会丢失。

## 验证建议

联机游玩时可在 `coremod/logs/` 的最新日志中搜索以下关键字确认修复生效：

- `[CoopAdvanced] Recorded ... local unlock(s) and ... collector progress change(s)`：本地新获得的解锁/收藏家进度已被记录。
- `[CoopAdvanced] Restored ... unlock(s) recorded in earlier co-op sessions`：下次加载存档时记录已被补回。
- `[ExitSync] Applying host transition commit`：倒地玩家跟随主机完成了关卡切换。
