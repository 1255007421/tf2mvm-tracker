# TF2 MvM 云端评价管理平台 · 部署与使用教程

`cloud-admin/` 是 **TF2 MvM 队友记录器** 配套的开源独立云端服务（.NET 9 + SQLite + 零外部 CDN 原生 Web 管理台），供社区服主、管理员与开黑团队自建共享队友分级库。

> **隐私与合规原则**：客户端默认关闭云端分级获取，且不内置任何第三方服务器地址；普通玩家仅在自愿填写自建服务地址并手动开启开关后，才会同步云端分级库。对外同步接口绝不暴露任何投票人身份信息。

---

## 一、核心特性与规则说明

1. **严禁手输 SteamID（防网暴与恶意刷黑）**
   - Web 管理台全站不提供任何手动输入 SteamID 的入口。
   - 玩家候选池的唯一来源是持权成员通过桌面客户端上报的真实 `mvm_` 同局队友记录（`POST /api/client/sightings`）；后端强校验目标必须在真实对局池中存在才允许投票，且禁止自评。
   - 客户端上传时若已附带本地分级（红 / 橙 / 黄 → 负面，绿 → 正面），后端自动折算为该成员的一票（后台可随时修改或撤销）。

2. **多身份最高权重与制作者滑条调权**
   - 内置 4 种身份与默认权重：**制作者（3.0）/ 服主（3.0）/ 管理员（2.0）/ 评价者（1.0）**。
   - 单账号可赋予多个身份，计算权重时**只取最高身份权重**。
   - **仅制作者**可在「权重与发布台」通过 `0.5 ~ 10.0`（步长 `0.5`）可拖动滑条调节身份权重与高级阈值，拖动时实时预览受影响玩家数量与各等级增减（`Δ`），点击「保存权重并发布新版本」后全库重算并递增分级库版本号。

3. **正负相抵定级与「可靠玩家」认定**
   - 评价二选一「正面 / 负面」，按评价者最高身份权重累加，**正负直接相抵**后按默认阈值定级：
     - 净负面 `≥ 8` → **红（高危，触发客户端弹窗预警）**
     - `5 ≤ 净负面 < 8` → **橙（风险，触发客户端弹窗预警）**
     - `2 ≤ 净负面 < 5` → **黄（注意）**
     - 净负面 `< 2` 或普通正面 → **绿（正常 / 良好）**
     - 净正面 `≥ 12` 且独立正面投票人中严格包含 **≥ 2 名管理员 + ≥ 1 名服主或制作者**（每人仅占 1 名额，不重复占位）→ **`★ 可靠玩家`**
   - **观察期（有效期）**：负面评价默认永久有效，提交时可选设 `30 / 90 / 180 天` 观察期，到期后自动失效并触发重算。
   - **同局集中提醒**：若某玩家收到 ≥ 2 条有效负面评价且全部来自同一场对局，后台自动标出 `⚠ 同局集中评价` 提醒服主复核。

4. **权限边界与一键熔断保护**
   - **制作者**：管理全部角色、权重滑条、定级阈值、置顶对外原因与「仅限持令牌拉取」开关。
   - **服主**：可协助创建与管理下级「评价者」账号、轮换其令牌、查看审计日志与设置置顶对外原因。
   - **一键熔断**：禁用任意成员账号后，立即吊销其 Web 会话与客户端 API Token，其全部历史投票即刻失效并自动重算递增版本号。

---

## 二、方式 A：Windows 本机一键试跑

适合先在自己电脑体验管理台或局域网联调：

1. 安装 [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)。
2. 进入 `cloud-admin` 目录，双击运行 `start.bat`（默认监听 `http://127.0.0.1:5280`）。
3. 浏览器打开 `http://127.0.0.1:5280`，按页面提示创建首位 **制作者** 账号，并复制保存一次性弹出的 `tf2mvm_...` 客户端 API Token。

---

## 三、方式 B：Linux 云服务器正式部署（含自动免费 HTTPS）

以下以 **Ubuntu / Debian** 或 **Oracle Linux**（支持 ARM64 如甲骨文 Ampere，及常规 x86_64）配合 **Caddy 自动 HTTPS** 为例。

### 1. 准备域名与放行防火墙（TCP 80 / 443）
- 将你的域名（或免费的 [DuckDNS](https://www.duckdns.org) 二级域名，如 `your-name.duckdns.org`）A 记录指向服务器公网 IP。
- **云厂商安全组 / 安全列表**：放行入站 **TCP `80` 与 `443`**（**不要**对外开放 `5280`，由本机 Caddy 内部转发最安全）。
- **服务器系统内部防火墙**：
  - **Ubuntu（特别是甲骨文默认 iptables 镜像）**，请先用 `sudo iptables -L INPUT -n --line-numbers` 确认 `REJECT` 规则所在行号，并将 `80 / 443` 插入到 `REJECT` **之前**：
    ```bash
    # 假设 REJECT 在第 5 行（按实际行号调整）：
    sudo iptables -I INPUT 5 -m state --state NEW -p tcp --dport 80 -j ACCEPT
    sudo iptables -I INPUT 5 -m state --state NEW -p tcp --dport 443 -j ACCEPT
    sudo netfilter-persistent save 2>/dev/null || sudo iptables-save | sudo tee /etc/iptables/rules.v4 >/dev/null
    ```
  - **Oracle Linux / Rocky / CentOS**：
    ```bash
    sudo firewall-cmd --permanent --add-service=http
    sudo firewall-cmd --permanent --add-service=https
    sudo firewall-cmd --reload
    ```

### 2. 下载 Release 压缩包并安装 .NET 9 运行时
先确认服务器 CPU 架构：
```bash
uname -m
# aarch64 -> 下载 linux-arm64.tar.gz
# x86_64  -> 下载 linux-x64.tar.gz
```

在服务器安装 .NET 9 ASP.NET Core 运行时（约 5 秒）并解压（将下载链接替换为对应架构的 Release `.tar.gz` 地址）：
```bash
# 安装 .NET 9 ASP.NET Core 运行时
curl -sSL https://dot.net/v1/dotnet-install.sh | sudo bash -s -- --channel 9.0 --runtime aspnetcore --install-dir /usr/share/dotnet

# 创建专用系统账号与目录（数据库独立存放在 /var/lib/tf2mvm，升级程序不丢数据）
sudo useradd --system --no-create-home --shell /usr/sbin/nologin tf2mvm 2>/dev/null || true
sudo mkdir -p /opt/tf2mvm-cloud-admin /var/lib/tf2mvm

# 解压已下载或上传的 .tar.gz 包
sudo rm -rf /opt/tf2mvm-cloud-admin/*
sudo tar -xzf ~/tf2mvm-cloud-admin-v2.1.1-linux-arm64.tar.gz -C /opt/tf2mvm-cloud-admin/
sudo chown -R tf2mvm:tf2mvm /opt/tf2mvm-cloud-admin /var/lib/tf2mvm
```

### 3. 配置 `systemd` 后台常驻与防抢注初始化
首次启动前写入环境变量初始化制作者账号（防止公网刚上线时被陌生人抢注），同时配置 `PublicBaseUrl` 以启用公网 Steam OpenID 登录注册：
```bash
sudo tee /etc/tf2mvm-cloud-admin.env >/dev/null <<'EOF'
TF2MVM_INIT_CREATOR_USER=你的制作者用户名
TF2MVM_INIT_CREATOR_PASS=至少8位强密码
PublicBaseUrl=https://mvm.你的域名.com
EOF
sudo chmod 600 /etc/tf2mvm-cloud-admin.env
sudo chown tf2mvm:tf2mvm /etc/tf2mvm-cloud-admin.env

sudo tee /etc/systemd/system/tf2mvm-cloud-admin.service >/dev/null <<'EOF'
[Unit]
Description=TF2 MvM Cloud Admin Platform
After=network.target

[Service]
Type=simple
User=tf2mvm
Group=tf2mvm
WorkingDirectory=/opt/tf2mvm-cloud-admin
EnvironmentFile=-/etc/tf2mvm-cloud-admin.env
ExecStart=/usr/share/dotnet/dotnet /opt/tf2mvm-cloud-admin/Tf2MvmCloudAdmin.dll --urls http://127.0.0.1:5280 --contentRoot /opt/tf2mvm-cloud-admin --DatabasePath /var/lib/tf2mvm/tf2mvm.sqlite
Restart=always
RestartSec=5
UMask=0077

[Install]
WantedBy=multi-user.target
EOF

sudo systemctl daemon-reload
sudo systemctl enable --now tf2mvm-cloud-admin
sleep 2
curl -s http://127.0.0.1:5280/api/tiers/meta; echo ""
```

看到返回 `{"version":0,...}` 即说明启动成功！此时立刻删除明文初始密码文件（账号已加密落盘至 SQLite）：
```bash
sudo rm -f /etc/tf2mvm-cloud-admin.env
```

### 4. 安装 Caddy 并配置自动 HTTPS
- **Ubuntu / Debian 安装 Caddy**：
  ```bash
  sudo apt update && sudo apt install -y debian-keyring debian-archive-keyring apt-transport-https curl
  curl -1sLf 'https://dl.cloudsmith.io/public/caddy/stable/gpg.key' | sudo gpg --dearmor -o /usr/share/keyrings/caddy-stable-archive-keyring.gpg
  curl -1sLf 'https://dl.cloudsmith.io/public/caddy/stable/debian.deb.txt' | sudo tee /etc/apt/sources.list.d/caddy-stable.list
  sudo apt update && sudo apt install -y caddy
  ```
- **Oracle Linux 8 / 9 安装 Caddy**：
  ```bash
  sudo dnf install -y 'dnf-command(copr)'
  sudo dnf copr enable -y @caddy/caddy
  sudo dnf install -y caddy
  ```
- **写入 `Caddyfile`**（锁定 `h1 h2` 避免部分网络拦截 UDP QUIC 导致 `ERR_SSL_PROTOCOL_ERROR`，并将 `your-domain.example` 替换为你的域名）：
  ```bash
  sudo tee /etc/caddy/Caddyfile >/dev/null <<'EOF'
  {
      servers {
          protocols h1 h2
      }
  }

  your-domain.example {
      reverse_proxy 127.0.0.1:5280
  }
  EOF

  sudo systemctl enable --now caddy
  sudo systemctl reload caddy
  ```

等 10~20 秒，浏览器访问 `https://your-domain.example`，用制作者账号密码登录并领取一次性显示的 **`tf2mvm_...` API Token** 即可！

---

## 四、桌面客户端接入指南

### 1. 团队成员（制作者 / 服主 / 管理员 / 评价者）
1. 在桌面客户端进入 **队友评价 → 预警与云端设置**。
2. 勾选 **启用云端分级获取**，填写云端服务地址（如 `https://your-domain.example`），粘贴你的个人 **`tf2mvm_...` 访问令牌** 并保存。
3. 回到 **队友评价** 点击 **上传到云端**（或在评价某队友时勾选「同时上传至云端」），真实遇过的 MvM 队友即会自动进入 Web 管理台候选池。
4. 登录 Web 管理台，在「评价工作台」点选候选人提交正面/负面评价；制作者可在「成员与身份管理」为其他成员发号与生成令牌，在「权重与发布台」调节权重并发布新版本。

### 2. 普通玩家（只读同步分级库）
- 默认情况下分级库为**公开只读**：普通玩家只需在客户端「预警与云端设置」中勾选 **启用云端分级获取** 并填入服务地址（**无需填写访问令牌**），每次启动客户端即可自动检查并拉取最新分级库。
- 如果制作者在后台开启了「**仅限持令牌拉取分级库**」，则仅持有效成员令牌的客户端可拉取同步。

---

## 五、日常升级与备份

- **备份数据库**（建议使用 SQLite 在线备份或停服拷贝）：
  ```bash
  sudo sqlite3 /var/lib/tf2mvm/tf2mvm.sqlite ".backup /var/lib/tf2mvm/backup-$(date +%F).sqlite"
  ```
- **更新程序版本**（不丢失 `/var/lib/tf2mvm` 中的数据）：
  ```bash
  sudo tar -xzf ~/tf2mvm-cloud-admin-新版本.tar.gz -C /opt/tf2mvm-cloud-admin/
  sudo chown -R tf2mvm:tf2mvm /opt/tf2mvm-cloud-admin
  sudo systemctl restart tf2mvm-cloud-admin
  ```

---

## 六、客户端 HTTP 接口契约

| 接口 | 方法 | 访问控制 | 用途 |
| :--- | :--- | :--- | :--- |
| `/api/tiers/meta` | `GET` | 默认公开只读（可切换为需 `X-Api-Token`） | 查询当前云端分级库版本号与条数 |
| `/api/tiers/snapshot` | `GET` | 同上 | 拉取聚合后的分级快照（不含任何投票人信息） |
| `/api/client/sightings` | `POST` | 始终需要有效成员 `X-Api-Token` | 客户端上报真实 MvM 同局队友与可选本地评价 |
