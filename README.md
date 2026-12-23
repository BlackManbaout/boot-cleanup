# BootCleanup

开机后自动起一堆「应用商店、托盘、游戏中心、音效面板、智能助手、PDF 后台」，是 Windows 机器越用越慢的常见原因：它们常年挂在托盘，占内存、抢磁盘、拖累开机后的响应。

**BootCleanup** 是一个 18 KB 的单文件小工具：只在**开机登录后**把这类厂商常驻程序关掉，并保证「关得掉、也关不坏机器」。

---

## 为什么说「不损伤电脑」

结束进程是纯软件层操作，碰不到温度、电压、写入量这些硬件指标。风险只在于「关错了对象」，所以工具对每个进程动手前都要过四道闸门：

| 闸门 | 判断方式 | 命中后的行为 |
| --- | --- | --- |
| 系统关键进程 | `NtQueryInformationProcess(ProcessBreakOnTermination)` 返回非 0 | 永不结束 |
| 保护名单 | 内置 `explorer / dwm / csrss / winlogon / lsass / svchost / audiodg / 安全中心 / 输入法` 等 | 永不结束 |
| 正在使用 | 该进程有**可见且有标题的主窗口** | 放过 |
| 有弹窗 | 挂着标准「是否保存」对话框（`#32770`、可见、有 owner） | 放过 |

另外：

- 只处理**当前用户会话**（Session 0 的服务进程一律跳过），不需要管理员权限；
- 保护名单写进 `never_kill` 也会被过滤，配置改错也不会碰系统组件；
- 强杀前会**再体检一次**，缓冲期间刚冒出窗口或保存框的进程会被放行；
- 结束时核对 `explorer`、`dwm` 是否还在，并对比进程数量与可用内存，异常会写进日志。

## 它做了什么

1. **一次快照**枚举全部进程，按白名单匹配（10–20 ms）。
2. **逐项体检**：内存占用、是否有可见窗口、是否有弹窗、是否系统关键进程。
3. **礼貌关闭**：对主窗口 `PostMessage(WM_CLOSE)`，不阻塞。
4. **缓冲等待**：默认最多 2000 ms，目标全退出就立即收工。
5. **安全强杀**：仍存活且二次体检通过的，用 `taskkill /F /T` 连同子进程一起结束。
6. **结果核对**：进程数、可用内存、外壳进程状态，全部写日志。

实测（本机，34 个候选进程）：枚举 12 ms；带窗口的进程会被判为「正在使用」而放过；无窗口的托盘进程礼貌关闭约 100–300 ms。

## 默认清理清单

| 进程 | 是什么 | 关掉的影响 |
| --- | --- | --- |
| `LenovoAppStore` | 联想应用商店 | 无（下次打开商店会自启） |
| `LenovoTray` / `LenovoInternetSoftwareFramework` | 联想托盘与推送框架 | 托盘图标消失，不影响功能 |
| `GameViewer` | 联想游戏中心 | 无 |
| `Nahimic3` / `nahimicNotifSys` | Nahimic 音效面板 | 音效设置界面消失，驱动仍正常工作 |
| `SOGOUSmartAssistant` | 搜狗智能助手 | 无 |
| `fastpdf` | 极速 PDF 后台 | 打开 PDF 时按需启动 |
| `哔哩哔哩` | B 站桌面端托盘 | 下次手动打开即可 |

想顺便关掉壁纸、桌面挂件、加速器、豆包，用 `--add=wallpaper32`、`--add=Rainmeter`、`--add=Steam++`、`--add=Doubao` 自己加，或用 `--report` 先看看它们占多少内存再决定。

## 用法

```
BootCleanup.exe               清理一次：体检 → 礼貌关闭 → 缓冲 → 安全强杀
BootCleanup.exe --report      只体检，列出候选进程、内存、判定（不动手）
BootCleanup.exe --no-kill     只礼貌关闭，绝不强杀
BootCleanup.exe --add=名称    把进程名追加到 config.json 的 extra_targets
BootCleanup.exe --quiet       不打印表格，只写日志（计划任务用这个）
BootCleanup.exe --verbose     打印配置文件路径等调试信息
BootCleanup.exe --help        帮助
```

## 配置

`config.json` 放在 exe 同目录（便携），没找到就用 `%LOCALAPPDATA%\BootCleanup\config.json`。

```json
{
  "grace_ms": 2000,
  "skip_visible_windows": true,
  "skip_dialogs": true,
  "targets": ["LenovoAppStore", "..."],
  "extra_targets": [],
  "never_kill": []
}
```

- `grace_ms`：礼貌关闭后等待上限（200–10000 ms）。
- `skip_visible_windows`：有可见主窗口就放过（默认 `true`，建议保持）。
- `skip_dialogs`：有保存/确认弹窗就放过（默认 `true`）。
- `targets`：完整替换白名单；`extra_targets`：追加；`never_kill`：在保护名单上追加。

## 开机自动执行

以管理员身份运行 `install-task.cmd`，注册计划任务 `BootCleanup`：

- 触发：用户登录后，**延迟 90 秒**（等桌面、驱动、输入法都加载完，避免误伤刚启动的程序）；
- 执行：exe 本体 + `--quiet`；
- 超时上限：30 秒；失败不影响登录。

卸载：`uninstall-task.cmd`（或 `schtasks /delete /tn BootCleanup /f`）。

## 日志

`%LOCALAPPDATA%\BootCleanup\boot-cleanup.log`，超过 1 MB 滚动为 `.log.1`。每次运行记录候选、判定、关闭耗时、强杀结果、进程数与内存变化。

## 自己编译

```
build.cmd
```

产物在 `dist\BootCleanup.exe`，只依赖 .NET Framework 4.x 自带的 `csc.exe`。

## 说明与局限

- 白名单是保守的：宁可不关，也不错关。想更激进就把进程名加进 `extra_targets`。
- 有的进程带**自我保护**（例如实测 LenovoTray：连管理员都返回「拒绝访问」）。工具会如实记录 `Cannot kill … -> 拒绝访问` 并列为残留，不会谎报已关闭；这类只能去启动项或软件自身设置里禁用。
- 只处理启动时能匹配到的**已有进程**，不会禁用自启动项；需要连自启动一起关，用「任务管理器 → 启动」或 Autoruns 更合适。
- 有的程序被关后会被守护进程立刻拉起来（如部分商店的守护服务），这不是工具失效，而是它本身有看门狗；这种建议直接在启动项里禁用。

## License

MIT
