import { api, button, closeModal, field, form, input, metric, node, notify, openModal, submit } from './ui.js';

const limit = 5000;
export const canManagePlayers = user => user.roles.some(role => role === 'Creator' || role === 'Owner');

export function batchSelection(openActions) {
  const selected = new Set();
  const visible = new Map();
  const pageToggle = input('batch-page', { type: 'checkbox' });
  const count = node('span', { class: 'muted small', 'aria-live': 'polite' });
  const clearButton = button('清空选择', null, 'quiet');
  clearButton.addEventListener('click', clear);
  const actionButton = button('批量操作', () => openActions([...selected], clear), 'primary');
  const bar = node('div', { class: 'batch-bar' },
    node('label', { class: 'flag-control' }, pageToggle, '全选本页'), count,
    node('div', { class: 'actions' }, clearButton, actionButton));

  function sync() {
    const selectedOnPage = [...visible.keys()].filter(id => selected.has(id)).length;
    pageToggle.checked = visible.size > 0 && selectedOnPage === visible.size;
    pageToggle.indeterminate = selectedOnPage > 0 && selectedOnPage < visible.size;
    pageToggle.disabled = visible.size === 0;
    count.textContent = '已选 ' + selected.size + ' / ' + limit;
    clearButton.disabled = selected.size === 0;
    actionButton.disabled = selected.size === 0;
    for (const [id, control] of visible) control.checked = selected.has(id);
  }
  function clear() {
    selected.clear();
    sync();
  }
  function deselect(id) {
    selected.delete(id);
    sync();
  }
  pageToggle.addEventListener('change', () => {
    const ids = [...visible.keys()];
    if (pageToggle.checked && new Set([...selected, ...ids]).size > limit) {
      notify('每批最多选择 ' + limit + ' 条。', true);
    } else {
      for (const id of ids) {
        if (pageToggle.checked) selected.add(id);
        else selected.delete(id);
      }
    }
    sync();
  });
  function checkbox(id, label) {
    const control = input('batch-item', { type: 'checkbox', 'aria-label': '选择 ' + label });
    visible.set(id, control);
    control.addEventListener('change', () => {
      if (!control.checked) selected.delete(id);
      else if (selected.size < limit) selected.add(id);
      else notify('每批最多选择 ' + limit + ' 条。', true);
      sync();
    });
    return control;
  }
  sync();
  return { bar, checkbox, clear, deselect, startPage: () => visible.clear(), sync };
}

export function playerBatch(reload) {
  return batchSelection((steamIds, clear) => {
    const action = node('select', { name: 'action' },
      [['vote', '提交评价'], ['revoke_vote', '撤销我的评价'], ['clear_override', '清除覆盖分级'],
        ['delete_players', '删除玩家及相关记录']].map(([value, label]) => node('option', { value }, label)));
    const direction = node('select', { name: 'direction' },
      node('option', { value: 'Positive' }, '正面'), node('option', { value: 'Negative' }, '负面'));
    const expires = node('select', { name: 'expiresInDays' },
      [0, 30, 90, 180].map(days => node('option', { value: days }, days === 0 ? '永久' : days + ' 天')));
    const expiryField = field('观察期', expires);
    const voteFields = node('div', { class: 'stack' }, field('方向', direction),
      field('评价原因', node('textarea', { name: 'reason', maxlength: 1000, rows: 3 })), expiryField);
    const warning = node('p', { class: 'form-error' }, '删除会清除所选玩家的评价、分级和对局历史。');
    const confirm = submit('应用到 ' + steamIds.length + ' 名玩家');
    function update() {
      voteFields.hidden = action.value !== 'vote';
      expiryField.hidden = direction.value !== 'Negative';
      warning.hidden = action.value !== 'delete_players';
      confirm.classList.toggle('danger', !warning.hidden);
      confirm.classList.toggle('primary', warning.hidden);
      confirm.textContent = warning.hidden ? '应用到 ' + steamIds.length + ' 名玩家' : '确认删除 ' + steamIds.length + ' 名玩家';
    }
    action.addEventListener('change', update);
    direction.addEventListener('change', update);
    update();
    openModal('批量管理玩家', form([field('操作', action), voteFields, warning, confirm], async data => {
      const body = { action: data.get('action'), steamIds };
      if (body.action === 'vote') {
        body.direction = data.get('direction');
        body.reason = data.get('reason');
        body.expiresInDays = body.direction === 'Negative' ? Number(data.get('expiresInDays')) : 0;
      }
      const result = await api('admin/players/batch', { method: 'POST', body });
      closeModal();
      clear();
      await reload();
      notify('已处理 ' + result.changed + ' 名玩家 · v' + result.version);
    }));
  });
}

export function transferActions(user, reload) {
  if (!user.roles.some(role => ['Creator', 'Owner', 'Admin'].includes(role))) return null;
  return node('div', { class: 'actions' },
    button('批量导出', exportDialog, 'quiet'),
    canManagePlayers(user) ? button('批量导入', () => importDialog(reload), 'quiet') : null);
}

function exportDialog() {
  const formats = [
    ['备份 JSON', 'format=json&scope=backup'],
    ['快照 JSON', 'format=json&scope=snapshot'],
    ['快照 CSV', 'format=csv']
  ];
  openModal('批量导出', node('div', { class: 'stack' }, formats.map(([label, query]) =>
    node('a', { class: 'button', href: 'api/admin/export?' + query, download: true }, label))));
}

function importDialog(reload) {
  const mode = node('select', { name: 'mode' },
    node('option', { value: 'backup_restore' }, '备份还原'),
    node('option', { value: 'external_override' }, '外部名单覆盖'));
  const file = input('file', { type: 'file', accept: '.json,application/json', required: true });
  const preview = node('div', { class: 'stack', 'aria-live': 'polite' });
  let revision = 0;
  function resetPreview() {
    revision++;
    preview.replaceChildren();
  }
  mode.addEventListener('change', resetPreview);
  file.addEventListener('change', resetPreview);

  openModal('批量导入', form([field('导入模式', mode), field('JSON 文件', file), submit('预览导入'), preview], async () => {
    resetPreview();
    const request = revision;
    const inputFile = file.files[0];
    if (!inputFile) throw new Error('请选择 JSON 文件。');
    if (inputFile.size > 5 * 1024 * 1024) throw new Error('请求体上限为 5 MB。');
    const importMode = mode.value;
    // Keep the original digits of SteamID64, including JSON numbers beyond JavaScript's safe integer range.
    const data = await inputFile.text();
    const body = { mode: importMode, data };
    const report = await api('admin/import', { method: 'POST', body: { ...body, dryRun: true } });
    if (request !== revision || !preview.isConnected) return;
    preview.replaceChildren(
      node('h3', {}, '导入预览'),
      node('div', { class: 'stats' }, metric('新增', report.added), metric('更新', report.updated), metric('跳过', report.skipped)),
      report.unmatchedAccounts ? node('p', { class: 'muted' },
        '未匹配的作者：' + report.unmatchedAccounts + '。跳过评价 ' + report.skippedVotes + ' 条、对局 ' + report.skippedSightings + ' 条。') : null,
      report.weightsChanged ? node('p', { class: 'muted' }, '导入将还原备份中的评分权重。') : null,
      report.weightsRetained ? node('p', { class: 'muted' }, '评分权重由制作者还原，此次保留当前权重。') : null,
      button('确认导入', async () => {
        const result = await api('admin/import', { method: 'POST', body: { ...body, dryRun: false } });
        closeModal();
        await reload();
        notify('导入完成 · 新增 ' + result.added + ' · 更新 ' + result.updated + ' · v' + result.version);
      }, 'primary'));
  }));
}
