// 환자 라벨 인쇄 (성함 · 용법 · QR) + 제품별 용법 DB. 2026-12-12 약사님 요청.
(() => {
  const $ = (id) => document.getElementById(id);
  const card = $('labelCard');
  if (!card) return;

  // QR이 열 사이트 주소 틀. {codes} 자리에 품목기준코드. 설정에서 바꿀 수 있음(비우면 약꼭꼭).
  const QR_DEFAULT = 'HTTPS://PHARMACYINFO.CO.KR/RX/{codes}';
  let qrTemplate = QR_DEFAULT;
  let products = [];
  let previewTimer = null;
  let previewUrl = null;

  const esc = (t) => String(t ?? '').replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
  const num = (id) => { const v = parseFloat($(id).value); return Number.isFinite(v) ? v : null; };

  function qrUrl() {
    const seqs = [];
    card.querySelectorAll('#labelProducts input[type=checkbox]:checked').forEach((c) => {
      const seq = c.dataset.seq;
      if (seq && !seqs.includes(seq)) seqs.push(seq);
    });
    return seqs.length ? qrTemplate.replace('{codes}', seqs.slice(0, 20).join('-')) : null;
  }

  function body() {
    return {
      nameLine: $('labelNameLine').value,
      usageText: $('labelUsageText').value,
      qrUrl: qrUrl(),
      includeQr: $('labelIncludeQr').checked,
      widthMm: num('labelWidth'), heightMm: num('labelHeight'), marginMm: num('labelMargin'),
      nameFontPt: num('labelNameFont'), usageFontPt: num('labelUsageFont'), qrSizeMm: num('labelQrSize'),
      printerName: $('labelPrinter').value,
      copies: parseInt($('labelCopies').value, 10) || 1
    };
  }

  function updateQrNote() {
    const withSeq = products.filter((p) => p.itemSeq).length;
    const note = $('labelQrNote');
    if (!products.length) note.textContent = '';
    else if (!withSeq) note.textContent = '이 처방전의 제품은 식약처 품목 번호를 찾지 못해 QR을 만들 수 없습니다.';
    else if (!qrUrl()) note.textContent = 'QR에 넣을 제품을 하나 이상 체크해 주세요.';
    else note.textContent = withSeq < products.length ? `제품 ${products.length}개 중 ${withSeq}개만 설명서를 찾을 수 있습니다.` : '';
  }

  function renderProducts() {
    const ul = $('labelProducts');
    if (!products.length) {
      ul.innerHTML = '<li class="muted" style="padding:8px;">아직 인식된 처방전이 없습니다.</li>';
      updateQrNote();
      return;
    }
    ul.innerHTML = products.map((p, i) => `
      <li style="display:flex;gap:8px;align-items:center;padding:6px 8px;border-bottom:1px solid #f1f5f9;">
        <input type="checkbox" data-seq="${esc(p.itemSeq || '')}" ${p.itemSeq ? 'checked' : 'disabled'} title="QR에 넣기" />
        <span style="flex:1;">${esc(p.name)}
          <span class="muted" style="font-size:0.8rem;">${p.frequency ? ' · 1일 ' + esc(p.frequency) + '회' : ''}${p.dbUsage ? ' · 용법 DB: ' + esc(p.dbUsage) : ''}</span>
        </span>
        <button type="button" class="btn-outline btn-sm" data-pick="${i}">용법 정하기</button>
      </li>`).join('');
    updateQrNote();
  }

  async function preview() {
    const b = body();
    if (!b.nameLine && !b.usageText) return;
    try {
      const res = await fetch('/api/label/preview', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(b) });
      if (!res.ok) return;
      const blob = await res.blob();
      if (previewUrl) URL.revokeObjectURL(previewUrl);
      previewUrl = URL.createObjectURL(blob);
      $('labelPreviewImg').src = previewUrl;
      $('labelPreviewImg').style.display = 'inline-block';
      $('labelPreviewEmpty').style.display = 'none';
    } catch { /* 미리보기는 조용히 넘어감 */ }
  }

  function schedulePreview() {
    clearTimeout(previewTimer);
    previewTimer = setTimeout(preview, 400);
  }

  // ── 최근 30분 처방전 목록 (서버 메모리에만 있음. 이 화면도 따로 저장하지 않는다) ──
  let selectedId = '';   // 지금 라벨에 채운 처방전
  let recentIds = [];

  function clearLabel() {
    selectedId = '';
    products = [];
    $('labelNameLine').value = '';
    $('labelUsageText').value = '';
    renderProducts();
    if (previewUrl) { URL.revokeObjectURL(previewUrl); previewUrl = null; }
    $('labelPreviewImg').removeAttribute('src');
    $('labelPreviewImg').style.display = 'none';
    $('labelPreviewEmpty').style.display = '';
    $('labelHint').textContent = '30분이 지나 처방전 목록에서 사라졌습니다. 라벨 내용도 비웠습니다.';
  }

  function renderRecent(items) {
    const box = $('recentRxList');
    $('recentRxClearBtn').style.display = items.length ? '' : 'none';
    if (!items.length) {
      box.innerHTML = '<span class="muted" style="font-size:0.9rem;">최근 30분 안에 인식한 처방전이 없습니다.</span>';
      return;
    }
    box.innerHTML = items.map((r) => {
      const on = r.id === selectedId;
      return `<button type="button" data-rx="${esc(r.id)}" title="약 ${r.drugCount}종 · ${r.minutesLeft}분 뒤 사라짐"
        style="padding:6px 12px;border-radius:999px;cursor:pointer;border:1px solid ${on ? '#2563eb' : '#cbd5e1'};background:${on ? '#2563eb' : '#fff'};color:${on ? '#fff' : '#0f172a'};font-weight:${on ? 700 : 500};">
        ${esc(r.patientName)} <span style="font-size:0.8rem;opacity:0.8;">${esc(r.time)}</span></button>`;
    }).join('');
  }

  async function loadRecent() {
    try {
      const d = await (await fetch('/api/recent-rx', { cache: 'no-store' })).json();
      const items = d.items || [];
      recentIds = items.map((r) => r.id);
      // 라벨에 채워 둔 처방전이 30분이 지나 사라졌으면 라벨 내용도 비운다.
      if (selectedId && !recentIds.includes(selectedId)) clearLabel();
      renderRecent(items);
    } catch { /* 서버가 꺼져 있으면 다음에 */ }
  }

  async function loadDraft(keepLayout, id) {
    try {
      const q = id ? '?id=' + encodeURIComponent(id) : '';
      const d = await (await fetch('/api/label/draft' + q, { cache: 'no-store' })).json();
      selectedId = d.id || '';
      products = d.products || [];
      qrTemplate = d.qrTemplate || QR_DEFAULT;
      if (!keepLayout) $('labelQrSite').value = d.qrSiteAddress || '';
      $('labelNameLine').value = d.nameLine || '';
      $('labelUsageText').value = d.usageText || '';
      if (!keepLayout) {
        const s = d.settings || {};
        $('labelIncludeQr').checked = s.includeQr !== false;
        $('labelWidth').value = s.widthMm ?? 50;
        $('labelHeight').value = s.heightMm ?? 30;
        $('labelMargin').value = s.marginMm ?? 2;
        $('labelNameFont').value = s.nameFontPt ?? 14;
        $('labelUsageFont').value = s.usageFontPt ?? 11;
        $('labelQrSize').value = s.qrSizeMm ?? 14;
        const sel = $('labelPrinter');
        const list = d.printers || [];
        sel.innerHTML = list.map((n) => `<option value="${esc(n)}">${esc(n)}</option>`).join('') || '<option value="">(프린터 없음)</option>';
        if (d.printer && list.includes(d.printer)) sel.value = d.printer;
      }
      $('labelHint').textContent = d.hasPrescription
        ? '위 목록에서 고른 처방전으로 채웠습니다. 아래 글은 인쇄 전에 마음대로 고칠 수 있습니다.'
        : '처방전을 인식하면 환자 성함·용법·QR이 자동으로 채워집니다. 직접 적어서 인쇄할 수도 있습니다.';
      renderProducts();
      schedulePreview();
      loadRecent();
    } catch { /* 서버가 아직 안 켜졌으면 다음에 */ }
  }

  async function print() {
    const btn = $('labelPrintBtn');
    const out = $('labelPrintResult');
    btn.disabled = true;
    out.style.color = '';
    out.textContent = '프린터로 보내는 중...';
    try {
      const res = await fetch('/api/label/print', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body()) });
      const r = await res.json();
      out.textContent = (r.success ? '✔ ' : '✖ ') + (r.message || '');
      out.style.color = r.success ? '#047857' : '#b91c1c';
    } catch {
      out.textContent = '✖ 인쇄하지 못했습니다. RxScanner가 켜져 있는지 봐 주세요.';
      out.style.color = '#b91c1c';
    }
    btn.disabled = false;
  }

  // ── 제품별 용법 DB ──
  function renderUsageDb(items) {
    const ul = $('usageDbList');
    if (!items || !items.length) {
      ul.innerHTML = '<li class="muted">아직 넣은 제품이 없습니다.</li>';
      return;
    }
    ul.innerHTML = items.map((u) => `
      <li style="display:flex;gap:8px;align-items:center;padding:5px 0;border-bottom:1px solid #f1f5f9;">
        <span style="flex:1;"><strong>${esc(u.productName || u.code)}</strong>
          <span class="muted" style="font-size:0.8rem;">${u.code ? ' (' + esc(u.code) + ')' : ''}</span> : ${esc(u.usage)}</span>
        <button type="button" class="btn-outline btn-sm" data-del-code="${esc(u.code || '')}" data-del-name="${esc(u.productName || '')}">빼기</button>
      </li>`).join('');
  }

  async function loadUsageDb() {
    try { renderUsageDb((await (await fetch('/api/product-usage')).json()).items); } catch { /* 다음에 */ }
  }

  async function saveUsage() {
    const msg = $('usageDbMsg');
    const payload = { productName: $('usageDbName').value.trim(), code: $('usageDbCode').value.trim(), usage: $('usageDbUsage').value.trim() };
    try {
      const res = await fetch('/api/product-usage', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(payload) });
      const r = await res.json();
      if (!res.ok) { msg.textContent = r.error || '저장하지 못했습니다.'; msg.style.color = '#b91c1c'; return; }
      msg.textContent = '저장했습니다.'; msg.style.color = '#047857';
      $('usageDbName').value = ''; $('usageDbCode').value = ''; $('usageDbUsage').value = '';
      renderUsageDb(r.items);
      loadDraft(true, selectedId); // 용법 줄을 새 DB로 다시 만든다
    } catch { msg.textContent = '저장하지 못했습니다.'; msg.style.color = '#b91c1c'; }
  }

  $('labelProducts').addEventListener('click', (e) => {
    const b = e.target.closest('[data-pick]');
    if (!b) return;
    const p = products[parseInt(b.dataset.pick, 10)];
    if (!p) return;
    $('usageDbName').value = p.name || '';
    $('usageDbCode').value = p.code || '';
    $('usageDbUsage').value = p.dbUsage || '';
    $('usageDbUsage').focus();
  });
  $('labelProducts').addEventListener('change', () => { updateQrNote(); schedulePreview(); });
  $('usageDbList').addEventListener('click', async (e) => {
    const b = e.target.closest('[data-del-name]');
    if (!b) return;
    const q = new URLSearchParams({ code: b.dataset.delCode, productName: b.dataset.delName });
    try {
      const r = await (await fetch('/api/product-usage?' + q, { method: 'DELETE' })).json();
      renderUsageDb(r.items);
      loadDraft(true, selectedId);
    } catch { /* 그대로 둠 */ }
  });
  $('usageDbSaveBtn').addEventListener('click', saveUsage);
  $('usageDbUsage').addEventListener('keydown', (e) => { if (e.key === 'Enter') { e.preventDefault(); saveUsage(); } });
  $('labelRefreshBtn').addEventListener('click', () => loadDraft(true));
  $('recentRxList').addEventListener('click', (e) => {
    const b = e.target.closest('[data-rx]');
    if (b) loadDraft(true, b.dataset.rx);
  });
  $('recentRxClearBtn').addEventListener('click', async () => {
    try { await fetch('/api/recent-rx', { method: 'DELETE' }); } catch { /* 다음에 */ }
    loadRecent();
  });
  setInterval(loadRecent, 20000); // 30분이 지난 이름은 화면에서도 사라진다
  $('labelPrintBtn').addEventListener('click', print);

  async function saveQrSite() {
    const out = $('labelQrSiteResult');
    try {
      const r = await fetch('/api/label/qr-site', {
        method: 'POST', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ address: $('labelQrSite').value })
      });
      const d = await r.json();
      if (!r.ok) { out.textContent = d.error || '저장하지 못했습니다.'; return; }
      qrTemplate = d.qrTemplate || QR_DEFAULT;
      $('labelQrSite').value = d.qrSiteAddress || '';
      out.textContent = d.qrSiteAddress ? '저장했습니다. QR 예: ' + qrTemplate.replace('{codes}', '품목번호') : '약꼭꼭(pharmacyinfo.co.kr)으로 돌렸습니다.';
      updateQrNote();
      schedulePreview();
    } catch { out.textContent = '저장하지 못했습니다.'; }
  }
  $('labelQrSiteSaveBtn').addEventListener('click', saveQrSite);
  $('labelQrSite').addEventListener('keydown', (e) => { if (e.key === 'Enter') { e.preventDefault(); saveQrSite(); } });
  ['labelNameLine', 'labelUsageText', 'labelIncludeQr', 'labelWidth', 'labelHeight', 'labelMargin', 'labelNameFont', 'labelUsageFont', 'labelQrSize']
    .forEach((id) => { $(id).addEventListener('input', schedulePreview); $(id).addEventListener('change', schedulePreview); });

  // 새 처방전이 인식되면 라벨 내용을 새로 채운다(모양·프린터는 그대로).
  try {
    const es = new EventSource('/api/events');
    es.addEventListener('scan', () => setTimeout(() => loadDraft(true), 300));
  } catch { /* 없어도 [다시 채우기] 버튼으로 됨 */ }

  loadDraft(false);
  loadUsageDb();
})();
