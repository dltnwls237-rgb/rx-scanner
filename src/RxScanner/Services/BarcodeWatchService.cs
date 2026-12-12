using System.Windows.Threading;
using RxScanner.Automation;

namespace RxScanner.Services;

/// <summary>
/// 바코드를 받아(뒤에서 듣는 키보드 방식 리더기 · 유팜에서 찍어 밴플러스 기록에 남은 것 · 화면에서 직접 넣은 것)
/// 가장 최근 처방전과 맞춰 보고 맨 앞 팝업을 띄운다 (2026-12-12 약사님 요청).
/// 창을 띄울 전용 화면 스레드(STA) 하나를 계속 켜 둔다.
/// </summary>
public sealed class BarcodeWatchService : IHostedService, IDisposable
{
    private readonly RxMatchService _match;
    private readonly BarcodeProductIndex _index;
    private readonly SettingsService _settings;
    private readonly ILogger<BarcodeWatchService> _logger;
    private readonly MatchPopup _popup = new();
    private Dispatcher? _dispatcher;
    private RawKeyboardListener? _keyboard;
    private VanPlusLogWatcher? _vanPlus;
    private string _lastCode = string.Empty;
    private DateTime _lastAt = DateTime.MinValue;
    private readonly object _gate = new();

    public BarcodeWatchService(RxMatchService match, BarcodeProductIndex index, SettingsService settings, ILogger<BarcodeWatchService> logger)
    {
        _match = match;
        _index = index;
        _settings = settings;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // 약가마스터에서 바코드 목록 읽기(31만 줄, 뒤에서)
        _ = Task.Run(() =>
        {
            try
            {
                int n = _index.LoadFromCsv(_settings.Get().DrugMasterCsvPath);
                if (n == 0)
                {
                    string? bundled = BundledDrugMaster.FindNewest(AppContext.BaseDirectory);
                    if (bundled is not null) n = _index.LoadFromCsv(bundled);
                }
                _logger.LogInformation("Barcode index loaded: {Count}", n);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Barcode index load failed: {Type}", ex.GetType().Name);
            }
        });

        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            _dispatcher = Dispatcher.CurrentDispatcher;
            try
            {
                _keyboard = new RawKeyboardListener();
                _keyboard.BarcodeReceived += (code, _, _) => OnBarcode(code, "reader");
                _keyboard.Start();
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Keyboard reader listener failed: {Type}", ex.GetType().Name);
            }
            ready.TrySetResult();
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Name = "RxScanner.Ui";
        thread.Start();

        try
        {
            _vanPlus = new VanPlusLogWatcher(@"C:\LitePOS");
            _vanPlus.BarcodeReceived += code => OnBarcode(code, "vanplus");
        }
        catch
        {
            // 밴플러스가 없는 약국
        }

        return ready.Task;
    }

    /// <summary>바코드 하나를 처리한다. 화면(직접 입력)에서 부르면 팝업 내용과 같은 결과를 돌려준다.</summary>
    public RxMatchResult OnBarcode(string code, string source)
    {
        var result = _match.Check(code);

        // 리더기와 밴플러스 기록 양쪽에서 같은 바코드가 2초 안에 오면 한 번만
        string key = BarcodeProductIndex.NormalizeBarcode(code) ?? code;
        lock (_gate)
        {
            bool duplicate = key == _lastCode && (DateTime.UtcNow - _lastAt).TotalSeconds < 2;
            _lastCode = key;
            _lastAt = DateTime.UtcNow;
            if (duplicate) return result;
        }

        if (ShouldPopup(result, source))
            _dispatcher?.BeginInvoke(() => _popup.Show(result));
        return result;
    }

    /// <summary>
    /// 약국에서는 일반약 판매 등으로 하루 종일 바코드를 찍으므로, 뒤에서 들은 바코드는 조용히 넘길 것을 넘긴다:
    /// 처방전이 아직 없을 때, 약가 목록에 없는 바코드, 처방전에 없는 일반약은 팝업을 띄우지 않는다.
    /// 화면에서 직접 넣은 바코드는 언제나 결과를 보여 준다.
    /// </summary>
    public static bool ShouldPopup(RxMatchResult result, string source)
    {
        if (source == "manual") return true;
        return result.Kind switch
        {
            RxMatchKind.Match => true,
            RxMatchKind.NotInPrescription => result.IsPrescriptionDrug || result.InsuranceCode.Length > 0,
            _ => false
        };
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Dispose();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _vanPlus?.Dispose();
        _vanPlus = null;
        var d = _dispatcher;
        _dispatcher = null;
        if (d is not null)
        {
            try
            {
                d.BeginInvoke(() => { _keyboard?.Dispose(); _keyboard = null; });
                d.BeginInvokeShutdown(DispatcherPriority.Background);
            }
            catch
            {
            }
        }
    }
}
