using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace RxScanner.Automation;

/// <summary>
/// 유팜에 넣기 전에 한 번만 뜨는 환자 이름 확인 창 (2026-12-10 약사님 요청).
/// "인식된 이름은 OOO입니다. 맞으면 [예], 틀리면 이름을 입력해 주세요."
/// 칸을 비운 채 [예]/Enter → 인식된 이름, 칸에 이름을 쓰고 [예]/Enter → 쓴 이름, [취소]/Esc → null(자동 입력 멈춤).
/// </summary>
public static class NameConfirmDialog
{
    public static Task<string?> AskAsync(string recognizedName)
    {
        // 2026-12-12: 창을 닫은 뒤 유팜 입력이 이 창 전용 스레드(STA)에서 이어 돌면 유팜 읽기·입력이 매우 느려진다.
        // RunContinuationsAsynchronously로 원래 작업 스레드에서 이어 가게 한다.
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { tcs.TrySetResult(Show(recognizedName)); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return tcs.Task;
    }

    private static string? Show(string recognizedName)
    {
        string? answer = null;
        bool hasName = !string.IsNullOrWhiteSpace(recognizedName);

        var win = new Window
        {
            Title = "RxScanner · 환자 이름 확인",
            Width = 440,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            ResizeMode = ResizeMode.NoResize,
            Topmost = true,
            ShowInTaskbar = true,
            FontSize = 16
        };

        var panel = new StackPanel { Margin = new Thickness(20) };
        var msg = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) };
        if (hasName)
        {
            msg.Inlines.Add(new System.Windows.Documents.Run("인식된 이름은 "));
            msg.Inlines.Add(new System.Windows.Documents.Run(recognizedName) { FontWeight = FontWeights.Bold, FontSize = 32, Foreground = Brushes.DarkBlue });
            msg.Inlines.Add(new System.Windows.Documents.Run(" 입니다.\n\n맞으면 [예]를 눌러 주세요.\n틀리면 아래에 이름을 입력해 주세요."));
        }
        else
        {
            msg.Text = "환자 이름을 읽지 못했습니다.\n아래에 이름을 입력해 주세요.";
        }
        panel.Children.Add(msg);

        var box = new TextBox { FontSize = 20, Padding = new Thickness(6), Margin = new Thickness(0, 0, 0, 16) };
        InputMethod.SetPreferredImeState(box, InputMethodState.On);
        InputMethod.SetPreferredImeConversionMode(box, ImeConversionModeValues.Native);
        panel.Children.Add(box);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var ok = new Button { Content = "예", MinWidth = 110, Padding = new Thickness(10, 6, 10, 6), IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "취소 (자동 입력 멈춤)", Padding = new Thickness(10, 6, 10, 6), IsCancel = true };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);

        void UpdateOkText() => ok.Content = string.IsNullOrWhiteSpace(box.Text) ? "예" : "입력한 이름으로";
        box.TextChanged += (_, _) => UpdateOkText();

        ok.Click += (_, _) =>
        {
            string typed = (box.Text ?? string.Empty).Trim();
            if (typed.Length == 0 && !hasName)
            {
                box.Focus();
                return; // 이름이 없으면 입력해야 함
            }
            answer = typed.Length > 0 ? typed : recognizedName.Trim();
            win.DialogResult = true;
        };

        win.Content = panel;
        win.Loaded += (_, _) =>
        {
            win.Activate();
            box.Focus();
            Keyboard.Focus(box);
        };
        win.ShowDialog();
        return answer;
    }
}
