using RxScanner.Models;
using RxScanner.Services;
using Xunit;

namespace RxScanner.Tests;

public class LabelDraftTests
{
    private static BarcodeProductIndex Index()
    {
        var index = new BarcodeProductIndex();
        index.LoadFromLines(
        [
            "한글상품명,업체명,약품규격,제품총수량,제형구분,포장형태,품목기준코드,품목허가일자,전문일반구분,대표코드,표준코드,제품코드(개정후),일반명코드(성분명코드),비고,취소일자",
            "가짜정500밀리그램,(주)시험,1정,30,정제,병,200000001,2020-01-01,전문의약품,8800000000015,8800000000022,645900370,123456ATB,,",
            "가짜캡슐,(주)시험,1캡슐,30,캡슐제,병,200000003,2020-01-01,전문의약품,8800000000046,8800000000046,645900380,123457ACH,,"
        ]);
        return index;
    }

    [Fact]
    public void QR_주소에는_품목기준코드만_들어간다()
    {
        Assert.Equal("HTTPS://PHARMACYINFO.CO.KR/RX/200000001-200000003",
            LabelDraftBuilder.BuildQrUrl(["200000001", null, "200000003", "200000001", "김길동"]));
        Assert.Null(LabelDraftBuilder.BuildQrUrl([null, ""]));
    }

    [Fact]
    public void QR_사이트_주소는_약국이_바꿀_수_있다()
    {
        string[] seqs = ["200000001", "200000003"];
        Assert.Equal("HTTPS://PHARMACYINFO.CO.KR/RX/200000001-200000003", LabelDraftBuilder.BuildQrUrl(seqs, ""));
        Assert.Equal("https://mypharm.kr/RX/200000001-200000003", LabelDraftBuilder.BuildQrUrl(seqs, "https://mypharm.kr/"));
        Assert.Equal("https://mypharm.kr/drug?ids=200000001-200000003", LabelDraftBuilder.BuildQrUrl(seqs, "https://mypharm.kr/drug?ids={CODES}"));
        // 잘못된 주소는 저장을 막고, 이미 들어 있으면 기본 주소를 씀
        Assert.False(QrSiteAddress.TryNormalize("mypharm.kr", out _, out _));
        Assert.False(QrSiteAddress.TryNormalize("https://my pharm.kr", out _, out _));
        Assert.False(QrSiteAddress.TryNormalize("javascript:alert(1)", out _, out _));
        Assert.Equal("HTTPS://PHARMACYINFO.CO.KR/RX/200000001-200000003", LabelDraftBuilder.BuildQrUrl(seqs, "ftp://x"));
    }

    [Fact]
    public void 처방전으로_라벨_처음_내용을_만든다()
    {
        var rx = new PrescriptionData { PatientName = "김길동" };
        rx.Drugs.Add(new PrescriptionDrugItem { InsuranceCode = "645900370", DrugName = "가짜정", DailyFrequency = "2" });
        rx.Drugs.Add(new PrescriptionDrugItem { InsuranceCode = "645900380", DrugName = "가짜캡슐", DailyFrequency = "3" });
        rx.Drugs.Add(new PrescriptionDrugItem { InsuranceCode = "999999999", DrugName = "목록에없는약", DailyFrequency = "2" });

        var draft = LabelDraftBuilder.Build(rx, new AppSettings(), Index());

        Assert.Equal("김길동 님", draft.NameLine);
        Assert.Equal("1일 3회", draft.UsageText);
        Assert.Equal("HTTPS://PHARMACYINFO.CO.KR/RX/200000001-200000003", draft.QrUrl);
        Assert.DoesNotContain("김길동", draft.QrUrl);
        Assert.Equal(3, draft.Products.Count);
        Assert.Null(draft.Products[2].ItemSeq);
    }
}
