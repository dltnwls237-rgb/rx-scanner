// 제품 바코드 확인 (직접 입력): 서버가 가장 최근 처방전과 맞춰 보고 맨 앞 팝업도 띄운다.
(() => {
  const input = document.getElementById('barcodeCheckInput');
  const btn = document.getElementById('barcodeCheckBtn');
  const out = document.getElementById('barcodeCheckResult');
  if (!input || !btn || !out) return;

  const TEXT = {
    Match: (r) => `✔ 처방전과 일치: ${r.productName}`,
    NotInPrescription: (r) => `✖ 처방전에 없는 제품: ${r.productName}`,
    UnknownBarcode: () => '약가 목록에서 찾지 못한 바코드입니다.',
    NoPrescription: (r) => '아직 인식된 처방전이 없습니다.' + (r.productName ? ` (제품: ${r.productName})` : '')
  };

  async function check() {
    const barcode = input.value.trim();
    if (!barcode) return;
    try {
      const res = await fetch('/api/barcode/check', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ barcode })
      });
      const r = await res.json();
      out.textContent = (TEXT[r.kind] || (() => '확인하지 못했습니다.'))(r);
      out.style.color = r.kind === 'Match' ? '#047857' : r.kind === 'NotInPrescription' ? '#b91c1c' : '#92400e';
      if (r.indexCount === 0) out.textContent += ' (바코드 목록을 아직 읽는 중이거나 약가마스터에 표준코드 칸이 없습니다)';
    } catch {
      out.textContent = '확인하지 못했습니다. RxScanner가 켜져 있는지 봐 주세요.';
    }
    input.value = '';
    input.focus();
  }

  btn.addEventListener('click', check);
  input.addEventListener('keydown', (e) => { if (e.key === 'Enter') { e.preventDefault(); check(); } });
})();
