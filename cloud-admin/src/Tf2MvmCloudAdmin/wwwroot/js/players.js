import {
  api, badge, button, byId, confirmAction, date, debounce, directionLabel, empty, field, flag, form,
  heading, input, metric, node, notify, pager, panel, params, report, roleBadges, statusLabel, submit,
  table, tierBadge, tierLabel, tierNames
} from './ui.js';
import { canManagePlayers, playerBatch, transferActions } from './batch.js';

const quickReasons = {
  Positive: ['主动沟通', '配合队伍', '熟悉任务机制', '及时支援', '稳定完成任务'],
  Negative: ['挂机不点就绪', '消极参战', '恶意踢人', '干扰队友', '拒绝配合']
};
const difficultyNames = {
  norm: 'NORM', normal: 'NORM', int: 'INT', intermediate: 'INT', adv: 'ADV',
  advanced: 'ADV', exp: 'EXP', expert: 'EXP', mas: 'MAS', master: 'MAS', click: 'CLICK'
};
const difficultyOrder = ['NORM', 'INT', 'ADV', 'EXP', 'MAS', 'CLICK'];

function missionTag(map, mission) {
  let title = mission || '';
  const baseMap = map.replace(/_(?:a|b|rc|v)\d+[a-z]?$/i, '');
  for (const prefix of [map, baseMap]) {
    if (prefix && title.toLowerCase().startsWith(prefix.toLowerCase() + '_')) {
      title = title.slice(prefix.length + 1);
      break;
    }
  }
  const difficulties = title.toLowerCase().split(/[\s_()/\[\]-]+/)
    .map(token => difficultyNames[token.replace(/\d+$/, '')]).filter(Boolean);
  const key = difficultyOrder.findLast(item => difficulties.includes(item));
  return key ? badge(key, key === 'ADV' ? 'orange' : '') : null;
}

function card(player, click, selected) {
  const control = node('button', { type: 'button', class: 'player-card', 'aria-pressed': String(selected) },
    node('span', { class: 'card-head' }, node('span', { class: 'card-title' }, player.nickname || '未知昵称'),
      tierBadge(player.tier)),
    node('span', { class: 'steam' }, player.steamId64),
    node('span', { class: 'row metadata' }, player.map, missionTag(player.map, player.mission), player.mission),
    node('span', { class: 'metadata' }, date(player.seenAt), ' · ', player.serverName || '未知服务器', ' · ', player.reporter),
    player.concentratedSingleMatch ? flag() : null);
  control.addEventListener('click', () => click(player.steamId64).catch(report));
  return control;
}

function statistics(player) {
  return node('div', { class: 'stats' },
    metric('正面权重', player.positiveWeight, 'green'), metric('负面权重', player.negativeWeight, 'red'),
    metric('净分', player.netScore), metric('有效票数', player.voteCount),
    metric('负面涉及对局', player.distinctNegativeMatches));
}

function voteEditor(detail, user, update) {
  const { player, ownVote } = detail;
  if (user?.steamId64 && user.steamId64 === player.steamId64) {
    return node('p', { class: 'muted' }, '不能评价本人自己的 Steam 账号。');
  }
  const selectedDirection = ownVote?.direction || 'Positive';
  const expires = node('select', { name: 'expiresInDays' }, [
    ['0', '永久'], ['30', '30 天'], ['90', '90 天'], ['180', '180 天']
  ].map(([value, label]) => node('option', { value }, label)));
  expires.value = String(Math.max(0, ownVote?.expiresInDays ?? 0));
  if (!expires.value) expires.value = '0';
  const expiryField = field('观察期', expires);
  const reasons = node('div', { class: 'filter-row' });
  const reason = node('textarea', {
    name: 'reason', maxlength: 1000, rows: 4, placeholder: '记录可供其他成员复核的表现'
  }, ownVote?.reason || '');
  function setDirection(direction) {
    expiryField.hidden = direction !== 'Negative';
    reasons.replaceChildren(...quickReasons[direction].map(label => button(label, () => {
      const existing = reason.value.trim();
      if (!existing.split('；').includes(label)) {
        const next = [existing, label].filter(Boolean).join('；');
        if (next.length <= reason.maxLength) reason.value = next;
      }
      reason.focus();
    }, '', { class: 'chip' })));
  }

  const choices = node('div', { class: 'choices' }, ['Positive', 'Negative'].map(direction => {
    const control = input('direction', { type: 'radio', value: direction, checked: direction === selectedDirection });
    control.addEventListener('change', () => setDirection(direction));
    return node('label', { class: 'choice' }, control, directionLabel[direction] + '评价');
  }));
  setDirection(selectedDirection);
  const active = ownVote?.status === 'Active';
  const actions = node('div', { class: 'actions' }, submit(active ? '更新评价' : '提交评价'),
    active ? button('撤销我的评价', () => confirmAction('撤销我的评价', '撤销后会立即重算该玩家的云端分级。', async () => {
      const result = await api('votes/' + player.steamId64, { method: 'DELETE' });
      await update();
      notify('评价已撤销 · v' + result.version);
    }), 'quiet') : null);

  return form([choices, expiryField, reasons, field('原因说明', reason), actions], async data => {
    const direction = data.get('direction');
    const result = await api('votes', { method: 'POST', body: {
      steamId64: player.steamId64, direction, reason: data.get('reason'),
      expiresInDays: direction === 'Negative' ? Number(data.get('expiresInDays')) : 0
    } });
    await update();
    notify('评价已保存 · v' + result.version);
  });
}

export async function workbench(target, { signal, user }) {
  const search = input('nickname', { type: 'search', maxlength: 128 });
  const map = input('map', { type: 'search', maxlength: 128 });
  const mission = input('mission', { type: 'search', maxlength: 160 });
  const list = node('div', { class: 'card-list', 'aria-label': '候选玩家' });
  const panelTitle = node('h2', {}, '快速评价');
  const selectedPanel = node('div', { class: 'stack' }, empty('从候选玩家池选择一名玩家。'));
  const pagerHost = node('div');
  const totalCount = node('span', { class: 'muted small' });
  let page = 1;
  let mine = true;
  let selected;
  let detailRequest = 0;
  let listRequest = 0;
  let cached;

  async function reloadAfterBatch() {
    selected = undefined;
    detailRequest++;
    selectedPanel.replaceChildren(empty('从候选玩家池选择一名玩家。'));
    await loadList();
  }
  const batch = canManagePlayers(user) ? playerBatch(reloadAfterBatch) : null;
  const mineButton = button('我最近遇过的队友', () => changeScope(true));
  const allButton = button('全部候选玩家', () => changeScope(false));
  function changeScope(value) {
    mine = value;
    page = 1;
    mineButton.setAttribute('aria-pressed', String(value));
    allButton.setAttribute('aria-pressed', String(!value));
    return loadList();
  }
  async function loadList() {
    const request = ++listRequest;
    const result = await api('players/candidates' + params({
      mine, q: search.value, map: map.value, mission: mission.value, page
    }), { signal });
    if (request !== listRequest || signal.aborted) return;
    page = result.page;
    cached = result;
    drawCards(result);
    totalCount.textContent = result.total + ' 名玩家';
    pagerHost.replaceChildren(...(result.total > result.pageSize ? [pager(result, next => {
      page = next;
      return loadList();
    })] : []));
  }
  function drawCards(result) {
    batch?.startPage();
    list.replaceChildren(...(result.items.length ? result.items.map(player => {
      const playerCard = card(player, choose, selected === player.steamId64);
      return batch ? node('div', { class: 'selectable-card' },
        batch.checkbox(player.steamId64, player.nickname || player.steamId64), playerCard) : playerCard;
    })
      : [empty(mine ? '暂无符合条件的同玩记录。你也可以查看全部候选玩家。'
        : '暂无符合条件的候选玩家。')]));
    batch?.sync();
  }
  async function choose(steamId) {
    const request = ++detailRequest;
    selected = steamId;
    for (const [index, control] of [...list.querySelectorAll('button')].entries()) {
      control.setAttribute('aria-pressed', String(cached.items[index]?.steamId64 === selected));
    }
    selectedPanel.replaceChildren(node('p', { class: 'muted' }, '正在加载玩家…'));
    const detail = await api('players/' + steamId, { signal });
    if (request !== detailRequest || signal.aborted) return;
    const { player } = detail;
    selectedPanel.replaceChildren(node('div', { class: 'stack-tight' },
      node('div', { class: 'row' }, node('h3', {}, player.nickname || '未知昵称'), tierBadge(player.tier)),
      node('code', { class: 'steam' }, player.steamId64),
      player.concentratedSingleMatch ? flag() : null),
    statistics(player),
    node('p', { class: 'muted small' }, detail.ownVote ?
      '我的评价 · ' + directionLabel[detail.ownVote.direction] + ' · ' + statusLabel[detail.ownVote.status] +
        (detail.ownVote.expiresAt ? ' · 截至 ' + date(detail.ownVote.expiresAt) : '') : '我还没有评价过这名玩家。'),
    voteEditor(detail, user, async () => {
      await loadList();
      if (selected === steamId && !signal.aborted) await choose(steamId);
    }));
  }

  const applyFilters = debounce(() => {
    if (signal.aborted) return;
    page = 1;
    loadList().catch(report);
  });
  for (const control of [search, map, mission]) control.addEventListener('input', applyFilters);
  target.replaceChildren(heading('评价工作台', transferActions(user, reloadAfterBatch)), node('div', { class: 'split' },
    panel(node('div', { class: 'panel-header' }, node('h2', {}, '候选玩家池'), totalCount),
      node('div', { class: 'segment' }, mineButton, allButton),
      node('div', { class: 'filters' }, field('昵称', search), field('地图', map), field('任务', mission)),
      batch?.bar, list, pagerHost),
    node('section', { class: 'panel panel-accent stack' }, panelTitle, selectedPanel)));
  await changeScope(true);
}

export async function overview(target, { signal, user }) {
  const kpis = node('div', { class: 'stats' });
  const search = input('search', { type: 'search', maxlength: 160, placeholder: '按昵称、原因或地图搜索' });
  const filters = node('div', { class: 'filter-row' });
  const results = node('div', { class: 'stack' });
  let currentFilter = '';
  let page = 1;
  let revision = 0;
  const canPin = canManagePlayers(user);
  const batch = canPin ? playerBatch(load) : null;

  async function load() {
    const request = ++revision;
    const option = currentFilter;
    const result = await api('players/overview' + params({
      tier: option === 'review' ? '' : option, concentrated: option === 'review', q: search.value, page
    }), { signal });
    if (request !== revision || signal.aborted) return;
    page = result.players.page;
    kpis.replaceChildren(metric('云端版本', 'v' + result.version),
      ...tierNames.map(tier => metric(tierLabel[tier], result.counts[tier], tier.toLowerCase())),
      metric('待复核', result.concentratedCount, 'yellow'));
    batch?.startPage();
    const columns = ['玩家', '分级', '最近地图 / 任务', '对外原因', '评价'];
    if (batch) columns.unshift('选择');
    results.replaceChildren(node('div', { class: 'stack' }, table(columns,
      result.players.items.map(player => [
        ...(batch ? [batch.checkbox(player.steamId64, player.nickname || player.steamId64)] : []),
        node('div', { class: 'stack-tight' },
          button(player.nickname || '未知昵称', () => detailDrawer(player.steamId64, canPin, load), '', { class: 'link-button' }),
          node('code', { class: 'steam' }, player.steamId64)),
        node('div', { class: 'stack-tight' }, tierBadge(player.tier), player.concentratedSingleMatch ? flag() : null),
        node('div', { class: 'stack-tight' }, player.map, node('span', { class: 'row small muted' }, missionTag(player.map, player.mission), player.mission)),
        player.reason || '—', player.voteCount
      ]), '没有符合条件的分级记录。'),
      result.players.total > result.players.pageSize ? pager(result.players, next => { page = next; return load(); }) : null));
    batch?.sync();
  }

  const chips = [['', '全部'], ...tierNames.map(tier => [tier, tierLabel[tier]]), ['review', '⚠ 同局集中待复核']];
  filters.append(...chips.map(([key, label]) => button(label, () => {
    currentFilter = key;
    page = 1;
    for (const [index, control] of [...filters.children].entries()) {
      control.setAttribute('aria-pressed', String(chips[index][0] === key));
    }
    return load();
  }, '', { class: 'chip', 'aria-pressed': String(key === '') })));
  search.addEventListener('input', debounce(() => { if (!signal.aborted) { page = 1; load().catch(report); } }));
  target.replaceChildren(heading('玩家分级总览', transferActions(user, load)), node('div', { class: 'stack' },
    kpis, panel(filters, field('搜索', search), batch?.bar, results)));
  await load();
}

async function detailDrawer(steamId, canPin, refreshOverview) {
  const drawer = byId('detail');
  const host = byId('detail-body');
  let sightingPage = 1;
  let votePage = 1;
  let version = 0;
  byId('detail-title').textContent = '玩家详情';
  host.replaceChildren(node('p', { class: 'muted' }, '正在加载玩家…'));
  if (!drawer.open) drawer.showModal();

  async function load() {
    const request = ++version;
    const result = await api('players/' + steamId + params({ sightingPage, votePage }));
    if (!drawer.open || request !== version) return;
    const { player, votes, sightings } = result;
    sightingPage = sightings.page;
    votePage = votes.page;
    byId('detail-title').textContent = player.nickname || '未知昵称';
    const visibleReason = node('div', { class: 'stack-tight' },
      node('h3', {}, '对外原因'), node('p', {}, player.reason || '暂无对外原因。'));
    const editor = node('textarea', { name: 'reason', maxlength: 180, rows: 3 }, result.pinnedReason || '');
    const updateReason = async reason => {
      await api('players/' + steamId + '/pinned-reason', { method: 'PUT', body: { reason } });
      await Promise.all([load(), refreshOverview()]);
      notify(reason ? '已保存置顶原因。' : '已清除置顶原因。');
    };
    host.replaceChildren(node('div', { class: 'stack' },
      node('div', { class: 'row' }, node('code', { class: 'steam' }, steamId), tierBadge(player.tier),
        player.concentratedSingleMatch ? flag() : null),
      statistics(player), visibleReason,
      canPin ? form([field('置顶对外原因', editor),
        node('div', { class: 'actions' }, submit('保存置顶原因'),
          button('清除置顶原因', () => updateReason(''), 'quiet', { disabled: !result.pinnedReason }))],
      data => updateReason(data.get('reason'))) : null,
      node('h3', {}, '评价记录'),
      table(['成员 / 身份', '方向', '状态', '权重', '原因', '时间'], votes.items.map(vote => [
        node('div', { class: 'stack-tight' }, vote.voter, roleBadges(vote.roles)),
        badge(directionLabel[vote.direction], vote.direction === 'Positive' ? 'green' : 'red'), statusLabel[vote.status],
        vote.weight, vote.reason || '—',
        node('div', { class: 'stack-tight' }, date(vote.updatedAt), vote.expiresAt ? '截至 ' + date(vote.expiresAt) : '永久')
      ]), '暂无评价。'),
      votes.total > votes.pageSize ? pager(votes, next => { votePage = next; return load(); }) : null,
      node('h3', {}, '真实对局记录'),
      table(['地图 / 任务', '服务器', '上报成员', '同玩时间'], sightings.items.map(sighting => [
        node('div', { class: 'stack-tight' }, sighting.map, node('span', { class: 'row small muted' },
          missionTag(sighting.map, sighting.mission), sighting.mission)),
        sighting.serverName || '—', sighting.reporter, date(sighting.seenAt)
      ]), '暂无对局记录。'),
      sightings.total > sightings.pageSize ? pager(sightings, next => { sightingPage = next; return load(); }) : null));
  }
  await load();
}
