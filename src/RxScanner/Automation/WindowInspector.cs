using System.Diagnostics;
using System.Windows.Automation;

namespace RxScanner.Automation;

/// <summary>
/// Inspects UI Automation control structure of a live U Pharm or PM+20 window on the pharmacy PC.
/// Privacy-safe: ONLY returns control metadata (ControlType, AutomationId, label Name, bounding box),
/// NEVER reads or returns text values from Edit fields.
/// </summary>
public sealed class WindowInspector
{
    public WindowInspectionResult InspectTarget(string programId)
    {
        string[] keywords = programId.ToLowerInvariant() == "pmplus20"
            ? ["PMPLUS20", "PM+20", "PMPLUS", "PharmIT"]
            : ["U pharm", "UPharm", "유팜", "UBcare"];

        var window = Win32InputHelper.FindWindowByTitleKeywords(keywords);
        if (window is null)
        {
            var visible = Win32InputHelper.ListVisibleTopLevelWindows()
                .Where(w => !string.Equals(w.ProcessName, "RxScanner", StringComparison.OrdinalIgnoreCase))
                .Take(20)
                .Select(w => $"  - [{w.ProcessName}] {(w.Title.Length > 40 ? w.Title[..40] + "..." : w.Title)}")
                .ToList();

            string listText = visible.Count > 0
                ? "\n\n현재 감지된 데스크톱 창 목록:\n" + string.Join("\n", visible)
                : "\n\n현재 감지된 데스크톱 창이 없습니다. (관리자 권한 확인 필요)";

            return new WindowInspectionResult
            {
                Found = false,
                Note = $"실행 중인 '{programId}' 창을 찾지 못했습니다. 약국 프로그램을 연 뒤 다시 시도해 주세요. (관리자 권한으로 실행된 경우 RxScanner도 관리자 권한 실행 필요){listText}"
            };
        }

        string procName = string.Empty;
        try
        {
            using var proc = Process.GetProcessById(window.Current.ProcessId);
            procName = proc.ProcessName;
        }
        catch { }

        var result = new WindowInspectionResult
        {
            Found = true,
            WindowTitle = window.Current.Name ?? string.Empty,
            ProcessName = procName
        };

        var interestingTypes = new OrCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ComboBox),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.DataGrid),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Table),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.List),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.RadioButton));

        // Collect static labels once so we can annotate each Edit box with its nearest left label (zero PII)
        var staticLabels = new List<(string Text, double Right, double CenterY)>();
        try
        {
            var textEls = window.FindAll(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text));
            foreach (AutomationElement t in textEls)
            {
                try
                {
                    string lbl = (t.Current.Name ?? string.Empty).Trim();
                    var r = t.Current.BoundingRectangle;
                    if (!string.IsNullOrEmpty(lbl) && lbl.Length <= 20 && !r.IsEmpty && r.Width > 0)
                        staticLabels.Add((lbl, r.Right, r.Top + r.Height / 2.0));
                }
                catch { }
            }
        }
        catch { }

        var ignoredIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "SmallDecrement", "LargeDecrement", "SmallIncrement", "LargeIncrement", "DropDown"
        };

        var elements = window.FindAll(TreeScope.Descendants, interestingTypes);
        for (int i = 0; i < elements.Count && result.Controls.Count < 250; i++)
        {
            try
            {
                var el = elements[i];
                string autoId = el.Current.AutomationId ?? string.Empty;
                if (ignoredIds.Contains(autoId) || autoId.StartsWith("StatusBar.", StringComparison.OrdinalIgnoreCase))
                    continue;

                var rect = el.Current.BoundingRectangle;
                if (rect.IsEmpty || rect.Width <= 0 || rect.Height <= 0) continue;

                string ctrlType = el.Current.ControlType.ProgrammaticName.Replace("ControlType.", string.Empty);
                // Privacy invariant: NEVER read Edit.Name (could mirror entered text)
                string safeName = ctrlType == "Edit" ? string.Empty : (el.Current.Name ?? string.Empty);

                // In WinForms custom controls (like U Pharm), the real .NET control Name is often on the parent wrapper
                string parentId = string.Empty;
                try
                {
                    var parent = TreeWalker.ControlViewWalker.GetParent(el);
                    if (parent is not null) parentId = parent.Current.AutomationId ?? string.Empty;
                }
                catch { }

                string nearLabel = string.Empty;
                if (ctrlType is "Edit" or "ComboBox")
                {
                    double cy = rect.Top + rect.Height / 2.0;
                    var best = staticLabels
                        .Where(l => Math.Abs(l.CenterY - cy) <= 14 && l.Right <= rect.Left + 8 && rect.Left - l.Right <= 260)
                        .OrderBy(l => rect.Left - l.Right)
                        .FirstOrDefault();
                    if (!string.IsNullOrEmpty(best.Text)) nearLabel = best.Text;
                }

                result.Controls.Add(new InspectedControlInfo
                {
                    ControlType = ctrlType,
                    AutomationId = autoId,
                    ParentId = parentId,
                    NearLabel = nearLabel,
                    Name = safeName,
                    ClassName = el.Current.ClassName ?? string.Empty,
                    X = (int)rect.X,
                    Y = (int)rect.Y,
                    Width = (int)rect.Width,
                    Height = (int)rect.Height
                });
            }
            catch { }
        }

        result.Note = $"입력칸·콤보·표 컨트롤 {result.Controls.Count}개를 감지했습니다. (스크롤 버튼 제외, 입력값 미수집)";
        return result;
    }
}
