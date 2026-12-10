namespace RxScanner.Models;

public sealed class OcrLayoutResult
{
    public int ImageWidth { get; set; }
    public int ImageHeight { get; set; }
    public double? TextAngle { get; set; }
    public string LanguageTag { get; set; } = "ko";
    public List<OcrLineBox> Lines { get; set; } = [];

    public string FullText => string.Join("\n", Lines.Select(l => l.Text));
}

public sealed class OcrLineBox
{
    public string Text { get; set; } = string.Empty;
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public double CenterY => Y + Height / 2.0;
    public List<OcrWordBox> Words { get; set; } = [];
}

public sealed class OcrWordBox
{
    public string Text { get; set; } = string.Empty;
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public double CenterX => X + Width / 2.0;
    public double CenterY => Y + Height / 2.0;
    public double Right => X + Width;
    public double Bottom => Y + Height;
}
