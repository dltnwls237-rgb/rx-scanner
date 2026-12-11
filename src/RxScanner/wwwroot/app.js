(() => {
  const $ = (id) => document.getElementById(id);

  let currentScan = null;
  let hasSavedPassphrase = false;
  let hasStampImage = false;
  let hasLatestScanImage = false;
  let previewDebounceTimer = null;

  function todayStampDateString() {
    const now = new Date();
    const y = now.getFullYear();
    const m = String(now.getMonth() + 1).padStart(2, '0');
    const d = String(now.getDate()).padStart(2, '0');
    return `${y}. ${m}. ${d}`;
  }

  async function init() {
    await loadStatus();
    await loadSettings();
    await loadWiaScanners();
    await loadMasterCustomDrugs();
    connectSse();
    bindEvents();
  }

  async function loadMasterCustomDrugs() {
    try {
      const res = await fetch('/api/drug-master/custom');
      const data = await res.json();
      renderMasterCustomDrugList(data.items || []);
    } catch { }
  }

  function renderMasterCustomDrugList(items) {
    const listEl = $('masterCustomDrugList');
    const badgeEl = $('masterCustomCountBadge');
    if (badgeEl) badgeEl.textContent = `${items.length}건`;
    if (!listEl) return;

    if (!items.length) {
      listEl.innerHTML = '<div class="muted" style="font-size:0.78rem;">직접 등록한 약가마스터 약품이 아직 없습니다.</div>';
      return;
    }

    listEl.innerHTML = '';
    items.forEach((m) => {
      const row = document.createElement('div');
      row.style.cssText = 'display:flex;align-items:center;justify-content:space-between;gap:6px;padding:5px 8px;border:1px solid #e2e8f0;border-radius:7px;background:#fff;font-size:0.82rem;';
      const left = document.createElement('span');
      left.innerHTML = `<strong>${escapeAttr(m.matchKeyword)}</strong> → <code style="background:#e0f2fe;padding:1px 5px;border-radius:4px;">${escapeAttr(m.mappedCode)}</code>`;
      const delBtn = document.createElement('button');
      delBtn.type = 'button';
      delBtn.className = 'btn-outline btn-sm';
      delBtn.textContent = '삭제';
      delBtn.addEventListener('click', async () => {
        const res = await fetch(`/api/drug-master/custom?drugName=${encodeURIComponent(m.matchKeyword)}&code=${encodeURIComponent(m.mappedCode || '')}`, { method: 'DELETE' });
        const d = await res.json().catch(() => ({}));
        if (res.ok) {
          renderMasterCustomDrugList(d.items || []);
          const dmBadge = $('drugMasterBadge');
          if (dmBadge && d.drugMasterInfo) dmBadge.textContent = `(${d.drugMasterInfo})`;
        } else {
          alert(d.error || '삭제 실패');
        }
      });
      row.appendChild(left);
      row.appendChild(delBtn);
      listEl.appendChild(row);
    });
  }

  function isValidDrugCode(raw) {
    const v = String(raw || '').trim();
    // 약국 자체 코드 A-CL처럼 가운데 '-'가 든 코드도 허용 (2026-12-11 약사님)
    if (/^[A-Za-z0-9]+(-[A-Za-z0-9]+)+$/.test(v)) return v.length >= 3 && v.length <= 16;
    if (!/^[A-Za-z0-9]{4,16}$/.test(v)) return false;
    const digits = (v.match(/\d/g) || []).length;
    return digits >= 2;
  }

  async function registerDrugInMaster(drugName, code) {
    const cleanName = String(drugName || '')
      .replace(/^\s*[\(\[\{]?\s*비급여\s*[\)\]\}]?\s*/gi, '')
      .trim();
    const cleanCode = String(code || '').trim().toUpperCase();
    if (!cleanName || !cleanCode) {
      return { ok: false, error: '약품명과 등록할 코드를 모두 입력해 주세요.' };
    }

    const res = await fetch('/api/drug-master/register', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ drugName: cleanName, code: cleanCode })
    });
    const data = await res.json().catch(() => ({}));
    if (!res.ok) return { ok: false, error: data.error || '약가마스터 등록 실패' };

    const dmBadge = $('drugMasterBadge');
    if (dmBadge && data.drugMasterInfo) {
      dmBadge.textContent = `(${data.drugMasterInfo})`;
    }
    if (Array.isArray(data.items)) {
      renderMasterCustomDrugList(data.items);
    }
    return {
      ok: true,
      drugName: data.drugName || cleanName,
      code: data.code || cleanCode,
      message: data.message || `약가마스터 등록 완료: '${cleanName}' → ${cleanCode}`
    };
  }

  async function loadWiaScanners() {
    const sel = $('wiaScannerSelect');
    if (!sel) return;
    const prevVal = sel.value || sel.dataset.savedDeviceId || '';
    try {
      const res = await fetch('/api/scanner/devices');
      const data = await res.json();
      const devices = data.devices || [];
      sel.innerHTML = '';
      if (devices.length === 0) {
        const opt = document.createElement('option');
        opt.value = '';
        opt.textContent = '연결된 WIA 스캐너 없음 (전원/USB 확인)';
        sel.appendChild(opt);
      } else {
        devices.forEach((d) => {
          const opt = document.createElement('option');
          opt.value = d.deviceId;
          opt.textContent = d.name;
          sel.appendChild(opt);
        });
        if (prevVal && devices.some((d) => d.deviceId === prevVal)) {
          sel.value = prevVal;
        }
      }
    } catch {
      sel.innerHTML = '<option value="">스캐너 목록 조회 실패</option>';
    }
  }

  async function loadStatus() {
    try {
      const res = await fetch('/api/status');
      const data = await res.json();
      $('ocrBadge').textContent = `OCR: ${data.ocrEngine}`;
      const kBadge = $('kordocStatusBadge');
      if (kBadge && data.kordocStatus) {
        kBadge.textContent = `(${data.kordocStatus})`;
        kBadge.style.color = data.kordocAvailable ? '#065f46' : '#b45309';
      }
      renderScannerWatchStatus(data.scannerWatch);
      renderArchiveNextStatus(data.archiveNext);
      renderStampStatus(data.stamp);
      const modeSel = $('defaultScanModeSelect');
      if (modeSel) modeSel.value = data.autoInputOnScan ? 'auto' : 'scan';
      const dmBadge = $('drugMasterBadge');
      if (dmBadge) {
        dmBadge.textContent = data.drugMasterCount > 0
          ? `(${data.drugMasterInfo || `${data.drugMasterCount.toLocaleString()}건 로드됨`})`
          : (data.drugMasterInfo ? `(${data.drugMasterInfo})` : '(미연결)');
      }
    } catch (err) {
      $('ocrBadge').textContent = '서버 연결 오류';
    }
  }

  function renderArchiveNextStatus(an) {
    if (!an) return;
    const seqInp = $('nextSeqInput');
    if (seqInp && document.activeElement !== seqInp) {
      seqInp.value = String(an.nextNumber || 1);
    }
    const prevEl = $('nextSeqPreview');
    if (prevEl) {
      const lockIcon = an.willEncrypt ? ' 🔒' : (an.missingPassphrase ? ' ⚠비밀번호없음' : '');
      prevEl.textContent = `→ ${an.previewFileName || ''}${lockIcon}`;
      prevEl.style.color = an.missingPassphrase ? '#b91c1c' : '#475569';
    }
    const encBadge = $('encryptStatusBadge');
    if (encBadge) {
      if (an.willEncrypt) {
        encBadge.textContent = '🔒 암호화 활성';
        encBadge.className = 'badge badge-offline';
      } else if (an.missingPassphrase) {
        encBadge.textContent = '⚠ 비밀번호 미설정';
        encBadge.className = 'badge badge-warn';
      } else {
        encBadge.textContent = '일반 저장 (꺼짐)';
        encBadge.className = 'badge badge-info';
      }
    }
  }

  function renderStampStatus(st) {
    if (!st) return;
    hasStampImage = !!st.hasStamp;
    hasLatestScanImage = !!st.hasLatestScan;
    const badge = $('stampBadge');
    if (badge) {
      if (hasStampImage) {
        badge.textContent = st.enabled ? '도장 적용중' : '등록됨(꺼짐)';
        badge.className = st.enabled ? 'badge badge-offline' : 'badge badge-info';
      } else {
        badge.textContent = '미등록';
        badge.className = 'badge badge-info';
      }
    }
    const delBtn = $('deleteStampBtn');
    if (delBtn) delBtn.style.display = hasStampImage ? 'inline-block' : 'none';
    const wrap = $('stampThumbWrap');
    if (wrap) {
      wrap.style.display = hasStampImage ? 'block' : 'none';
      if (hasStampImage) refreshStampThumb();
    }
  }

  function refreshStampThumb() {
    const img = $('stampThumbImg');
    if (!img || !hasStampImage) return;
    const dateVal = ($('stampDateInput')?.value || todayStampDateString()).trim();
    const dateY = $('settingStampDateY')?.value || '51';
    const color = $('settingStampColor')?.value || 'auto';
    img.src = `/api/stamp/preview?date=${encodeURIComponent(dateVal)}&dateY=${encodeURIComponent(dateY)}&color=${encodeURIComponent(color)}&t=${Date.now()}`;
  }

  function buildStampedPreviewUrl() {
    const x = $('settingStampX')?.value || '50';
    const y = $('settingStampY')?.value || '89';
    const w = $('settingStampW')?.value || '24';
    const dateY = $('settingStampDateY')?.value || '51';
    const dateVal = ($('stampDateInput')?.value || todayStampDateString()).trim();
    const color = $('settingStampColor')?.value || 'auto';
    const stamped = $('settingStampEnabled')?.checked !== false ? 'true' : 'false';
    return `/api/preview/current?stamped=${stamped}&x=${encodeURIComponent(x)}&y=${encodeURIComponent(y)}&w=${encodeURIComponent(w)}&dateY=${encodeURIComponent(dateY)}&date=${encodeURIComponent(dateVal)}&color=${encodeURIComponent(color)}&t=${Date.now()}`;
  }

  function syncStampSliderLabels() {
    const pairs = [
      ['settingStampX', 'stampXVal', 'modalStampX', 'modalStampXVal'],
      ['settingStampY', 'stampYVal', 'modalStampY', 'modalStampYVal'],
      ['settingStampW', 'stampWVal', 'modalStampW', 'modalStampWVal'],
      ['settingStampDateY', 'stampDateYVal', 'modalStampDateY', 'modalStampDateYVal']
    ];
    for (const [sId, sLbl, mId, mLbl] of pairs) {
      const val = $(sId)?.value;
      if (val !== undefined) {
        if ($(sLbl)) $(sLbl).textContent = val;
        if ($(mId)) $(mId).value = val;
        if ($(mLbl)) $(mLbl).textContent = val;
      }
    }
    const dVal = $('stampDateInput')?.value || todayStampDateString();
    if ($('modalStampDate') && document.activeElement !== $('modalStampDate')) {
      $('modalStampDate').value = dVal;
    }
  }

  function refreshPreviewModalImage() {
    const modal = $('stampPreviewModal');
    if (!modal || modal.style.display === 'none') return;
    const img = $('previewModalImg');
    const empty = $('previewModalEmpty');
    if (!hasLatestScanImage && !currentScan) {
      if (img) img.style.display = 'none';
      if (empty) empty.style.display = 'block';
      return;
    }
    if (empty) empty.style.display = 'none';
    if (img) {
      img.style.display = 'inline-block';
      img.src = buildStampedPreviewUrl();
    }
  }

  function openPreviewModal() {
    syncStampSliderLabels();
    const modal = $('stampPreviewModal');
    if (!modal) return;
    modal.style.display = 'flex';
    refreshPreviewModalImage();
  }

  function printStampedPrescription() {
    if (!hasLatestScanImage && !currentScan) {
      alert('출력할 스캔 처방전이 없습니다. 먼저 처방전을 스캔하거나 파일을 올려 주세요.');
      return;
    }
    const url = buildStampedPreviewUrl();
    const win = window.open('', '_blank', 'width=840,height=1040');
    if (!win) {
      alert('브라우저 팝업이 차단되어 있습니다. 이 사이트의 팝업을 허용해 주세요.');
      return;
    }
    win.document.write(`<!DOCTYPE html>
<html lang="ko"><head><meta charset="UTF-8" /><title>처방전 출력</title>
<style>
  @page { size: A4 portrait; margin: 0; }
  html, body { margin: 0; padding: 0; width: 100%; height: 100%; background: #fff; display: flex; align-items: center; justify-content: center; }
  img { max-width: 100%; max-height: 100vh; width: 100%; height: auto; object-fit: contain; display: block; }
</style></head><body>
  <img src="${url}" onload="setTimeout(function(){ window.focus(); window.print(); }, 120);" />
</body></html>`);
    win.document.close();
  }

  function renderScannerWatchStatus(sw) {
    const badge = $('scannerWatchBadge');
    const errEl = $('scannerWatchError');
    if (!badge) return;
    if (!sw || !sw.enabled) {
      badge.textContent = '꺼짐';
      badge.className = 'badge badge-info';
      if (errEl) errEl.textContent = '';
      return;
    }
    if (sw.watching) {
      badge.textContent = `감시 중 (${sw.processedCount || 0}건 처리)`;
      badge.className = 'badge badge-offline';
      if (errEl) errEl.textContent = '';
    } else {
      badge.textContent = '오류';
      badge.className = 'badge badge-warn';
      if (errEl) errEl.textContent = sw.lastError || '감시 폴더를 확인해 주세요.';
    }
  }

  async function loadSettings() {
    const res = await fetch('/api/settings');
    const s = await res.json();
    $('settingTarget').value = s.targetProgram || 'upharm';
    if ($('settingOcrEngine')) $('settingOcrEngine').value = s.ocrEngineMode || 'auto';
    $('settingAutoInput').checked = !!s.autoInputOnScan;
    if ($('defaultScanModeSelect')) $('defaultScanModeSelect').value = s.autoInputOnScan ? 'auto' : 'scan';
    $('settingSaveFolder').value = s.captureSaveFolder || '';
    const wiaSel = $('wiaScannerSelect');
    if (wiaSel) wiaSel.dataset.savedDeviceId = s.wiaScannerDeviceId || '';
    if ($('wiaDpiSelect')) $('wiaDpiSelect').value = String(s.scannerDpi || 200);
    if ($('wiaColorSelect')) $('wiaColorSelect').value = s.scannerColorMode || 'color';
    if ($('wiaSourceSelect')) $('wiaSourceSelect').value = s.scannerSource || 'auto';
    $('settingEnableScannerWatch').checked = s.enableScannerWatch !== false;
    $('settingScannerFolder').value = s.scannerWatchFolder || '';
    $('settingDeleteInbox').checked = s.deleteProcessedScannerFiles !== false;
    $('settingEncrypt').checked = !!s.encryptSavedImages;
    hasSavedPassphrase = !!s.hasEncryptionPassphrase;
    $('settingPassphrase').placeholder = hasSavedPassphrase
      ? '비밀번호 설정됨 (변경 시에만 입력)'
      : '암호화 비밀번호 입력 후 [비밀번호 적용]';
    if ($('nextSeqInput') && s.nextCaptureSequenceNumber) {
      $('nextSeqInput').value = String(s.nextCaptureSequenceNumber);
    }
    if ($('settingStampEnabled')) $('settingStampEnabled').checked = s.stampEnabled !== false;
    if ($('settingStampOnArchive')) $('settingStampOnArchive').checked = s.stampOnArchive !== false;
    if ($('settingStampX')) $('settingStampX').value = String(s.stampXPercent ?? 50);
    if ($('settingStampY')) $('settingStampY').value = String(s.stampYPercent ?? 89);
    if ($('settingStampW')) $('settingStampW').value = String(s.stampWidthPercent ?? 24);
    if ($('settingStampDateY')) $('settingStampDateY').value = String(s.stampDateYPercent ?? 51);
    if ($('settingStampColor')) $('settingStampColor').value = s.stampDateColorMode || 'auto';
    if ($('stampDateInput') && !$('stampDateInput').value) {
      $('stampDateInput').value = todayStampDateString();
    }
    syncStampSliderLabels();
    $('settingDrugCsv').value = s.drugMasterCsvPath || '';
    $('settingDelayMs').value = s.keystrokeDelayMs ?? 60;
  }

  function connectSse() {
    const es = new EventSource('/api/events');
    es.addEventListener('ready', () => {
      $('sseStatus').textContent = '실시간 수신 연결됨';
      $('sseStatus').className = 'badge badge-offline';
    });
    es.addEventListener('scan', (ev) => {
      const payload = JSON.parse(ev.data);
      renderScanResult(payload);
      loadStatus();
    });
    es.onerror = () => {
      $('sseStatus').textContent = '재연결 중...';
      $('sseStatus').className = 'badge badge-warn';
    };
  }

  function bindEvents() {
    const dz = $('dropzone');
    const fi = $('fileInput');

    dz.addEventListener('click', () => fi.click());
    dz.addEventListener('dragover', (e) => { e.preventDefault(); dz.classList.add('dragover'); });
    dz.addEventListener('dragleave', () => dz.classList.remove('dragover'));
    dz.addEventListener('drop', (e) => {
      e.preventDefault();
      dz.classList.remove('dragover');
      if (e.dataTransfer.files.length > 0) uploadFile(e.dataTransfer.files[0]);
    });
    fi.addEventListener('change', () => {
      if (fi.files.length > 0) uploadFile(fi.files[0]);
      fi.value = '';
    });

    $('toggleRrnBtn').addEventListener('click', () => {
      const inp = $('rxRrnBack');
      const isPwd = inp.type === 'password';
      inp.type = isPwd ? 'text' : 'password';
      $('toggleRrnBtn').textContent = isPwd ? '숨김' : '표시';
    });

    $('addDrugBtn').addEventListener('click', () => {
      appendDrugRow({ insuranceCode: '', drugName: '', singleDose: '1', dailyFrequency: '3', totalDays: '3', usageNote: '' });
    });

    $('sendToPharmacyBtn').addEventListener('click', () => runAutomation(false));
    $('dryRunBtn').addEventListener('click', () => runAutomation(true));
    $('clearBtn').addEventListener('click', clearForm);

    $('refreshScannersBtn')?.addEventListener('click', () => loadWiaScanners());

    async function runDirectScan(autoInput) {
      const scanBtn = $('wiaScanNowBtn');
      const comboBtn = $('wiaScanAndInputBtn');
      const statusEl = $('wiaScanStatus');
      if (scanBtn) scanBtn.disabled = true;
      if (comboBtn) comboBtn.disabled = true;
      if (autoInput && comboBtn) comboBtn.textContent = '스캔 · 자동입력 중...';
      else if (scanBtn) scanBtn.textContent = '스캔 중...';

      if (statusEl) {
        statusEl.style.display = 'block';
        statusEl.style.color = '#1e40af';
        statusEl.textContent = autoInput
          ? `스캐너에서 ${$('wiaDpiSelect').value} DPI로 스캔 후 약국 프로그램에 자동 입력합니다...`
          : `스캐너에서 ${$('wiaDpiSelect').value} DPI로 처방전을 스캔하고 있습니다...`;
      }
      $('scanMeta').textContent = autoInput
        ? '스캐너 스캔 → 오프라인 OCR → 약국 프로그램 자동 입력 중...'
        : '스캐너 스캔 및 오프라인 OCR 분석 중...';

      try {
        const res = await fetch('/api/scanner/acquire', {
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({
            deviceId: $('wiaScannerSelect').value,
            dpi: parseInt($('wiaDpiSelect').value, 10) || 200,
            colorMode: $('wiaColorSelect').value || 'color',
            sourceMode: $('wiaSourceSelect').value || 'auto',
            autoInput
          })
        });
        const data = await res.json();
        if (!res.ok) {
          if (statusEl) {
            statusEl.style.color = '#b91c1c';
            statusEl.textContent = `⚠ ${data.error || '스캔 실패'}`;
          }
          $('scanMeta').textContent = '스캔 실패';
          return;
        }
        renderScanResult(data);
        await loadStatus();
        if (statusEl) {
          const savedName = (data.prescription?.savedFilePath || '').split(/[\\/]/).slice(-2).join('\\');
          const encTag = data.prescription?.savedEncrypted ? '🔒 암호화 저장' : '일반 저장';
          const autoTag = data.automation
            ? (data.automation.success ? ' · 약국 프로그램 입력 완료' : ' · 약국 입력 경고 확인')
            : '';
          statusEl.style.color = '#065f46';
          statusEl.textContent = `✓ 완료 (${Math.round(data.prescription?.processingMs || 0)}ms · ${encTag}${savedName ? `: ${savedName}` : ''}${autoTag})`;
        }
      } catch (err) {
        if (statusEl) {
          statusEl.style.color = '#b91c1c';
          statusEl.textContent = `⚠ 스캔 요청 오류: ${err.message}`;
        }
      } finally {
        if (scanBtn) { scanBtn.disabled = false; scanBtn.textContent = '스캐너로 바로 스캔'; }
        if (comboBtn) { comboBtn.disabled = false; comboBtn.textContent = '스캔 + 약국 자동입력'; }
      }
    }

    $('wiaScanNowBtn')?.addEventListener('click', () => runDirectScan(false));
    $('wiaScanAndInputBtn')?.addEventListener('click', () => runDirectScan(true));

    $('addMasterDrugBtn')?.addEventListener('click', async () => {
      const nameEl = $('masterDrugName');
      const codeEl = $('masterDrugCode');
      const msgEl = $('masterDrugMsg');
      const res = await registerDrugInMaster(nameEl.value, codeEl.value);
      if (res.ok) {
        nameEl.value = '';
        codeEl.value = '';
        msgEl.style.color = '#065f46';
        msgEl.textContent = `✓ ${res.message}`;
      } else {
        msgEl.style.color = '#b91c1c';
        msgEl.textContent = `⚠ ${res.error}`;
      }
    });

    $('decryptFileBtn')?.addEventListener('click', () => $('decryptFileInput')?.click());
    $('decryptFileInput')?.addEventListener('change', async () => {
      const inp = $('decryptFileInput');
      if (!inp.files || inp.files.length === 0) return;
      const file = inp.files[0];
      inp.value = '';
      const msg = $('decryptMsg');
      msg.textContent = '복호화 중...';

      const fd = new FormData();
      fd.append('file', file);
      const typedPw = $('settingPassphrase').value;
      if (typedPw) fd.append('passphrase', typedPw);

      try {
        const res = await fetch('/api/archive/decrypt', { method: 'POST', body: fd });
        if (!res.ok) {
          const err = await res.json().catch(() => ({}));
          msg.textContent = err.error || '복호화 실패';
          return;
        }
        const blob = await res.blob();
        const url = URL.createObjectURL(blob);
        window.open(url, '_blank');
        setTimeout(() => URL.revokeObjectURL(url), 60000);
        msg.textContent = '새 탭에서 복호화 완료';
      } catch {
        msg.textContent = '복호화 오류';
      }
    });

    $('applyScannerFolderBtn').addEventListener('click', () => saveSettings(true));
    $('settingScannerFolder').addEventListener('keydown', (e) => {
      if (e.key === 'Enter') {
        e.preventDefault();
        saveSettings(true);
      }
    });

    $('openScannerFolderBtn').addEventListener('click', async () => {
      // Save current scanner folder first if edited, then open in Explorer
      await saveSettings(true);
      const res = await fetch('/api/scanner/open-folder', { method: 'POST' });
      if (!res.ok) {
        const d = await res.json().catch(() => ({}));
        $('scannerWatchError').textContent = d.error || '폴더를 열지 못했습니다.';
      }
    });

    $('settingEnableScannerWatch').addEventListener('change', () => saveSettings(true));
    $('settingDeleteInbox').addEventListener('change', () => saveSettings(true));

    // Hardware scanner default mode sync (스캔+약국 자동입력 vs 스캔만)
    $('defaultScanModeSelect')?.addEventListener('change', () => {
      $('settingAutoInput').checked = $('defaultScanModeSelect').value === 'auto';
      saveSettings(true);
    });
    $('settingAutoInput')?.addEventListener('change', () => {
      if ($('defaultScanModeSelect')) {
        $('defaultScanModeSelect').value = $('settingAutoInput').checked ? 'auto' : 'scan';
      }
      saveSettings(true);
    });

    // Archive next sequential starting number (e.g. set to 2 after deleting 2,3)
    async function applyNextSeqNumber(val) {
      const res = await fetch('/api/archive/next-number', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ nextNumber: val })
      });
      if (res.ok) {
        const d = await res.json();
        renderArchiveNextStatus(d);
      }
    }
    $('applyNextSeqBtn')?.addEventListener('click', () => {
      const n = parseInt($('nextSeqInput').value, 10);
      if (!Number.isNaN(n) && n >= 1) applyNextSeqNumber(n);
    });
    $('nextSeqInput')?.addEventListener('keydown', (e) => {
      if (e.key === 'Enter') {
        e.preventDefault();
        const n = parseInt($('nextSeqInput').value, 10);
        if (!Number.isNaN(n) && n >= 1) applyNextSeqNumber(n);
      }
    });
    $('resetNextSeqBtn')?.addEventListener('click', () => applyNextSeqNumber(null));

    // Encryption toggle + instant passphrase apply
    $('settingEncrypt')?.addEventListener('change', () => {
      const hint = $('encryptHintMsg');
      if ($('settingEncrypt').checked && !hasSavedPassphrase && !$('settingPassphrase').value) {
        if (hint) {
          hint.style.color = '#b91c1c';
          hint.textContent = '⚠ 암호화 비밀번호를 입력하고 [비밀번호 적용]을 눌러야 암호화 저장이 작동합니다.';
        }
        $('settingPassphrase').focus();
        saveSettings(true);
        return;
      }
      if (hint) hint.textContent = '';
      saveSettings(true);
    });
    async function applyEncryptionPassphrase() {
      const pw = $('settingPassphrase').value;
      const hint = $('encryptHintMsg');
      if (!pw) {
        if (hint) {
          hint.style.color = '#b91c1c';
          hint.textContent = '⚠ 적용할 암호화 비밀번호를 먼저 입력해 주세요.';
        }
        $('settingPassphrase').focus();
        return;
      }
      $('settingEncrypt').checked = true;
      await saveSettings(true);
      if (hint) {
        hint.style.color = '#065f46';
        hint.textContent = '✓ AES-256 암호화 저장이 활성화되었습니다. 다음 스캔부터 .rxenc로 암호화 보관됩니다.';
      }
    }
    $('applyEncryptBtn')?.addEventListener('click', applyEncryptionPassphrase);
    $('settingPassphrase')?.addEventListener('keydown', (e) => {
      if (e.key === 'Enter') {
        e.preventDefault();
        applyEncryptionPassphrase();
      }
    });

    // Pharmacy dispensing stamp upload, position sliders, preview modal & print
    $('uploadStampBtn')?.addEventListener('click', () => $('stampFileInput')?.click());
    $('stampFileInput')?.addEventListener('change', async () => {
      const inp = $('stampFileInput');
      if (!inp.files || inp.files.length === 0) return;
      const file = inp.files[0];
      inp.value = '';
      const msg = $('stampUploadMsg');
      if (msg) { msg.style.color = '#1e40af'; msg.textContent = '도장 이미지 업로드 중...'; }

      const fd = new FormData();
      fd.append('file', file);
      const res = await fetch('/api/stamp/upload', { method: 'POST', body: fd });
      const data = await res.json().catch(() => ({}));
      if (res.ok) {
        if (msg) { msg.style.color = '#065f46'; msg.textContent = `✓ ${data.message}`; }
        if ($('settingStampEnabled')) $('settingStampEnabled').checked = true;
        await loadStatus();
        refreshPreviewModalImage();
      } else if (msg) {
        msg.style.color = '#b91c1c';
        msg.textContent = `⚠ ${data.error || '도장 업로드 실패'}`;
      }
    });
    $('deleteStampBtn')?.addEventListener('click', async () => {
      const res = await fetch('/api/stamp', { method: 'DELETE' });
      if (res.ok) {
        const msg = $('stampUploadMsg');
        if (msg) { msg.style.color = '#475569'; msg.textContent = '도장 이미지가 삭제되었습니다.'; }
        await loadStatus();
      }
    });

    function onStampControlChanged(fromModal) {
      if (fromModal) {
        if ($('modalStampX')) $('settingStampX').value = $('modalStampX').value;
        if ($('modalStampY')) $('settingStampY').value = $('modalStampY').value;
        if ($('modalStampW')) $('settingStampW').value = $('modalStampW').value;
        if ($('modalStampDateY')) $('settingStampDateY').value = $('modalStampDateY').value;
        if ($('modalStampDate')) $('stampDateInput').value = $('modalStampDate').value;
      }
      syncStampSliderLabels();
      clearTimeout(previewDebounceTimer);
      previewDebounceTimer = setTimeout(() => {
        refreshStampThumb();
        refreshPreviewModalImage();
      }, 90);
    }

    ['settingStampX', 'settingStampY', 'settingStampW', 'settingStampDateY', 'stampDateInput', 'settingStampColor']
      .forEach((id) => $(id)?.addEventListener('input', () => onStampControlChanged(false)));
    ['modalStampX', 'modalStampY', 'modalStampW', 'modalStampDateY', 'modalStampDate']
      .forEach((id) => $(id)?.addEventListener('input', () => onStampControlChanged(true)));

    $('settingStampEnabled')?.addEventListener('change', () => { saveSettings(true); refreshPreviewModalImage(); });
    $('settingStampOnArchive')?.addEventListener('change', () => saveSettings(true));
    $('saveStampPosBtn')?.addEventListener('click', () => saveSettings(false));
    $('modalCenterPresetBtn')?.addEventListener('click', () => {
      if ($('settingStampX')) $('settingStampX').value = '50';
      if ($('settingStampY')) $('settingStampY').value = '89';
      syncStampSliderLabels();
      refreshPreviewModalImage();
    });
    $('modalSavePosBtn')?.addEventListener('click', async () => {
      await saveSettings(true);
      alert('도장 위치 및 크기 설정이 저장되었습니다.');
    });

    $('openPreviewBtn')?.addEventListener('click', openPreviewModal);
    $('previewStampedBtn')?.addEventListener('click', openPreviewModal);
    $('printStampedBtn')?.addEventListener('click', printStampedPrescription);

    $('uploadPreviewRxBtn')?.addEventListener('click', () => $('previewRxFileInput')?.click());
    $('previewRxFileInput')?.addEventListener('change', async () => {
      const inp = $('previewRxFileInput');
      if (!inp.files || inp.files.length === 0) return;
      const file = inp.files[0];
      inp.value = '';
      const msg = $('previewUploadMsg');
      if (msg) { msg.style.color = '#1e40af'; msg.textContent = '처방전 이미지 불러오는 중...'; }

      const fd = new FormData();
      fd.append('file', file);
      try {
        const res = await fetch('/api/preview/upload', { method: 'POST', body: fd });
        const data = await res.json().catch(() => ({}));
        if (res.ok) {
          hasLatestScanImage = true;
          if (msg) { msg.style.color = '#065f46'; msg.textContent = `✓ ${data.message || '처방전 업로드 완료'}`; }
          refreshPreviewModalImage();
        } else if (msg) {
          msg.style.color = '#b91c1c';
          msg.textContent = `⚠ ${data.error || '처방전 업로드 실패'}`;
        }
      } catch (err) {
        if (msg) { msg.style.color = '#b91c1c'; msg.textContent = `⚠ 업로드 오류: ${err.message}`; }
      }
    });
    $('closePreviewModalBtn')?.addEventListener('click', () => {
      if ($('stampPreviewModal')) $('stampPreviewModal').style.display = 'none';
    });
    $('stampPreviewModal')?.addEventListener('click', (e) => {
      if (e.target === $('stampPreviewModal')) $('stampPreviewModal').style.display = 'none';
    });

    $('settingOcrEngine')?.addEventListener('change', () => saveSettings(true));

    async function saveSettings(silent = false) {
      const body = {
        targetProgram: $('settingTarget').value,
        ocrEngineMode: $('settingOcrEngine')?.value || 'auto',
        autoInputOnScan: $('settingAutoInput').checked,
        captureSaveFolder: $('settingSaveFolder').value,
        wiaScannerDeviceId: $('wiaScannerSelect')?.value || '',
        scannerDpi: parseInt($('wiaDpiSelect')?.value || '200', 10) || 200,
        scannerColorMode: $('wiaColorSelect')?.value || 'color',
        scannerSource: $('wiaSourceSelect')?.value || 'auto',
        enableScannerWatch: $('settingEnableScannerWatch').checked,
        scannerWatchFolder: $('settingScannerFolder').value,
        deleteProcessedScannerFiles: $('settingDeleteInbox').checked,
        encryptSavedImages: $('settingEncrypt').checked,
        encryptionPassphrase: $('settingPassphrase').value,
        stampEnabled: $('settingStampEnabled')?.checked !== false,
        stampOnArchive: false,
        stampXPercent: parseFloat($('settingStampX')?.value || '50'),
        stampYPercent: parseFloat($('settingStampY')?.value || '89'),
        stampWidthPercent: parseFloat($('settingStampW')?.value || '24'),
        stampDateYPercent: parseFloat($('settingStampDateY')?.value || '51'),
        stampDateColorMode: $('settingStampColor')?.value || 'auto',
        drugMasterCsvPath: $('settingDrugCsv').value,
        keystrokeDelayMs: parseInt($('settingDelayMs').value, 10) || 60
      };
      const res = await fetch('/api/settings', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(body)
      });
      if (res.ok) {
        const d = await res.json();
        $('settingPassphrase').value = '';
        hasSavedPassphrase = !!d.hasEncryptionPassphrase;
        $('settingPassphrase').placeholder = hasSavedPassphrase
          ? '비밀번호 설정됨 (변경 시에만 입력)'
          : '암호화 비밀번호 입력 후 [비밀번호 적용]';
        renderScannerWatchStatus(d.scannerWatch);
        renderArchiveNextStatus(d.archiveNext);
        if (!silent) {
          $('settingsMsg').textContent = `저장 완료 (${d.targetProgram}, 약가마스터 ${d.drugMasterCount}건)`;
        }
        await loadStatus();
      } else if (!silent) {
        $('settingsMsg').textContent = '설정 저장 실패';
      }
    }

    $('saveSettingsBtn').addEventListener('click', () => saveSettings(false));

    $('inspectBtn').addEventListener('click', async () => {
      const target = $('settingTarget').value;
      $('inspectorOutput').textContent = `${target} 창을 검사하는 중...`;
      const res = await fetch(`/api/inspect/${encodeURIComponent(target)}`);
      const data = await res.json();
      if (!data.found) {
        $('inspectorOutput').textContent = data.note || '창을 찾지 못했습니다.';
        return;
      }
      const lines = [
        `창 제목: ${data.windowTitle} (${data.processName})`,
        data.note,
        '---------------------------------------------'
      ];
      for (const c of data.controls) {
        const extra = [
          c.parentId ? `parent="${c.parentId}"` : '',
          c.nearLabel ? `label="${c.nearLabel}"` : '',
          c.name ? `name="${c.name}"` : ''
        ].filter(Boolean).join(' ');
        lines.push(`[${c.controlType}] id="${c.automationId}" ${extra} (${c.x},${c.y} ${c.width}x${c.height})`);
      }
      $('inspectorOutput').textContent = lines.join('\n');
    });
  }

  async function uploadFile(file) {
    $('scanMeta').textContent = '오프라인 OCR 분석 중...';
    const fd = new FormData();
    fd.append('file', file);
    try {
      const res = await fetch('/api/scan', { method: 'POST', body: fd });
      const data = await res.json();
      if (!res.ok) {
        alert(data.error || '인식 실패');
        return;
      }
      renderScanResult(data);
      await loadStatus();
    } catch (err) {
      $('scanMeta').textContent = '인식 오류 발생';
    }
  }

  function renderScanResult(payload) {
    const rx = payload.prescription;
    currentScan = rx;
    hasLatestScanImage = true;

    const resBadge = rx.sourceResolution ? ` · ${rx.sourceResolution}` : '';
    const saveBadge = rx.savedFilePath
      ? ` · ${rx.savedEncrypted ? '암호화 저장됨' : '로컬 저장됨'}`
      : '';
    $('scanMeta').textContent = `스캔 #${rx.scanId} · ${Math.round(rx.processingMs)}ms${resBadge} · 약품 ${rx.drugs.length}종${saveBadge}`;
    $('scanMeta').title = rx.stageTimings ? `걸린 시간: ${rx.stageTimings}` : '';

    $('rxInsurance').value = rx.insuranceType || '건강보험';
    $('rxIssueDate').value = rx.issueDate || '';
    $('rxIssueNumber').value = rx.issueNumber || '';
    $('rxPatientName').value = rx.patientName || '';
    $('rxRrnFront').value = rx.rrnFront || '';
    $('rxRrnBack').value = rx.rrnBack || '';
    $('rxClinicCode').value = rx.clinicCode || '';
    $('rxClinicName').value = rx.clinicName || '';
    $('rxUsageDays').value = rx.usagePeriodDays ?? '';
    $('rxDoctorName').value = rx.doctorName || '';
    $('rxDoctorLicense').value = rx.doctorLicenseNumber || '';
    $('rxDiseaseCodes').value = (rx.diseaseCodes || []).join(', ');

    const body = $('drugTableBody');
    body.innerHTML = '';
    if (!rx.drugs || rx.drugs.length === 0) {
      body.innerHTML = '<tr><td colspan="7" class="muted" style="text-align:center;padding:14px;">인식된 약품이 없습니다. 행 추가 버튼으로 직접 입력하거나 다시 촬영하세요.</td></tr>';
    } else {
      rx.drugs.forEach(appendDrugRow);
    }

    const warnList = $('warningList');
    warnList.innerHTML = '';
    (rx.warnings || []).forEach((w) => {
      const li = document.createElement('li');
      li.className = 'alert-warn';
      li.textContent = `⚠ ${w}`;
      warnList.appendChild(li);
    });

    if (payload.automation) {
      renderAutomationResult(payload.automation);
    }
  }

  function appendDrugRow(drug) {
    const body = $('drugTableBody');
    if (body.querySelector('td[colspan]')) body.innerHTML = '';

    const tr = document.createElement('tr');
    const rawCode = (drug.insuranceCode || '').trim();
    const isCustom = !!drug.isCustomMapped;
    const valid = isValidDrugCode(rawCode) || (isCustom && rawCode.length > 0);
    tr.dataset.customMapped = isCustom ? 'true' : 'false';

    tr.innerHTML = `
      <td class="code-cell"><input type="text" maxlength="16" class="d-code ${valid ? 'code-valid' : 'code-invalid'}" value="${escapeAttr(rawCode)}" placeholder="코드 입력" /></td>
      <td><input type="text" class="d-name" value="${escapeAttr(drug.masterDrugName || drug.drugName || '')}" /></td>
      <td><input type="text" class="d-dose" value="${escapeAttr(drug.singleDose || '')}" /></td>
      <td><input type="text" class="d-freq" value="${escapeAttr(drug.dailyFrequency || '')}" /></td>
      <td><input type="text" class="d-days" value="${escapeAttr(drug.totalDays || '')}" /></td>
      <td><input type="text" class="d-usage" value="${escapeAttr(drug.usageNote || '')}" /></td>
      <td style="white-space:nowrap;">
        <button type="button" class="btn-outline btn-sm reg-row" title="이 약품명과 코드를 심평원 약가마스터 CSV에 직접 등록">마스터등록</button>
        <button type="button" class="btn-outline btn-sm del-row" title="행 삭제">×</button>
      </td>
    `;
    const codeInput = tr.querySelector('.d-code');
    const nameInput = tr.querySelector('.d-name');
    codeInput.addEventListener('input', () => {
      const v = codeInput.value.trim();
      const ok = isValidDrugCode(v) || (tr.dataset.customMapped === 'true' && v.length > 0);
      codeInput.classList.toggle('code-valid', ok);
      codeInput.classList.toggle('code-invalid', !ok);
    });
    tr.querySelector('.reg-row').addEventListener('click', async () => {
      const codeVal = codeInput.value.trim();
      const nameVal = nameInput.value.trim();
      if (!codeVal || !nameVal) {
        alert('왼쪽 코드 칸에 유팜 입력 코드를 먼저 입력한 뒤 [마스터등록]을 눌러 주세요.');
        codeInput.focus();
        return;
      }
      const res = await registerDrugInMaster(nameVal, codeVal);
      if (res.ok) {
        tr.dataset.customMapped = 'true';
        codeInput.value = res.code;
        codeInput.classList.add('code-valid');
        codeInput.classList.remove('code-invalid');
        const msgEl = $('masterDrugMsg');
        if (msgEl) {
          msgEl.style.color = '#065f46';
          msgEl.textContent = `✓ ${res.message}`;
        }
        const log = $('automationLog');
        if (log) {
          const li = document.createElement('li');
          li.className = 'alert-ok';
          li.textContent = `✓ ${res.message} (다음 스캔부터 마스터에서 자동 매칭)`;
          log.prepend(li);
        }
      } else {
        alert(res.error);
      }
    });
    tr.querySelector('.del-row').addEventListener('click', () => tr.remove());
    body.appendChild(tr);
  }

  function collectPrescriptionFromForm() {
    const drugs = [];
    let idx = 1;
    for (const tr of $('drugTableBody').querySelectorAll('tr')) {
      const codeEl = tr.querySelector('.d-code');
      if (!codeEl) continue;
      const codeVal = codeEl.value.trim();
      const customFlag = tr.dataset.customMapped === 'true' || (codeVal.length > 0 && !/^\d{9}$/.test(codeVal));
      drugs.push({
        lineIndex: idx++,
        insuranceCode: codeVal,
        isCustomMapped: customFlag,
        drugName: tr.querySelector('.d-name').value.trim(),
        singleDose: tr.querySelector('.d-dose').value.trim(),
        dailyFrequency: tr.querySelector('.d-freq').value.trim(),
        totalDays: tr.querySelector('.d-days').value.trim(),
        usageNote: tr.querySelector('.d-usage').value.trim()
      });
    }

    const usageVal = parseInt($('rxUsageDays').value, 10);
    const diseaseCodes = $('rxDiseaseCodes').value
      .split(/[\s,]+/)
      .map((s) => s.trim().toUpperCase())
      .filter(Boolean);

    return {
      scanId: currentScan?.scanId || 'manual',
      insuranceType: $('rxInsurance').value,
      issueDate: $('rxIssueDate').value.trim(),
      issueNumber: $('rxIssueNumber').value.trim(),
      patientName: $('rxPatientName').value.trim(),
      rrnFront: $('rxRrnFront').value.trim(),
      rrnBack: $('rxRrnBack').value.trim(),
      clinicCode: $('rxClinicCode').value.trim(),
      clinicName: $('rxClinicName').value.trim(),
      usagePeriodDays: Number.isNaN(usageVal) ? null : usageVal,
      doctorName: $('rxDoctorName').value.trim(),
      doctorLicenseNumber: $('rxDoctorLicense').value.trim(),
      diseaseCodes,
      drugs
    };
  }

  async function runAutomation(dryRun) {
    const btn = dryRun ? $('dryRunBtn') : $('sendToPharmacyBtn');
    const origText = btn.textContent;
    btn.disabled = true;
    btn.textContent = dryRun ? '시뮬레이션 중...' : '약국 프로그램 입력 중...';
    $('automationLog').innerHTML = '<li class="alert-warn">⏳ 약국 프로그램에 입력 중입니다. 마우스/키보드를 잠시 놓아주세요...</li>';

    try {
      const rx = collectPrescriptionFromForm();
      const programId = $('settingTarget').value;
      const res = await fetch('/api/automate', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ programId, dryRun, prescription: rx })
      });
      const text = await res.text();
      let data;
      try {
        data = JSON.parse(text);
      } catch {
        data = { errorMessage: `서버 응답 오류 (HTTP ${res.status}): ${text.slice(0, 200)}` };
      }
      renderAutomationResult(data);
    } catch (err) {
      renderAutomationResult({ errorMessage: `요청 오류: ${err.message}` });
    } finally {
      btn.disabled = false;
      btn.textContent = origText;
    }
  }

  function renderAutomationResult(res) {
    const log = $('automationLog');
    log.innerHTML = '';

    if (res.errorMessage) {
      const li = document.createElement('li');
      li.className = 'alert-err';
      li.textContent = `❌ ${res.errorMessage}`;
      log.appendChild(li);
    }

    (res.executedSteps || []).forEach((step) => {
      const li = document.createElement('li');
      li.className = 'alert-ok';
      li.textContent = `✓ ${step}`;
      log.appendChild(li);
    });

    (res.warnings || []).forEach((w) => {
      const li = document.createElement('li');
      li.className = 'alert-warn';
      li.textContent = `⚠ ${w}`;
      log.appendChild(li);
    });
  }

  function clearForm() {
    currentScan = null;
    hasLatestScanImage = false;
    fetch('/api/preview/clear', { method: 'POST' }).catch(() => {});
    $('scanMeta').textContent = '스캔 대기중';
    ['rxIssueDate', 'rxIssueNumber', 'rxPatientName', 'rxRrnFront', 'rxRrnBack',
     'rxClinicCode', 'rxClinicName', 'rxUsageDays', 'rxDoctorName', 'rxDoctorLicense', 'rxDiseaseCodes']
      .forEach((id) => { $(id).value = ''; });
    $('drugTableBody').innerHTML = '<tr><td colspan="7" class="muted" style="text-align:center;padding:18px;">초기화되었습니다.</td></tr>';
    $('warningList').innerHTML = '';
    $('automationLog').innerHTML = '';
  }

  function escapeAttr(str) {
    return String(str).replace(/&/g, '&amp;').replace(/"/g, '&quot;').replace(/</g, '&lt;').replace(/>/g, '&gt;');
  }

  init();
})();
