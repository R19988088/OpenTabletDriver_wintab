# 特权助手（OtdHelper）— 彻底不再弹 UAC

> 2026-11-26。起因：程序改成要管理员之后，每次启动都弹 UAC；而 UAC 窗口跑在**安全桌面**上，
> OTD 注入的虚拟指针过不去，Wacom 服务又是禁用状态（笔在系统层面不是指针设备），
> 结果就是那个「是」根本点不了 —— 只能靠键盘或另找一只鼠标。

## 一、两层改动

1. **主程序改成 `asInvoker`**（`src/OpenTabletDriver.Slim/app.manifest`）。
   双击、开机自启都不再要求提权，日常零 UAC。
2. **特权操作搬进一个 LocalSystem 服务**（`src/OtdHelper`）。主程序用普通权限跑，
   需要特权时通过命名管道 `\\.\pipe\otd-helper` 请求，服务替它做。

只装一次（这一次要 UAC），之后**任何场景都不再弹**。

## 二、为什么不整体服务化

服务在 session 0，没有交互桌面，下面三件事做不了（也是"只搬特权操作"的原因）：

| 东西 | 位置 | 为什么不能进服务 |
|---|---|---|
| `SendInput` 指针注入 | `WindowsPointer.cs` | session 0 的 `SendInput` 落在 session 0 自己的桌面，用户会话收不到 |
| 低级钩子 | `HotkeyEngine.cs`（`WH_KEYBOARD_LL`/`WH_MOUSE_LL`） | 要交互桌面 + 消息循环，服务挂不到用户会话 |
| 共享内存 | `shim/src/lib.rs` 的 `Local\OpenTabletDriverWintab` | `Local\` 按会话隔离；producer 进服务后用户会话里的 shim 会静默判定"没有板子" |

所以服务只做"必须 SYSTEM 才能做"的三件事，输入链路一行不动，延迟零影响。

## 三、服务端的四个操作

| op | 做什么 |
|---|---|
| `ping` | 连通性 + 版本 |
| `wintab-install` | 把 `<appDir>\WintabNative\Wintab32.dll` 复制进 `System32`（被加载时先改名 `.old` 再写） |
| `wacom-takeover` | 杀 Wacom 用户态进程 → 记原始 Start → `sc config disabled` + `sc stop` → 三轮补杀 → 换 shim → 回读确认（输出标记和以前的 PowerShell 脚本一致：`DONE OK` / `DLL OURS`） |
| `wacom-restore` | 按 `data\wacom-state.ini` 写回 Start 并启服务 → 还原接管前留底的 DLL |
| `kill-others` | 结束除调用方以外的 `OpenTabletDriver.Slim` 进程（以前的提权实例普通权限杀不掉） |

原来那两段 PowerShell 脚本保留着，**只在助手连不上时**才回退使用（那时会弹 UAC）。

## 四、安全边界

- 管道 DACL 手写为 `D:(A;;GA;;;SY)(A;;GA;;;BA)(A;;GA;;;IU)`：SYSTEM、管理员、交互登录用户。
- **不接受调用方给任意文件路径**：`wintab-install` 的源文件一律从 `appDir\WintabNative` 推导，
  目标写死 `System32`，服务名写死 `WTabletServicePro`。`appDir` 必须是存在的绝对路径。
- 每个请求都落一行到 `C:\ProgramData\OTD\helper.log`（超过 2MB 轮转成 `helper.log.1`）。
- 没有"执行任意脚本/任意命令"的通道 —— 这是刻意不做通用执行器的原因。

## 五、安装 / 卸载 / 状态

```powershell
.\helper\OtdHelper.exe --install     # 装服务 + 启动（要一次 UAC）
.\helper\OtdHelper.exe --uninstall   # 停服务 + 删服务
.\helper\OtdHelper.exe --status      # 查状态（不需要管理员）
.\helper\OtdHelper.exe --console     # 前台跑管道，调试用；非 SYSTEM 下特权操作会失败
```

界面里「附加」页有一个开关「特权助手（免 UAC 执行特权操作）」，打开就等于跑 `--install`。
**装服务这一次的 UAC 请用键盘过**：`Tab` 选到「是」再回车，或 `Alt+Y`；也可以插一只真鼠标点。

主程序侧的诊断命令（不占设备、不提权）：

```powershell
OpenTabletDriver.Slim.exe --helper-status
# 输出到 data\helper-status.txt：助手在不在、解析到的 exe 路径
```

## 六、验证记录（2026-11-26）

测过的：

- 管道协议：`ping` 正常返回 `{"ok":true,...}`；`--console` 前台模式下客户端能连上（DACL 生效，普通用户可连）。
- 拒绝路径：非 SYSTEM 下 `wintab-install` 返回错误而不是崩；`appDir` 非法时直接拒绝。
- 主程序侧（trimming + 单文件发布）：`--helper-status` 能识别到 `helper\OtdHelper.exe` 并成功 ping。
- manifest：发布出来的 exe 里是 `asInvoker`（`requireAdministrator` 已消失）。

**没测的**（这台机器上装服务本身就要管理员，没法静默做）：

- `--install` 真正创建服务、SCM 拉起、`SetServiceStatus` 那套状态机；
- SYSTEM 身份下三条特权操作的实际效果（`wintab-install` / `wacom-takeover` / `wacom-restore`）；
- 服务随机器重启自动启动。

装上之后建议按这个顺序验证一遍：

1. `.\helper\OtdHelper.exe --status` → `RUNNING`
2. `OpenTabletDriver.Slim.exe --helper-status` → "助手：在"
3. 界面「附加」页 → Wacom 那排状态行正常刷新；点「接管 Wacom」应**不弹 UAC**直接跑完
4. `C:\ProgramData\OTD\helper.log` 里能看到 `req=...` / `resp=...`

## 七、落机结果（2026-11-26 10:16，现场机）

部署到 `D:\app\OpenTabletDriver`，旧版留成 `OpenTabletDriver.Slim.v44.exe.bak`。

| 检查项 | 结果 |
|---|---|
| 主程序 exe | 45,448,992 字节；manifest `asInvoker`（`requireAdministrator` 已消失） |
| 服务 | `OtdPrivilegedHelper`，`SERVICE_START_NAME: LocalSystem`，`START_TYPE: AUTO_START`，`state=RUNNING` |
| SYSTEM 侧特权操作 | 直接发 `wintab-install` → `{"ok":true,"detail":"DLL OURS"}` |
| 主程序侧 | `OpenTabletDriver.Slim.exe --helper-status` → "助手：在（ok）"，解析到 `helper\OtdHelper.exe` |
| 进程权限 | 主程序与看护 `elevated=False`（TokenElevation 查询） |
| 计划任务 | `\OTD Watchdog`、`\OTD Watchdog Pulse` 从 `HighestAvailable` 改成 `LeastPrivilege` |
| 运行状态 | `hotkeys.log` 持续滚轮事件、`rate-/pen-/wintab-` 日志在长 |

为什么要把两个计划任务降权：它们原来用 `HighestAvailable` 拉起看护、看护再拉 OTD，
于是 OTD 是提权进程。提权进程普通权限杀不掉 —— 手动双击新实例时会变成两份抢数位板。
降权之后手动实例和看护实例都是普通权限，互相能收掉；特权操作全部走服务。

### 两个踩过的坑（记下来免得再犯）

1. **同名管道多实例**。本次排查时机器上残留了两个用户态的 `OtdHelper.exe --console`（9:53、10:00 启动），
   它们也在监听 `\\.\pipe\otd-helper`，客户端连到了非 SYSTEM 那一份，
   `wintab-install` 报 `Access to the path 'C:\WINDOWS\system32\Wintab32.dll' is denied`。
   把残留进程清掉后同一请求立刻 `ok=true`。所以：**别在服务运行时开 `--console`**；
   服务侧建第一个实例带 `FILE_FLAG_FIRST_PIPE_INSTANCE`，正常顺序（服务先起）不会出现这种共存。
2. **cmd 提权的引号**。`Start-Process -ArgumentList '/c', 'E:\000 app\...\x.cmd'` 会因为路径带空格被二次引用，
   cmd 收到的是没引号的 `E:\000 app\...`，直接报 "'E:\000' 不是内部或外部命令"。
   脚本放到无空格的路径（如 `C:\ProgramData\OTD\`）再提权执行即可。

## 八、已知限制

- 服务 `binPath` 指向安装时的那个 `helper\OtdHelper.exe`：**整个目录被移动或删除**后要重新 `--install`。
- 助手没装 / 被杀软拦 / 管道不通时，主程序会**回退到原来的 `runas` 路径**，那一步仍会弹 UAC。
- 「附加」页的「最高权限开机启动」（计划任务 `HighestAvailable`）是老路线：用了它 OTD 又会变提权进程，
  和助手这套是二选一，**现在推荐只用助手**。
- 「最高权限开机启动」和助手的区别：前者"整个程序以管理员跑"，后者"程序普通、特权外包"。
