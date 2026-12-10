import { parse } from 'kordoc';
import { createInterface } from 'node:readline';

// Strictly enforce 100% offline execution during prescription OCR — ZERO external network traffic!
process.env.KORDOC_OFFLINE = '1';

function charWeight(ch) {
  const code = ch.charCodeAt(0);
  if (code >= 0xac00 && code <= 0xd7a3) return 1.85; // Hangul
  if (code >= 0x3131 && code <= 0x318e) return 1.5;
  if (code === 0x20) return 0.7;
  return 1.0;
}

function buildWordsFromLine(line) {
  const text = (line.text || '').trim();
  const box = line.box || { x: 0, y: 0, w: 0, h: 0 };
  if (!text) return [];

  // 1) Best path: use kordoc's exact per-character boxes (ocrChars: true)
  if (Array.isArray(line.chars) && line.chars.length > 0) {
    const words = [];
    let curChars = [];

    const flush = () => {
      if (curChars.length === 0) return;
      const wText = curChars.map((c) => c.text).join('').trim();
      if (wText.length > 0) {
        let minX = Infinity, minY = Infinity, maxR = -Infinity, maxB = -Infinity;
        for (const c of curChars) {
          const cb = c.box || box;
          if (cb.x < minX) minX = cb.x;
          if (cb.y < minY) minY = cb.y;
          if (cb.x + cb.w > maxR) maxR = cb.x + cb.w;
          if (cb.y + cb.h > maxB) maxB = cb.y + cb.h;
        }
        words.push({
          text: wText,
          x: Number.isFinite(minX) ? minX : box.x,
          y: Number.isFinite(minY) ? minY : box.y,
          w: Number.isFinite(maxR - minX) ? Math.max(1, maxR - minX) : box.w,
          h: Number.isFinite(maxB - minY) ? Math.max(1, maxB - minY) : box.h
        });
      }
      curChars = [];
    };

    const gapThreshold = Math.max((box.h || 18) * 0.32, 6);
    for (let i = 0; i < line.chars.length; i++) {
      const ch = line.chars[i];
      if (!ch || !ch.text) continue;
      if (/^\s+$/.test(ch.text)) {
        flush();
        continue;
      }
      if (curChars.length > 0) {
        const prev = curChars[curChars.length - 1];
        const prevRight = (prev.box?.x ?? 0) + (prev.box?.w ?? 0);
        const curLeft = ch.box?.x ?? prevRight;
        if (curLeft - prevRight > gapThreshold) {
          flush();
        }
      }
      curChars.push(ch);
    }
    flush();

    if (words.length > 0) return words;
  }

  // 2) Fallback: split by whitespace and estimate exact horizontal slices by character weight
  const tokens = text.split(/\s+/).filter(Boolean);
  if (tokens.length <= 1) {
    return [{ text, x: box.x, y: box.y, w: Math.max(1, box.w), h: Math.max(1, box.h) }];
  }

  let totalWeight = 0;
  for (const ch of text) totalWeight += charWeight(ch);
  if (totalWeight <= 0) totalWeight = text.length;

  const words = [];
  let cursor = 0;
  let searchPos = 0;
  for (const tok of tokens) {
    const idx = text.indexOf(tok, searchPos);
    if (idx > searchPos) {
      for (let i = searchPos; i < idx; i++) cursor += charWeight(text[i]);
    }
    let tokWeight = 0;
    for (const ch of tok) tokWeight += charWeight(ch);

    const x = box.x + (cursor / totalWeight) * box.w;
    const w = Math.max(1, (tokWeight / totalWeight) * box.w);
    words.push({ text: tok, x, y: box.y, w, h: Math.max(1, box.h) });

    cursor += tokWeight;
    searchPos = (idx >= 0 ? idx : searchPos) + tok.length;
  }
  return words;
}

async function handleRequest(req) {
  const start = performance.now();
  try {
    if (req.ping) {
      return { id: req.id, ok: true, pong: true, engine: 'kordoc-ppocrv5-ko' };
    }
    if (req.warmup) {
      const tinySvg = '<svg width="160" height="48" xmlns="http://www.w3.org/2000/svg"><rect width="160" height="48" fill="#fff"/><text x="10" y="32" font-size="20" fill="#000">OK 123</text></svg>';
      const { default: sharp } = await import('sharp');
      const warmBuf = await sharp(Buffer.from(tinySvg)).png().toBuffer();
      await parse(warmBuf, { ocr: 'force', ocrLines: 'all', ocrRec: 'printed', ocrDet: 'mobile', ocrDetLongSide: 320 });
      return { id: req.id, ok: true, warmed: true, elapsedMs: Math.round(performance.now() - start) };
    }

    const buf = Buffer.from(req.pngBase64 || '', 'base64');
    if (buf.length === 0) {
      return { id: req.id, ok: false, error: 'Empty image buffer' };
    }

    const detLongSide = Number.isInteger(req.detLongSide) ? req.detLongSide : 1280;
    const res = await parse(buf, {
      ocr: 'force',
      ocrLines: 'all',
      ocrChars: true,
      ocrRec: 'printed',
      ocrDet: 'mobile',
      ocrDetLongSide: detLongSide
    });

    if (!res || !res.success) {
      return { id: req.id, ok: false, error: res?.error?.message || 'kordoc parseImage failed' };
    }

    const page = Array.isArray(res.ocrLines) && res.ocrLines.length > 0 ? res.ocrLines[0] : null;
    const width = page?.width || 0;
    const height = page?.height || 0;
    const angle = page?.deskewAngle || 0;

    const lines = [];
    if (page && Array.isArray(page.lines)) {
      for (const ln of page.lines) {
        const text = (ln.text || '').trim();
        if (!text) continue;
        // Skip very low-confidence noise lines (<0.30) while keeping valid short numbers/codes
        if (ln.dropped && (ln.confidence ?? 0) < 0.30) continue;
        const box = ln.box || { x: 0, y: 0, w: 0, h: 0 };
        lines.push({
          text,
          x: box.x,
          y: box.y,
          w: box.w,
          h: box.h,
          conf: ln.confidence ?? 0,
          words: buildWordsFromLine(ln)
        });
      }
    }

    return {
      id: req.id,
      ok: true,
      width,
      height,
      angle,
      lines,
      elapsedMs: Math.round(performance.now() - start)
    };
  } catch (err) {
    return {
      id: req.id,
      ok: false,
      error: err?.message || String(err),
      elapsedMs: Math.round(performance.now() - start)
    };
  }
}

const rl = createInterface({ input: process.stdin, crlfDelay: Infinity });
rl.on('line', async (rawLine) => {
  const trimmed = rawLine.trim();
  if (!trimmed) return;
  let req;
  try {
    req = JSON.parse(trimmed);
  } catch (err) {
    process.stdout.write(JSON.stringify({ id: 0, ok: false, error: 'Invalid JSON request' }) + '\n');
    return;
  }

  const resp = await handleRequest(req);
  process.stdout.write(JSON.stringify(resp) + '\n');
});

// Signal ready to parent .NET process
process.stdout.write(JSON.stringify({ ready: true, engine: 'kordoc-ppocrv5-ko' }) + '\n');
