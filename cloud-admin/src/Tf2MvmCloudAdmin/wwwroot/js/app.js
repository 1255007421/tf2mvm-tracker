import {
  api, button, byId, closeModal, field, form, input, node, notify, openModal, passwordInput, report,
  roleBadges, showToken, steamProfileLink, submit
} from './ui.js';
import { overview, workbench } from './players.js';
import { audit, members, weights } from './admin.js';

const views = { workbench, overview, members, weights, audit };
let user;
let currentView;
let activeView;
let authVersion = 0;

const theme = byId('theme');
function setTheme(value) {
  document.documentElement.dataset.theme = value;
  theme.textContent = value === 'light' ? '切换深色' : '切换浅色';
  theme.title = value === 'light' ? 'Mann Co. Archive' : 'Mann Co. Foundry';
  try { localStorage.setItem('tf2mvm-theme', value); } catch { /* storage may be disabled */ }
}
try { setTheme(localStorage.getItem('tf2mvm-theme') === 'light' ? 'light' : 'dark'); }
catch { setTheme('dark'); }
theme.addEventListener('click', () => setTheme(document.documentElement.dataset.theme === 'light' ? 'dark' : 'light'));

byId('modal').addEventListener('close', () => {
  if (!byId('modal').open) byId('modal-body').replaceChildren();
});

const navigation = [...byId('navigation').querySelectorAll('[data-view]')];
const allowed = tab => !tab.dataset.role || tab.dataset.role.split(' ').some(role => user?.roles.includes(role));

async function selectView(view) {
  if (!user || !navigation.some(tab => tab.dataset.view === view && allowed(tab))) return;
  activeView?.abort();
  const controller = new AbortController();
  activeView = controller;
  const signal = controller.signal;
  currentView = view;
  for (const tab of navigation) {
    if (tab.dataset.view === view) tab.setAttribute('aria-current', 'page');
    else tab.removeAttribute('aria-current');
  }
  const target = byId('view');
  target.replaceChildren(node('p', { class: 'muted' }, '加载中…'));
  try {
    await views[view](target, { signal, user, refresh: () => selectView(view) });
  } catch (error) {
    if (signal.aborted) return;
    target.replaceChildren(node('p', { class: 'form-error', role: 'alert' }, error.message),
      button('重试', () => selectView(view)));
  }
}
for (const tab of navigation) tab.addEventListener('click', () => selectView(tab.dataset.view));

function signedIn(profile) {
  user = profile;
  byId('auth').hidden = true;
  byId('workspace').hidden = false;
  byId('account').hidden = false;
  byId('sign-out').hidden = false;
  byId('identity').replaceChildren(node('strong', {}, user.displayName), roleBadges(user.roles));
  const readOnly = user.roles.length === 0;
  const roleNote = byId('role-note');
  roleNote.hidden = !readOnly;
  roleNote.replaceChildren(...(readOnly ? [
    node('span', {}, '当前账号无评价身份（仅支持同步云端分级库）'),
    button('生成或轮换 API 令牌', rotateOwnToken, 'quiet')
  ] : []));
  for (const tab of navigation) tab.hidden = !allowed(tab);
  const preferred = currentView && navigation.some(tab => tab.dataset.view === currentView && allowed(tab));
  return selectView(preferred ? currentView : readOnly ? 'overview' : 'workbench');
}

function authForm(setup) {
  activeView?.abort();
  user = undefined;
  for (const id of ['modal', 'detail']) if (byId(id).open) byId(id).close();
  byId('workspace').hidden = true;
  byId('account').hidden = true;
  byId('sign-out').hidden = true;
  byId('auth').hidden = false;
  const controls = [
    field('用户名', input('username', { required: true, maxlength: 40, autocomplete: 'username' })),
    setup ? field('显示名', input('displayName', { required: true, maxlength: 80 })) : null,
    field('密码', passwordInput('password', setup ? 'new-password' : 'current-password')),
    submit(setup ? '创建制作者账号' : '登录管理台')
  ];
  byId('auth-panel').replaceChildren(node('div', { class: 'stack' },
    node('h1', {}, setup ? '初始化制作者' : '登录'),
    setup ? node('p', { class: 'muted' }, '首次启动需要创建制作者账号。密码至少 8 位。') : null,
    form(controls, async data => {
      const result = await api(setup ? 'auth/setup' : 'auth/login', {
        method: 'POST', body: Object.fromEntries(data)
      });
      void signedIn(result.user);
      if (result.apiToken) showToken(result.apiToken);
    }),
    node('a', { class: 'button', href: 'api/auth/steam/start' }, '使用 Steam 登录 / 注册')));
}

async function loadAuth() {
  const version = ++authVersion;
  try {
    const result = await api('auth/status');
    if (version !== authVersion) return;
    if (result.user) await signedIn(result.user);
    else authForm(result.setupRequired);
  } catch (error) {
    byId('auth-panel').replaceChildren(node('p', { class: 'form-error' }, error.message), button('重试', loadAuth));
  }
}

byId('sign-out').addEventListener('click', async () => {
  try {
    await api('auth/logout', { method: 'POST' });
    authForm(false);
  } catch (error) { report(error); }
});
window.addEventListener('session-lost', () => {
  if (user) {
    authForm(false);
    notify('会话已失效，请重新登录。');
  }
});
async function rotateOwnToken() {
  const result = await api('auth/token', { method: 'POST' });
  showToken(result.apiToken);
}

function editProfile() {
  const profile = user;
  openModal('修改个人资料', form([
    field('显示名', input('displayName', { required: true, maxlength: 80, value: profile.displayName })),
    field('用户名', input('username', {
      required: true, minlength: 2, maxlength: 40, autocomplete: 'username', value: profile.username
    })),
    submit('保存个人资料')
  ], async data => {
    const updated = await api('auth/profile', { method: 'PUT', body: Object.fromEntries(data) });
    if (user !== profile) return;
    closeModal();
    await signedIn(updated);
    notify('个人资料已更新。');
  }));
}

byId('account').addEventListener('click', () => {
  openModal('我的账号', node('div', { class: 'stack' },
    node('div', { class: 'row' }, node('strong', {}, user.displayName), roleBadges(user.roles)),
    node('div', { class: 'row' },
      button('修改个人资料', editProfile, 'quiet'),
      user.steamId64 ? steamProfileLink(user.steamId64, '我的 Steam 主页') :
        node('a', { class: 'button quiet', href: 'api/auth/steam/start?mode=bind' }, '绑定 Steam 账号')),
    user.roles.length > 0 ? form([
      field('当前密码', passwordInput('currentPassword', 'current-password')),
      field('新密码', passwordInput()), submit('修改密码')
    ], async data => {
      await api('auth/password', { method: 'POST', body: Object.fromEntries(data) });
      closeModal();
      authForm(false);
      notify('密码已更新，请重新登录。');
    }) : null,
    user.roles.length > 0 ? node('hr', { class: 'rule' }) : null,
    node('p', { class: 'muted small' }, '轮换后，旧的客户端令牌立即失效。'),
    button('生成或轮换 API 令牌', rotateOwnToken)));
});
void loadAuth();
