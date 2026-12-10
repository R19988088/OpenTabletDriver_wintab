# 版本台账 — OTD Slim

> 2026-11-17 整理目录时建立。以后每推出一个确认可用的版本，在这里登记一行。
> 策略：**只保留最近三个版本**（更早的按"没用"删除）——能用的放 `release/`，其余进 `_archive` 的独立旧版仓库。

## 一、正常在用的版本（主力）

| 版本 | 可执行文件 | 大小(字节) | SHA256 前16位 | 随包 Wintab32.dll |
|---|---|---|---|---|
| **v32** | `release/v32/OpenTabletDriver.Slim.exe` | 45,256,086 | `EC246326D3503801` | `data/Wintab32.dll` 198,144 字节 `5EACB0033C59751F` |
| **v34** | `release/v34/OpenTabletDriver.Slim.exe` | 45,264,278 | `D8E107F38F06BA82` | `data/Wintab32.dll` 198,144 字节 `5EACB0033C59751F` |

- 各自带原始压缩包：`release/v32/OTD-Slim-v32.zip`、`release/v34/OTD-Slim-v34.zip`。
- 现场安装目录 `D:\app\OpenTabletDriver\`：
  - `OpenTabletDriver.Slim.exe` —— 是 **v34**（SHA `D8E107F38F06…`）
  - `OpenTabletDriver.Slim.v32.exe.bak` —— 是 **v32** 的备份（原名 `OpenTabletDriver.Slim.exe-`，SHA `EC246326D35038…`，与 `release/v32` 完全一致）

## 一之二、v45（特权助手版，2026-11-26）

`dist-v45-helper/`：主程序改成 `asInvoker`（启动零 UAC），特权操作交给 `helper\OtdHelper.exe` 服务代办。
设计、安全边界和验证记录写在 [privileged-helper.md](privileged-helper.md)。

| 项目 | 值 |
|---|---|
| `OpenTabletDriver.Slim.exe` | 45,448,992 字节（单文件，natives 内嵌） |
| `helper\OtdHelper.exe` | self-contained 裁剪，18.5 MB / 42 文件 |
| manifest | `asInvoker`（已验证发布产物里没有 `requireAdministrator`） |
| 整包 | 46 文件 / 61.8 MB |
| 首次安装 | `install-helper.cmd`（**只这一次**要 UAC，用键盘过） |


## 二、两个主力版本的共同已知问题

**SAI 2 窗口定位偏下**

- 现象：v32、v34 在 SAI 2 里，SAI 自己的窗口被摆到屏幕偏下的位置；两个版本都会出现。
- 影响范围：窗口摆放位置，与用 v32 还是 v34 无关。
- 状态：未修复，暂无修复版本。排查方向（待验证）：OTD 启动后上报的显示器/工作区尺寸，SAI 会按它决定窗口位置。

## 三、旧版仓库（只留最后三个版本）

`_archive` 本身是一个独立 git 仓库，只跟踪 `old-versions/`：

| 版本 | 位置 | 指纹 | 说明 |
|---|---|---|---|
| v32 | `_archive/old-versions/v32` + tag `v32` | `EC246326D3503801` | 主力，与 `release/v32` 同一份 |
| v33 | `_archive/old-versions/v33` + tag `v33` | `C433B744AF900D38` | v32 与 v34 之间的中间状态（触摸钩子那条线的起点），未作主力 |
| v34 | `_archive/old-versions/v34` + tag `v34` | `D8E107F38F06BA82` | 主力，与 `release/v34` 同一份 |

```powershell
git -C "E:\000 app\OpenTabletDriver\_archive" log --oneline --decorate
git -C "E:\000 app\OpenTabletDriver\_archive" checkout v33
```

仓库约 57 MB（三个 exe 差异很小，git 做了增量压缩）。

已删除：v21–v31 的成品、以及当时所有的 `build*` / `publish*` / `dist` 中间构建目录（共约 23 GB）、早期版本的 `OTD-Slim-*.zip`。

## 四、待收尾（重启后处理）

`slim/` 下仍有 26 个旧构建目录 + `slim/src/OpenTabletDriver.Slim/bin` 被当时还在运行的旧实例锁住（跨会话进程，API 终止被系统拒绝），约 8.6 GB。重启电脑后运行 `tools/finish-archive.ps1` 会**直接删除**它们（不再归档），然后删掉空的 `slim/`。

## 五、2026-11-18 现场记录：PS 无压感基线

时间：2026-11-18 16:25 左右（本机，Windows）。此时 System32 与随包是同一份 shim。

| 项目 | 值 |
|---|---|
| `C:\Windows\System32\Wintab32.dll` | 198,144 字节 `5EACB0033C`（build 串 `20261116-sai-map`） |
| `D:\app\OpenTabletDriver\WintabNative\Wintab32.dll` | 同上 `5EACB0033C` |
| 运行中的应用 | `D:\app\OpenTabletDriver\OpenTabletDriver.Slim.exe`（v32，`EC246326…`），PID 16460 |
| 数位板 | Wacom PTH-660，digitizer 44800×29600，penMax 8191，wintabMax 32767 |
| 应用发布的共享内存 | `Local\OpenTabletDriverWintab`，24,640 字节（= 32 + 512×48 + 32，尾部含 SharedMapping），实测 `version = 1` |
| 应用发布的映射 | `MAPPING to shim tablet=(0,2200)+44800x25200 screen=(0,0)+3840x2160 slope=0.086,0.086` |

实测结果（同一份 DLL、同一个运行中的应用，同日验证）：

| 应用 | 压力 | 定位 | 消费方式（取自 shim 日志） |
|---|---|---|---|
| PaintTool SAI 2 | **正常** | **正常** | 点播式 `WTPacket(serial)`；`msgs≈packets`；队列 `q=3/3…4/4` |
| Photoshop CC 2019 | **无压感** | 不可用 | 拉取式 `WTPacketsGet`；`packets=0`；队列 `q=0/0…1/1`；曾出现"画不出线"与按下即卡住 |
| PhotoCraft | **正常** | 正常 | `mask=0x15C2 len=32 pressure_at=20` |

已知未解环节：应用写出的映射（in_org=(0,2200)、in_ext=44800×25200、sys_ext=3840×2160）被 shim 丢弃——`screen_mapping()` 开头就是 `if version < 2 { return None }`，而应用写的是 `version = 1`。因此 `PK_X/PK_Y` 退回整板换算（`y = 29600 − pen_y`），与 PS/SAI 上下文自己声明的 `in=(0,0)×(44800,25200)` 不一致：y 越界 4400，且整幅被拉伸 17.6%。

结论：SAI 与 PhotoCraft 可正常使用；PS 的问题不在"包里没有压力"（同一份包实测 `np` 0→32767 都在），而在 PS 进程侧。


## 六、2026-11-18 16:30–16:45 三次实验的实测结论（失败，勿复用）

这一轮为 PS 无压感连做了三版 shim：`20261118-ctxmap`（`E1CC09952F`）、`20261118-map1`（`9A0611F19B`）、`20261118-npresp`（`61EC12BCD3`），全部回滚。

**关键教训：不要再从 `_archive/wintab/wintab-shim/src/lib.rs` 编 shim。**

| 事实 | 证据 |
|---|---|
| 该源码的 `Axis` 结构带 64 字节 `name` 字段，`WTInfo` 返回 **84 字节** | 直接调 DLL：`cat=100 idx=12/13/15 → 84B`，首字段是名字字符（`88`='X'） |
| 标准 Wintab `AXIS` 是 **16 字节**（`axMin,axMax,axUnits,axResolution`）；仓库 `shim/src/lib.rs` 的 `Axis` 正是这四字段 | 仓库源码第 605 行；其产物 `D3D68905D9` 实测 `cat=100 idx=15 → 16B, axMin=0, axMax=32767` |
| 所以用 archive 源码编出的版本，应用在偏移 0/4 读到的 `axMin/axMax` 是**名字字节和 0**，压力轴失去量程 | 这就是“PS 一沾笔就是恒定最粗”的直接来源 |
| 部署基线与旧时代 DLL 的 `WTInfo` **全表 0 差异**（cat 0/1/2/3/4/99/100/101/200/201/410 × idx 0..22） | 逐项比对 342 项，无一条不同 |
| PS 从不查 `CSR_NPRESPONSE`(idx=11)；它反复查的是 `cat=201 idx=15`（647 次）与 `idx=20`（642 次） | 全部 PS 会话日志统计，`idx=11` 命中 0 行 |
| PS 侧投递统计两代相同 | `PEAK msgs≈170/s gets≈190/s packets=0 q=0..2`，z80 与 sai-map 两版一致 |

**另两条被证伪的方向**

- `screen_mapping()` 的 `version < 2` 门槛放宽（`map1`）：应用确实写了 `tablet=(0,2200)+44800x25200`，包体 y 也变成 `25200-(pen_y-2200)`（实测 `pen_y=18119 → dword6=9281`），但 SAI 直接画不出，回滚。
- 「光标侧轴查询」（`cat=201 idx=15/16`）补轴：`idx=15` 在光标命名空间是 `CSR_PHYSID`，与 `DVC_NPRESSURE` 撞号，被前面的 arm 吃掉，返回的仍是 `0x6B808549`。旧时代 DLL 同样返回该值，故此项无行为空缺。

**PS 无压感仍未解决。** 现在的定论：同一份包里 `np@32` 实测在 0→32767 之间变化、`axMax` 正确为 32767、投递节奏与旧时代一致——即数据面已无可改之处，剩下的必须靠 PS 内实测（画笔预设、压感开关、Wintab 与 Tablet PC 的优先级）才能继续。


## 七、2026-11-18 19:00 之后的实测（PS 压力路径定位，重要）

### 7.1 数据侧已被彻底证明无问题（我自己读共享内存 + shim 全量日志）

- `Local\OpenTabletDriverWintab` 头实测：`magic=0x4F545754`、**`version=2`**（不是早期记录的 1）、`enabled=1`、`width=44800`、`height=29600`、`maxP=32767`、`writeIndex` 递增。
- 包结构 48 字节，字段顺序与 `OpenTabletDriver.Wintab/WintabSharedBuffer.cs::SharedPacket` 完全一致：
  `Sequence / Flags / X / Y / Pressure / TiltX / TiltY / Rotation / Buttons / Cursor / TimeMs / InRange`。
  实测第 0 包：`X=12517 Y=19779 Pressure=0 TiltX=28 TiltY=4 Rotation=-1 Buttons=0 InRange=1`。
- PS 单笔交付统计（`getlog` 全量）：**1942 个按下帧、1850 个不同 np、10…32475**，序列 `2497 2144 1003 1504 2356 … 8825`，标准单调上升曲线。
- 结论：**数据面、包结构、偏移、量程、投递节奏均已排除**。

### 7.2 压力槽位实验（全部无效，勿再重复）

| 实验 | 开关/改法 | 结果 |
|---|---|---|
| 把 np 复制到 36/40/44 | `spreadpressure` v1 | PS 无压力 |
| 把 np 复制到 28…48 全段 | `spreadpressure` v2 | PS **线形变化**，但那是**倾角**（40/44/48 是 `pkOrientation` 三轴，`PK_ORIENTATION` 占 12 字节）被当成倾斜用，不是压力 |
| 只填 28（`pkZ`） | `zpressure` | 无 |
| 只填 48（倾角 Z） | `datapressure` | 无 |
| 压力冻结 16384 | `constantpressure.txt=16384` | 无 |
| 压力冻结 32767 | `constantpressure.txt=32767` | **无** → 说明早期“force-pressure 满压变最粗”不可复现，不能当证据 |
| `pkX/pkY` 归零 | `zero-xy.txt` | PS 光标照样跟笔走 → **PS 的位置来自系统指针，不是我们的包** |
| 旧时代 DLL（`7F0621EAE5`）装回 | — | **同样没有压感** → 排除“新代码写坏” |
| `pkChanged` 改按差量上报 | `08848047C1` | 无变化（但这一版是**规范修好**，应保留） |

### 7.3 真正有效的两个发现（关键线索）

- **`CSR_NPBUTTON` 从 `0` 改成 `1`**（`7EAEEDBD1B`）后，PS **第一次开始读压力**：由“完全没有”变成“恒定满值不变化”。
  → 说明 PS 是靠 `csrNpButton` 判断“这支笔有没有压力按钮”的，0 等于“没有压力笔”。
- 在 `CSR_NPBUTTON=1` 的前提下，`CSR_NPBTNMARKS` 返回 `{0,1}` 时 PS 表现为**二值**（永远满压）；返回 32 字节全 0 时又变回**完全不读**。即 PS 用“按钮标记”参与压力换算。
- 把 `CSR_NPRESPONSE` 从 1024 字节全 0 换成恒等曲线（`4D4F0A535A`，256 档 0→32767）后，PS 又变回**没有压力输出**。
- 同一份代码只把响应表标度从 `0…32767` 改成 `0…255`（`0993BFA526` + `curvescale.txt=byte`），PS 变成**恒定最大压力**。
  → 三个数据点合起来：响应表的**表值大小**直接决定 PS 的力度——表值偏大就满压、偏小就读成 0。说明 PS 把表值当成“逻辑压力”直接用，而不是按 0..32767 归一再乘；也说明它索引表的方式与我们写表的方式不一致。

### 7.4 规范原文（Wacom 官方 Wintab Reference，2026-11-18 查证）

- `WTMgrCsrPressureBtnMarksEx`：`lpNMarks` 是**两个 UINT**，`[0]` 释放阈值、`[1]` 按下阈值；**按下阈值必须大于释放阈值**，否则该按钮的事件生成被关闭。阈值“不能太靠近量程两端”。
- `WTMgrCsrPressureResponse`：响应曲线是 **256 条 UINT**，每一条是一个**逻辑压力值**；“数组下标均匀铺在输入量程上；物理值先映射到 0-255 再作为下标取逻辑压力”。
- `PACKET.pkNormalPressure`：**驱动应输出“已应用曲线后的逻辑压力”**（应用看到的只有逻辑压力）。

据此，`{0,1}` 的按下阈值 1 几乎等于“一碰就按满”，这就是 PS 出现“恒定最大压力”的原因；而曲线由驱动自己应用，应用不该再做归一。

### 7.6 关键结论（2026-11-18 晚）：regression 已定位到「后加的那些默认值」

- **回归结论（实测）**：把 shim 退回**最早一版** `710622e`（`714C06945A`）后，用户回报「**ps有压感**」——PS 侧 Wintab 压感是好的，问题出在 `710622e` 之后加入的改动里。
- **`2b513fd` 那 4 处改动的隔离（逐项加，已验证）**：
  | 版本 | 内容 | hash | PS | SAI |
  |---|---|---|---|---|
  | `710622e` | 原始（`device=0`、`sys_ext=0`、Z 量程 1、无 Y 翻转、4ms） | `714C06945A` | **有压感** | **无压感** |
  | `710622e`+sysExt | 只把 `sys_ext` 设成桌面尺寸、`sys_sens=65536` | `253F219E51` | 有压感 | **有压感，但 Y 轴反了** |
  | `710622e`+sysExt+flipy | 再加 `packet_y = device_extent().1 - pen.y` | `912D4A5B84` | **有压感** | **有压感、Y 轴正确** |
- **结论**：SAI 需要 `sys_ext`（桌面尺寸）才会把包映射到屏幕并读压力；`device=0xFFFFFFFF`、Z 量程 `-1023..2047`、`sens=65536` 这些“官方默认值”**不是必需的**，它们很可能就是 PS 压感丢失的原因（`lcDevice` 从 0 变成 -1，PS 查不到设备轴信息→压力恒 0）。
- **已发布**：这一版就是 **v0.8**（提交 `97f318b`，tag `v0.8` 已推到 GitHub），`shim/assets` 里的 `Wintab32.dll` / `Wintab32_x64.dll` 就是用户实测过的 `912D4A5B84`，x86 为同源 `F3406C085A`。
- **版本备份**：`_archive\wintab\shim-builds\` 下按 hash 存放 `Wintab32-<hash>-<描述>-20261118.dll` 与同名 `.rs` 源码，可直接回滚。

### 7.7 遗留（已不适用，保留作历史）

1. 按规范把响应曲线**在驱动侧应用**到 `pkNormalPressure`（目前直接输出原始压力）。
2. 逐项对照真 Wacom 驱动：`WTInfo(cat=201) idx=1/4/9/10/11` 的**字节长度与数值**（我们三项已实测：name 32 字节、buttons=3、NPBUTTON=0、NPBTNMARKS={0,1}、NPRESPONSE=1024 字节）。
3. 现场 DLL 现状：`912D4A5B84`（老版 + sysExt + Y 翻转），`System32` 与 `WintabNative` 均已同步。
4. 今天试过并已排除的组合（在**新版**基线上均无效）：NPBUTTON=1+marks{0,1}+0 曲线（→ 恒定满压）、NPBUTTON=1+marks全0（→ 完全不读）、NPBUTTON=1+marks{0,1}+满量程曲线（→ 读成 0）、NPBUTTON=1+marks{0,1}+0..255 曲线（→ 恒定满压）、NPBUTTON=0+marks{0,1}+满量程曲线（→ 无压力）。**根因是 `2b513fd` 引入的 LOGCONTEXT 默认值，不是这三张表。**



### 7.8 多显示器：虚拟桌面 + 热插拔识别（2026-11-19）

- `lcSysExt` / `lcSysOrg` 从 `SM_CXSCREEN`（只认主屏）改成**所有显示器矩形的并集**（虚拟桌面），
  副屏在左边时原点为负值。SAI 这类通过 `lcSysExt` 映射的应用才能覆盖到第二块屏。
- 识别：`EnumDisplayMonitors` + `GetMonitorInfoW`，拓扑变化时写一行
  `DISPLAY monitors=N desktop=WxH origin=(x,y) | [i] \\.\DISPLAYn WxH at (x,y) primary`。
- 自动刷新：通知线程每 1 秒重新测量（只有变化才写日志），`WTOpen` 时也重新测量，
  所以插拔屏幕不需要重启 PS/SAI。
- 面板状态：`WintabSetup` 的随包哈希原来是一次性 `Lazy` 缓存，换了 `WintabNative\Wintab32.dll`
  之后界面会一直停在「版本不是本程序的」直到重启程序；改成按文件身份（路径+修改时间+大小）缓存，
  每秒刷新就会自己变回「已安装」。

**发布踩坑（必须记住）**：`dotnet publish` 只加 `EnableCompressionInSingleFile=true` 时，
`libSkiaSharp.dll` / `libHarfBuzzSharp.dll` 会留在 exe 外面，单文件拷到别处启动直接
`System.TypeInitializationException: SkiaSharp.SKImageInfo … DllNotFoundException`（0xe0434352）。
单文件必须同时带 `IncludeNativeLibrariesForSelfExtract=true`：
`dotnet publish src\OpenTabletDriver.Slim\OpenTabletDriver.Slim.csproj -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -o dist`
（46,940,767 字节，目录里的两个 `.pdb` 是符号，发布后删掉。）

当前现场：exe `592AE8F6140B6391`，shim `3BC7C21E15`（x64）/ `98686D88A5`（x86）。
### 7.9 热插拔之后映射不跟随（2026-11-19）

现象：双屏开着时能画，关掉一块屏后板子只能用一半区域。

三个原因叠在一起：
1. `WindowsPointer` 的 `ScreenSize` / `Origin` 是构造函数里读一次的 `readonly`，注入坐标一直按旧虚拟桌面归一化；
   拔屏后 `MOUSEEVENTF_VIRTUALDESK` 的坐标被夹到旧范围，表现就是半个板子没反应。
2. `mapping.json` 的显示器区域是**绝对像素矩形**，屏没了/变小了没人重算；区域比剩下来的屏还大，
   多出来的部分全被裁掉 ⇒ 只剩一半能用。
3. 会重算的只有映射页自己的 2 秒轮询，那个计时器在离开页面时就 `Stop()` 了，所以"界面刷新了、映射没跟上"。

修法（`SlimHost.WatchDisplays()`，1 秒比对一次拓扑）：
- `WindowsPointer.RefreshScreen()` 重读虚拟桌面尺寸与原点；
- `MappingConfig.RefitToDisplays()`：那块屏没了 → 退回主屏铺满；原来就是铺满屏幕/比屏幕大的 → 直接铺满新屏
  （不能按比例缩，32:9 压成 16:9 会变成中间一条，还是半个板子）；只有普通子区域才只把中心挪回屏内；
- 改过就 `Save()` + `ApplyMapping()` 重新下发 Area，并 `DisplaysChanged` 通知界面重画；
- 映射页不再自己轮询，改订阅 `DisplaysChanged`，避免和 Host 抢着写 `mapping.json`。

自检命令：`OpenTabletDriver.Slim.exe --displaycheck`（只读，写在 exe 旁边的 `displaycheck.txt`），
实测输出（单屏 3840x2160，模拟"双屏铺满 7680x2160 后拔掉右屏"）：

```
显示器数量  : 1
  DISPLAY1  3840x2160 at (0,0)  主屏
虚拟桌面    : 3840x2160
当前映射    : display=3840x2160@1920,1080 device=\\.\DISPLAY1
区域在屏内  : 是
模拟拔屏后  : changed=True display=3840x2160@1920,1080 tablet=224.0x126.0
```

当前现场：exe `D4635874ECB5CC3F`（46,957,132 字节），shim `3BC7C21E15`。
### 7.10 SAI 下笔不认映射区域、定位仍按双屏（2026-11-19）

现象：映射设成单显示器，PS 正常；SAI 光标跟着笔走，但下笔落点还是按双屏的尺寸铺开，
等于完全无视映射区域。光标和落点分家，说明两者取的位置来源不同。

原因：
- 光标是我们用 `SendInput` 注入的，走 OTD 的映射区域，所以对；
- 笔画位置是 SAI 自己从 Wintab 包里算的。以前的包发的是**数位板原始单位**
  （`WintabPointer.SetTabletPosition(raw)`，故意的），SAI 再拿它启动时从 `WTI_DDCTXS`
  读到的 `lcSysExt` 去缩放。于是：
  1. 映射区域只影响光标，完全不影响包 ⇒ 区域设置对 SAI 无效；
  2. SAI 启动后不会重新读 `lcSysExt`。开着双屏启动、再拔掉一块，它仍按 7680 缩，
     落点自然是双屏的尺寸。

改法（坐标空间搬进共享内存，shim 负责回算）：
- 主程序把**映射区域里的屏幕像素**发布进环形缓冲（`WintabPointer.ScreenSpace`，默认开，
  `data\screencoords.txt` 写 0/raw 可退回设备单位）；
- 共享内存头部 `version` 字段的最高位当标志（布局不变），shim 读到就把像素换算回设备单位；
- shim 在 `WTOpen` 时记住这个客户端带来的 `lcSysExt`，序列化时按它回算：
  `p = 屏幕像素 × 设备尺寸 ÷ 客户端 lcSysExt`，客户端再乘回去正好落在同一个像素上。
  所以客户端缓存的是旧的双屏矩形也能画对，不用重开程序；
- `WTOpen space:` 日志会打出 `client_sys_ext` / `current_screen` / `screen_px`，
  下次再出问题先看这一行。

验证：共享内存头 `version=0x80000001`（最高位=屏幕像素模式），心跳和 writeIndex 只在
笔动的时候才更新，所以静止时读到 0 是正常的。

当前版本：exe `A63FCAEAEA`（46,961,416 字节），shim x64 `0C8EC0EB48`、x86 `8D860CCF5C`。
### 7.11 满载时"笔卡、鼠标不卡"（2026-11-26，v46）

现象：CPU 占用高（编译、渲染、游戏后台）时笔明显跳格，同一时刻物理鼠标顺滑。

机理：鼠标走内核的原始输入线程，用户态再忙也压不倒它；我们的链路是用户态线程——
HID 读线程（`DeviceReader.Main`）、按键管线、`WindowsPointer` 的注入线程。
以前读线程只设了 `ThreadPriority.AboveNormal`，那是"相对优先级"：整机 CPU 打满时
照样排不上队，报文被压成 20–40ms 一包，看起来就是笔跳。
顺带两个放大器：`PenButtonPipeline.PenTrace` 默认每次报文同步写盘（0.38ms/包），
以及全堆 GC 停顿。

改法（v46）：
- 新增 `src/OpenTabletDriver.Native/Windows/Avrt.cs`：封装 MMCSS
  （`AvSetMmThreadCharacteristicsW("Games")` + `AVRT_PRIORITY_CRITICAL`），
  **在要提速的线程自己里**登记（登记是按线程走的），失败返回 `IntPtr.Zero` 静默退回原优先级。
- `DeviceReader.Main` 起手登记 MMCSS（critical），退出时 `AvRevertMmThreadCharacteristics`。
- `WindowsPointer.SendLoop` 同样登记（high）：注入线程被饿住时坐标算得出但鼠标不动，
  现象和"笔卡"一模一样。
- `Program.Main` 设 `GCSettings.LatencyMode = SustainedLowLatency`，满载时少一次全堆回收就少一次钉住。
- `PenTrace` 改成默认关闭，需要时 `OTD_PEN_TRACE=1` 再开（和 `OTD_RAW_TRACE` 同一套路数）。

验证：进程线程里能看到 MMCSS 提权后的优先级（PowerShell
`(Get-Process -Id <pid>).Threads | Group-Object PriorityLevel` 出现 11/13 档）。
真实抓包率看 `data\rate-<pid>.log` 的 p95。

### 7.12 缩到托盘之后"看不见、叫不回来"（2026-11-26，v46）

现象：点 X 之后窗口没了，设备还在工作（笔照样能动），但没有任何入口能把面板叫回来。

原因有三层，全都补上了：
1. 托盘项只有右键菜单，**左键点击没有处理** —— 点了图标没反应，看起来就是"图标没用/没有"。
2. Win11 默认把新图标塞进"隐藏的图标"。`EnsureTrayIconPromoted` 原来只在构造时跑一次，
   而 Explorer 是**注册之后**才写 `HKCU\Control Panel\NotifyIconSettings` 的，启动瞬间常常还没有记录，
   于是那次检查经常扑空。现在按 1s/4s/10s 补三刀，改完把图标关掉再打开一次强制 Explorer 重读。
3. 没有"第二条命"：图标真丢了就彻底失联。

改法（v46）：
- `TrayIcon.Clicked` → `ShowFromTray()`（左键单击开窗口）；`ShowFromTray` 加上
  `Topmost` 来回一拨抢前台，否则窗口"显示了但还在后面"。
- 新增唤醒管道 `Instances.TryShowExisting` / `StartShowListener`（命名管道 `otd-slim-show`，
  按用户隔离）：**再双击一次 exe = 把已在运行的窗口叫出来**，本次进程自己退出。
  以前双击是"顶掉旧实例"（重新读设备、丢当前状态、笔断一拍），现在是"叫醒"。
  连不上（旧实例没在跑/没开始监听）才走原来的 `EnforceSingle`。
- `Opened` 加 `_bootstrapped` 闸：从托盘唤回也会再触发一次 `Opened`，原来会重跑
  `DetectAsync()`（重开 HID 流，笔断一拍），现在只在第一次跑。

验证（2026-11-26 10:30，`D:\app\OpenTabletDriver`，pid 16156）：
- `PostMessage WM_CLOSE` 模拟点 X → `IsWindowVisible=False`、进程还在（正常收进托盘）；
- 再启动 exe → 3 秒内窗口 `IsWindowVisible=True`，进程仍然只有 16156（新进程自己退了），
  `data\app-16156.log` 只有一行 `[Cleanup] show request served`，**没有**再出现
  "检测结果：找到数位板"，说明设备没被重开。
- 现网 exe `509EA498...`（45,473,568 字节），`OpenTabletDriver.Slim.v45.exe.bak` 是上一版。

### 7.13 托盘图标"注册成功但系统里没有"：换成自己调 Shell_NotifyIcon（2026-11-26，v46）

先按 7.12 修了一轮（左键唤回 + 补登记 + 双击 exe 叫窗口），用户回复"托盘没有，我确认没在隐藏"。
于是做了一次硬核对：

- `data\tray.log` 没有报错 → `CreateTray()` 没抛异常，Avalonia 的 `TrayIcon` 对象确实建起来了；
- 注册表 `HKCU\Control Panel\NotifyIconSettings` 里 `D:\app\...\OpenTabletDriver.Slim.exe`
  那条是 `IsPromoted=1`（已设为常显）；
- 用 UI Automation 枚举 `Shell_TrayWnd` 的所有按钮（可见区和"显示隐藏的图标"都在里面），
  **没有名为 "OTD Slim" 的按钮**。

⇒ 结论：Avalonia 的 TrayIcon 在这个单文件/裁剪构建里"对象有了、Shell 里没有"，
不抛异常、也不留任何可查的信号。属于哑失败，不能靠它。

改法：
- 新增 `NativeTray.cs`：直接 `Shell_NotifyIconW(NIM_ADD)`。自己建一个隐藏窗口收消息
  （`WM_APP+0x21` 回调 → `WM_LBUTTONUP` 开窗口 / `WM_RBUTTONUP` 弹 `TrackPopupMenu`，
  `TaskbarCreated` 注册消息 → 资源管理器重启后自动重挂）。
  图标用 `LoadImageW(LR_LOADFROMFILE)` 读 `data\tray.ico` —— ICO 是 Windows 原生格式，
  user32 解得动，不经过 Skia。
- 关键：注册完立刻 `Shell_NotifyIconGetRect` 把图标矩形读回来，写进 `data\tray.log`。
  拿得到矩形 = 图标真的落在任务栏上；拿不到 = 记 HRESULT，一眼看出是"没挂上"还是"被折叠"。
- 窗口图标也改走原生：`WM_SETICON` + `LoadImage`（`WindowIconNative.cs`），
  标题栏 / 任务栏按钮 / Alt-Tab / 托盘四处一致。Avalonia 的 `Window.Icon` 留着但不指望它。
- 托盘建不起来时不再挂空位：`AppIcon()` 无图就跳过托盘项，点 X 直接退出（不会变成"藏起来又找不回"）。

验证（2026-11-26 10:42–10:44，pid 8600）：
- `data\tray.log`：`tray(native): added rect=(3118,2076)-(3174,2160) ico=D:\app\OpenTabletDriver\data\tray.ico`；
- UI Automation 在任务栏上枚举到按钮 `OTD Slim`，位置 x=3118、y=2076（在"显示隐藏的图标"右边一格）；
- 端到端：`PostMessage WM_CLOSE` 模拟点 X → 窗口隐藏、进程仍在；UIA 点托盘按钮 → 窗口 2 秒内回来
  （`IsWindowVisible=True`）。

教训：托盘这种"看得见才算数"的东西，注册 API 的返回值不够，必须回读系统里的实际状态（GetRect / UIA）。

### 7.14 托盘右键菜单加"重启驱动"（2026-11-26，v46）

菜单现在是：**打开面板 / 重启驱动 / 分隔线 / 退出**（原生 `AppendMenuW` + `TrackPopupMenu`，
`TPM_RETURNCMD` 直接取返回 id；`WM_COMMAND` 那条分支留着给脚本/自动化触发用）。

"重启驱动" = `SlimHost.RestartDriver()`：停掉输出管线 → 释放全部设备句柄 → `Rebind(force:true, fullDetect:true)`
→ 重新开输出。**不动进程、不重建窗口**，全局钩子和当前页面都保留。

一个坑（第一版就踩到了）：一开始复用了设备热插拔用的 `TryFastRestore()`（只按上一块配置快速重挂），
结果重启后日志出现 `Failed to find auxiliary device, express keys may be unavailable`，
即 express keys / 环可能没了。改成走完整 `_driver.Detect()`（含辅助设备枚举）后与冷启动完全一致。
这次 `Detect` 实测 422ms，不算慢，没必要为省这点时间牺牲按键。

重活扔在 `Task.Run` 里，界面不卡；`data\tray.log` 会记
`重启驱动：开始 … 重启驱动：完成（运行中 · 屏幕 3840x2160 · 数位板 224x126mm）`，
界面靠 `StateChanged` 自动刷新。

验证（2026-11-26 10:57，pid 12068）：
- 托盘菜单 UIA 枚举到三项：打开面板 / 重启驱动 / 退出，`WM_CANCELMODE` 能正常收掉；
- 触发 id=2 后 0.4 秒完成：`重新绑定完成：用时 422ms，已接上`、`Wintab 输出已启动（含按键管线）`；
- 冷启动和重启后都出现同一条 aux 警告 ⇒ 属于这块板子（PTH-660）的既有现象，不是重启引入的。

### 7.15 启动不弹窗（`--tray` 静默启动，2026-11-28，v46）

开机自启现在不经过 Run 键，走的是计划任务 `\OTD Watchdog`（LogonTrigger，`LeastPrivilege`）→ `OtdWatchdog.exe`
→ 它再拉 `OpenTabletDriver.Slim.exe`。所以"静默"必须从 watchdog 传下去，光改 OTD 自己没用。

- `OtdWatchdog`：`psi.ArgumentList.Add("--tray")`；
- `Program.cs`：`StartupHidden` 认 `--tray / --hidden / --minimized`；带这个标志且已有实例时**直接静默退出**，
  避免 watchdog/Pulse 反复拉起时把面板顶到脸上；
- `App.cs`：静默时**不挂 `desktop.MainWindow`**（lifetime 就不会自动 Show），改成静态字段持引用，
  用 `Dispatcher.UIThread.Post(window.Bootstrap)` 单独跑初始化；`ShutdownMode` 仍是 `OnExplicitShutdown`；
- `MainWindow`：把 `Opened` 里的初始化抽成幂等的 `Bootstrap()`（`HasLegacy` 清理 → `DetectAsync` →
  `StartOutput` → `Refresh`），窗口一次都不显示也能把板子接上；
- 唤回：托盘左键 / 再点一次 exe 都走 `Instances.TryShowExisting()`（`otd-slim-show` 管道），
  `ShowFromTray()` 里把 `WindowStartupLocation` 改回 `CenterScreen` 再 `Show()`。

两个坑：
1. **`Hide()` 走不通**。试过启动后 `Hide()` 静默，结果之后 `Show()` 不生效，`IsWindowVisible` 一直是 False
   （托盘点了也回不来）。结论：静默启动必须"从没显示过"，而不是"显示了再藏起来"。
2. **手算居中算歪**。第一版自己拿 `Screens.Primary.WorkingArea` 乘 DPI 算坐标，唤回后落在 (767,233)，
   偏了几像素；改回 Avalonia 自带 `CenterScreen`（窗口既然从没显示过，第一次 `Show` 时它会自己居中）。

验证（2026-11-28 12:00，走真实计划任务 `schtasks /Run /TN "\OTD Watchdog"`）：
- 命令行确认 `cmd="D:\app\OpenTabletDriver\OpenTabletDriver.Slim.exe" --tray`（pid 16904）；
- `EnumWindows` 枚举该进程全部 HWND：`[OTD Slim]v=False`（两个窗口都不可见），屏幕上一帧都没闪；
- `data\tray.log`：`tray(native): added rect=(3118,2076)-(3174,2160)`，托盘照常；
- `app-16904.log`：`找到数位板` / `启动检测：VID_056A PID_0357 接口在线` / `Wintab 输出已启动（含按键管线）`
  ⇒ 没窗口也完成了检测和输出启动，笔直接用；
- 无参再点一次 exe：仍然只有 pid 16904（单实例），窗口 `visible=True rect=760,217 674x752`，
  工作区 2194x1186 ⇒ 正好居中，和普通启动完全一致。

### 7.16 资源紧张时笔卡顿（2026-12-01，v47 `dist-v47-lowlat`）

现象：CPU 或磁盘一忙，鼠标还是顺的，笔明显发滞，然后一波补发；负载下去又正常。

**先量再改**（临时探针，没有入库——它会调用真实 `SendInput` 移动系统光标，不适合留在仓库里）：

| 项目 | 空闲 | 8 条 Normal 线程打满 CPU |
|---|---|---|
| `Thread.Sleep(1)` 普通进程 | p50 15.45ms | p50 18.58ms / max 55ms |
| `Thread.Sleep(1)` 已申请 0.5ms 定时器 | p50 1.50ms | — |
| `SendInput` 一次 | p50 0.75ms / p95 1.8ms | **p50 11.3ms / p95 74ms / max 324ms** |
| `File.AppendAllText` 一行 | p50 0.94ms | p95 7.1ms / max 8.8ms（叠加写盘压力） |

根因（按影响排序，全部能在源码里对上）：

1. **`SendInput` 在锁里调**。`WindowsPointer.EmitPosition` 原来是在 `lock (sendSync)` 内部
   调 `SendInput`；报文线程 `MoveTo` 入队要拿同一把锁。满载时一次 `SendInput` 卡 70~300ms，
   报文线程就跟着停 70~300ms —— 内核那边的 HID 环形缓冲越堆越多，恢复后一口气补发，
   表现正是"先僵住、再冲一段"。鼠标走内核原始输入，不经过用户态，所以完全不受影响。
2. **报文线程上同步写盘**。`DeviceReader.TrackRate()` 每 3 秒 `new double[256]` + 排序 +
   `File.AppendAllText`；`WintabDiag` 每秒一次 `FileInfo` + `AppendAllText`；
   `SlimHost.OnLogMessage` 每次笔尖按下写一次 app 日志。磁盘一忙每次 5~9ms，全部落在同一条线程上。
3. **定时器精度是"按进程"的**。Win11 上只有申请过的进程才拿到细粒度（本机实测：没申请 15.6ms，
   申请后 1.5ms）。托盘常驻程序还会被系统当成后台套 EcoQoS。本机 22631 的
   `PROCESS_POWER_THROTTLING` 返回 `ERROR_INVALID_FUNCTION`（系统没实现这条进程级开关），
   但线程级 `SetThreadInformation(ThreadPowerThrottling)` 是可用的（实测返回 True）。
4. **旧 rate 日志自己把自己骗了**。`_statIntervals` 是 256 格环形复用，笔停一会儿后里面全是
   2s 的待机心跳，接下来整窗的 p95 都被这些旧值污染成 2000ms，真正的 16ms 抖动反而看不见。

改动：

- `WindowsPointer`：所有 `SendInput` 只在发送线程上执行；报文线程只写"最新一个待送点"
  （中间点直接丢，跟鼠标的合并语义一致），按键单独排队，同一轮先位置后按键。
  锁只保护几十个字段的读写，不再包住任何系统调用。发送线程同样登记 MMCSS + Highest。
- 新增 `OpenTabletDriver.Plugin.AsyncFileLog`：调用方只入队（实测 1.0~1.6µs/行），
  后台线程每 200ms 按文件聚合成批落盘；队列上限 16384 行，满了丢新行，绝不阻塞业务线程。
  `TrackRate` / `WintabDiag` / app 日志全部改走它。
- `TrackRate` 改成 33 格直方图（0..31ms，32=≥32ms），**每个 3 秒窗口清零**：
  报文线程上只剩 O(1) 计数，p95/max 只反映当前窗口，不再被空闲心跳污染。
- 新增 `OpenTabletDriver.Native.Windows.ProcessQos`：进程级关 EcoQoS + 内存优先级 Normal；
  线程级再关一次执行速度节流，报文/注入线程各自调用。启动日志记录真实结果，失败不致命。
- `TimerResolution` 记录 `rc / actual / current`：以后看一行日志就知道 0.5ms 到底有没有拿到。
- 报文线程、注入线程 `Priority = Highest`，在 MMCSS 之外再加一层普通抢占的兜底。

验证状态：

- 编译通过；单文件 45,489,952 字节，SHA256 `08F71DF55914A35D…`；
- 冒烟：`dist-v47-lowlat\OpenTabletDriver.Slim.exe --wacom-status` 正常退出，
  `crash-<pid>.log`：`qos=[powerThrottle=n/a(1) memoryPriority=normal]`；
- `AsyncFileLog` 单测：5000 行入队 4~7ms，落盘顺序正确；
- **端到端（满载下笔画延迟）尚未实测**：需要换上新 exe 后在实际负载下画一笔，
  对比 rate 日志的 p95。旧版 200pps 窗口的 p95 中位数是 16ms，换版后应贴近 5~6ms。


## v49（2026-12-04）：托盘唤回窗口修复

**现象**：托盘图标在（`Shell_NotifyIconGetRect` 回读得到矩形），但左键双击、右键菜单「打开面板」都没反应；
`data\crash-<pid>.log` 里两次 `ui-exception` 都是同一条：
`MainWindow.ShowFromTray() → Window.Show() → 文本排版 → System.DllNotFoundException`（HarfBuzzSharp）。
进程一直活着，所以用户视角就是"点了没反应"。

**根因**：现场那个 12-01 的 exe 是单文件发布，但**漏了 `IncludeNativeLibrariesForSelfExtract`** ——
原生库没有随包释放到 `%TEMP%\.net\OpenTabletDriver.Slim\<hash>\`（那里只有别的构建留下的
`av_libglesv2.dll` / `libSkiaSharp.dll`，没有 `libHarfBuzzSharp.dll`），exe 旁边也没有散放的 dll，
所以第一次排版时 DllImport 找不到 libHarfBuzzSharp。
静默启动时窗口一次都不显示，所以永远不会走到排版；第一次被托盘叫出来才炸，表现就是"只有托盘唤回失败"。

**改动**：

- `OpenTabletDriver.Slim.csproj`：把 `IncludeNativeLibrariesForSelfExtract` / `EnableCompressionInSingleFile`
  写进工程。以前只写在命令行里，漏一次就是这次的事故；现在 `dotnet publish` 不带这两个参数也对。
- 新增 `NativeBootstrap`：启动时按 DllImport 那套规则把三个库提前装进来
  （`NativeLibrary.TryLoad(name, 当前程序集, null)` —— 裸名字的 `NativeLibrary.Load` 不认单文件的释放目录，
  实测三个全 `missing`），并拷一份到 `data\native\`；`ShowFromTray` 前再确认一次，`%TEMP%` 被清也能兜回来。
- `ShowFromTray` 整个包 try/catch：失败写 `data\tray.log`，并把半显示的窗口 `Hide()` 回去，下次还能干净重来。
  以前异常被 Avalonia 的 UI 异常处理吞掉，日志里只有一条 `ui-exception`。
- `NativeTray` 记录每次点击与菜单选择（`tray click:` / `tray menu:`），以后能先分清"消息没到"和"显示失败"。
- 新增自检 `--nativecheck`：在 exe 旁边写 `nativecheck.txt`，列出三个库的实际路径与 `data\native` 副本。

**发布/验证**：

- `dist-v49-trayfix/OpenTabletDriver.Slim.exe`，23,680,813 字节，SHA256 前 16 位 `D6F86C1DA90813C3`；
- `tools\deploy-v49.cmd`（自提权 → 停看护 → 换 exe → 再起看护）已执行，现场 exe 哈希一致，
  旧版备份 `OpenTabletDriver.Slim.exe.bak-v48-20261204`；
- 现场 `data\tray.log`：`native: …` 三个库全部装进来、`snapshot=copied=3`；托盘项 `added rect=…`；
- 同版本实测「打开面板」链路：`open: shown visible=True state=Normal`，窗口正常出现。

**已知遗留**：命名管道的"双击 exe 唤回"在**主程序以管理员身份运行**时会被完整性级别拒绝
（客户端 `Access denied`），退回旧行为——新实例顶掉旧实例（新实例是普通权限）。托盘点击不受影响，
因为那条消息是 Explorer 直接投递的。要修就得给管道降 mandatory label，暂未动。

## v50（2026-12-04）：管理员运行时托盘/唤回可用，常驻管理员可改回普通权限

**用户报告**：一直是管理员身份运行，双击托盘不出窗口、右键"打开面板"也没反应；
另外"管理员的弹窗"里点不动。

**先分清三件事**：

- v49 之前的托盘唤回失败是**原生库没释放**（已修），跟管理员身份无关；
- 但管理员身份确实带来两个独立问题：① 命名管道跨完整性级别被拒（Medium 连 High 报
  `Access to the path is denied`），"再双击一次 exe"的唤回失效；② UIPI 默认把 Explorer（Medium）
  发给 High 窗口的消息挡在门外，托盘回调 `WM_APP+0x21` 有可能根本到不了窗口——
  这与"管理员时托盘点不动"的体感一致，属于必须修的一条；
- **UAC 弹窗点不动是 Windows 的设计**：`consent.exe` 跑在 System 完整性，UIPI 会丢弃低完整性
  进程 `SendInput` 出来的输入，所以任何"软件模拟的鼠标"（包括 OTD / 数位板）都点不到它，
  物理鼠标和键盘才有效（键盘 `Alt+Y` / `Tab` 选"是"再回车）。代码层面唯一的解法是**让 UAC 不出现**。

**改动**：

- `NativeTray`：窗口建好后对 `CallbackMessage` 和 `TaskbarCreated` 调
  `ChangeWindowMessageFilterEx(MSGFLT_ALLOW)`，日志写成 `uipi[callback=ok taskbarCreated=ok]`；
  提权/不提权两种跑法都能收到托盘点击。
- `Instances`：管道连不上但确实还有实例在跑时，把请求写成 `data\show.request`；
  常驻实例每 400ms 比对它的 `LastWriteTimeUtc`，一变就 `ShowFromTray`。
  跨完整性级别也能唤回，且不再"新实例顶掉旧实例"。
- `OtdWatchdog.InstallAutostart()`：`/RL HIGHEST` → `/RL LIMITED`，以后重建任务不会再默认提权。

**部署方式（这次全程零 UAC）**：运行中的 exe 允许改名（映像带 `FILE_SHARE_DELETE`）——
先 `Copy` 成 `.new`，把旧 exe 改名成 `.bak`，再把 `.new` 改名成正式名；
然后用特权助手的 `kill-others` 结束旧实例，看护按新文件自动拉起。看护 exe 同法替换。

**验证**：

- 现场 pid 22780（v50）由看护拉起，`data\tray.log`：
  `tray(native): added rect=… uipi[callback=ok taskbarCreated=ok]`；
- 从**普通权限**再启动一次 exe：新实例写 `data\show.request` 后退出（exit=0），
  常驻实例日志 `[Cleanup] show request served by file`，`tray.log` 出现
  `open: shown visible=True state=Normal bounds=0, 0, 660, 720` —— 跨完整性唤回打通。

**尚未执行的一步**：`\OTD Watchdog` / `\OTD Watchdog Pulse` 两个任务目前仍是 `HighestAvailable`，
所以 OTD 现在还是提权进程。`tools\deploy-v50.ps1` 会把两个任务降成 `LIMITED` 再重启看护
（之后 OTD 以普通权限跑、日常再也不会有 UAC；特权操作照旧走 OtdHelper 服务）。
改计划任务的运行级别必须管理员，这一步需要**一次** UAC —— 用键盘过，笔点不动。

## v51（2026-12-07）：Wacom 重装后接管失败（板子"断开"）——接管补上 HID 路由驱动卸载

**用户报告**：装上 Wacom 驱动做测试后点「接管 Wacom」，服务显示已禁用、进程也清了，
但 OTD 检测不到板子，界面变成"没有可用数位板，等它插回来"；体感就是"接管把板子断开"。

**现场证据**：

- `data\app-19836.log`：`WinUSB: Cannot create device for '\\?\usb#vid_056a&pid_0357&mi_01#...'`、
  `IOException: Failed to retrieve report descriptor`，最后 `Detect: No tablets were detected`；
- PnP：`USB\VID_056A&PID_0357&MI_00` / `MI_02` 仍绑在 `wachidrouter_pro.inf`（Wacom 3.8.10.28，oem34），
  `MI_00&Col02` 的输入报告是 193 字节，`FeatureInitReport 02-02` 被 Wacom 驱动拦下；
- 手工 `pnputil /delete-driver oem34 /uninstall /force` + `oem36` + `pnputil /scan-devices` 后，
  同一台机器 `--selftest` 立即找到 `Wacom PTH-660`，`MI_00&Col02` 变回 192 字节、`SetFeature` 成功。

**根因**：原接管只停用户态服务（`WTabletServicePro`）和换 `Wintab32.dll`，没有动 Wacom 的
HID 路由/过滤驱动。Wacom 驱动重装后，`wachidrouter_pro.inf` / `wacomrouterfilter.inf`
把 `MI_00/MI_02` 重新绑走；OTD 要的 192 字节原生 HID 和 `FeatureInitReport` 都拿不到，
所以"接管完成"但板子实际不可用。

**改动**：

- `WacomControl.Takeover` / `Restore`：接管时把 `wachidrouter_pro.inf`、`wacomrouterfilter.inf`
  整包 `pnputil /export-driver` 到 `data\wacom-driver-backup`，再 `pnputil /delete-driver /uninstall /force`
  并 `pnputil /scan-devices`；恢复时 `pnputil /add-driver <留底 INF> /install`，设备回到 Wacom 手里。
  同时清掉以前 Zadig/libwdi 留下的 `wacom_intuos_pro_m_(interface_*)` WinUSB 包，
  避免 `MI_02` 落回 WinUSB 导致 ExpressKey 辅助设备丢失。
- `wacom-state.ini`：原来只在文件不存在时写一次，Wacom 重装后仍保留旧的 `4`（Disabled）。
  现在服务当前值不是 4 就以当前值为准；当前是 4 且旧记录也是 4 时按出厂默认 2 重记，
  避免"恢复"把服务写回禁用。`sc.exe config` 的 `start=` 只认关键字，不认数字——
  恢复脚本改为映射 `boot/system/auto/demand/disabled`（之前 `start= 2` 直接报"无效 start= 域"）。
- UI：点接管/恢复前先 `SlimHost.ReleaseDriver` 放掉设备句柄（否则 `pnputil /delete-driver`
  会遇到"设备正在使用"），完成后 `Rebind(true, fullDetect:true)` 自动重新接上，不再停在"没有可用数位板"。
- `OtdHelper` 同步实现同一套逻辑，免 UAC 路径也生效。

**验证（本机现场，Wacom 6.3.38-2 + PTH-660）**：

- 接管前：`WTabletServicePro` Running，`MI_00/MI_02 → oem34`，`MI_00&Col02` 193 字节；
- `--wacom-restore`：`恢复完成`，`oem34` 回到 `MI_00/MI_02`，服务 Running，`Wintab32.dll` 还原；
- `--wacom-takeover`：`接管完成`，`STEP1 proc=5`、`DRV DELETE oem34/oem36`、`DEV OK`、
  `START 4`、`DONE OK`；接管后 `MI_00/MI_02 → input.inf / HidUsb`，`MI_00&Col02` 192 字节；
- `--selftest`：`数位板 Wacom PTH-660`，`Found tablet 'Wacom PTH-660'`、`Set device feature: 02-02`
  成功，`MI_02` 辅助设备初始化（ExpressKey 可用）；
- 实际笔输入：`%LOCALAPPDATA%\OTDWintab\otd-wintab-17992.log` 记录到 `reports=819`、
  `pressured=186`、`maxP=4732`，`BUTTONS 0x1/0x0`（笔尖压下/抬起）和 `IntuosV2Report` 都在走；
- `wacom-state.ini` 为 `WTabletServicePro=2`，重复接管/恢复不再把 4 写进记录。

## v52（2026-12-07）：确认触摸 0x21，侧面开关按“断流”处理

**现场抓包**（PTH-660，`MI_02` 44 字节接口，HidSharp 直接读，不经过 OTD）：

- 侧面触控开关拨到「开」：18:28:24.399–18:28:29.378 收到 **499 包 `0x21`**；
- 拨到「关」：`0x21` 立即停止，之后 44 字节接口完全静默；
- 全程没有单独的 `0x11` / `0x13` “开关”报文——这个开关是硬件 gate，不是 HID 按键。

OTD 侧同时确认：`%LOCALAPPDATA%\OTDWintab\otd-wintab-17992.log` 在触摸期间
`lastKind=IntuosV2TouchReport`，`reports` 从 38712 跳到 139289（约 4 秒 2 万包），
说明 MI_02 的 0x21 已经进了 `WintabOutputMode.ReportReceived → TouchEngine.Feed`。

**改动**：

- `TouchEngine` 新增 `TouchStreamActive`（最近 500ms 是否有 0x21/0xD2）；
- `Feed` 在超过 500ms 没收到触摸报文时调用 `ResetTouchState()`，只清两指距离/
  三指计数，**不触发撤销**；避免开关关掉时手指还按着、没有“0 触点”收尾包，
  下次开开关拿旧状态补发缩放/撤销；
- 界面“触摸”摘要改为 `触控流 活跃/静默 · 环 … · 触点 …`，静默即没有 0x21 在进来；
- 文档旧结论“从未收到 0x21”作废：那是 v51 前 Wacom HID 路由驱动还在、MI_02
  被改写时的现象；v51 解绑后 0x21 正常。

## v53（2026-12-07）：触摸缩放改成“相对本次手势基准”，并加反转开关

**用户报告**：两指缩放方向像反了，而且慢速捏合很不灵敏，要捏很大幅度才动一档。

**改动**：

- 旧逻辑是“相邻两帧距离变化超过 15% 才发一档，回到 ±7% 内重新武装”；慢速捏合每帧只变
  1%–2%，永远攒不到 15%，所以实际要捏很大幅度。v53 改为**相对本次手势的基准距离**：
  从落指时的距离算起，累计变化达到 6% 就发一档，发完把基准推进到当前距离，并有 90ms 冷却。
  这样慢速、连续捏合都能持续触发，不会因为单帧变化小就卡死。
- 新增 `FeelConfig.TouchZoomInvert`，输入页加“反转缩放方向（张开=缩小）”开关，默认关闭；
  用户实测确认默认方向就是“张开=放大”，这个开关只作为偏好保留。
- 缩放/旋转仍然只在**恰好两个触点**时计算；三指以上用于撤销，不参与缩放。

## v54（2026-12-07）：触摸触点数组每包清零，修单指被当成两指

**用户报告**：v53 部署后，单指放在板上也会触发缩放。

**根因**：`IntuosV2TouchReport` 复用了上一包的 `prevTouches` 数组。手指抬起时，本包如果
没有带某根手指的 ID，旧 `TouchPoint` 对象仍留在数组里；下一包只有一根手指，但
`TouchEngine` 仍能从数组里数出两个非空点，于是把单指当成两指做缩放。

**改动**：

- `IntuosV2TouchReport` 每包新建 `TouchPoint[MAX_POINTS]`，不再复用上一包数组；
  解析到几个触点就只填几个，其余保持 `null`。
- 用户实测确认“两指张开=放大”，方向正确。

## v55（2026-12-07）：单指移动光标 + 轻点左键

**用户报告**：触摸“偶尔能用，大部分时候无效”，并且不支持单指移动，像鼠标那样。

**改动**：

- `TouchEngine` 新增 `TouchMove` / `TouchClick` 回调；`points.Count == 1` 时不再直接
  return，而是把 0x21 的触摸坐标交给 `SlimHost.MoveTouchPointer`。
- `SlimHost.MoveTouchPointer` 用与笔完全相同的链路换算：先按 `Touch.MaxX/MaxY`
  （PTH-660 为 8959/5919）换到 digitizer 原始量程，再套 `WintabOutputMode.TransformationMatrix`
  变换到屏幕像素，最后 `WindowsPointer.SetPosition + Flush`。所以触摸和笔的区域、旋转、
  多屏映射一致。
- 单指轻点（按下到抬起 ≤250ms、位移 ≤30 个触摸单位）发一次左键按下/抬起；二指手势
  开始后抑制单指点击，捏合结束剩下一根手指不会误点。笔在 250ms 内有过报文时也不接管
  单指，避免笔/手掌仲裁空窗把光标带走。
- 多触点：取距离最远的两个做缩放/旋转，三指以上抬手撤销；v56 再加手掌面积过滤。
- 这一版刚部署，单指移动和轻点仍需现场实测；缩放“偶尔无效”如果仍复现，下一步要抓
  0x21 的触点数量直方图（当前日志只统计 `lastKind`，不记录每包点数）。

## v56（2026-12-07）：手掌面积过滤 + 触摸报文不再进笔管线

**用户报告**：v55 下单指上滑会放大、下滑会缩小；触摸硬件本身支持 5 指。

**根因**：

- `0x21` 的每个触点 8 字节里，最后 2 字节是接触面积（宽/高）。现场 PTH-660
  单指手势经常同时报一个手掌点：面积 `0x1215–0x1417`（约 4600–5100），而手指点是
  `0x0202–0x0402`（约 500–1000）。旧 `TouchEngine` 见两个点就当两指，手掌+单指也被
  当成捏合，所以单指上滑会缩放。
- `WintabOutputMode.Read` 把 `0x21` 也送进笔的 `base.Read`；`WintabPointer` 在没有
  笔位置时 `Flush`，现场每次 `0x21` 都抛 `IndexOutOfRangeException`，读取线程反复
  重绑。用户看到的“偶尔能用、大部分无效”有一半是这个异常造成的。

**改动**：

- `TouchPoint` 新增 `Size`；`IntuosV2TouchReport` 解析每个触点的最后 2 字节。
- `TouchEngine` 过滤 `Size > 2000` 的触点（手掌），保留手指；单指只剩一个点，走
  `TouchMove` 移动光标，不再触发缩放。
- `WintabOutputMode.Read` 对 `ITouchReport` 直接 return：`0x21/0xD2` 只由
  `TouchEngine` 处理，不再进 `base.Read` / `WintabPointer.Flush`，避免异常和重绑。
- 多指缩放取距离最远的两个手指点；三指以上仍可用于撤销，但任何缩放/旋转发生后
  本次手势不再发撤销，避免“手掌+两指捏合”结束误触 Ctrl+Z。
- 触摸硬件支持 5 指；`0x21` 五个触点都能解析，当前手势只用最远两点，额外手指不会
  再把整次捏合打断。

**待现场确认**：手掌阈值 2000 是按这台 PTH-660 的实测面积定的；如果用户手掌面积
落在 2000 以下，或手指按压面积超过 2000，需要按实际日志再调。

## v57（2026-12-07）：单指增加鼠标式相对移动，默认不再卡屏幕边缘

**用户报告**：单指移动有点对点/鼠标式两种状态；当前绝对映射很容易卡在屏幕右边。

**改动**：

- `FeelConfig.TouchMouseMode` 默认 `true`：单指按**相对移动**处理，触摸坐标增量先按
  `Touch.MaxX/MaxY → Digitizer.MaxX/MaxY` 换算，再用 `Vector2.TransformNormal` 套
  `TransformationMatrix`，叠加 `GetCursorPos` 读到的当前光标位置；手指到触摸区边缘不会
  再把光标永久钉在屏幕右/下边缘，抬指重按即可继续。
- 「输入」页加“单指鼠标式移动（关=点对点）”开关；关掉后回到 v55 的绝对映射
  `TouchMove`，点对点直接落到触摸位置。
- `TouchEngine` 在单指分支按 `TouchMouseMode` 二选一：相对模式发 `TouchMoveRelative`
  增量，绝对模式发 `TouchMove` 坐标；轻点左键逻辑不变。
## v58（2026-12-07）：Wintab 读取异常堆栈留证

**用户报告**：触摸时驱动读取线程仍可能反复重绑，需要确认异常来源。

**改动**：

- `WintabOutputMode.Read` 的 `base.Read` 外包 try/catch，把完整 `ex.ToString()` 写入
  `%LOCALAPPDATA%\OTDWintab\wintab-read-error.log` 后重抛；用于区分异常来自
  `WintabPointer`、`PenButtonPipeline` 还是其他笔管线，而不是只看到 `IndexOutOfRangeException`。
- 本版未改触摸手势逻辑，只加诊断。

## v59（2026-12-07）：单指相对移动加死区和单包限速

**用户报告**：单指定位非常不稳定，怀疑板子硬件或驱动读取。

**现场取证**：直接抓 `MI_02` 的 `0x21` 原始报文 30 秒，2997 包全是单触点：
ID5、面积恒定 5143、y 恒定 1910，x 绝大多数为 5126，少数 5127–5135；相邻包
平均位移 2.02 个触摸单位，最大 29。说明板子/固件的原始点本身只有 1–3 单位抖动，
不是 OTD 解析错位；但 v57 的相对模式把每个微小 delta 都累加进光标，静止时也会
持续漂移。

**改动**：

- `TouchEngine` 增加 `TouchMoveReset`：单指开始、结束以及触摸空闲重置时清空
  相对累计，避免上一次手势的残量带到下一次。
- `SlimHost.MoveTouchPointerRelative` 先累计原始增量，小于 8 个触摸单位不动；
  超过 16 单位时单包只走 16，余量留到下一包。8 单位约 0.2mm（PTH-660 触摸区
  224mm / 8959 单位），能滤掉静止抖动而不影响正常滑动。
- 保留“单指鼠标式移动（关=点对点）”开关；需要绝对定位时仍可切回点对点模式。
## v60（2026-12-07）：降低单指死区，双指手势增加确认

**用户报告**：v59 光标不飘了，但不灵敏；单指画圈会触发缩放。

**改动**：

- `SlimHost` 相对移动死区由 8 个触摸单位降到 4，保留单包 16 单位限速；
  4 单位约 0.1mm，静止抖动主要落在 2 单位以内，仍能压住。
- `TouchEngine` 手掌阈值由 2000 降到 1200（现场手指 500–1100，手掌 4500–5200）。
- 双指手势不再一出现第二点就缩放：要求两指同时存在至少 120ms，并且两指各自
  离开起始点至少 8 个触摸单位，才允许缩放/旋转；单指画圈时短暂蹭出的手掌点
  不会触发。
- 多点报文（n≥2）每 100ms 写一条 `触摸多点 n=... id/size/x/y` 调试日志，方便
  再出现误缩放时直接看是几个触点、哪个是手掌。
## v61（2026-12-07）：剔除“手掌边缘 + 手指”组成的假双指

**现场日志**：单指画圈时 `0x21` 经常报两个触点，例如
`size=1026 + size=514`、`size=1028 + size=258`、`size=770 + size=514`；
两个面积一大一小，实际是手掌边缘和手指，不是两指捏合。

**改动**：

- 硬手掌阈值保持 1200；在其上再加一条边缘规则：只有两个触点、且
  大的 `Size > 900`、小的 `Size < 700` 时，丢掉大的那个，按单指处理。
- 真正的两指捏合两个面积通常接近（514/770、1028/1028、772/771），
  不会被这条规则拆掉；保留 v60 的 120ms + 两指各自移动 8 单位确认。
- 多点日志继续保留，若仍有误缩放，可以直接看 `n=2` 的 id/size/x/y。
## v62（2026-12-07）：远距离双点按手掌+手指处理，三指不再缩放

**现场日志**：v61 仍有 `size=1026/1032`、`size=770/1032` 这类双点，且两点相距
6000+ 触摸单位（150mm 以上），不可能是同一只手的双指捏合。

**改动**：

- 两个触点相距超过 1800 单位（约 45mm）时，按“手掌+手指”处理：优先丢掉面积
  更大的；面积接近时丢掉这一包位移更小的。剩下的单指继续走光标，不再等所有
  触点离开才恢复。
- 三指及以上只保留撤销手势，不再拿最远两点做缩放/旋转，避免手掌加两根手指
  被当成捏合。
- 多点日志继续保留。

## v63/v64（2026-12-07）：Wintab 读取异常的全包堆栈留证

**现场**：启动后偶尔在第一条 `0x10` 笔报文上抛 `IndexOutOfRangeException`，
核心 `DeviceReader` 只记 `Last report`，堆栈丢失；`wintab-read-error.log` 之前
没有生成。

**改动**：

- `WintabOutputMode.Read` 把整个 `Read` 包进 try/catch（不再只包 `base.Read`），
  异常完整 `ex.ToString()` 写 `%LOCALAPPDATA%\OTDWintab\wintab-read-error.log` 后重抛。
- 路径优先用 `LOCALAPPDATA` 环境变量，避免 `Environment.GetFolderPath` 在
  单文件进程里返回空路径导致日志写丢。
- 本版不改变笔/触摸行为，只补诊断；若异常仍复现，下一次日志会带完整堆栈。
## v65（2026-12-07）：单指相对模式加 1.6 倍指针增益

**用户反馈**：v64 比之前好，但单指仍然偏“不灵敏”，光标移动跟不上手指。

**改动**：

- `SlimHost.MoveTouchPointerRelative` 在完成触摸坐标→屏幕像素映射后乘
  `TouchMouseGain = 1.6`；死区仍是 4 个触摸单位，单包限速仍是 16 单位。
- 只放大已经超过死区的有效移动，不改变静止抖动过滤；快速滑动会更跟手。
- 如果觉得过快，可以下一步把这个增益做成「输入」页滑杆，按实际手感调。


## v66（2026-12-07）：触摸原始触点与核心读取异常诊断

**现场**：用户反馈单指在板子中间移动不对，但现有 `触摸多点` 只记录过滤后的
n>=2 触点，看不到中间是否有单指原始报点。

**改动**：

- `TouchEngine` 新增 `触摸原始` 日志：每 250ms 记录过滤前的全部触点（含 n=1、
  手掌大小），用于区分“中间没报点”和“报点被过滤”。
- `DeviceReader` 在最外层 catch 把完整异常堆栈写入
  `%LOCALAPPDATA%\OTDWintab\device-read-error.log`，定位板子断开的来源。

## v67（2026-12-07）：修复 TrackRate 直方图越界导致的板子断开

**现场**：`device-read-error.log` 堆栈指向 `DeviceReader.TrackRate()`，异常为
`IndexOutOfRangeException`；每约 15–20 秒出现一次，随后核心把设备标记为断开并
重新绑定。根因是直方图下标按 `us < 64_000 ? us / 250 : 65` 计算，实际数组只有
66 格，间隔超过 16.25ms 时下标可达 255，越界。

**改动**：

- 直方图上限改为 `us <= 16_000 ? us / 250 : 65`，与 66 格、0.25ms/格的设计一致。
- 保留原来的 3 秒 rate 日志；不再因待机心跳或大间隔把板子读线程打断。

## v68（2026-12-07）：手掌+手指同时上报时不再打断单指跟踪

**现场**：v67 修掉读线程断开后，用户反馈“连光标都乱跑”。`app-15600.log`
显示中间区域持续存在 `id=1 size≈4878` 的手掌点，同时有 `size≈770` 的手指；
`TouchEngine` 的 `falsePalmPair` 分支每包都调用 `ResetTouchState()`，把单指的
上一包位置清掉，手指恢复时重新起算，表现为中间不跟手、光标突然跳。

**改动**：

- 新增 `ResetGestureState()`：只清缩放/旋转/手势状态，不清 `_singleActive`、
  `_singlePrev` 和 `_lastPointPositions`。
- `falsePalmPair` 改为调用 `ResetGestureState()`，剩下的单指继续用上一包位置
  计算增量；手掌点仍在面积/距离规则里被剔除。

## 现场维护（2026-12-08）：脉冲任务每 5 分钟弹"无法找到脚本文件"

**现象**：12/07 起频繁弹 Windows Script Host 对话框 ——
`无法找到脚本文件 "D:\app\OpenTabletDriver\otd-watchdog-pulse.vbs"`。

**原因**：`\OTD Watchdog Pulse`（`wscript.exe D:\...\otd-watchdog-pulse.vbs`，每 5 分钟）
是 11/29 建的任务，但 12/07 换 v68 绿色版时整包替换了 D 盘目录，
`otd-watchdog-pulse.vbs` 与 `OtdWatchdog.exe` 都不在绿色版内容里，跟着一起消失。
wscript 找不到脚本就弹模态框，任务实例卡在 Running（结果 0x41301），
点掉后下一轮（+5 分钟）再弹一次。`\OTD Watchdog` 同样指向已不存在的 exe，
登录时静默失败（0xFFFFFFFF），`data\supervisor.log` 停在 12-07 15:49 之后。

**修复**：

- `tools\otd-watchdog-pulse.vbs` 重写：按脚本自身目录查 `OtdWatchdog.exe`；
  看护已在跑、或 OTD 已在跑就静默退出；exe 不在也静默退出 —— 任何情况都不再弹对话框。
- 新增 `tools\install-watchdog.ps1`：换绿色版后跑一次，把看护 exe + 脉冲脚本装回运行目录（普通权限即可）。
- `tools\deploy-v50.ps1`：建脉冲任务前先把 vbs 复制进 `$appDir`（过去只建任务、不装脚本，是这次弹窗的源头）。
- `tools\deploy-v44-watchdog.ps1`、`tools\deploy-run.ps1`：目标 exe 比 v44 源新时拒绝覆盖（`\OTD Startup Cleanup` 登录任务还在调用 v44 脚本，之前只是权限不够才没把 v68 降级）。
- 三个任务的 XML 备份在 `tools\task-backup-20261208\`。

**验证**：11:20 手动 `schtasks /Run` 两个任务 —— 脉冲 `LastTaskResult=0`、无 wscript 残留；
看护正常启动，识别到已有实例 pid=4140 后按设计退出。

**遗留**：任务本身没有删除（改/删计划任务需要管理员）。`\OTD Startup Cleanup` 靠上面的降级防护兜住；
如果确认不再需要看护，可在管理员终端里删掉 `\OTD Watchdog`、`\OTD Watchdog Pulse`、`\OTD Startup Cleanup`。

## v69（2026-12-10）：平滑滚动结尾"突然停 / 缺一块"

**现场**：滚动停下时尾部没有减速过程，像被切掉一截；连续滚得越快越明显。

**原因**（`SmoothScroll.RenderFrame` 两处叠加）：

1. 兜底判据写的是 `now - _gestureStart > 1.2`，基准是**第一格**而不是最后一次输入。
   连续滚动超过 1.2 秒必然触发：把 `intended - sent` 的全部差额合成**一条**滚轮消息
   一次补发，随后 `ResetMotion()` 把速度清零。按现场配置（360ms / 0.8）模拟 25 格/秒：
   1.2 秒处单条补发 **1455 单位 ≈ 12 格**。这一条要么被应用按单条消息上限截掉（"缺一块"），
   要么整段瞬间跳完（"突然停"），本来该滑完的那一截就此消失。
2. 收尾对齐用 `_sentY`（不含本帧要发的 `vertical`）算差额，本帧的量随后又加了一遍，
   等于每次收尾都多补一份当帧位移。

**改动**：

- 新增落地判据 `Axis.Landed`：剩余位移 ≤1 单位且 |速度| ≤48 单位/秒即收尾。
  1 单位是滚轮能表达的最小刻度，最后一步不超过 1~2 单位（22px/格下 0.4px 以内）。
- 兜底改为"最后一次输入后 2.0 秒"，连续滚几秒也不会从中间截断；只在弹簧真的不收敛时兜住。
- 收尾对齐改为 `intended - (_sentY + vertical)`，合计位移精确等于目标值，不再多补。
- 删掉只用于该兜底的 `_gestureStart`。

**验证**（按补丁逐行镜像的数值模拟；单格 / 3 格 / 25 格每秒 / 60 格每秒 / 反向）：

- 合计位移与目标值完全一致（`sent == round(intended)`），以前会多出当帧那一份；
- 最大单帧步长等于当时的真实速度（60 格/秒时 94 单位），不再出现上千单位的补发；
- 末尾一步 ≤2 单位，没有"停一下再踢一脚"。

**发布**：`dist-v69-smooth\OpenTabletDriver.Slim.exe`（47,002,536 字节），
部署脚本 `tools\deploy-v69-smooth.ps1`（自动提权、旧 exe 备份、起不来自动回滚）。
