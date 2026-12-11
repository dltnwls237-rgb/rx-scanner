// SYNTHETIC_TEST_DATA_ONLY — no patient data.
using System;
using System.IO;
using RxScanner.Services;
using Xunit;

namespace RxScanner.Tests;

public sealed class SafetyRulesTests
{
    [Theory]
    [InlineData("2026-12-10 08:59", NightSurchargeDecision.Yes)]           // 목요일 아침 9시 전
    [InlineData("2026-12-10 09:00", NightSurchargeDecision.No)]            // 목요일 주간
    [InlineData("2026-12-10 17:59", NightSurchargeDecision.No)]
    [InlineData("2026-12-10 18:00", NightSurchargeDecision.Yes)]           // 목요일 18시
    [InlineData("2026-12-12 12:59", NightSurchargeDecision.No)]            // 토요일 오전
    [InlineData("2026-12-12 13:00", NightSurchargeDecision.Yes)]           // 토요일 13시 이후
    [InlineData("2026-12-13 11:00", NightSurchargeDecision.AskPharmacist)] // 일요일
    [InlineData("2026-12-25 11:00", NightSurchargeDecision.AskPharmacist)] // 성탄절(금)
    [InlineData("2027-02-09 11:00", NightSurchargeDecision.AskPharmacist)] // 설 대체공휴일(화)
    public void Surcharge_FollowsPharmacyRules(string when, NightSurchargeDecision expected)
    {
        var now = DateTime.ParseExact(when, "yyyy-MM-dd HH:mm", null);
        Assert.Equal(expected, SurchargeCalendar.Decide(now));
    }

    [Fact]
    public void Surcharge_ExtraHolidayFromSettingsCounts()
    {
        var now = new DateTime(2026, 12, 16, 11, 0, 0); // 수요일
        Assert.Equal(NightSurchargeDecision.No, SurchargeCalendar.Decide(now));
        Assert.Equal(NightSurchargeDecision.AskPharmacist, SurchargeCalendar.Decide(now, ["2026-12-16"]));
    }

    [Theory]
    [InlineData("localhost", true)]
    [InlineData("127.0.0.1", true)]
    [InlineData("[::1]", true)]
    [InlineData("192.168.0.10", false)]
    [InlineData("evil.example.com", false)]
    public void LocalOnlyGuard_HostNames(string host, bool ok) =>
        Assert.Equal(ok, LocalOnlyGuard.IsLocalHostName(host));

    [Theory]
    [InlineData("http://localhost:8080", true)]
    [InlineData("http://127.0.0.1:8080", true)]
    [InlineData("https://evil.example.com", false)]
    [InlineData("null", false)]
    public void LocalOnlyGuard_Origins(string origin, bool ok) =>
        Assert.Equal(ok, LocalOnlyGuard.IsLocalOrigin(origin));

    [Fact]
    public void Settings_PassphraseNeverWrittenInPlainText()
    {
        if (!OperatingSystem.IsWindows()) return;
        string dir = Path.Combine(Path.GetTempPath(), "rxs-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string path = Path.Combine(dir, "local_settings.json");
            var svc = new SettingsService(path);
            var s = svc.Get();
            s.EncryptionPassphrase = "synthetic-test-passphrase";
            svc.Update(s);

            string onDisk = File.ReadAllText(path);
            Assert.DoesNotContain("synthetic-test-passphrase", onDisk);

            var reloaded = new SettingsService(path).Get();
            Assert.Equal("synthetic-test-passphrase", reloaded.EncryptionPassphrase);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}

public class ScannerFileCompletenessTests
{
    [Fact]
    public void Pdf_IsComplete_OnlyWithEofMarker()
    {
        var half = System.Text.Encoding.ASCII.GetBytes("%PDF-1.4\n1 0 obj\n<<>>\nendobj\n");
        var full = System.Text.Encoding.ASCII.GetBytes("%PDF-1.4\n1 0 obj\n<<>>\nendobj\ntrailer\n%%EOF\n");
        Assert.False(RxScanner.Services.ScannerFolderWatcherService.LooksComplete(half, "a.pdf"));
        Assert.True(RxScanner.Services.ScannerFolderWatcherService.LooksComplete(full, "a.pdf"));
    }

    [Fact]
    public void Jpeg_IsComplete_OnlyWithEndMarker()
    {
        var body = new byte[40]; body[0] = 0xFF; body[1] = 0xD8;
        Assert.False(RxScanner.Services.ScannerFolderWatcherService.LooksComplete(body, "a.jpg"));
        body[38] = 0xFF; body[39] = 0xD9;
        Assert.True(RxScanner.Services.ScannerFolderWatcherService.LooksComplete(body, "a.jpg"));
    }
}


public class NameRefinerTests
{
    [Theory]
    [InlineData("김길동", "성명 김길동", true, null)]          // 같게 읽음 → 그대로
    [InlineData("김길돔", "성명 김길동", true, "김길동")]      // ㅁ/ㅇ 한 글자 → kordoc
    [InlineData("김길돔", "박철수", true, null)]               // 전혀 다름 → 그대로
    [InlineData("행복약국의원", "명칭 행복얃국의원", false, "행복얃국의원")]
    [InlineData("가나다라마바", "전혀다른병원이름", false, null)]
    public void PickCorrection_OnlyFixesOneOrTwoSyllables(string current, string kordoc, bool person, string? expected)
    {
        Assert.Equal(expected, NameRefiner.PickCorrection(current, kordoc, person));
    }

    [Theory]
    [InlineData("A-CL", true)]        // 약국 자체 비급여 코드 (2026-12-11 약사님)
    [InlineData("A06906591", true)]
    [InlineData("AB-12", true)]
    [InlineData("ABCD", false)]       // 숫자도 '-'도 없는 영문은 코드 아님
    [InlineData("-ACL", false)]
    [InlineData("A CL", false)]
    [InlineData("A1", false)]
    public void CustomPharmacyCode_AcceptsHyphenCodes(string code, bool expected)
    {
        Assert.Equal(expected, RxScanner.Models.PrescriptionDrugItem.IsValidCustomPharmacyCode(code));
    }
}
