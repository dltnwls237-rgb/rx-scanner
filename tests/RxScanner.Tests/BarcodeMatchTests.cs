using RxScanner.Models;
using RxScanner.Services;
using Xunit;

namespace RxScanner.Tests;

public class BarcodeMatchTests
{
    private static BarcodeProductIndex Index()
    {
        var index = new BarcodeProductIndex();
        index.LoadFromLines(
        [
            "한글상품명,업체명,약품규격,제품총수량,제형구분,포장형태,품목기준코드,품목허가일자,전문일반구분,대표코드,표준코드,제품코드(개정후),일반명코드(성분명코드),비고,취소일자",
            "가짜정500밀리그램,(주)시험,1정,0,정제,병,200000001,2020-01-01,전문의약품,8800000000015,8800000000015,645900370,123456ATB,,",
            "가짜정500밀리그램,(주)시험,1정,30,정제,병,200000001,2020-01-01,전문의약품,8800000000015,8800000000022,645900370,123456ATB,,",
            "가짜연고,(주)시험,10그램,1,연고제,튜브,200000002,2020-01-01,일반의약품,8800000000039,8800000000039,,,,"
        ]);
        return index;
    }

    private static PrescriptionData Rx(params string[] codes)
    {
        var rx = new PrescriptionData { PatientName = "김길동" };
        foreach (string c in codes) rx.Drugs.Add(new PrescriptionDrugItem { InsuranceCode = c, DrugName = "가짜정" });
        return rx;
    }

    [Theory]
    [InlineData("8800000000022", "8800000000022")]
    [InlineData("08800000000022", "8800000000022")]
    [InlineData("010880000000002217281231101234", "8800000000022")]
    [InlineData("(01)08800000000022", "8800000000022")]
    [InlineData("김길동", null)]
    [InlineData("12345", null)]
    public void 바코드_정리(string scanned, string? expected) =>
        Assert.Equal(expected, BarcodeProductIndex.NormalizeBarcode(scanned));

    [Fact]
    public void 포장_바코드와_대표코드_모두_보험코드를_찾는다()
    {
        var index = Index();
        Assert.Equal("645900370", index.Find("8800000000022")?.InsuranceCode);
        Assert.Equal("645900370", index.Find("8800000000015")?.InsuranceCode);
        Assert.Null(index.Find("8800000009999"));
    }

    [Fact]
    public void 처방전에_있는_보험코드면_일치()
    {
        var r = RxMatchService.Check(Rx("111111111", "645900370"), Index().Find("010880000000002217281231"));
        Assert.Equal(RxMatchKind.Match, r.Kind);
        Assert.Equal("김길동", r.PatientName);
        Assert.Equal("가짜정500밀리그램", r.ProductName);
    }

    [Fact]
    public void 처방전에_없는_전문약은_알리고_일반약과_모르는_바코드는_조용히()
    {
        var rx = Rx("111111111");
        var index = Index();

        var wrong = RxMatchService.Check(rx, index.Find("8800000000022"));
        Assert.Equal(RxMatchKind.NotInPrescription, wrong.Kind);
        Assert.True(BarcodeWatchService.ShouldPopup(wrong, "reader"));

        var otc = RxMatchService.Check(rx, index.Find("8800000000039"));
        Assert.Equal(RxMatchKind.NotInPrescription, otc.Kind);
        Assert.False(BarcodeWatchService.ShouldPopup(otc, "reader"));
        Assert.True(BarcodeWatchService.ShouldPopup(otc, "manual"));

        var unknown = RxMatchService.Check(rx, index.Find("8800000009999"));
        Assert.Equal(RxMatchKind.UnknownBarcode, unknown.Kind);
        Assert.False(BarcodeWatchService.ShouldPopup(unknown, "vanplus"));

        var none = RxMatchService.Check(null, index.Find("8800000000022"));
        Assert.Equal(RxMatchKind.NoPrescription, none.Kind);
        Assert.False(BarcodeWatchService.ShouldPopup(none, "reader"));
    }

    [Fact]
    public void 밴플러스_기록에서_바코드_줄만_읽는다()
    {
        Assert.Equal("8806427070921", VanPlusLogWatcher.TryParseBarcode("2026-12-02 오전 9:21:28: UP >>> VanPlus : None / 8806427070921"));
        Assert.Null(VanPlusLogWatcher.TryParseBarcode("2026-12-02 오전 9:21:28: UP >>> VanPlus : 단말기로조제건전송 / SP1"));
    }
}
