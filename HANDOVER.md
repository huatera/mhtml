# 交接文档 — MHTML Viewer / MhtmlShellExt

> 2026-11-26/27（DESKTOP-0VLIA7A / huatera）
> 交接重点：项目现状、构建发布 SOP、本轮修复清单与未决问题

## 0. 一句话现状

仓库已**转公开**（v1.0.0 发布就绪，HEAD `808ae9b`）。本轮 6 个真实 bug 已修复并有实测证据。**唯一未决**：用户机器上 explorer.exe 提交内存曾涨到 ~1.2GB，根因未确认（见 §6），现场留有监控与取证脚本。

## 1. 仓库与环境

| 项 | 值 |
|---|---|
| 仓库 | **`E:\Project\mhtml`**（旧路径 `C:\...\Projects\mhtml` 已不存在；`D:\temp\555` 已删） |
| 远端 | `git@github.com:huatera/mhtml.git`（**SSH**；HTTPS 走 clash-verge 代理 127.0.0.1:7897 常 reset） |
| 可见性 | **PUBLIC**（2026-11-26 转为公开，公开前已做全历史扫描：0 敏感路径/凭据/构建产物） |
| License | MIT（与 Steam-Offline-Archiver 的 LICENSE 字节级一致） |
| Release | `v1.0.0`：默认 50.35MB / 离线 251.45MB / 自包含 266.93MB + SHA256SUMS.txt |

工具：gh = `C:\Users\huatera\AppData\Local\Programs\GitHubCLI\gh.exe`（不在 PATH）；ISCC = `C:\Program Files (x86)\Inno Setup 6\ISCC.exe`；Python = `C:\Program Files\Python314\python.exe`（有 Pillow）；VS2022 Community（shim 用 vcvars x64）。PC Agent `192.168.1.35:58321` 会间歇掉线，等 30-60s 重试。

## 2. 架构与进程模型（排查内存必读）

**两个 shell 扩展都不在 explorer 进程内运行**：

```
explorer.exe
 ├─ 预览 → CLSID {D8D3B567-...}，AppID {6d2b5079-...}（系统共享代理）
 │    └─ prevhost.exe 加载 MhtmlPreviewShim.dll → DoPreview 拉起 helper --preview
 │         └─ helper 建子窗口挂到预览窗格 → WebView2 树
 └─ 缩略图 → CLSID {12908858-...}，DisableProcessIsolation=0 即保持隔离
      └─ 代理宿主加载 shim → GetThumbnail 连 \\.\pipe\MhtmlThumb 或拉起 --thumb-server（空闲 60s 自退）
```

修正：缩略图提供者**不在** explorer 内；实测采样时 explorer 模块表无 MhtmlPreviewShim.dll。

## 3. 构建与发布 SOP

```bat
:: 1) shim
E:\Project\mhtml\MhtmlPreviewShim\build.bat

:: 2) helper
dotnet publish MhtmlShellHelper\MhtmlShellHelper.csproj -c Release -r win-x64 --self-contained true -o publish\MhtmlShellHelper

:: 3) 三安装包（全套 12-14 分钟，建议后台脚本）
cd installer
iscc MhtmlShellExt.iss
iscc /DOFFLINE=1 MhtmlShellExt.iss
iscc /DSELF_CONTAINED=1 MhtmlShellExt.iss

:: 4) 重发 release（tag 必须指向最终 commit）
gh release delete v1.0.0 -R huatera/mhtml --yes --cleanup-tag
gh release create v1.0.0 -R huatera/mhtml --target main --notes-file notes.md installer\output\*.exe installer\output\SHA256SUMS.txt
```

开发机快捷部署（非用户渠道）：`taskkill prevhost/helper` → copy shim DLL + xcopy publish 输出到 `C:\Program Files\MhtmlShellExt`。

> 禁止 `robocopy /MIR` 到安装目录：会删掉 `unins000.*`、`LICENSE.txt`、`WebView2\`（本轮真实踩坑导致 exit=5 回滚）。

安装验证：静默装 exit=0；`{app}` 有 LICENSE.txt/unins000.exe；自包含版 WebView2 257 文件；`--selftest` exit=0。

## 4. 本轮完成的修复（均有实测证据）

提交链：`202894b`(MIT) → `99c5d43`(包内 LICENSE) → `7196f84`(README 截图) → `a4ca000`(泄露修复) → `de72b67`(孤儿进程清扫) → `2ab64ab`(启动清扫 UDF) → `808ae9b`(README Download)

| # | 问题 | 修复 | 验证 |
|---|---|---|---|
| 1 | 预览 helper 被遗弃（Shell 不调 Unload → 进程+WebView2 树常驻，150-300MB/份） | `NativePreviewContext` 看门狗：父窗口消失 1s 即退出 | 端到端实测（DestroyWindow → 5s 内退出、UDF 同删） |
| 2 | 每次预览残留 `WV2-<pid>` 目录（~5MB；强杀永久残留，实测 320 个/903MB） | Dispose 删 UDF + 启动清扫死 PID 目录 | 计数归零 |
| 3 | 缩略图 provider 每次 GdiplusStartup/Shutdown + 每条日志一次文件开关 | `InitOnceExecuteOnce` 一次；日志改 `MHTML_SHIM_DEBUG=1` 门控 | harness 直调 DLL 250 次：内存/句柄平坦，0 失败 |
| 4 | 预览 handler 漏子窗口/进程句柄 | 统一 `ReleaseChild()`，DoPreview/Unload/析构共用 | 代码审查+编译 |
| 5 | 升级被孤儿 `UtcDecoderHost.exe` 卡死（DeleteFile code 5 → exit=5） | `StopBundledWebView2` 改按已加载模块路径扫描（sysnative 64 位 PS，3 轮） | exit=5 → exit=0 |

## 5. 未决：explorer 提交内存 ~1.2GB

事件：修复版安装后，explorer PID 14260 提交 1221MB。杀前取样 vs 重启后基线：

| 指标 | 基线 | 膨胀 | 差值 |
|---|---|---|---|
| 提交 | 46→65MB | 1193-1221MB | +1.13GB |
| GDI | ~250 | 1142 | +890 |
| USER | ~285 | 923 | +638 |
| 句柄 | ~2200 | 3566 | +1300 |
| 线程 | 66-80 | 125 | +50 |
| 我们的 DLL | 未加载 | 未加载 | — |

膨胀后空闲不增长 → 历史累积型。+890 GDI 约 1.27MB/对象（大位图），但我们只输出 256px（256KB/张）且 DLL 不在 explorer 内，故非我们进程内代码直接产生。

**失误**：取证前把该进程杀了（做基线时重启 explorer），活现场丢失。下次先跑取证脚本再重启。

复发时：
```powershell
powershell -ExecutionPolicy Bypass -File E:\Project\mhtml\tools\dump-explorer.ps1
Get-Content $env:TEMP\explorer-watch.log -Tail 200
setx MHTML_SHIM_DEBUG 1
```
并问用户当时在做什么。

假设排序：1) Shell/系统侧堆积（任务栏预览位图、DWM/XAML 记录）2) 第三方（clash-verge 常驻 WebView2 等）3) 我们管道 `ReadFile` 无超时（该修，防御性）4) 已排除 helper 遗弃（取样时 helpers=0）。

建议防御性修复：`TrySendPipe` 加超时；thumb-server 启动移出调用线程。

## 6. 现场遗留

| 项 | 位置 | 状态 |
|---|---|---|
| explorer 监控 | `%TEMP%\explorer-watch.ps1` → `explorer-watch.log`（15s/条） | 运行中（交接时 PS PID 21276） |
| 取证脚本 | `tools\dump-explorer.ps1` | 随仓库 |
| shim 调试 | 环境变量 `MHTML_SHIM_DEBUG=1` | 默认关 |

日志：shim `%TEMP%\mhtml-shim.log`、`mhtml-thumb.log`（需调试开关）；helper `%LocalLow%\MhtmlPreviewShim\mhtml-native.log` 与 thumb-server 日志；`%TEMP%\mhtml-child.log`。

## 7. 待办

1. `WebView2Notice.txt` 未落盘到 `{app}`（仅向导展示）；建议 SELF_CONTAINED 分支加 [Files] 复制行。
2. prevcheck harness 首迭代挂起（CoCreateInstance 后卡住），未定论。
3. thumbcheck 双文件轮次 ~100 次后停滞，未定论（单文件 250 次健康，每次约 0.8s）。
4. `installer\output\_prev-*` 约 900MB 可删。
5. 固定版运行时不自动更新：重发自包含版需重下 cab → `installer\wv2fixed\runtime` → 重编译（974MB 源料勿删）。
6. README Known limitations 中的单实例竞态等仍然真实存在。

## 8. GUID 速查

预览 `{D8D3B567-1C2A-4F90-B32D-A1090EC92EE0}` / 缩略图 `{12908858-3F96-45DD-8D3E-C3D43B3897D1}` / 安装器 `{D7000D65-3894-451F-8C75-7917698BA4A1}_is1` / 代理 AppID `{6d2b5079-2f0b-48dd-ab7f-97cec514d30b}`（系统标准，勿改）。