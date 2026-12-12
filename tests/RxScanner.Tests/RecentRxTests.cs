using RxScanner.Models;
using RxScanner.Services;
using Xunit;

namespace RxScanner.Tests;

public class RecentRxTests
{
    private static BarcodeProductIndex Index()
    {
        var index = new BarcodeProductIndex();
        index.LoadFromLines(
        [
            "한글상품명,업체명,약품규격,제품총수량,제형구분,포장형태,품목기준코드,품목허가일자,전문일반구분,대표코드,표준코드,제품코드(개정후),일반명코드(성분명코드),비고,취소일자",
            "가짜정500밀리그램,(주)시험,1정,30,정제,병,200000001,2020-01-01,전문의약품,8800000000015,8800000000022,645900370,123456ATB,,",
            "다른정,(주)시험,1정,30,정제,병,200000003,2020-01-01,전문의약품,8800000000046,8800000000046,645900999,123456ATB,,"
        ]);
        return index;
    }

    private static PrescriptionData Rx(string id, string name, params string[] codes)
    {
        var rx = new PrescriptionData { ScanId = id, PatientName = name };
        foreach (string c in codes) rx.Drugs.Add(new PrescriptionDrugItem { InsuranceCode = c, DrugName = "가짜정" });
        return rx;
    }

    [Fact]
    public void 삼십분이_지나면_목록에서_사라진다()
    {
        var now = new DateTime(2026, 12, 12, 9, 0, 0, DateTimeKind.Utc);
        var svc = new RxMatchService(Index(), () => now);

        svc.SetLatest(Rx("a", "김길동", "645900370"));
        now = now.AddMinutes(10);
        svc.SetLatest(Rx("b", "김길순", "645900999"));

        Assert.Equal(new[] { "김길순", "김길동" }, svc.Recent().Select(e => e.Rx.PatientName).ToArray());
        Assert.Equal("김길순", svc.Latest?.PatientName);

        now = now.AddMinutes(19).AddSeconds(59);   // 첫 처방전 29분 59초
        Assert.Equal(2, svc.Recent().Count);

        now = now.AddSeconds(1);                   // 첫 처방전 30분
        Assert.Equal(new[] { "김길순" }, svc.Recent().Select(e => e.Rx.PatientName).ToArray());
        Assert.Null(svc.Get("a"));

        now = now.AddMinutes(10);                  // 둘째도 30분
        Assert.Empty(svc.Recent());
        Assert.Null(svc.Latest);
        Assert.Equal(RxMatchKind.NoPrescription, svc.Check("8800000000022").Kind);
    }

    [Fact]
    public void 같은_처방전을_고쳐_보내면_한_줄이고_시간은_처음_그대로()
    {
        var now = new DateTime(2026, 12, 12, 9, 0, 0, DateTimeKind.Utc);
        var svc = new RxMatchService(Index(), () => now);
        svc.SetLatest(Rx("a", "김길동", "645900370"));
        now = now.AddMinutes(25);
        svc.SetLatest(Rx("a", "김길동", "645900370", "645900999"));

        Assert.Single(svc.Recent());
        Assert.Equal(2, svc.Get("a")!.Drugs.Count);
        now = now.AddMinutes(5);
        Assert.Empty(svc.Recent());
    }

    [Fact]
    public void 직접_적은_처방은_넣을_때마다_따로_들어간다()
    {
        var now = new DateTime(2026, 12, 12, 9, 0, 0, DateTimeKind.Utc);
        var svc = new RxMatchService(Index(), () => now);
        svc.SetLatest(Rx("manual", "김길동", "645900370"));
        svc.SetLatest(Rx("manual", "김길순", "645900999"));
        Assert.Equal(2, svc.Recent().Count);
        Assert.DoesNotContain(svc.Recent(), e => e.Id == "manual");
    }

    [Fact]
    public void 바코드는_최근_처방전_전부와_대조한다()
    {
        var now = new DateTime(2026, 12, 12, 9, 0, 0, DateTimeKind.Utc);
        var svc = new RxMatchService(Index(), () => now);
        svc.SetLatest(Rx("a", "김길동", "645900370"));
        svc.SetLatest(Rx("b", "김길순", "645900999"));

        var r = svc.Check("8800000000022");      // 먼저 인식한 환자의 약
        Assert.Equal(RxMatchKind.Match, r.Kind);
        Assert.Equal("김길동", r.PatientName);

        var r2 = svc.Check("8800000000046");
        Assert.Equal("김길순", r2.PatientName);

        svc.Remove("a");
        var r3 = svc.Check("8800000000022");
        Assert.Equal(RxMatchKind.NotInPrescription, r3.Kind);
        Assert.Equal("김길순", r3.PatientName);

        Assert.Equal(1, svc.Remove(null));
        Assert.Empty(svc.Recent());
    }
}
