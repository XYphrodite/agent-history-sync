const state = {
  agent: 'all',
  query: '',
  from: '',
  to: '',
  offset: 0,
  limit: 60,
  total: 0,
  items: [],
  selected: null, // { agent, sessionId }
  trace: null,
  toolsExpanded: false,
  toolsHidden: false,
  status: null,
  findMatches: [],
  findIndex: -1,
};

const els = {
  app: document.getElementById('app'),
  statusDot: document.getElementById('statusDot'),
  statusLine: document.getElementById('statusLine'),
  totalCount: document.getElementById('totalCount'),
  syncBtn: document.getElementById('syncBtn'),
  themeBtn: document.getElementById('themeBtn'),
  searchInput: document.getElementById('searchInput'),
  filterToggleBtn: document.getElementById('filterToggleBtn'),
  datePanel: document.getElementById('datePanel'),
  fromDate: document.getElementById('fromDate'),
  toDate: document.getElementById('toDate'),
  agentPills: document.getElementById('agentPills'),
  sessionList: document.getElementById('sessionList'),
  listFooter: document.getElementById('listFooter'),
  loadMoreBtn: document.getElementById('loadMoreBtn'),
  emptyState: document.getElementById('emptyState'),
  emptyMeta: document.getElementById('emptyMeta'),
  sessionView: document.getElementById('sessionView'),
  backBtn: document.getElementById('backBtn'),
  sessionTitle: document.getElementById('sessionTitle'),
  sessionAgent: document.getElementById('sessionAgent'),
  sessionDate: document.getElementById('sessionDate'),
  sessionIdBtn: document.getElementById('sessionIdBtn'),
  inSessionSearch: document.getElementById('inSessionSearch'),
  findCount: document.getElementById('findCount'),
  findPrevBtn: document.getElementById('findPrevBtn'),
  findNextBtn: document.getElementById('findNextBtn'),
  subagentsBtn: document.getElementById('subagentsBtn'),
  subagentsPanel: document.getElementById('subagentsPanel'),
  toggleToolsBtn: document.getElementById('toggleToolsBtn'),
  hideToolsBtn: document.getElementById('hideToolsBtn'),
  copyLinkBtn: document.getElementById('copyLinkBtn'),
  exportMdBtn: document.getElementById('exportMdBtn'),
  exportJsonBtn: document.getElementById('exportJsonBtn'),
  warningsBar: document.getElementById('warningsBar'),
  messagesContainer: document.getElementById('messagesContainer'),
  toast: document.getElementById('toast'),
};

let searchTimer = null;
let findTimer = null;
let toastTimer = null;

function showToast(msg) {
  els.toast.textContent = msg;
  els.toast.classList.remove('hidden');
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => els.toast.classList.add('hidden'), 2200);
}

function initTheme() {
  const saved = localStorage.getItem('agent-sync-theme');
  const prefersLight = window.matchMedia && window.matchMedia('(prefers-color-scheme: light)').matches;
  const theme = saved || (prefersLight ? 'light' : 'dark');
  document.documentElement.dataset.theme = theme;
}

function toggleTheme() {
  const next = document.documentElement.dataset.theme === 'light' ? 'dark' : 'light';
  document.documentElement.dataset.theme = next;
  localStorage.setItem('agent-sync-theme', next);
}

function formatDate(iso, compact = false) {
  if (!iso) return '';
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return iso;
  const now = new Date();
  const sameYear = d.getFullYear() === now.getFullYear();
  if (compact) {
    const diffMs = now - d;
    if (diffMs >= 0 && diffMs < 86400000) {
      return d.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' });
    }
    return d.toLocaleDateString([], sameYear
      ? { month: 'short', day: 'numeric' }
      : { year: 'numeric', month: 'short', day: 'numeric' });
  }
  return d.toLocaleString([], { year: 'numeric', month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit' });
}

function toIsoDate(d) {
  return d.toISOString().slice(0, 10);
}

async function fetchJson(url, opts) {
  const res = await fetch(url, opts);
  if (!res.ok) throw new Error(`HTTP ${res.status}`);
  return await res.json();
}

async function loadStatus() {
  try {
    const st = await fetchJson('/api/status');
    const prevRev = state.status?.lastRevision;
    const prevCount = state.status?.totalSessions;
    state.status = st;

    els.statusDot.className = 'brand-dot ' + (st.state || '');
    els.totalCount.textContent = st.totalSessions ? `(${st.totalSessions})` : '';

    if (st.state === 'syncing') {
      els.syncBtn.classList.add('spinning');
      els.statusLine.textContent = st.lastSyncSummary || 'Syncing encrypted mirror from Xeon…';
    } else if (st.state === 'error') {
      els.syncBtn.classList.remove('spinning');
      els.statusLine.textContent = st.lastError || 'Sync error';
    } else if (st.lastSyncedAt) {
      els.syncBtn.classList.remove('spinning');
      const rev = st.lastRevision ? st.lastRevision.slice(0, 8) : '';
      els.statusLine.textContent = `Synced ${formatDate(st.lastSyncedAt, true)} · rev ${rev}`;
    } else {
      els.syncBtn.classList.remove('spinning');
      els.statusLine.textContent = st.isReady ? `${st.totalSessions} sessions loaded` : 'Initializing mirror…';
    }

    els.emptyMeta.textContent = st.totalSessions
      ? `${st.totalSessions} sessions indexed across ${Object.keys(st.countsByAgent || {}).length} agents.`
      : 'Waiting for initial sync from server…';

    renderAgentPills(st.countsByAgent || {}, st.totalSessions || 0);

    if ((prevRev && st.lastRevision && prevRev !== st.lastRevision) ||
        (prevCount !== undefined && prevCount !== st.totalSessions)) {
      await loadSessions(true);
    }
  } catch (err) {
    els.statusDot.className = 'brand-dot error';
    els.statusLine.textContent = 'Server unreachable';
  }
}

function renderAgentPills(counts, total) {
  const entries = Object.entries(counts).sort((a, b) => b[1] - a[1]);
  const pills = [['all', 'All', total], ...entries.map(([k, v]) => [k, k, v])];
  els.agentPills.textContent = '';
  for (const [key, label, cnt] of pills) {
    const btn = document.createElement('button');
    btn.type = 'button';
    btn.className = 'pill' + (state.agent.toLowerCase() === key.toLowerCase() ? ' active' : '');
    btn.textContent = label;
    const span = document.createElement('span');
    span.className = 'cnt';
    span.textContent = String(cnt);
    btn.appendChild(span);
    btn.addEventListener('click', () => {
      state.agent = key;
      renderAgentPills(counts, total);
      loadSessions(true);
    });
    els.agentPills.appendChild(btn);
  }
}

async function loadSessions(reset = true) {
  if (reset) {
    state.offset = 0;
    state.items = [];
  }
  const params = new URLSearchParams();
  if (state.agent && state.agent !== 'all') params.set('agent', state.agent);
  if (state.query.trim()) params.set('q', state.query.trim());
  if (state.from) params.set('from', state.from);
  if (state.to) params.set('to', state.to);
  params.set('offset', String(state.offset));
  params.set('limit', String(state.limit));

  try {
    const data = await fetchJson('/api/sessions?' + params.toString());
    state.total = data.total;
    state.items = reset ? data.items : state.items.concat(data.items);
    state.offset = state.items.length;
    renderSessionList();
  } catch (err) {
    showToast('Failed to load sessions');
  }
}

function renderSessionList() {
  els.sessionList.textContent = '';
  if (state.items.length === 0) {
    const empty = document.createElement('div');
    empty.className = 'muted';
    empty.style.padding = '16px 10px';
    empty.textContent = state.query ? 'No matching sessions.' : 'No sessions yet.';
    els.sessionList.appendChild(empty);
  } else {
    for (const item of state.items) {
      const btn = document.createElement('button');
      btn.type = 'button';
      const isSelected = state.selected &&
        state.selected.agent.toLowerCase() === item.agent.toLowerCase() &&
        state.selected.sessionId === item.sessionId;
      btn.className = 'session-item' + (isSelected ? ' active' : '');

      const top = document.createElement('div');
      top.className = 'session-item-top';
      const badge = document.createElement('span');
      badge.className = `agent-badge agent-${item.agent}`;
      badge.textContent = item.agent;
      const dt = document.createElement('span');
      dt.className = 'session-item-date';
      dt.textContent = formatDate(item.lastModifiedAt, true);
      top.append(badge, dt);

      const title = document.createElement('div');
      title.className = 'session-item-title';
      title.textContent = item.title || item.sessionId;

      btn.append(top, title);
      if (item.snippet) {
        const snip = document.createElement('div');
        snip.className = 'session-item-snippet';
        snip.textContent = item.snippet;
        btn.appendChild(snip);
      }

      btn.addEventListener('click', () => openSession(item.agent, item.sessionId, true));
      els.sessionList.appendChild(btn);
    }
  }

  const remaining = state.total - state.items.length;
  if (remaining > 0) {
    els.listFooter.classList.remove('hidden');
    els.loadMoreBtn.textContent = `Load more (${remaining} remaining)`;
  } else {
    els.listFooter.classList.add('hidden');
  }
}

async function openSession(agent, sessionId, pushUrl = true) {
  state.selected = { agent, sessionId };
  renderSessionList();
  els.app.classList.add('reading');
  els.emptyState.classList.add('hidden');
  els.sessionView.classList.remove('hidden');
  els.subagentsPanel.classList.add('hidden');
  els.subagentsPanel.textContent = '';
  els.warningsBar.classList.add('hidden');
  els.messagesContainer.textContent = '';

  const loading = document.createElement('div');
  loading.className = 'muted';
  loading.style.padding = '24px';
  loading.textContent = 'Loading conversation…';
  els.messagesContainer.appendChild(loading);

  if (pushUrl) {
    const url = `/session/${encodeURIComponent(agent)}/${encodeURIComponent(sessionId)}`;
    if (window.location.pathname !== url) history.pushState({ agent, sessionId }, '', url);
  }

  try {
    const data = await fetchJson(`/api/sessions/${encodeURIComponent(agent)}/${encodeURIComponent(sessionId)}`);
    state.trace = data;
    state.toolsExpanded = false;
    els.toggleToolsBtn.textContent = 'Expand tools';
    els.inSessionSearch.value = '';
    els.findCount.textContent = '';
    state.findMatches = [];
    state.findIndex = -1;

    els.sessionTitle.textContent = data.title || data.sessionId;
    document.title = `${data.title || data.sessionId} · agent-sync`;
    els.sessionAgent.textContent = data.agent;
    els.sessionAgent.className = `agent-badge agent-${data.agent}`;
    els.sessionDate.textContent = formatDate(data.lastModifiedAt, false);
    els.sessionIdBtn.textContent = data.sessionId;

    const baseExport = `/api/sessions/${encodeURIComponent(data.agent)}/${encodeURIComponent(data.sessionId)}/export`;
    els.exportMdBtn.href = `${baseExport}?format=md`;
    els.exportJsonBtn.href = `${baseExport}?format=json`;

    els.subagentsBtn.classList.toggle('hidden', !data.canHaveSubagents);

    if (data.warnings && data.warnings.length > 0) {
      els.warningsBar.textContent = data.warnings.join(' ');
      els.warningsBar.classList.remove('hidden');
    }

    renderEntries(data.entries || []);
    els.messagesContainer.scrollTop = 0;
  } catch (err) {
    els.messagesContainer.textContent = '';
    const box = document.createElement('div');
    box.className = 'warnings-bar';
    box.textContent = `Could not load session (${err.message}).`;
    els.messagesContainer.appendChild(box);
  }
}

function formatEntryPreview(entry) {
  const raw = (entry.text || '').trim();
  if (!raw) return '';
  if (entry.kind === 'tool_call' && raw.startsWith('{')) {
    try {
      const obj = JSON.parse(raw);
      if (obj && typeof obj === 'object') {
        const primaryKeys = ['command', 'CommandLine', 'cmd', 'file_path', 'path', 'Path', 'query', 'Query', 'url', 'pattern', 'prompt', 'Prompt'];
        for (const k of primaryKeys) {
          if (typeof obj[k] === 'string' && obj[k].trim()) {
            return obj[k].replace(/\s+/g, ' ').trim().slice(0, 140);
          }
        }
      }
    } catch {
      // Fallback to raw text
    }
  }
  return raw.replace(/\s+/g, ' ').slice(0, 140);
}

function renderEntries(entries) {
  els.messagesContainer.textContent = '';
  if (entries.length === 0) {
    const empty = document.createElement('div');
    empty.className = 'muted';
    empty.textContent = 'No readable entries in this session.';
    els.messagesContainer.appendChild(empty);
    return;
  }

  for (const e of entries) {
    const card = document.createElement('article');
    card.className = `entry entry-${e.kind}`;
    card.dataset.index = String(e.index);

    if (e.kind === 'user' || e.kind === 'assistant') {
      const head = document.createElement('div');
      head.className = 'entry-head';
      const role = document.createElement('span');
      role.className = 'entry-role';
      role.textContent = e.label || (e.kind === 'user' ? 'User' : 'Assistant');
      const ts = document.createElement('span');
      ts.textContent = e.timestamp ? formatDate(e.timestamp, false) : '';
      head.append(role, ts);

      const body = document.createElement('div');
      body.className = 'entry-body md';
      renderMarkdownInto(body, e.text || '');
      card.append(head, body);
    } else {
      const details = document.createElement('details');
      details.open = state.toolsExpanded;

      const summary = document.createElement('summary');
      const arrow = document.createElement('span');
      arrow.className = 'summary-arrow';
      arrow.textContent = '▶';
      const tag = document.createElement('span');
      tag.className = 'summary-tag';
      tag.textContent = e.label || e.kind;
      const preview = document.createElement('span');
      preview.className = 'summary-preview';
      preview.textContent = formatEntryPreview(e);
      const meta = document.createElement('span');
      meta.className = 'summary-meta';
      const chars = (e.text || '').length;
      meta.textContent = chars > 1000 ? `${(chars / 1000).toFixed(1)}k chars` : `${chars} chars`;
      summary.append(arrow, tag, preview, meta);

      const body = document.createElement('div');
      body.className = 'details-body';
      if (e.kind === 'thinking') {
        const md = document.createElement('div');
        md.className = 'md';
        renderMarkdownInto(md, e.text || '');
        body.appendChild(md);
      } else {
        const pre = document.createElement('pre');
        pre.className = 'raw-pre';
        pre.textContent = e.text || '';
        body.appendChild(pre);
      }

      details.append(summary, body);
      card.appendChild(details);
    }

    els.messagesContainer.appendChild(card);
  }
}

/* Safe, dependency-free Markdown -> DOM renderer (no unsanitized innerHTML) */
function renderMarkdownInto(container, text) {
  const lines = text.replace(/\r\n/g, '\n').split('\n');
  let i = 0;

  while (i < lines.length) {
    const line = lines[i];

    // Fenced code block
    const fenceMatch = line.match(/^(`{3,}|~{3,})(.*)$/);
    if (fenceMatch) {
      const fenceChar = fenceMatch[1][0];
      const fenceLen = fenceMatch[1].length;
      const lang = fenceMatch[2].trim();
      const codeLines = [];
      i++;
      while (i < lines.length) {
        const closeMatch = lines[i].match(new RegExp(`^${fenceChar}{${fenceLen},}\\s*$`));
        if (closeMatch) { i++; break; }
        codeLines.push(lines[i]);
        i++;
      }
      const codeText = codeLines.join('\n');
      const wrap = document.createElement('div');
      wrap.className = 'code-block';
      const head = document.createElement('div');
      head.className = 'code-head';
      const langSpan = document.createElement('span');
      langSpan.textContent = lang || 'text';
      const copyBtn = document.createElement('button');
      copyBtn.type = 'button';
      copyBtn.className = 'code-copy';
      copyBtn.textContent = 'Copy';
      copyBtn.addEventListener('click', () => {
        navigator.clipboard?.writeText(codeText).then(() => showToast('Code copied'));
      });
      head.append(langSpan, copyBtn);
      const pre = document.createElement('pre');
      const code = document.createElement('code');
      code.textContent = codeText;
      pre.appendChild(code);
      wrap.append(head, pre);
      container.appendChild(wrap);
      continue;
    }

    if (line.trim() === '') { i++; continue; }

    // Heading
    const heading = line.match(/^(#{1,4})\s+(.+)$/);
    if (heading) {
      const h = document.createElement('h' + heading[1].length);
      appendInline(h, heading[2]);
      container.appendChild(h);
      i++;
      continue;
    }

    // Horizontal rule
    if (/^(-{3,}|\*{3,}|_{3,})\s*$/.test(line)) {
      container.appendChild(document.createElement('hr'));
      i++;
      continue;
    }

    // Blockquote
    if (line.startsWith('>')) {
      const bq = document.createElement('blockquote');
      const qLines = [];
      while (i < lines.length && lines[i].startsWith('>')) {
        qLines.push(lines[i].replace(/^>\s?/, ''));
        i++;
      }
      renderMarkdownInto(bq, qLines.join('\n'));
      container.appendChild(bq);
      continue;
    }

    // Unordered or ordered list
    if (/^\s*[-*+]\s+/.test(line) || /^\s*\d+\.\s+/.test(line)) {
      const ordered = /^\s*\d+\.\s+/.test(line);
      const list = document.createElement(ordered ? 'ol' : 'ul');
      const re = ordered ? /^\s*\d+\.\s+(.*)$/ : /^\s*[-*+]\s+(.*)$/;
      while (i < lines.length) {
        const m = lines[i].match(re);
        if (!m) break;
        const li = document.createElement('li');
        appendInline(li, m[1]);
        list.appendChild(li);
        i++;
      }
      container.appendChild(list);
      continue;
    }

    // GFM Table (header row + separator row like |---|---|)
    if (
      line.includes('|') &&
      i + 1 < lines.length &&
      /^\s*\|?\s*:?-{3,}:?\s*(\|\s*:?-{3,}:?\s*)+\|?\s*$/.test(lines[i + 1])
    ) {
      const parseRow = (row) => {
        let s = row.trim();
        if (s.startsWith('|')) s = s.slice(1);
        if (s.endsWith('|')) s = s.slice(0, -1);
        return s.split('|').map((c) => c.trim());
      };
      const headers = parseRow(line);
      i += 2;
      const bodyRows = [];
      while (i < lines.length && lines[i].trim() !== '' && lines[i].includes('|')) {
        bodyRows.push(parseRow(lines[i]));
        i++;
      }
      const wrap = document.createElement('div');
      wrap.className = 'table-wrap';
      const table = document.createElement('table');
      const thead = document.createElement('thead');
      const htr = document.createElement('tr');
      for (const h of headers) {
        const th = document.createElement('th');
        appendInline(th, h);
        htr.appendChild(th);
      }
      thead.appendChild(htr);
      table.appendChild(thead);
      if (bodyRows.length > 0) {
        const tbody = document.createElement('tbody');
        for (const r of bodyRows) {
          const tr = document.createElement('tr');
          for (let c = 0; c < Math.max(headers.length, r.length); c++) {
            const td = document.createElement('td');
            appendInline(td, r[c] || '');
            tr.appendChild(td);
          }
          tbody.appendChild(tr);
        }
        table.appendChild(tbody);
      }
      wrap.appendChild(table);
      container.appendChild(wrap);
      continue;
    }

    // Paragraph
    const pLines = [];
    while (
      i < lines.length &&
      lines[i].trim() !== '' &&
      !/^(`{3,}|~{3,})/.test(lines[i]) &&
      !/^#{1,4}\s+/.test(lines[i]) &&
      !lines[i].startsWith('>') &&
      !/^\s*[-*+]\s+/.test(lines[i]) &&
      !/^\s*\d+\.\s+/.test(lines[i]) &&
      !(lines[i].includes('|') && i + 1 < lines.length && /^\s*\|?\s*:?-{3,}:?\s*(\|\s*:?-{3,}:?\s*)+\|?\s*$/.test(lines[i + 1]))
    ) {
      pLines.push(lines[i]);
      i++;
    }
    const p = document.createElement('p');
    pLines.forEach((pl, idx) => {
      if (idx > 0) p.appendChild(document.createElement('br'));
      appendInline(p, pl);
    });
    container.appendChild(p);
  }
}

function appendInline(parent, text) {
  const tokenRe = /(`[^`]+`|\*\*[^*]+\*\*|\[[^\]]+\]\((https?:\/\/[^\s)]+)\))/g;
  let last = 0;
  let m;
  while ((m = tokenRe.exec(text)) !== null) {
    if (m.index > last) parent.appendChild(document.createTextNode(text.slice(last, m.index)));
    const tok = m[0];
    if (tok.startsWith('`')) {
      const code = document.createElement('code');
      code.textContent = tok.slice(1, -1);
      parent.appendChild(code);
    } else if (tok.startsWith('**')) {
      const strong = document.createElement('strong');
      strong.textContent = tok.slice(2, -2);
      parent.appendChild(strong);
    } else if (tok.startsWith('[')) {
      const closeBracket = tok.indexOf('](');
      const label = tok.slice(1, closeBracket);
      const href = m[2];
      const a = document.createElement('a');
      a.href = href;
      a.target = '_blank';
      a.rel = 'noopener noreferrer';
      a.textContent = label;
      parent.appendChild(a);
    }
    last = m.index + tok.length;
  }
  if (last < text.length) parent.appendChild(document.createTextNode(text.slice(last)));
}

/* In-session literal search */
function clearHighlights() {
  for (const mark of els.messagesContainer.querySelectorAll('mark.hit')) {
    const parent = mark.parentNode;
    parent.replaceChild(document.createTextNode(mark.textContent), mark);
    parent.normalize();
  }
  state.findMatches = [];
  state.findIndex = -1;
  els.findCount.textContent = '';
}

function runInSessionFind() {
  clearHighlights();
  const q = els.inSessionSearch.value.trim();
  if (!q) return;
  const qLower = q.toLowerCase();

  const walker = document.createTreeWalker(els.messagesContainer, NodeFilter.SHOW_TEXT);
  const textNodes = [];
  let node;
  while ((node = walker.nextNode())) {
    if (node.nodeValue && node.nodeValue.toLowerCase().includes(qLower)) textNodes.push(node);
  }

  for (const tn of textNodes) {
    const val = tn.nodeValue;
    const lower = val.toLowerCase();
    const frag = document.createDocumentFragment();
    let idx = 0;
    let pos;
    while ((pos = lower.indexOf(qLower, idx)) !== -1) {
      if (pos > idx) frag.appendChild(document.createTextNode(val.slice(idx, pos)));
      const mark = document.createElement('mark');
      mark.className = 'hit';
      mark.textContent = val.slice(pos, pos + q.length);
      frag.appendChild(mark);
      state.findMatches.push(mark);
      idx = pos + q.length;
    }
    if (idx < val.length) frag.appendChild(document.createTextNode(val.slice(idx)));
    tn.parentNode.replaceChild(frag, tn);
  }

  if (state.findMatches.length > 0) {
    jumpFind(0);
  } else {
    els.findCount.textContent = '0 / 0';
  }
}

function jumpFind(nextIdx) {
  if (state.findMatches.length === 0) return;
  if (state.findIndex >= 0 && state.findMatches[state.findIndex]) {
    state.findMatches[state.findIndex].classList.remove('current');
  }
  state.findIndex = (nextIdx + state.findMatches.length) % state.findMatches.length;
  const target = state.findMatches[state.findIndex];
  target.classList.add('current');
  const details = target.closest('details');
  if (details) details.open = true;
  target.scrollIntoView({ behavior: 'smooth', block: 'center' });
  els.findCount.textContent = `${state.findIndex + 1} / ${state.findMatches.length}`;
}

async function toggleSubagents() {
  if (!state.selected) return;
  if (!els.subagentsPanel.classList.contains('hidden')) {
    els.subagentsPanel.classList.add('hidden');
    return;
  }
  els.subagentsPanel.classList.remove('hidden');
  els.subagentsPanel.textContent = 'Loading subagents…';
  try {
    const { agent, sessionId } = state.selected;
    const tree = await fetchJson(`/api/sessions/${encodeURIComponent(agent)}/${encodeURIComponent(sessionId)}/family`);
    els.subagentsPanel.textContent = '';
    const renderNode = (n, depth) => {
      const row = document.createElement('div');
      const isCur = state.selected && state.selected.sessionId === n.sessionId;
      row.className = 'subagent-node' + (isCur ? ' current' : '');
      row.style.paddingLeft = `${6 + depth * 16}px`;
      row.textContent = `${depth > 0 ? '↳ ' : ''}${n.title || n.sessionId}`;
      row.addEventListener('click', () => openSession(n.agent, n.sessionId, true));
      els.subagentsPanel.appendChild(row);
      for (const ch of n.children || []) renderNode(ch, depth + 1);
    };
    if (!tree.children || tree.children.length === 0) {
      els.subagentsPanel.textContent = 'No subagents recorded for this conversation.';
    } else {
      renderNode(tree, 0);
    }
  } catch {
    els.subagentsPanel.textContent = 'Could not load subagent tree.';
  }
}

function checkRouteFromUrl() {
  const m = window.location.pathname.match(/^\/session\/([^/]+)\/([^/]+)$/);
  if (m) {
    openSession(decodeURIComponent(m[1]), decodeURIComponent(m[2]), false);
  } else {
    els.app.classList.remove('reading');
  }
}

/* Wire events */
initTheme();
els.themeBtn.addEventListener('click', toggleTheme);

els.syncBtn.addEventListener('click', async () => {
  try {
    els.syncBtn.classList.add('spinning');
    await fetchJson('/api/sync', { method: 'POST', headers: { 'X-Requested-With': 'agent-sync-web' } });
    showToast('Sync triggered');
    setTimeout(loadStatus, 1000);
  } catch {
    els.syncBtn.classList.remove('spinning');
    showToast('Sync trigger failed');
  }
});

els.searchInput.addEventListener('input', () => {
  clearTimeout(searchTimer);
  searchTimer = setTimeout(() => {
    state.query = els.searchInput.value;
    loadSessions(true);
  }, 240);
});

els.filterToggleBtn.addEventListener('click', () => els.datePanel.classList.toggle('hidden'));

els.fromDate.addEventListener('change', () => { state.from = els.fromDate.value; loadSessions(true); });
els.toDate.addEventListener('change', () => { state.to = els.toDate.value; loadSessions(true); });

for (const btn of document.querySelectorAll('.preset-btn')) {
  btn.addEventListener('click', () => {
    const now = new Date();
    if (btn.dataset.older) {
      const d = new Date(now.getTime() - Number(btn.dataset.older) * 86400000);
      state.from = '';
      state.to = toIsoDate(d);
    } else if (btn.dataset.days) {
      const d = new Date(now.getTime() - Number(btn.dataset.days) * 86400000);
      state.from = toIsoDate(d);
      state.to = '';
    } else {
      state.from = '';
      state.to = '';
    }
    els.fromDate.value = state.from;
    els.toDate.value = state.to;
    loadSessions(true);
  });
}

els.loadMoreBtn.addEventListener('click', () => loadSessions(false));
els.backBtn.addEventListener('click', () => {
  els.app.classList.remove('reading');
  if (window.location.pathname !== '/') history.pushState({}, '', '/');
});

els.sessionIdBtn.addEventListener('click', () => {
  if (!state.selected) return;
  navigator.clipboard?.writeText(state.selected.sessionId).then(() => showToast('Session ID copied'));
});

els.copyLinkBtn.addEventListener('click', () => {
  navigator.clipboard?.writeText(window.location.href).then(() => showToast('Direct link copied'));
});

els.toggleToolsBtn.addEventListener('click', () => {
  state.toolsExpanded = !state.toolsExpanded;
  els.toggleToolsBtn.textContent = state.toolsExpanded ? 'Collapse tools' : 'Expand tools';
  for (const d of els.messagesContainer.querySelectorAll('.entry details')) d.open = state.toolsExpanded;
});

els.hideToolsBtn.addEventListener('click', () => {
  state.toolsHidden = !state.toolsHidden;
  els.messagesContainer.classList.toggle('hide-tools', state.toolsHidden);
  els.hideToolsBtn.classList.toggle('active', state.toolsHidden);
  els.hideToolsBtn.textContent = state.toolsHidden ? 'Show tools' : 'Hide tools';
});

els.subagentsBtn.addEventListener('click', toggleSubagents);

els.inSessionSearch.addEventListener('input', () => {
  clearTimeout(findTimer);
  findTimer = setTimeout(runInSessionFind, 180);
});
els.findPrevBtn.addEventListener('click', () => jumpFind(state.findIndex - 1));
els.findNextBtn.addEventListener('click', () => jumpFind(state.findIndex + 1));

window.addEventListener('popstate', checkRouteFromUrl);

// Boot
await loadStatus();
await loadSessions(true);
checkRouteFromUrl();
setInterval(loadStatus, 10000);
