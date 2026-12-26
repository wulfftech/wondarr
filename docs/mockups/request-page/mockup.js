/* Just enough behaviour to click through the mockups. Nothing is sent or stored. */
const all = (selector, root = document) => [...root.querySelectorAll(selector)];
const one = (selector, root = document) => root.querySelector(selector);
const params = new URLSearchParams(location.search);
const html = document.documentElement;
const setTheme = (scheme) => { html.dataset.mantineColorScheme = scheme; };

setTheme(params.get('theme') ?? (matchMedia('(prefers-color-scheme: dark)').matches ? 'dark' : 'light'));

/** Shows one tab: Mantine marks the tab with data-active and hides the other panels. */
function showTab(value) {
  all('[role="tab"]').forEach((tab) => {
    const active = tab.id === `t-tab-${value}`;
    tab.toggleAttribute('data-active', active);
    tab.setAttribute('aria-selected', String(active));
    tab.tabIndex = active ? 0 : -1;
  });
  all('[role="tabpanel"]').forEach((panel) => { panel.style.display = panel.id === `t-panel-${value}` ? '' : 'none'; });
}

/** Shows the sign-in screen or the signed-in page (requester only). */
function showScreen(name) {
  one('#signin').hidden = name !== 'signin';
  one('#app').hidden = name === 'signin';
  if (name !== 'signin') showTab(name);
}

function showPage(name) {
  all('[data-page]').forEach((page) => { page.hidden = page.dataset.page !== name; });
  all('[data-nav]').forEach((link) => link.toggleAttribute('data-active', link.dataset.nav === name));
}

function badge(label, colour) {
  const pill = document.createElement('span');
  pill.className = one('.mantine-Badge-root').className;
  pill.dataset.variant = 'light';
  pill.style.cssText = `text-transform: none; --badge-bg: var(--mantine-color-${colour}-light); --badge-color: var(--mantine-color-${colour}-light-color); --badge-bd: 1px solid transparent`;
  pill.innerHTML = `<span class="${one('.mantine-Badge-label').className}">${label}</span>`;
  return pill;
}

/** A request that would pass the weekly limit cannot be sent. */
function applyLimit() {
  const left = Number(one('[data-left]').textContent);
  all('[data-request]').forEach((button) => {
    button.disabled = Number(button.dataset.request) > left;
    button.toggleAttribute('data-disabled', button.disabled);
  });
}

document.addEventListener('click', (event) => {
  const hit = (selector) => event.target.closest(selector);
  let el;

  if (hit('[data-theme]')) setTheme(html.dataset.mantineColorScheme === 'dark' ? 'light' : 'dark');
  else if ((el = hit('[role="tab"]'))) showTab(el.id.replace('t-tab-', ''));
  else if ((el = hit('[data-go]'))) showScreen(el.dataset.go);
  else if (hit('[data-burger]')) document.body.classList.toggle('nav-open');
  else if ((el = hit('[data-nav]')) && one(`[data-page="${el.dataset.nav}"]`)) {
    showPage(el.dataset.nav);
    document.body.classList.remove('nav-open');
  } else if ((el = hit('[data-preview]'))) el.setAttribute('aria-pressed', String(el.getAttribute('aria-pressed') !== 'true'));
  else if ((el = hit('[data-cancel]'))) el.closest('[data-mine]').remove();
  else if ((el = hit('[data-request]'))) {
    one('[data-left]').textContent -= el.dataset.request;
    el.replaceWith(badge('Requested', 'gray'));
    applyLimit();
  } else if ((el = hit('[data-done]'))) {
    el.closest('[data-pending]').remove();
    const count = all('[data-pending]').length;
    const pill = one('[data-count]');
    pill.hidden = count === 0;
    pill.setAttribute('aria-label', `${count} pending requests`);
    one('.mantine-Badge-label', pill).textContent = count;
  }
});

document.addEventListener('change', (event) => {
  const control = event.target.closest('.mantine-SegmentedControl-root');
  if (!control) return;
  all('.mantine-SegmentedControl-control', control).forEach((item) => {
    const active = one('input', item).checked;
    item.toggleAttribute('data-active', active);
    one('label', item).toggleAttribute('data-active', active);
  });
  if (event.target.name === 'kind') all('[data-kind]').forEach((list) => { list.hidden = list.dataset.kind !== event.target.value; });
});

document.addEventListener('submit', (event) => event.preventDefault());

const start = location.hash.slice(1);
if (one('#signin')) {
  showScreen(start === 'albums' ? 'search' : start || 'search');
  if (start === 'albums') one('input[value="albums"]').click();
  applyLimit();
} else if (start === 'settings') showPage('Settings');
else showTab(start || 'pending');
