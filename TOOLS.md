# OdradekSharp 反向引用与动画状态分析工具说明

本文档说明新增到 `OdradekSharp` 中的通用资源反向引用、动画解析以及基于 `DS2.exe` 的状态机下标分析工具。

---

## 为什么需要这些工具

在《死亡搁浅 2》（Decima 引擎）的正式版资源包中：

1. `SkeletonAnimationResource` 本身不包含原始文件名/路径字段；
2. 部分动画带有 `SkeletonAnimationEventsResource`（文字/音效事件），但很多动画的事件为空（例如 Odradek Arm 的 `31126:12685`）；
3. 挂在 `DSSimpleAnimationComponentResource` 下的动画只是一个按整数下标索引的数组 `AnimationResources[0..N-1]`，没有名称字段；
4. 哪些下标在什么状态下播放、以及 Arm 与 Body 动画如何配对，写在 `DS2.exe` 对应组件的状态机代码里（例如 `OdradekArmState*` / `OdradekBodyState*`）。

因此，工具分为两层：
- **数据包层（`Ds2/`）**：通用反向引用扫描（`ReferenceScanner`）+ 动画与事件/音效解析（`AnimationInspector`）。
- **可执行文件层（`Exe/`）**：基于 .NET 内置 `System.Reflection.PortableExecutable.PEReader` 与 `Iced` x86/x64 反汇编库的 PE/RTTI/状态机下标提取器（`PeImage`、`MsvcRttiScanner`、`X64StateAnimAnalyzer`）。

---

## 新增模块一览

| 文件 | 职责 |
| --- | --- |
| `Ds2/ReferenceScanner.cs` | 扫描指定组（及可选的父组）中所有指向目标 `ObjectId` 的 `ObjectRef` 引用及字段路径 |
| `Ds2/AnimationInspector.cs` | 解析 `SkeletonAnimationResource` 或 `DSSimpleAnimationComponentResource`，提取骨架、时长、帧数、循环模式，并自动顺着 `Events` / `MorphemeEventMappingsResource` / `GraphSoundResource` 解析文字与音效名 |
| `Exe/PeImage.cs` | 基于 `PEReader` 的 64 位 PE 封装，支持 RVA/偏移换算与 `.pdata` `RUNTIME_FUNCTION` + `UNW_FLAG_CHAININFO` 函数分块还原 |
| `Exe/MsvcRttiScanner.cs` | 通用 x64 MSVC RTTI 扫描器（`TypeDescriptor` → `CompleteObjectLocator` → 虚表与虚函数 RVA） |
| `Exe/X64StateAnimAnalyzer.cs` | 基于 `Iced` 的通用状态机动画下标提取器：跟踪虚调用 `call [reg+vslot]` 的 `edx` 参数、`cmp [reg+curOffset], imm` 检查、局部辅助函数调用链，以及内联重映射表 |

---

## CLI 命令用法

先构建 Release 版本：

```bash
dotnet build OdradekSharp/OdradekSharp.csproj -c Release
```

以下命令均假设 `odradeksharp.exe` 位于 `OdradekSharp/bin/Release/net10.0/odradeksharp.exe`。

### 1. `refs` — 反向引用查询（通用）

查找指定对象被哪些对象、通过哪个字段引用：

```bash
odradeksharp refs "<gameDir>" <group>:<index> [--parents] [--groups g1,g2]
```

- `--parents`：同时扫描 `streaming_graph.core` 中把 `<group>` 列为子组的所有父组；
- `--groups g1,g2`：额外指定要扫描的组号。

示例：

```bash
odradeksharp refs "K:\SteamLibrary\steamapps\common\DEATH STRANDING 2 - ON THE BEACH" 31126:12685
```

输出示例：

```text
target  : 31126:12685 (SkeletonAnimationResource)
  <- 31126:29223    (DSSimpleAnimationComponentResource) .AnimationResources[7]
total references: 1
```

---

### 2. `anims` — 动画 / 简单动画组件解析（通用）

支持传入单个 `SkeletonAnimationResource`，或传入整个 `DSSimpleAnimationComponentResource`：

```bash
odradeksharp anims "<gameDir>" <group>:<index> [--json] [--out <file.json>]
```

- 传入 `SkeletonAnimationResource`：输出骨架、时长、近似帧数、循环模式、已解析的事件/音效名，以及同组反向引用；
- 传入 `DSSimpleAnimationComponentResource`：按 `0..N-1` 下标列出全部动画及对应的事件/音效名。

示例：

```bash
odradeksharp anims "<gameDir>" 31126:12685
odradeksharp anims "<gameDir>" 31126:29223 --out arm_anims.json
```

---

### 3. `exe-rtti` — 扫描 `DS2.exe` 的 MSVC C++ 类与虚表（通用）

```bash
odradeksharp exe-rtti "<gameDir>" <pattern> [--limit N]
```

- `<gameDir>` 可传游戏目录（自动找 `DS2.exe`）或直接传 `.exe` 路径；
- `<pattern>` 按不区分大小写子串匹配 MSVC RTTI 类名，输出虚表 RVA 及虚函数列表。

示例：

```bash
odradeksharp exe-rtti "<gameDir>" OdradekArmState
odradeksharp exe-rtti "<gameDir>" OdradekBodyState
```

---

### 4. `exe-states` — 状态机动画下标提取（通用）

扫描匹配 `<statePrefix>` 的所有 C++ 状态机类，使用 `Iced` 解码虚函数（含 `UNW_FLAG_CHAININFO` 拆分块与局部辅助函数），提取播放的动画下标与状态检查下标：

```bash
odradeksharp exe-states "<gameDir>" <statePrefix> [--vslot 0x68] [--cur-offset 0x9c] [--max-index 256] [--depth 2] [--anim-comp G:I] [--json] [--out F]
```

常用参数：
- `--vslot`：播放动画的虚表偏移（十进制或 `0x` 十六进制，默认 `0x68`）；
- `--cur-offset`：组件中记录当前动画下标的字段偏移（默认 `0x9c`）；
- `--depth`：递归追踪同模块辅助函数的最大深度（默认 `2`）；
- `--anim-comp <G:I>`：关联一个 `DSSimpleAnimationComponentResource`，直接把下标展开成 `ObjectId`、帧数、时长和事件/音效名。

示例：

```bash
odradeksharp exe-states "<gameDir>" OdradekArmState --anim-comp 31126:29223
odradeksharp exe-states "<gameDir>" OdradekBodyState --anim-comp 31126:19773
```

---

### 5. `odradek-map` — 一键生成 Odradek Arm / Body 完整对照表

自动通过 `DSOdradekArmComponentResource` 和 `DSOdradekBodyComponentResource` 定位对应的 `DSSimpleAnimationComponentResource`（Arm 93 个 / Body 64 个），结合 `DS2.exe` 中 11 对状态机及 Arm 变体重映射表，输出完整的 Markdown 或 JSON 报告：

```bash
odradeksharp odradek-map "<gameDir>" [--md odradek_anim_map.md] [--out odradek_anim_map.json]
```

报告包含 4 个部分：
1. **State Machine Comparison (Arm vs Body)**：11 个同名状态机的 Arm/Body 下标对照；
2. **Arm Index Remapping Pairs**：`DSOdradekArmComponent::PlayAnimation` 内部的姿势/变体下标重映射表；
3. **Arm Animations (`0..92`)**：完整下标、ObjectId、帧数、时长、归属状态、事件/音效；
4. **Body Animations (`0..63`)**：完整下标、ObjectId、帧数、时长、归属状态、事件/音效。

---

## 注意事项与局限

- **静态分析的边界**：如果某个状态分支的动画下标是通过运行时查表/寄存器动态算出来的（输出中的 `dyn=N`），静态立即数追踪不会猜测它的值；可以结合相邻下标、帧数一致性、以及 `Arm Index Remapping Pairs` 进一步补全。
- **零侵入只读**：所有命令均只读打开游戏数据包与 `DS2.exe`，不修改任何游戏文件。
