<p align="center">
  <img src="src/Tf2MvmTracker/Assets/emblem.png" alt="TF2 MvM Teammate Tracker" width="96" height="96" />
</p>

<h1 align="center">TF2 MvM 队友记录器 (TF2 MvM Teammate Tracker)</h1>

<p align="center">
  一款面向 Windows 的 <strong>Team Fortress 2 · Mann vs. Machine (MvM)</strong> 同局队友记录与评价工具。<br/>
  自动识别 <code>mvm_</code> 地图中的队友，支持实时名单、队友分级评价、红/橙风险进局弹窗与 MvM 音效、深浅双主题渐进切换、任务难度高亮、自动更新与多格式导出。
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

## v2.1.3 核心特性

- **仅在 MvM 地图生效**：自动判断当前地图是否为 `mvm_*`，过滤机器人与本人账号，仅记录真人队友。
- **双通道捕获与抗丢包/乱序解析**：
  - **本机 RCON 自动通道**通过控制台日志感知进服、换图、玩家进出与任务事件。RCON 已启用时，MvM 对局内每 45 秒补查一次 `status`，用于感知无人进出时的波次与时长变化。离开 MvM 或关闭 TF2 后停止心跳。
  - **抗 UDP 乱序解析与多标识同服识别**：`status` 输出在网络分包乱序或 `steamid` 丢包时仍可完整收录队友、维持同一对局连续不拆局。
  - **手动 / 备用通道（控制台日志 + 游戏内热键）**：实时监听 `tf/console.log`，按设定的热键（默认 `INS`，可选 `PGUP`/`PGDN`/`HOME`/`END`/`DEL`）即可随时手动记录。
- **四视图名录与本地/云端分离评价体系**：
  - 顶部主栏切换 **当前对局**（实时同局真人队友与当前计数资格）、**历史名录**（汇总已达标对局）、**按日查询**（按本地日期查看当天同玩队友与任务明细）与 **队友评价**（集中管理红/橙/黄/绿本地评价与可选云端分级，支持分级筛选、JSON/CSV 导出与 JSON 合并导入）。
  - **本地评价与云端评价彻底分离**：本地评价（红 / 橙 / 黄 / 绿 + 自定义原因与快捷短语）100% 离线保存、不触发网络请求；**云端评价**拥有独立菜单与弹窗，打开前自动验证访问令牌与评价身份（新注册无身份账号仅可同步分级库，禁止提交评价），直接针对队友 `SteamID64` 提交正面/负面评价、理由与负面观察期（永久 / 30 / 90 / 180 天），不再批量上传未评价路人或地图/任务轨迹。清空对局历史或删除单人记录时保留已保存的评价。
  - **红/橙风险进局预警弹窗与 TF2 MvM 音效**：当红、橙风险等级队友出现在当前对局时，通过 Windows 原生通知弹窗提醒（不抢占游戏焦点、同局每人限提醒 1 次、可自定义标题/正文模板及 `{player}/{level}/{reason}/{source}/{map}` 变量，可随时关闭）；默认离线从本机 TF2 `tf2_sound_misc_dir.vpk` 提取经典 MvM 警报音效（缺失时自动使用内置无版权合成警示音兜底），并支持上传自定义 `.wav / .mp3` 音频、调节音量与试听。
  - **可选云端分级同步（默认关闭，按云端时间判断更新）**：可在「预警与云端设置」中手动开启并配置自建云端服务地址与访问令牌（DPAPI 加密），支持一键验证令牌身份与浏览器直达云端注册页；同步判定以云端快照 UTC 时间戳与服务地址为准，兼容云端重建降版、回滚备份与换服场景。列表展示本地评价优先（悬停同时查看云端参考），预警默认取更高风险并提供「本地评价覆盖云端预警」开关。
  - **自动同步本机 Steam 好友**：直接从本地 Steam 配置（`userdata/<AccountID>/config/localconfig.vdf`）读取当前账号的好友列表，无需联网或 API Key，在所有界面、详情弹窗与导出报表中醒目标出「★ 好友」徽章，并支持一键勾选「仅看 Steam 好友」筛选。
  - **任务难度高着重标出**：自动识别任务名中的 `NORM / INT / ADV / EXP / MAS / CLICK` 难度关键词，在当前对局栏、队友详情弹窗「任务」列与 HTML 导出报表中以高对比度双主题徽章醒目标出。
  - 支持 `Ctrl+F` 实时搜索（昵称 / SteamID64 / 地图 / 难度 / 评价原因与分级）、`Esc` 清空、任意列点击排序，以及 **HTML 离线可视化报表**、**美化 Excel（`.xlsx`）** 与 **UTF-8 BOM CSV** 导出。
- **TF2 MvM 工业双主题、自动更新与轻量托盘**：
  - 双端统一升级 **真 · TF2 MvM 工业双主题**——支持 **跟随 Windows 系统 / 深色（MvM 升级站枪铁终端）/ 浅色（Mann Co. 战地执勤票据）** 一键切换与 GPU 快照交叠渐进过渡动画，硬朗工业倒角与立体厚底按压按钮同步覆盖客户端与云端 Web 管理台。
  - **GitHub Releases 双通道自动更新**：支持启动静默检查、点击顶栏版本号手动检查、跳过版本、SHA-256 与 PE 文件头校验，内置 **GitHub API 限流（403/429）网页 302 + `SHA256SUMS.txt` 自动免限流兜底通道**、**失效代理自动回退直连**，以及带 `.bak` 备份与失败自动回滚的一键原地更新。
  - 原生 Win32 托盘图标实现（零 WinForms 依赖），关闭窗口自动最小化至托盘；配置向导支持默认关闭的开机自启动（静默驻留托盘）。
- **独立云端管理评价平台（开源可自建）**：
  - 仓库内 `cloud-admin/` 提供配套的独立 .NET 9 + SQLite Web 管理台，支持 **Steam OpenID 2.0 网页登录与防滥用注册**（1 个 `SteamID64` 唯一绑定 1 账号，新注册默认无评价身份、仅可生成只读同步令牌）、制作者 / 运营者 / 管理员 / 评价者多身份最高权重、滑条调权实时预览、正负相抵定级、严格独立人头「可靠玩家」、观察期自动到期与一键熔断保护。
  - 新增 **制作者/运营者多选批量管理**（成员批量授衔/撤衔/禁用，玩家池批量评价/撤销/清除覆盖/删除）、**管理员及以上批量导出**（备份 JSON / 快照 JSON / 防公式注入 UTF-8 BOM CSV）与 **运营者及以上双模式批量导入**（完整备份还原 + 外部名单覆盖，含事务回滚预览），并彻底解除地图/任务强绑定，支持直接评价任意 `SteamID64`。
  - 详细部署与使用教程见 **[云端评价管理平台部署与使用教程](docs/CLOUD_ADMIN_GUIDE.md)**。
- **隐私安全、兼容 VAC**：
  - 所有本地配置、评价与 SQLite 数据库仅存于 `%LOCALAPPDATA%\Tf2MvmTracker`，RCON 密码与可选云端访问令牌均使用 Windows DPAPI 加密保存；默认关闭云端分级获取，绝不擅自上传用户数据。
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
- **地图数计数规则**：已知波次的多波任务须严格过半，例如 6 波任务到第 4 波。w666 和单波任务须满 20 分钟，未知波次任务须满 5 分钟。任务通关可直接达标。达标后，本局遇到的每位队友各计一次。
- **对局边界**：未达标时换任务、换图、换服或断开会丢弃本局待计数记录。软件重启后 20 分钟内回到同服同图，且最近一次已入库对局仍匹配时，续接该对局。
- **任务名称**：界面和 HTML 报表会去掉任务名前的地图前缀并将下划线换成空格。数据库保留原始任务名。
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
| 轻量版（推荐） | `publish\win-x64-lite\Tf2MvmTracker.exe` | 2.94 MB | 体积小巧、启动快；需已安装 [.NET 9 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/9.0) |
| 独立版 | `publish\win-x64\Tf2MvmTracker.exe` | 58.34 MB | 内含压缩后的 .NET 运行时，未装运行环境时开箱即用 |

> 若需发布到自定义目录，可执行 `.\publish.bat <输出目录>`。

---

## 目录结构

```text
src/Tf2MvmTracker/
├── Assets/                  # 多尺寸 app.ico 与 128px emblem.png
├── Models/                  # 配置、status 快照、队友名录、难度、分级评价与更新模型
├── Services/                # 对局计数、RCON、日志监听、SQLite、主题、VPK音效、预警、云端同步、自动更新与导出
├── Themes/                  # 深色（Mann Co. Foundry）与浅色（Mann Co. Archive）动态色板
├── Views/                   # 配置向导、队友详情、评价弹窗、预警与云端设置、软件更新与日历样式
├── App.xaml                 # 主题样式、分级与难度徽章及全局控件模板
└── MainWindow.*             # 四视图名录、搜索、排序、分级评价、预警与自动更新调度
tests/Tf2MvmTracker.Tests/   # 244 项离线单元测试（计数、抗乱序与多标识同服、死代理回退、MvM双主题对比度、难度、免限流更新、分离与批量评价、防自评、VPK与导出）
cloud-admin/                 # 开源独立云端评价管理平台（.NET 9 Web API + SQLite + MvM工业风管理台 + 56 项集成测试）
docs/CLOUD_ADMIN_GUIDE.md    # 云端评价管理平台自建部署与使用教程（Windows / Linux / Caddy HTTPS）
```

---

## 开源协议

本项目基于 [MIT License](LICENSE) 开源。
