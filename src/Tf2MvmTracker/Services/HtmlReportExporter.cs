using System.Globalization;
using System.Net;
using System.Text;
using Tf2MvmTracker.Models;

namespace Tf2MvmTracker.Services;

public static class HtmlReportExporter
{
    public static void Write(
        string path,
        IEnumerable<TeammateRecord> players,
        IReadOnlyDictionary<long, IReadOnlyList<TeammateEncounter>>? encounters = null,
        DateOnly? day = null)
    {
        var list = players.ToList();
        var exportedAt = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        var totalMaps = list.Sum(player => player.MatchCount);
        var maps = day.HasValue && encounters is not null
            ? list.SelectMany(player => encounters.TryGetValue(player.SteamId64, out var history)
                ? history.Select(item => item.Map) : [player.LastMap])
            : list.Select(player => player.LastMap);
        var distinctMaps = maps
            .Where(map => !string.IsNullOrWhiteSpace(map))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();

        var sb = new StringBuilder(16_384);
        var title = day is { } date ? $"TF2 MvM 队友名录 · {date:yyyy-MM-dd}" : "TF2 MvM 队友名录";
        sb.Append($$"""
<!DOCTYPE html>
<html lang="zh-CN" data-theme="dark">
<head>
<meta charset="UTF-8">
<meta name="viewport" content="width=device-width, initial-scale=1.0">
<title>{{title}}</title>
<style>
  :root {
    --canvas: #17140f;
    --surface: #221e19;
    --surface-alt: #27221c;
    --surface-hover: #322b23;
    --header: #1c1915;
    --ink: #f3ece0;
    --ink-2: #d6cbbb;
    --muted: #a79a8a;
    --border: #3d352d;
    --border-strong: #5e5246;
    --accent: #f2a33a;
    --accent-soft: #3b2d1b;
    --accent-border: #7d5a2a;
    --blu: #8fb4d9;
    --blu-soft: #1f2a35;
    --blu-border: #3f5872;
    --friend: #7bd389;
    --friend-soft: #1e3122;
    --friend-border: #3d6b47;
    --steam-id: #b9cde0;
    --btn-bg: #2a251f;
    --input-bg: #12100c;
  }
  [data-theme="light"] {
    --canvas: #f4f1ea;
    --surface: #ffffff;
    --surface-alt: #faf8f3;
    --surface-hover: #f2ebe0;
    --header: #efe9de;
    --ink: #1e1913;
    --ink-2: #463c31;
    --muted: #706354;
    --border: #ddd4c7;
    --border-strong: #bfb2a0;
    --accent: #c77610;
    --accent-soft: #fdf2e0;
    --accent-border: #e5bd82;
    --blu: #1e5a96;
    --blu-soft: #eaf2fb;
    --blu-border: #b3cde8;
    --friend: #1d6f35;
    --friend-soft: #e9f7ed;
    --friend-border: #9bd3aa;
    --steam-id: #274f78;
    --btn-bg: #f6f3ed;
    --input-bg: #ffffff;
  }
  * { box-sizing: border-box; }
  body {
    margin: 0;
    font-family: "Microsoft YaHei UI", "Segoe UI", system-ui, sans-serif;
    background: var(--canvas);
    color: var(--ink);
    line-height: 1.5;
  }
  .hazard {
    height: 5px;
    background: repeating-linear-gradient(
      -45deg,
      #f2a33a 0 9px,
      #1e1a15 9px 18px
    );
  }
  .wrap {
    max-width: 1180px;
    margin: 0 auto;
    padding: 24px 20px 36px;
  }
  .topbar {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    justify-content: space-between;
    gap: 14px;
    margin-bottom: 18px;
  }
  .brand {
    display: flex;
    align-items: center;
    gap: 12px;
  }
  .logo {
    width: 44px;
    height: 44px;
    flex: none;
  }
  .title-row {
    display: flex;
    align-items: center;
    gap: 10px;
    flex-wrap: wrap;
  }
  h1 {
    margin: 0;
    font-size: 22px;
    font-weight: 700;
    letter-spacing: 0.3px;
  }
  .badge {
    font-size: 11px;
    font-weight: 700;
    letter-spacing: 0.8px;
    padding: 2px 7px;
    border-radius: 4px;
    background: var(--accent-soft);
    border: 1px solid var(--accent-border);
    color: var(--accent);
  }
  .sub {
    margin: 3px 0 0;
    font-size: 12.5px;
    color: var(--muted);
  }
  .top-actions {
    display: flex;
    gap: 8px;
  }
  .btn {
    appearance: none;
    border: 1px solid var(--border-strong);
    background: var(--btn-bg);
    color: var(--ink);
    border-radius: 6px;
    padding: 7px 13px;
    font-size: 13px;
    cursor: pointer;
    font-family: inherit;
    transition: background .12s, border-color .12s;
  }
  .btn:hover { background: var(--surface-hover); border-color: var(--accent); }
  .stats {
    display: grid;
    grid-template-columns: repeat(auto-fit, minmax(180px, 1fr));
    gap: 12px;
    margin-bottom: 14px;
  }
  .stat {
    background: var(--surface);
    border: 1px solid var(--border);
    border-radius: 8px;
    padding: 12px 15px;
  }
  .stat-label {
    font-size: 12px;
    color: var(--muted);
    margin-bottom: 4px;
  }
  .stat-val {
    font-size: 21px;
    font-weight: 700;
    color: var(--accent);
    font-variant-numeric: tabular-nums;
  }
  .stat-val.mono {
    font-family: "Cascadia Mono", Consolas, monospace;
    font-size: 15px;
    color: var(--ink);
    padding-top: 4px;
  }
  .toolbar {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    justify-content: space-between;
    gap: 10px;
    background: var(--surface);
    border: 1px solid var(--border);
    border-radius: 8px;
    padding: 11px 14px;
    margin-bottom: 14px;
  }
  .search-wrap {
    flex: 1 1 280px;
    max-width: 460px;
    position: relative;
  }
  .search-wrap input {
    width: 100%;
    padding: 8px 34px 8px 12px;
    border-radius: 6px;
    border: 1px solid var(--border-strong);
    background: var(--input-bg);
    color: var(--ink);
    font-size: 13.5px;
    font-family: inherit;
    outline: none;
  }
  .search-wrap input:focus { border-color: var(--accent); }
  .clear-btn {
    position: absolute;
    right: 6px;
    top: 50%;
    transform: translateY(-50%);
    border: none;
    background: transparent;
    color: var(--muted);
    font-size: 16px;
    cursor: pointer;
    display: none;
    padding: 2px 6px;
  }
  .count-pill {
    font-size: 12.5px;
    font-weight: 600;
    padding: 4px 12px;
    border-radius: 13px;
    background: var(--accent-soft);
    border: 1px solid var(--accent-border);
    color: var(--accent);
  }
  .card {
    background: var(--surface);
    border: 1px solid var(--border);
    border-radius: 8px;
    overflow: hidden;
  }
  .table-scroll {
    overflow-x: auto;
  }
  table {
    width: 100%;
    border-collapse: collapse;
    min-width: 820px;
  }
  th, td {
    padding: 11px 12px;
    text-align: left;
    border-bottom: 1px solid var(--border);
    vertical-align: middle;
  }
  th {
    background: var(--header);
    color: var(--muted);
    font-size: 12.5px;
    font-weight: 600;
    user-select: none;
    white-space: nowrap;
  }
  th.sortable { cursor: pointer; }
  th.sortable:hover { color: var(--ink); background: var(--surface-hover); }
  th.sort-asc, th.sort-desc { color: var(--accent); }
  th.sort-asc::after { content: " ▲"; font-size: 10px; }
  th.sort-desc::after { content: " ▼"; font-size: 10px; }
  tbody tr:nth-child(even) { background: var(--surface-alt); }
  tbody tr:hover { background: var(--surface-hover); }
  .name {
    font-weight: 600;
    max-width: 240px;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }
  .mono {
    font-family: "Cascadia Mono", Consolas, monospace;
    font-size: 12.5px;
    white-space: nowrap;
  }
  .sid { color: var(--steam-id); }
  .time-muted { color: var(--muted); }
  .num-col { text-align: center; }
  .map-pill {
    display: inline-block;
    min-width: 30px;
    padding: 1px 9px;
    border-radius: 4px;
    background: var(--accent-soft);
    border: 1px solid var(--accent-border);
    color: var(--accent);
    font-weight: 700;
    font-size: 13px;
    text-align: center;
  }
  .friend-pill {
    display: inline-block;
    padding: 1px 6px;
    margin-right: 6px;
    border-radius: 4px;
    background: var(--friend-soft);
    border: 1px solid var(--friend-border);
    color: var(--friend);
    font-weight: 600;
    font-size: 11px;
    vertical-align: middle;
  }
  .map-name {
    color: var(--ink-2);
    max-width: 180px;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }
  .actions {
    display: flex;
    gap: 6px;
    white-space: nowrap;
  }
  .act {
    display: inline-block;
    text-decoration: none;
    font-size: 12px;
    font-weight: 600;
    padding: 4px 10px;
    border-radius: 5px;
    border: 1px solid var(--border-strong);
    background: var(--btn-bg);
    color: var(--ink-2);
    cursor: pointer;
    font-family: inherit;
  }
  .act:hover { border-color: var(--accent); color: var(--ink); }
  .act-web {
    background: var(--accent-soft);
    border-color: var(--accent-border);
    color: var(--accent);
  }
  .act-steam {
    background: var(--blu-soft);
    border-color: var(--blu-border);
    color: var(--blu);
  }
  .detail-row { display: none; background: var(--header) !important; }
  .detail-row.open { display: table-row; }
  .detail-cell { padding: 10px 16px 14px 24px; }
  .sub-table {
    width: 100%;
    min-width: 0;
    border-collapse: collapse;
    font-size: 12.5px;
    border: 1px solid var(--border);
    border-radius: 6px;
    overflow: hidden;
  }
  .sub-table th, .sub-table td {
    padding: 6px 10px;
    border-bottom: 1px solid var(--border);
  }
  .sub-table th { background: var(--surface); color: var(--muted); font-size: 11.5px; }
  .sub-table tr:last-child td { border-bottom: none; }
  .difficulty {
    display: inline-block;
    margin-inline-end: 0.5em;
    padding: 0 5px;
    border: 1px solid;
    border-radius: 4px;
    font: 600 10.5px/1.6 "Cascadia Mono", Consolas, monospace;
    vertical-align: baseline;
  }
  .diff-norm { color: #235D52; background: #E5F3EE; border-color: #A5CDC0; }
  [data-theme="dark"] .diff-norm { color: #9FE0CA; background: #20352F; border-color: #487263; }
  .diff-int { color: #18588B; background: #E6F2FC; border-color: #A8CBEA; }
  [data-theme="dark"] .diff-int { color: #A4D5FF; background: #203449; border-color: #45688B; }
  .diff-adv { color: #805006; background: #FCEDD4; border-color: #DFBC7B; }
  [data-theme="dark"] .diff-adv { color: #FFD17E; background: #432F19; border-color: #896639; }
  .diff-exp { color: #9A391E; background: #FCEBE3; border-color: #E5AC98; }
  [data-theme="dark"] .diff-exp { color: #FFAD91; background: #492A20; border-color: #975642; }
  .diff-mas { color: #9C243A; background: #FAE7EB; border-color: #DFA1AD; }
  [data-theme="dark"] .diff-mas { color: #FFA6AD; background: #4A232B; border-color: #994D59; }
  .diff-click { color: #84216E; background: #F8E7F5; border-color: #D6A0CB; }
  [data-theme="dark"] .diff-click { color: #FAB3EF; background: #432444; border-color: #8D518B; }
  .empty {
    padding: 44px 20px;
    text-align: center;
    color: var(--muted);
    font-size: 14px;
  }
  .toast {
    position: fixed;
    right: 20px;
    bottom: 20px;
    background: var(--accent);
    color: #1e1407;
    font-weight: 700;
    font-size: 13px;
    padding: 8px 14px;
    border-radius: 6px;
    opacity: 0;
    transform: translateY(8px);
    pointer-events: none;
    transition: opacity .18s, transform .18s;
  }
  .toast.show { opacity: 1; transform: translateY(0); }
  @media print {
    :root, [data-theme="dark"] {
      --canvas: #fff; --surface: #fff; --surface-alt: #f8f8f8; --header: #eee;
      --ink: #111; --ink-2: #333; --muted: #555; --border: #ccc; --accent: #9a5b0a;
      --accent-soft: #fff6e6; --accent-border: #d8a657; --steam-id: #222;
    }
    .toolbar, .top-actions, .actions, th:last-child, td:last-child { display: none !important; }
    [data-theme] .difficulty { color: var(--ink); background: transparent; border-color: var(--border); }
    .wrap { padding: 12px; }
  }
</style>
</head>
<body>
<div class="hazard"></div>
<div class="wrap">
  <div class="topbar">
    <div class="brand">
      <svg class="logo" viewBox="0 0 40 40" aria-hidden="true">
        <rect x="1" y="1" width="38" height="38" rx="8" fill="#2b251f" stroke="#5e5246" stroke-width="1.5"/>
        <path fill="#f2a33a" d="M16.28,8.56 L16.78,4.72 L23.22,4.72 L23.72,8.56 L25.88,9.46 L28.95,7.10 L33.50,11.65 L31.14,14.72 L32.04,16.88 L35.88,17.38 L35.88,23.82 L32.04,24.32 L31.14,26.48 L33.50,29.55 L28.95,34.10 L25.88,31.74 L23.72,32.64 L23.22,36.48 L16.78,36.48 L16.28,32.64 L14.12,31.74 L11.05,34.10 L6.50,29.55 L8.86,26.48 L7.96,24.32 L4.12,23.82 L4.12,17.38 L7.96,16.88 L8.86,14.72 L6.50,11.65 L11.05,7.10 L14.12,9.46 Z"/>
        <circle cx="20" cy="20.6" r="8.4" fill="#1b1713"/>
        <rect x="13.8" y="18.8" width="12.4" height="3.6" rx="1.8" fill="#ffe3a8"/>
      </svg>
      <div>
        <div class="title-row">
          <h1>{{title}}</h1>
          <span class="badge">MANN CO.</span>
        </div>
        <p class="sub">离线可视化报表 · 支持实时搜索、点击表头排序与一键打开 Steam 主页</p>
      </div>
    </div>
    <div class="top-actions">
      <button class="btn" id="themeBtn" type="button">切换浅色</button>
      <button class="btn" type="button" onclick="window.print()">打印 / 存为 PDF</button>
    </div>
  </div>

  <div class="stats">
    <div class="stat"><div class="stat-label">队友总数</div><div class="stat-val">
""");
        sb.Append(list.Count.ToString(CultureInfo.InvariantCulture));
        sb.Append("""
</div></div>
    <div class="stat"><div class="stat-label">累计地图人次</div><div class="stat-val">
""");
        sb.Append(totalMaps.ToString(CultureInfo.InvariantCulture));
        sb.Append("""
</div></div>
    <div class="stat"><div class="stat-label">涉及 MvM 地图</div><div class="stat-val">
""");
        sb.Append(distinctMaps.ToString(CultureInfo.InvariantCulture));
        sb.Append("""
</div></div>
    <div class="stat"><div class="stat-label">导出时间</div><div class="stat-val mono">
""");
        sb.Append(exportedAt);
        sb.Append("""
</div></div>
  </div>

  <div class="toolbar">
    <div class="search-wrap">
      <input id="q" type="text" placeholder="搜索昵称、SteamID64 或最近地图… (Ctrl+F)" autocomplete="off" />
      <button id="clearBtn" class="clear-btn" type="button" title="清空搜索">×</button>
    </div>
    <div class="count-pill" id="countPill">
""");
        sb.Append(list.Count.ToString(CultureInfo.InvariantCulture));
        sb.Append($$"""
 位队友</div>
  </div>

  <div class="card">
    <div class="table-scroll">
      <table id="roster">
        <thead>
          <tr>
            <th class="sortable" data-col="0" data-type="text">昵称</th>
            <th class="sortable" data-col="1" data-type="text">SteamID64</th>
            <th class="sortable num-col" data-col="2" data-type="num">{{(day.HasValue ? "当天地图数" : "地图数")}}</th>
            <th class="sortable" data-col="3" data-type="text">{{(day.HasValue ? "当天地图与任务" : "最近地图")}}</th>
            <th class="sortable sort-desc" data-col="4" data-type="text">{{(day.HasValue ? "当天最近" : "最近遇到")}}</th>
            <th class="sortable" data-col="5" data-type="text">{{(day.HasValue ? "当天起始" : "首次遇到")}}</th>
            <th>Steam 主页 · 更多</th>
          </tr>
        </thead>
        <tbody id="tbody">
""");

        foreach (var player in list)
        {
            var nick = WebUtility.HtmlEncode(player.Nickname);
            var sid = player.SteamId64.ToString(CultureInfo.InvariantCulture);
            var map = WebUtility.HtmlEncode(player.MapSummary);
            var friend = player.IsFriend ? "<span class=\"friend-pill\" title=\"Steam 好友\">★ 好友</span>" : "";
            var lastSeen = player.LastSeen.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            var firstSeen = player.FirstSeen.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            var count = player.MatchCount.ToString(CultureInfo.InvariantCulture);
            var webUrl = WebUtility.HtmlEncode(player.ProfileUrl);
            var steamUrl = WebUtility.HtmlEncode(player.SteamUrl);
            var hasHistory = encounters is not null && encounters.TryGetValue(player.SteamId64, out var history) && history.Count > 0;
            var moreBtn = hasHistory ? $"<button class=\"act\" type=\"button\" data-more=\"{sid}\">更多</button>" : "";

            sb.Append($"          <tr class=\"player-row\" data-sid=\"{sid}\">");
            sb.Append($"<td class=\"name\" title=\"{nick}\">{friend}{nick}</td>");
            sb.Append($"<td class=\"mono sid\">{sid}</td>");
            sb.Append($"<td class=\"num-col\" data-val=\"{count}\"><span class=\"map-pill\">{count}</span></td>");
            sb.Append($"<td class=\"map-name\" title=\"{map}\">{map}</td>");
            sb.Append($"<td class=\"mono\">{lastSeen}</td>");
            sb.Append($"<td class=\"mono time-muted\">{firstSeen}</td>");
            sb.Append($"<td><div class=\"actions\"><a class=\"act act-web\" href=\"{webUrl}\" target=\"_blank\" rel=\"noopener noreferrer\">网页</a><a class=\"act act-steam\" href=\"{steamUrl}\">Steam</a><button class=\"act\" type=\"button\" data-copy=\"{webUrl}\">复制</button>{moreBtn}</div></td>");
            sb.AppendLine("</tr>");

            if (hasHistory)
            {
                sb.Append($"          <tr class=\"detail-row\" data-detail-for=\"{sid}\"><td class=\"detail-cell\" colspan=\"7\">");
                sb.Append("<table class=\"sub-table\"><thead><tr><th>地图</th><th>任务</th><th>时间</th><th>服务器</th></tr></thead><tbody>");
                foreach (var item in encounters![player.SteamId64])
                {
                    var eMap = WebUtility.HtmlEncode(item.Map);
                    var mission = item.ParsedMission;
                    var eMission = WebUtility.HtmlEncode(mission.CleanTitle);
                    var eMissionTitle = WebUtility.HtmlEncode(mission.DisplayName);
                    var label = mission.DifficultyLabel;
                    var badge = label.Length == 0 ? "" : $"<span class=\"difficulty diff-{label.ToLowerInvariant()}\">{label}</span>";
                    var eTime = WebUtility.HtmlEncode(item.TimeRange);
                    var eServer = WebUtility.HtmlEncode(item.ServerDisplay);
                    sb.Append($"<tr><td>{eMap}</td><td title=\"{eMissionTitle}\">{badge}{eMission}</td><td class=\"mono\">{eTime}</td><td class=\"time-muted\">{eServer}</td></tr>");
                }

                sb.AppendLine("</tbody></table></td></tr>");
            }
        }

        sb.Append("""
        </tbody>
      </table>
    </div>
    <div id="emptyMsg" class="empty" style="display:
""");
        sb.Append(list.Count == 0 ? "block" : "none");
        sb.Append("""
">当前没有可显示的队友记录。</div>
  </div>
</div>
<div id="toast" class="toast">已复制 Steam 主页链接</div>
<script>
(() => {
  const tbody = document.getElementById('tbody');
  const rows = Array.from(tbody.querySelectorAll('tr.player-row'));
  const detailsBySid = new Map(Array.from(tbody.querySelectorAll('tr.detail-row')).map((r) => [r.dataset.detailFor, r]));
  const total = rows.length;
  const q = document.getElementById('q');
  const clearBtn = document.getElementById('clearBtn');
  const countPill = document.getElementById('countPill');
  const emptyMsg = document.getElementById('emptyMsg');
  const toast = document.getElementById('toast');
  const themeBtn = document.getElementById('themeBtn');
  let toastTimer = null;

  function showToast(msg) {
    toast.textContent = msg;
    toast.classList.add('show');
    clearTimeout(toastTimer);
    toastTimer = setTimeout(() => toast.classList.remove('show'), 1800);
  }

  function filter() {
    const term = q.value.trim().toLowerCase();
    clearBtn.style.display = q.value.length ? 'block' : 'none';
    let visible = 0;
    for (const tr of rows) {
      const cells = tr.children;
      const hay = (cells[0].textContent + ' ' + cells[1].textContent + ' ' + cells[3].textContent).toLowerCase();
      const hit = !term || hay.includes(term);
      tr.style.display = hit ? '' : 'none';
      const detail = detailsBySid.get(tr.dataset.sid);
      if (detail && !hit) detail.classList.remove('open');
      if (hit) visible++;
    }
    countPill.textContent = term && visible !== total ? `显示 ${visible} / ${total} 位队友` : `${visible} 位队友`;
    emptyMsg.style.display = visible === 0 ? 'block' : 'none';
    emptyMsg.textContent = term ? '没有匹配的队友，请尝试更换关键词。' : '当前没有可显示的队友记录。';
  }

  q.addEventListener('input', filter);
  clearBtn.addEventListener('click', () => { q.value = ''; filter(); q.focus(); });
  document.addEventListener('keydown', (e) => {
    if (e.ctrlKey && e.key.toLowerCase() === 'f') { e.preventDefault(); q.focus(); q.select(); }
    else if (e.key === 'Escape' && document.activeElement === q && q.value) { q.value = ''; filter(); }
  });

  document.querySelectorAll('th.sortable').forEach((th) => {
    th.addEventListener('click', () => {
      const col = Number(th.dataset.col);
      const isNum = th.dataset.type === 'num';
      const asc = !th.classList.contains('sort-asc');
      document.querySelectorAll('th.sortable').forEach((h) => h.classList.remove('sort-asc', 'sort-desc'));
      th.classList.add(asc ? 'sort-asc' : 'sort-desc');
      rows.sort((a, b) => {
        const av = a.children[col].dataset.val ?? a.children[col].textContent.trim();
        const bv = b.children[col].dataset.val ?? b.children[col].textContent.trim();
        const diff = isNum ? (Number(av) - Number(bv)) : av.localeCompare(bv, 'zh-CN');
        return asc ? diff : -diff;
      });
      for (const tr of rows) {
        tbody.appendChild(tr);
        const detail = detailsBySid.get(tr.dataset.sid);
        if (detail) tbody.appendChild(detail);
      }
    });
  });

  tbody.addEventListener('click', async (e) => {
    const moreBtn = e.target.closest('button[data-more]');
    if (moreBtn) {
      const detail = detailsBySid.get(moreBtn.dataset.more);
      if (detail) {
        const opened = detail.classList.toggle('open');
        moreBtn.textContent = opened ? '收起' : '更多';
      }
      return;
    }
    const btn = e.target.closest('button[data-copy]');
    if (!btn) return;
    try {
      await navigator.clipboard.writeText(btn.dataset.copy);
      showToast('已复制 Steam 主页链接');
    } catch {
      prompt('请手动复制链接：', btn.dataset.copy);
    }
  });

  themeBtn.addEventListener('click', () => {
    const root = document.documentElement;
    const isLight = root.getAttribute('data-theme') === 'light';
    root.setAttribute('data-theme', isLight ? 'dark' : 'light');
    themeBtn.textContent = isLight ? '切换浅色' : '切换深色';
  });
})();
</script>
</body>
</html>
""");

        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
    }
}
