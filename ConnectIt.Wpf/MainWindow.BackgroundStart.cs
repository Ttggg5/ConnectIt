using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;

namespace ConnectIt.Wpf;

// 開機自動啟動(--minimized)時在背景完成視窗載入,以及網路變化後重新綁定裝置探索。
public partial class MainWindow
{
    // 網路變化事件通常會連續觸發好幾次(網卡啟用、拿到 IPv6、DHCP 配到 IPv4…),等安定下來再處理一次就好。
    private static readonly TimeSpan NetworkChangeDebounce = TimeSpan.FromSeconds(2);

    private bool _isLoadingInBackground;
    private DispatcherTimer? _networkChangeTimer;

    /// <summary>
    /// 不顯示視窗,但完整跑過一次載入流程,之後停在系統匣。
    /// 從來沒有 Show() 過的視窗不會觸發 Loaded,而監聽/廣播(<see cref="MainWindow_Loaded"/>)與 DialogHost
    /// 的註冊都靠它——所以不能只是「不呼叫 Show()」,否則其他裝置找不到這台,也沒辦法跳出連線確認。
    /// 這裡先用 DWM 把視窗遮蔽(完全不會畫到螢幕上)再 Show(),載入完成後立刻 Hide() 並還原。
    /// </summary>
    public void LoadInBackground()
    {
        _isLoadingInBackground = true;
        SetCloaked(true);
        ShowInTaskbar = false;
        ShowActivated = false;

        // ContextIdle 排在 Loaded 之後,確保視窗內所有元素的 Loaded 都已經觸發完才隱藏。
        Loaded += (_, _) => Dispatcher.BeginInvoke(FinishBackgroundLoad, DispatcherPriority.ContextIdle);
        Show();
    }

    /// <summary>結束背景載入、還原成一般的隱藏視窗。使用者在載入途中就要求開啟視窗時,由 App.ShowMainWindow 提前呼叫。</summary>
    public void FinishBackgroundLoad()
    {
        if (!_isLoadingInBackground)
        {
            return;
        }

        _isLoadingInBackground = false;
        Hide();
        ShowInTaskbar = true;
        ShowActivated = true;
        SetCloaked(false);
    }

    private void SetCloaked(bool cloaked)
    {
        const int dwmwaCloak = 13;
        var value = cloaked ? 1 : 0;

        // 失敗(回傳錯誤碼)時頂多是啟動時視窗閃一下,不影響功能,所以不檢查結果。
        _ = DwmSetWindowAttribute(new WindowInteropHelper(this).EnsureHandle(), dwmwaCloak, ref value, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int valueSize);

    // ===================== 網路變化 =====================

    /// <summary>開機自動啟動時 Wi-Fi 常常還沒連上,要等拿到 IP 之後重新綁定與廣播,其他裝置才找得到這台。</summary>
    private void StartNetworkChangeMonitoring()
    {
        _networkChangeTimer = new DispatcherTimer { Interval = NetworkChangeDebounce };
        _networkChangeTimer.Tick += (_, _) =>
        {
            _networkChangeTimer.Stop();
            ApplyNetworkChange();
        };
        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
    }

    private void StopNetworkChangeMonitoring()
    {
        NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        _networkChangeTimer?.Stop();
    }

    // 從系統的背景執行緒觸發,排回 UI 執行緒重新計時。
    private void OnNetworkAddressChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(() =>
    {
        _networkChangeTimer?.Stop();
        _networkChangeTimer?.Start();
    });

    private void ApplyNetworkChange()
    {
        _discovery.RebindNetwork();
        _videoDiscovery.RebindNetwork();

        // 位址沒變的話 Advertise() 會自己略過,不會產生重複的項目。
        AdvertiseCurrentName();
    }
}
