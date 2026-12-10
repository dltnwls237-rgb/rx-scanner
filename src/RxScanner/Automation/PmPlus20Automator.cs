using System.Windows.Automation;
using RxScanner.Models;

namespace RxScanner.Automation;

/// <summary>
/// Automates prescription entry into PMPLUS20 (PM+20, 약학정보원).
/// Matches the PMPLUS20 '처방조제' layout:
/// - 상단 보험종별 라디오 (건강보험/의료급여/산재보험/자동차보험/기타)
/// - 환자정보 (환자이름 + 주민번호 앞/뒤, 교부번호)
/// - 처방정보 (발행의사, 발행기관, 사용기간, 질병기호 5칸)
/// - 약품입력 (약품명/코드 -> 투약량 -> 횟수 -> 일수 -> Enter 추가)
/// SAFETY: Never presses 완료(F12) automatically. Pharmacist always reviews and saves manually.
/// </summary>
public sealed class PmPlus20Automator : IPharmacyAutomator
{
    public string ProgramId => "pmplus20";
    public string DisplayName => "PM+20 (PMPLUS20)";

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

        var window = Win32InputHelper.FindWindowByTitleKeywords("PMPLUS20", "PM+20", "PMPLUS");
        if (window is null)
        {
            result.ErrorMessage = "실행 중인 PM+20(PMPLUS20) 창을 찾지 못했습니다. PM+20 '처방조제' 화면을 열어주세요.";
            return result;
        }

        result.TargetWindowTitle = window.Current.Name ?? "PMPLUS20";
        if (!Win32InputHelper.FocusWindow(window))
        {
            result.Warnings.Add("PM+20 창 포커스 전환에 실패했습니다. RxScanner를 관리자 권한으로 실행해야 할 수 있습니다.");
        }

        int delay = settings.KeystrokeDelayMs;
        await Task.Delay(delay * 2, ct);
        var overrides = settings.PmPlus20ControlMap;

        // 1. Insurance Type RadioButton
        if (!string.IsNullOrEmpty(rx.InsuranceType))
        {
            if (Win32InputHelper.TryInvokeRadioOrButton(window, rx.InsuranceType))
            {
                result.ExecutedSteps.Add($"보험종별({rx.InsuranceType}) 선택 완료");
                await Task.Delay(delay, ct);
            }
        }

        // 2. Patient Name + RRN Front + RRN Back (3 boxes in a row next to "환자이름")
        var patientRowEdits = Win32InputHelper.FindEditBoxesRightOfLabel(window, "환자이름", maxHorizontalDistance: 380);
        if (!string.IsNullOrEmpty(rx.PatientName))
        {
            var nameEdit = Win32InputHelper.FindByOverrideOrId(window, overrides, "PatientName", "txtPatName", "txtCustName")
                           ?? patientRowEdits.ElementAtOrDefault(0);
            if (nameEdit is not null && await Win32InputHelper.SetEditTextAsync(nameEdit, rx.PatientName, delay, false, ct))
                result.ExecutedSteps.Add("환자이름 입력 완료");
        }

        if (!string.IsNullOrEmpty(rx.RrnFront))
        {
            var rrn1 = Win32InputHelper.FindByOverrideOrId(window, overrides, "RrnFront", "txtJumin1", "txtRrn1")
                       ?? patientRowEdits.ElementAtOrDefault(1);
            var rrn2 = Win32InputHelper.FindByOverrideOrId(window, overrides, "RrnBack", "txtJumin2", "txtRrn2")
                       ?? patientRowEdits.ElementAtOrDefault(2);

            if (rrn1 is not null)
            {
                await Win32InputHelper.SetEditTextAsync(rrn1, rx.RrnFront, delay, false, ct);
                if (rrn2 is not null && !string.IsNullOrEmpty(rx.RrnBack))
                {
                    await Win32InputHelper.SetEditTextAsync(rrn2, rx.RrnBack, delay, true, ct);
                    result.ExecutedSteps.Add("주민등록번호(앞/뒤) 입력 완료");
                }
                else
                {
                    result.ExecutedSteps.Add("주민등록번호 앞자리 입력 완료");
                }
            }
        }

        // 3. Issue Number (교부번호 - box to the right of date picker)
        if (!string.IsNullOrEmpty(rx.IssueNumber))
        {
            var issueEdit = Win32InputHelper.FindByOverrideOrId(window, overrides, "IssueNumber", "txtIssueNo")
                            ?? Win32InputHelper.FindEditBoxesRightOfLabel(window, "교부번호").LastOrDefault();
            if (issueEdit is not null && await Win32InputHelper.SetEditTextAsync(issueEdit, rx.IssueNumber, delay, false, ct))
                result.ExecutedSteps.Add("교부번호 입력 완료");
        }

        // 4. Doctor (발행의사) & Clinic (발행기관)
        if (!string.IsNullOrEmpty(rx.DoctorLicenseNumber) || !string.IsNullOrEmpty(rx.DoctorName))
        {
            var docEdits = Win32InputHelper.FindEditBoxesRightOfLabel(window, "발행의사");
            var docBox1 = Win32InputHelper.FindByOverrideOrId(window, overrides, "DoctorName", "txtDrName")
                          ?? docEdits.ElementAtOrDefault(0);
            var docBox2 = Win32InputHelper.FindByOverrideOrId(window, overrides, "DoctorLicenseNumber", "txtDrLicNo")
                          ?? docEdits.ElementAtOrDefault(1);

            if (docBox1 is not null && !string.IsNullOrEmpty(rx.DoctorName))
                await Win32InputHelper.SetEditTextAsync(docBox1, rx.DoctorName, delay, false, ct);
            if (docBox2 is not null && !string.IsNullOrEmpty(rx.DoctorLicenseNumber))
                await Win32InputHelper.SetEditTextAsync(docBox2, rx.DoctorLicenseNumber, delay, false, ct);

            if (docBox1 is not null || docBox2 is not null)
                result.ExecutedSteps.Add("발행의사 정보 입력 완료");
        }

        if (!string.IsNullOrEmpty(rx.ClinicCode))
        {
            var clinicEdits = Win32InputHelper.FindEditBoxesRightOfLabel(window, "발행기관");
            var clinicBox = Win32InputHelper.FindByOverrideOrId(window, overrides, "ClinicCode", "txtYkiho", "txtHospCode")
                            ?? clinicEdits.ElementAtOrDefault(0);
            if (clinicBox is not null && await Win32InputHelper.SetEditTextAsync(clinicBox, rx.ClinicCode, delay, pressEnterAfter: true, ct))
                result.ExecutedSteps.Add($"발행기관 요양기관기호({rx.ClinicCode}) 입력 완료");
        }

        // 5. Usage Period (사용기간)
        if (rx.UsagePeriodDays.HasValue)
        {
            var useEdit = Win32InputHelper.FindByOverrideOrId(window, overrides, "UsagePeriod", "txtUseDays")
                          ?? Win32InputHelper.FindEditBoxesRightOfLabel(window, "사용기간").FirstOrDefault();
            if (useEdit is not null && await Win32InputHelper.SetEditTextAsync(useEdit, rx.UsagePeriodDays.Value.ToString(), delay, false, ct))
                result.ExecutedSteps.Add($"사용기간({rx.UsagePeriodDays}일) 입력 완료");
        }

        // 6. Disease Codes (질병기호 - PM+20 has 5 side-by-side boxes!)
        if (rx.DiseaseCodes.Count > 0)
        {
            var disEdits = Win32InputHelper.FindEditBoxesRightOfLabel(window, "질병기호", maxHorizontalDistance: 360);
            int filled = 0;
            for (int i = 0; i < Math.Min(rx.DiseaseCodes.Count, disEdits.Count); i++)
            {
                if (await Win32InputHelper.SetEditTextAsync(disEdits[i], rx.DiseaseCodes[i], delay, false, ct))
                    filled++;
            }
            if (filled > 0)
                result.ExecutedSteps.Add($"질병기호 {filled}건 입력 완료");
        }

        // 7. Medication Input Panel (약품입력: 약품명/코드 -> 투약량 -> 횟수 -> 일수 -> Enter)
        if (rx.Drugs.Count > 0)
        {
            var drugInput = Win32InputHelper.FindByOverrideOrId(window, overrides, "DrugCode", "txtDrugName", "txtDrugCode")
                            ?? Win32InputHelper.FindEditBoxesRightOfLabel(window, "약품명").FirstOrDefault();
            var doseInput = Win32InputHelper.FindByOverrideOrId(window, overrides, "SingleDose", "txtDose")
                            ?? Win32InputHelper.FindEditBoxesRightOfLabel(window, "투약량").FirstOrDefault();
            var freqInput = Win32InputHelper.FindByOverrideOrId(window, overrides, "DailyFrequency", "txtFreq")
                            ?? Win32InputHelper.FindEditBoxesRightOfLabel(window, "횟수").FirstOrDefault();
            var daysInput = Win32InputHelper.FindByOverrideOrId(window, overrides, "TotalDays", "txtDays")
                            ?? Win32InputHelper.FindEditBoxesRightOfLabel(window, "일수").FirstOrDefault();

            if (drugInput is not null)
            {
                int entered = 0;
                foreach (var drug in rx.Drugs)
                {
                    ct.ThrowIfCancellationRequested();
                    string codeOrName = drug.IsInsuranceCodeValid ? drug.InsuranceCode : drug.DrugName;
                    if (string.IsNullOrWhiteSpace(codeOrName)) continue;

                    await Win32InputHelper.SetEditTextAsync(drugInput, codeOrName, delay, pressEnterAfter: true, ct);
                    await Task.Delay(delay * 3, ct);

                    if (doseInput is not null && !string.IsNullOrEmpty(drug.SingleDose))
                        await Win32InputHelper.SetEditTextAsync(doseInput, drug.SingleDose, delay, false, ct);

                    if (freqInput is not null && !string.IsNullOrEmpty(drug.DailyFrequency))
                        await Win32InputHelper.SetEditTextAsync(freqInput, drug.DailyFrequency, delay, false, ct);

                    if (daysInput is not null && !string.IsNullOrEmpty(drug.TotalDays))
                        await Win32InputHelper.SetEditTextAsync(daysInput, drug.TotalDays, delay, pressEnterAfter: true, ct);
                    else
                        Win32InputHelper.SendVirtualKey(Win32InputHelper.VK_RETURN);

                    await Task.Delay(delay * 2, ct);
                    entered++;
                }

                result.ExecutedSteps.Add($"약품입력 패널을 통해 의약품 {entered}종 입력 완료 (보험코드 기준)");
            }
            else
            {
                result.Warnings.Add("PM+20 '약품명' 입력칸을 찾지 못했습니다. 대시보드의 [UI 컨트롤 탐색기]로 컨트롤 ID를 연결해 주세요.");
            }
        }

        result.ExecutedSteps.Add("안전 정책: 최종 완료(F12)는 약사님 확인 후 직접 실행해 주세요.");
        result.Success = result.ExecutedSteps.Count > 1;
        return result;
    }

    private static void BuildDryRunPlan(PrescriptionData rx, AutomationResult result)
    {
        result.TargetWindowTitle = "[DRY-RUN] PMPLUS20 (시뮬레이션)";
        result.ExecutedSteps.Add($"1. PM+20 창 활성화 및 보험종별({rx.InsuranceType}) 선택 준비");
        result.ExecutedSteps.Add($"2. 환자정보(환자이름/주민번호/교부번호 {rx.IssueNumber}) 입력 준비");
        result.ExecutedSteps.Add($"3. 처방정보(발행기관 {rx.ClinicCode}, 사용기간 {rx.UsagePeriodDays}일, 질병기호 {rx.DiseaseCodes.Count}건) 입력 준비");
        result.ExecutedSteps.Add($"4. 약품입력 패널에 9자리 보험코드 기준 의약품 {rx.Drugs.Count}종 순차 추가 준비");
        result.ExecutedSteps.Add("5. 완료(F12)는 자동 실행하지 않고 약사님 검수 대기");
    }
}
