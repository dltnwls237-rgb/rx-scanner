using RxScanner.Services;
using Xunit;

namespace RxScanner.Tests;

// 2026-12-12: 바코드 끝자리 검산 숫자 확인(잘못 읽은 값·중간이 잘린 2D 거르기)
public class BarcodeNormalizeTests
{
    [Theory]
    [InlineData("8806427070921", "8806427070921")]          // 일자 바코드, 검산 맞음
    [InlineData("8806427070922", null)]                     // 끝자리 틀림
    [InlineData("08806427070921", "8806427070921")]         // 14자리
    [InlineData("08806427070920", null)]
    [InlineData("0108806427070921172812311012345", "8806427070921")] // 2D(GS1)
    [InlineData("0108806427070929172812311012345", null)]   // 2D인데 상품코드 검산 틀림
    [InlineData("]d20108806427070921172812311012345", "8806427070921")]
    [InlineData("(01)08806427070921(17)281231", "8806427070921")]
    public void 검산_숫자가_맞을_때만_상품코드(string scanned, string? expected) =>
        Assert.Equal(expected, BarcodeProductIndex.NormalizeBarcode(scanned));

    [Theory]
    [InlineData("8800000000015", true)]
    [InlineData("8800000009999", false)]
    [InlineData("08800000000022", true)]
    [InlineData("880000000002", false)] // 12자리는 여기서 안 받음
    public void GTIN_검산(string digits, bool ok) =>
        Assert.Equal(ok, BarcodeProductIndex.IsValidGtin(digits));
}
