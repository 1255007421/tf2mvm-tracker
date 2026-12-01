export const byId = id => document.getElementById(id);
export const roleLabel = { Creator: '制作者', Owner: '服主', Admin: '管理员', Evaluator: '评价者' };
export const tierLabel = { Red: '红', Orange: '橙', Yellow: '黄', Green: '绿', Reliable: '★ 可靠' };
export const statusLabel = { Active: '有效', Expired: '已过期', Revoked: '已撤销', Disabled: '已熔断', Inactive: '无评价身份' };
export const directionLabel = { Positive: '正面', Negative: '负面' };
export const tierNames = Object.keys(tierLabel);
const timeFormat = new Intl.DateTimeFormat('zh-CN', { dateStyle: 'short', timeStyle: 'short' });
let noticeTimer;

export function node(tag, attrs = {}, ...children) {
  const element = document.createElement(tag);
  for (const [key, value] of Object.entries(attrs)) {
    if (value == null || value === false) continue;
    if (key === 'class') element.className = value;
    else if (value === true) element.setAttribute(key, '');
    else element.setAttribute(key, value);
  }
  for (const child of children.flat(Infinity)) {
    if (child != null) element.append(child instanceof Node ? child : String(child));
  }
  return element;
}

export async function api(path, { method = 'GET', body, signal } = {}) {
  const headers = {};
  if (method !== 'GET') headers['X-Requested-With'] = 'XMLHttpRequest';
  if (body !== undefined) headers['Content-Type'] = 'application/json';
  const response = await fetch('api/' + path, {
    method, headers, signal, credentials: 'same-origin',
    body: body === undefined ? undefined : JSON.stringify(body)
  });
  const result = await response.json().catch(() => null);
  if (!response.ok) {
    if (response.status === 401 && !['auth/login', 'auth/setup'].includes(path)) {
      window.dispatchEvent(new Event('session-lost'));
    }
    const error = new Error(result?.error || '请求失败（HTTP ' + response.status + '）。');
    error.status = response.status;
    throw error;
  }
  return result;
}

export function params(values) {
  const query = new URLSearchParams();
  for (const [key, value] of Object.entries(values)) {
    if (value !== undefined && value !== '') query.set(key, value);
  }
  return '?' + query.toString();
}

export function notify(message, error = false) {
  const dialog = [...document.querySelectorAll('dialog[open]')].at(-1);
  if (dialog && error) {
    const box = dialog.querySelector('.dialog-body');
    box.querySelector('.dialog-error')?.remove();
    box.prepend(node('p', { class: 'form-error dialog-error', role: 'alert' }, message));
    box.parentElement.scrollTop = 0;
    return;
  }
  const announcement = byId('announcement');
  announcement.textContent = message;
  announcement.classList.toggle('error', error);
  announcement.hidden = false;
  clearTimeout(noticeTimer);
  noticeTimer = setTimeout(() => { announcement.hidden = true; }, error ? 7000 : 3800);
}

export function report(error) {
  if (error?.name !== 'AbortError') notify(error.message, true);
}

export function button(text, action, variant = '', attrs = {}) {
  const control = node('button', { type: 'button', class: 'button ' + variant, ...attrs }, text);
  if (action) {
    control.addEventListener('click', async () => {
      control.disabled = true;
      try { await action(); }
      catch (error) { report(error); }
      finally { control.disabled = Boolean(attrs.disabled); }
    });
  }
  return control;
}

export function submit(text, variant = 'primary') {
  return node('button', { type: 'submit', class: 'button ' + variant }, text);
}

export function form(children, action) {
  const error = node('p', { class: 'form-error', role: 'alert', hidden: true });
  const element = node('form', { class: 'stack' }, children, error);
  element.addEventListener('submit', async event => {
    event.preventDefault();
    if (element.dataset.busy) return;
    element.dataset.busy = 'true';
    error.hidden = true;
    const control = element.querySelector('button[type="submit"]');
    if (control) control.disabled = true;
    try { await action(new FormData(element)); }
    catch (failure) { error.textContent = failure.message; error.hidden = false; }
    finally {
      if (control) control.disabled = false;
      delete element.dataset.busy;
    }
  });
  return element;
}

export const field = (label, control) => node('label', { class: 'field' }, node('span', {}, label), control);
export const input = (name, options = {}) => node('input', { name, ...options });
export const date = value => value ? timeFormat.format(new Date(value)) : '—';
export const steamProfileLink = (steamId64, label = steamId64) => node('a', {
  class: 'steam', href: 'https://steamcommunity.com/profiles/' + encodeURIComponent(steamId64),
  target: '_blank', rel: 'noopener noreferrer'
}, label);
export const metric = (label, value, style = '') =>
  node('div', { class: 'metric ' + style }, node('span', {}, label), node('strong', { class: 'number' }, value));
export const badge = (label, style = '') => node('span', { class: 'badge ' + style }, label);
export const tierBadge = tier => tier ? badge(tierLabel[tier], tier.toLowerCase()) : badge('未定级');
export const roleBadges = roles => node('span', { class: 'badges' }, roles.length
  ? roles.map(role => badge(roleLabel[role])) : badge('无身份'));
export const flag = () => badge('⚠ 同局集中评价 · 建议复核', 'flag');
export const empty = message => node('div', { class: 'empty' }, message);
export const heading = (title, action) => node('div', { class: 'page-heading' }, node('h1', {}, title), action);
export const panel = (...children) => node('section', { class: 'panel stack' }, children);

export function pager(result, navigate) {
  const last = Math.max(1, Math.ceil(result.total / result.pageSize));
  return node('div', { class: 'pagination' },
    button('上一页', () => navigate(result.page - 1), 'quiet', { disabled: result.page === 1 }),
    node('span', {}, result.page + ' / ' + last + ' 页 · ' + result.total + ' 条'),
    button('下一页', () => navigate(result.page + 1), 'quiet', { disabled: result.page >= last }));
}

export function table(columns, rows, emptyMessage) {
  if (!rows.length) return empty(emptyMessage);
  return node('div', { class: 'table-wrap' }, node('table', {},
    node('thead', {}, node('tr', {}, columns.map(column => node('th', { scope: 'col' }, column)))),
    node('tbody', {}, rows.map(values => node('tr', {}, values.map(value => node('td', {}, value)))))));
}

export function debounce(action, delay = 260) {
  let timer;
  return (...args) => {
    clearTimeout(timer);
    timer = setTimeout(() => action(...args), delay);
  };
}

export function openModal(title, content) {
  byId('modal-title').textContent = title;
  byId('modal-body').replaceChildren(content);
  const modal = byId('modal');
  if (!modal.open) modal.showModal();
}

export function closeModal() {
  byId('modal').close();
}

export async function copyText(value) {
  if (!navigator.clipboard) throw new Error('浏览器无法访问剪贴板。请选择文本后手动复制。');
  await navigator.clipboard.writeText(value);
  notify('已复制。');
}

export function showToken(token) {
  openModal('客户端 API Token', node('div', { class: 'stack' },
    node('p', {}, '请立即复制到 TF2 MvM 客户端的「预警与云端设置」中。此令牌明文仅展示一次。'),
    node('code', { class: 'token', tabindex: '0' }, token),
    button('复制令牌', () => copyText(token), 'primary')));
}

export function passwordInput(name = 'password', autocomplete = 'new-password') {
  return input(name, { type: 'password', minlength: 8, maxlength: 256, required: true, autocomplete });
}

export function confirmAction(title, message, action) {
  openModal(title, form([
    node('p', {}, message),
    node('div', { class: 'actions' }, submit('确认', 'danger'), button('返回', closeModal, 'quiet'))
  ], async () => {
    await action();
    closeModal();
  }));
}
