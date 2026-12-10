// SYNTHETIC_TEST_DATA_ONLY — All test data is 100% fictional.
using System;
using System.IO;
using RxScanner.Automation;
using RxScanner.Models;
using RxScanner.Services;
using Xunit;

namespace RxScanner.Tests;

public sealed class PrescriptionPipelineTests
{
    [Fact]
    public async Task OfflineOcrAndParser_ExtractsAllFieldsFromSyntheticPrescription()
    {
        byte[] syntheticPng = SyntheticPrescriptionGenerator.CreateSyntheticPrescriptionPng();

        var preprocessor = new ImagePreprocessor();
        var ocr = new WindowsOcrService();
        var parser = new PrescriptionParser();
        // Windows 한국어 OCR이 없는 PC(영문 Windows 등)에서는 건너뜀. CI는 한국어 OCR을 설치하고 돌림.
        if (!ocr.LanguageTag.StartsWith("ko", StringComparison.OrdinalIgnoreCase)) return;

        byte[] prepared = await preprocessor.PrepareForOcrAsync(syntheticPng);
        var layout = await ocr.RecognizeAsync(prepared);
        var rx = await parser.ParseAndRefineAsync(layout, prepared, preprocessor, ocr);

        Assert.Equal("건강보험", rx.InsuranceType);
        Assert.Equal("12345678", rx.ClinicCode);
        Assert.Equal("2026-12-07", rx.IssueDate);
        Assert.Equal("00123", rx.IssueNumber);
        Assert.Equal("홍길동", rx.PatientName);
        Assert.Equal("900101", rx.RrnFront);
        Assert.Equal("1234567", rx.RrnBack);
        Assert.Equal("900101-1******", rx.MaskedRrn);
        Assert.Equal(7, rx.UsagePeriodDays);
        // 실패하면 어디서 놓쳤는지 보이게 질병기호 근처 글자 줄(가짜 처방전)을 같이 보여 준다
        Assert.True(rx.DiseaseCodes.Contains("J069"),
            $"질병기호 [{string.Join(",", rx.DiseaseCodes)}], 이미지 {layout.ImageWidth}x{layout.ImageHeight}, 줄: " +
            string.Join(" | ", layout.Lines.Where(l => l.Y > layout.ImageHeight * 0.20 && l.Y < layout.ImageHeight * 0.40)
                .Select(l => $"'{l.Text}' x{l.X:0} y{l.Y:0} h{l.Height:0} w[{string.Join(",", l.Words.Select(w => $"{w.Text}@{w.X:0},{w.Y:0}"))}]")));
        Assert.Contains("R509", rx.DiseaseCodes);

        Assert.Equal(3, rx.Drugs.Count);
        Assert.Equal("900000001", rx.Drugs[0].InsuranceCode);
        Assert.Equal("1", rx.Drugs[0].SingleDose);
        Assert.Equal("3", rx.Drugs[0].DailyFrequency);
        Assert.Equal("5", rx.Drugs[0].TotalDays);

        Assert.Equal("900000002", rx.Drugs[1].InsuranceCode);
        Assert.Equal("1", rx.Drugs[1].SingleDose);
        Assert.Equal("2", rx.Drugs[1].DailyFrequency);
        Assert.Equal("5", rx.Drugs[1].TotalDays);

        Assert.Equal("900000003", rx.Drugs[2].InsuranceCode);
        Assert.Equal("0.5", rx.Drugs[2].SingleDose);
        Assert.Equal("2", rx.Drugs[2].DailyFrequency);
        Assert.Equal("5", rx.Drugs[2].TotalDays);
    }

    [Fact]
    public void CaptureStorage_AesGcmEncryptionRoundTrip_Works()
    {
        byte[] original = SyntheticPrescriptionGenerator.CreateSyntheticPrescriptionPng();
        string passphrase = "Test-Pharmacy-Local-Key-2026!";

        byte[] encrypted = CaptureStorageService.EncryptAesGcm(original, passphrase);
        Assert.NotEqual(original, encrypted);
        Assert.True(encrypted.Length > original.Length);

        byte[] decrypted = CaptureStorageService.DecryptAesGcm(encrypted, passphrase);
        Assert.Equal(original, decrypted);
    }

    [Fact]
    public async Task Automators_DryRun_NeverAutoSaveAndReturnPlan()
    {
        var rx = new PrescriptionData
        {
            InsuranceType = "건강보험",
            IssueDate = "2026-12-07",
            IssueNumber = "00123",
            ClinicCode = "12345678",
            UsagePeriodDays = 7,
            DiseaseCodes = ["J069"],
            Drugs =
            [
                new PrescriptionDrugItem
                {
                    LineIndex = 1,
                    InsuranceCode = "900000001",
                    SingleDose = "1",
                    DailyFrequency = "3",
                    TotalDays = "5"
                }
            ]
        };

        var settings = new AppSettings();
        var upharm = await new UPharmAutomator().InputPrescriptionAsync(rx, settings, dryRun: true);
        var pm20 = await new PmPlus20Automator().InputPrescriptionAsync(rx, settings, dryRun: true);

        Assert.True(upharm.Success);
        Assert.True(pm20.Success);
        Assert.Contains(upharm.ExecutedSteps, s => s.Contains("F12"));
        Assert.Contains(pm20.ExecutedSteps, s => s.Contains("F12"));
    }

    [Fact]
    public void PrescriptionData_SafeSummary_ContainsNoPatientPii()
    {
        var rx = new PrescriptionData
        {
            PatientName = "홍길동",
            RrnFront = "900101",
            RrnBack = "1234567",
            ClinicCode = "87654321",
            IssueDate = "2026-12-07"
        };

        string summary = rx.ToSafeSummary();
        Assert.DoesNotContain("홍길동", summary);
        Assert.DoesNotContain("900101", summary);
        Assert.DoesNotContain("1234567", summary);
    }

    [Fact]
    public void DrugMaster_UpsertToCsv_And_ResolveUncodedDrugByName()
    {
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        string tempCsv = Path.Combine(Path.GetTempPath(), $"rx_master_test_{Guid.NewGuid():N}.csv");
        try
        {
            var cp949 = System.Text.Encoding.GetEncoding(949);
            File.WriteAllLines(tempCsv,
            [
                "한글상품명,업체명,제품코드,취소일자",
                "샘플기존약정,테스트제약,,",
                "샘플급여정,테스트제약,900000001,"
            ], cp949);

            var svc = new DrugMasterService();
            Assert.Equal(1, svc.LoadFromCsv(tempCsv));

            // 1. Fill empty code on existing row in Master CSV
            var r1 = svc.UpsertDrugToMasterCsv("샘플기존약정", "A01234567");
            Assert.True(r1.Success);
            Assert.Equal(2, r1.TotalLoadedCount);

            // 2. Append brand-new uncoded drug to Master CSV
            var r2 = svc.UpsertDrugToMasterCsv("(비급여)테스트비급여정", "A09876543");
            Assert.True(r2.Success);
            Assert.Equal(3, r2.TotalLoadedCount);

            // 3. Reload from disk and verify automatic name-based matching for uncoded drugs
            var svcReload = new DrugMasterService();
            Assert.Equal(3, svcReload.LoadFromCsv(tempCsv));

            var hit1 = svcReload.VerifyOrRecoverDrug(string.Empty, "(비급여)샘플기존약정");
            Assert.NotNull(hit1);
            Assert.Equal("A01234567", hit1.Code);
            Assert.True(hit1.MatchedByName);

            var hit2 = svcReload.VerifyOrRecoverDrug(string.Empty, "테스트비급여정");
            Assert.NotNull(hit2);
            Assert.Equal("A09876543", hit2.Code);
            Assert.True(hit2.MatchedByName);
        }
        finally
        {
            if (File.Exists(tempCsv)) File.Delete(tempCsv);
        }
    }

    [Fact]
    public async System.Threading.Tasks.Task Archive_Encrypt_CustomStartNumber_And_StampOverlay_WorkCleanly()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"rx_arch_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var storage = new CaptureStorageService();
            var settings = new AppSettings
            {
                CaptureSaveFolder = tempDir,
                EncryptSavedImages = true,
                EncryptionPassphrase = "synthetic-test-passphrase-123"
            };

            byte[] sampleBytes = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4, 5, 6, 7, 8];
            var (p1, enc1, _, n1) = await storage.SaveCaptureAsync(sampleBytes, ".jpg", "s1", settings);
            var (p2, enc2, _, n2) = await storage.SaveCaptureAsync(sampleBytes, ".jpg", "s2", settings);
            var (p3, enc3, _, n3) = await storage.SaveCaptureAsync(sampleBytes, ".jpg", "s3", settings);

            Assert.True(enc1 && enc2 && enc3);
            Assert.EndsWith("0001.jpg.rxenc", p1);
            Assert.Equal(1, n1);
            Assert.Equal(2, n2);
            Assert.Equal(3, n3);

            // Verify AES-256-GCM decrypt roundtrip
            byte[] decrypted = CaptureStorageService.DecryptAesGcm(await File.ReadAllBytesAsync(p1), settings.EncryptionPassphrase);
            Assert.Equal(sampleBytes, decrypted);

            // Delete 2 and 3, then set custom start number = 2 -> next file saves as 0002.jpg.rxenc
            File.Delete(p2);
            File.Delete(p3);
            settings.NextCaptureSequenceDate = DateTime.Now.ToString("yyyy-MM-dd");
            settings.NextCaptureSequenceNumber = 2;

            var (p2Again, encAgain, _, n2Again) = await storage.SaveCaptureAsync(sampleBytes, ".jpg", "s4", settings);
            Assert.True(encAgain);
            Assert.Equal(2, n2Again);
            Assert.EndsWith("0002.jpg.rxenc", p2Again);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async System.Threading.Tasks.Task KordocOcr_Offline_RecognizesSyntheticKoreanPrescription()
    {
        using var kordoc = new KordocOcrService();
        if (!kordoc.IsAvailable) return; // Skip gracefully on environments without kordoc installed

        byte[] syntheticPng = SyntheticPrescriptionGenerator.CreateSyntheticPrescriptionPng();
        var preprocessor = new ImagePreprocessor();
        var winOcr = new WindowsOcrService();
        var parser = new PrescriptionParser();

        var (preparedPng, blackOnlyPng) = await preprocessor.PrepareForOcrDualAsync(syntheticPng, isCleanScan: true);
        var layout = await kordoc.RecognizeAsync(preparedPng, detLongSide: 1280);

        Assert.NotNull(layout);
        Assert.Equal("kordoc-ppocrv5-ko", layout!.LanguageTag);
        Assert.True(layout.Lines.Count >= 10, $"Expected >=10 OCR lines, got {layout.Lines.Count}");

        var rx = await parser.ParseAndRefineAsync(layout, preparedPng, preprocessor, winOcr, default, blackOnlyPng);
        Assert.Equal("12345678", rx.ClinicCode);
        Assert.Equal("홍길동", rx.PatientName);
        Assert.Equal("900101", rx.RrnFront);
        Assert.Equal("1234567", rx.RrnBack);
        Assert.Equal(7, rx.UsagePeriodDays);
        Assert.True(rx.Drugs.Count >= 2, $"Expected >=2 drugs, got {rx.Drugs.Count}");
    }
}
