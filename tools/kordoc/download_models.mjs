import { parse } from 'kordoc';
import sharp from 'sharp';

const svg = `<svg width="400" height="120" xmlns="http://www.w3.org/2000/svg">
  <rect width="400" height="120" fill="#ffffff"/>
  <text x="20" y="75" font-size="36" fill="#000000">RX TEST 2026-12-10</text>
</svg>`;

const pngBuf = await sharp(Buffer.from(svg)).png().toBuffer();

console.log('[RxScanner] kordoc PP-OCRv5 Korean 모델 다운로드 및 검증 시작...');
const res = await parse(pngBuf, {
  ocr: 'force',
  ocrLines: 'all',
  ocrChars: true,
  ocrRec: 'printed',
  ocrDet: 'mobile'
});

if (res?.success) {
  console.log('[RxScanner] kordoc PP-OCRv5 Korean 오프라인 모델 준비 완료!');
  console.log('Lines detected:', res.ocrLines?.[0]?.lines?.map(l => `${l.text} (${(l.confidence * 100).toFixed(1)}%)`));
  process.exit(0);
} else {
  console.error('[RxScanner] 모델 준비 실패:', JSON.stringify(res, null, 2));
  process.exit(1);
}
