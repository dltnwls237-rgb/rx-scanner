using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using RxScanner.Models;

namespace RxScanner.Automation;

/// <summary>
/// 유팜에 넣기 전, 숫자가 이상해 보이는 약(예: 투여횟수 50)을 약사님께 보여 주고 고치게 하는 창 (2026-12-11 크라목신 사례).
/// [이대로 입력] → true(고친 값은 drug에 바로 반영), [자동 입력 멈춤]/Esc → false.
/// </summary>
public static class DoseCheckDialog
{
    /// <summary>숫자가 이상해 보이면 이유 글, 아니면 null.</summary>
    public static string? SuspiciousReason(PrescriptionDrugItem d)
    {
        var reasons = new List<string>();
        if (!TryNum(d.SingleDose, out double dose) || dose <= 0 || dose > 20) reasons.Add("1회 투약량");
        if (!TryNum(d.DailyFrequency, out double freq) || freq < 1 || freq > 6 || freq != Math.Floor(freq)) reasons.Add("1일 투여횟수");
        if (!TryNum(d.TotalDays, out double days) || days < 1 || days > 180 || days != Math.Floor(days)) reasons.Add("투약일수");
        return reasons.Count == 0 ? null : string.Join(", ", reasons) + " 확인 필요";
    }

    private static bool TryNum(string? s, out double v) =>
        double.TryParse((s ?? string.Empty).Trim(), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out v);

    public static Task<bool> AskAsync(IReadOnlyList<PrescriptionDrugItem> drugs)
    {
        var tcs = new TaskCompletionSource<bool>();
        var thread = new Thread(() =>
        {
            try { tcs.TrySetResult(Show(drugs)); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return tcs.Task;
    }

    private static bool Show(IReadOnlyList<PrescriptionDrugItem> drugs)
    {
        bool answer = false;
        var win = new Window
        {
            Title = "RxScanner · 투약 숫자 확인",
            Width = 640,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            ResizeMode = ResizeMode.NoResize,
            Topmost = true,
            ShowInTaskbar = true,
            FontSize = 16
        };

        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12),
            Text = "아래 약의 숫자가 이상해 보입니다. 처방전과 비교해 맞게 고친 뒤 [이대로 입력]을 눌러 주세요."
        });

        var boxes = new List<(PrescriptionDrugItem D, TextBox Dose, TextBox Freq, TextBox Days)>();
        TextBox? firstBox = null;
        foreach (var d in drugs)
        {
            panel.Children.Add(new TextBlock
            {
                Text = $"{d.LineIndex}. {(string.IsNullOrWhiteSpace(d.MasterDrugName) ? d.DrugName : d.MasterDrugName)}",
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 6, 0, 2),
                TextWrapping = TextWrapping.Wrap
            });
            panel.Children.Add(new TextBlock { Text = SuspiciousReason(d) ?? string.Empty, Foreground = Brushes.Firebrick, Margin = new Thickness(0, 0, 0, 4) });
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
            TextBox Field(string label, string value)
            {
                row.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0), Foreground = Brushes.DimGray });
                var tb = new TextBox { Text = value ?? string.Empty, Width = 90, FontSize = 22, Padding = new Thickness(4), Margin = new Thickness(0, 0, 16, 0) };
                InputMethod.SetPreferredImeState(tb, InputMethodState.Off);
                row.Children.Add(tb);
                return tb;
            }
            var dose = Field("1회", d.SingleDose);
            var freq = Field("1일 횟수", d.DailyFrequency);
            var days = Field("일수", d.TotalDays);
            panel.Children.Add(row);
            boxes.Add((d, dose, freq, days));
            firstBox ??= SuspiciousReason(d)!.Contains("투여횟수") ? freq : dose;
        }

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
        var ok = new Button { Content = "이대로 입력", Padding = new Thickness(10, 6, 10, 6), IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "자동 입력 멈춤", Padding = new Thickness(10, 6, 10, 6), IsCancel = true };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);

        ok.Click += (_, _) =>
        {
            foreach (var (d, dose, freq, days) in boxes)
            {
                d.SingleDose = dose.Text.Trim();
                d.DailyFrequency = freq.Text.Trim();
                d.TotalDays = days.Text.Trim();
            }
            answer = true;
            win.Close();
        };
        cancel.Click += (_, _) => win.Close();

        win.Content = panel;
        win.Loaded += (_, _) =>
        {
            win.Activate();
            if (firstBox is not null) { firstBox.Focus(); firstBox.SelectAll(); Keyboard.Focus(firstBox); }
        };
        win.ShowDialog();
        return answer;
    }
}
