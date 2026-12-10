using System.Runtime.InteropServices;
using SkiaSharp;
using Windows.Devices.Enumeration;
using Windows.Devices.Scanners;
using Windows.Storage;

namespace RxScanner.Services;

public sealed record WiaScannerInfo(string DeviceId, string Name, string Manufacturer);

public sealed record WiaScanOutput(byte[] ImageBytes, string Extension, string ScannerName, int Dpi, string UsedSource);

/// <summary>
/// Universal, manufacturer-agnostic Windows scanner driver supporting:
/// 1) Modern WinRT Windows.Devices.Scanners.ImageScanner (USB WIA + Wi-Fi/LAN WSD + eSCL AirScan/Mopria — e.g. Epson L5290 network, Canon, HP, Brother, Samsung)
/// 2) Legacy COM WIA.DeviceManager fallback (older USB WIA 1.0 scanners)
/// Zero external NuGet dependencies, 100% offline.
/// </summary>
public sealed class WiaScannerService
{
    private const string WinRtPrefix = "winrt:";
    private const string TwainPrefix = "twain:";
    private const string ComPrefix = "wia:";
    private const int WiaScannerDeviceType = 1;
    private const string FormatJpeg = "{B96B3CAE-0728-11D3-9D7B-0000F81EF32E}";
    private const string FormatPng = "{B96B3CAF-0728-11D3-9D7B-0000F81EF32E}";
    private const string FormatBmp = "{B96B3CAB-0728-11D3-9D7B-0000F81EF32E}";

    private const int PropDocHandlingStatus = 3087; // bit 1 = FEED_READY
    private const int PropDocHandlingSelect = 3088; // 1 = FEEDER, 2 = FLATBED
    private const int PropPages = 3096;

    private const int PropCurIntent = 6146; // 1 = Color, 2 = Grayscale, 4 = B&W
    private const int PropXRes = 6147;
    private const int PropYRes = 6148;
    private const int PropXPos = 6149;
    private const int PropYPos = 6150;
    private const int PropXExtent = 6151;
    private const int PropYExtent = 6152;

    private const int WiaErrPaperEmpty = unchecked((int)0x80210003);

    private readonly SemaphoreSlim _scanLock = new(1, 1);

    public async Task<List<WiaScannerInfo>> ListScannersAsync(CancellationToken ct = default)
    {
        var results = new List<WiaScannerInfo>();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Primary: Modern WinRT ImageScanner (discovers USB WIA + Wi-Fi/LAN WSD + eSCL/AirScan network scanners!)
        try
        {
            var winRtDevices = await DeviceInformation.FindAllAsync(DeviceClass.ImageScanner).AsTask(ct);
            foreach (var dev in winRtDevices)
            {
                if (!dev.IsEnabled) continue;
                string name = string.IsNullOrWhiteSpace(dev.Name) ? "Windows 스캐너" : dev.Name.Trim();
                results.Add(new WiaScannerInfo(WinRtPrefix + dev.Id, name, "WinRT/WSD/eSCL"));
                seenNames.Add(name);
            }
        }
        catch { }

        // 2. Universal 64-bit TWAIN 2.x (covers network & USB Epson Scan 2, Fujitsu, Canon DR, Brother, HP, Samsung!)
        try
        {
            var twainDevices = await RunOnStaThreadAsync(TwainScannerService.ListSourcesOnSta, ct);
            foreach (var d in twainDevices)
            {
                if (!seenNames.Contains(d.Name))
                {
                    results.Add(d);
                    seenNames.Add(d.Name);
                }
            }
        }
        catch { }

        // 3. Fallback: Legacy COM WIA.DeviceManager (adds any older USB WIA 1.0 scanner not already listed)
        try
        {
            var comDevices = await RunOnStaThreadAsync(ListScannersInternal, ct);
            foreach (var d in comDevices)
            {
                if (!seenNames.Contains(d.Name))
                {
                    results.Add(d with { DeviceId = ComPrefix + d.DeviceId });
                    seenNames.Add(d.Name);
                }
            }
        }
        catch { }

        return results;
    }

    public async Task<WiaScanOutput> ScanSinglePageAsync(
        string? preferredDeviceId,
        int dpi,
        string colorMode,
        string sourceMode,
        CancellationToken ct = default)
    {
        int safeDpi = Math.Clamp(dpi, 100, 1200);
        string safeColor = string.Equals(colorMode, "gray", StringComparison.OrdinalIgnoreCase) ? "gray" : "color";
        string safeSource = sourceMode?.ToLowerInvariant() switch
        {
            "adf" => "adf",
            "flatbed" => "flatbed",
            _ => "auto"
        };

        await _scanLock.WaitAsync(ct);
        try
        {
            string targetId = (preferredDeviceId ?? string.Empty).Trim();

            // Auto-pick first available scanner (prefer WinRT network/USB scanner) when none specified
            if (string.IsNullOrEmpty(targetId))
            {
                var available = await ListScannersAsync(ct);
                if (available.Count == 0)
                {
                    throw new InvalidOperationException(
                        "연결된 스캐너를 찾지 못했습니다. 스캐너 전원과 USB/Wi-Fi 연결을 확인한 뒤 '새로고침'을 눌러 주세요.");
                }
                targetId = available[0].DeviceId;
            }

            if (targetId.StartsWith(WinRtPrefix, StringComparison.Ordinal))
            {
                return await ScanWithWinRtAsync(targetId[WinRtPrefix.Length..], safeDpi, safeColor, safeSource, ct);
            }

            if (targetId.StartsWith(TwainPrefix, StringComparison.Ordinal))
            {
                string productName = targetId[TwainPrefix.Length..];
                return await RunOnStaThreadAsync(
                    () => TwainScannerService.ScanSinglePageOnSta(productName, safeDpi, safeColor, safeSource, ct),
                    ct);
            }

            string rawComId = targetId.StartsWith(ComPrefix, StringComparison.Ordinal)
                ? targetId[ComPrefix.Length..]
                : targetId;

            return await RunOnStaThreadAsync(
                () => ScanSinglePageInternal(rawComId, safeDpi, safeColor, safeSource),
                ct);
        }
        finally
        {
            _scanLock.Release();
        }
    }

    private static async Task<WiaScanOutput> ScanWithWinRtAsync(
        string deviceId,
        int dpi,
        string colorMode,
        string sourceMode,
        CancellationToken ct)
    {
        var devInfo = await DeviceInformation.CreateFromIdAsync(deviceId).AsTask(ct);
        string scannerName = devInfo?.Name ?? "Windows 스캐너";

        var scanner = await ImageScanner.FromIdAsync(deviceId).AsTask(ct)
            ?? throw new InvalidOperationException($"스캐너({scannerName})에 연결할 수 없습니다. 전원과 네트워크를 확인해 주세요.");

        // Pick source attempts cleanly based on user choice and scanner hardware support
        var attempts = new List<ImageScannerScanSource>();
        bool hasFeeder = scanner.IsScanSourceSupported(ImageScannerScanSource.Feeder);
        bool hasFlatbed = scanner.IsScanSourceSupported(ImageScannerScanSource.Flatbed);

        if (sourceMode == "adf" && hasFeeder)
            attempts.Add(ImageScannerScanSource.Feeder);
        else if (sourceMode == "flatbed" && hasFlatbed)
            attempts.Add(ImageScannerScanSource.Flatbed);
        else
        {
            if (hasFeeder) attempts.Add(ImageScannerScanSource.Feeder);
            if (hasFlatbed) attempts.Add(ImageScannerScanSource.Flatbed);
            if (attempts.Count == 0) attempts.Add(scanner.DefaultScanSource);
        }

        string tempDir = Path.Combine(Path.GetTempPath(), "RxScanner_WiaTmp_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            var folder = await StorageFolder.GetFolderFromPathAsync(tempDir).AsTask(ct);
            Exception? lastEx = null;

            foreach (var src in attempts)
            {
                try
                {
                    ConfigureWinRtSource(scanner, src, dpi, colorMode);
                    var scanRes = await scanner.ScanFilesToFolderAsync(src, folder).AsTask(ct);
                    if (scanRes.ScannedFiles.Count > 0)
                    {
                        string scannedPath = scanRes.ScannedFiles[0].Path;
                        byte[] rawBytes = await File.ReadAllBytesAsync(scannedPath, ct);
                        string ext = Path.GetExtension(scannedPath);
                        if (string.IsNullOrWhiteSpace(ext)) ext = ".jpg";
                        var (finalBytes, finalExt) = NormalizeScannedImage(rawBytes, ext);
                        string usedLabel = src == ImageScannerScanSource.Feeder ? "ADF" : "평판";
                        return new WiaScanOutput(finalBytes, finalExt, scannerName, dpi, usedLabel);
                    }
                }
                catch (Exception ex) when (sourceMode == "auto" && attempts.Count > 1)
                {
                    lastEx = ex;
                }
            }

            throw lastEx ?? new InvalidOperationException("스캐너에서 스캔된 파일을 받지 못했습니다. 용지가 올려져 있는지 확인해 주세요.");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void ConfigureWinRtSource(ImageScanner scanner, ImageScannerScanSource source, int dpi, string colorMode)
    {
        var desiredColor = colorMode == "gray" ? ImageScannerColorMode.Grayscale : ImageScannerColorMode.Color;
        var desiredRes = new ImageScannerResolution { DpiX = dpi, DpiY = dpi };

        if (source == ImageScannerScanSource.Feeder && scanner.FeederConfiguration is { } fc)
        {
            try { fc.MaxNumberOfPages = 1; } catch { }
            try { if (fc.IsColorModeSupported(desiredColor)) fc.ColorMode = desiredColor; } catch { }
            try { fc.DesiredResolution = desiredRes; } catch { }
            try
            {
                if (fc.IsFormatSupported(ImageScannerFormat.Jpeg)) fc.Format = ImageScannerFormat.Jpeg;
                else if (fc.IsFormatSupported(ImageScannerFormat.Png)) fc.Format = ImageScannerFormat.Png;
            }
            catch { }
        }
        else if (source == ImageScannerScanSource.Flatbed && scanner.FlatbedConfiguration is { } fl)
        {
            try { if (fl.IsColorModeSupported(desiredColor)) fl.ColorMode = desiredColor; } catch { }
            try { fl.DesiredResolution = desiredRes; } catch { }
            try
            {
                if (fl.IsFormatSupported(ImageScannerFormat.Jpeg)) fl.Format = ImageScannerFormat.Jpeg;
                else if (fl.IsFormatSupported(ImageScannerFormat.Png)) fl.Format = ImageScannerFormat.Png;
            }
            catch { }
        }
    }

    private static List<WiaScannerInfo> ListScannersInternal()
    {
        var list = new List<WiaScannerInfo>();
        Type? dmType = Type.GetTypeFromProgID("WIA.DeviceManager");
        if (dmType is null) return list;

        dynamic? dm = null;
        try
        {
            dm = Activator.CreateInstance(dmType);
            if (dm is null) return list;

            dynamic infos = dm.DeviceInfos;
            int count = (int)infos.Count;
            for (int i = 1; i <= count; i++)
            {
                dynamic? info = null;
                try
                {
                    info = infos[i];
                    if ((int)info.Type != WiaScannerDeviceType) continue;

                    string id = (string)(info.DeviceID ?? string.Empty);
                    string name = GetPropertyString(info.Properties, "Name") ?? "WIA 스캐너";
                    string mfg = GetPropertyString(info.Properties, "Manufacturer") ?? string.Empty;
                    list.Add(new WiaScannerInfo(id, name, mfg));
                }
                catch { }
                finally
                {
                    ReleaseCom(info);
                }
            }
        }
        catch { }
        finally
        {
            ReleaseCom(dm);
        }

        return list;
    }

    private static WiaScanOutput ScanSinglePageInternal(
        string? preferredDeviceId,
        int dpi,
        string colorMode,
        string sourceMode)
    {
        Type? dmType = Type.GetTypeFromProgID("WIA.DeviceManager")
            ?? throw new InvalidOperationException("이 Windows PC에서 WIA 스캐너 서비스(wiaaut.dll)를 사용할 수 없습니다.");

        dynamic? dm = null;
        dynamic? selectedInfo = null;
        dynamic? device = null;
        try
        {
            dm = Activator.CreateInstance(dmType)
                ?? throw new InvalidOperationException("WIA DeviceManager 초기화 실패");

            dynamic infos = dm.DeviceInfos;
            int count = (int)infos.Count;
            string scannerName = "WIA 스캐너";

            for (int i = 1; i <= count; i++)
            {
                dynamic info = infos[i];
                if ((int)info.Type != WiaScannerDeviceType)
                {
                    ReleaseCom(info);
                    continue;
                }

                string id = (string)(info.DeviceID ?? string.Empty);
                string name = GetPropertyString(info.Properties, "Name") ?? "WIA 스캐너";

                if (!string.IsNullOrWhiteSpace(preferredDeviceId) &&
                    id.Equals(preferredDeviceId, StringComparison.OrdinalIgnoreCase))
                {
                    ReleaseCom(selectedInfo);
                    selectedInfo = info;
                    scannerName = name;
                    break;
                }

                if (selectedInfo is null)
                {
                    selectedInfo = info;
                    scannerName = name;
                }
                else
                {
                    ReleaseCom(info);
                }
            }

            if (selectedInfo is null)
            {
                throw new InvalidOperationException(
                    "연결된 스캐너를 찾지 못했습니다. 스캐너 전원과 USB/Wi-Fi 연결을 확인한 뒤 '새로고침'을 눌러 주세요.");
            }

            device = selectedInfo.Connect();

            // Determine preferred source order: in "auto" mode, try ADF if loaded, else Flatbed (and fall back cleanly if ADF is empty!)
            bool feederReady = (GetPropertyInt(device.Properties, PropDocHandlingStatus) & 1) != 0;
            var attempts = sourceMode switch
            {
                "adf" => new[] { true },
                "flatbed" => new[] { false },
                _ => feederReady ? new[] { true, false } : new[] { false, true }
            };

            Exception? lastEx = null;
            foreach (bool tryFeeder in attempts)
            {
                try
                {
                    SetPropertyInt(device.Properties, PropDocHandlingSelect, tryFeeder ? 1 : 2);
                    if (tryFeeder) SetPropertyInt(device.Properties, PropPages, 1);

                    object item = PickScanItem((object)device, tryFeeder);
                    try
                    {
                        ConfigureScanItem(item, dpi, colorMode);
                        (byte[] rawBytes, string ext) = TransferImage(item);
                        (byte[] finalBytes, string finalExt) = NormalizeScannedImage(rawBytes, ext);
                        return new WiaScanOutput(finalBytes, finalExt, scannerName, dpi, tryFeeder ? "ADF" : "평판");
                    }
                    finally
                    {
                        ReleaseCom(item);
                    }
                }
                catch (COMException cex) when (sourceMode == "auto" && (cex.HResult == WiaErrPaperEmpty || tryFeeder))
                {
                    lastEx = cex;
                }
            }

            throw lastEx ?? new InvalidOperationException("스캐너에서 이미지를 가져오지 못했습니다.");
        }
        catch (COMException cex)
        {
            string friendly = cex.HResult switch
            {
                WiaErrPaperEmpty => "자동급지대(ADF)에 용지가 없습니다. 처방전을 올리거나 급지 방식을 '평판'으로 변경해 주세요.",
                unchecked((int)0x80210006) => "스캐너가 현재 사용 중입니다. 다른 스캔 프로그램(Epson Scan 등)을 닫고 다시 시도해 주세요.",
                unchecked((int)0x80210005) => "스캐너가 오프라인 상태입니다. 전원과 연결을 확인해 주세요.",
                unchecked((int)0x80210015) => "연결된 WIA 스캐너를 찾지 못했습니다.",
                _ => $"스캐너 통신 오류 (0x{cex.HResult:X8}): {cex.Message}"
            };
            throw new InvalidOperationException(friendly, cex);
        }
        finally
        {
            ReleaseCom(device);
            ReleaseCom(selectedInfo);
            ReleaseCom(dm);
        }
    }

    private static object PickScanItem(object deviceObj, bool preferFeeder)
    {
        dynamic device = deviceObj;
        dynamic items = device.Items;
        int count = (int)items.Count;
        if (count <= 0)
            throw new InvalidOperationException("스캐너에서 스캔 항목을 찾지 못했습니다.");

        if (count == 1) return items[1];

        dynamic? chosen = null;
        for (int i = 1; i <= count; i++)
        {
            dynamic candidate = items[i];
            string itemName = (GetPropertyString(candidate.Properties, "Item Name") ?? string.Empty).ToLowerInvariant();
            bool isFeeder = itemName.Contains("feed") || itemName.Contains("adf");
            bool isFlatbed = itemName.Contains("flat") || itemName.Contains("platen");

            if ((preferFeeder && isFeeder) || (!preferFeeder && isFlatbed))
            {
                ReleaseCom(chosen);
                chosen = candidate;
                break;
            }

            if (chosen is null)
                chosen = candidate;
            else
                ReleaseCom(candidate);
        }

        return chosen ?? items[1];
    }

    private static void ConfigureScanItem(object itemObj, int dpi, string colorMode)
    {
        dynamic item = itemObj;
        dynamic props = item.Properties;

        // 1. Color intent: 1 = Color, 2 = Grayscale
        SetPropertyInt(props, PropCurIntent, colorMode == "gray" ? 2 : 1);

        // 2. Resolution (DPI) — clamp to driver's supported range if exposed
        int appliedX = SetPropertyClamped(props, PropXRes, dpi);
        int appliedY = SetPropertyClamped(props, PropYRes, dpi);
        int effDpiX = appliedX > 0 ? appliedX : dpi;
        int effDpiY = appliedY > 0 ? appliedY : dpi;

        // 3. Full A4 area (8.27 x 11.69 inches) starting at (0, 0), safely clamped to scanner bed max!
        SetPropertyInt(props, PropXPos, 0);
        SetPropertyInt(props, PropYPos, 0);
        SetPropertyClamped(props, PropXExtent, (int)Math.Round(8.27 * effDpiX));
        SetPropertyClamped(props, PropYExtent, (int)Math.Round(11.69 * effDpiY));
    }

    private static (byte[] Bytes, string Ext) TransferImage(object itemObj)
    {
        dynamic item = itemObj;
        (string FormatId, string Ext)[] formats =
        [
            (FormatJpeg, ".jpg"),
            (FormatPng, ".png"),
            (FormatBmp, ".bmp")
        ];

        foreach (var (fmtId, ext) in formats)
        {
            dynamic? imageFile = null;
            try
            {
                imageFile = item.Transfer(fmtId);
                byte[] bytes = (byte[])imageFile.FileData.get_BinaryData();
                if (bytes.Length > 0)
                    return (bytes, ext);
            }
            catch
            {
                // Driver does not support this transfer format -> try next
            }
            finally
            {
                ReleaseCom(imageFile);
            }
        }

        // Last resort: driver default transfer format
        dynamic? fallbackImg = null;
        try
        {
            fallbackImg = item.Transfer();
            byte[] bytes = (byte[])fallbackImg.FileData.get_BinaryData();
            string ext = "." + ((string)(fallbackImg.FileExtension ?? "bmp")).TrimStart('.');
            return (bytes, ext);
        }
        finally
        {
            ReleaseCom(fallbackImg);
        }
    }

    /// <summary>
    /// Converts uncompressed WIA BMP transfers (10-25MB) into clean, high-quality JPEG (~250-500KB)
    /// so archived encrypted files stay fast and compact without losing OCR quality.
    /// </summary>
    private static (byte[] Bytes, string Ext) NormalizeScannedImage(byte[] rawBytes, string ext)
    {
        if (!ext.Equals(".bmp", StringComparison.OrdinalIgnoreCase))
            return (rawBytes, ext);

        try
        {
            using var bmp = SKBitmap.Decode(rawBytes);
            if (bmp is not null)
            {
                using var img = SKImage.FromBitmap(bmp);
                using var encoded = img.Encode(SKEncodedImageFormat.Jpeg, 94);
                return (encoded.ToArray(), ".jpg");
            }
        }
        catch { }

        return (rawBytes, ext);
    }

    private static string? GetPropertyString(dynamic props, string nameOrId)
    {
        try
        {
            return props[nameOrId]?.Value?.ToString();
        }
        catch
        {
            return null;
        }
    }

    private static int GetPropertyInt(dynamic props, int propId)
    {
        try
        {
            object? val = props[propId.ToString()]?.Value;
            return val is not null ? Convert.ToInt32(val) : 0;
        }
        catch
        {
            return 0;
        }
    }

    private static void SetPropertyInt(dynamic props, int propId, int value)
    {
        try
        {
            dynamic prop = props[propId.ToString()];
            prop.Value = value;
        }
        catch { }
    }

    private static int SetPropertyClamped(dynamic props, int propId, int desired)
    {
        try
        {
            dynamic prop = props[propId.ToString()];
            int val = desired;
            try
            {
                int subType = (int)prop.SubType;
                if (subType == 1) // RangeSubType
                {
                    int min = (int)prop.SubTypeMin;
                    int max = (int)prop.SubTypeMax;
                    val = Math.Clamp(desired, min, max);
                }
                else if (subType == 2) // ListSubType
                {
                    dynamic list = prop.SubTypeValues;
                    int count = (int)list.Count;
                    int closest = desired;
                    int bestDiff = int.MaxValue;
                    for (int i = 1; i <= count; i++)
                    {
                        int cand = Convert.ToInt32(list[i]);
                        int diff = Math.Abs(cand - desired);
                        if (diff < bestDiff) { bestDiff = diff; closest = cand; }
                    }
                    val = closest;
                }
            }
            catch { }

            prop.Value = val;
            return val;
        }
        catch
        {
            return 0;
        }
    }

    private static Task<T> RunOnStaThreadAsync<T>(Func<T> work, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                tcs.TrySetResult(work());
            }
            catch (OperationCanceledException)
            {
                tcs.TrySetCanceled(ct);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        })
        {
            IsBackground = true
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }

    private static void ReleaseCom(object? obj)
    {
        if (obj is not null && Marshal.IsComObject(obj))
        {
            try { Marshal.FinalReleaseComObject(obj); } catch { }
        }
    }
}
