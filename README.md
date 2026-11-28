<p align="center">
  <img src="src/Tf2MvmTracker/Assets/emblem.png" alt="TF2 MvM Teammate Tracker" width="96" height="96" />
</p>

<h1 align="center">TF2 MvM 队友记录器 (TF2 MvM Teammate Tracker)</h1>

<p align="center">
  一款面向 Windows 的 <strong>Team Fortress 2 · Mann vs. Machine (MvM)</strong> 同局队友本地记录工具。<br/>
  自动识别 <code>mvm_</code> 地图中的队友并保存 Steam 主页链接，支持实时检索、一键直达浏览器/Steam 客户端与 CSV 导出。
</p>

<p align="center">
  <img alt="Platform" src="https://img.shields.io/badge/platform-Windows%20x64-F2A33A?style=flat-square&logo=windows" />
  <img alt=".NET 9" src="https://img.shields.io/badge/.NET-9.0%20WPF-512BD4?style=flat-square&logo=dotnet" />
  <img alt="License" src="https://img.shields.io/badge/license-MIT-7BD389?style=flat-square" />
</p>

<p align="center">
  <img src="docs/preview.png" alt="主界面预览" width="880" />
</p>

---

## 核心特性

- **仅在 MvM 地图生效**：自动判断当前地图是否为 `mvm_*`，过滤机器人与本人账号，仅记录真人队友。
- **双通道捕获，零高频轮询**：
  - **事件触发自动通道（本机 RCON）**：通过托管的 `tf/cfg/mvm_logger.cfg` 与控制台日志联动，仅在刚检测到 TF2、进服/换图、有玩家加入或退出、切换/完成任务时触发 RCON `status`（带 3 秒防抖防连发），平时零定时轮询，且无需把密码暴露在 Steam 启动选项中。
  - **手动 / 备用通道（控制台日志 + 游戏内热键）**：实时监听 `tf/console.log`，按设定的热键（默认 `INS`，可选 `PGUP`/`PGDN`/`HOME`/`END`/`DEL`）即可随时手动记录。
- **完整队友名录与快速操作**：
  - 记录最新昵称、等宽 `SteamID64`、首次/最近遇到时间、地图数与最近地图。
  - 支持 `Ctrl+F` 实时搜索（昵称 / SteamID64 / 地图）、`Esc` 清空、任意列点击排序。
  - 每行一键 **网页打开**、**Steam 客户端直达**（`steam://url/SteamIDPage/...`）、**复制主页链接**，以及 **更多** 查看该队友的完整「地图 / 任务 / 时间段 / 服务器」历史记录。
  - 支持顶栏一键 **清空记录**（带二次确认）及在详情弹窗内单独 **删除此人记录**。
  - 支持导出当前筛选与排序结果为三种格式：**HTML 离线可视化报表（推荐，自带搜索/排序/可展开查看每人的地图任务时间与一键直达 Steam 按钮）**、**美化 Excel 表格（`.xlsx`，自动列宽/冻结表头/17 位 SteamID 防科学计数法/可点击超链接）** 与 **UTF-8 BOM CSV**。
- **TF2 MvM 工业风格 UI & 轻量托盘驻留**：
  - 采用 Mann Co. 暖炭灰钢板 + 琥珀橙视觉主题，附带专属多尺寸 MvM 图标。
  - 原生 Win32 托盘图标实现（零 WinForms 依赖），关闭窗口自动最小化至托盘，双击恢复、右键退出。
- **纯本地、隐私安全、兼容 VAC**：
  - 所有配置与 SQLite 数据库仅存于本机 `%LOCALAPPDATA%\Tf2MvmTracker`，RCON 密码使用 Windows DPAPI 加密保存。
  - 仅依赖 TF2 原生控制台命令与日志，不注入进程、不修改游戏内存，保留正常 VAC 启动模式。

---

## 快速上手

1. **启动软件并完成首次向导**
   - 运行 `Tf2MvmTracker.exe`，向导会自动检测 TF2 的 `tf` 目录与当前登录的 Steam 账号（也可手动选择目录或填写本人 SteamID64）。
2. **保存配置，自动写入托管脚本**
   - 勾选「启用本机 RCON 自动记录」（或取消勾选以仅用热键模式）后点击 **保存配置**。
   - 软件会自动把随机端口、144 位随机密码、`ip 0.0.0.0`、`net_start` 与记录热键写入 `tf/cfg/mvm_logger.cfg`，不改动你原有的 `autoexec.cfg`（兼容 mastercomfig）。
3. **一次性追加 Steam 启动选项**
   - 在 Steam 库中右键 **Team Fortress 2 → 属性 → 通用 → 启动选项**，追加向导生成的短参数并重启游戏：
     - 自动记录 + 热键模式：`-usercon -condebug -conclearlog +exec mvm_logger`
     - 仅热键模式：`-condebug -conclearlog +exec mvm_logger`
   - 之后在向导中更换热键、端口或密码，只需保存即可自动更新 `mvm_logger.cfg`，无需再改 Steam 启动项。

---

## 计数规则与排查说明

- **数据路径**：配置与 SQLite 数据库保存在 `%LOCALAPPDATA%\Tf2MvmTracker`；未识别本人 Steam 账号时暂停入库。
- **地图数计数规则**：持续留在同一张地图的同一个任务中，无论打多久（哪怕超过 1 小时、社区服主机名每波变化）都只计 1 次；换图、换服、在同图切换/完成重启任务、退出重进，或软件离线/无活动超过 20 分钟后再进入同一张地图，都会计为新的一次地图数。
- **为什么使用 `ip 0.0.0.0`**：实测在 TF2 客户端中配置 `ip 127.0.0.1` 会导致客户端 UDP 套接字绑定回环地址，从而无法连接外网社区服；托管文件改为 `ip 0.0.0.0` 并依赖 Windows 防火墙默认阻断外部入站、144 位随机密码及 Source 引擎内置输错封禁保护。请勿外泄你的 `tf/cfg/mvm_logger.cfg`。
- **RCON 认证失败处理**：打开配置向导重新点击「保存配置」刷新 `mvm_logger.cfg`，重启游戏或在控制台输入 `exec mvm_logger` 即可。若不想开放任何本地 RCON 端口，取消勾选自动记录改用热键模式即可。
- **导出与 Excel 保留 17 位 SteamID64**：推荐直接导出 **HTML 网页报表**（浏览器双击即看，可展开查看每人的地图/任务/时间明细）或 **美化 Excel（`.xlsx`）**（已强制文本格式并附带可点击超链接，绝不变科学计数法）；若使用纯 CSV，在 Excel 中可通过「数据 → 自文本/CSV」导入并将 `SteamID64` 列设为文本。

---

## 从源码构建与打包

环境要求：**Windows x64** 与 **.NET 9 SDK**。

```powershell
dotnet build
dotnet test
.\publish.bat
```

`publish.bat` 会同时输出两个单文件版本（共用同一份本地配置与数据库）：

| 版本 | 产物路径 | 体积（约） | 运行要求 |
| --- | --- | ---: | --- |
| 轻量版（推荐） | `publish\win-x64-lite\Tf2MvmTracker.exe` | 2.70 MB | 体积小巧、启动快；需已安装 [.NET 9 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/9.0) |
| 独立版 | `publish\win-x64\Tf2MvmTracker.exe` | 58.25 MB | 内含压缩后的 .NET 运行时，未装运行环境时开箱即用 |

> 若需发布到自定义目录，可执行 `.\publish.bat <输出目录>`。

---

## 目录结构

```text
src/Tf2MvmTracker/
├── Assets/                  # 多尺寸 app.ico 与 128px emblem.png
├── Models/                  # 配置、status 快照、队友名录与地图任务历史模型
├── Services/                # RCON 客户端、事件日志监听、status 解析、SQLite 存储、HTML/XLSX/CSV 导出、托盘托管
├── Views/                   # 配置向导窗口、队友详情弹窗与 DWM 深色标题栏辅助
├── App.xaml                 # Mann Co. Foundry 主题样式与资源字典
└── MainWindow.xaml(.cs)     # 主名录窗口、实时搜索、排序、清空、多格式导出与底栏状态指示
tests/Tf2MvmTracker.Tests/   # 36 项单元测试（status 解析、地图数与任务历史、事件检测、多格式导出、RCON/日志双通道）
```

---

## 开源协议

本项目基于 [MIT License](LICENSE) 开源。
