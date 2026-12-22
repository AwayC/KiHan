# KiHan 测试规范 (Testing Rules)
# 更新时间：2026-10-11

本文档约定逻辑层与 Unity 侧的测试分层、写法与提交前检查。与 [rules.md](rules.md) 同为强制规范。

---

## 一、 测试分层

| 层级 | 位置 / 方式 | 依赖 | 覆盖范围 | 何时必须跑 |
|---|---|---|---|---|
| **L1 逻辑层命令行测试** | `Tests/LogicTests/`，`run_all.sh` | .NET 8 SDK，**不需要 Unity** | 战斗逻辑：动作、输入、物理、命中、受击流程、配置 DTO 转换、确定性、0 GC | 每次改动逻辑层代码或配置格式，提交前 |
| **L2 Unity 编辑器验证** | Unity 2022.3 打开工程，按第四节清单执行 | Unity | 真实引擎行为：双端编译、`.meta`、`JsonUtility` 加载、编辑器工具、资源序列化 | 改动 DTO 格式 / ScriptableObject / 编辑器工具 / 资源后；在无 Unity 环境完成的改动首次进入 Unity 时 |
| **L3 实机联机验证** | 场景运行 + 帧同步 | Unity + 网络 | 表现层、联机一致性 | `BattleWorld` 接入 `BattleManager` 之后 (当前不做) |

---

## 二、 L1 逻辑层命令行测试

### 1. 运行

**Bash (Linux / macOS / Git Bash):**
```bash
Tests/LogicTests/run_all.sh
```

**PowerShell (Windows 原生):**
```powershell
powershell -ExecutionPolicy Bypass -File Tests/LogicTests/run_all.ps1
# 或仅运行单工程:
powershell -ExecutionPolicy Bypass -File Tests/LogicTests/run_all.ps1 -Project Combat -Detailed
```
- 先以 `netstandard2.1` (与 Unity 2022.3 API 级别一致) 编译全部逻辑代码，再依次运行各测试工程。
- 任一编译失败、`[FAIL]`、未捕获异常或非零退出码，脚本返回非零并打印 `SOME TESTS FAILED`；全部通过打印 `ALL PASSED`。

### 2. 目录结构

```
Tests/LogicTests/
  LogicSources.props   # 共用：Unity 替身 + Assets/Scripts 下的真实逻辑源码 (相对路径)
  Stubs/               # Unity 替身 (UnityStubs.cs) 与 ButtonMask 副本
  Compile/             # 只做编译检查 (netstandard2.1)
  Combat/              # 主测试：带断言的场景用例
  Skill/               # M6：技能 CD / 多段 / 查克拉 / 替身、动作事件、生成物、分身大脑、Buff
  Jump/                # 跳跃/滞空逐帧轨迹 + 确定性哈希
  HitGC/               # 连续命中 1000 帧的托管分配
  Match/               # 3v3 车轮战对局 (BattleMatch)：阶段时长、KO / 时间耗尽 / 平局、换人请求、整场结果与完胜
  Headless/            # Unity 替身语义：组件生命周期 (AddComponent / SetActive 触发 Awake)、JsonUtility 的 Unity 序列化规则
  Session/             # 逻辑状态哈希 (BattleStateHash) 与对局会话 (BattleSession)：逐帧确定性、哈希敏感性、零分配
  Protocol/            # 网络协议编解码 (Protobuf 工具、战斗帧包、冗余窗口与 ack、帧同步时钟)；联机客户端 LockstepClient (单机回环与原实现逐帧一致、联机端到端)、kcp2k 真实回环
  Data/                # 逻辑数据包 (P2)：导出 → 加载还原，模板与对局逐帧一致、data_hash、JSON 解析一致性检查；回放格式与离线重放校验；回放录制 (P7)
  Shared/              # 测试共用：DevRoster (代码构造的开发角色包，注入注册表)
  Hurt/ Stride/        # 历史逐帧打印用例 (人工核对，无断言)
  run_all.sh
```

- 测试编译的是仓库中的**真实源码**，不复制逻辑代码。
- `Tests/` 位于 `Assets` 之外，Unity 不会导入；`.gitignore` 已放行其中的 `*.csproj`，并忽略 `bin/`、`obj/`。

### 3. 用例写法

1. **按真实主循环驱动**：通过 `BattleWorld.Tick(RoomFrame)` 推进，输入经 `RoomFrame.InputFrames[槽位]` 注入 (摇杆 8 方向编码 `JoyStickDir` (`JoystickDir`，255 无输入) + `ButtonMask`)。只有在**搭建场景**时才直接调用内部方法 (如设置位置、`EnterLaunch`、`EnterLying`)，断言阶段不绕开主循环。
2. **场景相互独立**：每个场景新建角色与 `BattleWorld`。`AddCharacter` 会调用 `ResetCombatState`，需要预设的受击状态必须在加入之后设置。
3. **数据在代码里构造**：动画用 `AnimationFrameData` / `SpriteFrameData` 按需构造 (帧数、受击盒、攻击盒、锚点显式给出)，不读取 `.asset`。需要读取仓库文件 (如 `action_template.json`) 时，用基于源文件位置的 `RepoRoot()` 拼路径，禁止写死绝对路径。
4. **配置优先走 DTO**：新增或修改配置字段时，至少有一个用例通过 `ActionData` 等 DTO 的 `ToRuntime()` 构造动作，验证 String-First 解析链路。
5. **断言**：使用 `Check(条件, 描述)`，描述中必须带上**实际值**，期望值由公式推导写在描述里 (如 `预期 2.5-3×10/30=1.5`)。输出 `[OK]` / `[FAIL]`，`Main` 有失败时返回非零。**新用例不允许只打印不断言**；`Hurt/`、`Stride/` 为历史打印用例，保留作人工核对。
6. **时间口径**：一律以逻辑帧计数，不使用墙钟；与帧率相关的期望值由 `GameConfig.LOGIC_FPS` 推导。

### 4. 必测项 (按改动类型)

| 改动内容 | 必须覆盖 |
|---|---|
| 物理、积分、位移 (MotionBody / RootMotion / ForceMove) | `Jump` 确定性哈希两次运行一致；改动前后同一输入的哈希不变 (若语义有意改变，在提交说明中写明并更新基准值) |
| 每帧执行路径 (命中链路、抓取保持、RootMotion、移动、输入解析) | 预热后 `GC.GetAllocatedBytesForCurrentThread` 差值为 0 |
| 帧区间 / 判定窗口 | 区间首帧、末帧、动作切换当帧、跳帧 (一个逻辑帧推进多个动画帧时) |
| 同帧多个动作预约 | 优先级裁决：命中 (100) > 触地结果 (95) > 动画播完推进 (90) > 主动打断 / autoNext |
| 输入 / 指令 | `press` / `hold` / `release` 三类条件与摇杆状态键 (`Move` / `Up` / `Down` / `Forward` / `Backward`)；按下在动作切换时用掉 (只配 `press` 的键按住不连发，长按连段靠显式配置 `hold`)；松开跨越动作切换保留；同时按；预输入窗口边界 |
| 受击流程 | 状态 (`HurtState`) 与动作 id 同时断言；无敌期间不产生命中 |
| 配置格式 | 更新 `action_template.json` / `example.json`，`Combat` 中的模板加载用例 (场景 14) 必须通过 |
| Bug 修复 | 先写能复现问题的失败用例，再修复，修复后该用例保留 |

### 5. Unity 替身规则 (`Stubs/`)

1. 只放逻辑层实际用到的 Unity 类型，**不写任何游戏逻辑**。
2. 逻辑会依赖其**返回值**的 API (如 `Mathf.Max/Min/Clamp/RoundToInt`、`Vector2Int.RoundToInt`) 必须与 Unity 语义一致；只用于表现/日志的 API 可以是空实现。
   - 教训：曾有 `Mathf.Max` 替身直接返回第一个参数，掩盖了帧时长计算的问题。
3. 逻辑层新用到 Unity API 导致编译失败时，在替身中按真实语义补充。
4. `Stubs/ButtonMask.cs` 是 `Assets/Scripts/Managers/InputManager.cs` 中 `ButtonMask` 的副本，修改原枚举时必须同步。
5. 替身同时服务于服务端的无头客户端与校验器 (它们用同一份逻辑代码重放确认帧)，因此以下行为按 Unity 语义实现，并由 `Headless/` 用例覆盖：
   - 组件生命周期：新建 `GameObject` 默认激活；`AddComponent` 在已激活时立即 `Awake`，失活时添加的组件在首次 `SetActive(true)` 时按添加顺序 `Awake` (各一次)；`Destroy` 为空操作。
   - `JsonUtility` (`Stubs/JsonUtilityStub.cs`)：字段选择、类型支持与 Unity 序列化规则一致；缺失或类型不符的字段保持构造后的值，读取后 null 的 `string` / 数组 / `List` / `[Serializable]` class 规范化为 `""` / 空 / 默认对象 (testing.md 四.3 的"未配置的 class 实例化为默认对象")；JSON 不合法 (含注释、尾逗号) 抛出 `ArgumentException`。与 Unity 的一致性由数据包中的解析校验转储复核 (`LogicDataPack`)。
   - `KiHan.Asset.AssetManager` (`Stubs/AssetStubs.cs`)：无头环境没有资源系统，`Load` 恒为 null；注册表由数据包加载器注入。

### 6. 扩展

- 新增测试工程：`Tests/LogicTests/<Name>/<Name>.csproj` 导入 `../LogicSources.props`，并把 `<Name>` 加入 `run_all.sh` 的列表。
- 逻辑层新增源码目录：同步更新 `LogicSources.props` 的 `Compile Include`。仓库根的 `KiHan.Logic.csproj` (netstandard2.1 类库，供服务端无头客户端与校验器引用) 导入同一份 `LogicSources.props`，不需要另外维护。逻辑层不得引用表现层 / Managers 代码，否则无法在 L1 编译 (这也是第五节建 asmdef 的前提)。

---

## 三、 提交前检查

1. `Tests/LogicTests/run_all.sh` 输出 `ALL PASSED`。
2. 改动涉及 Unity 侧 (资源、编辑器、DTO 格式、ScriptableObject) 时，在有 Unity 的环境完成第四节对应项后再合并；在无 Unity 环境完成的提交，提交说明中注明 **「未经 Unity 验证」**。
3. 新增 `.cs` 文件或目录后，在 Unity 中生成的 `.meta` 必须随之提交 (保证各机器 GUID 一致)。

---

## 四、 L2 Unity 验证清单

换到有 Unity 的环境后按顺序执行，结果记录到 TODO 或 issue。

**命令行操控编辑器 (UniCli)**：工程已装 `com.yucchiy.unicli-server` (仅编辑器)，`unicli` 在用户 PATH (`%LOCALAPPDATA%\unicli\bin`)。编辑器开着时在工程目录执行：
- `unicli check`：确认已连接
- `unicli exec Compile --json`：触发编译，返回错误 / 警告列表 (替代切换窗口焦点 + 读 Editor.log)
- `unicli exec TestRunner.RunEditMode --json`：跑编辑器测试
- `unicli eval '<C#>' --json`：在编辑器里执行一段 C# (检查场景、资源、进入 Play 模式等)
- `unicli commands`：全部 115 个命令

临时验证脚本中的等待必须有超时，禁止无出口的循环 (主线程卡死会冻结整个编辑器)。

### 1. 编译与元数据
- [ ] 打开工程等待导入完成，Console 中 `Assembly-CSharp` 与 `Assembly-CSharp-Editor` **0 错误、0 警告** ([rules.md](rules.md) 六.2)。

### 2. 帧库与编辑器 (`SpriteLibraryEditor` / `naruto/frameLib.asset`)
- [ ] 打开帧库编辑器，判定盒、锚点均显示为整数像素；拖动绘制判定盒、Alt 拖动锚点后数值仍为整数。
- [ ] 判定盒列表的 `Tag` 字段、锚点列表 (`Name` + `Position`) 可正常编辑、新增、删除。
- [ ] 保存后 `frameLib.asset` 没有意外的大面积 diff (`Vector2Int` 序列化格式为 `{x: 11, y: 109}`)。

### 3. JSON 加载 (`JsonUtility`)
L1 中的模板加载用的是 `System.Text.Json`，与游戏实际使用的 `JsonUtility` 行为不完全一致，必须在 Unity 中复核：
- [ ] `JsonUtility.FromJson<ActionDataContainer>(action_template.json)` → 每个 `ToRuntime()`：动作数 9，`HurtActionIds.FindMissing` 为空，`SetAllActions` 无报错。
- [ ] `example.json` 去掉 `//` 注释后同样加载：重点核对字符串定点数 (`"0.6"`)、帧区间 `{ "x": .., "y": .. }` (`frameRange` / `frameRanges` / `range`)、`commands` 的 `press` / `hold` / `release` 按键名 (`"Move"`、`"Up"`、`"Skill1"`)、嵌套结构 (`rootMotion` 分段、`grab`、`suction`、`push`、`launch`、`air`)。
- [ ] 缺省字段的默认值：未配置的 `ActionChangeData` (class) 在 `JsonUtility` 下会被实例化为默认对象，`changeType = 0 (Keep)`，确认不会产生意外的动作切换。

### 4. 战斗表现 (M3)
`LocalDebugConfig.isBattleDebug = true` 时 Play 直接进入单机对局 (WASD 移动，攻击键普攻)：
- [ ] 地图背景、双方角色、脚下阴影圆盘正常显示，画面布局与旧版一致 (1P 左、2P 右，脚底在地面纵深带内)。
- [ ] 上下移动：1P 纵深大于 2P 且横向重叠时被 2P 遮挡，纵深小于 2P 时遮挡 2P；角色边缘无黑边。
- [ ] 普攻命中：打击火花、伤害跳字 (1P 造成白字) 显示在双方之前，镜头震动；2P 进入 hurt_1 僵直。
- [ ] 退出战斗 (BackPanel 确认) 后无残留角色、阴影、特效，回到大厅。
- [ ] Device Simulator (手机机型) 下按住虚拟攻击键约 1 秒后松开：按钮缩放与角色动作在 1~2 帧内复原，无"按下后很久才释放"。编辑器锁帧由 `EditorFramePacer` 负责，不得改回 `Application.targetFrameRate`。

### 5. 技能与生成物 (M6)
- [ ] 进入编辑器后 Console 中 `UnityTestRunner` 第 5 项 (角色配置交叉引用) 通过。
- [ ] 连按攻击键依次打出 attack1 → attack4，attack4 把对手击飞。
- [ ] 技能 1 (U)：螺旋丸球特效跟随手部锚点，被打断时立即消失；多段命中后击飞；按键显示 CD 遮罩与秒数，CD 中再按无效；查克拉 +1。
- [ ] 技能 2 (I)：第 4 帧冒烟并生成踢击投射物，投射物三段命中，结束时冒烟消失；本体命中时落地后接 `Skill_B_2` 收尾，未命中直接回 idle；本体与投射物多次命中只加 1 颗查克拉。
- [ ] 替身 (空格 / 替身键)：只在受击中生效，进入起身动画并无敌，结束后追加无敌；替身键显示 CD。
- [ ] 战斗中 Profiler 无资源加载 (AssetManager) 与实例化 (技能特效、投射物与视图均在加载阶段预建)。

### 6. AB 与热更
- [ ] `KiHan/资源/构建 AB 包/编辑器验证 (Win64)` → `KiHan/资源/写入首包/编辑器验证 (Win64)` → 勾选 `KiHan/资源/编辑器使用 AB 包` → Play 画面正常 (无粉色材质、无缺图)。
- [ ] 不改任何资源再次构建，返回 `无变化`。
- [ ] `KiHan.Tests.HotUpdateTests` 通过。

---

## 五、 Unity 内自动化测试 (待建)

现状：已安装 Unity Test Framework 1.1.33，但游戏逻辑在默认程序集 `Assembly-CSharp` 中 (没有 asmdef)，带 asmdef 的测试程序集无法引用它。

- **方案 A (长期推荐)**：为逻辑层建立 asmdef (如 `KiHan.Logic`，覆盖 `LogicSources.props` 中的目录)。前置条件是逻辑层不依赖表现层与 Managers，需要先把 `ButtonMask` 从 `InputManager.cs` 拆到逻辑层。之后建立 EditMode 测试程序集引用 `KiHan.Logic` + NUnit，L1 用例可逐步迁移为 `[Test]`。
- **方案 B (过渡)**：测试放在 `Assets/Editor/Tests/` (编入 `Assembly-CSharp-Editor`，可直接引用游戏代码)。首次需确认该程序集能否引用 NUnit；不能则改用编辑器菜单运行器 (如 `KiHan/Run Logic Tests`)，复用 L1 用例，结果输出到 Console。
- 迁移时 JSON 加载改用 `JsonUtility`；`GC.GetAllocatedBytesForCurrentThread` 在 Unity Mono 下的可用性需先确认，不可用时改用 Profiler 的 GC Alloc 统计。
