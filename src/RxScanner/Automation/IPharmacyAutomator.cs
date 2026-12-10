using RxScanner.Models;

namespace RxScanner.Automation;

public interface IPharmacyAutomator
{
    string ProgramId { get; }
    string DisplayName { get; }

    Task<AutomationResult> InputPrescriptionAsync(
        PrescriptionData prescription,
        AppSettings settings,
        bool dryRun = false,
        CancellationToken ct = default);

    /// <summary>
    /// 스캔 직후(글자 읽기 전에) 약국 프로그램 창을 앞으로 띄우고 입력 칸 목록을 미리 준비한다.
    /// 글자 읽기와 동시에 돌기 때문에 자동 입력이 시작될 때 기다리는 시간이 줄어든다.
    /// </summary>
    Task PrepareAsync(AppSettings settings, CancellationToken ct = default) => Task.CompletedTask;
}

public sealed class AutomationResult
{
    public bool Success { get; set; }
    public bool DryRun { get; set; }
    public string ProgramId { get; set; } = string.Empty;
    public string TargetWindowTitle { get; set; } = string.Empty;
    public List<string> ExecutedSteps { get; set; } = [];
    public List<string> Warnings { get; set; } = [];
    public string? ErrorMessage { get; set; }
}

public sealed class InspectedControlInfo
{
    public string ControlType { get; set; } = string.Empty;
    public string AutomationId { get; set; } = string.Empty;
    public string ParentId { get; set; } = string.Empty;
    public string NearLabel { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string ClassName { get; set; } = string.Empty;
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
}

public sealed class WindowInspectionResult
{
    public bool Found { get; set; }
    public string WindowTitle { get; set; } = string.Empty;
    public string ProcessName { get; set; } = string.Empty;
    public List<InspectedControlInfo> Controls { get; set; } = [];
    public string? Note { get; set; }
}
