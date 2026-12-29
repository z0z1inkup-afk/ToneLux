# ToneLux

**ToneLux**（声音 *Tone* + 照度 *Lux*）是一款面向 Windows 10 / 11 的一体化桌面控制工具，集**独立应用音量控制、多屏硬件亮度调节、Windows 11 原生 XAML 任务栏透明、右键菜单管理、实时内存清理**与**系统托盘图标深度隐藏**于一体，采用 Windows 11 Fluent 圆角卡片风格设计。

- **作者与维护**：[z0z1inkup-afk](https://github.com/z0z1inkup-afk)
- **项目仓库**：[https://github.com/z0z1inkup-afk/ToneLux](https://github.com/z0z1inkup-afk/ToneLux)
- **运行平台**：Windows 10 / Windows 11（64 位推荐）

---

## 核心功能

### 1. 独立应用音量控制与会话增强
- **每应用独立调音**：基于 Windows Core Audio API 实时显示各应用音频会话与多通道电平峰值，支持滚轮微调、应用跨播放设备迁移。
- **拖拽排序与折叠隐藏**：自由拖动应用音量条调整顺序并持久化保存；右键工具栏支持隐藏不常用应用，收纳至底部可折叠区域。
- **Dolby Access 等音效切换自动恢复**：监听 `FormatChanged`、`ServerShutdown`、`DeviceRemoval` 等会话断开事件，自动防抖重建音频会话管理器，避免切换空间音效或 EQ 后应用列表空白。

### 2. 全局快捷键切换设备与 Fluent OSD 悬浮框
- 支持自定义「切换默认输出设备」全局快捷键及参与轮切的设备勾选列表，切换时同步更新多媒体与通信角色。
- 切换设备或调节音量/亮度时弹出不抢焦点的圆角 OSD 悬浮框，支持鼠标拖动滑块、滚轮微调与点击静音；支持 6 个屏幕锚点与多屏 DPI 定位。

### 3. SMTC 媒体播放控制卡片
- 在主音量弹窗上方自动浮现当前播放音视频的伴生控制卡片（封面、标题、歌手、上一首 / 播放暂停 / 下一首）。
- 点击切歌不关闭主弹窗，可在设置中随时开启或关闭该卡片。

### 4. 多屏显示器硬件亮度调节（WMI + DDC/CI 双引擎）
- 内置 **WMI**（笔记本内置屏）与 **`dxva2.dll` DDC/CI**（外接显示器，支持 HighLevel 与 VCP 双通道）双引擎。
- 主弹窗底部自适应布局：单屏极简滑块 / 多屏折叠总控与展开独立调节，支持一键强拉齐联动与全局亮度快捷键 OSD。

### 5. Windows 11 原生 XAML 任务栏透明引擎
- 独立原生 x64 `TaskbarTap` 模块，直接作用于 Windows 11 任务栏 XAML 视觉树，支持**全透明 / 亚克力 / 模糊 / 不透明 / 正常**五种外观模式。
- **热待机秒级切换**：开启/关闭透明开关复用热管道瞬时响应，首次冷启动在后台线程异步初始化，不阻塞 UI。
- **多场景动态规则与零黑边**：支持节电模式、任务视图（精确全屏校验防浮窗误触发）、搜索菜单、开始菜单、窗口最大化、打开任何窗口与桌面基础态 7 大场景规则，支持多屏独立判定、忽略进程与 `explorer.exe` 重启自恢复。

### 6. Windows 右键菜单管理器
- 自动扫描并按软件归类展示右键菜单项目（支持 64 位注册表、文件关联与 Win11 应用清单），支持一键启用/禁用、展开查看详情与残余项清理。
- 深度优化大列表响应速度：按需挂载视觉树、预建搜索索引、IME 组词防抖、分帧渐进渲染、后台静默预热及主题画刷冻结缓存，切页、搜索与清空流畅无卡顿。
- 支持一键切换 Windows 11 经典完整右键菜单，并内置**自定义右键菜单项编辑器**（管理员终端 / PowerShell / CMD 等快捷预设、自定义图标、多生效位置叠加、菜单排序与按住 Shift 显示）。

### 7. 实时内存清理与悬浮显示框
- 原生 C# 独立实现物理内存、虚拟内存（提交）与系统文件缓存实时监控，支持 **8 大清理区域**（默认安全 6 项 + 带风险二次确认的进阶 2 项）。
- 支持按占用阈值（内置 30 秒冷却期）与定时间隔后台自动清理，并提供固定用途**免 UAC 静默清理计划任务**开关（`ToneLux_MemoryCleaner`），零弹窗静默执行。
- 内置**专属无滑块内存清理 OSD**，直观展示释放量、清理后精确占用与前后百分比变化。
- 支持**内存悬浮显示框**：可在「桌面悬浮 / 任务栏贴合」间一键切换，提供极简胶囊 / 标准卡片 / 详细面板 3 套样式、4 种外观主题、`0% ~ 100%` 背景不透明度调节、全屏自动隐藏与全局快捷键一键开关。

### 8. 系统托盘图标深度隐藏与二级托盘收纳
- **零注入公开 API**：不注入 `explorer.exe`、不创建远程线程、不安装全局钩子；依据系统版本自动路由 Win10（`ToolbarWindow32` 只读枚举，兼容 WOW64）与 Win11 22H2+（原生 COM VTable `IUIAutomation` + `NotifyIconSettings` 注册表 + `Shell_NotifyIconGetRect` 纯只读探测）。
- **稳定防闪烁与崩溃自愈**：内置高频刷新软件 **15 秒 / 2 次防闪烁熔断**、UIPI 管理员权限拦截诊断、`explorer.exe` 重启与 `WM_TASKBARCREATED` 双重自愈；退出/注销同步全还原，并按需拉起静默看门狗子进程防止崩溃后托盘图标残留。
- **二级托盘收纳浮窗**：5 列 Fluent 圆角图标网格，支持常驻就绪监控状态灯与未运行软件一键补启；支持左键唤出主窗、右键弹出原软件托盘菜单（Win10 消息转发 / Win11 UIA 定位代点与菜单关闭 300ms 自动收回 / 溢出区 5s 兜底收回）与中键管理菜单。

### 9. Fluent 设置中心与托盘体验增强
- 8 项扁平侧边导航（常规 / 显示器亮度 / 悬浮提示 / 任务栏透明 / 右键菜单 / 内存清理 / 托盘图标隐藏 / 关于与系统），取消独立快捷键页并将保留的高频热键归位至各自所属模块页，适配深色、浅色与高对比度主题。
- 全局严格遵守 4/8px 网格间距系统，所有设置页卡片定宽对齐，下拉框与热键录入框统一为 `180px`；音量浮窗始终按任务栏实际边界定位，固定弹出在任务栏上方。
- 像素级对齐重绘的矢量托盘图标（自适应系统深浅色与 DPI）；支持免管理员权限开机自启，启动时自动校验与同步便携版路径；**纯本地运行，不包含任何远端崩溃上报或遥测功能**。

---

## 目录结构

```text
ToneLux/
├── EarTrumpet/       # WPF 主程序（音频、亮度、OSD、SMTC、右键菜单管理与 Fluent 设置界面）
├── TaskbarTap/       # 原生 C++ x64 任务栏 XAML 引擎与宿主进程（ToneLux.TaskbarTap / TaskbarHost）
├── ToneLux.sln
├── LICENSE
└── README.md
```

---

## 本地编译

### 环境要求
- Visual Studio 2022（或 Build Tools）
- **.NET Framework 4.6.2 Targeting Pack**
- **MSVC x64 C++ 生成工具** 与 **Windows 10/11 SDK (`>= 10.0.17763.0`)**

### 构建命令
1. 编译原生 x64 任务栏透明模块（可选，若需 Win11 XAML 引擎）：
   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File "TaskbarTap\build.ps1"
   ```
2. 编译主程序（输出位于 `Build\Release\ToneLux.exe`）：
   ```powershell
   msbuild ToneLux.sln /t:Restore /p:RestorePackagesConfig=true /p:Configuration=Release /p:Platform=x86
   msbuild EarTrumpet\EarTrumpet.csproj /p:Configuration=Release /p:Platform=x86
   ```

---

## 开源引用与致谢

本项目在实现过程中使用了以下开源项目与组件，并参考了相关公开设计思路，在此向各原作者与贡献者致谢：

| 项目 | 协议 | 用途说明 |
| :--- | :--- | :--- |
| [EarTrumpet](https://github.com/File-New-Project/EarTrumpet) | MIT License | 核心音频会话与独立应用音量控制基础 |
| [Newtonsoft.Json](https://github.com/JamesNK/Newtonsoft.Json) | MIT License | 配置序列化与任务栏引擎 IPC 通信 |
| [TranslucentTB](https://github.com/TranslucentTB/TranslucentTB) | 设计参考 | 任务栏多场景动态透明与 Win11 XAML VisualTree 交互思路参考 |
| [Mem Reduct](https://github.com/henrypp/memreduct) | 功能参考 | Windows 系统内存清理区域划分与免 UAC 静默清理思路参考 |
| [EdgeStudio](https://github.com/z0z1inkup-afk/EdgeStudio) | 模块集成 | 系统托盘图标深度隐藏引擎、二级托盘收纳面板与崩溃自愈看门狗 |

---

## 许可证

本项目遵循仓库根目录下的 [LICENSE](./LICENSE)（原样保留 MIT License 及相关版权与许可声明）。
