using System.Diagnostics;
using System.Windows.Automation;
using RxScanner.Models;
using RxScanner.Services;

namespace RxScanner.Automation;

/// <summary>
/// Fast, DPI-safe U Pharm System (유팜, Upharm2016.UpharmMain) automator:
/// - Single-pass CollectNativeControlsFast (~100ms, prunes embedded browser DOM so zero 60s stall!)
/// - Native HWND SetFocus + EM_REPLACESEL (no mouse clicks on Edit fields -> never mis-clicks 복약지도!)
/// - Native GetWindowRect for clicking the top 처방전내역 DataGridView (100% DPI-safe!)
/// - Verified exact flow: Name + Enter -> (existing/new patient popups) -> txt교부번호 -> txt기관기호 ->
///   txt처방의료인 -> txt처방면허번호 -> tbl질병기호(5 cells) -> 처방전내역 DataGridView -> 처방내용적용(F5).
/// SAFETY: Never presses 저장(F12) automatically.
/// </summary>
public sealed class UPharmAutomator : IPharmacyAutomator
{
    public string ProgramId => "upharm";
    public string DisplayName => "유팜 (U Pharm System)";

    private readonly object _cacheLock = new();

    // 임시공휴일 등 약사님이 설정에 추가한 공휴일 (가산 판단용). Set at the start of each input run.
    private static IReadOnlyList<string> _extraHolidays = [];
    private IntPtr _cachedWindowHwnd = IntPtr.Zero;
    private List<(AutomationElement Element, string AutomationId, string ParentId, ControlType ControlType)>? _cachedControls;

    /// <summary>
    /// Pre-warms U Pharm's UIA control cache in the background at startup so even the VERY FIRST
    /// prescription starts typing the patient name in &lt;50ms!
    /// </summary>
    public void WarmUpCache()
    {
        try
        {
            var window = Win32InputHelper.FindUpharmMainWindow(out _, "U pharm", "UPharm", "유팜", "Upharm2016");
            if (window is null) return;
            var winHwnd = new IntPtr(window.Current.NativeWindowHandle);
            if (winHwnd == IntPtr.Zero) return;

            var collected = Win32InputHelper.CollectNativeControlsFast(window);
            lock (_cacheLock)
            {
                _cachedWindowHwnd = winHwnd;
                _cachedControls = collected;
            }
        }
        catch { }
    }

    /// <summary>
    /// 스캔되자마자 유팜 창을 앞으로 띄우고, 입력 칸 목록을 미리 모아 캐시에 넣는다(글자 읽기와 동시에).
    /// </summary>
    public Task PrepareAsync(AppSettings settings, CancellationToken ct = default) => Task.Run(() =>
    {
        try
        {
            var window = Win32InputHelper.FindUpharmMainWindow(out _, "U pharm", "UPharm", "유팜", "Upharm2016");
            if (window is null) return;
            Win32InputHelper.FocusWindow(window);
            if (ct.IsCancellationRequested) return;

            var winHwnd = new IntPtr(window.Current.NativeWindowHandle);
            lock (_cacheLock)
            {
                if (_cachedWindowHwnd == winHwnd && _cachedControls is not null && _cachedControls.Count > 0 && IsCacheStillLive(_cachedControls))
                    return;
            }
            var controls = Win32InputHelper.CollectNativeControlsFast(window);
            if (controls.Count == 0) return;
            lock (_cacheLock)
            {
                _cachedWindowHwnd = winHwnd;
                _cachedControls = controls;
            }
        }
        catch
        {
            // 미리 준비는 실패해도 괜찮다: 자동 입력이 원래대로 다시 찾는다.
        }
    }, ct);

    public async Task<AutomationResult> InputPrescriptionAsync(
        PrescriptionData rx,
        AppSettings settings,
        bool dryRun = false,
        CancellationToken ct = default)
    {
        var result = new AutomationResult
        {
            ProgramId = ProgramId,
            DryRun = dryRun
        };

        if (dryRun)
        {
            BuildDryRunPlan(rx, result);
            result.Success = true;
            return result;
        }

        var sw = Stopwatch.StartNew();
        _extraHolidays = settings.ExtraHolidays?.ToList() ?? [];
        var window = Win32InputHelper.FindUpharmMainWindow(out var winDiag, "U pharm", "UPharm", "유팜", "Upharm2016");
        if (window is null)
        {
            result.ErrorMessage = "실행 중인 유팜(U Pharm System) 창을 찾지 못했습니다. 유팜 '처방조제' 화면을 열어주세요.";
            return result;
        }

        result.TargetWindowTitle = window.Current.Name ?? "U Pharm System";
        Win32InputHelper.FocusWindow(window);
        await Task.Delay(35, ct);
        if (!Win32InputHelper.IsForegroundSameProcess(window))
        {
            Win32InputHelper.FocusWindow(window);
            await Task.Delay(200, ct);
        }
        if (!Win32InputHelper.IsForegroundSameProcess(window))
        {
            // 유팜이 앞에 없는데 글자를 치면 지금 켜져 있는 다른 창(메신저·브라우저)에 처방 내용이 들어간다 → 아무것도 치지 않고 멈춘다.
            result.ErrorMessage = "유팜 창을 앞으로 꺼내지 못해 입력을 멈췄습니다. 유팜이 '관리자 권한'으로 켜져 있으면 RxScanner도 관리자 권한으로 켜야 합니다(run-rxscanner.bat 오른쪽 버튼 → 관리자 권한으로 실행).";
            return result;
        }

        // Reuse cached controls for the same live U Pharm window -> instant (~5ms) on 1st+ prescriptions!
        var winHwnd = new IntPtr(window.Current.NativeWindowHandle);
        List<(AutomationElement Element, string AutomationId, string ParentId, ControlType ControlType)> controls;
        bool cacheHit = false;
        lock (_cacheLock)
        {
            if (_cachedWindowHwnd == winHwnd && _cachedControls is not null && _cachedControls.Count > 0 && IsCacheStillLive(_cachedControls))
            {
                controls = _cachedControls;
                cacheHit = true;
            }
            else
            {
                controls = [];
            }
        }
        if (!cacheHit)
        {
            controls = Win32InputHelper.CollectNativeControlsFast(window);
            lock (_cacheLock)
            {
                _cachedWindowHwnd = winHwnd;
                _cachedControls = controls;
            }
        }

        // 환자 이름 칸이 안 보이면 건너뛰던 묶음까지 다 들어가 다시 모은다(유팜 화면 배치가 바뀐 경우)
        static bool HasNameBox(List<(AutomationElement Element, string AutomationId, string ParentId, ControlType ControlType)> list) =>
            list.Any(c => c.ParentId.Equals("pnl이름", StringComparison.OrdinalIgnoreCase) || c.AutomationId.Equals("pnl이름", StringComparison.OrdinalIgnoreCase));
        string collectDiag = cacheHit ? "" :
            $"본 칸 {Win32InputHelper.LastCollectVisited}개{(Win32InputHelper.LastCollectBudgetHit ? ", 한도 걸림" : "")}";
        if (!HasNameBox(controls))
        {
            var pruned = string.Join(",", Win32InputHelper.LastCollectPruned);
            var relaxed = Win32InputHelper.CollectNativeControlsFast(window, 12000, relaxed: true);
            result.ExecutedSteps.Add($"[진단] 이름 칸 없음 → 전체 다시 찾기: {controls.Count}개 → {relaxed.Count}개 (본 칸 {Win32InputHelper.LastCollectVisited}{(Win32InputHelper.LastCollectBudgetHit ? ", 한도 걸림" : "")}, 건너뛰던 묶음: {pruned})");
            if (HasNameBox(relaxed))
            {
                controls = relaxed;
                lock (_cacheLock)
                {
                    _cachedWindowHwnd = winHwnd;
                    _cachedControls = controls;
                }
            }
            else
            {
                // 이름이 비슷한 칸을 적어 둔다(유팜이 칸 이름을 바꿨는지 보려고). 칸 이름만, 내용은 안 적음.
                var similar = relaxed.Select(c => c.AutomationId).Concat(relaxed.Select(c => c.ParentId))
                    .Where(id => !string.IsNullOrEmpty(id) && (id.Contains("이름") || id.Contains("성명") || id.Contains("교부") || id.Contains("Name", StringComparison.OrdinalIgnoreCase)))
                    .Distinct().Take(15);
                result.ExecutedSteps.Add($"[진단] 비슷한 칸 이름: {string.Join(", ", similar)}");
                result.ExecutedSteps.Add($"[진단] 고른 창: {window.Current.Name} / {winDiag}");
            }
        }

        result.ExecutedSteps.Add($"유팜 컨트롤 준비 완료 ({controls.Count}개, {sw.ElapsedMilliseconds}ms{(cacheHit ? ", 캐시 즉시사용" : "")}{(collectDiag.Length > 0 ? ", " + collectDiag : "")})");

        int delay = Math.Max(settings.KeystrokeDelayMs, 50);

        // Find left-side patient panel X anchor using cbo보험구분 (separates from right search sidebar!)
        double? patientAnchorX = null;
        var insCombo = controls.FirstOrDefault(c =>
            c.AutomationId.Equals("cbo보험구분", StringComparison.OrdinalIgnoreCase)).Element;
        if (insCombo is not null && Win32InputHelper.TryGetNativeWindowRect(insCombo, out var insRect))
        {
            patientAnchorX = insRect.Left;
        }

        // Helper: find Edit controls whose ParentId matches containerId, sorted left-to-right
        List<AutomationElement> GetEditsByParent(string parentId, double? preferNearX = null)
        {
            var matches = new List<(AutomationElement El, int Left)>();
            foreach (var c in controls)
            {
                if (c.ControlType != ControlType.Edit) continue;
                if (!c.ParentId.Equals(parentId, StringComparison.OrdinalIgnoreCase)) continue;
                if (!Win32InputHelper.TryGetNativeWindowRect(c.Element, out var r)) continue;
                matches.Add((c.Element, r.Left));
            }

            if (matches.Count == 0) return [];

            if (preferNearX.HasValue && matches.Count > 1)
            {
                // Keep only edits within 260px of the anchor panel (excludes far-right search drawer!)
                var near = matches.Where(m => Math.Abs(m.Left - preferNearX.Value) <= 260).ToList();
                if (near.Count > 0) matches = near;
            }

            return matches.OrderBy(m => m.Left).Select(m => m.El).ToList();
        }

        // =========================================================================
        // STEP 1: Patient lookup / new patient registration via 좌측 pnl이름 + Enter
        // =========================================================================
        // 2026-12-10 약사님 요청: 창 하나로 이름 확인. "인식된 이름은 OOO입니다. 맞으면 [예], 틀리면 이름을 입력해 주세요."
        // 약사님이 창에 이름을 고쳐 쓰면 그 이름으로 유팜에서 환자를 찾는다. [취소]면 자동 입력을 멈춘다.
        string? chosenName = await NameConfirmDialog.AskAsync(rx.PatientName ?? string.Empty);
        if (chosenName is null)
        {
            result.Warnings.Add("약사님이 이름 확인 창에서 [취소]를 눌러 자동 입력을 멈췄습니다.");
            result.Success = false;
            return result;
        }
        if (!string.Equals(chosenName, rx.PatientName, StringComparison.Ordinal))
        {
            rx.PatientName = chosenName;
            result.ExecutedSteps.Add("환자 이름은 약사님이 확인 창에 직접 입력");
        }
        var afterNameDialog = Stopwatch.StartNew();
        Win32InputHelper.FocusWindow(window);
        await Task.Delay(150, ct);
        bool nameConfirmed = true;

        if (nameConfirmed)
        {
            var nameEdit = GetEditsByParent("pnl이름", patientAnchorX).FirstOrDefault();
            if (nameEdit is not null)
            {
                var oc = await Win32InputHelper.FillEditControlVerifiedAsync(
                    nameEdit, rx.PatientName, delay, pressEnterAfter: true, ct);

                if (oc.Success)
                {
                    result.ExecutedSteps.Add($"환자 성명 조회 실행 (pnl이름 + Enter, {oc.Method}, 이름 확인 뒤 {afterNameDialog.ElapsedMilliseconds}ms)");
                    bool continueAfterPatient = await HandlePostPatientSearchPopupsAsync(window, rx, delay, result, ct);
                    if (!continueAfterPatient)
                    {
                        result.Success = false;
                        return result;
                    }
                }
                else
                {
                    result.Warnings.Add($"환자 성명 입력 실패: {oc.Method}");
                }
            }
            else
            {
                result.Warnings.Add("좌측 환자 성명(pnl이름) 컨트롤을 찾지 못했습니다.");
            }
        }

        // Re-focus U Pharm cleanly after any popup closed (and guard against late NHIS/night popup)
        var postDialog = await DismissOptionalDialogsAsync(result, rx.PatientName, ct);
        if (postDialog.StopForPharmacist)
        {
            result.Success = false;
            return result;
        }
        Win32InputHelper.FocusWindow(window);
        await Task.Delay(150, ct);
        if (!Win32InputHelper.IsSameProcessForeground(window))
        {
            result.Warnings.Add("유팜 창이 팝업에 가려져 있거나 포커스를 잃어 안전하게 입력을 중단했습니다. 유팜 팝업을 닫고 다시 시도해 주세요.");
            result.Success = false;
            return result;
        }

        // =========================================================================
        // STEP 1.5: Night Surcharge (야간: 평일 18:00~09:00, 토요일 13:00 이후)
        // Ensures the "야간" checkbox on U Pharm's top bar is checked during 야간 hours.
        // 일요일·공휴일은 공휴 가산이므로 자동으로 건드리지 않고 약사님 확인을 요청.
        // =========================================================================
        var surcharge = CurrentSurcharge();
        if (surcharge == NightSurchargeDecision.Yes)
        {
            EnsureNightCheckboxChecked(controls, result);
        }
        else if (surcharge == NightSurchargeDecision.AskPharmacist)
        {
            result.Warnings.Add("오늘은 일요일·공휴일이에요. 공휴 가산(야간 체크 포함)은 저장 전에 약사님이 직접 확인해 주세요.");
        }
        if (DateTime.Now.Year > SurchargeCalendar.BuiltInListLastYear)
        {
            result.Warnings.Add($"프로그램에 들어 있는 공휴일 목록이 {SurchargeCalendar.BuiltInListLastYear}년까지예요. 새 버전을 받거나 설정에 공휴일을 추가해 주세요.");
        }

        // =========================================================================
        // STEP 1.8: 교부일자 (2026-12-11 약사님: 처방전은 12-10인데 유팜에는 오늘 날짜 그대로였음)
        // =========================================================================
        await SetIssueDateAsync(window, GetEditsByParent("txt교부번호").FirstOrDefault(), rx, result, ct);

        // =========================================================================
        // STEP 2: Issue Number (txt교부번호) — HWND direct focus, ZERO mouse click!
        // =========================================================================
        if (!string.IsNullOrEmpty(rx.IssueNumber) && !PrescriptionDrugItem.IsPlausibleIssueNumber(rx.IssueNumber, rx.ClinicCode))
        {
            result.Warnings.Add($"읽은 교부번호({rx.IssueNumber})가 교부번호 같지 않아(자리 수가 많거나 요양기관기호와 겹침) 넣지 않았습니다. 교부번호는 직접 입력해 주세요.");
        }
        else if (string.IsNullOrEmpty(rx.IssueNumber))
        {
            result.Warnings.Add("처방전에서 교부번호를 읽지 못했습니다. 교부번호는 직접 입력해 주세요.");
        }
        else
        {
            var issueEdit = GetEditsByParent("txt교부번호").FirstOrDefault();
            if (issueEdit is not null)
            {
                var oc = await Win32InputHelper.FillEditControlVerifiedAsync(
                    issueEdit, rx.IssueNumber, delay, pressEnterAfter: true, ct);
                if (oc.Success) result.ExecutedSteps.Add($"교부번호 입력 완료 (txt교부번호, {oc.Method})");
                else result.Warnings.Add($"교부번호 입력 실패: {oc.Method}");
            }
            else
            {
                result.Warnings.Add("교부번호(txt교부번호) 컨트롤을 찾지 못했습니다.");
            }
        }

        // =========================================================================
        // STEP 3 & 4: Clinic Code (txt기관기호) + Fast & Safe Doctor/Clinic Verification!
        // Rules from pharmacist guide videos (진료의 추가방법.mp4 / 병원 추가방법.mp4):
        // - Enter 8-digit 요양기관기호 + Enter (NO slow mainWindow Descendants scan!).
        // - If "처방전 발행기관 검색" does NOT open: U Pharm auto-filled doctor -> verify name/license;
        //   if OCR doctor name differs from U Pharm registered name on same license, keep U Pharm's name + popup alert.
        // - If "처방전 발행기관 검색" OPENS:
        //   * Clinic exists + matching doctor/license found -> select that exact row!
        //   * Clinic exists + doctor NOT found -> ASK POPUP FIRST (Yes -> 진료의추가 workflow / No -> stop safely).
        //   * Clinic NOT found -> NEVER auto-create; ASK POPUP FIRST (Yes -> 추가(Ins) workflow / No -> stop safely).
        // =========================================================================
        string? doctorMismatchPopupMsg = null;
        var docEdit = GetEditsByParent("txt처방의료인").FirstOrDefault();
        var licEdit = GetEditsByParent("txt처방면허번호").FirstOrDefault();

        if (!string.IsNullOrEmpty(rx.ClinicCode))
        {
            var clinicEdit = GetEditsByParent("txt기관기호").FirstOrDefault();
            if (clinicEdit is not null)
            {
                var oc = await Win32InputHelper.FillEditControlVerifiedAsync(
                    clinicEdit, rx.ClinicCode, delay, pressEnterAfter: true, ct);

                if (oc.Success)
                {
                    await Task.Delay(450, ct);
                    result.ExecutedSteps.Add($"요양기관기호({rx.ClinicCode}) 입력 완료 ({oc.Method})");

                    // Check if "처방전 발행기관 검색" popup opened (multi-doctor clinic or unregistered clinic!)
                    var clinicSearchWin = Win32InputHelper.FindWindowByTitleKeywords("처방전 발행기관 검색", "발행기관 검색");
                    if (clinicSearchWin is not null)
                    {
                        var handled = await HandleClinicSearchPopupAsync(
                            clinicSearchWin, rx, delay, result, ct);
                        if (!handled.ContinueAutomation)
                        {
                            result.Success = false;
                            return result;
                        }
                        if (!string.IsNullOrEmpty(handled.DoctorNoticePopup))
                        {
                            doctorMismatchPopupMsg = handled.DoctorNoticePopup;
                        }

                        Win32InputHelper.FocusWindow(window);
                        await Task.Delay(200, ct);
                    }
                }
                else
                {
                    result.Warnings.Add($"요양기관기호 입력 실패: {oc.Method}");
                }
            }
        }

        // Read back the doctor name & license U Pharm populated after clinic lookup
        string upharmDoctorName = Win32InputHelper.GetElementTextCrossProcess(docEdit);
        string upharmLicenseNo = Win32InputHelper.GetElementTextCrossProcess(licEdit);

        bool hasUpharmDoctor = !string.IsNullOrWhiteSpace(upharmDoctorName);
        bool hasOcrLicense = !string.IsNullOrWhiteSpace(rx.DoctorLicenseNumber);
        bool licenseMatches = !hasOcrLicense ||
                              string.IsNullOrWhiteSpace(upharmLicenseNo) ||
                              upharmLicenseNo.Contains(rx.DoctorLicenseNumber, StringComparison.OrdinalIgnoreCase);

        if (hasUpharmDoctor && licenseMatches)
        {
            // 2026-12-11 약사님: 면허번호가 유팜 값과 같으면 이름이 달라도 그대로 넘어간다.
            result.ExecutedSteps.Add($"처방의료인 면허번호 일치 — 유팜 등록 진료의('{upharmDoctorName}') 그대로 사용");
        }
        else if (hasUpharmDoctor && !licenseMatches)
        {
            // 2026-12-11 약사님: 처방전 면허번호가 유팜에 없을 때만 진료의를 등록한다.
            // 발행기관 검색 창을 다시 열어, 목록에 그 면허번호가 있으면 고르고 없으면 확인 창(이름·면허번호 직접 수정) → 진료의추가.
            bool handledDoctor = false;
            var clinicEdit2 = GetEditsByParent("txt기관기호").FirstOrDefault();
            if (clinicEdit2 is not null && !string.IsNullOrEmpty(rx.ClinicCode))
            {
                await Win32InputHelper.FillEditControlVerifiedAsync(clinicEdit2, rx.ClinicCode, delay, pressEnterAfter: true, ct);
                await Task.Delay(450, ct);
                var searchPopup = Win32InputHelper.FindWindowByTitleKeywords("처방전 발행기관 검색", "발행기관 검색");
                if (searchPopup is not null)
                {
                    var handled2 = await HandleClinicSearchPopupAsync(searchPopup, rx, delay, result, ct);
                    if (!handled2.ContinueAutomation)
                    {
                        result.Success = false;
                        return result;
                    }
                    handledDoctor = true;
                    Win32InputHelper.FocusWindow(window);
                    await Task.Delay(200, ct);
                }
            }
            if (!handledDoctor)
            {
                result.Warnings.Add($"처방전 면허번호({rx.DoctorLicenseNumber})가 유팜 진료의({upharmDoctorName}, 면허 {upharmLicenseNo})와 다르고 발행기관 검색 창이 열리지 않았습니다. 진료의를 직접 확인해 주세요.");
            }
        }
        else
        {
            // U Pharm did not auto-fill doctor fields -> fill recognized values safely
            if (!string.IsNullOrEmpty(rx.DoctorName) && docEdit is not null)
            {
                var oc = await Win32InputHelper.FillEditControlVerifiedAsync(docEdit, rx.DoctorName, delay, false, ct);
                if (oc.Success) result.ExecutedSteps.Add($"처방의료인 입력 완료 ({oc.Method})");
            }
            if (!string.IsNullOrEmpty(rx.DoctorLicenseNumber) && licEdit is not null)
            {
                var oc = await Win32InputHelper.FillEditControlVerifiedAsync(licEdit, rx.DoctorLicenseNumber, delay, false, ct);
                if (oc.Success) result.ExecutedSteps.Add($"면허번호 입력 완료 ({oc.Method})");
            }
        }

        // =========================================================================
        // STEP 4.5: Usage Period (사용기간 — WinForms NumericUpDown right of '사용기간' label / 면허번호)
        // 1) Pure Win32 EnumChildWindows right of '사용기간' label (fallback: right of 면허번호)
        // 2) Layer 1: Privacy-safe Clipboard Paste (End -> Shift+Home -> Ctrl+V / WM_PASTE + Tab) + read-back verify
        // 3) Layer 2: Real hardware VK_0..VK_9 + Tab + verify
        // 4) Layer 3: VK_UP / VK_DOWN delta stepping + verify
        // =========================================================================
        if (rx.UsagePeriodDays.HasValue && rx.UsagePeriodDays.Value > 0)
        {
            int targetDays = rx.UsagePeriodDays.Value;
            string daysStr = targetDays.ToString();

            IntPtr uHwnd = IntPtr.Zero;
            Win32InputHelper.RECT uRect = default;
            string foundClass = string.Empty;

            // 1) Pure Win32 search right of static label "사용기간" (~1-2ms, works even if 면허번호 differs)
            (uHwnd, uRect, foundClass) = Win32InputHelper.FindControlRightOfLabelFast(window, "사용기간");

            // 2) Fallback: pure Win32 EDIT HWND right of 면허번호
            if (uHwnd == IntPtr.Zero && licEdit is not null && Win32InputHelper.TryGetNativeWindowRect(licEdit, out var licRect))
            {
                (uHwnd, uRect) = Win32InputHelper.FindEditHwndRightOfRectFast(window, licRect);
                foundClass = "RightOfLicEdit";
            }

            // 3) Fallback: cached UIA control matching 사용기간
            if (uHwnd == IntPtr.Zero)
            {
                var usageCtrl = controls
                    .Where(c =>
                        (c.ControlType == ControlType.Edit || c.ControlType == ControlType.Spinner) &&
                        (c.AutomationId.Contains("사용기간", StringComparison.OrdinalIgnoreCase) ||
                         c.ParentId.Contains("사용기간", StringComparison.OrdinalIgnoreCase)))
                    .OrderBy(c => c.ControlType == ControlType.Edit ? 0 : 1)
                    .Select(c => c.Element)
                    .FirstOrDefault();

                if (usageCtrl is not null && Win32InputHelper.TryGetNativeWindowRect(usageCtrl, out var fallbackRect))
                {
                    uRect = fallbackRect;
                    try { uHwnd = new IntPtr(usageCtrl.Current.NativeWindowHandle); } catch { }
                    foundClass = "UiaCached";
                }
            }

            if (uHwnd != IntPtr.Zero && uRect.Width > 0)
            {
                string currentText = Win32InputHelper.GetCrossProcessText(uHwnd).Trim();
                if (string.Equals(currentText, daysStr, StringComparison.Ordinal))
                {
                    result.ExecutedSteps.Add($"사용기간({daysStr}일) 이미 일치");
                }
                else
                {
                    var (usageOk, readBack, usageMethod) = await Win32InputHelper.SetNumericUpDownValueCleanAsync(
                        uHwnd, uRect, daysStr, ct);

                    if (usageOk)
                        result.ExecutedSteps.Add($"사용기간({daysStr}일) 입력 검증 완료 ({usageMethod})");
                    else
                        result.Warnings.Add($"사용기간({daysStr}일) 입력 확인 필요 (현재값='{readBack}', ctrl={foundClass})");
                }
            }
            else
            {
                result.Warnings.Add($"유팜 '사용기간' 입력칸을 찾지 못했습니다. ({daysStr}일 수동 확인 필요)");
            }
        }

        // =========================================================================
        // STEP 5: Disease Codes (tbl질병기호 - 5 separate Edit boxes)
        // =========================================================================
        var preDiseaseDlg = await DismissOptionalDialogsAsync(result, rx.PatientName, ct);
        if (preDiseaseDlg.StopForPharmacist) { result.Success = false; return result; }
        if (!Win32InputHelper.IsSameProcessForeground(window))
        {
            Win32InputHelper.FocusWindow(window);
            await Task.Delay(120, ct);
        }
        AutomationElement? lastDiseaseEdit = null;
        if (rx.DiseaseCodes.Count > 0 && Win32InputHelper.IsSameProcessForeground(window))
        {
            var disEdits = GetEditsByParent("tbl질병기호");
            int filled = 0;
            for (int i = 0; i < Math.Min(rx.DiseaseCodes.Count, disEdits.Count); i++)
            {
                var oc = await Win32InputHelper.FillEditControlVerifiedAsync(disEdits[i], rx.DiseaseCodes[i], delay, false, ct);
                if (oc.Success) { filled++; lastDiseaseEdit = disEdits[i]; }
            }
            if (filled > 0)
                result.ExecutedSteps.Add($"질병기호 {filled}건 입력 완료 (tbl질병기호)");
        }

        // =========================================================================
        // STEP 6: Top DataGridView (처방전내역) — DPI-safe GetWindowRect click!
        // Verified U Pharm flow for exact 9-digit 청구코드:
        //   청구코드 + Enter -> [1회투] + Enter -> [투여횟] + Enter -> [투약일] + Enter -> [실소모] 빈 Enter!
        // =========================================================================
        var preDrugDlg = await DismissOptionalDialogsAsync(result, rx.PatientName, ct);
        if (preDrugDlg.StopForPharmacist) { result.Success = false; return result; }
        if (!Win32InputHelper.IsSameProcessForeground(window))
        {
            Win32InputHelper.FocusWindow(window);
            await Task.Delay(150, ct);
        }
        if (!Win32InputHelper.IsSameProcessForeground(window))
        {
            result.Warnings.Add("약품 입력 직전 유팜 창 포커스가 다른 프로그램으로 이동해 오입력 방지를 위해 중단했습니다.");
            result.Success = false;
            return result;
        }
        if (rx.Drugs.Count > 0)
        {
            var rxGrid = FindTopPrescriptionGrid(controls);
            if (rxGrid is not null)
            {
                // 2026-12-10 크라목신 문제(약사님): 커서가 질병기호 칸(또는 그 아래 펼쳐진 목록)에 남은 채로 약 코드를 치면
                // 숫자가 질병기호 칸과 엉뚱한 줄로 들어갔다. 이제 프로그램이 커서 위치를 직접 확인하고,
                // 처방전내역 표 첫 줄에 들어갈 때까지 여러 방법으로 다시 옮긴다. 그래도 안 될 때만 약사님께 맡긴다.
                if (!await PlaceCursorInGridRowAsync(rxGrid, window, 0, ct, lastDiseaseEdit, result))
                {
                    result.Warnings.Add("처방전내역 표에 커서를 여러 번 옮겨 봤지만 들어가지 않아 약은 입력하지 않았습니다(엉뚱한 칸에 들어가는 것 방지). 약은 직접 입력해 주세요.");
                    Win32InputHelper.ShowTopMostWarningPopupAsync("RxScanner · 약 입력 멈춤",
                        "처방전내역 표에 커서를 여러 번 옮겨 봤지만 들어가지 않았습니다.\n질병기호 칸을 확인하고, 약은 직접 입력해 주세요.");
                    result.Success = false;
                    return result;
                }
                result.ExecutedSteps.Add("커서가 처방전내역 표 첫 줄에 있는 것 확인");

                int entered = 0;
                int sendBlockedErr = 0;
                foreach (var drug in rx.Drugs)
                {
                    ct.ThrowIfCancellationRequested();
                    // Never type unmapped non-reimbursed drug names (e.g. "(비급여)...") into U Pharm's 청구코드 cell,
                    // because an unmatched drug lookup desyncs the cursor for all subsequent rows!
                    // Pharmacist-registered custom codes (IsCustomMapped) ARE allowed.
                    if (!drug.HasValidInputCode)
                    {
                        result.Warnings.Add(
                            $"{drug.LineIndex}번 약품({drug.DrugName}, {drug.SingleDose}/{drug.DailyFrequency}/{drug.TotalDays})은 보험코드/등록코드가 없어 건너뛰었습니다. 코드 입력 후 [마스터등록]을 눌러 약가마스터에 등록하거나 유팜에서 직접 입력해 주세요.");
                        continue;
                    }

                    // Safety guard before EVERY drug row: never leak SendInput keystrokes into another app!
                    if (!Win32InputHelper.IsSameProcessForeground(window))
                    {
                        var midDlg = await DismissOptionalDialogsAsync(result, rx.PatientName, ct);
                        if (midDlg.StopForPharmacist) { result.Success = false; return result; }
                        Win32InputHelper.FocusWindow(window);
                        await Task.Delay(120, ct);
                        if (!Win32InputHelper.IsSameProcessForeground(window))
                        {
                            result.Warnings.Add($"{drug.LineIndex}번 약품 입력 중 유팜 포커스가 이탈되어 오입력 방지를 위해 중단했습니다.");
                            break;
                        }
                    }

                    // 약마다 커서가 표 안(다음 빈 줄)에 있는지 확인하고, 밖이면 그 줄로 다시 옮긴다.
                    if (!IsFocusInside(rxGrid) || FocusInDiseaseBox())
                    {
                        if (!await PlaceCursorInGridRowAsync(rxGrid, window, entered, ct))
                        {
                            result.Warnings.Add($"{drug.LineIndex}번 약품부터는 커서를 처방전내역 표로 되돌리지 못해 입력을 멈췄습니다. 나머지 약은 직접 입력해 주세요.");
                            break;
                        }
                        result.ExecutedSteps.Add($"{drug.LineIndex}번 약품 전에 커서를 처방전내역 표 {entered + 1}번째 줄로 다시 옮김");
                    }

                    string codeOrName = drug.InsuranceCode;

                    // 1) 청구코드 + Enter -> selects drug & lands directly on [1회투]
                    var rCode = await Win32InputHelper.TypeIntoActiveGridCellAsync(rxGrid, codeOrName, delay, pressEnterAfter: true, ct);
                    if (!rCode.Ok) { sendBlockedErr = rCode.Win32Err; break; }
                    await Task.Delay(300, ct);

                    // 2) [1회투] + Enter -> lands on [투여횟]
                    if (!Win32InputHelper.IsSameProcessForeground(window) || !IsFocusInside(rxGrid)) { result.Warnings.Add($"{drug.LineIndex}번 약품 입력 중 커서가 처방전내역 표를 벗어나 안전하게 멈췄습니다. 이 약부터 직접 확인해 주세요."); break; }
                    if (!string.IsNullOrEmpty(drug.SingleDose))
                        await Win32InputHelper.TypeIntoActiveGridCellAsync(rxGrid, drug.SingleDose, delay, pressEnterAfter: true, ct);
                    else
                        Win32InputHelper.SendVirtualKey(Win32InputHelper.VK_RETURN);
                    await Task.Delay(140, ct);

                    // 3) [투여횟] + Enter -> lands on [투약일]
                    if (!Win32InputHelper.IsSameProcessForeground(window) || !IsFocusInside(rxGrid)) { result.Warnings.Add($"{drug.LineIndex}번 약품 입력 중 커서가 처방전내역 표를 벗어나 안전하게 멈췄습니다. 이 약부터 직접 확인해 주세요."); break; }
                    if (!string.IsNullOrEmpty(drug.DailyFrequency))
                        await Win32InputHelper.TypeIntoActiveGridCellAsync(rxGrid, drug.DailyFrequency, delay, pressEnterAfter: true, ct);
                    else
                        Win32InputHelper.SendVirtualKey(Win32InputHelper.VK_RETURN);
                    await Task.Delay(140, ct);

                    // 4) [투약일] + Enter -> lands on [실소모]
                    if (!Win32InputHelper.IsSameProcessForeground(window) || !IsFocusInside(rxGrid)) { result.Warnings.Add($"{drug.LineIndex}번 약품 입력 중 커서가 처방전내역 표를 벗어나 안전하게 멈췄습니다. 이 약부터 직접 확인해 주세요."); break; }
                    if (!string.IsNullOrEmpty(drug.TotalDays))
                        await Win32InputHelper.TypeIntoActiveGridCellAsync(rxGrid, drug.TotalDays, delay, pressEnterAfter: true, ct);
                    else
                        Win32InputHelper.SendVirtualKey(Win32InputHelper.VK_RETURN);
                    await Task.Delay(140, ct);

                    // 5) Empty Enter on [실소모] -> commits row & moves to next row's [청구코드]!
                    if (!Win32InputHelper.IsSameProcessForeground(window) || !IsFocusInside(rxGrid)) { result.Warnings.Add($"{drug.LineIndex}번 약품 입력 중 커서가 처방전내역 표를 벗어나 안전하게 멈췄습니다. 이 약부터 직접 확인해 주세요."); break; }
                    Win32InputHelper.SendVirtualKey(Win32InputHelper.VK_RETURN);
                    await Task.Delay(220, ct);

                    entered++;
                }

                if (entered > 0)
                {
                    result.ExecutedSteps.Add($"처방전내역 표에 9자리 보험코드 기준 의약품 {entered}종 입력 완료");

                    // STEP 7: 처방내용적용(F5) — fast lookup from cached controls (no full-tree scan!)
                    await Task.Delay(200, ct);
                    var applyBtn = controls.FirstOrDefault(c =>
                        c.ControlType == ControlType.Button &&
                        (c.Element.Current.Name ?? string.Empty).Contains("처방내용적용", StringComparison.OrdinalIgnoreCase)).Element;

                    if (applyBtn is not null && applyBtn.TryGetCurrentPattern(InvokePattern.Pattern, out var invPat))
                    {
                        ((InvokePattern)invPat).Invoke();
                    }
                    else
                    {
                        Win32InputHelper.SendVirtualKey(Win32InputHelper.VK_F5);
                    }
                    result.ExecutedSteps.Add($"처방내용적용(F5) 완료 (총 {sw.Elapsed.TotalSeconds:F1}초) — 검수 후 직접 저장(F12)해 주세요.");
                }
                else
                {
                    result.Warnings.Add($"처방전내역 표 키보드 입력 실패 (Win32Err={sendBlockedErr})");
                }
            }
            else
            {
                result.Warnings.Add("유팜 상단 '처방전내역' 표(DataGridView)를 찾지 못했습니다.");
            }
        }

        result.Success = result.ExecutedSteps.Count > 1;

        // 2026-12-11 약사님: 처방의료인 이름·면허번호가 다를 때 따로 뜨던 확인 창은 없앰(경고 목록에만 남김).
        _ = doctorMismatchPopupMsg;

        return result;
    }

    private sealed record ClinicPopupOutcome(bool ContinueAutomation, string? DoctorNoticePopup);

    /// <summary>
    /// Handles U Pharm's "처방전 발행기관 검색" popup safely:
    /// - Scans ONLY this small popup (fast ~20ms, never touches mainWindow WebView!).
    /// - Never blindly picks row 1 if the clinic code isn't present!
    /// - Always asks the pharmacist FIRST via popup before adding a new doctor or new clinic.
    /// </summary>
    private static async Task<ClinicPopupOutcome> HandleClinicSearchPopupAsync(
        AutomationElement searchWin,
        PrescriptionData rx,
        int delay,
        AutomationResult result,
        CancellationToken ct)
    {
        Win32InputHelper.FocusWindow(searchWin);
        await Task.Delay(150, ct);

        // Inspect visible rows in the popup's clinic table
        var matchedRows = new List<(AutomationElement Row, string RowText)>();
        try
        {
            var dataItems = searchWin.FindAll(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.DataItem));
            foreach (AutomationElement row in dataItems)
            {
                try
                {
                    var parts = new List<string>();
                    string rowName = row.Current.Name ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(rowName)) parts.Add(rowName);

                    var cells = row.FindAll(TreeScope.Children, System.Windows.Automation.Condition.TrueCondition);
                    foreach (AutomationElement cell in cells)
                    {
                        try
                        {
                            string v = cell.Current.Name ?? string.Empty;
                            if (cell.TryGetCurrentPattern(ValuePattern.Pattern, out var vp))
                            {
                                string pv = ((ValuePattern)vp).Current.Value ?? string.Empty;
                                if (!string.IsNullOrWhiteSpace(pv)) v = pv;
                            }
                            if (!string.IsNullOrWhiteSpace(v)) parts.Add(v);
                        }
                        catch { }
                    }

                    string combined = string.Join(" ", parts);
                    if (combined.Contains(rx.ClinicCode, StringComparison.OrdinalIgnoreCase))
                    {
                        matchedRows.Add((row, combined));
                    }
                }
                catch { }
            }
        }
        catch { }

        // CASE 1: Clinic code NOT FOUND in U Pharm! -> Ask pharmacist FIRST before creating!
        if (matchedRows.Count == 0)
        {
            bool createClinic = Win32InputHelper.AskTopMostYesNoPopup(
                "RxScanner — 미등록 요양기관 확인",
                $"요양기관기호({rx.ClinicCode}" +
                (string.IsNullOrWhiteSpace(rx.ClinicName) ? "" : $" / {rx.ClinicName}") +
                ")가 유팜 발행기관 목록에 없습니다.\n\n" +
                $"새 병원을 유팜에 등록하시겠습니까?\n" +
                $"[예] '추가(Ins)'로 병원·진료의 자동 등록 진행\n" +
                $"[아니오] 등록하지 않고 중단 (유팜에서 직접 확인)");

            if (!createClinic)
            {
                result.Warnings.Add($"미등록 요양기관({rx.ClinicCode}) — 약사님 선택으로 자동 생성하지 않고 중단했습니다.");
                return new ClinicPopupOutcome(false, null);
            }

            bool added = await RunAddClinicInPopupAsync(searchWin, rx, delay, result, ct);
            return new ClinicPopupOutcome(added, null);
        }

        // CASE 2: Clinic code EXISTS (1 or more doctors) -> match by license number first, then doctor name
        var exactDoc = !string.IsNullOrEmpty(rx.DoctorLicenseNumber)
            ? matchedRows.FirstOrDefault(r => r.RowText.Contains(rx.DoctorLicenseNumber, StringComparison.OrdinalIgnoreCase))
            : default;

        // 2026-12-11 약사님: 면허번호로만 맞춘다. 처방전에서 면허번호를 못 읽었을 때만 이름으로 찾는다.
        if (exactDoc.Row is null && string.IsNullOrEmpty(rx.DoctorLicenseNumber) && !string.IsNullOrEmpty(rx.DoctorName))
        {
            exactDoc = matchedRows.FirstOrDefault(r => r.RowText.Contains(rx.DoctorName, StringComparison.OrdinalIgnoreCase));
        }

        if (exactDoc.Row is not null)
        {
            SelectRowAndConfirm(searchWin, exactDoc.Row);
            await Task.Delay(350, ct);
            result.ExecutedSteps.Add($"발행기관 검색에서 일치하는 요양기관({rx.ClinicCode})·진료의 선택 완료");
            return new ClinicPopupOutcome(true, null);
        }

        // CASE 3: Clinic code exists, but the doctor on the prescription is NOT in the list -> ASK POPUP FIRST!
        // 2026-12-11 약사님 요청: 창에서 진료의 이름·면허번호를 직접 입력·수정할 수 있게.
        var docAnswer = await DoctorConfirmDialog.AskAsync(rx.ClinicCode, rx.DoctorName, rx.DoctorLicenseNumber);
        if (docAnswer is null)
        {
            result.Warnings.Add($"요양기관({rx.ClinicCode})의 미등록 진료의({rx.DoctorName}) — 약사님 선택으로 중단했습니다.");
            return new ClinicPopupOutcome(false, null);
        }
        if (docAnswer.Value.Name != rx.DoctorName || docAnswer.Value.License != rx.DoctorLicenseNumber)
        {
            rx.DoctorName = docAnswer.Value.Name;
            rx.DoctorLicenseNumber = docAnswer.Value.License;
            result.ExecutedSteps.Add("진료의 이름·면허번호는 약사님이 확인 창에 직접 입력");
        }
        Win32InputHelper.FocusWindow(searchWin);
        await Task.Delay(150, ct);

        // 약사님이 넣은 진료의가 이미 목록에 있으면(예: 처방전에서 이름을 못 읽은 경우) 새로 추가하지 않고 그 줄을 고른다.
        var typedDoc = string.IsNullOrEmpty(rx.DoctorLicenseNumber) ? default
            : matchedRows.FirstOrDefault(r => r.RowText.Contains(rx.DoctorLicenseNumber, StringComparison.OrdinalIgnoreCase));
        if (typedDoc.Row is null && string.IsNullOrEmpty(rx.DoctorLicenseNumber) && !string.IsNullOrEmpty(rx.DoctorName))
            typedDoc = matchedRows.FirstOrDefault(r => r.RowText.Contains(rx.DoctorName, StringComparison.OrdinalIgnoreCase));
        if (typedDoc.Row is not null)
        {
            SelectRowAndConfirm(searchWin, typedDoc.Row);
            await Task.Delay(350, ct);
            result.ExecutedSteps.Add($"약사님이 입력한 진료의가 이미 목록에 있어 그 진료의를 선택");
            return new ClinicPopupOutcome(true, null);
        }

        // Select the clinic row first so "진료의추가" adds the doctor under this clinic!
        SelectRowOnly(matchedRows[0].Row);
        await Task.Delay(150, ct);
        bool addedDoc = await RunAddDoctorInPopupAsync(searchWin, rx, delay, result, ct);
        return new ClinicPopupOutcome(addedDoc, null);
    }

    /// <summary>
    /// Follows 진료의 추가방법.mp4: clicks "진료의추가" -> fills 진료의명 & 면허번호 -> 저장(F12) -> 선택(Enter).
    /// </summary>
    private static async Task<bool> RunAddDoctorInPopupAsync(
        AutomationElement searchWin,
        PrescriptionData rx,
        int delay,
        AutomationResult result,
        CancellationToken ct)
    {
        if (!Win32InputHelper.TryInvokeRadioOrButton(searchWin, "진료의추가"))
        {
            result.Warnings.Add("'진료의추가' 버튼을 찾지 못했습니다. 유팜에서 직접 추가해 주세요.");
            return false;
        }

        await Task.Delay(500, ct);
        var regWin = Win32InputHelper.FindWindowByTitleKeywords("처방전 발행기관");
        if (regWin is null || regWin.Current.NativeWindowHandle == searchWin.Current.NativeWindowHandle)
        {
            result.Warnings.Add("진료의 등록 창을 찾지 못했습니다.");
            return false;
        }

        Win32InputHelper.FocusWindow(regWin);
        await Task.Delay(150, ct);

        var docBox = Win32InputHelper.FindEditBoxesRightOfLabel(regWin, "진료의명").FirstOrDefault();
        var licBox = Win32InputHelper.FindEditBoxesRightOfLabel(regWin, "면허번호").FirstOrDefault();

        if (docBox is not null && !string.IsNullOrEmpty(rx.DoctorName))
            await Win32InputHelper.FillEditControlVerifiedAsync(docBox, rx.DoctorName, delay, false, ct);
        if (licBox is not null && !string.IsNullOrEmpty(rx.DoctorLicenseNumber))
            await Win32InputHelper.FillEditControlVerifiedAsync(licBox, rx.DoctorLicenseNumber, delay, false, ct);

        await Task.Delay(150, ct);
        Win32InputHelper.TryInvokeRadioOrButton(regWin, "저장");
        await Task.Delay(600, ct);
        await DismissOptionalDialogsAsync(result, rx.PatientName, ct);

        // Back in 처방전 발행기관 검색 -> click 선택(Enter)
        var searchAgain = Win32InputHelper.FindWindowByTitleKeywords("처방전 발행기관 검색", "발행기관 검색");
        if (searchAgain is not null)
        {
            Win32InputHelper.FocusWindow(searchAgain);
            await Task.Delay(150, ct);
            if (!Win32InputHelper.TryInvokeRadioOrButton(searchAgain, "선택"))
                Win32InputHelper.SendVirtualKey(Win32InputHelper.VK_RETURN);
            await Task.Delay(400, ct);
        }

        result.ExecutedSteps.Add($"신규 진료의('{rx.DoctorName}') 등록 및 선택 완료");
        return true;
    }

    /// <summary>
    /// Follows 병원 추가방법.mp4: clicks "추가(Ins)" -> fills 요양기관기호, 병원명, 진료의명, 면허번호 -> 저장(F12) -> 선택(Enter).
    /// </summary>
    private static async Task<bool> RunAddClinicInPopupAsync(
        AutomationElement searchWin,
        PrescriptionData rx,
        int delay,
        AutomationResult result,
        CancellationToken ct)
    {
        if (!Win32InputHelper.TryInvokeRadioOrButton(searchWin, "추가(Ins)"))
        {
            result.Warnings.Add("'추가(Ins)' 버튼을 찾지 못했습니다. 유팜에서 직접 추가해 주세요.");
            return false;
        }

        await Task.Delay(500, ct);
        var regWin = Win32InputHelper.FindWindowByTitleKeywords("처방전 발행기관");
        if (regWin is null || regWin.Current.NativeWindowHandle == searchWin.Current.NativeWindowHandle)
        {
            result.Warnings.Add("병원 등록 창을 찾지 못했습니다.");
            return false;
        }

        Win32InputHelper.FocusWindow(regWin);
        await Task.Delay(150, ct);

        var codeBox = Win32InputHelper.FindEditBoxesRightOfLabel(regWin, "요양기관번호").FirstOrDefault()
                      ?? Win32InputHelper.FindEditBoxesRightOfLabel(regWin, "요양기관기호").FirstOrDefault();
        var hospBox = Win32InputHelper.FindEditBoxesRightOfLabel(regWin, "병원명").FirstOrDefault();
        var docBox = Win32InputHelper.FindEditBoxesRightOfLabel(regWin, "진료의명").FirstOrDefault();
        var licBox = Win32InputHelper.FindEditBoxesRightOfLabel(regWin, "면허번호").FirstOrDefault();

        if (codeBox is not null && !string.IsNullOrEmpty(rx.ClinicCode))
            await Win32InputHelper.FillEditControlVerifiedAsync(codeBox, rx.ClinicCode, delay, false, ct);
        if (hospBox is not null && !string.IsNullOrEmpty(rx.ClinicName))
            await Win32InputHelper.FillEditControlVerifiedAsync(hospBox, rx.ClinicName, delay, false, ct);
        if (docBox is not null && !string.IsNullOrEmpty(rx.DoctorName))
            await Win32InputHelper.FillEditControlVerifiedAsync(docBox, rx.DoctorName, delay, false, ct);
        if (licBox is not null && !string.IsNullOrEmpty(rx.DoctorLicenseNumber))
            await Win32InputHelper.FillEditControlVerifiedAsync(licBox, rx.DoctorLicenseNumber, delay, false, ct);

        await Task.Delay(150, ct);
        Win32InputHelper.TryInvokeRadioOrButton(regWin, "저장");
        await Task.Delay(700, ct);
        await DismissOptionalDialogsAsync(result, rx.PatientName, ct);

        var searchAgain = Win32InputHelper.FindWindowByTitleKeywords("처방전 발행기관 검색", "발행기관 검색");
        if (searchAgain is not null)
        {
            Win32InputHelper.FocusWindow(searchAgain);
            await Task.Delay(150, ct);
            if (!Win32InputHelper.TryInvokeRadioOrButton(searchAgain, "선택"))
                Win32InputHelper.SendVirtualKey(Win32InputHelper.VK_RETURN);
            await Task.Delay(400, ct);
        }

        result.ExecutedSteps.Add($"신규 요양기관({rx.ClinicCode}) 및 진료의 등록·선택 완료");
        return true;
    }

    private static void SelectRowOnly(AutomationElement row)
    {
        try
        {
            if (row.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var sp))
            {
                ((SelectionItemPattern)sp).Select();
                return;
            }
            if (Win32InputHelper.TryGetNativeWindowRect(row, out var r))
            {
                Win32InputHelper.ClickScreenPoint(r.Left + 40, r.Top + r.Height / 2);
            }
        }
        catch { }
    }

    private static void SelectRowAndConfirm(AutomationElement searchWin, AutomationElement row)
    {
        SelectRowOnly(row);
        if (!Win32InputHelper.TryInvokeRadioOrButton(searchWin, "선택"))
            Win32InputHelper.SendVirtualKey(Win32InputHelper.VK_RETURN);
    }

    private static async Task<bool> HandlePostPatientSearchPopupsAsync(
        AutomationElement mainWindow,
        PrescriptionData rx,
        int delay,
        AutomationResult result,
        CancellationToken ct)
    {
        // Poll up to 700ms for 고객검색 — break IMMEDIATELY if 수진자 자격조회 or 야간할증 popup already opened!
        AutomationElement? searchWin = null;
        for (int i = 0; i < 14; i++)
        {
            await Task.Delay(50, ct);
            searchWin = Win32InputHelper.FindWindowByTitleKeywords("고객검색");
            if (searchWin is not null) break;

            if (Win32InputHelper.FindWindowByTitleKeywords("수진자", "자격조회", "자격 조회", "의료급여 자격") is not null ||
                FindNhisAlertWindow() is not null)
            {
                break;
            }
        }

        if (searchWin is not null)
        {
            Win32InputHelper.FocusWindow(searchWin);
            await Task.Delay(120, ct);

            // Inspect ONLY the top "고객" grid rows in 고객검색 (excluding bottom 가족관계 grid!)
            // Verify BOTH exact patient name AND RRN front 6 digits (prevents selecting a wrong homonym!)
            var matchedRows = CollectCustomerSearchNameMatches(searchWin, rx.PatientName);
            var exactMatch = FindExactPatientRowByRrn(matchedRows, rx.RrnFront);

            bool hasFullRrn = rx.RrnFront.Length == 6 && rx.RrnBack.Length == 7;

            if (exactMatch.Row is not null)
            {
                SelectRowAndConfirm(searchWin, exactMatch.Row);
                await Task.Delay(150, ct);
                result.ExecutedSteps.Add($"기존 등록 환자 정확 일치 선택 완료 (고객검색)");
            }
            else if (hasFullRrn)
            {
                // Either brand-new patient (0 rows) OR homonym(s) with different RRN(s) ->
                // Follow exact pharmacist workflow:
                // 고객등록(Ins) -> 고객관리 (고객명 확인, 주민번호 6+7 + Enter) -> 수진자 자격조회 [정보적용(A)]
                // -> 저장(F12) -> "저장이 완료되었습니다." [확인] -> 닫기(ESC)
                // -> 고객검색에서 방금 등록된 환자 행 선택(Enter) -> 수진자 자격조회 [정보적용(A)]
                string reason = matchedRows.Count > 0 ? $"동명이인 {matchedRows.Count}명 중 주민번호 불일치(신규 환자)" : "신규 환자";
                result.ExecutedSteps.Add($"{reason} 감지 → 고객등록(Ins) 자동 진행");

                bool registered = await RunCustomerRegistrationWorkflowAsync(searchWin, rx, delay, result, ct);
                if (!registered)
                {
                    return false;
                }
            }
            else if (matchedRows.Count == 0)
            {
                result.Warnings.Add("신규 환자(또는 성명 일치 환자 없음)이나 처방전에 주민번호 13자리가 없어 자동 등록을 건너뛰었습니다. 유팜 고객검색에서 직접 확인해 주세요.");
                return false;
            }
            else
            {
                result.Warnings.Add($"고객검색에 동명이인 {matchedRows.Count}명이 있으나 처방전에 주민번호가 없어 오선택 방지를 위해 자동 선택하지 않았습니다. 유팜에서 직접 선택해 주세요.");
                return false;
            }
        }

        // Fast poll (every 80ms, up to ~1.4s) for U Pharm night-surcharge dialog & NHIS 수진자 자격 조회 popup
        // (night dialog appears first, then NHIS lookup opens right after clicking [예]!)
        for (int waitTick = 0; waitTick < 18; waitTick++)
        {
            var outcome = await DismissOptionalDialogsAsync(result, rx.PatientName, ct);
            if (outcome.StopForPharmacist) return false;
            if (outcome.NhisHandled) break;
            await Task.Delay(80, ct);
        }

        // 2026-12-11 약사님: 새 환자 이름의 앞 두 글자가 기존 고객과 같으면(예: 새 환자 '류영' / 기존 '류영희')
        // 이름 칸 아래 목록만 뜨고 엔터를 쳐도 고객검색(고객등록)으로 가지 않는다.
        // 이때는 오른쪽 바의 [고객등록]을 눌러 같은 흐름(이름 → 주민번호 → 수신자조회 아이콘 → 저장)으로 등록한다.
        if (searchWin is null && rx.RrnFront.Length == 6)
        {
            string? loadedFront = ReadMainRrnFront(mainWindow);
            if (loadedFront is null)
            {
                // 주민번호 칸을 못 찾으면 이미 등록된 환자를 중복 등록할 위험이 있어 아무것도 하지 않는다.
                result.ExecutedSteps.Add("처방조제 화면 주민번호 칸을 읽지 못해 신규 등록 여부 확인은 건너뜀");
            }
            else if (loadedFront != rx.RrnFront)
            {
                if (rx.RrnBack.Length != 7)
                {
                    result.Warnings.Add("유팜에서 이 환자를 찾지 못했는데 처방전에 주민번호 13자리가 없어 자동 등록하지 않았습니다. 유팜에서 직접 확인해 주세요.");
                    return false;
                }
                result.ExecutedSteps.Add(loadedFront.Length == 0
                    ? "이름 조회로 환자가 올라오지 않음(앞 글자가 같은 기존 고객 목록만 뜸) → 오른쪽 [고객등록]으로 신규 등록"
                    : "이름 조회로 다른 고객이 올라옴(주민번호 다름) → 오른쪽 [고객등록]으로 신규 등록");

                bool registered = await RunCustomerRegistrationWorkflowAsync(mainWindow, rx, delay, result, ct);
                if (!registered) return false;

                // 등록 뒤 처방조제 화면에 이 환자가 올라왔는지 확인
                string after = string.Empty;
                for (int i = 0; i < 20; i++)
                {
                    var o = await DismissOptionalDialogsAsync(result, rx.PatientName, ct);
                    if (o.StopForPharmacist) return false;
                    after = ReadMainRrnFront(mainWindow) ?? string.Empty;
                    if (after == rx.RrnFront) break;
                    await Task.Delay(100, ct);
                }
                if (after != rx.RrnFront)
                {
                    result.Warnings.Add("고객등록은 했지만 처방조제 화면에 이 환자가 올라온 것을 확인하지 못해 멈췄습니다. 유팜에서 환자를 고른 뒤 나머지를 입력해 주세요.");
                    return false;
                }
                result.ExecutedSteps.Add("신규 등록한 환자가 처방조제 화면에 올라온 것 확인");
            }
        }

        return true;
    }

    /// <summary>
    /// 처방조제 화면의 교부일자(교부번호(G) 오른쪽 날짜 칸)를 처방전 날짜로 바꾼다.
    /// 날짜 칸을 확실히 찾고(날짜 선택 컨트롤), 넣은 뒤 다시 읽어 맞는지 확인한다. 안 맞으면 약사님께 알린다.
    /// </summary>
    private static async Task SetIssueDateAsync(AutomationElement window, AutomationElement? issueEdit, PrescriptionData rx, AutomationResult result, CancellationToken ct)
    {
        if (!DateTime.TryParseExact(rx.IssueDate, "yyyy-MM-dd", null, System.Globalization.DateTimeStyles.None, out var date))
        {
            result.Warnings.Add("처방전에서 교부일자를 읽지 못해 유팜 날짜(오늘)를 그대로 두었습니다. 교부일자를 확인해 주세요.");
            return;
        }
        if (date > DateTime.Today || date < DateTime.Today.AddDays(-30))
        {
            result.Warnings.Add($"읽은 교부일자({date:yyyy-MM-dd})가 이상해 넣지 않았습니다. 교부일자를 확인해 주세요.");
            return;
        }

        // 날짜 칸은 '제' 칸(txt교부번호) 바로 왼쪽, 같은 줄에 있는 넓은 날짜 선택 칸이다(2026-12-11: 폭이 넓어 예전 방식으로는 못 찾고 넘어갔음).
        if (issueEdit is null || !Win32InputHelper.TryGetNativeWindowRect(issueEdit, out var issueRect))
        {
            result.Warnings.Add($"유팜 교부번호 칸을 못 찾아 교부일자도 넣지 못했습니다. 교부일자를 {date:yyyy-MM-dd}로 직접 바꿔 주세요.");
            return;
        }
        var (hwnd, rect, _) = Win32InputHelper.FindDateTimePickerLeftOf(window, issueRect);
        if (hwnd == IntPtr.Zero)
        {
            result.Warnings.Add($"유팜 교부일자 칸을 찾지 못했습니다. 교부일자를 {date:yyyy-MM-dd}로 직접 바꿔 주세요.");
            return;
        }

        bool Matches()
        {
            string digits = new string(Win32InputHelper.GetCrossProcessText(hwnd).Where(char.IsDigit).ToArray());
            // 날짜 칸 표시 방식이 달라도(2026-12-12 / 26.12.12 / 2026년 12월 12일) 같은 날짜로 본다
            return digits == $"{date:yyyy}{date:MM}{date:dd}" || digits == $"{date:yyyy}{date.Month}{date.Day}" ||
                   digits == $"{date:yy}{date:MM}{date:dd}" || digits == $"{date:yy}{date.Month}{date.Day}";
        }

        if (Matches()) { result.ExecutedSteps.Add($"교부일자 {date:yyyy-MM-dd} (유팜과 같음)"); return; }

        // 약사님 방법(2026-12-11 영상): 날짜 칸 오른쪽 달력 단추를 눌러 달력을 펼친 뒤 날짜를 고른다.
        // 달력은 오늘에 맞춰 열리므로 왼쪽 화살표를 (오늘 - 교부일) 번 눌러 하루씩 앞으로 간 뒤 엔터로 고른다.
        if (rect.Width < 40)
        {
            result.Warnings.Add($"유팜 교부일자 칸 위치를 몰라 넣지 못했습니다. 교부일자를 {date:yyyy-MM-dd}로 직접 바꿔 주세요.");
            return;
        }
        // 약사님 방법 2(2026-12-12 영상, 더 쉬움): 날짜 칸의 '년' 자리를 누르고 숫자를 친다 → 오른쪽 화살표로 '월', '일' 자리로 넘어가며 친다.
        // 달이 달라도(오늘 12월, 교부일 11월) 달력을 넘길 필요가 없다.
        async Task TypeDigitsAsync(string digits)
        {
            foreach (char ch in digits)
            {
                Win32InputHelper.SendVirtualKey((ushort)(0x30 + (ch - '0')));
                await Task.Delay(25, ct);
            }
        }
        Win32InputHelper.ClickScreenPoint(rect.Left + 14, rect.Top + rect.Height / 2);
        await Task.Delay(120, ct);
        await TypeDigitsAsync($"{date:yyyy}");
        Win32InputHelper.SendVirtualKey(Win32InputHelper.VK_RIGHT);
        await Task.Delay(40, ct);
        await TypeDigitsAsync($"{date:MM}");
        Win32InputHelper.SendVirtualKey(Win32InputHelper.VK_RIGHT);
        await Task.Delay(40, ct);
        await TypeDigitsAsync($"{date:dd}");
        Win32InputHelper.SendVirtualKey(Win32InputHelper.VK_RIGHT); // 친 숫자를 확정
        await Task.Delay(200, ct);
        if (Matches()) { result.ExecutedSteps.Add($"교부일자를 {date:yyyy-MM-dd}로 입력 (날짜 칸에 직접)"); return; }

        // 직접 치기가 안 됐으면 달력으로(약사님 방법 1)
        uint pid = Win32InputHelper.GetProcessIdOf(hwnd);
        Win32InputHelper.ClickScreenPoint(rect.Right - 12, rect.Top + rect.Height / 2);
        IntPtr cal = IntPtr.Zero;
        for (int i = 0; i < 10 && cal == IntPtr.Zero; i++)
        {
            await Task.Delay(100, ct);
            // 달력은 'DropDown'이라는 창 안에 들어 있어 창 이름으로는 못 찾았다(12-12: 달력이 열렸는데 '안 열림'으로 넘어감) → 날짜 칸에 직접 물어본다.
            cal = Win32InputHelper.GetDroppedMonthCal(hwnd);
            if (cal == IntPtr.Zero) cal = Win32InputHelper.FindVisibleTopLevelByClass("MonthCal", pid);
            if (cal == IntPtr.Zero) cal = Win32InputHelper.FindVisibleTopLevelByClass("DropDown", pid);
        }
        if (cal == IntPtr.Zero)
        {
            result.Warnings.Add($"교부일자 달력이 열리지 않아 넣지 못했습니다. 교부일자를 {date:yyyy-MM-dd}로 직접 바꿔 주세요.");
            return;
        }
        // 달력은 지금 날짜 칸의 날짜에 맞춰 열린다(직접 치다 일부만 바뀌었을 수 있어 칸의 날짜를 다시 읽는다)
        var shown = DateTime.Today;
        {
            string d = new string(Win32InputHelper.GetCrossProcessText(hwnd).Where(char.IsDigit).ToArray());
            if (d.Length == 8 && DateTime.TryParseExact(d, "yyyyMMdd", null, System.Globalization.DateTimeStyles.None, out var cur)) shown = cur;
        }
        int back = (shown - date).Days;
        for (int i = 0; i < -back && i < 40; i++)
        {
            Win32InputHelper.SendVirtualKey(Win32InputHelper.VK_RIGHT);
            await Task.Delay(30, ct);
        }
        for (int i = 0; i < back; i++)
        {
            Win32InputHelper.SendVirtualKey(Win32InputHelper.VK_LEFT);
            await Task.Delay(30, ct);
        }
        Win32InputHelper.SendVirtualKey(Win32InputHelper.VK_RETURN);
        await Task.Delay(250, ct);

        if (Matches()) result.ExecutedSteps.Add($"교부일자를 {date:yyyy-MM-dd}로 입력");
        else result.Warnings.Add($"교부일자를 {date:yyyy-MM-dd}로 바꾸지 못했습니다(지금: {Win32InputHelper.GetCrossProcessText(hwnd)}). 직접 바꿔 주세요.");
    }

    /// <summary>처방조제 화면 왼쪽 '주민번호' 앞 칸의 숫자(칸은 있는데 비었으면 빈 글자, 칸을 못 찾으면 null).</summary>
    private static string? ReadMainRrnFront(AutomationElement mainWindow)
    {
        try
        {
            var (hwnd, _, _) = Win32InputHelper.FindControlRightOfLabelFast(
                mainWindow, "주민번호", maxVertDelta: 16, maxHorizDist: 140,
                excludeLabelKeyword: "보호자", preferLeftHalf: true);
            if (hwnd == IntPtr.Zero) return null;
            string digits = new string(Win32InputHelper.GetCrossProcessText(hwnd).Where(char.IsDigit).ToArray());
            return digits.Length >= 6 ? digits[..6] : string.Empty;
        }
        catch { return null; }
    }

    private static List<(AutomationElement Row, string RowText)> CollectCustomerSearchNameMatches(
        AutomationElement searchWin,
        string patientName)
    {
        var matchedRows = new List<(AutomationElement Row, string RowText)>();
        if (string.IsNullOrWhiteSpace(patientName)) return matchedRows;

        double maxRowTop = double.MaxValue;
        if (Win32InputHelper.TryGetNativeWindowRect(searchWin, out var winRect) && winRect.Height > 200)
        {
            // Top "고객" grid sits in upper ~58% of 고객검색; bottom ~40% is "가족관계" grid
            maxRowTop = winRect.Top + winRect.Height * 0.58;
        }

        try
        {
            var rows = searchWin.FindAll(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.DataItem));
            foreach (AutomationElement row in rows)
            {
                try
                {
                    var rr = row.Current.BoundingRectangle;
                    if (!rr.IsEmpty && rr.Top > maxRowTop) continue;

                    var parts = new List<string>();
                    string rName = row.Current.Name ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(rName)) parts.Add(rName);

                    var cells = row.FindAll(TreeScope.Children, System.Windows.Automation.Condition.TrueCondition);
                    foreach (AutomationElement cell in cells)
                    {
                        try
                        {
                            string v = cell.Current.Name ?? string.Empty;
                            if (cell.TryGetCurrentPattern(ValuePattern.Pattern, out var vp))
                            {
                                string pv = ((ValuePattern)vp).Current.Value ?? string.Empty;
                                if (!string.IsNullOrWhiteSpace(pv)) v = pv;
                            }
                            if (!string.IsNullOrWhiteSpace(v)) parts.Add(v);
                        }
                        catch { }
                    }

                    string combined = string.Join(" ", parts);
                    if (combined.Contains(patientName.Trim(), StringComparison.Ordinal))
                    {
                        matchedRows.Add((row, combined));
                    }
                }
                catch { }
            }
        }
        catch { }

        return matchedRows;
    }

    private static (AutomationElement? Row, string RowText) FindExactPatientRowByRrn(
        List<(AutomationElement Row, string RowText)> matchedRows,
        string rrnFront)
    {
        if (matchedRows.Count == 0) return default;

        if (rrnFront.Length == 6)
        {
            // Check exact 6-digit RRN front (e.g. "900101") or hyphenated birthdate ("90-01-01")
            string yy = rrnFront[..2], mm = rrnFront.Substring(2, 2), dd = rrnFront.Substring(4, 2);
            string dashed = $"{yy}-{mm}-{dd}";

            var hit = matchedRows.FirstOrDefault(r =>
                r.RowText.Contains(rrnFront, StringComparison.Ordinal) ||
                r.RowText.Contains(dashed, StringComparison.Ordinal));
            if (hit.Row is not null) return hit;

            // If we have 1 row with the same name, check whether that row displays a DIFFERENT RRN/birthdate!
            // If it DOES show a different RRN -> NOT a match (new patient homonym!).
            if (matchedRows.Count == 1)
            {
                bool rowShowsAnyRrn = System.Text.RegularExpressions.Regex.IsMatch(
                    matchedRows[0].RowText, @"\b\d{6}\b|\b\d{2,4}-\d{2}-\d{2}\b");
                return rowShowsAnyRrn ? default : matchedRows[0];
            }

            return default;
        }

        // No RRN on prescription -> safe only when there is strictly 1 unique patient with that name
        return matchedRows.Count == 1 ? matchedRows[0] : default;
    }

    /// <summary>
    /// Exact U Pharm new-patient registration workflow (including homonyms with different RRNs):
    /// 1) Click 고객등록(Ins) on 고객검색
    /// 2) In 고객관리: verify 고객명(*), type 주민번호(앞6 + 뒤7) + Enter
    /// 3) Handle auto-opened 수진자 자격조회 -> [정보적용(A)] (or pause if mismatch alert)
    /// 4) Click 저장(F12) in 고객관리 -> click [확인] on "저장이 완료되었습니다." -> click 닫기(ESC)
    /// 5) Back in 고객검색: select newly registered row matching Name + RrnFront -> click 선택(Enter)
    /// </summary>
    private static async Task<bool> RunCustomerRegistrationWorkflowAsync(
        AutomationElement searchWin,
        PrescriptionData rx,
        int delay,
        AutomationResult result,
        CancellationToken ct)
    {
        // Step 1: Click "고객등록(Ins)" — explicitly EXCLUDE "빠른고객등록"!
        Win32InputHelper.FocusWindow(searchWin);
        await Task.Delay(50, ct);
        if (!Win32InputHelper.TryClickChildButtonFast(searchWin, "고객등록(Ins)") &&
            !Win32InputHelper.TryClickChildButtonFast(searchWin, "고객등록", excludeKeyword: "빠른") &&
            !Win32InputHelper.TryInvokeRadioOrButton(searchWin, "고객등록", excludeKeyword: "빠른"))
        {
            Win32InputHelper.SendVirtualKey(Win32InputHelper.VK_INSERT);
        }

        // Poll up to 1.2s (fast 40ms ticks) for "고객관리" window (or "고객등록")
        AutomationElement? regWin = null;
        for (int i = 0; i < 30; i++)
        {
            await Task.Delay(40, ct);
            regWin = Win32InputHelper.FindWindowByTitleKeywords("고객관리", "고객등록");
            if (regWin is not null) break;
        }

        if (regWin is null)
        {
            result.Warnings.Add("유팜 '고객관리(신규등록)' 창을 찾지 못했습니다. 유팜에서 직접 등록해 주세요.");
            return false;
        }

        Win32InputHelper.FocusWindow(regWin);
        await Task.Delay(50, ct);

        // Step 2a: Fast ~1ms Win32 lookup for left-column "*이름" (avoids 2s UIA Descendants crawl over DataGridViews!)
        var (nameHwnd, _, _) = Win32InputHelper.FindControlRightOfLabelFast(
            regWin, "이름", maxVertDelta: 16, maxHorizDist: 120,
            excludeLabelKeyword: "보호자", preferLeftHalf: true);
        if (nameHwnd == IntPtr.Zero)
        {
            (nameHwnd, _, _) = Win32InputHelper.FindControlRightOfLabelFast(
                regWin, "고객명", maxVertDelta: 16, maxHorizDist: 120,
                excludeLabelKeyword: "보호자", preferLeftHalf: true);
        }
        if (nameHwnd != IntPtr.Zero && !string.IsNullOrWhiteSpace(rx.PatientName))
        {
            string curName = Win32InputHelper.GetCrossProcessText(nameHwnd).Trim();
            if (!string.Equals(curName, rx.PatientName.Trim(), StringComparison.Ordinal))
            {
                var nameEl = AutomationElement.FromHandle(nameHwnd);
                await Win32InputHelper.FillEditControlVerifiedAsync(nameEl, rx.PatientName.Trim(), delay, pressEnterAfter: false, ct);
            }
        }

        // Step 2b: Fast ~1ms Win32 lookup for left-column "주민번호" SINGLE masked box (______-_______)
        var (rrnHwnd, rrnRect, _) = Win32InputHelper.FindControlRightOfLabelFast(
            regWin, "주민번호", maxVertDelta: 16, maxHorizDist: 120,
            excludeLabelKeyword: "보호자", preferLeftHalf: true);

        AutomationElement? rrnBox = rrnHwnd != IntPtr.Zero
            ? AutomationElement.FromHandle(rrnHwnd)
            : Win32InputHelper.FindEditBoxesRightOfLabel(
                regWin, "주민번호", maxVerticalDelta: 16, maxHorizontalDistance: 120,
                excludeLabelKeyword: "보호자", preferLeftHalf: true).FirstOrDefault();

        if (rrnBox is null)
        {
            result.Warnings.Add("고객관리 창 좌측에서 '주민번호' 입력칸을 찾지 못했습니다. 직접 입력해 주세요.");
            return false;
        }

        await Win32InputHelper.FillEditControlVerifiedAsync(rrnBox, $"{rx.RrnFront}{rx.RrnBack}", delay, pressEnterAfter: false, ct);

        // Step 2c: Click the red heart NHIS lookup icon button immediately to the right of the 주민번호 box!
        await Task.Delay(40, ct);
        if (rrnRect.Width > 0 || Win32InputHelper.TryGetNativeWindowRect(rrnBox, out rrnRect))
        {
            Win32InputHelper.ClickIconButtonRightOfRectFast(regWin, rrnRect);
        }
        else
        {
            Win32InputHelper.SendVirtualKey(Win32InputHelper.VK_RETURN);
        }

        // Step 3: Poll up to 2.5s for NHIS 수진자 자격조회 popup -> auto-click [정보적용(A)] (or wait for pharmacist if error)
        for (int tick = 0; tick < 25; tick++)
        {
            await Task.Delay(80, ct);
            await HandleFamilyLinkPopupIfOpenAsync(result, ct);
            var nhisOutcome = await DismissOptionalDialogsAsync(result, rx.PatientName, ct);
            if (nhisOutcome.StopForPharmacist) return false;
            if (nhisOutcome.NhisHandled) break;
        }

        await HandleFamilyLinkPopupIfOpenAsync(result, ct);

        // Step 4: Click 저장(F12) in 고객관리
        if (!Win32InputHelper.IsWindowAlive(regWin))
        {
            regWin = Win32InputHelper.FindWindowByTitleKeywords("고객관리", "고객등록");
        }
        if (regWin is not null)
        {
            Win32InputHelper.FocusWindow(regWin);
            await Task.Delay(60, ct);

            if (!Win32InputHelper.TryClickChildButtonFast(regWin, "저장") &&
                !Win32InputHelper.TryInvokeRadioOrButton(regWin, "저장"))
            {
                Win32InputHelper.SendVirtualKey(Win32InputHelper.VK_F12);
            }

            // Wait up to 2.0s for "가족묶기" popup OR "저장이 완료되었습니다." confirmation popup -> handle both cleanly!
            for (int tick = 0; tick < 28; tick++)
            {
                await Task.Delay(70, ct);
                if (await HandleFamilyLinkPopupIfOpenAsync(result, ct))
                {
                    continue;
                }

                var saveAlert = FindNhisAlertWindow();
                if (saveAlert is null) continue;

                var alertEl = AutomationElement.FromHandle(saveAlert.Handle);
                Win32InputHelper.FocusWindow(alertEl);
                await Task.Delay(35, ct);
                string alertText = Win32InputHelper.ReadChildWindowsTextFast(alertEl);
                if (string.IsNullOrWhiteSpace(alertText)) alertText = ReadDialogBodyText(alertEl);

                bool isSuccessAlert = alertText.Contains("완료", StringComparison.OrdinalIgnoreCase) ||
                                      alertText.Contains("저장되었", StringComparison.OrdinalIgnoreCase) ||
                                      alertText.Contains("등록되었", StringComparison.OrdinalIgnoreCase);

                if (isSuccessAlert)
                {
                    if (!Win32InputHelper.TryClickChildButtonFast(alertEl, "확인") &&
                        !Win32InputHelper.TryInvokeRadioOrButton(alertEl, "확인"))
                    {
                        Win32InputHelper.SendVirtualKey(Win32InputHelper.VK_RETURN);
                    }
                    await Task.Delay(120, ct);
                    // Check once more if "가족묶기" opens right after "저장이 완료되었습니다."
                    await HandleFamilyLinkPopupIfOpenAsync(result, ct);
                    break;
                }
                else
                {
                    // Unexpected save error/warning (e.g. duplicate RRN) -> stop safely for pharmacist!
                    result.Warnings.Add($"신규 고객 저장 중 유팜 알림이 표시되어 안전하게 중단했습니다: {alertText}");
                    return false;
                }
            }

            // Check one last time for "가족묶기" before closing 고객관리
            await HandleFamilyLinkPopupIfOpenAsync(result, ct);

            // Step 5: Close 고객관리 via 닫기(ESC)
            if (Win32InputHelper.IsWindowAlive(regWin))
            {
                Win32InputHelper.FocusWindow(regWin);
                await Task.Delay(50, ct);
                if (!Win32InputHelper.TryClickChildButtonFast(regWin, "닫기") &&
                    !Win32InputHelper.TryInvokeRadioOrButton(regWin, "닫기"))
                {
                    Win32InputHelper.SendVirtualKey(Win32InputHelper.VK_ESCAPE);
                }
                await WaitForWindowCloseOrAlertAsync(regWin, 500, ct);
            }
        }

        // Step 6: Back in 고객검색 -> select the newly registered patient row matching Name + RrnFront -> 선택(Enter)
        AutomationElement? searchAgain = null;
        for (int i = 0; i < 12; i++)
        {
            searchAgain = Win32InputHelper.FindWindowByTitleKeywords("고객검색");
            if (searchAgain is not null) break;
            await Task.Delay(80, ct);
        }

        if (searchAgain is not null)
        {
            Win32InputHelper.FocusWindow(searchAgain);
            await Task.Delay(120, ct);

            var refreshedRows = CollectCustomerSearchNameMatches(searchAgain, rx.PatientName);
            var newExact = FindExactPatientRowByRrn(refreshedRows, rx.RrnFront);
            if (newExact.Row is not null)
            {
                SelectRowAndConfirm(searchAgain, newExact.Row);
            }
            else
            {
                // Newly registered row is highlighted by default in 고객검색
                if (!Win32InputHelper.TryClickChildButtonFast(searchAgain, "선택") &&
                    !Win32InputHelper.TryInvokeRadioOrButton(searchAgain, "선택"))
                {
                    Win32InputHelper.SendVirtualKey(Win32InputHelper.VK_RETURN);
                }
            }

            await Task.Delay(150, ct);
        }

        result.ExecutedSteps.Add("신규 고객등록(고객관리 저장 → 닫기) 및 고객검색 선택 완료");
        return true;
    }

    /// <summary>
    /// Automatically handles U Pharm's "가족묶기" popup during new patient registration:
    /// Clicks 저장(F12) -> clicks [예] on "현재 리스트에 있는 모든 고객을 가족으로 묶으시겠습니까?" -> confirms any completion alert.
    /// </summary>
    private static async Task<bool> HandleFamilyLinkPopupIfOpenAsync(
        AutomationResult? result,
        CancellationToken ct)
    {
        var famWin = Win32InputHelper.FindWindowByTitleKeywords("가족묶기");
        if (famWin is null) return false;

        Win32InputHelper.FocusWindow(famWin);
        await Task.Delay(50, ct);

        if (!Win32InputHelper.TryClickChildButtonFast(famWin, "저장") &&
            !Win32InputHelper.TryInvokeRadioOrButton(famWin, "저장"))
        {
            Win32InputHelper.SendVirtualKey(Win32InputHelper.VK_F12);
        }

        // Wait up to 2.0s for "현재 리스트에 있는 모든 고객을 가족으로 묶으시겠습니까?" -> click [예]
        bool clickedYes = false;
        for (int tick = 0; tick < 30; tick++)
        {
            await Task.Delay(65, ct);
            var alert = FindNhisAlertWindow();
            if (alert is not null)
            {
                var alertEl = AutomationElement.FromHandle(alert.Handle);
                Win32InputHelper.FocusWindow(alertEl);
                await Task.Delay(35, ct);
                string txt = Win32InputHelper.ReadChildWindowsTextFast(alertEl);
                if (string.IsNullOrWhiteSpace(txt)) txt = ReadDialogBodyText(alertEl);

                if (txt.Contains("가족으로", StringComparison.OrdinalIgnoreCase) ||
                    txt.Contains("묶으시", StringComparison.OrdinalIgnoreCase) ||
                    txt.Contains("가족묶기", StringComparison.OrdinalIgnoreCase))
                {
                    if (!Win32InputHelper.TryClickChildButtonFast(alertEl, "예") &&
                        !Win32InputHelper.TryInvokeRadioOrButton(alertEl, "예"))
                    {
                        Win32InputHelper.SendVirtualKey(Win32InputHelper.VK_RETURN);
                    }
                    clickedYes = true;
                    await Task.Delay(150, ct);
                    continue;
                }

                // Follow-up completion popup ("완료되었습니다" etc.) -> click [확인]
                if (clickedYes && (txt.Contains("완료", StringComparison.OrdinalIgnoreCase) ||
                                   txt.Contains("저장", StringComparison.OrdinalIgnoreCase) ||
                                   txt.Contains("묶", StringComparison.OrdinalIgnoreCase)))
                {
                    if (!Win32InputHelper.TryClickChildButtonFast(alertEl, "확인") &&
                        !Win32InputHelper.TryInvokeRadioOrButton(alertEl, "확인"))
                    {
                        Win32InputHelper.SendVirtualKey(Win32InputHelper.VK_RETURN);
                    }
                    await Task.Delay(120, ct);
                    break;
                }
            }

            if (!Win32InputHelper.IsWindowAlive(famWin))
                break;
        }

        await WaitForWindowCloseOrAlertAsync(famWin, 500, ct);
        result?.ExecutedSteps.Add("가족묶기 팝업 자동 처리 완료 (저장 F12 → 예)");
        return true;
    }

    private sealed record DialogSweepResult(bool ClosedAny, bool StopForPharmacist, bool NhisHandled = false);

    private static NightSurchargeDecision CurrentSurcharge() =>
        SurchargeCalendar.Decide(DateTime.Now, _extraHolidays);

    private static void EnsureNightCheckboxChecked(
        List<(AutomationElement Element, string AutomationId, string ParentId, ControlType ControlType)> controls,
        AutomationResult result)
    {
        try
        {
            var nightBox = controls.FirstOrDefault(c =>
                c.ControlType == ControlType.CheckBox &&
                string.Equals(c.Element.Current.Name?.Trim(), "야간", StringComparison.Ordinal)).Element;

            if (nightBox is null) return;

            if (nightBox.TryGetCurrentPattern(TogglePattern.Pattern, out var tp))
            {
                var toggle = (TogglePattern)tp;
                if (toggle.Current.ToggleState == ToggleState.Off)
                {
                    toggle.Toggle();
                    result.ExecutedSteps.Add("야간할증 체크박스 자동 선택 완료 (평일 18시~09시, 토요일 13시 이후)");
                }
            }
        }
        catch { }
    }

    private static async Task<DialogSweepResult> DismissOptionalDialogsAsync(
        AutomationResult? result,
        string? expectedPatientName = null,
        CancellationToken ct = default)
    {
        bool closedAny = false;
        bool nhisHandled = false;

        for (int attempt = 0; attempt < 5; attempt++)
        {
            if (await HandleFamilyLinkPopupIfOpenAsync(result, ct))
            {
                closedAny = true;
                continue;
            }

            // 1. Check U Pharm modal alerts FIRST (e.g. 야간할증 popup OR a mismatch alert popped on top of 수진자 조회!)
            var topWindows = Win32InputHelper.ListVisibleTopLevelWindows();
            var nhisWin = Win32InputHelper.FindWindowByTitleKeywords("수진자", "자격조회", "자격 조회", "의료급여 자격");

            var alert = topWindows.FirstOrDefault(w =>
                (w.Title.Equals("Upharm System", StringComparison.OrdinalIgnoreCase) ||
                 w.Title.Equals("U pharm System", StringComparison.OrdinalIgnoreCase)) &&
                w.ProcessName.Contains("Upharm", StringComparison.OrdinalIgnoreCase));

            if (alert is null && nhisWin is not null)
            {
                alert = FindNhisAlertWindow();
            }

            if (alert is not null)
            {
                var el = AutomationElement.FromHandle(alert.Handle);
                Win32InputHelper.FocusWindow(el);
                await Task.Delay(50, ct);

                string bodyText = Win32InputHelper.ReadChildWindowsTextFast(el);
                if (string.IsNullOrWhiteSpace(bodyText)) bodyText = ReadDialogBodyText(el);
                bool isNightDialog = bodyText.Contains("야간할증", StringComparison.OrdinalIgnoreCase) ||
                                     bodyText.Contains("야간", StringComparison.OrdinalIgnoreCase);

                // If an alert popped UP WHILE 수진자 자격 조회 is open (e.g. "수진자 조회값이 다릅니다"),
                // do NOT auto-dismiss it — wait until the pharmacist reviews & clicks 정보적용(A)!
                if (!isNightDialog && nhisWin is not null)
                {
                    bool resumed = await WaitForPharmacistOnNhisAsync(nhisWin, result, ct);
                    return new DialogSweepResult(ClosedAny: resumed, StopForPharmacist: !resumed, NhisHandled: resumed);
                }

                if (isNightDialog)
                {
                    var decision = CurrentSurcharge();
                    if (decision == NightSurchargeDecision.AskPharmacist)
                    {
                        // 일요일·공휴일: 약사님이 직접 [예]/[아니오]를 누를 때까지 최대 60초 기다림
                        result?.ExecutedSteps.Add("일요일·공휴일 — 야간할증 팝업은 약사님이 직접 선택해 주세요 (60초 대기)");
                        bool answered = false;
                        for (int wait = 0; wait < 300; wait++)
                        {
                            await Task.Delay(200, ct);
                            if (!Win32InputHelper.IsWindowAlive(el)) { answered = true; break; }
                        }
                        if (!answered)
                        {
                            result?.Warnings.Add("야간할증 팝업에 60초 동안 응답이 없어 자동 입력을 멈췄습니다. 팝업을 선택한 뒤 다시 실행해 주세요.");
                            return new DialogSweepResult(ClosedAny: closedAny, StopForPharmacist: true, NhisHandled: nhisHandled);
                        }
                    }
                    else if (decision == NightSurchargeDecision.Yes)
                    {
                        if (!Win32InputHelper.TryClickChildButtonFast(el, "예") &&
                            !Win32InputHelper.TryInvokeRadioOrButton(el, "예"))
                            Win32InputHelper.SendVirtualKey(Win32InputHelper.VK_RETURN);
                        result?.ExecutedSteps.Add("야간할증 적용 팝업 → [예] 자동 선택 (평일 18시~09시, 토요일 13시 이후)");
                    }
                    else
                    {
                        if (!Win32InputHelper.TryClickChildButtonFast(el, "아니오") &&
                            !Win32InputHelper.TryInvokeRadioOrButton(el, "아니오"))
                            Win32InputHelper.SendVirtualKey(Win32InputHelper.VK_ESCAPE);
                        result?.ExecutedSteps.Add("야간할증 적용 팝업 → [아니오] 자동 선택 (주간)");
                    }
                }
                else
                {
                    if (!Win32InputHelper.TryClickChildButtonFast(el, "아니오") &&
                        !Win32InputHelper.TryInvokeRadioOrButton(el, "아니오"))
                        if (!Win32InputHelper.TryClickChildButtonFast(el, "확인") &&
                            !Win32InputHelper.TryInvokeRadioOrButton(el, "확인"))
                            Win32InputHelper.SendVirtualKey(Win32InputHelper.VK_RETURN);
                }

                await Task.Delay(120, ct);
                closedAny = true;
                continue;
            }

            // 2. Handle "건강보험 공단을 통한 수진자 자격 / 의료급여 자격 조회" window
            if (nhisWin is not null)
            {
                // Fast Win32 EnumChildWindows poll (~1ms/tick instead of 1000ms UIA Descendants scan!)
                string nhisText = string.Empty;
                Win32InputHelper.TopWindowInfo? lateAlert = null;
                bool hasErrorKeyword = false;

                // 2026-12-12 약사님 '정보적용 누르는 시간 단축': 처음 160ms·그 뒤 80ms마다 보던 것을 30ms마다 본다(최대 기다림은 같음).
                var nhisSw = Stopwatch.StartNew();
                bool sawResult = false;
                for (int poll = 0; poll < 45; poll++)
                {
                    await Task.Delay(30, ct);
                    if (!Win32InputHelper.IsWindowAlive(nhisWin))
                    {
                        closedAny = true;
                        nhisHandled = true;
                        nhisWin = null;
                        break;
                    }

                    lateAlert = FindNhisAlertWindow();
                    if (lateAlert is not null) break;

                    nhisText = Win32InputHelper.ReadChildWindowsTextFast(nhisWin);
                    if (string.IsNullOrWhiteSpace(nhisText) && poll == 0)
                    {
                        nhisText = ReadDialogBodyText(nhisWin);
                    }

                    hasErrorKeyword = HasGenuineNhisErrorText(nhisText);
                    if (hasErrorKeyword) break;

                    // Normal result arrived -> exit poll immediately!
                    if (nhisText.Contains("정상적으로", StringComparison.OrdinalIgnoreCase) ||
                        nhisText.Contains("WS-000", StringComparison.OrdinalIgnoreCase) ||
                        nhisText.Contains("현재일자의 자격정보", StringComparison.OrdinalIgnoreCase) ||
                        nhisText.Contains("IWS10001", StringComparison.OrdinalIgnoreCase))
                    {
                        sawResult = true;
                        break;
                    }
                }

                if (nhisWin is null) continue;

                bool hasErrorOrDiff = lateAlert is not null || hasErrorKeyword;
                if (hasErrorOrDiff)
                {
                    // Mismatch/error detected -> WAIT until pharmacist finishes & presses 정보적용(A) (or closes NHIS window)!
                    bool resumed = await WaitForPharmacistOnNhisAsync(nhisWin, result, ct);
                    return new DialogSweepResult(ClosedAny: resumed, StopForPharmacist: !resumed, NhisHandled: resumed);
                }

                // Normal NHIS screen (no mismatch popup/error) -> click 정보적용(A) immediately via <1ms Win32 button rect!
                long resultMs = nhisSw.ElapsedMilliseconds;
                Win32InputHelper.FocusWindow(nhisWin);
                await Task.Delay(15, ct);

                // 1) Fast Win32 child button click on 정보적용(A) (<1ms, non-blocking)
                if (!Win32InputHelper.TryClickChildButtonFast(nhisWin, "정보적용"))
                {
                    TryClickButtonByKeyword(nhisWin, "정보적용");
                }
                await WaitForWindowCloseOrAlertAsync(nhisWin, 260, ct);

                // 2) Fallback: Alt+A shortcut if still open and no alert popped up
                if (Win32InputHelper.IsWindowAlive(nhisWin) && FindNhisAlertWindow() is null)
                {
                    Win32InputHelper.FocusWindow(nhisWin);
                    await Task.Delay(40, ct);
                    Win32InputHelper.SendKeyCombo(Win32InputHelper.VK_MENU, 0x41); // Alt+A
                    await WaitForWindowCloseOrAlertAsync(nhisWin, 240, ct);
                }

                // 3) Fallback: UIA InvokePattern on 정보적용
                if (Win32InputHelper.IsWindowAlive(nhisWin) && FindNhisAlertWindow() is null)
                {
                    Win32InputHelper.TryInvokeRadioOrButton(nhisWin, "정보적용");
                    await WaitForWindowCloseOrAlertAsync(nhisWin, 240, ct);
                }

                // If pressing 정보적용(A) triggered a new mismatch confirmation popup or stayed open, wait for pharmacist!
                var afterApplyAlert = FindNhisAlertWindow();
                if (afterApplyAlert is not null || Win32InputHelper.IsWindowAlive(nhisWin))
                {
                    bool resumed = await WaitForPharmacistOnNhisAsync(nhisWin, result, ct);
                    return new DialogSweepResult(ClosedAny: resumed, StopForPharmacist: !resumed, NhisHandled: resumed);
                }

                result?.ExecutedSteps.Add($"수진자 자격조회 정상 → [정보적용(A)] 자동 클릭 완료 (조회 결과 {(sawResult ? "확인" : "글자 못 읽음")}까지 {resultMs}ms, 누르고 닫힘까지 {nhisSw.ElapsedMilliseconds}ms)");
                closedAny = true;
                nhisHandled = true;
                continue;
            }

            break;
        }
        return new DialogSweepResult(closedAny, StopForPharmacist: false, NhisHandled: nhisHandled);
    }

    /// <summary>
    /// Waits cleanly (up to 120s) while the pharmacist inspects a mismatched NHIS qualification popup
    /// and presses 정보적용(A). As soon as the NHIS window closes, automation automatically resumes!
    /// </summary>
    private static async Task<bool> WaitForPharmacistOnNhisAsync(
        AutomationElement nhisWin,
        AutomationResult? result,
        CancellationToken ct)
    {
        result?.ExecutedSteps.Add("수진자 조회값 차이/팝업 감지 → 약사님이 [정보적용(A)]을 누를 때까지 대기 중...");
        DateTime deadline = DateTime.UtcNow.AddSeconds(120);

        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(300, ct);

            bool nhisStillOpen = Win32InputHelper.IsWindowAlive(nhisWin) ||
                                 Win32InputHelper.FindWindowByTitleKeywords("수진자", "자격조회", "자격 조회", "의료급여 자격") is not null;
            if (!nhisStillOpen)
            {
                await Task.Delay(250, ct);
                result?.ExecutedSteps.Add("약사님 수진자 조회 완료 확인 → 처방 자동 입력 이어서 진행");
                return true;
            }
        }

        result?.Warnings.Add("수진자 자격조회 대기 시간(120초)이 초과되어 자동 입력을 종료했습니다.");
        return false;
    }

    private static async Task WaitForWindowCloseOrAlertAsync(
        AutomationElement targetWin,
        int maxWaitMs,
        CancellationToken ct)
    {
        int elapsed = 0;
        while (elapsed < maxWaitMs)
        {
            await Task.Delay(40, ct);
            elapsed += 40;
            if (!Win32InputHelper.IsWindowAlive(targetWin) || FindNhisAlertWindow() is not null)
                return;
        }
    }

    private static Win32InputHelper.TopWindowInfo? FindNhisAlertWindow()
    {
        return Win32InputHelper.ListVisibleTopLevelWindows().FirstOrDefault(w =>
            w.ProcessName.Contains("Upharm", StringComparison.OrdinalIgnoreCase) &&
            (w.Title.Equals("Upharm System", StringComparison.OrdinalIgnoreCase) ||
             w.Title.Equals("U pharm System", StringComparison.OrdinalIgnoreCase) ||
             w.Title.Equals("알림", StringComparison.OrdinalIgnoreCase) ||
             w.Title.Equals("확인", StringComparison.OrdinalIgnoreCase) ||
             w.Title.Equals("경고", StringComparison.OrdinalIgnoreCase) ||
             w.Title.Equals("안내", StringComparison.OrdinalIgnoreCase) ||
             w.Title.Equals("오류", StringComparison.OrdinalIgnoreCase)));
    }

    private static bool HasGenuineNhisErrorText(string nhisText)
    {
        if (string.IsNullOrWhiteSpace(nhisText)) return false;

        // Strip permanent static form labels on every normal NHIS screen so they never trigger false positives!
        string sanitized = nhisText
            .Replace("자격상실 전산처리일", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("자격상실일", string.Empty, StringComparison.OrdinalIgnoreCase);

        return sanitized.Contains("확인해", StringComparison.OrdinalIgnoreCase) ||
               sanitized.Contains("불일치", StringComparison.OrdinalIgnoreCase) ||
               sanitized.Contains("일치하지", StringComparison.OrdinalIgnoreCase) ||
               sanitized.Contains("다릅니다", StringComparison.OrdinalIgnoreCase) ||
               sanitized.Contains("상이합", StringComparison.OrdinalIgnoreCase) ||
               sanitized.Contains("상이한", StringComparison.OrdinalIgnoreCase) ||
               sanitized.Contains("오류", StringComparison.OrdinalIgnoreCase) ||
               sanitized.Contains("실패", StringComparison.OrdinalIgnoreCase) ||
               sanitized.Contains("존재하지", StringComparison.OrdinalIgnoreCase) ||
               sanitized.Contains("자격상실", StringComparison.OrdinalIgnoreCase) ||
               sanitized.Contains("무자격", StringComparison.OrdinalIgnoreCase) ||
               sanitized.Contains("자격이 없", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryClickButtonByKeyword(AutomationElement root, string keyword)
    {
        try
        {
            var cond = new OrCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Pane));
            var items = root.FindAll(TreeScope.Descendants, cond);
            foreach (AutomationElement el in items)
            {
                try
                {
                    string name = el.Current.Name ?? string.Empty;
                    if (!name.Contains(keyword, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!el.Current.IsEnabled) continue;

                    if (Win32InputHelper.TryGetNativeWindowRect(el, out var nr) && nr.Width > 0 && nr.Height > 0)
                    {
                        Win32InputHelper.ClickScreenPoint(nr.Left + nr.Width / 2, nr.Top + nr.Height / 2);
                        return true;
                    }

                    var br = el.Current.BoundingRectangle;
                    if (!br.IsEmpty && br.Width > 0 && br.Height > 0)
                    {
                        Win32InputHelper.ClickScreenPoint((int)(br.Left + br.Width / 2), (int)(br.Top + br.Height / 2));
                        return true;
                    }
                }
                catch { }
            }
        }
        catch { }
        return false;
    }

    private static string ReadDialogBodyText(AutomationElement dialog)
    {
        try
        {
            var cond = new OrCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Pane));
            var items = dialog.FindAll(TreeScope.Descendants, cond);
            var parts = new List<string>();
            foreach (AutomationElement el in items)
            {
                try
                {
                    string n = el.Current.Name ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(n)) parts.Add(n);
                    if (el.Current.ControlType == ControlType.Edit)
                    {
                        string v = Win32InputHelper.GetElementTextCrossProcess(el);
                        if (!string.IsNullOrWhiteSpace(v)) parts.Add(v);
                    }
                }
                catch { }
            }
            return string.Join(" ", parts);
        }
        catch
        {
            return string.Empty;
        }
    }

    private static bool IsCacheStillLive(
        List<(AutomationElement Element, string AutomationId, string ParentId, ControlType ControlType)> controls)
    {
        var sample = controls.FirstOrDefault(c => c.ParentId.Equals("txt교부번호", StringComparison.OrdinalIgnoreCase)).Element;
        if (sample is null) return false;
        try
        {
            var h = new IntPtr(sample.Current.NativeWindowHandle);
            return h != IntPtr.Zero && Win32InputHelper.IsWindow(h);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 커서를 처방전내역 표 rowIndex번째 줄(0부터) 청구코드 칸에 놓는다. 펼쳐진 목록이 첫 클릭을 먹는 경우가 있어
    /// 확인하면서 최대 5번까지 다시 누른다(기다리는 시간을 점점 늘림). 표 안에 들어간 것이 확인되면 true.
    /// </summary>
    private static async Task<bool> PlaceCursorInGridRowAsync(AutomationElement rxGrid, AutomationElement window, int rowIndex, CancellationToken ct,
        AutomationElement? diseaseEdit = null, AutomationResult? result = null)
    {
        if (IsFocusInside(rxGrid) && !FocusInDiseaseBox()) return true;

        // 약사님 방법(2026-12-10, 영상 '질병분류기호 입력후 엔터 4번'): 질병기호를 1개든 2개든 넣은 뒤
        // 엔터를 4번 치면 아래 처방전내역 표로 내려온다. 한 번 칠 때마다 표에 들어갔는지 확인하고 들어가면 바로 멈춘다.
        if (rowIndex == 0 && diseaseEdit is not null && Win32InputHelper.IsSameProcessForeground(window))
        {
            if (!FocusInDiseaseBox())
            {
                try { diseaseEdit.SetFocus(); } catch { }
                await Task.Delay(100, ct);
            }
            if (FocusInDiseaseBox())
            {
                for (int n = 1; n <= 4; n++)
                {
                    if (!Win32InputHelper.IsSameProcessForeground(window)) break;
                    Win32InputHelper.SendVirtualKey(Win32InputHelper.VK_RETURN);
                    await Task.Delay(200, ct);
                    if (IsFocusInside(rxGrid) && !FocusInDiseaseBox())
                    {
                        result?.ExecutedSteps.Add($"질병기호 칸에서 엔터 {n}번으로 처방전내역 표에 들어감");
                        return true;
                    }
                }
            }
        }

        // 엔터로 안 되면 표 칸을 직접 눌러 옮긴다.
        int[] waits = [150, 250, 400, 600, 900];
        for (int attempt = 0; attempt < waits.Length; attempt++)
        {
            if (!Win32InputHelper.IsSameProcessForeground(window))
            {
                Win32InputHelper.FocusWindow(window);
                await Task.Delay(120, ct);
            }
            var pt = GridRowClickPoint(rxGrid, rowIndex, attempt);
            if (pt is null)
            {
                if (rowIndex > 0) return false; // 그 줄 위치를 모르면 엉뚱한 줄을 누르지 않는다
                try { rxGrid.SetFocus(); } catch { }
                await Task.Delay(waits[attempt], ct);
            }
            else
            {
                if (attempt >= 2) { try { rxGrid.SetFocus(); } catch { } await Task.Delay(60, ct); }
                Win32InputHelper.ClickScreenPoint(pt.Value.X, pt.Value.Y);
                await Task.Delay(waits[attempt], ct);
            }
            if (IsFocusInside(rxGrid) && !FocusInDiseaseBox()) return true;
        }
        return false;
    }

    /// <summary>표 rowIndex번째 줄 청구코드 칸 화면 좌표. 첫 줄은 표 위치로, 다음 줄은 UIA 줄 위치로 찾는다.</summary>
    private static (int X, int Y)? GridRowClickPoint(AutomationElement rxGrid, int rowIndex, int attempt)
    {
        if (!Win32InputHelper.TryGetNativeWindowRect(rxGrid, out var gridRect) || gridRect.Width <= 100 || gridRect.Height <= 45)
            return null;
        int x = gridRect.Left + 48 + (attempt % 2) * 12;
        try
        {
            var rows = rxGrid.FindAll(TreeScope.Children, Condition.TrueCondition)
                .Cast<AutomationElement>()
                .Select(e => (Name: e.Current.Name ?? string.Empty, Rect: e.Current.BoundingRectangle))
                .Where(r => !r.Rect.IsEmpty && r.Rect.Height >= 10 && r.Rect.Height <= 60 &&
                            r.Name.StartsWith("Row", StringComparison.OrdinalIgnoreCase) &&
                            !r.Name.Contains("Top", StringComparison.OrdinalIgnoreCase))
                .OrderBy(r => r.Rect.Top)
                .ToList();
            if (rowIndex < rows.Count)
            {
                var rr = rows[rowIndex].Rect;
                int y = (int)(rr.Top + rr.Height / 2);
                // UIA 좌표와 창 좌표가 어긋나면(화면 배율) 엉뚱한 줄을 누를 수 있으니, 표 안쪽에 맞을 때만 쓴다
                if (y > gridRect.Top && y < gridRect.Bottom && rr.Left >= gridRect.Left - 4 && rr.Left < gridRect.Left + 80) return (x, y);
            }
        }
        catch { }
        if (rowIndex == 0) return (x, gridRect.Top + 42 + (attempt % 2) * 6);
        return null;
    }

    /// <summary>커서가 질병기호 칸(tbl질병기호) 안에 있는지.</summary>
    private static bool FocusInDiseaseBox()
    {
        try
        {
            var cur = AutomationElement.FocusedElement;
            for (int i = 0; i < 4 && cur is not null; i++)
            {
                if ((cur.Current.AutomationId ?? string.Empty).Equals("tbl질병기호", StringComparison.OrdinalIgnoreCase)) return true;
                cur = TreeWalker.ControlViewWalker.GetParent(cur);
            }
        }
        catch { }
        return false;
    }

    /// <summary>지금 키보드 커서(포커스)가 container 안(자신 또는 그 아래)에 있는지.</summary>
    private static bool IsFocusInside(AutomationElement container)
    {
        try
        {
            var focused = AutomationElement.FocusedElement;
            if (focused is null) return false;
            var walker = TreeWalker.RawViewWalker;
            var cur = focused;
            for (int i = 0; i < 8 && cur is not null; i++)
            {
                if (System.Windows.Automation.Automation.Compare(cur, container)) return true;
                cur = walker.GetParent(cur);
            }

            // 셀 편집 상자가 UIA 부모로 이어지지 않는 경우: 창 핸들로 확인
            IntPtr gridH = new(container.Current.NativeWindowHandle);
            IntPtr focH = new(focused.Current.NativeWindowHandle);
            if (gridH != IntPtr.Zero && focH != IntPtr.Zero)
                return focH == gridH || IsChild(gridH, focH);
        }
        catch { }
        return false;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool IsChild(IntPtr hWndParent, IntPtr hWnd);

    private static AutomationElement? FindTopPrescriptionGrid(
        List<(AutomationElement Element, string AutomationId, string ParentId, ControlType ControlType)> controls)
    {
        var candidates = new List<(AutomationElement El, int Top)>();
        foreach (var c in controls)
        {
            if (c.ControlType != ControlType.Table) continue;
            string name = string.Empty;
            try { name = c.Element.Current.Name ?? string.Empty; } catch { }
            if (!name.Equals("DataGridView", StringComparison.OrdinalIgnoreCase)) continue;

            if (Win32InputHelper.TryGetNativeWindowRect(c.Element, out var r) && r.Width >= 400 && r.Height >= 60)
                candidates.Add((c.Element, r.Top));
        }

        return candidates.OrderBy(c => c.Top).Select(c => c.El).FirstOrDefault();
    }

    private static void BuildDryRunPlan(PrescriptionData rx, AutomationResult result)
    {
        result.TargetWindowTitle = "[DRY-RUN] U Pharm System (고속 탐색 + DPI 안전 모드)";
        result.ExecutedSteps.Add("1. 단일 고속 탐색(웹뷰 제외)으로 유팜 컨트롤 즉시 확보 (~0.1초)");
        result.ExecutedSteps.Add("2. 좌측 pnl이름 + Enter → 기존환자 선택 / 신규환자 고객등록(F2)");
        result.ExecutedSteps.Add($"3. txt교부번호({rx.IssueNumber}) → txt기관기호({rx.ClinicCode}) → 처방의료인·면허번호 → tbl질병기호 입력 (마우스 미이동)");
        result.ExecutedSteps.Add($"4. 처방전내역 표에 9자리 청구코드 + Enter → 1회투 → 투여횟 → 투약일 → 실소모(빈 Enter) {rx.Drugs.Count}종 입력");
        result.ExecutedSteps.Add("5. 처방내용적용(F5) 실행 후 약사님 검수 대기 (저장 F12 자동 미실행)");
    }
}
