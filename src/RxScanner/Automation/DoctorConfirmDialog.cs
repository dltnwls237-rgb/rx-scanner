using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace RxScanner.Automation;

/// <summary>
/// 유팜 발행기관 목록에 처방전의 진료의가 없을 때 뜨는 창 (2026-12-11 약사님 요청: 이름 입력 칸 추가).
/// 읽은 진료의 이름·면허번호를 칸에 미리 넣고, 약사님이 고칠 수 있다.
/// [이 내용으로 진료의 추가] → (이름, 면허번호), [추가하지 않고 중단]/Esc → null.
/// </summary>
public static class DoctorConfirmDialog
{
    public static Task<(string Name, string License)?> AskAsync(string clinicCode, string doctorName, string licenseNo)
    {
        // 2026-12-12: 창을 닫은 뒤 유팜 입력이 이 창 전용 스레드(STA)에서 이어 돌면 유팜 읽기·입력이 매우 느려진다.
        // RunContinuationsAsynchronously로 원래 작업 스레드에서 이어 가게 한다.
        var tcs = new TaskCompletionSource<(string Name, string License)?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { tcs.TrySetResult(Show(clinicCode, doctorName, licenseNo)); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return tcs.Task;
    }

    private static (string Name, string License)? Show(string clinicCode, string doctorName, string licenseNo)
    {
        (string Name, string License)? answer = null;
        bool readSomething = !string.IsNullOrWhiteSpace(doctorName) || !string.IsNullOrWhiteSpace(licenseNo);

        var win = new Window
        {
            Title = "RxScanner · 미등록 진료의 확인",
            Width = 480,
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
            Text = $"요양기관기호({clinicCode})는 등록되어 있지만, 처방전의 진료의가 유팜 목록에 없습니다.\n\n" +
                   (readSomething
                       ? "아래 이름·면허번호가 맞으면 [이 내용으로 진료의 추가]를 눌러 주세요. 틀리면 고쳐 주세요."
                       : "처방전에서 진료의 이름·면허번호를 읽지 못했습니다. 아래에 입력해 주세요.")
        });

        TextBox AddField(string label, string value, bool korean)
        {
            panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 4, 0, 4), Foreground = Brushes.DimGray });
            var tb = new TextBox { Text = value ?? string.Empty, FontSize = 22, Padding = new Thickness(6), Margin = new Thickness(0, 0, 0, 10) };
            InputMethod.SetPreferredImeState(tb, korean ? InputMethodState.On : InputMethodState.Off);
            if (korean) InputMethod.SetPreferredImeConversionMode(tb, ImeConversionModeValues.Native);
            panel.Children.Add(tb);
            return tb;
        }

        var nameBox = AddField("진료의 이름", doctorName?.Trim() ?? string.Empty, korean: true);
        var licBox = AddField("면허번호 (숫자)", licenseNo?.Trim() ?? string.Empty, korean: false);

        var warn = new TextBlock { Foreground = Brushes.Firebrick, Margin = new Thickness(0, 0, 0, 8), TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(warn);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var ok = new Button { Content = "이 내용으로 진료의 추가", Padding = new Thickness(10, 6, 10, 6), IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "추가하지 않고 중단", Padding = new Thickness(10, 6, 10, 6), IsCancel = true };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);

        ok.Click += (_, _) =>
        {
            string n = (nameBox.Text ?? string.Empty).Trim();
            string l = new string((licBox.Text ?? string.Empty).Where(char.IsDigit).ToArray());
            if (n.Length == 0) { warn.Text = "진료의 이름을 입력해 주세요."; nameBox.Focus(); return; }
            if (l.Length == 0) { warn.Text = "면허번호를 숫자로 입력해 주세요."; licBox.Focus(); return; }
            answer = (n, l);
            win.DialogResult = true;
        };

        win.Content = panel;
        win.Loaded += (_, _) =>
        {
            win.Activate();
            var first = string.IsNullOrWhiteSpace(nameBox.Text) ? nameBox : (string.IsNullOrWhiteSpace(licBox.Text) ? licBox : nameBox);
            first.Focus();
            first.SelectAll();
            Keyboard.Focus(first);
        };
        win.ShowDialog();
        return answer;
    }
}
