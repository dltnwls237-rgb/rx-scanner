using RxScanner.Models;
using RxScanner.Services;
using Xunit;

namespace RxScanner.Tests;

public class LabelUsageTests
{
    private static PrescriptionData Rx(params (string Code, string Name, string Freq)[] drugs)
    {
        var rx = new PrescriptionData { PatientName = "김길동" };
        foreach (var d in drugs) rx.Drugs.Add(new PrescriptionDrugItem { InsuranceCode = d.Code, DrugName = d.Name, DailyFrequency = d.Freq });
        return rx;
    }

    [Fact]
    public void 모두_하루_2번이면_1일_2회()
    {
        var blocks = LabelUsageComposer.Compose(Rx(("111111111", "가정", "2"), ("222222222", "나정", "2")), null);
        Assert.Equal("1일 2회", LabelUsageComposer.ToText(blocks));
    }

    [Fact]
    public void 하나만_3번이면_가장_큰_숫자인_1일_3회()
    {
        var blocks = LabelUsageComposer.Compose(Rx(("111111111", "가정", "2"), ("222222222", "나정", "3"), ("333333333", "다정", "2")), []);
        Assert.Equal("1일 3회", LabelUsageComposer.ToText(blocks));
    }

    [Fact]
    public void 용법_DB에_있는_제품의_용법이_다르면_제품명을_대괄호에_넣어_따로()
    {
        var db = new List<ProductUsage> { new() { Code = "333333333", ProductName = "다연고", Usage = "1일 1회 자기 전 바르기" } };
        var blocks = LabelUsageComposer.Compose(Rx(("111111111", "가정", "2"), ("333333333", "다연고10그램", "1")), db);
        Assert.Equal("1일 2회\n[다연고]\n1일 1회 자기 전 바르기", LabelUsageComposer.ToText(blocks));
    }

    [Fact]
    public void 용법_DB_제품의_용법이_다른_약과_같으면_한_번만()
    {
        var db = new List<ProductUsage> { new() { Code = "", ProductName = "다연고", Usage = "1일2회" } };
        var blocks = LabelUsageComposer.Compose(Rx(("111111111", "가정", "2"), ("A-CL", "다연고 10그램", "1")), db);
        Assert.Equal("1일 2회", LabelUsageComposer.ToText(blocks));
    }

    [Fact]
    public void 처방전이_용법_DB_제품뿐이면_그_제품_용법만()
    {
        var db = new List<ProductUsage> { new() { Code = "333333333", ProductName = "다연고", Usage = "1일 1회 자기 전" } };
        var blocks = LabelUsageComposer.Compose(Rx(("333333333", "다연고", "2")), db);
        Assert.Equal("[다연고]\n1일 1회 자기 전", LabelUsageComposer.ToText(blocks));
    }
}
