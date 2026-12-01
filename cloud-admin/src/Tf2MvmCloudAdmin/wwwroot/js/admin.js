import {
  api, badge, button, closeModal, confirmAction, copyText, date, debounce, empty, field, form, heading,
  input, metric, node, notify, openModal, pager, panel, params, passwordInput, roleBadges, roleLabel,
  showToken, steamProfileLink, submit, table, tierBadge, tierLabel, tierNames
} from './ui.js';
import { batchSelection } from './batch.js';

const weightKeys = { Creator: 'creatorWeight', Owner: 'ownerWeight', Admin: 'adminWeight', Evaluator: 'evaluatorWeight' };
const thresholdKeys = {
  redThreshold: '红色阈值', orangeThreshold: '橙色阈值', yellowThreshold: '黄色阈值', reliableThreshold: '可靠阈值'
};
const thresholdDefaults = { redThreshold: 8, orangeThreshold: 5, yellowThreshold: 2, reliableThreshold: 12 };
const roleDefaults = { creatorWeight: 3, ownerWeight: 3, adminWeight: 2, evaluatorWeight: 1 };

function editMember(member, roleWeights, reload) {
  const creator = Boolean(roleWeights);
  const selected = member?.roles ?? ['Evaluator'];
  const controls = roleInputs(creator, selected);
  const maximum = node('strong', { class: 'number' });
  function updateWeight() {
    maximum.textContent = Math.max(0, ...controls.filter(control => control.checked)
      .map(control => roleWeights[weightKeys[control.value]]));
  }
  if (creator) {
    updateWeight();
    for (const control of controls) control.addEventListener('change', updateWeight);
  }
  openModal(member ? '编辑成员' : '新建成员', form([
    member ? node('p', { class: 'muted' }, '@' + member.username) :
      field('用户名', input('username', { required: true, minlength: 2, maxlength: 40, autocomplete: 'off' })),
    field('显示名', input('displayName', { required: true, maxlength: 80, value: member?.displayName ?? '' })),
    member ? null : field('初始密码', passwordInput()),
    node('fieldset', {},
      node('legend', {}, '身份'),
      node('div', { class: 'stack-tight' }, controls.map(control =>
        node('label', { class: 'row' }, control, roleLabel[control.value])),
      node('p', { class: 'muted small' }, '留空表示无评价身份。'),
      creator ? node('div', { class: 'row' }, node('span', { class: 'muted' }, '生效最高权重'), maximum) : null)),
    submit(member ? '保存成员' : '创建成员')
  ], async data => {
    const body = Object.fromEntries(data);
    body.roles = data.getAll('roles');
    const result = await api(member ? 'admin/members/' + member.id : 'admin/members', {
      method: member ? 'PUT' : 'POST', body
    });
    if (result.apiToken) showToken(result.apiToken);
    else {
      closeModal();
      notify('成员已更新。');
    }
    await reload();
  }));
}

function roleInputs(creator, selected = []) {
  const roles = creator ? Object.keys(roleLabel) : ['Evaluator'];
  return roles.map(role => input('roles', { type: 'checkbox', value: role, checked: selected.includes(role) }));
}

function memberBatch(creator, userId, reload) {
  return batchSelection((memberIds, clear) => {
    const action = node('select', { name: 'action' },
      node('option', { value: 'set_roles' }, '授衔或撤衔'),
      node('option', { value: 'disable' }, '禁用'),
      node('option', { value: 'enable' }, '启用'),
      node('option', { value: 'delete', disabled: memberIds.includes(userId) }, '删除所选成员'));
    const roles = node('fieldset', {}, node('legend', {}, '设为以下身份'),
      node('div', { class: 'stack-tight' }, roleInputs(creator).map(control =>
        node('label', { class: 'row' }, control, roleLabel[control.value])),
      node('p', { class: 'muted small' }, '留空表示撤销评价身份。')));
    const disableNote = node('p', { class: 'muted small', hidden: true }, '禁用会吊销已选成员的会话和客户端令牌。');
    const deleteNote = node('p', { class: 'form-error', hidden: true },
      '删除将永久移除所选成员的账号、评价和对局记录，并重新计算受影响玩家的分级。');
    const confirm = submit('应用到 ' + memberIds.length + ' 名成员');
    action.addEventListener('change', () => {
      roles.hidden = action.value !== 'set_roles';
      disableNote.hidden = action.value !== 'disable';
      deleteNote.hidden = action.value !== 'delete';
      const dangerous = !disableNote.hidden || !deleteNote.hidden;
      confirm.classList.toggle('danger', dangerous);
      confirm.classList.toggle('primary', !dangerous);
      confirm.textContent = deleteNote.hidden ? '应用到 ' + memberIds.length + ' 名成员' :
        '确认删除 ' + memberIds.length + ' 名成员';
    });
    openModal('批量管理成员', form([field('操作', action), roles, disableNote, deleteNote, confirm], async data => {
      const body = { action: data.get('action'), memberIds };
      if (body.action === 'set_roles') body.roles = data.getAll('roles');
      const result = await api('admin/members/batch', { method: 'POST', body });
      closeModal();
      clear();
      await reload();
      notify('已处理 ' + result.changed + ' 名成员 · v' + result.version);
    }));
  });
}

function resetPassword(member) {
  openModal('重置成员密码', form([
    node('p', {}, '重置「' + member.displayName + '」的密码后，该成员需要重新登录。'),
    field('新密码', passwordInput()), submit('重置密码')
  ], async data => {
    await api('admin/members/' + member.id + '/password', { method: 'POST', body: Object.fromEntries(data) });
    closeModal();
    notify('密码已重置。');
  }));
}

export async function members(target, { signal, user }) {
  const creator = user.roles.includes('Creator');
  const manager = creator || user.roles.includes('Owner');
  const body = node('div', { class: 'stack' });
  let activeWeights;
  const batch = manager ? memberBatch(creator, user.id, load) : null;
  const add = manager ? button('新建成员', () => editMember(null, activeWeights, load), 'primary') : null;
  const columns = ['成员', '身份', '权重', '状态', '历史评价', '令牌'];
  if (manager) {
    columns.unshift('选择');
    columns.push('操作');
  }

  async function load() {
    const [list, settings] = await Promise.all([
      api('admin/members', { signal }), creator ? api('admin/weights', { signal }) : null
    ]);
    if (signal.aborted) return;
    activeWeights = settings?.weights;
    batch?.startPage();
    body.replaceChildren(table(columns,
      list.map(member => {
        const actions = node('div', { class: 'actions' });
        if (manager && member.canManage) {
          const actionPath = 'admin/members/' + member.id;
          actions.append(button('编辑', () => editMember(member, activeWeights, load), 'quiet'),
            button('重置密码', () => resetPassword(member), 'quiet'),
            button(member.hasToken ? '轮换令牌' : '生成令牌', async () => {
              const result = await api(actionPath + '/token', { method: 'POST' });
              showToken(result.apiToken);
              await load();
            }, 'quiet', { disabled: member.isDisabled }),
            button(member.isDisabled ? '启用' : '禁用', () => confirmAction(
              member.isDisabled ? '启用成员' : '禁用并熔断',
              member.isDisabled
                ? '启用「' + member.displayName + '」后，其有效历史评价恢复计票。客户端需要生成新令牌。'
                : '禁用「' + member.displayName + '」会立即吊销会话与令牌，并撤销其评价的计票资格。',
              async () => {
                const result = await api(actionPath + '/disabled', {
                  method: 'PUT', body: { isDisabled: !member.isDisabled }
                });
                await load();
                notify((member.isDisabled ? '成员已启用' : '成员已熔断') + ' · v' + result.version);
              }), member.isDisabled ? 'quiet' : 'danger'));
          if (member.id !== user.id) {
            actions.append(button('删除', () => confirmAction(
              '删除成员', '确认永久删除「' + member.displayName + '」及其评价和对局记录？',
              async () => {
                const result = await api(actionPath, { method: 'DELETE' });
                batch.deselect(member.id);
                await load();
                notify('成员已删除 · v' + result.version);
              }), 'danger'));
          }
        }
        const row = [
          node('div', { class: 'stack-tight' }, node('strong', {}, member.displayName),
            node('span', { class: 'muted small' }, '@' + member.username),
            member.steamId64 ? steamProfileLink(member.steamId64) : null),
          roleBadges(member.roles), member.weight,
          badge(member.isDisabled ? '已熔断' : '正常', member.isDisabled ? 'red' : 'green'),
          member.voteCount, member.hasToken ? '已发放' : '未发放'
        ];
        if (batch) {
          row.unshift(member.canManage ? batch.checkbox(member.id, member.displayName) : '—');
          row.push(member.canManage ? actions : '—');
        }
        return row;
      }), '暂无成员。'));
    batch?.sync();
  }
  target.replaceChildren(heading('成员列表', add), panel(batch?.bar, body));
  if (add) add.disabled = true;
  await load();
  if (add) add.disabled = false;
}

function previewTable(result) {
  const statistics = node('div', { class: 'stats' }, tierNames.map(tier => {
    const difference = result.afterCounts[tier] - result.beforeCounts[tier];
    const delta = difference > 0 ? '+' + difference : String(difference);
    return metric(tierLabel[tier] + ' Δ', delta, tier.toLowerCase());
  }));
  return node('div', { class: 'stack' },
    node('p', {}, '等级变化 · ' + result.changedCount + ' 名玩家' + (result.changedCount > 30 ? '（展示前 30 名）' : '')),
    statistics,
    table(['玩家', '原等级', '新等级', '净分变化'], result.changes.map(player => [
      node('div', { class: 'stack-tight' }, player.nickname || '未知昵称',
        node('code', { class: 'steam' }, player.steamId64)),
      tierBadge(player.beforeTier), tierBadge(player.afterTier),
      player.beforeNetScore + ' → ' + player.afterNetScore
    ]), '当前调节下没有玩家改变等级。'));
}

export async function weights(target, { signal }) {
  const settings = await api('admin/weights', { signal });
  if (signal.aborted) return;
  const preview = node('div', { class: 'stack', 'aria-live': 'polite' }, empty('调整数值后可预览分级变化。'));
  const versionLabel = badge('v' + settings.version);
  const controls = new Map();
  let revision = 0;

  function values() {
    const entries = [...controls].map(([key, control]) => {
      const value = control.valueAsNumber;
      if (!Number.isFinite(value) || !control.validity.valid) throw new Error('请检查权重和阈值。');
      return [key, value];
    });
    return Object.fromEntries(entries);
  }
  const previewChange = debounce(async request => {
    if (signal.aborted || request !== revision) return;
    try {
      const result = await api('admin/weights/preview', { method: 'POST', body: values(), signal });
      if (request === revision && !signal.aborted) preview.replaceChildren(previewTable(result));
    } catch (error) {
      if (request === revision && !signal.aborted)
        preview.replaceChildren(node('p', { class: 'form-error', role: 'alert' }, error.message));
    }
  }, 330);

  const sliders = Object.entries(weightKeys).map(([role, key]) => {
    const control = input(key, {
      type: 'range', min: '0.5', max: '10', step: '0.5', value: settings.weights[key], id: key
    });
    const output = node('output', { for: key, class: 'number' }, control.value);
    control.addEventListener('input', () => {
      output.value = control.value;
      previewChange(++revision);
    });
    controls.set(key, control);
    return node('div', { class: 'slider' },
      node('div', { class: 'row inline-between' }, node('label', { for: key }, roleLabel[role]), output), control);
  });

  const thresholds = Object.entries(thresholdKeys).map(([key, label]) => {
    const control = input(key, { type: 'number', min: '0', step: 'any', required: true, value: settings.weights[key] });
    control.addEventListener('input', () => previewChange(++revision));
    controls.set(key, control);
    return field(label, control);
  });
  const defaults = button('恢复默认身份权重', () => {
    for (const [key, value] of Object.entries(roleDefaults)) {
      const control = controls.get(key);
      control.value = value;
      control.dispatchEvent(new Event('input'));
    }
  }, 'quiet');
  const editor = form([
    sliders,
    defaults,
    node('details', {}, node('summary', {}, '高级定级阈值'), node('div', { class: 'thresholds' }, thresholds),
      node('p', { class: 'muted small' }, '初始阈值为 ' + Object.values(thresholdDefaults).join(' / ') + '。')),
    submit('保存权重并发布新版本')
  ], async () => {
    const result = await api('admin/weights', { method: 'PUT', body: values(), signal });
    versionLabel.textContent = 'v' + result.version;
    notify('分级库已发布为 v' + result.version + '。');
    previewChange(++revision);
  });

  const required = input('requireTokenForSync', { type: 'checkbox', checked: settings.requireTokenForSync });
  required.addEventListener('change', async () => {
    const requested = required.checked;
    required.disabled = true;
    try {
      const result = await api('admin/settings', { method: 'PUT', body: { requireTokenForSync: requested } });
      required.checked = result.requireTokenForSync;
      notify('同步访问权限已更新。');
    } catch (error) {
      required.checked = !requested;
      notify(error.message, true);
    } finally {
      required.disabled = false;
    }
  });
  const syncUrl = new URL('./', document.baseURI).href;
  target.replaceChildren(heading('权重与发布台', versionLabel), node('div', { class: 'stack' },
    node('div', { class: 'split' },
      panel(node('h2', {}, '身份权重'), editor),
      panel(node('h2', {}, '发布预览'), preview)),
    panel(node('h2', {}, '同步访问'),
      node('label', { class: 'flag-control' }, required, '仅限持令牌拉取分级库'),
      node('div', { class: 'row' }, node('code', { class: 'steam' }, syncUrl),
        button('复制客户端同步地址', () => copyText(syncUrl), 'quiet')))));
}

export async function audit(target, { signal }) {
  const rows = node('div', { class: 'stack' });
  async function load(page) {
    const result = await api('admin/audit' + params({ page }), { signal });
    if (signal.aborted) return;
    rows.replaceChildren(node('div', { class: 'stack' },
      table(['时间', '操作成员', '操作', '目标', '详情'], result.items.map(entry => [
        date(entry.occurredAt), entry.actor, entry.action, node('code', {}, entry.target),
        entry.detail || '—'
      ]), '暂无审计记录。'),
      result.total > result.pageSize ? pager(result, load) : null));
  }
  target.replaceChildren(heading('审计日志'), panel(rows));
  await load(1);
}
