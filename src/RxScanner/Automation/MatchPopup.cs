using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using RxScanner.Services;

namespace RxScanner.Automation;

/// <summary>
/// 바코드로 찍은 제품이 처방전과 맞는지 알려 주는 팝업 (2026-12-12 약사님 요청).
/// "OOO님 처방전과 일치하는 제품입니다. 인식된 제품명은 OOO입니다" — OOO는 다른 글씨의 2배.
/// 어떤 프로그램이 켜져 있든 맨 앞에 뜨지만 키보드 커서는 가져가지 않는다(유팜에 치던 것이 끊기지 않게).
/// 누르거나 몇 초 지나면 닫힌다. 다시 찍으면 같은 창의 내용만 바뀐다.
/// </summary>
public sealed class MatchPopup
{
    private const double BaseFont = 18;
    private Window? _window;
    private TextBlock? _text;
    private Border? _border;
    private DispatcherTimer? _timer;

    /// <summary>UI 스레드(UiHost)에서 부른다.</summary>
    public void Show(RxMatchResult result)
    {
        EnsureWindow();
        var (bg, edge, seconds) = result.Kind switch
        {
            RxMatchKind.Match => (Color.FromRgb(0xEC, 0xFD, 0xF5), Color.FromRgb(0x05, 0x96, 0x69), 5),
            RxMatchKind.NotInPrescription => (Color.FromRgb(0xFE, 0xF2, 0xF2), Color.FromRgb(0xDC, 0x26, 0x26), 8),
            _ => (Color.FromRgb(0xFF, 0xFB, 0xEB), Color.FromRgb(0xD9, 0x77, 0x06), 5)
        };
        _border!.Background = new SolidColorBrush(bg);
        _border.BorderBrush = new SolidColorBrush(edge);

        _text!.Inlines.Clear();
        string patient = string.IsNullOrWhiteSpace(result.PatientName) ? "(이름 없음)" : result.PatientName;
        switch (result.Kind)
        {
            case RxMatchKind.Match:
                Big(patient); Normal("님 처방전과 일치하는 제품입니다.\n인식된 제품명은 "); Big(result.ProductName); Normal("입니다.");
                break;
            case RxMatchKind.NotInPrescription:
                Big(patient); Normal("님 처방전에 "); Normal("없는", bold: true); Normal(" 제품입니다.\n인식된 제품명은 "); Big(result.ProductName); Normal("입니다.");
                break;
            case RxMatchKind.UnknownBarcode:
                Normal("약가 목록에서 찾지 못한 바코드입니다.");
                break;
            default:
                Normal("아직 인식된 처방전이 없습니다.");
                if (result.ProductName.Length > 0) { Normal("\n인식된 제품명은 "); Big(result.ProductName); Normal("입니다."); }
                break;
        }

        _window!.Show();
        _window.UpdateLayout();
        var area = SystemParameters.WorkArea;
        _window.Left = area.Left + (area.Width - _window.ActualWidth) / 2;
        _window.Top = area.Top + (area.Height - _window.ActualHeight) / 3;
        // 다른 프로그램이 전체 화면이어도 맨 위로 다시 올린다
        _window.Topmost = false;
        _window.Topmost = true;

        _timer!.Stop();
        _timer.Interval = TimeSpan.FromSeconds(seconds);
        _timer.Start();
    }

    private void Big(string s) =>
        _text!.Inlines.Add(new Run(s) { FontSize = BaseFont * 2, FontWeight = FontWeights.Bold, Foreground = Brushes.DarkBlue });

    private void Normal(string s, bool bold = false) =>
        _text!.Inlines.Add(new Run(s) { FontWeight = bold ? FontWeights.Bold : FontWeights.Normal });

    private void EnsureWindow()
    {
        if (_window is not null) return;

        _text = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = BaseFont, LineHeight = BaseFont * 2.4 };
        var hint = new TextBlock { Text = "누르면 닫힙니다", FontSize = 12, Foreground = Brushes.Gray, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        var panel = new StackPanel();
        panel.Children.Add(_text);
        panel.Children.Add(hint);
        _border = new Border { BorderThickness = new Thickness(4), CornerRadius = new CornerRadius(10), Padding = new Thickness(26, 20, 26, 14), Child = panel };

        _window = new Window
        {
            Title = "RxScanner · 제품 확인",
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ResizeMode = ResizeMode.NoResize,
            SizeToContent = SizeToContent.WidthAndHeight,
            MaxWidth = 760,
            MinWidth = 420,
            Topmost = true,
            ShowActivated = false,
            ShowInTaskbar = false,
            Focusable = false,
            Content = _border
        };
        _window.MouseLeftButtonDown += (_, _) => Hide();
        _window.Closing += (_, e) => { e.Cancel = true; Hide(); };

        _timer = new DispatcherTimer();
        _timer.Tick += (_, _) => Hide();
    }

    private void Hide()
    {
        _timer?.Stop();
        _window?.Hide();
    }
}
