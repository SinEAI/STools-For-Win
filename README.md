# STools

[![Latest Release](https://img.shields.io/github/v/release/SinEAI/STools-For-Win?label=Release&color=FFC72C)](https://github.com/SinEAI/STools-For-Win/releases/latest)
[![CI](https://github.com/SinEAI/STools-For-Win/actions/workflows/ci.yml/badge.svg)](https://github.com/SinEAI/STools-For-Win/actions/workflows/ci.yml)
![Platform](https://img.shields.io/badge/Windows-10%20%2F%2011%20x64-191919)
![License](https://img.shields.io/badge/License-Source--Available%20(Personal%20Free)-434343)

**SinE 原生 Windows 免费轻量效率工具箱与跨端互联套件** —— 将**快速启动与 NTFS 全盘文件秒搜、离线高精度 OCR 屏幕贴图翻译、DPAPI 加密剪贴板历史、外接显示器亮度与触控板三指拖动、本地二维码识别、局域网文件投送与无线键鼠共享、右键菜单与文件占用解锁**收敛到一个纯原生桌面应用中。

桌面端采用 **C# / .NET 10 NativeAOT + 纯 Win32 / Direct2D / DirectWrite / WIC 原生自绘宿主** 构建（零 Electron / WebView2 / WinUI / WPF / WinForms / 外部运行时依赖）；跨设备互联由独立的 **SLink-Core 加密内核（Wire v2，通信域 `com.sineai.stools`）** 通过 C99 ABI 驱动。

<p align="center">
  <img src="docs/images/home.png" alt="STools 主界面" width="820" />
</p>

<table>
  <tr>
    <td width="52%" align="center"><img src="docs/images/search.png" alt="搜索与启动" /></td>
    <td width="48%" align="center"><img src="docs/images/clipboard.png" alt="剪贴板历史" /></td>
  </tr>
</table>

---

## 核心特性与实测指标

| 维度 | 表现 |
| :--- | :--- |
| **极小体积与零依赖** | 标准安装包约 **11 MB**，编译为原生 x64 机器码，无需预装 .NET 运行时或 WebView2 |
| **极低后台占用** | 关闭窗口即销毁并释放界面显存，后台静默常驻约 **3–5 MB 内存**；各工具独立启停，未开启模块零钩子、零开销 |
| **本地优先与隐私可控** | 个人免费使用、源码公开可审计；支持一键**纯离线模式**、DPAPI 本机加密剪贴板与离线高精度 OCR |
| **云端直编与可验证更新** | 全部正式安装包均由 GitHub Actions 云端从本仓库公开源码直接编译发布并附带 SLSA 构建溯源证明；应用内支持一键校验 SHA-256 更新 |

**适合哪些用户？**
- 希望用一个极轻原生工具替代同时在后台常驻多个零散小工具（全盘文件搜索、截图翻译、剪贴板管理、外接屏调光、局域网传文件/键鼠共享、文件解锁等）的 Windows 10/11 用户；
- 在意内存占用、启动速度与高 DPI 锐利渲染，不希望常用工具依赖 Electron / 浏览器内核的用户；
- 注重隐私边界、希望本地数据可查可控、支持纯离线运行与自定义 AI 模型（DeepSeek、阿里云百炼、任意 OpenAI 兼容接口或本地 Ollama）的开发者与效率用户。

---

## 下载与安装

- **获取最新版本**：前往 [GitHub Releases](https://github.com/SinEAI/STools-For-Win/releases/latest)
- **系统要求**：Windows 10（2004 / Build 19041 及以上）或 Windows 11 x64
- **后续升级**：安装后可在「设置 → 常规」检查更新并一键下载升级（强制校验官方域名与 SHA-256 哈希后拉起安装程序平滑覆盖，个人配置与数据完整保留）

| 分发包 | 说明 |
| :--- | :--- |
| **`STools-*-Setup-win-x64.exe`** | 标准安装版：自动配置 NTFS 极速文件索引授权、开始菜单磁贴与完整卸载，并提供可选的开机自启（后台托盘运行，资源占用极低，可放心开启） |
| **`STools-OCR-PPv5-win-x64.zip`** | 可选离线高精度 OCR 包：供断网或内网环境在「屏幕翻译」页面手动导入 |
| **`STools-*-SHA256SUMS.txt`** | 发布产物的 SHA-256 校验清单 |

> **关于 Windows SmartScreen 与构建溯源**：STools 为独立发行的未购买商业代码签名证书软件，首次运行安装包时 Windows 可能会弹出「Windows 已保护你的电脑」提示。所有正式安装包均由 GitHub Actions 云端从本仓库公开源码直接编译发布并附带构建溯源证明，不提供本地人工上传件；下载后可通过 `gh attestation verify STools-*-Setup-win-x64.exe --repo SinEAI/STools-For-Win` 或同目录的 `SHA256SUMS.txt` 核验完整性，也可直接审计源码自行编译。

---

## 功能矩阵

### 1. 日常效率工具（独立启停，未启用零钩子、零后台开销）

默认开启 **搜索与启动、屏幕翻译、剪贴板历史** 三项日常工具，安装即可上手；其余工具按需开启。

| 模块 | 默认状态 | 核心能力 | 默认快捷键 |
| :--- | :--- | :--- | :--- |
| **搜索与启动** | 默认开启 | 应用、文件（紧凑 mmap NTFS 快照 + 全拼/首字母匹配）、系统设置毫秒检索；内联算式即时求值；自然意图路由（本地无强命中自动给出翻译/随手搜候补，接空格+`fy` 停顿直译、接 `ai` 或 `Alt+Enter` 联网问答） | `Alt+Space` |
| **屏幕翻译** | 默认开启 | 1:1 物理像素零闪烁框选 / 全屏原位贴图、外置高 DPI 悬浮操作条、多贴图并存拖动对照、空格/方向键 0ms 切换模式；开箱即用原生系统 OCR，首次启动自动后台校验并配置 SinE 共享 `PP-OCRv5 Mobile` 离线高精度引擎（存放在 `%LOCALAPPDATA%\SinE\Shared\Ocr\PP-OCRv5`，与同系列 SinE 应用共用），也支持离线包手动导入 | `Alt+W`（框选）<br>`Alt+Q`（全屏） |
| **剪贴板历史** | 默认开启 | 分栏预览浮窗（`Alt+1~9` 速贴、全文预览、备注编辑、固定短语）、DPAPI 加密存储（文本/图片/文件列表）、密码管理器自动跳过与版权尾巴净化 | `Alt+V` |
| **屏幕亮度** | 按需开启 | 笔记本内屏 WMI 与外接显示器 DDC/CI 独立或同步调光、原生分层 OSD 指示器、休眠唤醒自动重刷 | `Alt+Up`<br>`Alt+Down` |
| **三指拖动** | 按需开启 | 精确式触控板 Raw Input 三指/四指拖动状态机、质心防跳变与抬指续拖宽限 | — |
| **二维码识别** | 按需开启 | 零依赖纯本地框选屏幕或解析剪贴板图片二维码；安全结果浮卡先展示域名/内容再确认打开或复制（不静默跳转），支持 Wi-Fi 密码拆分 | `Alt+E` |

### 2. 设备互联（Rust `slink-core` 加密内核，四场景解耦，按需开启）

| 场景 | 核心能力 | 默认快捷键 |
| :--- | :--- | :--- |
| **我的设备** | 多网卡局域网 UDP 自动发现 + `53319` 端口手动直连，4 位数字核验（`Ed25519 + X25519 + AES-256-GCM`）建立双向互信与细粒度权限 | — |
| **文件投送** | 资源管理器右键菜单免注入多选直发、10 分钟临时公开接收、托盘实时进度与接收确认 | — |
| **同步剪贴** | 按设备双向 / 仅接收同步，支持纯文本、PNG+DIB 双格式图片、小文件无感直贴与大文件按需拉取 | — |
| **键鼠共享** | 异步合并队列跨屏无线键鼠控制、四边拓扑排列、拖动与四角防误切、跨入 macOS 自动互换修饰键、断线毫秒级释放按键 | `Ctrl+Alt+F1`（回本机）<br>`Ctrl+Alt+F2`（切对端） |

### 3. 本机管理（无常驻开关，进入即扫、离开即释）

| 标签页 | 核心能力 |
| :--- | :--- |
| **右键菜单** | 注册表与第三方 COM Shell 扩展来源识别、子进程隔离文字探测、可逆隐藏/恢复、自定义菜单与事务备份撤销 |
| **启动与后台** | 汇总 `HKCU`/`HKLM` 启动项、启动文件夹与第三方计划任务，支持备份可逆停用与恢复 |
| **占用与定位** | 基于 Windows Restart Manager (`rstrtmgr.dll`) 查询文件/目录占用进程并解锁 + 高刷低延迟桌面不明弹窗进程探针 |

---

## 隐私与联网边界

- **本地优先**：文件搜索、剪贴板历史（DPAPI 加密存储）、屏幕亮度、三指拖动、二维码识别、本机管理及离线 OCR 均完全在本地运行；诊断日志仅记录状态与错误，不包含剪贴板正文或 API 密钥。
- **首次启动自动配置离线 OCR**：在默认数据目录且屏幕翻译启用时，若本机 `%LOCALAPPDATA%\SinE\Shared\Ocr\PP-OCRv5` 尚未就绪（且未开启纯离线模式、未固定仅使用系统 OCR），程序会在后台自动从阿里云 ModelScope 与微软官方 ONNX Runtime PyPI / GitHub 镜像拉取约 25 MB 离线模型与运行库，全程强制 SHA-256 校验，不会上传任何本机数据。
- **纯离线模式**：在「设置 → AI 服务」开启**纯离线模式**后，软件会立即停止所有 AI 请求、在线翻译、更新检查及后台 OCR 自动下载；本地搜索、剪贴板与已就绪的离线 OCR 不受影响。
- **按需联网**：关闭纯离线模式时，免费翻译模式会访问 Bing 公开网页翻译接口；AI 问答/翻译仅向用户自行配置的模型接口发起请求；更新检查可在「设置 → 常规」随时关闭，且安装包下载仅在用户主动点击后从官方 GitHub 域名拉取并强制核验 SHA-256。

---

## 数据路径与隔离运行

- **默认安装目录**：`C:\Program Files\SinE\STools`（NTFS 索引受保护目录位于同级 `Index-<SID>`），并在当前用户下登记 `HKCU\Software\SinE\Apps\STools`，与 SinE 家族应用保持一致。
- **统一数据根目录**：`%LOCALAPPDATA%\SinE\STools`（与 `%LOCALAPPDATA%\SinE\Shared` 共享资源目录并列；配置与 DPAPI 加密凭据位于 `Settings\`，日志位于 `Logs\`，各模块索引、剪贴板库与备份按子目录收纳，不再拆分 `Roaming` 与 `Local`）。
- **多实例数据隔离**：支持通过 `--data-dir <目录>` 或环境变量 `STOOLS_DATA_DIR` 指定独立数据根目录（自动派生独立的单实例事件锁与命名管道；开机自启、资源管理器投送菜单与 SinE 应用登记仅由默认数据目录实例管理）。

---

## 构建与验证

Windows x64 发布需要 .NET 10 SDK 和 MSVC NativeAOT 工具链。常规构建直接校验并使用仓库内锁定的 Windows SDK。更新 SDK 时，另需 Rust MSVC 工具链及对应版本的独立 SLink-Core 源码。

```powershell
# 运行 C# 自动化测试套件（首次会先准备 PP-OCRv5 测试缓存）
powershell -ExecutionPolicy Bypass -File build.ps1 -PrepareOcrOnly
dotnet test tests/STools.Rebuild.Tests/STools.Rebuild.Tests.csproj -c Release -nologo

# 一键完整构建（发布至 dist\STools-0.6.3-win-x64；加 -Installer 生成标准安装包）
powershell -ExecutionPolicy Bypass -File build.ps1 -Installer

# 隔离环境 UI 渲染快照与端到端自检
.\dist\STools-0.6.3-win-x64\STools.exe --render-check <输出目录>
.\dist\STools-0.6.3-win-x64\STools.exe --e2e-check <输出目录>

# （维护者专用）仅在更新互联内核时，从独立 SLink-Core 源码重建锁定 SDK
.\tools\Build-Interconnect.ps1 -Source ..\SLink-Core
```

详细工程分层、生命周期预算与跨进程契约请查阅 [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md)。

---

## 许可协议

STools 采用 **STools Source-Available License**（详见根目录 [LICENSE](LICENSE)）：

- 允许免费用于**个人非商业用途**、公开源码安全审计以及出于个人学习或提交缺陷反馈目的的本地编译运行；
- 未经 SinE 事先书面授权，禁止用于任何商业用途，亦禁止换皮、重新打包或对外再分发源码及二进制文件；
- 所有随包分发或按需下载的第三方开源组件、字体、数据与运行库均继续遵循其原始许可协议，完整清单与原文见 [third_party/NOTICE.md](third_party/NOTICE.md) 与 `third_party/licenses/`。

---

## English Overview

**STools** is a free-for-personal-use, source-available native Windows 10/11 x64 utility suite built with **C# / .NET 10 NativeAOT** and pure **Win32 / Direct2D / DirectWrite / WIC** rendering — zero Electron, WebView2, WPF, or external runtime dependencies (~11 MB installer, ~3–5 MB idle RAM in tray, zero hooks for disabled modules).

- **Instant Launcher & NTFS Search (`Alt+Space`)**: mmap NTFS file search with Pinyin/acronym matching, app launch, inline math, inline translation, and optional AI quick search.
- **Screen Translation (`Alt+W` / `Alt+Q`)**: 1:1 DPI-accurate overlay translation with Windows OCR and offline `PP-OCRv5 Mobile` (ONNX Runtime), plus optional AI text/vision translation.
- **Encrypted Clipboard History (`Alt+V`)**: DPAPI-encrypted text, image, and file history with password-manager exclusion, split preview, and pinned snippets.
- **Display & Input**: WMI/DDC-CI monitor brightness (`Alt+Up`/`Down`), Precision Touchpad three-finger drag, and local QR code scanner (`Alt+E`, safe preview card before opening URLs or copying).
- **Encrypted LAN Interconnect**: `Ed25519 + X25519 + AES-256-GCM` LAN file drop, clipboard sync, and wireless mouse/keyboard sharing.
- **System Management**: reversible context-menu editor, startup/task manager, Restart Manager file unlocker, and popup-window process locator.

Official installers are built directly by GitHub Actions with verifiable SLSA build provenance (`gh attestation verify STools-*-Setup-win-x64.exe --repo SinEAI/STools-For-Win`) and support SHA-256-verified in-app updates.
