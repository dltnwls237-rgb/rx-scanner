using System.IO;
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
    public void QR_끝에_약국_번호를_붙인다()
    {
        Assert.Equal("HTTPS://PHARMACYINFO.CO.KR/RX/200000001-200000003/1",
            LabelDraftBuilder.BuildQrUrl(["200000001", "200000003"], "1"));
        // 이상한 번호(숫자 아님·너무 김)는 붙이지 않음
        Assert.Equal("HTTPS://PHARMACYINFO.CO.KR/RX/200000001", LabelDraftBuilder.BuildQrUrl(["200000001"], "1a"));
        Assert.Equal("HTTPS://PHARMACYINFO.CO.KR/RX/200000001", LabelDraftBuilder.BuildQrUrl(["200000001"], "1234567"));
        Assert.Null(LabelDraftBuilder.BuildQrUrl([null], "1"));
    }

    [Fact]
    public void 약국_번호는_설정이_먼저_없으면_라벨_프로그램_파일()
    {
        string file = Path.Combine(Path.GetTempPath(), $"qr-pharmacy-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(file, "{\"pharmacyId\":\"2\"}");
            Assert.Equal("2", PharmacyTag.Resolve(new AppSettings(), file));
            Assert.Equal("7", PharmacyTag.Resolve(new AppSettings { QrPharmacyId = "7" }, file));
            Assert.Null(PharmacyTag.Resolve(new AppSettings(), file + ".none"));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void 처방전으로_라벨_처음_내용을_만든다()
    {
        var rx = new PrescriptionData { PatientName = "김길동" };
        rx.Drugs.Add(new PrescriptionDrugItem { InsuranceCode = "645900370", DrugName = "가짜정", DailyFrequency = "2" });
        rx.Drugs.Add(new PrescriptionDrugItem { InsuranceCode = "645900380", DrugName = "가짜캡슐", DailyFrequency = "3" });
        rx.Drugs.Add(new PrescriptionDrugItem { InsuranceCode = "999999999", DrugName = "목록에없는약", DailyFrequency = "2" });

        var draft = LabelDraftBuilder.Build(rx, new AppSettings { QrPharmacyId = "1" }, Index());

        Assert.Equal("김길동 님", draft.NameLine);
        Assert.Equal("1일 3회", draft.UsageText);
        Assert.Equal("HTTPS://PHARMACYINFO.CO.KR/RX/200000001-200000003/1", draft.QrUrl);
        Assert.DoesNotContain("김길동", draft.QrUrl);
        Assert.Equal(3, draft.Products.Count);
        Assert.Null(draft.Products[2].ItemSeq);
    }
}
