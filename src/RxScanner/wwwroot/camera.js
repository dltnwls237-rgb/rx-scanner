(() => {
  const video = document.getElementById('video');
  const analyzeCanvas = document.getElementById('analyzeCanvas');
  const captureCanvas = document.getElementById('captureCanvas');
  const guideBox = document.getElementById('guideBox');
  const progressBar = document.getElementById('progressBar');
  const metricsChip = document.getElementById('metricsChip');
  const focusRing = document.getElementById('focusRing');
  const statusChip = document.getElementById('statusChip');
  const resPill = document.getElementById('resPill');
  const resultToast = document.getElementById('resultToast');
  const autoToggleBtn = document.getElementById('autoToggleBtn');
  const manualCaptureBtn = document.getElementById('manualCaptureBtn');
  const torchBtn = document.getElementById('torchBtn');
  const lensBtn = document.getElementById('lensBtn');
  const zoomBtn = document.getElementById('zoomBtn');

  const analyzeCtx = analyzeCanvas.getContext('2d', { willReadFrequently: true });
  const captureCtx = captureCanvas.getContext('2d');

  const STORAGE_DEVICE_KEY = 'rxscanner_camera_device_id';
  const STORAGE_ZOOM_KEY = 'rxscanner_camera_zoom';

  let autoEnabled = true;
  let uploading = false;
  let cooldownUntil = 0;
  let prevGray = null;
  let stableStreak = 0;
  let currentStream = null;
  let videoTrack = null;
  let torchOn = false;
  let rearCameras = [];
  let currentCameraIdx = 0;
  let zoomPresets = [1];
  let currentZoomIdx = 0;
  let analyzeTimer = null;
  let focusRingTimer = null;

  const REQUIRED_STREAK = 5;       // ~750ms steady & sharp
  const ANALYZE_INTERVAL_MS = 150;
  const COOLDOWN_MS = 3500;

  function stopCurrentStream() {
    if (currentStream) {
      currentStream.getTracks().forEach((t) => t.stop());
      currentStream = null;
    }
    videoTrack = null;
    torchOn = false;
    torchBtn.classList.remove('active');
    torchBtn.textContent = '조명 OFF';
  }

  function updateResolutionPill() {
    if (!resPill) return;
    const vw = video.videoWidth || 0;
    const vh = video.videoHeight || 0;
    const lensSuffix = rearCameras.length > 1 ? ` · 렌즈${currentCameraIdx + 1}/${rearCameras.length}` : '';
    if (vw > 0 && vh > 0) {
      resPill.textContent = `무음 · ${vw}x${vh}${lensSuffix}`;
    } else {
      resPill.textContent = '무음 · 준비 중';
    }
  }

  async function discoverRearCameras(activeDeviceId) {
    if (!navigator.mediaDevices || !navigator.mediaDevices.enumerateDevices) return;
    try {
      const devices = await navigator.mediaDevices.enumerateDevices();
      const videos = devices.filter((d) => d.kind === 'videoinput');
      if (videos.length <= 1) {
        rearCameras = videos;
        lensBtn.style.display = 'none';
        return;
      }

      // Filter out obvious front cameras so lens switching stays on rear lenses (wide / main / macro)
      const nonFront = videos.filter((d) => {
        const lbl = (d.label || '').toLowerCase();
        return !lbl.includes('front') && !lbl.includes('user') && !lbl.includes('전면');
      });
      rearCameras = nonFront.length >= 1 ? nonFront : videos;

      const idx = rearCameras.findIndex((d) => d.deviceId === activeDeviceId);
      currentCameraIdx = idx >= 0 ? idx : 0;

      if (rearCameras.length > 1) {
        lensBtn.style.display = 'inline-block';
        lensBtn.textContent = `렌즈 ${currentCameraIdx + 1}/${rearCameras.length}`;
      } else {
        lensBtn.style.display = 'none';
      }
      updateResolutionPill();
    } catch {
      // Ignore device enumeration errors on restricted browsers
    }
  }

  async function applyHighestQualityConstraints(track) {
    if (!track || typeof track.getCapabilities !== 'function') return;
    const caps = track.getCapabilities();
    if (!caps) return;

    // 1. Unlock full sensor video resolution without breaking portrait/landscape axis orientation
    const curSettings = track.getSettings ? track.getSettings() : {};
    const curW = curSettings.width || 0;
    const curH = curSettings.height || 0;
    const isPortrait = curH > curW;

    const targetConstraints = {};
    if (caps.width && caps.width.max && caps.height && caps.height.max) {
      const maxLong = Math.min(Math.max(caps.width.max, caps.height.max), 4096);
      const maxShort = Math.min(Math.min(caps.width.max, caps.height.max), 3072);
      if (isPortrait) {
        targetConstraints.width = { ideal: maxShort };
        targetConstraints.height = { ideal: maxLong };
      } else {
        targetConstraints.width = { ideal: maxLong };
        targetConstraints.height = { ideal: maxShort };
      }
    }

    const advanced = {};
    if (Array.isArray(caps.focusMode) && caps.focusMode.includes('continuous')) {
      advanced.focusMode = 'continuous';
    }
    if (Array.isArray(caps.exposureMode) && caps.exposureMode.includes('continuous')) {
      advanced.exposureMode = 'continuous';
    }
    if (Array.isArray(caps.whiteBalanceMode) && caps.whiteBalanceMode.includes('continuous')) {
      advanced.whiteBalanceMode = 'continuous';
    }

    if (Object.keys(advanced).length > 0) {
      targetConstraints.advanced = [advanced];
    }

    if (Object.keys(targetConstraints).length > 0) {
      try {
        await track.applyConstraints(targetConstraints);
      } catch {
        // Fallback: try resolution-only if advanced camera controls are rejected by driver
        try {
          if (targetConstraints.width || targetConstraints.height) {
            await track.applyConstraints({
              width: targetConstraints.width,
              height: targetConstraints.height
            });
          }
        } catch {
          // Keep current stream resolution
        }
      }
    }

    // 2. Torch support
    if (caps.torch) {
      torchBtn.style.display = 'inline-block';
    } else {
      torchBtn.style.display = 'none';
    }

    // 3. Zoom support (1.0x / 1.5x / 2.0x — shooting slightly higher at 1.5x reduces hand shadow & lens distortion)
    if (caps.zoom && typeof caps.zoom.min === 'number' && typeof caps.zoom.max === 'number' && caps.zoom.max > caps.zoom.min + 0.25) {
      const candidates = [1.0, 1.5, 2.0].filter((z) => z >= caps.zoom.min && z <= caps.zoom.max);
      if (candidates.length === 0) {
        candidates.push(caps.zoom.min, Math.min(caps.zoom.max, caps.zoom.min + 1.0));
      } else if (candidates.length === 1 && caps.zoom.max > candidates[0] + 0.25) {
        candidates.push(Number(Math.min(caps.zoom.max, candidates[0] * 1.5).toFixed(1)));
      }
      zoomPresets = [...new Set(candidates)];
      const savedZoom = parseFloat(localStorage.getItem(STORAGE_ZOOM_KEY) || '1');
      const savedIdx = zoomPresets.findIndex((z) => Math.abs(z - savedZoom) < 0.05);
      currentZoomIdx = savedIdx >= 0 ? savedIdx : 0;

      zoomBtn.style.display = 'inline-block';
      await applyZoom(zoomPresets[currentZoomIdx]);
    } else {
      zoomBtn.style.display = 'none';
    }
  }

  async function applyZoom(zoomValue) {
    if (!videoTrack) return;
    try {
      await videoTrack.applyConstraints({ advanced: [{ zoom: zoomValue }] });
      zoomBtn.textContent = `줌 ${zoomValue.toFixed(1)}x`;
      zoomBtn.classList.toggle('active', zoomValue > 1.05);
      localStorage.setItem(STORAGE_ZOOM_KEY, String(zoomValue));
    } catch {
      zoomBtn.style.display = 'none';
    }
  }

  async function startCamera(preferredDeviceId = null) {
    if (!navigator.mediaDevices || !navigator.mediaDevices.getUserMedia) {
      statusChip.textContent = 'HTTPS 접속이 필요합니다 (로컬 인증서 허용)';
      return;
    }

    stopCurrentStream();
    prevGray = null;
    stableStreak = 0;
    progressBar.style.width = '0%';
    statusChip.textContent = '카메라 고해상도 연결 중...';

    const deviceIdToUse = preferredDeviceId || localStorage.getItem(STORAGE_DEVICE_KEY) || null;
    const baseVideoConstraint = {
      width: { ideal: 3840 },
      height: { ideal: 2160 }
    };
    if (deviceIdToUse) {
      baseVideoConstraint.deviceId = { exact: deviceIdToUse };
    } else {
      baseVideoConstraint.facingMode = { ideal: 'environment' };
    }

    try {
      let stream;
      try {
        stream = await navigator.mediaDevices.getUserMedia({ audio: false, video: baseVideoConstraint });
      } catch {
        // Saved deviceId may have changed across browser sessions — fall back cleanly to rear environment camera
        localStorage.removeItem(STORAGE_DEVICE_KEY);
        stream = await navigator.mediaDevices.getUserMedia({
          audio: false,
          video: {
            facingMode: { ideal: 'environment' },
            width: { ideal: 3840 },
            height: { ideal: 2160 }
          }
        });
      }

      currentStream = stream;
      video.srcObject = stream;
      videoTrack = stream.getVideoTracks()[0];

      await applyHighestQualityConstraints(videoTrack);

      const settings = videoTrack.getSettings ? videoTrack.getSettings() : {};
      await discoverRearCameras(settings.deviceId);

      // Wait briefly for video metadata after applyConstraints updates stream dimensions
      setTimeout(() => {
        updateResolutionPill();
        if (!uploading) statusChip.textContent = '처방전 상단~사용기간까지 꽉 채워주세요';
      }, 350);

      video.onloadedmetadata = () => {
        updateResolutionPill();
        statusChip.textContent = '처방전 상단~사용기간까지 꽉 채워주세요';
      };
      video.onresize = () => updateResolutionPill();

      if (!analyzeTimer) {
        analyzeTimer = setInterval(analyzeFrame, ANALYZE_INTERVAL_MS);
      }
    } catch {
      statusChip.textContent = '카메라 권한을 허용해 주세요';
    }
  }

  /**
   * Computes the exact source rectangle inside video (videoWidth x videoHeight)
   * corresponding to the on-screen guideBox (accounting for CSS object-fit: contain -> ZERO horizontal pixel loss!).
   */
  function getGuideVideoRect(padRatio = 0.03) {
    const vw = video.videoWidth;
    const vh = video.videoHeight;
    const vRect = video.getBoundingClientRect();
    const gRect = guideBox.getBoundingClientRect();

    if (!vw || !vh || !vRect.width || !vRect.height) {
      return { sx: 0, sy: 0, sw: vw, sh: vh };
    }

    // object-fit: contain scale & letterbox offset (preserves 100% of camera horizontal pixels!)
    const scale = Math.min(vRect.width / vw, vRect.height / vh);
    const renderedW = vw * scale;
    const renderedH = vh * scale;
    const letterboxX = (vRect.width - renderedW) / 2;
    const letterboxY = (vRect.height - renderedH) / 2;

    const gx = gRect.left - vRect.left - letterboxX;
    const gy = gRect.top - vRect.top - letterboxY;

    let sx = gx / scale;
    let sy = gy / scale;
    let sw = gRect.width / scale;
    let sh = gRect.height / scale;

    // Small safety margin so form borders aren't clipped
    const mx = sw * padRatio;
    const my = sh * padRatio;
    sx = Math.max(0, Math.floor(sx - mx));
    sy = Math.max(0, Math.floor(sy - my));
    sw = Math.min(vw - sx, Math.ceil(sw + mx * 2));
    sh = Math.min(vh - sy, Math.ceil(sh + my * 2));

    if (sw < 100 || sh < 100) {
      return { sx: 0, sy: 0, sw: vw, sh: vh };
    }
    return { sx, sy, sw, sh };
  }

  function analyzeFrame() {
    if (!autoEnabled || uploading || Date.now() < cooldownUntil) return;
    if (video.readyState < 2 || video.videoWidth === 0) return;

    const crop = getGuideVideoRect(0);
    if (crop.sw < 100 || crop.sh < 100) return;

    const w = 240;
    const h = Math.round((crop.sh / crop.sw) * w);
    analyzeCanvas.width = w;
    analyzeCanvas.height = h;
    analyzeCtx.drawImage(video, crop.sx, crop.sy, crop.sw, crop.sh, 0, 0, w, h);

    const imgData = analyzeCtx.getImageData(0, 0, w, h).data;
    const pixelCount = w * h;
    const gray = new Uint8Array(pixelCount);
    let brightCount = 0;

    for (let i = 0, p = 0; i < pixelCount; i++, p += 4) {
      const g = (imgData[p] * 77 + imgData[p + 1] * 150 + imgData[p + 2] * 29) >> 8;
      gray[i] = g;
      if (g > 135) brightCount++;
    }

    // 1. White prescription paper fills the guide box
    const brightRatio = brightCount / pixelCount;

    // 2. Hand stability (low motion delta)
    let motionDelta = 999;
    if (prevGray && prevGray.length === gray.length) {
      let diffSum = 0;
      for (let i = 0; i < gray.length; i += 2) {
        diffSum += Math.abs(gray[i] - prevGray[i]);
      }
      motionDelta = diffSum / (gray.length / 2);
    }
    prevGray = gray;

    // 3. True native-pixel sharpness (Laplacian variance on a 1:1 unscaled 320x320 crop in the drug-table region!
    // Downscaling a 4K frame to 240px hides blur, so measuring native pixels guarantees genuinely focused captures.)
    const patchSize = Math.min(320, Math.floor(crop.sw * 0.45), Math.floor(crop.sh * 0.45));
    const patchX = Math.floor(crop.sx + (crop.sw - patchSize) * 0.35);
    const patchY = Math.floor(crop.sy + (crop.sh - patchSize) * 0.45);
    const sharpness = computeNativePatchSharpness(video, patchX, patchY, patchSize, patchSize);

    const paperPresent = brightRatio >= 0.52;
    const steady = motionDelta < 5.0;
    const focused = sharpness >= 35;

    if (metricsChip) {
      const sharpTag = focused ? '선명' : '초점대기';
      metricsChip.textContent = `선명도 ${Math.round(sharpness)} (${sharpTag})`;
    }

    if (paperPresent && steady && focused) {
      stableStreak++;
      const pct = Math.min(100, Math.round((stableStreak / REQUIRED_STREAK) * 100));
      progressBar.style.width = `${pct}%`;
      guideBox.classList.add('locking');
      statusChip.textContent = `자동 인식 중... (${pct}%)`;

      if (stableStreak >= REQUIRED_STREAK) {
        stableStreak = 0;
        progressBar.style.width = '100%';
        captureSilently();
      }
    } else {
      stableStreak = Math.max(0, stableStreak - 1);
      progressBar.style.width = `${Math.round((stableStreak / REQUIRED_STREAK) * 100)}%`;
      guideBox.classList.remove('locking');

      if (!paperPresent) statusChip.textContent = '처방전을 사각형 안에 꽉 채워주세요';
      else if (!steady) statusChip.textContent = '손을 잠시 고정해 주세요';
      else statusChip.textContent = '초점을 맞추는 중... (화면 터치/거리 조절)';
    }
  }

  function computeNativePatchSharpness(source, sx, sy, sw, sh) {
    if (sw < 40 || sh < 40) return 0;
    analyzeCanvas.width = sw;
    analyzeCanvas.height = sh;
    analyzeCtx.drawImage(source, sx, sy, sw, sh, 0, 0, sw, sh);
    const data = analyzeCtx.getImageData(0, 0, sw, sh).data;
    const gray = new Uint8Array(sw * sh);
    for (let i = 0, p = 0; i < gray.length; i++, p += 4) {
      gray[i] = (data[p] * 77 + data[p + 1] * 150 + data[p + 2] * 29) >> 8;
    }
    let sum = 0, sq = 0, n = 0;
    for (let y = 1; y < sh - 1; y += 2) {
      const row = y * sw;
      for (let x = 1; x < sw - 1; x += 2) {
        const idx = row + x;
        const lap = Math.abs(4 * gray[idx] - gray[idx - 1] - gray[idx + 1] - gray[idx - sw] - gray[idx + sw]);
        sum += lap; sq += lap * lap; n++;
      }
    }
    const m = sum / Math.max(n, 1);
    return sq / Math.max(n, 1) - m * m;
  }

  function scoreCanvasSharpness(canvas) {
    const patchSize = Math.min(360, Math.floor(canvas.width * 0.5), Math.floor(canvas.height * 0.5));
    const sx = Math.floor((canvas.width - patchSize) * 0.35);
    const sy = Math.floor((canvas.height - patchSize) * 0.45);
    return computeNativePatchSharpness(canvas, sx, sy, patchSize, patchSize);
  }

  async function captureSilently() {
    if (uploading || video.videoWidth === 0) return;
    uploading = true;
    guideBox.classList.remove('locking');
    guideBox.classList.add('captured');
    statusChip.textContent = '최적 초점 프레임 선별 중...';

    // Grab 4 silent burst frames (55ms apart) and pick the single sharpest frame (eliminates micro hand shake!)
    const crop = getGuideVideoRect(0.03);
    let bestBlob = null;
    let bestScore = -1;

    for (let k = 0; k < 4; k++) {
      captureCanvas.width = crop.sw;
      captureCanvas.height = crop.sh;
      captureCtx.drawImage(video, crop.sx, crop.sy, crop.sw, crop.sh, 0, 0, crop.sw, crop.sh);
      const score = scoreCanvasSharpness(captureCanvas);
      const blob = await new Promise((resolve) => captureCanvas.toBlob(resolve, 'image/jpeg', 0.96));
      if (blob && score > bestScore) {
        bestScore = score;
        bestBlob = blob;
      }
      if (k < 3) await new Promise((r) => setTimeout(r, 55));
    }

    statusChip.textContent = `전송 중 (${crop.sw}x${crop.sh}) · 오프라인 인식 중...`;

    try {
      if (!bestBlob) throw new Error('프레임 캡처 실패');
      const fd = new FormData();
      fd.append('file', bestBlob, 'capture.jpg');

      const res = await fetch('/api/scan', { method: 'POST', body: fd });
      const data = await res.json();
      if (!res.ok) throw new Error(data.error || '인식 실패');

      const rx = data.prescription;
      const totalDrugs = (rx.drugs || []).length;
      const validCodes = (rx.drugs || []).filter((d) => /^\d{9}$/.test(d.insuranceCode || '')).length;
      const autoNote = data.automation?.success
        ? ' · 약국 프로그램 입력 완료'
        : ' · PC 화면에서 확인하세요';

      let tip = '';
      const hasMiss = totalDrugs === 0 || validCodes < totalDrugs;
      if (hasMiss) {
        tip = ' (일부 누락 → 줌 1.5x·조명 켜기 또는 렌즈 변경 권장)';
      }

      resultToast.textContent = `인식 완료 (${Math.round(rx.processingMs)}ms, ${crop.sw}x${crop.sh}) · 보험코드 ${validCodes}/${totalDrugs}종${autoNote}${tip}`;
      resultToast.classList.toggle('warn', hasMiss);
      resultToast.classList.add('show');
      statusChip.textContent = '완료! 다음 처방전을 비춰주세요';

      if (navigator.vibrate) navigator.vibrate(40);
    } catch (err) {
      statusChip.textContent = `오류: ${err.message}`;
    } finally {
      cooldownUntil = Date.now() + COOLDOWN_MS;
      progressBar.style.width = '0%';
      setTimeout(() => guideBox.classList.remove('captured'), 900);
      uploading = false;
    }
  }

  // Tap anywhere inside guideBox to re-trigger autofocus (on supported mobile browsers)
  guideBox.addEventListener('click', async (ev) => {
    if (uploading || !videoTrack) return;
    const rect = guideBox.getBoundingClientRect();
    const x = ev.clientX - rect.left;
    const y = ev.clientY - rect.top;

    if (focusRing) {
      focusRing.style.left = `${x}px`;
      focusRing.style.top = `${y}px`;
      focusRing.classList.add('show');
      clearTimeout(focusRingTimer);
      focusRingTimer = setTimeout(() => focusRing.classList.remove('show'), 650);
    }

    try {
      const caps = videoTrack.getCapabilities ? videoTrack.getCapabilities() : {};
      const adv = {};
      if (Array.isArray(caps.focusMode)) {
        if (caps.focusMode.includes('single-shot')) {
          adv.focusMode = 'single-shot';
        } else if (caps.focusMode.includes('continuous')) {
          adv.focusMode = 'continuous';
        }
      }
      if (Object.keys(adv).length > 0) {
        await videoTrack.applyConstraints({ advanced: [adv] });
        if (adv.focusMode === 'single-shot' && caps.focusMode.includes('continuous')) {
          setTimeout(() => {
            videoTrack?.applyConstraints({ advanced: [{ focusMode: 'continuous' }] }).catch(() => {});
          }, 900);
        }
      }
    } catch {
      // Ignore if browser doesn't expose manual focus trigger
    }
  });

  lensBtn.addEventListener('click', async () => {
    if (rearCameras.length <= 1 || uploading) return;
    currentCameraIdx = (currentCameraIdx + 1) % rearCameras.length;
    const nextCam = rearCameras[currentCameraIdx];
    localStorage.setItem(STORAGE_DEVICE_KEY, nextCam.deviceId);
    lensBtn.textContent = `렌즈 ${currentCameraIdx + 1}/${rearCameras.length}`;
    await startCamera(nextCam.deviceId);
  });

  zoomBtn.addEventListener('click', async () => {
    if (zoomPresets.length <= 1 || uploading) return;
    currentZoomIdx = (currentZoomIdx + 1) % zoomPresets.length;
    await applyZoom(zoomPresets[currentZoomIdx]);
  });

  autoToggleBtn.addEventListener('click', () => {
    autoEnabled = !autoEnabled;
    autoToggleBtn.textContent = autoEnabled ? '자동인식 ON' : '자동인식 OFF';
    autoToggleBtn.classList.toggle('active', autoEnabled);
    if (!autoEnabled) {
      stableStreak = 0;
      progressBar.style.width = '0%';
      guideBox.classList.remove('locking');
      statusChip.textContent = '수동 모드 (아래 버튼으로 무음 촬영)';
    }
  });

  manualCaptureBtn.addEventListener('click', () => {
    cooldownUntil = 0;
    captureSilently();
  });

  torchBtn.addEventListener('click', async () => {
    if (!videoTrack) return;
    torchOn = !torchOn;
    try {
      await videoTrack.applyConstraints({ advanced: [{ torch: torchOn }] });
      torchBtn.classList.toggle('active', torchOn);
      torchBtn.textContent = torchOn ? '조명 ON' : '조명 OFF';
    } catch {
      torchOn = false;
      torchBtn.textContent = '조명 OFF';
    }
  });

  startCamera();
})();
