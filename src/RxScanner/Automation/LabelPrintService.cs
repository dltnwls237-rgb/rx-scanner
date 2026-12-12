using System.Printing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QRCoder;
using RxScanner.Models;

namespace RxScanner.Automation;

public sealed record LabelContent(string NameLine, string UsageText, string? QrUrl);

public sealed record LabelPrintResult(bool Success, string Message);

/// <summary>
/// 환자 라벨(성함 · 용법 · QR)을 그리고 인쇄한다 (2026-12-12 약사님 요청).
/// 라벨 프로그램(SmartLabelStudio)과 같은 방식: 라벨 크기를 용지 크기로 넣고 100% 크기로 인쇄.
/// 그리기·인쇄는 그때마다 화면용 스레드(STA)에서 한다.
/// </summary>
public sealed class LabelPrintService
{
    private const double DipPerMm = 96.0 / 25.4;

    public Task<byte[]> RenderPngAsync(LabelContent content, LabelPrintSettings s, double dpi = 300) =>
        RunSta(() =>
        {
            var visual = Build(content, s);
            double scale = dpi / 96.0;
            var bmp = new RenderTargetBitmap(
                Math.Max(1, (int)Math.Round(visual.Width * scale)),
                Math.Max(1, (int)Math.Round(visual.Height * scale)),
                dpi, dpi, PixelFormats.Pbgra32);
            bmp.Render(visual);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using var ms = new MemoryStream();
            enc.Save(ms);
            return ms.ToArray();
        });

    public Task<LabelPrintResult> PrintAsync(LabelContent content, LabelPrintSettings s, int copies) =>
        RunSta(() =>
        {
            string? printer = ResolvePrinterName(s);
            if (string.IsNullOrWhiteSpace(printer))
                return new LabelPrintResult(false, "설치된 프린터가 없거나 프린터를 고르지 않았습니다.");

            PrintQueue? queue = null;
            try
            {
                queue = FindQueue(printer);
                if (queue is null) return new LabelPrintResult(false, $"프린터를 찾을 수 없습니다: {printer}");
                if (queue.IsOffline || queue.IsNotAvailable) return new LabelPrintResult(false, $"프린터가 꺼져 있거나 연결되지 않았습니다: {printer}");

                var ticket = queue.DefaultPrintTicket?.Clone() ?? new PrintTicket();
                ticket.CopyCount = Math.Clamp(copies, 1, 99);
                ticket.PageOrientation = PageOrientation.Portrait;
                var visual = Build(content, s);
                ticket.PageMediaSize = new PageMediaSize(visual.Width, visual.Height);

                var dialog = new PrintDialog { PrintQueue = queue, PrintTicket = ticket };
                dialog.PrintVisual(visual, "RxScanner 환자 라벨"); // 문서 이름에 환자 정보를 넣지 않는다
                return new LabelPrintResult(true, $"{printer}로 {ticket.CopyCount}장 보냈습니다.");
            }
            catch (Exception ex)
            {
                return new LabelPrintResult(false, "인쇄하지 못했습니다: " + ex.Message);
            }
            finally
            {
                queue?.Dispose();
            }
        });

    public List<string> ListPrinters()
    {
        try
        {
            using var server = new LocalPrintServer();
            return server.GetPrintQueues([EnumeratedPrintQueueTypes.Local, EnumeratedPrintQueueTypes.Connections])
                .Select(q => string.IsNullOrWhiteSpace(q.FullName) ? q.Name : q.FullName)
                .OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    /// <summary>설정에 고른 프린터 → 라벨 프로그램(SmartLabelStudio)에서 고른 프린터 → 윈도우 기본 프린터.</summary>
    public string? ResolvePrinterName(LabelPrintSettings s)
    {
        if (!string.IsNullOrWhiteSpace(s.PrinterName)) return s.PrinterName.Trim();
        string? fromLabelApp = ReadLabelAppPrinter();
        if (!string.IsNullOrWhiteSpace(fromLabelApp)) return fromLabelApp;
        try
        {
            using var q = LocalPrintServer.GetDefaultPrintQueue();
            return string.IsNullOrWhiteSpace(q?.FullName) ? q?.Name : q.FullName;
        }
        catch
        {
            return null;
        }
    }

    private static string? ReadLabelAppPrinter()
    {
        try
        {
            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SmartLabelStudio", "user-settings.json");
            if (!File.Exists(path)) return null;
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            // 라벨 프로그램은 이 파일을 camelCase("selectedPrinterName")로 저장한다 → 대소문자 구분 없이 찾음
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (string.Equals(p.Name, "SelectedPrinterName", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == System.Text.Json.JsonValueKind.String)
                    return p.Value.GetString();
            }
            return null;
        }
        catch
        {
            return null;
        }
    }

    private static PrintQueue? FindQueue(string printerName)
    {
        using var server = new LocalPrintServer();
        try
        {
            return server.GetPrintQueue(printerName);
        }
        catch (PrintQueueException)
        {
        }

        foreach (var q in server.GetPrintQueues([EnumeratedPrintQueueTypes.Local, EnumeratedPrintQueueTypes.Connections]))
        {
            if (string.Equals(q.FullName, printerName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(q.Name, printerName, StringComparison.OrdinalIgnoreCase))
                return q;
            q.Dispose();
        }
        return null;
    }

    /// <summary>라벨 한 장을 그린다. 내용이 라벨 높이를 넘으면 용법 글자를 0.5pt씩 줄인다(가장 작게 6pt).</summary>
    private static FrameworkElement Build(LabelContent content, LabelPrintSettings s)
    {
        double w = Math.Clamp(s.WidthMm, 15, 200) * DipPerMm;
        double h = Math.Clamp(s.HeightMm, 10, 300) * DipPerMm;
        double margin = Math.Clamp(s.MarginMm, 0, 10) * DipPerMm;
        double namePt = Math.Clamp(s.NameFontPt, 5, 40);
        double usagePt = Math.Clamp(s.UsageFontPt, 5, 40);
        bool withQr = s.IncludeQr && !string.IsNullOrWhiteSpace(content.QrUrl);
        double qrSize = withQr ? Math.Min(Math.Clamp(s.QrSizeMm, 8, 40) * DipPerMm, Math.Min(w, h) - margin * 2) : 0;

        FrameworkElement root = Compose(usagePt);
        while (usagePt > 6)
        {
            root.Measure(new Size(w, double.PositiveInfinity));
            if (root.DesiredSize.Height <= h + 0.5) break;
            usagePt -= 0.5;
            root = Compose(usagePt);
        }

        root.Height = h;
        root.Measure(new Size(w, h));
        root.Arrange(new Rect(0, 0, w, h));
        root.UpdateLayout();
        return root;

        FrameworkElement Compose(double usageFontPt)
        {
            var font = new FontFamily("Malgun Gothic");
            var grid = new Grid { Width = w, Background = Brushes.White };
            TextOptions.SetTextFormattingMode(grid, TextFormattingMode.Ideal);
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var name = new TextBlock
            {
                Text = content.NameLine ?? string.Empty,
                FontFamily = font,
                FontSize = namePt * 96.0 / 72.0,
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.Black,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(margin, margin, margin, 0)
            };
            Grid.SetColumnSpan(name, 2);
            grid.Children.Add(name);

            var usage = new TextBlock
            {
                Text = (content.UsageText ?? string.Empty).Replace("\r", string.Empty),
                FontFamily = font,
                FontSize = usageFontPt * 96.0 / 72.0,
                Foreground = Brushes.Black,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(margin, margin * 0.5, margin * 0.5, margin)
            };
            Grid.SetRow(usage, 1);
            grid.Children.Add(usage);

            if (withQr && qrSize > 0)
            {
                var qr = new Image
                {
                    Source = QrImage(content.QrUrl!),
                    Width = qrSize,
                    Height = qrSize,
                    Stretch = Stretch.Uniform,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Margin = new Thickness(0, 0, margin, margin)
                };
                RenderOptions.SetEdgeMode(qr, EdgeMode.Aliased);
                RenderOptions.SetBitmapScalingMode(qr, BitmapScalingMode.NearestNeighbor);
                Grid.SetRow(qr, 1);
                Grid.SetColumn(qr, 1);
                grid.Children.Add(qr);
            }

            return grid;
        }
    }

    /// <summary>QR을 네모 칸 그대로(벡터) 그린다. 둘레 여백 2칸.</summary>
    private static ImageSource QrImage(string text)
    {
        using var gen = new QRCodeGenerator();
        using var data = gen.CreateQrCode(text, QRCodeGenerator.ECCLevel.L);
        var matrix = data.ModuleMatrix;
        int n = matrix.Count;
        const int quietCut = 2; // QRCoder는 여백 4칸을 넣어 줌 → 2칸만 남김
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            for (int y = quietCut; y < n - quietCut; y++)
            {
                for (int x = quietCut; x < n - quietCut; x++)
                {
                    if (!matrix[y][x]) continue;
                    double px = x - quietCut, py = y - quietCut;
                    ctx.BeginFigure(new Point(px, py), isFilled: true, isClosed: true);
                    ctx.LineTo(new Point(px + 1, py), false, false);
                    ctx.LineTo(new Point(px + 1, py + 1), false, false);
                    ctx.LineTo(new Point(px, py + 1), false, false);
                }
            }
        }
        geo.Freeze();

        int size = n - quietCut * 2;
        var group = new DrawingGroup();
        group.Children.Add(new GeometryDrawing(Brushes.White, null, new RectangleGeometry(new Rect(0, 0, size, size))));
        group.Children.Add(new GeometryDrawing(Brushes.Black, null, geo));
        group.Freeze();
        var image = new DrawingImage(group);
        image.Freeze();
        return image;
    }

    private static Task<T> RunSta<T>(Func<T> work)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { tcs.TrySetResult(work()); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return tcs.Task;
    }
}
