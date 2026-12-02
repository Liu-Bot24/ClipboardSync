let currentState = null;
let currentLanguage = 'zh-CN';
const i18n = window.ClipboardSyncI18n;
const historyEl = document.querySelector('#history');
const historyStatusEl = document.querySelector('#historyStatus');
const historyAlwaysOnTopEl = document.querySelector('#historyAlwaysOnTop');
const clearHistoryEl = document.querySelector('#clearHistory');
let renderedLanguage;
let renderedEvents = [];
const historyNodes = new Map();
let receivedLiveState = false;

function tr(key, params) {
  return i18n?.t ? i18n.t(currentLanguage, key, params) : key;
}

function normalizeLanguage(value) {
  return i18n?.normalizeLanguage ? i18n.normalizeLanguage(value) : 'zh-CN';
}

function translatedElements(selector) {
  return typeof document.querySelectorAll === 'function' ? [...document.querySelectorAll(selector)] : [];
}

function applyTranslations() {
  document.documentElement.lang = currentLanguage === 'en' ? 'en' : 'zh-CN';
  for (const element of translatedElements('[data-i18n]')) {
    element.textContent = tr(element.dataset.i18n);
  }
  for (const element of translatedElements('[data-i18n-title]')) {
    element.title = tr(element.dataset.i18nTitle);
  }
  for (const element of translatedElements('[data-i18n-aria-label]')) {
    element.setAttribute('aria-label', tr(element.dataset.i18nAriaLabel));
  }
}

function setHistoryStatus(text) {
  if (historyStatusEl && historyStatusEl.textContent !== text) {
    historyStatusEl.textContent = text;
  }
}

function historyLimitLabel() {
  const limit = Number(currentState?.settings?.historyDisplayLimit);
  return tr('history.latest', { limit: Number.isSafeInteger(limit) && limit > 0 ? limit : 30 });
}

function sameHistoryRow(previous, event) {
  return previous && previous.id === event.id && previous.contentType === event.contentType &&
    previous.sourceIp === event.sourceIp && previous.sourceDeviceId === event.sourceDeviceId &&
    previous.preview === event.preview && previous.imagePreviewSrc === event.imagePreviewSrc;
}

function renderHistory() {
  const events = currentState.history;
  const sameOrder = renderedLanguage === currentLanguage && events.length === renderedEvents.length &&
    events.every((event, i) => event.id === renderedEvents[i].id);
  if (renderedLanguage !== currentLanguage) {
    historyNodes.clear();
    renderedLanguage = currentLanguage;
  } else if (sameOrder && events.every((event, i) => sameHistoryRow(renderedEvents[i], event))) {
    return;
  }
  renderedEvents = events;
  const currentIds = new Set(events.map((event) => event.id));
  for (const id of historyNodes.keys()) if (!currentIds.has(id)) historyNodes.delete(id);
  if (!sameOrder) historyEl.replaceChildren();
  if (events.length === 0) {
    const empty = document.createElement('div');
    empty.className = 'empty history-empty';
    empty.textContent = tr('history.none');
    historyEl.append(empty);
    return;
  }

  for (const [index, event] of events.entries()) {
    const cached = historyNodes.get(event.id);
    if (sameHistoryRow(cached?.event, event)) {
      if (!sameOrder) historyEl.append(cached.button);
      continue;
    }
    const button = document.createElement('button');
    button.className = 'history-item';
    button.addEventListener('click', async () => {
      const result = await window.clipboardSync.applyHistory(event.id);
      if (result?.pasted) {
        setHistoryStatus(tr('history.pasted'));
      } else if (result?.permissionRequired) {
        setHistoryStatus(tr('history.permissionRequired'));
      } else if (result === false || result?.applied === false) {
        setHistoryStatus(tr('history.notFound'));
      } else {
        setHistoryStatus(tr('history.copied'));
      }
    });

    const ip = document.createElement('div');
    ip.className = 'history-ip';
    const sourceLabel = event.sourceIp || event.sourceDeviceId || tr('devices.unknownIp');
    ip.textContent = sourceLabel;
    ip.title = sourceLabel;

    const preview = document.createElement('div');
    preview.className = 'history-preview';
    if (event.contentType === 'text/plain') {
      preview.textContent = event.preview;
    } else {
      const media = document.createElement('span');
      media.className = 'history-image-preview';
      if (event.imagePreviewSrc) {
        const image = document.createElement('img');
        image.src = event.imagePreviewSrc;
        image.alt = tr('history.imageAlt');
        media.append(image);
      } else {
        const placeholder = document.createElement('span');
        placeholder.className = 'image-placeholder';
        placeholder.textContent = event.preview && event.preview !== '图片' ? event.preview : tr('history.image');
        media.append(placeholder);
      }

      preview.append(media);
    }

    button.append(ip, preview);
    historyNodes.set(event.id, { event, button });
    if (sameOrder) historyEl.replaceChild(button, historyEl.children[index]);
    else historyEl.append(button);
  }
}

function renderSettings() {
  if (historyAlwaysOnTopEl && currentState?.settings) {
    historyAlwaysOnTopEl.checked = Boolean(currentState.settings.historyAlwaysOnTop);
  }
}

function applyState(state) {
  currentState = state;
  currentLanguage = normalizeLanguage(state.settings?.language);
  if (currentLanguage !== renderedLanguage) applyTranslations();
  setHistoryStatus(historyLimitLabel());
  renderSettings();
  renderHistory();
}

window.clipboardSync.onState((state) => {
  receivedLiveState = true;
  applyState(state);
});
window.clipboardSync.getState().then((state) => {
  if (!receivedLiveState) applyState(state);
});
document.querySelector('#refreshHistory').addEventListener('click', () => window.clipboardSync.refresh());
historyAlwaysOnTopEl?.addEventListener('change', () =>
  window.clipboardSync.updateSetting({ historyAlwaysOnTop: historyAlwaysOnTopEl.checked })
);
clearHistoryEl?.addEventListener('click', async () => {
  const result = await window.clipboardSync.clearHistory();
  if (result?.cleared === false) {
    setHistoryStatus(tr('history.clearFailed'));
    return;
  }
  setHistoryStatus(tr('history.cleared'));
});
