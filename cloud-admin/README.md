# TF2 MvM 云端评价管理平台

独立的 .NET 9、SQLite 和原生 Web 管理台，供 TF2 MvM Tracker 客户端上报对局和同步分级。

## 本机运行

1. 安装 .NET 9 SDK，在本目录双击 `start.bat`，打开 `http://127.0.0.1:5280`。
2. 在首次初始化页面创建制作者账号。保存一次性显示的客户端 API Token。
3. 在客户端「预警与云端设置」中填入 `http://127.0.0.1:5280` 和 Token。上报 MvM 对局后，就能在「评价工作台」选取候选玩家。客户端上报的红、橙、黄会录为负面评价，绿会录为正面评价。无本地分级或携带其他分级的记录只进入候选池。单次最多处理前 200 条记录。
4. 在「成员与身份管理」创建团队成员。禁用会撤销该账号的会话和 Token，并立即重新计算分级。重新启用会恢复仍有效的历史评价，客户端需生成新 Token。

本地数据库位于 `data/tf2mvm.sqlite`。启动时自动建库。首次运行可在受控启动环境注入 `TF2MVM_INIT_CREATOR_USER` 与 `TF2MVM_INIT_CREATOR_PASS`。环境初始化的制作者首次登录时领取 Token。已初始化的数据库会保留现有账号。

服务根据成员令牌和记录字段接收客户端上报。接口未接入游戏服务器提供的独立对局证明。完全相同的上报可安全重试，早于当前投票关联对局的上报不会覆盖该投票。

## 客户端接口

| 接口 | 访问方式 |
| --- | --- |
| `GET /api/client/me` | 需要有效成员的 `X-Api-Token`，返回账号身份、角色与 `CanVote` |
| `POST /api/client/votes` | 需要具备评价身份（非 `Role.None`）的 `X-Api-Token`，直接对 `SteamID64` 提交云端评价 |
| `POST /api/client/votes/batch` | 需要具备评价身份的 `X-Api-Token`，单次最多批量提交 5000 条云端评价 |
| `DELETE /api/client/votes/{id}` | 需要具备评价身份（非 `Role.None`）的 `X-Api-Token`，撤销本人评价 |
| `POST /api/client/sightings` | 兼容旧版对局上报，需要具备评价身份的 `X-Api-Token` |
| `GET /api/tiers/meta` | 默认公开只读。制作者开启令牌模式后需要 `X-Api-Token`（`Role.None` 只读令牌可用） |
| `GET /api/tiers/snapshot` | 与 meta 使用同一访问规则 |

### Steam OpenID 登录、个人资料与批量管理（v2.1.1）
- **Steam OpenID 2.0 注册/登录与绑定**：支持通过 `/api/auth/steam/start` 绑定唯一 `SteamID64` 并自动拉取公开 Steam 昵称作为默认显示名；老密码账号可在个人区绑定 Steam（`mode=bind`），所有登录用户支持自行修改显示名与用户名（`PUT /api/auth/profile`）。公网/反代部署时须配置 `PublicBaseUrl`（如 `https://mvm.example.com`）；未配置时仅允许本机环回地址。
- **成员列表与账号删除**：评价者及以上可只读查看成员列表与已绑定成员的 Steam 主页；制作者 / 运营者支持单条与批量删除成员（同步清理其投票与外键并重算分级、保留审计日志）。
- **批量处理与导入导出**：批量操作单次上限提升至 **5000 条**（含成员批量授衔/撤衔/禁用/删除、玩家池批量投票/撤销/清覆盖/删除与客户端批量直评）；管理员及以上支持导出备份 JSON、快照 JSON 与防公式注入 UTF-8 BOM CSV；运营者及以上支持完整备份还原与外部名单覆盖两种导入模式（均支持事务回滚预览）。

同步接口使用 camelCase JSON，SteamID64 为整数，分级为 `Red`、`Orange`、`Yellow`、`Green`、`Reliable`。成员、投票人明细和审计信息只能从鉴权后的管理台访问。查看同步快照的人可以看到聚合分级及其对外原因。

## 服务器部署

```powershell
dotnet publish src/Tf2MvmCloudAdmin/Tf2MvmCloudAdmin.csproj -c Release -o publish
Set-Location publish
dotnet Tf2MvmCloudAdmin.dll --urls http://127.0.0.1:5280 --DatabasePath "D:/tf2mvm-data/tf2mvm.sqlite"
```

在服务器上把数据库路径替换为服务账号可写的本地持久目录。通过同机 HTTPS 反向代理公开服务地址，设置转发头 `X-Forwarded-Proto: https`，以便应用设置 Secure 会话 Cookie。首次部署可先在回环地址初始化账号，或通过服务管理器注入初始化变量，再接通代理。对于只向团队成员开放的实例，在「权重与发布台」开启「仅限持令牌拉取分级库」。备份时可使用 SQLite 在线备份工具，或先停服务再备份数据库及同目录的 WAL 文件。

## 构建与测试

在解决方案目录运行 `dotnet build` 与 `dotnet test`。HTTP 集成测试使用随机回环端口和独立临时 SQLite 文件。

