(() => {
  'use strict';
  // CEF can expose the store URL before the new document has a root.
  // The injector will retry; leave no half-initialized bridge behind.
  if (!document.documentElement) return;
  const version = 12;
  if (window.__FSTStore?.version === version) return;
  window.__FSTStore?.dispose?.();
  const bridge = window.__FST = { version: 1, requests: {}, responses: {} };
  let disposed = false, currentApp = '', card = null, job = null;
  let status = { installed: [], busy: false }, connectionError = '';
  let timer, scheduled, polling = false, submitting = false, cancelling = false;
  let adding = false, cartError = '';
  let nextRequest = 0;
  const t = value => Object.prototype.hasOwnProperty.call(status.translations || {}, value) ? status.translations[value] : value;
  const labels = {
    downloading: 'Downloading manifest…', installing: 'Installing manifest…',
    stopping: 'Closing Steam…', partial: 'Bundle partially installed', restarting: 'Restarting Steam…', complete: 'Done. Restarting Steam.',
    cancelled: 'Batch cancelled.', failed: 'Could not add game'
  };
  const appId = () => /^\/app\/(\d+)(?:\/|$)/.exec(location.pathname)?.[1] || '';
  const terminal = state => ['complete', 'partial', 'failed', 'cancelled'].includes(state);
  const bundlePage = () => /^\/(bundle|sub)\/\d+(?:\/|$)/.test(location.pathname);
  const pageId = () => bundlePage() ? location.pathname.match(/^\/(bundle|sub)\/(\d+)/).slice(1).join(':') : appId();
  // Read only the bundle/package contents, never recommendations or purchase links.
  const bundleRows = () => Array.from(document.querySelectorAll('.bundle_package_item .tab_item[data-ds-appid], .package_landing_page_item_list .tab_item[data-ds-appid]'));
  function bundleApps() {
    return [...new Set(bundleRows()
      .flatMap(el => el.getAttribute('data-ds-appid').split(',').map(id => id.trim())).filter(id => /^[1-9][0-9]{0,9}$/.test(id)))];
  }
  function rpc(method, args = {}) {
    const id = `fst-${Date.now()}-${++nextRequest}`;
    bridge.requests[id] = { method, args };
    const deadline = Date.now() + 15000;
    return new Promise((resolve, reject) => {
      function check() {
        if (Object.prototype.hasOwnProperty.call(bridge.responses, id)) {
          const response = bridge.responses[id];
          delete bridge.responses[id];
          if (response.error) reject(new Error(response.error));
          else resolve(response.result);
          return;
        }
        if (disposed || Date.now() >= deadline) {
          delete bridge.requests[id];
          reject(new Error('No response from FST. Check its tray icon.'));
          return;
        }
        setTimeout(check, 100);
      }
      check();
    });
  }
  function render() {
    if (!card || !card.isConnected) return;
    const button = card.querySelector('button');
    const note = card.querySelector('[data-fst-message]');
    const ids = bundlePage() ? bundleApps() : [currentApp];
    const installed = ids.length > 0 && ids.every(app => (status.installed || []).some(id => String(id) === app));
    // Active jobs provide global progress/cancellation. Only a job submitted
    // from this page can supply this page's terminal result.
    const pageJob = job?.appid === currentApp ? job : null;
    const active = submitting || (job && !terminal(job.state));
    const state = pageJob?.state;
    const buttonText = status.connected === false ? 'Connect Ryuu' : active && pageJob ? (labels[state] || 'Preparing…') : submitting ? 'Preparing…' :
      (installed || state === 'complete' ? 'Added to library' : bundlePage() ? 'Add bundle to library' : 'Add to library for free');
    const queued = ids.length > 0 && ids.every(id => status.installed?.includes(id) || status.cart?.includes(id));
    const message = connectionError || cartError || (status.connected === false ? 'Sign in with Discord' : '') || pageJob?.message ||
      (active ? job?.message || labels[job?.state] : '') || (state ? labels[state] : '') ||
      (status.busy ? 'Another installation is running. Please wait.' : queued && !installed ? 'Open Cart in FST to install selected games.' : '');
    if (button.textContent !== t(buttonText)) button.textContent = t(buttonText);
    if (note.textContent !== t(message)) note.textContent = t(message);
    note.hidden = !message;
    const drm = card.querySelector('[data-fst-drm]');
    const hasDenuvo = Array.from(document.querySelectorAll('.DRM_notice')).some(el => /denuvo/i.test(el.textContent));
    const drmText = hasDenuvo ? 'Denuvo' : '';
    if (drm.textContent !== drmText) drm.textContent = drmText;
    drm.dataset.present = String(hasDenuvo);
    drm.hidden = !hasDenuvo;
    drm.title = t('According to the Steam store page');
    button.disabled = Boolean(adding || active || (status.connected !== false && (installed || state === 'complete')) || status.busy || connectionError || !ids.length);
    card.dataset.error = String(state === 'failed' || state === 'partial' || Boolean(connectionError || cartError));
    button.setAttribute('aria-busy', String(Boolean(active)));
    const cart = card.querySelector('[data-fst-cart]');
    cart.hidden = !Array.isArray(status.cart) || installed || !ids.length;
    cart.disabled = queued || adding || Boolean(connectionError || status.busy || active);
    const cartText = t(queued ? 'In FST cart' : 'Add to FST cart');
    if (cart.textContent !== cartText) cart.textContent = cartText;
    const cancel = card.querySelector('[data-fst-cancel]');
    cancel.hidden = !(status.batchCancel && job?.id && !terminal(job.state) && (job.canCancel || job.cancellationRequested));
    cancel.disabled = cancelling || !job?.canCancel || Boolean(job?.cancellationRequested);
    cancel.textContent = t(cancelling || job?.cancellationRequested ? 'Cancelling…' : 'Cancel batch');
  }
  async function addToCart() {
    if (adding || !Array.isArray(status.cart) || currentApp !== pageId()) return;
    const page = currentApp;
    const names = new Map();
    if (bundlePage()) {
      for (const row of bundleRows()) {
        const id = row.getAttribute('data-ds-appid').trim();
        if (!id.includes(',')) names.set(id, row.querySelector?.('.tab_item_name')?.textContent);
      }
    } else {
      names.set(page, document.querySelector('#appHubAppName')?.textContent);
    }
    const apps = (bundlePage() ? bundleApps() : [page])
      .filter(id => !status.installed?.includes(id) && !status.cart.includes(id))
      .map(appid => ({ appid, name: (names.get(appid) || '').trim().slice(0, 256) }));
    if (!apps.length) return;
    adding = true; cartError = ''; render();
    try {
      const updated = await rpc('addToCart', { apps });
      status.cart = updated;
    } catch (error) {
      if (page === currentApp) cartError = error.message;
    } finally { adding = false; render(); }
    refresh();
  }
  async function install() {
    if (status.connected === false) { try { await rpc('connect'); } catch { connectionError = 'Open the Ryuu connection from the FST tray menu.'; render(); } return; }
    if (submitting || job && !terminal(job.state)) return;
    const id = currentApp;
    submitting = true; cartError = ''; job = null; render();
    try {
      const result = bundlePage()
        ? await rpc('installBatch', { appids: bundleApps().filter(app => !(status.installed || []).includes(app)) })
        : await rpc('install', { appid: id });
      if (!result.jobId) throw new Error('The service did not return an installation ID.');
      job = { id: result.jobId, appid: id, state: 'downloading', message: '' };
      connectionError = '';
    } catch (error) {
      job = { appid: id, state: 'failed', message: error.message || 'Connection to FST failed.' };
    } finally { submitting = false; render(); }
    refresh();
  }
  async function cancelBatch() {
    if (cancelling || !job?.canCancel) return;
    const activeJob = job;
    cancelling = true; render();
    try {
      const result = await rpc('cancelBatch', { jobId: activeJob.id });
      if (job?.id === activeJob.id && result.cancellationRequested)
        job = { ...job, canCancel: false, cancellationRequested: true };
    } catch (error) { connectionError = error.message; }
    finally { cancelling = false; render(); }
    refresh();
  }
  function reconcile() {
    if (disposed) return;
    const id = bundlePage() ? (status.batchInstall ? pageId() : '') : appId();
    if (id !== currentApp) {
      card?.remove(); card = null; currentApp = id; cartError = '';
      if (job?.appid !== id && terminal(job?.state)) job = null;
    }
    if (!id) return;
    if (!card?.isConnected) {
      const host = document.querySelector('#game_area_purchase') ||
        document.querySelector('.game_area_purchase') || document.querySelector('.game_area_purchase_game') ||
        (bundlePage() ? document.querySelector('.bundle_contents') || document.querySelector('.package_contents') : null);
      if (!host) return;
      card = document.createElement('section');
      card.id = 'fst-store-action';
      card.setAttribute('aria-label', 'FST');
      const button = document.createElement('button');
      button.type = 'button'; button.addEventListener('click', install);
      const note = document.createElement('div');
      note.dataset.fstMessage = ''; note.setAttribute('role', 'status');
      note.setAttribute('aria-live', 'polite');
      const actions = document.createElement('div'); actions.dataset.fstActions = '';
      const drm = document.createElement('span'); drm.dataset.fstDrm = ''; drm.title = 'According to the Steam store page';
      const cancel = document.createElement('button');
      cancel.type = 'button'; cancel.dataset.fstCancel = ''; cancel.hidden = true;
      cancel.addEventListener('click', cancelBatch);
      const cart = document.createElement('button');
      cart.type = 'button'; cart.dataset.fstCart = ''; cart.hidden = true;
      cart.addEventListener('click', addToCart);
      actions.append(button, cart, drm, cancel); card.append(actions, note); host.prepend(card);
    }
    render();
  }
  async function refresh() {
    if (disposed || polling) return;
    polling = true;
    try {
      status = await rpc('status');
      if (status.activeBatchJobId && status.activeBatchJobId !== job?.id && (!job?.id || terminal(job.state))) {
        // Recovery knows the global job ID, not its originating page. Installed
        // AppIDs from status remain the authority for this page after completion.
        job = { id: status.activeBatchJobId, appid: null, state: 'downloading', message: '' };
      }
      if (job?.id && !terminal(job.state)) {
        const activeJob = job;
        const update = await rpc('job', { jobId: activeJob.id });
        if (job === activeJob) {
          job = { ...activeJob, ...update, id: activeJob.id, appid: activeJob.appid };
          connectionError = '';
        }
      } else {
        connectionError = '';
      }
    } catch (error) {
      if (!disposed) connectionError = 'FST is unavailable. Check its tray icon.';
    } finally { polling = false; reconcile(); }
  }
  const style = document.createElement('style');
  style.id = 'fst-store-style';
  style.textContent = `
    #fst-store-action { box-sizing:border-box; margin:0 0 16px; padding:16px;
      background:linear-gradient(110deg,#273c4d,#1b2838); border:1px solid #3b5265;
      border-radius:3px; color:#c7d5e0; font:13px/1.45 Arial,sans-serif; }
    #fst-store-action button { border:0; border-radius:3px; padding:10px 20px;
      background:linear-gradient(90deg,#75b022,#588a1b); color:#fff; font:16px Arial,sans-serif;
      cursor:pointer; box-shadow:0 1px 3px #0005; }
    #fst-store-action [data-fst-actions] { display:flex; align-items:center; gap:18px; flex-wrap:wrap; }
    #fst-store-action [data-fst-drm] { color:#9ba6ad; font-size:12px; }
    #fst-store-action [data-fst-drm][data-present="true"] { color:#e4ba89; border:1px solid #846747; padding:4px 8px; border-radius:2px; }
    #fst-store-action button { padding-left:40px; background-color:#668f25; background-image:url("data:image/svg+xml,%3Csvg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 32 32'%3E%3Cpath fill='%23fff' d='M7 7h18v4H11v3h10v4H11v7H7zm15 15h3v3h-3z'/%3E%3C/svg%3E"); background-position:10px center; background-size:22px; background-repeat:no-repeat; }
    #fst-store-action [data-fst-cart], #fst-store-action [data-fst-cancel] { padding:10px 16px; background:#3b5265; font-size:13px; }
    #fst-store-action button:hover:not(:disabled) { background-color:#80b735; }
    #fst-store-action button:focus-visible { outline:2px solid #c7e6ff; outline-offset:3px; }
    #fst-store-action button:disabled { cursor:default; opacity:.65; }
    #fst-store-action [data-fst-message] { margin-top:9px; color:#a9bac7; overflow-wrap:anywhere; white-space:pre-line; }
    #fst-store-action[data-error="true"] [data-fst-message] { color:#f3b9ad; }
  `;
  (document.head || document.documentElement).append(style);
  const observer = new MutationObserver(() => {
    clearTimeout(scheduled); scheduled = setTimeout(reconcile, 120);
  });
  observer.observe(document.documentElement, { childList: true, subtree: true });
  timer = setInterval(() => { reconcile(); refresh(); }, 1500);
  window.__FSTStore = {
    version,
    dispose() {
      disposed = true; observer.disconnect(); clearInterval(timer); clearTimeout(scheduled);
      bridge.requests = {}; bridge.responses = {}; card?.remove(); style.remove();
    }
  };
  reconcile(); refresh();
})();
