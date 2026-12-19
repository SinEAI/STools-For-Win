# STools 架构与模块契约

本文档定义 `STools` 当前源码的真实分层、生命周期预算、跨进程边界与数据契约，供并行功能开发与界面演进对齐。

---

## 1. 工程分层图谱

```text
STools.slnx
├── third_party/slink                  独立 SLink-Core 的 Windows x64 SDK、上游修订和依赖许可
├── src/STools.Contracts               零依赖公共契约：统一根目录 AppPaths、ModuleSettingsStore、DPAPI SecretVault、HostHub
├── src/STools.Platform.Windows        纯 Win32 系统适配：全局热键、系统托盘、剪贴板、DPI/屏幕捕获、开机自启
├── src/STools.Application             工具启停事务管理器 (ToolController)、统一动作目录与文件流转注册
├── src/STools.Ai                      独立 AI 槽位引擎：AiSlot 动态注册、离线总闸门、OpenAI 兼容流式客户端与联网搜索
├── src/Features/
│   ├── Search                         应用/设置扫描、紧凑 mmap NTFS 快照检索、拼音引擎、算式与翻译/AI 意图路由
│   ├── Translation                    截图 OCR 调度、邻块安全重排渲染器、多模式缓存与多贴图会话管理
│   ├── ClipboardHistory               DPAPI 加密历史存储、图片/文件列表捕获、隐私过滤与固定短语
│   ├── Brightness                     WMI 内屏与 DDC/CI 外屏显示器调光控制
│   ├── Touchpad                       Raw Input 精确式触控板多指触点跟踪与拖动注入状态机
│   ├── QrScan                         零依赖纯原生 ISO/IEC 18004 二维码解码、Reed-Solomon 纠错与安全载荷解析
│   ├── Interconnect                   slink-core P/Invoke 桥接、文件投送命名管道、剪贴板中继与低级键鼠钩子（纯无头业务层）
│   └── ContextMenu                    右键菜单解析/隐藏、启动项与计划任务治理、Restart Manager 占用解锁与窗口探针
├── src/Workers/STools.IndexWorker     冷启动隔离辅助进程（NTFS 快照、Shell 扩展探测、单次提权系统/菜单写入）
├── src/STools.Desktop                 纯原生自绘宿主：Direct2D/DirectWrite 渲染内核、模块化控件库、截图贴图组与分层浮窗
└── tests/STools.Rebuild.Tests         全模块回归测试集（合成环境与临时目录隔离）
```

依赖流向保持单向：`Contracts` ← `Platform.Windows` / `Application` / `Ai` ← `Features/*` ← `STools.Desktop`，业务模块（`Features/*`）不反向依赖宿主界面层。

桌面互联由 InterconnectDesktop 装配托盘、窗口通知、设备页和 Shell 投送入口，InterconnectHub 管理协议和工具生命周期。其他平台须使用 Wire v2 和相同的通信域 com.sineai.stools。双方在设备上确认配对码后再授予各项能力。已保存的设备身份和授权沿用原宿主存储。

NTFS 索引使用按用户授权的 SYSTEM 任务。代理验证管道对端、会话、注册的宿主路径和用户令牌，以调用者令牌检查目录枚举权限与目录文件 ID，然后才把快照或增量写入管道。目录权限和层级变动触发重新校验，断线后搜索只使用仍有效的数据源。

---

## 2. 三级生命周期与资源预算

1. **L1 极轻常驻层（托盘态）**
   - `--tray` 启动时不创建主窗口 `HWND` 与页面控件树。
   - 各工具按启用状态按需挂载系统资源：未开启搜索时不加载索引映射；未开启剪贴板历史或同步剪贴时不挂载剪贴板监听；未开启键鼠共享时不安装低级键鼠钩子；未开启任何互联功能且未打开「我的设备」页时不启动 `slink-core` 网络运行时。
2. **L2 按需交互层（主窗与热键浮窗）**
   - `MainWindow` 关闭回托盘时销毁窗口并调用 `NativeDraw.TrimWorkingSet()` 释放 Direct2D 瞬态表面与 GDI 缓存。
   - `SearchWindow`、`ClipboardWindow`、`BrightnessOsd`、`QrResultOverlay`、`NativeDropdownMenu` 采用 `WS_EX_LAYERED` + 32bpp DIB 离屏合成，收起时立即释放位图缓冲。
   - 主 UI 线程共享单帧 `ID2D1DCRenderTarget`（`DirectWriteText.BeginFrame` / `EndFrame`）；独立 STA 线程覆盖层（如 `WindowCrosshairOverlay`、`KvmStatusOverlay`）不共用主线程 `BeginFrame`，而是在独立不透明子位图上绘制后合成 Alpha 通道。常规文字统一使用带网格对齐的灰度抗锯齿，避免文字边缘出现 RGB 彩边。
   - 排版和控件尺寸使用 DIP，绘制时按窗口所在显示器的 DPI 换算到物理像素。DirectWrite 保留小数像素字号，测量和绘制使用相同的自然字宽，在光栅化时将字形对齐到像素网格。主窗口、对话框、搜索和剪贴板浮窗收到 WM_DPICHANGED 后会重新布局并按新的物理尺寸重绘。
3. **L3 冷启动隔离子进程层**
   - **`Workers/STools.IndexWorker.exe`**：承担三类短生命周期任务，执行完毕立即退出释放全部堆内存：
     - `--setup-index-access` / `--ntfs-worker`：读取卷 USN / MFT 构建紧凑二进制文件索引快照。
     - `--module ContextMenu ...`：在独立进程沙箱中加载第三方 Shell 扩展 DLL 探测菜单文案，防止崩溃或句柄泄漏污染宿主。
     - `--menu-operation` / `--system-operation`：按需单次申请 UAC 提权执行受保护注册表或计划任务变更（主进程永不长期提权运行）。
   - **`STools.exe --ocr-worker` + `%LOCALAPPDATA%\SinE\Shared\Ocr\PP-OCRv5`**：可选安装的 SinE 跨应用共享离线高精度 OCR 引擎（`PP-OCRv5 Mobile` + `onnxruntime.dll` v1.22.0，写入 `manifest.json` 并注册 `HKCU\Software\SinE\Shared\Ocr\PP-OCRv5`，与 SWork 等 SinE 应用共用一份模型，默认未安装时零体积使用系统原生 `Windows.Media.Ocr`）；仅在框选/全屏翻译触发时拉起隔离工作子进程并按二进制管道传输图像帧，受 Windows Job Object 绑定（宿主退出必随之销毁），闲置超时自动回收，主进程永不加载 `onnxruntime.dll`。

---

## 3. 核心跨组件契约

### 3.1 单实例与进程间命令行转发
- 单实例锁与文件投送管道名均由 `SHA256(AppPaths.SettingsDirectory)` 派生：
  - 事件锁：`Local\SinE.STools.v3.<hash20>`
  - 命名管道：`FileDropCommandPipe.PipeNameForSettings(...)`
- 资源管理器右键投送冷启动多选文件时，次级进程检测到锁已存在会将文件列表通过命名管道投递给宿主进程后毫秒级退出。
- 指定 `--data-dir <目录>`（或 `STOOLS_DATA_DIR`）即可在同一台开发机上并行运行使用不同数据目录的实例；默认数据根目录遵循 SinE 家族目录规范（`%LOCALAPPDATA%\SinE\STools`，与 `%LOCALAPPDATA%\SinE\Shared` 并列），当前用户的开机自启、资源管理器投送菜单与 `HKCU\Software\SinE\Apps\STools` 登记仅由默认数据目录实例管理，清理时严格核对可执行路径归属。

### 3.2 搜索与意图路由契约（`STools.Features.Search`）
- 本地检索优先级：精确/前缀/拼音匹配的应用与常用系统入口 → 紧凑 NTFS 快照文件与目录 → 内联算式求值。
- 自然意图路由（`InlineTranslationRouting` / `QuickSearchRouting`）：
  - **显式直达**：词尾空格接 `fy`（或 `翻译`）触发内联停顿直译，回车直接复制译文；接 `ai`、`?` 前缀或按 `Alt+Enter` 直达随手搜流式问答。
  - **零前缀回退**：无显式后缀时本地强命中永远置顶；仅当本地无强命中或输入符合自然疑问句/外语短语特征时，才在次席提供随手搜或内联翻译候补，杜绝打断确定性启动流。

### 3.3 自检与视觉回归入口（`STools.Desktop`）
- `STools.exe --render-check <输出目录>` 每次在 `<输出目录>\_render_data` 下创建新子目录。传入 `--data-dir` 时在指定目录下创建同样的隔离子目录。无头渲染浅色和深色主窗口各页面、搜索框、剪贴板浮窗与亮度 OSD 快照并退出（返回码 `0` 表示通过）。
  - display-matrix 包含 16 组分辨率和缩放组合的浅色、深色截图。每组都渲染关闭搜索服务后的“搜索与启动”设置页，检查“即时计算”和“内联工具”笔画是否达到主文字颜色。检查也覆盖 100%–300% 的文字测量和灰度笔画，以及主窗口处理模拟 DPI 消息后的缓冲区尺寸。
- `STools.exe --e2e-check <输出目录>` 在独立数据目录中验证真实窗口生命周期、文件解锁页、托盘菜单与模态编辑框。每次在 `<输出目录>\_e2e_data` 下创建新子目录。传入 `--data-dir` 时在指定目录下创建同样的隔离子目录。AI 请求使用合成响应，复制检查在内存中核对答案，保留系统剪贴板原有内容。
