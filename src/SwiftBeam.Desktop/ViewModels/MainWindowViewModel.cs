using System.Collections.ObjectModel;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using SwiftBeam.Core.Client;
using SwiftBeam.Core.Discovery;
using SwiftBeam.Core.Protocol;
using SwiftBeam.Core.Security;
using SwiftBeam.Core.Server;
using SwiftBeam.Core.Settings;
using SwiftBeam.Core.Sync;
using SwiftBeam.Core.SystemIntegration;
using SwiftBeam.Core.Updates;

namespace SwiftBeam.Desktop.ViewModels;

public enum ConnectPopoverStep
{
    PickTarget = 0,
    ManualEntry = 1,
    EnterPin = 2
}

public readonly record struct ConnectAttemptResult(bool Success, bool IsAuthError, string? Error);
public readonly record struct ConnectedPeerSnapshot(string DeviceName, string Host, int Port, bool UseTls, string Pin);

public sealed class MainWindowViewModel : ObservableObject, IAsyncDisposable
{
    private readonly AppSettings _settings;
    private readonly FileShareServer _server;
    private readonly InstallerWebServer _installerServer;
    private readonly WebPortalServer _webPortal;
    private readonly PeerDiscoveryService _discovery;
    private readonly TransferClient _browseClient = new();
    private readonly TransferManager _transferManager = new();
    private readonly AutoSyncManager _autoSyncManager;
    private readonly SleepInhibitor _sleepInhibitor = new();
    private readonly Dictionary<string, TransferItemViewModel> _transferMap = new();
    private readonly List<TransferHistoryItemViewModel> _allHistoryItems = [];
    private readonly HashSet<string> _recordedHistoryIds = [];

    private readonly List<RemoteEntryViewModel> _allLocalEntries = [];
    private readonly List<RemoteEntryViewModel> _allRemoteEntries = [];

    private static readonly IBrush ServerOnlineBrush = SolidColorBrush.Parse("#10B981");
    private static readonly IBrush ServerOfflineBrush = SolidColorBrush.Parse("#64748B");
    private static readonly IBrush TailscaleWarnBrush = SolidColorBrush.Parse("#F59E0B");
    private static readonly IBrush TailscaleOnlineBrush = SolidColorBrush.Parse("#38BDF8");
    private static readonly IBrush NavActiveBg = SolidColorBrush.Parse("#8B5CF6");
    private static readonly IBrush NavInactiveBg = Brushes.Transparent;
    private static readonly IBrush NavActiveFg = Brushes.White;
    private static readonly IBrush NavInactiveFg = SolidColorBrush.Parse("#94A3B8");

    private int _activeTabIndex; // 0 = File Transfer, 1 = Auto-Sync, 2 = History & Log, 3 = Host & Settings
    private bool _isTransferPanelExpanded = true;
    private bool _isServerRunning;
    private bool _isInstallerServerRunning;
    private string _installerUrl = string.Empty;
    private string _installerStatusText = string.Empty;
    private int _installerDownloadsCount;
    private bool _isWebPortalRunning;
    private string _webPortalUrl = string.Empty;
    private string _webPortalStatusText = "Off — scan QR from any phone or browser";
    private bool _webPortalQrIncludePin = true;
    private WriteableBitmap? _webPortalQrBitmap;
    private int _activeIncomingClients;
    private string _totalServedText = "0 B";
    private string _primaryAddressText = "Detecting network...";
    private TailscaleStatusSnapshot _tailscaleStatus = TailscaleStatusSnapshot.NotInstalled;

    private PeerItemViewModel? _selectedPeer;
    private SavedPeerEntry? _selectedSavedPeer;
    private PeerEndpoint? _selectedPeerEndpoint;
    private string _connectHost = string.Empty;
    private string _connectPort = ProtocolConstants.DefaultTransferPort.ToString();
    private string _connectPin = string.Empty;
    private bool _rememberPin = true;
    private bool _connectUseTls = true;
    private bool _isConnecting;
    private bool _isConnected;
    private ConnectedPeerMetadata? _connectedPeer;
    private ConnectionTarget? _lastConnectionTarget;
    private DateTime _lastAutoRefreshUtc = DateTime.MinValue;
    private DateTime _lastHostPullRefreshUtc = DateTime.MinValue;
    private string _connectedEndpointSummary = string.Empty;
    private string _connectionError = string.Empty;
    private ConnectPopoverStep _connectStep = ConnectPopoverStep.PickTarget;
    private string _connectTargetDisplayName = string.Empty;
    private string? _activeReverseToken;
    private bool _isMutualReverseConnection;
    private string? _mutualPeerRemoteAddress;

    // Local browser (Left Pane)
    private string _localPath = string.Empty;
    private string _localPathInput = string.Empty;
    private bool _isEditingLocalPath;
    private string _localSearchFilter = string.Empty;
    private string _localSelectionText = "0 items";
    private string _localFreeSpaceText = string.Empty;
    private long? _localFreeDiskBytes;
    private string _localEmptyMessage = string.Empty;
    private string _localSortColumn = "Name";
    private bool _localSortAsc = true;

    // Remote browser (Right Pane)
    private string _remotePath = string.Empty;
    private string _remotePathInput = string.Empty;
    private bool _isEditingRemotePath;
    private string _remoteSearchFilter = string.Empty;
    private string _remoteSelectionText = "Not connected";
    private string _remoteFreeSpaceText = string.Empty;
    private long? _remoteFreeDiskBytes;
    private string _remoteEmptyMessage = string.Empty;
    private string _remoteSortColumn = "Name";
    private bool _remoteSortAsc = true;

    // Queue & History extras
    private bool _hasFailedTransfers;
    private int _postTransferActionIndex;
    private string _historySearchFilter = string.Empty;

    // Resizable Transfer Queue & History column widths (pixels; Name column is flexible *)
    private double _transferColDirWidth = 50;
    private double _transferColSizeWidth = 82;
    private double _transferColProgressWidth = 162;
    private double _transferColStatusWidth = 122;
    private double _transferColSpeedWidth = 84;
    private double _transferColEtaWidth = 58;
    private double _transferColActionsWidth = 132;

    private double _historyColDirWidth = 50;
    private double _historyColPeerWidth = 96;
    private double _historyColStatusWidth = 76;
    private double _historyColSizeWidth = 72;
    private double _historyColAvgWidth = 72;
    private double _historyColTimeWidth = 114;
    private double _historyColActWidth = 48;

    // Telemetry & Completion Toast
    private double _overallProgressPercent;
    private string _overallProgressText = "Ready — select files on either side to Send or Pull in parallel";
    private string _aggregateSpeedText = "0 B/s";
    private string _etaText = "--:--";
    private string _activeWorkersText = "0 / 6 streams";
    private int _prevActiveTransferCount;
    private int _prevCompletedTransferCount;
    private string _toastMessage = string.Empty;
    private bool _isToastVisible;
    private CancellationTokenSource? _toastCts;
    private bool _hasIncomingPeer;
    private string _incomingPeerBadge = "PEER CONNECTED";
    private string _incomingPeerSummary = string.Empty;
    private string _trayTooltipText = "SwiftBeam";

    private readonly GitHubUpdateService _updateService = new();
    private UpdateReleaseInfo? _pendingUpdate;
    private bool _hasAvailableUpdate;
    private string _availableUpdateText = string.Empty;
    private string _updateStatusText = string.Empty;
    private bool _isCheckingForUpdates;
    private bool _isDownloadingUpdate;
    private double _updateDownloadProgress;

    private string _shareTextInput = string.Empty;
    private string _receivedTextSender = string.Empty;
    private string _receivedTextContent = string.Empty;
    private bool _hasReceivedText;

    public ObservableCollection<LocalInterfaceAddress> LocalInterfaces { get; } = [];
    public ObservableCollection<string> InstallerUrls { get; } = [];
    public ObservableCollection<PeerItemViewModel> DiscoveredPeers { get; } = [];
    public ObservableCollection<SavedPeerEntry> SavedPeers { get; } = [];
    public ObservableCollection<PeerEndpoint> SelectedPeerEndpoints { get; } = [];
    public ObservableCollection<RemoteEntryViewModel> FilteredLocalEntries { get; } = [];
    public ObservableCollection<RemoteEntryViewModel> FilteredRemoteEntries { get; } = [];
    public ObservableCollection<PathBreadcrumbSegment> LocalBreadcrumbs { get; } = [];
    public ObservableCollection<PathBreadcrumbSegment> RemoteBreadcrumbs { get; } = [];
    public ObservableCollection<PinnedFolderEntry> PinnedLocalFolders { get; } = [];
    public ObservableCollection<PinnedFolderEntry> PinnedRemoteFolders { get; } = [];
    public ObservableCollection<TransferItemViewModel> Transfers { get; } = [];
    public ObservableCollection<TransferHistoryItemViewModel> FilteredHistory { get; } = [];
    public ObservableCollection<string> LogEntries { get; } = [];
    public ObservableCollection<AutoSyncPairItemViewModel> AutoSyncPairs { get; } = [];

    // --- Header Navigation & Collapsible Transfer Drawer ---
    public int ActiveTabIndex
    {
        get => _activeTabIndex;
        set
        {
            if (SetProperty(ref _activeTabIndex, value))
            {
                OnPropertyChanged(nameof(IsTransferTabActive));
                OnPropertyChanged(nameof(IsAutoSyncTabActive));
                OnPropertyChanged(nameof(IsHistoryTabActive));
                OnPropertyChanged(nameof(IsSettingsTabActive));
                OnPropertyChanged(nameof(TransferTabBg));
                OnPropertyChanged(nameof(AutoSyncTabBg));
                OnPropertyChanged(nameof(HistoryTabBg));
                OnPropertyChanged(nameof(SettingsTabBg));
                OnPropertyChanged(nameof(TransferTabFg));
                OnPropertyChanged(nameof(AutoSyncTabFg));
                OnPropertyChanged(nameof(HistoryTabFg));
                OnPropertyChanged(nameof(SettingsTabFg));
            }
        }
    }

    public bool IsTransferTabActive => _activeTabIndex == 0;
    public bool IsAutoSyncTabActive => _activeTabIndex == 1;
    public bool IsHistoryTabActive => _activeTabIndex == 2;
    public bool IsSettingsTabActive => _activeTabIndex == 3;
    public IBrush TransferTabBg => IsTransferTabActive ? NavActiveBg : NavInactiveBg;
    public IBrush AutoSyncTabBg => IsAutoSyncTabActive ? NavActiveBg : NavInactiveBg;
    public IBrush HistoryTabBg => IsHistoryTabActive ? NavActiveBg : NavInactiveBg;
    public IBrush SettingsTabBg => IsSettingsTabActive ? NavActiveBg : NavInactiveBg;
    public IBrush TransferTabFg => IsTransferTabActive ? NavActiveFg : NavInactiveFg;
    public IBrush AutoSyncTabFg => IsAutoSyncTabActive ? NavActiveFg : NavInactiveFg;
    public IBrush HistoryTabFg => IsHistoryTabActive ? NavActiveFg : NavInactiveFg;
    public IBrush SettingsTabFg => IsSettingsTabActive ? NavActiveFg : NavInactiveFg;
    public string AutoSyncTabLabel => _settings.AutoSyncPairs.Count(p => p.Enabled) is int active && active > 0
        ? $"Auto-Sync ({active})"
        : "Auto-Sync";
    public bool HasNoAutoSyncPairs => AutoSyncPairs.Count == 0;

    public bool IsTransferPanelExpanded
    {
        get => _isTransferPanelExpanded;
        set
        {
            if (SetProperty(ref _isTransferPanelExpanded, value))
            {
                OnPropertyChanged(nameof(IsTransferPanelCollapsed));
                OnPropertyChanged(nameof(TransferCollapseButtonText));
            }
        }
    }

    public bool IsTransferPanelCollapsed => !IsTransferPanelExpanded;
    public string TransferCollapseButtonText => IsTransferPanelExpanded ? "▾ Hide Queue" : "▴ Show Queue";

    // --- Resizable Transfer Queue & History Column Widths ---
    public double TransferColDirWidth { get => _transferColDirWidth; set => SetProperty(ref _transferColDirWidth, Math.Clamp(value, 36, 120)); }
    public double TransferColSizeWidth { get => _transferColSizeWidth; set => SetProperty(ref _transferColSizeWidth, Math.Clamp(value, 54, 180)); }
    public double TransferColProgressWidth { get => _transferColProgressWidth; set => SetProperty(ref _transferColProgressWidth, Math.Clamp(value, 72, 420)); }
    public double TransferColStatusWidth { get => _transferColStatusWidth; set => SetProperty(ref _transferColStatusWidth, Math.Clamp(value, 64, 280)); }
    public double TransferColSpeedWidth { get => _transferColSpeedWidth; set => SetProperty(ref _transferColSpeedWidth, Math.Clamp(value, 56, 180)); }
    public double TransferColEtaWidth { get => _transferColEtaWidth; set => SetProperty(ref _transferColEtaWidth, Math.Clamp(value, 44, 150)); }
    public double TransferColActionsWidth { get => _transferColActionsWidth; set => SetProperty(ref _transferColActionsWidth, Math.Clamp(value, 76, 240)); }

    public double HistoryColDirWidth { get => _historyColDirWidth; set => SetProperty(ref _historyColDirWidth, Math.Clamp(value, 40, 120)); }
    public double HistoryColPeerWidth { get => _historyColPeerWidth; set => SetProperty(ref _historyColPeerWidth, Math.Clamp(value, 60, 260)); }
    public double HistoryColStatusWidth { get => _historyColStatusWidth; set => SetProperty(ref _historyColStatusWidth, Math.Clamp(value, 56, 180)); }
    public double HistoryColSizeWidth { get => _historyColSizeWidth; set => SetProperty(ref _historyColSizeWidth, Math.Clamp(value, 54, 160)); }
    public double HistoryColAvgWidth { get => _historyColAvgWidth; set => SetProperty(ref _historyColAvgWidth, Math.Clamp(value, 54, 160)); }
    public double HistoryColTimeWidth { get => _historyColTimeWidth; set => SetProperty(ref _historyColTimeWidth, Math.Clamp(value, 80, 220)); }
    public double HistoryColActWidth { get => _historyColActWidth; set => SetProperty(ref _historyColActWidth, Math.Clamp(value, 44, 120)); }

    public (double Left, double Right) GetTransferColumnPair(string handle) => handle switch
    {
        "Dir" => (TransferColDirWidth, 0),
        "Name" => (0, TransferColSizeWidth),
        "Size" => (TransferColSizeWidth, TransferColProgressWidth),
        "Progress" => (TransferColProgressWidth, TransferColStatusWidth),
        "Status" => (TransferColStatusWidth, TransferColSpeedWidth),
        "Speed" => (TransferColSpeedWidth, TransferColEtaWidth),
        "Eta" => (TransferColEtaWidth, TransferColActionsWidth),
        _ => (0, 0)
    };

    public void ApplyTransferColumnResize(string handle, double startLeft, double startRight, double totalDx)
    {
        switch (handle)
        {
            case "Dir":
                TransferColDirWidth = startLeft + totalDx;
                break;
            case "Name":
                TransferColSizeWidth = startRight - totalDx;
                break;
            case "Size":
                ApplyPairResize(startLeft, startRight, totalDx, 54, 180, 72, 420,
                    v => TransferColSizeWidth = v, v => TransferColProgressWidth = v);
                break;
            case "Progress":
                ApplyPairResize(startLeft, startRight, totalDx, 72, 420, 64, 280,
                    v => TransferColProgressWidth = v, v => TransferColStatusWidth = v);
                break;
            case "Status":
                ApplyPairResize(startLeft, startRight, totalDx, 64, 280, 56, 180,
                    v => TransferColStatusWidth = v, v => TransferColSpeedWidth = v);
                break;
            case "Speed":
                ApplyPairResize(startLeft, startRight, totalDx, 56, 180, 44, 150,
                    v => TransferColSpeedWidth = v, v => TransferColEtaWidth = v);
                break;
            case "Eta":
                ApplyPairResize(startLeft, startRight, totalDx, 44, 150, 76, 240,
                    v => TransferColEtaWidth = v, v => TransferColActionsWidth = v);
                break;
        }
    }

    public void ResetTransferColumns()
    {
        TransferColDirWidth = 50;
        TransferColSizeWidth = 82;
        TransferColProgressWidth = 162;
        TransferColStatusWidth = 122;
        TransferColSpeedWidth = 84;
        TransferColEtaWidth = 58;
        TransferColActionsWidth = 132;
        SaveColumnWidths();
    }

    public (double Left, double Right) GetHistoryColumnPair(string handle) => handle switch
    {
        "Dir" => (HistoryColDirWidth, 0),
        "Name" => (0, HistoryColPeerWidth),
        "Peer" => (HistoryColPeerWidth, HistoryColStatusWidth),
        "Status" => (HistoryColStatusWidth, HistoryColSizeWidth),
        "Size" => (HistoryColSizeWidth, HistoryColAvgWidth),
        "Avg" => (HistoryColAvgWidth, HistoryColTimeWidth),
        "Time" => (HistoryColTimeWidth, HistoryColActWidth),
        _ => (0, 0)
    };

    public void ApplyHistoryColumnResize(string handle, double startLeft, double startRight, double totalDx)
    {
        switch (handle)
        {
            case "Dir":
                HistoryColDirWidth = startLeft + totalDx;
                break;
            case "Name":
                HistoryColPeerWidth = startRight - totalDx;
                break;
            case "Peer":
                ApplyPairResize(startLeft, startRight, totalDx, 60, 260, 56, 180,
                    v => HistoryColPeerWidth = v, v => HistoryColStatusWidth = v);
                break;
            case "Status":
                ApplyPairResize(startLeft, startRight, totalDx, 56, 180, 54, 160,
                    v => HistoryColStatusWidth = v, v => HistoryColSizeWidth = v);
                break;
            case "Size":
                ApplyPairResize(startLeft, startRight, totalDx, 54, 160, 54, 160,
                    v => HistoryColSizeWidth = v, v => HistoryColAvgWidth = v);
                break;
            case "Avg":
                ApplyPairResize(startLeft, startRight, totalDx, 54, 160, 80, 220,
                    v => HistoryColAvgWidth = v, v => HistoryColTimeWidth = v);
                break;
            case "Time":
                ApplyPairResize(startLeft, startRight, totalDx, 80, 220, 44, 120,
                    v => HistoryColTimeWidth = v, v => HistoryColActWidth = v);
                break;
        }
    }

    private static void ApplyPairResize(
        double startLeft,
        double startRight,
        double totalDx,
        double leftMin,
        double leftMax,
        double rightMin,
        double rightMax,
        Action<double> setLeft,
        Action<double> setRight)
    {
        double minDx = Math.Max(leftMin - startLeft, startRight - rightMax);
        double maxDx = Math.Min(leftMax - startLeft, startRight - rightMin);
        double clampedDx = Math.Clamp(totalDx, minDx, maxDx);
        setLeft(startLeft + clampedDx);
        setRight(startRight - clampedDx);
    }

    public void ResetHistoryColumns()
    {
        HistoryColDirWidth = 50;
        HistoryColPeerWidth = 96;
        HistoryColStatusWidth = 76;
        HistoryColSizeWidth = 72;
        HistoryColAvgWidth = 72;
        HistoryColTimeWidth = 114;
        HistoryColActWidth = 48;
        SaveColumnWidths();
    }

    private void LoadColumnWidthsFromSettings()
    {
        if (_settings.TransferColumnWidths.TryGetValue("Dir", out double v)) TransferColDirWidth = v;
        if (_settings.TransferColumnWidths.TryGetValue("Size", out v)) TransferColSizeWidth = v;
        if (_settings.TransferColumnWidths.TryGetValue("Progress", out v)) TransferColProgressWidth = v;
        if (_settings.TransferColumnWidths.TryGetValue("Status", out v)) TransferColStatusWidth = v;
        if (_settings.TransferColumnWidths.TryGetValue("Speed", out v)) TransferColSpeedWidth = v;
        if (_settings.TransferColumnWidths.TryGetValue("Eta", out v)) TransferColEtaWidth = v;
        if (_settings.TransferColumnWidths.TryGetValue("Actions", out v)) TransferColActionsWidth = v;

        if (_settings.HistoryColumnWidths.TryGetValue("Dir", out v)) HistoryColDirWidth = v;
        if (_settings.HistoryColumnWidths.TryGetValue("Peer", out v)) HistoryColPeerWidth = v;
        if (_settings.HistoryColumnWidths.TryGetValue("Status", out v)) HistoryColStatusWidth = v;
        if (_settings.HistoryColumnWidths.TryGetValue("Size", out v)) HistoryColSizeWidth = v;
        if (_settings.HistoryColumnWidths.TryGetValue("Avg", out v)) HistoryColAvgWidth = v;
        if (_settings.HistoryColumnWidths.TryGetValue("Time", out v)) HistoryColTimeWidth = v;
        if (_settings.HistoryColumnWidths.TryGetValue("Actions", out v)) HistoryColActWidth = v;
    }

    public void SaveColumnWidths()
    {
        _settings.TransferColumnWidths["Dir"] = TransferColDirWidth;
        _settings.TransferColumnWidths["Size"] = TransferColSizeWidth;
        _settings.TransferColumnWidths["Progress"] = TransferColProgressWidth;
        _settings.TransferColumnWidths["Status"] = TransferColStatusWidth;
        _settings.TransferColumnWidths["Speed"] = TransferColSpeedWidth;
        _settings.TransferColumnWidths["Eta"] = TransferColEtaWidth;
        _settings.TransferColumnWidths["Actions"] = TransferColActionsWidth;

        _settings.HistoryColumnWidths["Dir"] = HistoryColDirWidth;
        _settings.HistoryColumnWidths["Peer"] = HistoryColPeerWidth;
        _settings.HistoryColumnWidths["Status"] = HistoryColStatusWidth;
        _settings.HistoryColumnWidths["Size"] = HistoryColSizeWidth;
        _settings.HistoryColumnWidths["Avg"] = HistoryColAvgWidth;
        _settings.HistoryColumnWidths["Time"] = HistoryColTimeWidth;
        _settings.HistoryColumnWidths["Actions"] = HistoryColActWidth;
        _settings.Save();
    }

    // --- Host / Settings properties ---
    public string DeviceName
    {
        get => _settings.DeviceName;
        set
        {
            if (_settings.DeviceName != value)
            {
                _settings.DeviceName = value;
                _server.Options.DeviceName = value;
                OnPropertyChanged();
            }
        }
    }

    public int ListenPort
    {
        get => _settings.ListenPort;
        set
        {
            int clamped = Math.Clamp(value, 1024, 65535);
            if (_settings.ListenPort != clamped)
            {
                _settings.ListenPort = clamped;
                OnPropertyChanged();
            }
        }
    }

    public bool AllowFullFilesystemAccess
    {
        get => _settings.AllowFullFilesystemAccess;
        set
        {
            if (_settings.AllowFullFilesystemAccess != value)
            {
                _settings.AllowFullFilesystemAccess = value;
                _server.UpdateFullFilesystemAccess(value);
                _settings.Save();
                OnPropertyChanged();
            }
        }
    }

    public string SharedDirectory
    {
        get => _settings.SharedDirectory;
        set
        {
            if (_settings.SharedDirectory != value)
            {
                _settings.SharedDirectory = value;
                _server.UpdateSharedDirectory(value);
                _settings.Save();
                OnPropertyChanged();
            }
        }
    }

    public string DownloadDirectory
    {
        get => _settings.DownloadDirectory;
        set
        {
            if (_settings.DownloadDirectory != value)
            {
                _settings.DownloadDirectory = value;
                _settings.Save();
                OnPropertyChanged();
            }
        }
    }

    public string HostPin
    {
        get => _settings.Pin;
        set
        {
            string norm = PinAuth.NormalizePin(value);
            if (_settings.Pin != norm)
            {
                _settings.Pin = norm;
                _server.UpdatePin(norm, _settings.RequirePin);
                _settings.Save();
                OnPropertyChanged();
                OnPropertyChanged(nameof(HostPinFormatted));
                if (IsWebPortalRunning) RegenerateQrBitmap();
            }
        }
    }

    public string HostPinFormatted => _settings.RequirePin ? PinAuth.FormatPin(_settings.Pin) : "PIN Off";

    public bool HostRequirePin
    {
        get => _settings.RequirePin;
        set
        {
            if (_settings.RequirePin != value)
            {
                _settings.RequirePin = value;
                _server.UpdatePin(_settings.Pin, value);
                _settings.Save();
                OnPropertyChanged();
                OnPropertyChanged(nameof(HostPinFormatted));
                if (IsWebPortalRunning) RegenerateQrBitmap();
            }
        }
    }

    public bool HostAllowUnencrypted
    {
        get => _settings.AllowUnencryptedConnections;
        set
        {
            if (_settings.AllowUnencryptedConnections != value)
            {
                _settings.AllowUnencryptedConnections = value;
                _server.UpdateAllowUnencrypted(value);
                _settings.Save();
                OnPropertyChanged();
            }
        }
    }

    public bool HostReadOnlyShare
    {
        get => _settings.ReadOnlyShare;
        set
        {
            if (_settings.ReadOnlyShare != value)
            {
                _settings.ReadOnlyShare = value;
                _server.UpdateReadOnly(value);
                _settings.Save();
                OnPropertyChanged();
            }
        }
    }

    public bool HostRequireApproval
    {
        get => _settings.RequireHostApproval;
        set
        {
            if (_settings.RequireHostApproval != value)
            {
                _settings.RequireHostApproval = value;
                _server.UpdateRequireHostApproval(value);
                _settings.Save();
                OnPropertyChanged();
            }
        }
    }

    public bool UseSmartCompression
    {
        get => _settings.UseSmartCompression;
        set
        {
            if (_settings.UseSmartCompression != value)
            {
                _settings.UseSmartCompression = value;
                _transferManager.UseSmartCompression = value;
                _settings.Save();
                OnPropertyChanged();
            }
        }
    }

    public bool PreventSleepDuringTransfers
    {
        get => _settings.PreventSleepDuringTransfers;
        set
        {
            if (_settings.PreventSleepDuringTransfers != value)
            {
                _settings.PreventSleepDuringTransfers = value;
                if (!value)
                    _sleepInhibitor.SetActive(false);
                _settings.Save();
                OnPropertyChanged();
            }
        }
    }

    public bool StartWithSystem
    {
        get => _settings.StartWithSystem;
        set
        {
            if (_settings.StartWithSystem != value)
            {
                _settings.StartWithSystem = value;
                bool ok = AutoStartHelper.TrySetAutoStart(value);
                if (!ok)
                    AppendLog("Could not update OS startup entry on this platform.");
                _settings.Save();
                OnPropertyChanged();
            }
        }
    }

    public bool IsLinuxPlatform => OperatingSystem.IsLinux();

    // --- Mobile & Browser Companion Web Portal ---
    public bool IsWebPortalRunning
    {
        get => _isWebPortalRunning;
        private set
        {
            if (SetProperty(ref _isWebPortalRunning, value))
            {
                OnPropertyChanged(nameof(WebPortalToggleText));
                OnPropertyChanged(nameof(WebPortalShortToggleText));
                OnPropertyChanged(nameof(WebPortalStatusBrush));
                RegenerateQrBitmap();
            }
        }
    }

    public string WebPortalToggleText => IsWebPortalRunning ? "Stop Phone / Web Portal" : "Start Phone / Web Portal";
    public string WebPortalShortToggleText => IsWebPortalRunning ? "Phone ✓" : "Phone / Web";
    public IBrush WebPortalStatusBrush => IsWebPortalRunning ? ServerOnlineBrush : ServerOfflineBrush;

    public string WebPortalUrl
    {
        get => _webPortalUrl;
        private set
        {
            if (SetProperty(ref _webPortalUrl, value))
                RegenerateQrBitmap();
        }
    }

    public string WebPortalStatusText
    {
        get => _webPortalStatusText;
        private set => SetProperty(ref _webPortalStatusText, value);
    }

    public bool WebPortalQrIncludePin
    {
        get => _webPortalQrIncludePin;
        set
        {
            if (SetProperty(ref _webPortalQrIncludePin, value))
                RegenerateQrBitmap();
        }
    }

    public WriteableBitmap? WebPortalQrBitmap
    {
        get => _webPortalQrBitmap;
        private set => SetProperty(ref _webPortalQrBitmap, value);
    }

    public bool ShowHiddenFiles
    {
        get => _settings.ShowHiddenFiles;
        set
        {
            if (_settings.ShowHiddenFiles != value)
            {
                _settings.ShowHiddenFiles = value;
                _settings.Save();
                OnPropertyChanged();
                OnPropertyChanged(nameof(HiddenFilesToggleText));
                if (!string.IsNullOrEmpty(LocalPath))
                    LoadLocalDirectory(LocalPath);
                if (IsConnected)
                    _ = LoadRemoteDirectoryAsync(RemotePath);
            }
        }
    }

    public string HiddenFilesToggleText => ShowHiddenFiles ? "Hidden ✓" : "Hidden";

    public bool IsServerRunning
    {
        get => _isServerRunning;
        private set
        {
            if (SetProperty(ref _isServerRunning, value))
            {
                OnPropertyChanged(nameof(ServerStatusText));
                OnPropertyChanged(nameof(ServerToggleText));
                OnPropertyChanged(nameof(ServerStatusBrush));
            }
        }
    }

    public string ServerStatusText => IsServerRunning
        ? $"Sharing ON • Port {_server.ListeningPort} • {ActiveIncomingClients} active"
        : "Sharing OFF";

    public string ServerToggleText => IsServerRunning ? "Stop Sharing" : "Start Sharing";
    public IBrush ServerStatusBrush => IsServerRunning ? ServerOnlineBrush : ServerOfflineBrush;

    public int ActiveIncomingClients
    {
        get => _activeIncomingClients;
        private set
        {
            if (SetProperty(ref _activeIncomingClients, value))
                OnPropertyChanged(nameof(ServerStatusText));
        }
    }

    public string TotalServedText
    {
        get => _totalServedText;
        private set => SetProperty(ref _totalServedText, value);
    }

    public string PrimaryAddressText
    {
        get => _primaryAddressText;
        private set => SetProperty(ref _primaryAddressText, value);
    }

    // --- Remote Access (Tailscale) properties ---
    public bool IsTailscaleInstalled => _tailscaleStatus.IsInstalled;
    public bool IsTailscaleRunning => _tailscaleStatus.IsRunning;
    public bool ShowInstallTailscaleButton => !_tailscaleStatus.IsInstalled;
    public bool HasTailscaleAddress => _tailscaleStatus.IsRunning && !string.IsNullOrWhiteSpace(_tailscaleStatus.SelfIp);
    public string TailscaleAddressText
    {
        get
        {
            if (!_tailscaleStatus.IsRunning || string.IsNullOrWhiteSpace(_tailscaleStatus.SelfIp))
                return string.Empty;
            int port = _server.ListeningPort > 0 ? _server.ListeningPort : _settings.ListenPort;
            return $"{_tailscaleStatus.SelfIp}:{port}";
        }
    }

    public IBrush TailscaleStatusDotBrush => _tailscaleStatus.IsRunning
        ? TailscaleOnlineBrush
        : (_tailscaleStatus.IsInstalled ? TailscaleWarnBrush : ServerOfflineBrush);

    public string TailscaleStatusTitle => _tailscaleStatus.IsRunning
        ? "Tailscale Connected (Remote Ready)"
        : (_tailscaleStatus.IsInstalled
            ? (string.Equals(_tailscaleStatus.BackendState, "Running", StringComparison.OrdinalIgnoreCase)
                ? "Tailscale Connecting..."
                : $"Tailscale {_tailscaleStatus.BackendState}")
            : "Remote Access Over the Internet (Tailscale)");

    public string TailscaleStatusDetail
    {
        get
        {
            if (_tailscaleStatus.IsRunning && !string.IsNullOrWhiteSpace(_tailscaleStatus.SelfIp))
            {
                int onlineCount = _tailscaleStatus.OnlinePeers.Count;
                string peerText = onlineCount == 1
                    ? "1 online Tailscale device detected"
                    : $"{onlineCount} online Tailscale devices detected";
                string tailnet = !string.IsNullOrWhiteSpace(_tailscaleStatus.TailnetName)
                    ? $" ({_tailscaleStatus.TailnetName})"
                    : string.Empty;
                return $"{peerText}{tailnet} — SwiftBeam PCs on your Tailscale appear automatically in Connect.";
            }

            if (_tailscaleStatus.IsInstalled)
            {
                return "Tailscale is installed on this PC, but not currently connected. Open Tailscale and sign in to enable 1-click remote transfers.";
            }

            return "Install Tailscale (free) on both computers to transfer files anywhere over the internet with 1-click discovery — no router port forwarding needed.";
        }
    }

    public string CertFingerprint => _server.CertFingerprint;

    // --- 1-Click Local Installer Download Page properties ---
    public bool IsInstallerServerRunning
    {
        get => _isInstallerServerRunning;
        private set
        {
            if (SetProperty(ref _isInstallerServerRunning, value))
            {
                OnPropertyChanged(nameof(InstallerToggleText));
                OnPropertyChanged(nameof(InstallerToggleShortText));
                OnPropertyChanged(nameof(InstallerLinuxOneLiner));
                OnPropertyChanged(nameof(InstallerWindowsOneLiner));
            }
        }
    }

    public string InstallerToggleText => IsInstallerServerRunning ? "Stop App Link" : "Share App Link";
    public string InstallerToggleShortText => IsInstallerServerRunning ? "Stop Link" : "Share App";

    public string InstallerUrl
    {
        get => _installerUrl;
        private set
        {
            if (SetProperty(ref _installerUrl, value))
            {
                OnPropertyChanged(nameof(InstallerLinuxOneLiner));
                OnPropertyChanged(nameof(InstallerWindowsOneLiner));
            }
        }
    }

    public string InstallerStatusText
    {
        get => _installerStatusText;
        private set => SetProperty(ref _installerStatusText, value);
    }

    public string InstallerLinuxOneLiner => string.IsNullOrEmpty(InstallerUrl)
        ? string.Empty
        : $"curl -fsSL {InstallerUrl}/install.sh | bash";

    public string InstallerWindowsOneLiner => string.IsNullOrEmpty(InstallerUrl)
        ? string.Empty
        : $"irm {InstallerUrl}/install.ps1 | iex";

    // --- Connection Bar / Top-Bar Shifting Popover properties ---
    public ConnectPopoverStep ConnectStep
    {
        get => _connectStep;
        set
        {
            if (SetProperty(ref _connectStep, value))
            {
                OnPropertyChanged(nameof(IsPickTargetStep));
                OnPropertyChanged(nameof(IsManualEntryStep));
                OnPropertyChanged(nameof(IsEnterPinStep));
            }
        }
    }

    public bool IsPickTargetStep => _connectStep == ConnectPopoverStep.PickTarget;
    public bool IsManualEntryStep => _connectStep == ConnectPopoverStep.ManualEntry;
    public bool IsEnterPinStep => _connectStep == ConnectPopoverStep.EnterPin;
    public bool HasNoDiscoveredPeers => DiscoveredPeers.Count == 0;

    public string ConnectTargetDisplayName
    {
        get => _connectTargetDisplayName;
        set
        {
            if (SetProperty(ref _connectTargetDisplayName, value))
            {
                OnPropertyChanged(nameof(ConnectSelectorLabel));
                OnPropertyChanged(nameof(ConnectTargetSubtitle));
            }
        }
    }

    public string ConnectSelectorLabel => !string.IsNullOrWhiteSpace(_connectTargetDisplayName)
        ? $"{_connectTargetDisplayName} ▾"
        : (!string.IsNullOrWhiteSpace(ConnectHost) ? $"{ConnectHost.Trim()} ▾" : "Select PC ▾");

    public string ConnectTargetSubtitle
    {
        get
        {
            string host = ConnectHost.Trim();
            if (string.IsNullOrEmpty(host)) return string.Empty;
            string port = string.IsNullOrWhiteSpace(ConnectPort) ? ProtocolConstants.DefaultTransferPort.ToString() : ConnectPort.Trim();
            return SelectedPeerEndpoint is not null
                ? $"{host}:{port} • {SelectedPeerEndpoint.LinkBadge}"
                : $"{host}:{port}";
        }
    }

    public PeerItemViewModel? SelectedPeer
    {
        get => _selectedPeer;
        set
        {
            if (SetProperty(ref _selectedPeer, value) && value is not null)
            {
                SelectedPeerEndpoints.Clear();
                foreach (var ep in value.Endpoints)
                    SelectedPeerEndpoints.Add(ep);

                SelectedPeerEndpoint = value.Model.BestEndpoint;
                if (SelectedPeerEndpoint is not null)
                {
                    ConnectHost = SelectedPeerEndpoint.Host;
                    ConnectPort = SelectedPeerEndpoint.Port.ToString();
                }

                ConnectionError = string.Empty;
                OnPropertyChanged(nameof(HasMultipleEndpoints));
                OnPropertyChanged(nameof(ConnectSelectorLabel));
                OnPropertyChanged(nameof(ConnectTargetSubtitle));
            }
        }
    }

    public bool HasMultipleEndpoints => SelectedPeerEndpoints.Count > 1;

    public PeerEndpoint? SelectedPeerEndpoint
    {
        get => _selectedPeerEndpoint;
        set
        {
            if (SetProperty(ref _selectedPeerEndpoint, value) && value is not null)
            {
                ConnectHost = value.Host;
                ConnectPort = value.Port.ToString();
                OnPropertyChanged(nameof(ConnectTargetSubtitle));
            }
        }
    }

    public string ConnectHost
    {
        get => _connectHost;
        set
        {
            if (SetProperty(ref _connectHost, value))
            {
                OnPropertyChanged(nameof(ConnectSelectorLabel));
                OnPropertyChanged(nameof(ConnectTargetSubtitle));
            }
        }
    }

    public string ConnectPort
    {
        get => _connectPort;
        set
        {
            if (SetProperty(ref _connectPort, value))
                OnPropertyChanged(nameof(ConnectTargetSubtitle));
        }
    }

    public string ConnectPin
    {
        get => _connectPin;
        set => SetProperty(ref _connectPin, value);
    }

    public bool RememberPin
    {
        get => _rememberPin;
        set => SetProperty(ref _rememberPin, value);
    }

    public bool HasSavedPeers => SavedPeers.Count > 0;

    public SavedPeerEntry? SelectedSavedPeer
    {
        get => _selectedSavedPeer;
        set
        {
            if (SetProperty(ref _selectedSavedPeer, value) && value is not null)
            {
                ConnectHost = value.Host;
                ConnectPort = value.Port.ToString();
                ConnectUseTls = value.UseTls;
                if (!string.IsNullOrEmpty(value.SavedPin))
                    ConnectPin = value.SavedPin;
                ConnectionError = string.Empty;
            }
        }
    }

    public string LocalNameHeader => HeaderWithArrow("Name", _localSortColumn, _localSortAsc);
    public string LocalTypeHeader => HeaderWithArrow("Type", _localSortColumn, _localSortAsc);
    public string LocalModifiedHeader => HeaderWithArrow("Modified", _localSortColumn, _localSortAsc);
    public string LocalSizeHeader => HeaderWithArrow("Size", _localSortColumn, _localSortAsc);

    public string RemoteNameHeader => HeaderWithArrow("Name", _remoteSortColumn, _remoteSortAsc);
    public string RemoteTypeHeader => HeaderWithArrow("Type", _remoteSortColumn, _remoteSortAsc);
    public string RemoteModifiedHeader => HeaderWithArrow("Modified", _remoteSortColumn, _remoteSortAsc);
    public string RemoteSizeHeader => HeaderWithArrow("Size", _remoteSortColumn, _remoteSortAsc);

    private static string HeaderWithArrow(string col, string activeCol, bool asc)
        => col.Equals(activeCol, StringComparison.OrdinalIgnoreCase) ? $"{col} {(asc ? "▲" : "▼")}" : col;

    public int ConflictPolicyIndex
    {
        get => (int)_settings.ConflictPolicy;
        set
        {
            var policy = (FileConflictPolicy)Math.Clamp(value, 0, 2);
            if (_settings.ConflictPolicy != policy)
            {
                _settings.ConflictPolicy = policy;
                _transferManager.ConflictPolicy = policy;
                _settings.Save();
                OnPropertyChanged();
            }
        }
    }

    public int MaxSpeedMBps
    {
        get => _settings.MaxSpeedMBps;
        set
        {
            int clamped = Math.Clamp(value, 0, 10_000);
            if (_settings.MaxSpeedMBps != clamped)
            {
                _settings.MaxSpeedMBps = clamped;
                _transferManager.MaxSpeedMBps = clamped;
                _settings.Save();
                OnPropertyChanged();
                OnPropertyChanged(nameof(SpeedLimitLabel));
            }
        }
    }

    public string SpeedLimitLabel => MaxSpeedMBps <= 0 ? "Unlimited" : $"{MaxSpeedMBps} MB/s";

    public bool MinimizeToTrayOnClose
    {
        get => _settings.MinimizeToTrayOnClose;
        set
        {
            if (_settings.MinimizeToTrayOnClose != value)
            {
                _settings.MinimizeToTrayOnClose = value;
                _settings.Save();
                OnPropertyChanged();
            }
        }
    }

    public bool NotifyOnTransferComplete
    {
        get => _settings.NotifyOnTransferComplete;
        set
        {
            if (_settings.NotifyOnTransferComplete != value)
            {
                _settings.NotifyOnTransferComplete = value;
                _settings.Save();
                OnPropertyChanged();
            }
        }
    }

    // --- GitHub Auto-Update & OS Hooks ---
    public Action? RequestAppShutdown { get; set; }
    public Func<string, string, bool, Task<bool>>? HostApprovalPromptHandler { get; set; }
    public Func<string, Task>? RequestClipboardCopy { get; set; }
    public Func<PostTransferAction, Task>? RequestPostTransferPowerAction { get; set; }
    public event Action<double>? SpeedSampleRecorded;
    public string AppVersionText { get; } = $"v{GitHubUpdateService.GetCurrentVersion()}";

    public string UpdateRepo
    {
        get => _settings.UpdateRepo;
        set
        {
            string norm = GitHubUpdateService.NormalizeRepoSlug(value);
            if (string.IsNullOrWhiteSpace(norm))
                norm = GitHubUpdateService.DefaultRepo;
            if (_settings.UpdateRepo != norm)
            {
                _settings.UpdateRepo = norm;
                _settings.Save();
                OnPropertyChanged();
            }
        }
    }

    public bool AutoCheckUpdates
    {
        get => _settings.AutoCheckUpdates;
        set
        {
            if (_settings.AutoCheckUpdates != value)
            {
                _settings.AutoCheckUpdates = value;
                _settings.Save();
                OnPropertyChanged();
            }
        }
    }

    public bool HasAvailableUpdate
    {
        get => _hasAvailableUpdate;
        private set => SetProperty(ref _hasAvailableUpdate, value);
    }

    public string AvailableUpdateText
    {
        get => _availableUpdateText;
        private set => SetProperty(ref _availableUpdateText, value);
    }

    public string UpdateStatusText
    {
        get => _updateStatusText;
        private set => SetProperty(ref _updateStatusText, value);
    }

    public bool IsCheckingForUpdates
    {
        get => _isCheckingForUpdates;
        private set
        {
            if (SetProperty(ref _isCheckingForUpdates, value))
            {
                OnPropertyChanged(nameof(UpdateCheckButtonText));
                CheckForUpdatesCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string UpdateCheckButtonText => IsCheckingForUpdates ? "Checking..." : "Check for Updates";

    public bool IsDownloadingUpdate
    {
        get => _isDownloadingUpdate;
        private set
        {
            if (SetProperty(ref _isDownloadingUpdate, value))
            {
                OnPropertyChanged(nameof(UpdateActionButtonText));
                CheckForUpdatesCommand.RaiseCanExecuteChanged();
                InstallUpdateCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string UpdateActionButtonText => IsDownloadingUpdate
        ? $"Downloading {UpdateDownloadProgress:0}%..."
        : "Update & Restart";

    public double UpdateDownloadProgress
    {
        get => _updateDownloadProgress;
        private set
        {
            if (SetProperty(ref _updateDownloadProgress, value))
                OnPropertyChanged(nameof(UpdateActionButtonText));
        }
    }

    public string ToastMessage
    {
        get => _toastMessage;
        private set => SetProperty(ref _toastMessage, value);
    }

    public bool IsToastVisible
    {
        get => _isToastVisible;
        private set => SetProperty(ref _isToastVisible, value);
    }

    public bool HasIncomingPeer
    {
        get => _hasIncomingPeer;
        private set => SetProperty(ref _hasIncomingPeer, value);
    }

    public string IncomingPeerBadge
    {
        get => _incomingPeerBadge;
        private set => SetProperty(ref _incomingPeerBadge, value);
    }

    public string IncomingPeerSummary
    {
        get => _incomingPeerSummary;
        private set => SetProperty(ref _incomingPeerSummary, value);
    }

    public string TrayTooltipText
    {
        get => _trayTooltipText;
        private set => SetProperty(ref _trayTooltipText, value);
    }

    // --- Quick Text / Clipboard Share ---
    public string ShareTextInput
    {
        get => _shareTextInput;
        set
        {
            if (SetProperty(ref _shareTextInput, value))
                SendSharedTextCommand.RaiseCanExecuteChanged();
        }
    }

    public bool HasReceivedText
    {
        get => _hasReceivedText;
        private set => SetProperty(ref _hasReceivedText, value);
    }

    public string ReceivedTextSender
    {
        get => _receivedTextSender;
        private set => SetProperty(ref _receivedTextSender, value);
    }

    public string ReceivedTextContent
    {
        get => _receivedTextContent;
        private set
        {
            if (SetProperty(ref _receivedTextContent, value))
                OnPropertyChanged(nameof(ReceivedTextPreview));
        }
    }

    public string ReceivedTextPreview
    {
        get
        {
            string flat = _receivedTextContent.Replace('\r', ' ').Replace('\n', ' ').Trim();
            return flat.Length > 110 ? flat[..107] + "..." : flat;
        }
    }

    public bool ConnectUseTls
    {
        get => _connectUseTls;
        set
        {
            if (SetProperty(ref _connectUseTls, value))
            {
                _settings.PreferTls = value;
                _settings.Save();
            }
        }
    }

    public bool IsConnecting
    {
        get => _isConnecting;
        private set
        {
            if (SetProperty(ref _isConnecting, value))
                OnPropertyChanged(nameof(ConnectButtonText));
        }
    }

    public string ConnectButtonText => IsConnecting ? "Connecting..." : "Connect";

    public string ConnectedPeerShortName
    {
        get
        {
            if (!IsConnected || _connectedPeer is null) return "Not connected";
            string shortLink = SelectedPeerEndpoint?.LinkBadge ?? (_connectedPeer.TlsActive ? "TLS" : "Direct");
            return $"{_connectedPeer.DeviceName} • {shortLink}";
        }
    }

    public bool IsConnected
    {
        get => _isConnected;
        private set
        {
            if (SetProperty(ref _isConnected, value))
            {
                OnPropertyChanged(nameof(IsDisconnected));
                OnPropertyChanged(nameof(IsRemoteReadOnly));
                OnPropertyChanged(nameof(CanWriteRemote));
                OnPropertyChanged(nameof(RemotePaneTitle));
                OnPropertyChanged(nameof(ConnectedPeerSummary));
                OnPropertyChanged(nameof(ConnectedPeerShortName));
                OnPropertyChanged(nameof(RemoteHasFullFs));
                OnPropertyChanged(nameof(CanGoUpRemote));
                OnPropertyChanged(nameof(CanPairCurrentFolders));
                PullSelectedCommand.RaiseCanExecuteChanged();
                SendSelectedCommand.RaiseCanExecuteChanged();
                SendSharedTextCommand.RaiseCanExecuteChanged();
                RefreshRemoteCommand.RaiseCanExecuteChanged();
                GoUpRemoteCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsDisconnected => !IsConnected;
    public bool IsRemoteReadOnly => IsConnected && (_connectedPeer?.ReadOnly ?? false);
    public bool CanWriteRemote => IsConnected && !IsRemoteReadOnly;
    public bool RemoteHasFullFs => IsConnected && (_connectedPeer?.FullFilesystemAccess ?? false);

    public string RemotePaneTitle => IsConnected && _connectedPeer is not null
        ? $"Remote: {_connectedPeer.DeviceName} ({_connectedPeer.OsPlatform}){(IsRemoteReadOnly ? " (Read-Only)" : string.Empty)}"
        : "Remote computer";

    public string ConnectedPeerSummary => IsConnected && _connectedPeer is not null
        ? $"{_connectedPeer.DeviceName} ({_connectedPeer.OsPlatform}) • {_connectedEndpointSummary}"
        : "Not connected";

    public string ConnectionError
    {
        get => _connectionError;
        private set
        {
            if (SetProperty(ref _connectionError, value))
                OnPropertyChanged(nameof(HasConnectionError));
        }
    }

    public bool HasConnectionError => !string.IsNullOrWhiteSpace(ConnectionError);

    // --- Local File Pane (Left) ---
    public string LocalPath
    {
        get => _localPath;
        private set
        {
            if (SetProperty(ref _localPath, value))
            {
                LocalPathInput = value == FileShareServer.DrivesVirtualPath ? "This PC / Drives" : value;
                RebuildBreadcrumbs(LocalBreadcrumbs, value, isLocal: true);
                OnPropertyChanged(nameof(CanGoUpLocal));
                OnPropertyChanged(nameof(IsCurrentLocalPinned));
                OnPropertyChanged(nameof(LocalPinIcon));
                OnPropertyChanged(nameof(CanPairCurrentFolders));
                GoUpLocalCommand.RaiseCanExecuteChanged();
                TogglePinLocalCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string LocalPathInput
    {
        get => _localPathInput;
        set => SetProperty(ref _localPathInput, value);
    }

    public bool IsEditingLocalPath
    {
        get => _isEditingLocalPath;
        set => SetProperty(ref _isEditingLocalPath, value);
    }

    public bool CanGoUpLocal => !string.IsNullOrEmpty(LocalPath) && LocalPath != FileShareServer.DrivesVirtualPath;
    public bool IsCurrentLocalPinned => !string.IsNullOrEmpty(LocalPath) && LocalPath != FileShareServer.DrivesVirtualPath &&
        PinnedLocalFolders.Any(p => p.Path.Equals(LocalPath, StringComparison.OrdinalIgnoreCase));
    public string LocalPinIcon => IsCurrentLocalPinned ? "★" : "☆";

    public string LocalFreeSpaceText
    {
        get => _localFreeSpaceText;
        private set
        {
            if (SetProperty(ref _localFreeSpaceText, value))
                OnPropertyChanged(nameof(HasLocalFreeSpace));
        }
    }

    public bool HasLocalFreeSpace => !string.IsNullOrEmpty(LocalFreeSpaceText);

    public string LocalSearchFilter
    {
        get => _localSearchFilter;
        set
        {
            if (SetProperty(ref _localSearchFilter, value))
                ApplyLocalFilter();
        }
    }

    public string LocalSelectionText
    {
        get => _localSelectionText;
        private set => SetProperty(ref _localSelectionText, value);
    }

    public string LocalEmptyMessage
    {
        get => _localEmptyMessage;
        private set
        {
            if (SetProperty(ref _localEmptyMessage, value))
                OnPropertyChanged(nameof(HasLocalEmptyMessage));
        }
    }

    public bool HasLocalEmptyMessage => !string.IsNullOrEmpty(LocalEmptyMessage);

    // --- Remote File Pane (Right) ---
    public string RemotePath
    {
        get => _remotePath;
        private set
        {
            if (SetProperty(ref _remotePath, value))
            {
                RemotePathInput = value == FileShareServer.DrivesVirtualPath
                    ? "Drives / Roots"
                    : (string.IsNullOrEmpty(value) ? "/" : value);
                RebuildBreadcrumbs(RemoteBreadcrumbs, value, isLocal: false);
                OnPropertyChanged(nameof(CanGoUpRemote));
                OnPropertyChanged(nameof(IsCurrentRemotePinned));
                OnPropertyChanged(nameof(RemotePinIcon));
                OnPropertyChanged(nameof(CanPairCurrentFolders));
                GoUpRemoteCommand.RaiseCanExecuteChanged();
                TogglePinRemoteCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string RemotePathInput
    {
        get => _remotePathInput;
        set => SetProperty(ref _remotePathInput, value);
    }

    public bool IsEditingRemotePath
    {
        get => _isEditingRemotePath;
        set => SetProperty(ref _isEditingRemotePath, value);
    }

    public bool CanGoUpRemote => IsConnected && !string.IsNullOrEmpty(RemotePath) && RemotePath != FileShareServer.DrivesVirtualPath;
    public bool IsCurrentRemotePinned => IsConnected && !string.IsNullOrEmpty(RemotePath) && RemotePath != FileShareServer.DrivesVirtualPath &&
        PinnedRemoteFolders.Any(p => p.Path.Equals(RemotePath, StringComparison.OrdinalIgnoreCase));
    public string RemotePinIcon => IsCurrentRemotePinned ? "★" : "☆";

    public string RemoteFreeSpaceText
    {
        get => _remoteFreeSpaceText;
        private set
        {
            if (SetProperty(ref _remoteFreeSpaceText, value))
                OnPropertyChanged(nameof(HasRemoteFreeSpace));
        }
    }

    public bool HasRemoteFreeSpace => IsConnected && !string.IsNullOrEmpty(RemoteFreeSpaceText);

    public string RemoteSearchFilter
    {
        get => _remoteSearchFilter;
        set
        {
            if (SetProperty(ref _remoteSearchFilter, value))
                ApplyRemoteFilter();
        }
    }

    public string RemoteSelectionText
    {
        get => _remoteSelectionText;
        private set => SetProperty(ref _remoteSelectionText, value);
    }

    public string RemoteEmptyMessage
    {
        get => _remoteEmptyMessage;
        private set
        {
            if (SetProperty(ref _remoteEmptyMessage, value))
                OnPropertyChanged(nameof(HasRemoteEmptyMessage));
        }
    }

    public bool HasRemoteEmptyMessage => IsConnected && !string.IsNullOrEmpty(RemoteEmptyMessage);

    public bool HasFailedTransfers
    {
        get => _hasFailedTransfers;
        private set => SetProperty(ref _hasFailedTransfers, value);
    }

    public int PostTransferActionIndex
    {
        get => _postTransferActionIndex;
        set => SetProperty(ref _postTransferActionIndex, Math.Clamp(value, 0, 3));
    }

    public string HistorySearchFilter
    {
        get => _historySearchFilter;
        set
        {
            if (SetProperty(ref _historySearchFilter, value))
                ApplyHistoryFilter();
        }
    }

    public bool HasNoHistoryEntries => FilteredHistory.Count == 0;

    // --- Transfer Queue & Telemetry ---
    public int ParallelWorkers
    {
        get => _settings.ParallelWorkers;
        set
        {
            int clamped = Math.Clamp(value, 1, 16);
            if (_settings.ParallelWorkers != clamped)
            {
                _settings.ParallelWorkers = clamped;
                _transferManager.MaxConcurrency = clamped;
                _settings.Save();
                OnPropertyChanged();
                OnPropertyChanged(nameof(ParallelWorkersLabel));
            }
        }
    }

    public string ParallelWorkersLabel => $"{ParallelWorkers} streams";

    public int ChunkSizeMb
    {
        get => _settings.ChunkSizeMb;
        set
        {
            int clamped = Math.Clamp(value, 1, 64);
            if (_settings.ChunkSizeMb != clamped)
            {
                _settings.ChunkSizeMb = clamped;
                _transferManager.ChunkSizeBytes = clamped * 1024 * 1024;
                _settings.Save();
                OnPropertyChanged();
            }
        }
    }

    public bool VerifySha256
    {
        get => _settings.VerifySha256OnComplete;
        set
        {
            if (_settings.VerifySha256OnComplete != value)
            {
                _settings.VerifySha256OnComplete = value;
                _transferManager.VerifySha256 = value;
                _settings.Save();
                OnPropertyChanged();
            }
        }
    }

    public double OverallProgressPercent
    {
        get => _overallProgressPercent;
        private set => SetProperty(ref _overallProgressPercent, value);
    }

    public string OverallProgressText
    {
        get => _overallProgressText;
        private set => SetProperty(ref _overallProgressText, value);
    }

    public string AggregateSpeedText
    {
        get => _aggregateSpeedText;
        private set => SetProperty(ref _aggregateSpeedText, value);
    }

    public string EtaText
    {
        get => _etaText;
        private set => SetProperty(ref _etaText, value);
    }

    public string ActiveWorkersText
    {
        get => _activeWorkersText;
        private set => SetProperty(ref _activeWorkersText, value);
    }

    // --- Commands ---
    public RelayCommand ShowTransferTabCommand { get; }
    public RelayCommand ShowAutoSyncTabCommand { get; }
    public RelayCommand ShowHistoryTabCommand { get; }
    public RelayCommand ShowSettingsTabCommand { get; }
    public AsyncRelayCommand SyncAllAutoSyncPairsCommand { get; }
    public RelayCommand ToggleHiddenFilesCommand { get; }
    public AsyncRelayCommand ToggleWebPortalCommand { get; }
    public RelayCommand TogglePinLocalCommand { get; }
    public AsyncRelayCommand TogglePinRemoteCommand { get; }
    public RelayCommand RetryFailedCommand { get; }
    public RelayCommand ClearHistoryCommand { get; }
    public RelayCommand ClearLogCommand { get; }
    public AsyncRelayCommand ToggleServerCommand { get; }
    public AsyncRelayCommand DisconnectIncomingPeersCommand { get; }
    public AsyncRelayCommand ToggleInstallerServerCommand { get; }
    public RelayCommand RegeneratePinCommand { get; }
    public RelayCommand RefreshInterfacesCommand { get; }
    public AsyncRelayCommand RefreshTailscaleCommand { get; }
    public AsyncRelayCommand ScanPeersCommand { get; }
    public AsyncRelayCommand ConnectCommand { get; }
    public AsyncRelayCommand DisconnectCommand { get; }
    public RelayCommand ClearConnectionErrorCommand { get; }

    // Local pane commands
    public RelayCommand LocalDrivesCommand { get; }
    public RelayCommand LocalHomeCommand { get; }
    public RelayCommand LocalDesktopCommand { get; }
    public RelayCommand LocalDownloadsCommand { get; }
    public RelayCommand LocalDocumentsCommand { get; }
    public RelayCommand GoUpLocalCommand { get; }
    public RelayCommand RefreshLocalCommand { get; }
    public RelayCommand NavigateLocalInputCommand { get; }
    public RelayCommand SelectAllLocalCommand { get; }
    public RelayCommand ClearLocalSelectionCommand { get; }
    public AsyncRelayCommand SendSelectedCommand { get; }

    // Remote pane commands
    public AsyncRelayCommand RemoteDrivesCommand { get; }
    public AsyncRelayCommand RemoteHomeCommand { get; }
    public AsyncRelayCommand RemoteDesktopCommand { get; }
    public AsyncRelayCommand RemoteDownloadsCommand { get; }
    public AsyncRelayCommand RemoteDocumentsCommand { get; }
    public AsyncRelayCommand GoUpRemoteCommand { get; }
    public AsyncRelayCommand RefreshRemoteCommand { get; }
    public AsyncRelayCommand NavigateRemoteInputCommand { get; }
    public RelayCommand SelectAllRemoteCommand { get; }
    public RelayCommand ClearRemoteSelectionCommand { get; }
    public AsyncRelayCommand PullSelectedCommand { get; }

    // Queue commands
    public RelayCommand PauseAllCommand { get; }
    public RelayCommand ResumeAllCommand { get; }
    public RelayCommand CancelAllCommand { get; }
    public RelayCommand ClearFinishedCommand { get; }
    public RelayCommand ClearAllTransfersCommand { get; }
    public RelayCommand SaveSettingsCommand { get; }
    public AsyncRelayCommand CheckForUpdatesCommand { get; }
    public AsyncRelayCommand InstallUpdateCommand { get; }
    public RelayCommand DismissUpdateBannerCommand { get; }
    public AsyncRelayCommand SendSharedTextCommand { get; }
    public RelayCommand DismissReceivedTextCommand { get; }

    public MainWindowViewModel()
    {
        _settings = AppSettings.Load();
        _connectUseTls = _settings.PreferTls;

        _settings.SharedDirectory = AppSettings.EnsureWritableDirectory(_settings.SharedDirectory, "Share");
        _settings.DownloadDirectory = AppSettings.EnsureWritableDirectory(_settings.DownloadDirectory, "Downloads");

        var serverOpts = new FileShareServerOptions
        {
            DeviceName = _settings.DeviceName,
            Port = _settings.ListenPort,
            SharedDirectory = _settings.SharedDirectory,
            AllowFullFilesystem = _settings.AllowFullFilesystemAccess,
            RequirePin = _settings.RequirePin,
            Pin = _settings.Pin,
            AllowUnencrypted = _settings.AllowUnencryptedConnections,
            ReadOnly = _settings.ReadOnlyShare,
            RequireHostApproval = _settings.RequireHostApproval
        };

        _server = new FileShareServer(serverOpts);
        _server.Log += AppendLog;
        _server.ConnectionApprovalHandler = (name, ip, isWrite) =>
            HostApprovalPromptHandler is not null
                ? HostApprovalPromptHandler(name, ip, isWrite)
                : Task.FromResult(true);
        _server.TextReceived += OnServerTextReceived;
        _server.MutualPeerOfferReceived += OnMutualPeerOfferReceived;
        _server.HostTransferCompleted += OnHostTransferCompleted;
        _server.StatsChanged += (active, bytes) =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                ActiveIncomingClients = active;
                TotalServedText = TransferManager.FormatBytes(bytes);
            });
        };
        _server.IncomingActivityChanged += OnIncomingActivityChanged;
        _trayTooltipText = $"SwiftBeam ({_settings.DeviceName})";

        _installerServer = new InstallerWebServer(
            () => _settings.DeviceName,
            () => _server.IsRunning ? _server.ListeningPort : _settings.ListenPort);
        _installerServer.Log += AppendLog;
        _installerServer.DownloadCountChanged += count =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                _installerDownloadsCount = count;
                UpdateInstallerStatusText();
            });
        };
        UpdateInstallerStatusText();

        _webPortal = new WebPortalServer(_server);
        _webPortal.Log += AppendLog;
        _webPortal.TextReceived += OnServerTextReceived;
        _webPortal.HostTransferCompleted += OnHostTransferCompleted;
        _webPortal.StatsChanged += () => Dispatcher.UIThread.Post(UpdateWebPortalStatusText);

        _discovery = new PeerDiscoveryService(
            serverOpts.ServerId,
            _settings.DiscoveryPort,
            () => (_settings.DeviceName, _server.ListeningPort, _settings.RequirePin, _settings.AllowUnencryptedConnections, _server.IsRunning));
        _discovery.Log += AppendLog;
        _discovery.PeersChanged += OnPeersChanged;
        _discovery.TailscaleStatusChanged += OnTailscaleStatusChanged;

        _transferManager.MaxConcurrency = _settings.ParallelWorkers;
        _transferManager.ChunkSizeBytes = _settings.ChunkSizeMb * 1024 * 1024;
        _transferManager.VerifySha256 = _settings.VerifySha256OnComplete;
        _transferManager.ConflictPolicy = _settings.ConflictPolicy;
        _transferManager.MaxSpeedMBps = _settings.MaxSpeedMBps;
        _transferManager.UseSmartCompression = _settings.UseSmartCompression;
        _transferManager.Log += AppendLog;
        _transferManager.ItemAdded += OnTransferItemAdded;
        _transferManager.ItemUpdated += OnTransferItemUpdated;
        _transferManager.ItemRemoved += OnTransferItemRemoved;
        _transferManager.QueueReordered += OnTransferQueueReordered;
        _transferManager.TelemetryUpdated += OnTelemetryUpdated;

        _autoSyncManager = new AutoSyncManager(
            ResolveAutoSyncTarget,
            AppSettings.GetSyncStateDirectory(),
            _settings.UseSmartCompression,
            _settings.VerifySha256OnComplete);
        _autoSyncManager.Log += AppendLog;
        _autoSyncManager.StatusChanged += OnAutoSyncStatusChanged;
        _autoSyncManager.FolderSynced += OnAutoSyncFolderSynced;

        ReloadSavedPeersCollection();
        ReloadPinnedLocalFolders();
        LoadHistoryEntries();
        LoadColumnWidthsFromSettings();

        _autoSyncManager.LoadPairs(_settings.AutoSyncPairs);
        ReloadAutoSyncPairsCollection();

        ShowTransferTabCommand = new RelayCommand(() => ActiveTabIndex = 0);
        ShowAutoSyncTabCommand = new RelayCommand(() => ActiveTabIndex = 1);
        ShowHistoryTabCommand = new RelayCommand(() => ActiveTabIndex = 2);
        ShowSettingsTabCommand = new RelayCommand(() => ActiveTabIndex = 3);
        SyncAllAutoSyncPairsCommand = new AsyncRelayCommand(async () =>
        {
            await _autoSyncManager.TriggerSyncAllAsync();
            ShowToast("Synced all active folder pairs");
        });
        ToggleWebPortalCommand = new AsyncRelayCommand(ToggleWebPortalAsync);
        ToggleHiddenFilesCommand = new RelayCommand(() => ShowHiddenFiles = !ShowHiddenFiles);
        TogglePinLocalCommand = new RelayCommand(TogglePinLocal, () => CanGoUpLocal);
        TogglePinRemoteCommand = new AsyncRelayCommand(() => { TogglePinRemote(); return Task.CompletedTask; }, () => IsConnected && RemotePath != FileShareServer.DrivesVirtualPath);
        RetryFailedCommand = new RelayCommand(() =>
        {
            int retried = _transferManager.RetryAllFailed();
            if (retried > 0)
            {
                RefreshFailedFlag();
                ShowToast($"Retrying {retried} failed transfer(s)");
            }
        });
        ClearHistoryCommand = new RelayCommand(() =>
        {
            _allHistoryItems.Clear();
            TransferHistoryStore.Save(AppSettings.GetHistoryFilePath(), []);
            ApplyHistoryFilter();
            ShowToast("Transfer history cleared");
        });
        ClearLogCommand = new RelayCommand(() => LogEntries.Clear());
        ToggleServerCommand = new AsyncRelayCommand(ToggleServerAsync);
        DisconnectIncomingPeersCommand = new AsyncRelayCommand(() => _server.DisconnectIncomingClientsAsync());
        ToggleInstallerServerCommand = new AsyncRelayCommand(ToggleInstallerServerAsync);
        RegeneratePinCommand = new RelayCommand(() =>
        {
            HostPin = PinAuth.GeneratePin();
            AppendLog($"Generated new pairing PIN: {HostPinFormatted}");
        });
        RefreshInterfacesCommand = new RelayCommand(RefreshLocalInterfaces);
        RefreshTailscaleCommand = new AsyncRelayCommand(async () =>
        {
            TailscaleDiscoveryService.ResetExecutableCache();
            RefreshLocalInterfaces();
            await _discovery.SendProbeNowAsync();
        });
        ScanPeersCommand = new AsyncRelayCommand(() => _discovery.SendProbeNowAsync());
        ConnectCommand = new AsyncRelayCommand(async () => await TryConnectAsync());
        DisconnectCommand = new AsyncRelayCommand(DisconnectPeerAsync);
        ClearConnectionErrorCommand = new RelayCommand(() => ConnectionError = string.Empty);

        // Local pane commands
        LocalDrivesCommand = new RelayCommand(() => LoadLocalDirectory(FileShareServer.DrivesVirtualPath));
        LocalHomeCommand = new RelayCommand(() => LoadLocalDirectory(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)));
        LocalDesktopCommand = new RelayCommand(() => LoadLocalDirectory(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)));
        LocalDownloadsCommand = new RelayCommand(() =>
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string dl = Path.Combine(home, "Downloads");
            LoadLocalDirectory(Directory.Exists(dl) ? dl : home);
        });
        LocalDocumentsCommand = new RelayCommand(() => LoadLocalDirectory(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)));
        GoUpLocalCommand = new RelayCommand(GoUpLocalDirectory, () => CanGoUpLocal);
        RefreshLocalCommand = new RelayCommand(() => LoadLocalDirectory(LocalPath));
        NavigateLocalInputCommand = new RelayCommand(() => LoadLocalDirectory(LocalPathInput));
        SelectAllLocalCommand = new RelayCommand(() => SetLocalSelectionAll(true));
        ClearLocalSelectionCommand = new RelayCommand(() => SetLocalSelectionAll(false));
        SendSelectedCommand = new AsyncRelayCommand(SendSelectedToRemoteAsync, () => CanWriteRemote);

        // Remote pane commands
        RemoteDrivesCommand = new AsyncRelayCommand(() => LoadRemoteDirectoryAsync(FileShareServer.DrivesVirtualPath));
        RemoteHomeCommand = new AsyncRelayCommand(() => LoadRemoteDirectoryAsync(_connectedPeer?.HomePath ?? FileShareServer.DrivesVirtualPath));
        RemoteDesktopCommand = new AsyncRelayCommand(() => LoadRemoteDirectoryAsync(_connectedPeer?.DesktopPath ?? _connectedPeer?.HomePath ?? FileShareServer.DrivesVirtualPath));
        RemoteDownloadsCommand = new AsyncRelayCommand(() => LoadRemoteDirectoryAsync(_connectedPeer?.DownloadsPath ?? _connectedPeer?.HomePath ?? FileShareServer.DrivesVirtualPath));
        RemoteDocumentsCommand = new AsyncRelayCommand(() => LoadRemoteDirectoryAsync(_connectedPeer?.DocumentsPath ?? _connectedPeer?.HomePath ?? FileShareServer.DrivesVirtualPath));
        GoUpRemoteCommand = new AsyncRelayCommand(GoUpRemoteDirectoryAsync, () => CanGoUpRemote);
        RefreshRemoteCommand = new AsyncRelayCommand(() => LoadRemoteDirectoryAsync(RemotePath), () => IsConnected);
        NavigateRemoteInputCommand = new AsyncRelayCommand(() => LoadRemoteDirectoryAsync(RemotePathInput));
        SelectAllRemoteCommand = new RelayCommand(() => SetRemoteSelectionAll(true));
        ClearRemoteSelectionCommand = new RelayCommand(() => SetRemoteSelectionAll(false));
        PullSelectedCommand = new AsyncRelayCommand(PullSelectedToLocalAsync, () => IsConnected);

        PauseAllCommand = new RelayCommand(() => { _transferManager.PauseAll(); RefreshAllTransferItemsUi(); });
        ResumeAllCommand = new RelayCommand(() => { _transferManager.ResumeAll(); RefreshAllTransferItemsUi(); });
        CancelAllCommand = new RelayCommand(() => _transferManager.CancelAll());
        ClearFinishedCommand = new RelayCommand(() =>
        {
            _transferManager.ClearCompleted();
            var keepIds = _transferManager.GetItemsSnapshot().Select(x => x.Id).ToHashSet();
            for (int i = Transfers.Count - 1; i >= 0; i--)
            {
                if (!keepIds.Contains(Transfers[i].Model.Id))
                {
                    _transferMap.Remove(Transfers[i].Model.Id);
                    Transfers.RemoveAt(i);
                }
            }
            SavePendingQueueSafe();
            RefreshFailedFlag();
        });
        ClearAllTransfersCommand = new RelayCommand(() =>
        {
            _transferManager.ClearAll();
            _transferMap.Clear();
            Transfers.Clear();
            SavePendingQueueSafe();
            RefreshFailedFlag();
        });
        SaveSettingsCommand = new RelayCommand(() => { _settings.Save(); AppendLog("Settings saved."); });
        CheckForUpdatesCommand = new AsyncRelayCommand(() => CheckForUpdatesAsync(silentIfUpToDate: false), () => !IsCheckingForUpdates && !IsDownloadingUpdate);
        InstallUpdateCommand = new AsyncRelayCommand(InstallUpdateAsync, () => _pendingUpdate is not null && !IsDownloadingUpdate);
        DismissUpdateBannerCommand = new RelayCommand(() => HasAvailableUpdate = false);
        SendSharedTextCommand = new AsyncRelayCommand(SendSharedTextAsync, () => IsConnected && !string.IsNullOrWhiteSpace(ShareTextInput));
        DismissReceivedTextCommand = new RelayCommand(() => HasReceivedText = false);
        _updateStatusText = $"Current version {AppVersionText}";

        // Populate Local pane right away (Home folder, or Drives if Home is inaccessible)
        string startLocal = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        LoadLocalDirectory(Directory.Exists(startLocal) ? startLocal : FileShareServer.DrivesVirtualPath);

        if (_settings.AutoStartServer)
        {
            try
            {
                _server.Start();
                IsServerRunning = true;
            }
            catch (Exception ex)
            {
                AppendLog($"Could not start share server on port {_settings.ListenPort}: {ex.Message}");
            }
        }

        // Refresh interfaces AFTER server starts so PrimaryAddressText displays the actual listening port (not :0)
        RefreshLocalInterfaces();

        try
        {
            _discovery.Start();
        }
        catch (Exception ex)
        {
            AppendLog($"Discovery warning: {ex.Message}");
        }

        AppendLog("SwiftBeam ready. Auto-discovering peers on Wi-Fi, Wired LAN, and Direct Ethernet cables.");

        if (_settings.StartWithSystem)
            AutoStartHelper.TrySetAutoStart(true);

        try
        {
            int restoredCount = _transferManager.LoadPendingQueue(AppSettings.GetPendingQueueFilePath());
            if (restoredCount > 0)
            {
                AppendLog($"Restored {restoredCount} unfinished transfer(s) as Paused from previous session.");
                ShowToast($"Restored {restoredCount} paused transfer(s) — click Resume to continue");
            }
        }
        catch (Exception ex)
        {
            AppendLog($"Queue restore warning: {ex.Message}");
        }

        if (_settings.AutoCheckUpdates)
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(3000);
                await CheckForUpdatesAsync(silentIfUpToDate: true);
            });
        }
    }

    // --- Local File Browser Logic ---
    public void LoadLocalDirectory(string? targetPath)
    {
        string raw = (targetPath ?? string.Empty).Trim();
        _allLocalEntries.Clear();
        LocalEmptyMessage = string.Empty;
        IsEditingLocalPath = false;

        if (string.IsNullOrEmpty(raw) || raw.Equals(FileShareServer.DrivesVirtualPath, StringComparison.OrdinalIgnoreCase) || raw.Equals("This PC / Drives", StringComparison.OrdinalIgnoreCase))
        {
            LocalPath = FileShareServer.DrivesVirtualPath;
            _localFreeDiskBytes = null;
            LocalFreeSpaceText = string.Empty;
            foreach (var root in FileShareServer.EnumerateRoots())
                AddLocalEntry(root);
            ApplyLocalFilter();
            UpdateLocalSelectionCount();
            return;
        }

        try
        {
            string osPath = raw.Replace('/', Path.DirectorySeparatorChar);
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && osPath.Length == 2 && osPath[1] == ':')
                osPath += Path.DirectorySeparatorChar;

            string full = Path.GetFullPath(osPath);
            if (!Directory.Exists(full))
            {
                LocalEmptyMessage = $"Folder not found: {full}";
                ApplyLocalFilter();
                return;
            }

            LocalPath = full;
            var (freeBytes, _) = FileShareServer.TryGetDiskSpace(full);
            _localFreeDiskBytes = freeBytes;
            LocalFreeSpaceText = freeBytes is long fb ? $"{TransferManager.FormatBytes(fb)} free" : string.Empty;

            var di = new DirectoryInfo(full);
            bool includeHidden = ShowHiddenFiles;

            foreach (var d in SafeEnumerate(() => di.EnumerateDirectories().OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)))
            {
                try
                {
                    if ((d.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    if ((d.Attributes & FileAttributes.System) != 0 && (d.Attributes & FileAttributes.Hidden) != 0) continue;
                    bool isHidden = FileShareServer.IsHiddenEntry(d.Name, d.Attributes);
                    if (isHidden && !includeHidden) continue;
                    AddLocalEntry(new RemoteEntry(d.Name, d.FullName, true, 0, d.LastWriteTimeUtc, isHidden));
                }
                catch { }
            }

            foreach (var f in SafeEnumerate(() => di.EnumerateFiles().OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)))
            {
                try
                {
                    if ((f.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    if ((f.Attributes & FileAttributes.System) != 0 && (f.Attributes & FileAttributes.Hidden) != 0) continue;
                    bool isHidden = FileShareServer.IsHiddenEntry(f.Name, f.Attributes);
                    if (isHidden && !includeHidden) continue;
                    AddLocalEntry(new RemoteEntry(f.Name, f.FullName, false, f.Length, f.LastWriteTimeUtc, isHidden));
                }
                catch { }
            }

            if (_allLocalEntries.Count == 0)
                LocalEmptyMessage = "This folder is empty.";
        }
        catch (Exception ex)
        {
            LocalEmptyMessage = $"Cannot open folder: {ex.Message}";
        }

        ApplyLocalFilter();
        UpdateLocalSelectionCount();
    }

    private void AddLocalEntry(RemoteEntry entry)
    {
        var vm = new RemoteEntryViewModel(entry);
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(RemoteEntryViewModel.IsSelected))
                UpdateLocalSelectionCount();
        };
        _allLocalEntries.Add(vm);
    }

    private static IEnumerable<T> SafeEnumerate<T>(Func<IEnumerable<T>> provider)
    {
        try { return provider().ToList(); }
        catch { return []; }
    }

    public void OpenLocalEntry(RemoteEntryViewModel entry)
    {
        if (entry.IsDirectory)
        {
            LoadLocalDirectory(entry.RelativePath);
        }
        else
        {
            entry.IsSelected = !entry.IsSelected;
            UpdateLocalSelectionCount();
        }
    }

    private void GoUpLocalDirectory()
    {
        if (string.IsNullOrEmpty(LocalPath) || LocalPath == FileShareServer.DrivesVirtualPath) return;
        var parent = Directory.GetParent(LocalPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (parent is null)
            LoadLocalDirectory(FileShareServer.DrivesVirtualPath);
        else
            LoadLocalDirectory(parent.FullName);
    }

    public void SortLocal(string column)
    {
        if (_localSortColumn.Equals(column, StringComparison.OrdinalIgnoreCase))
            _localSortAsc = !_localSortAsc;
        else
        {
            _localSortColumn = column;
            _localSortAsc = true;
        }
        OnPropertyChanged(nameof(LocalNameHeader));
        OnPropertyChanged(nameof(LocalTypeHeader));
        OnPropertyChanged(nameof(LocalModifiedHeader));
        OnPropertyChanged(nameof(LocalSizeHeader));
        ApplyLocalFilter();
    }

    public void SortRemote(string column)
    {
        if (_remoteSortColumn.Equals(column, StringComparison.OrdinalIgnoreCase))
            _remoteSortAsc = !_remoteSortAsc;
        else
        {
            _remoteSortColumn = column;
            _remoteSortAsc = true;
        }
        OnPropertyChanged(nameof(RemoteNameHeader));
        OnPropertyChanged(nameof(RemoteTypeHeader));
        OnPropertyChanged(nameof(RemoteModifiedHeader));
        OnPropertyChanged(nameof(RemoteSizeHeader));
        ApplyRemoteFilter();
    }

    private static IEnumerable<RemoteEntryViewModel> SortEntries(IEnumerable<RemoteEntryViewModel> source, string column, bool asc)
    {
        // Keep folders grouped ahead of files (standard RustDesk / File Explorer behavior)
        var dirs = source.Where(e => e.IsDirectory);
        var files = source.Where(e => !e.IsDirectory);

        IEnumerable<RemoteEntryViewModel> Order(IEnumerable<RemoteEntryViewModel> seq) => column switch
        {
            "Type" => asc
                ? seq.OrderBy(e => e.TypeLabel, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                : seq.OrderByDescending(e => e.TypeLabel, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase),
            "Modified" => asc
                ? seq.OrderBy(e => e.Entry.LastModifiedUtc).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                : seq.OrderByDescending(e => e.Entry.LastModifiedUtc).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase),
            "Size" => asc
                ? seq.OrderBy(e => e.Entry.Size).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                : seq.OrderByDescending(e => e.Entry.Size).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase),
            _ => asc
                ? seq.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                : seq.OrderByDescending(e => e.Name, StringComparer.OrdinalIgnoreCase)
        };

        return Order(dirs).Concat(Order(files));
    }

    private void ApplyLocalFilter()
    {
        FilteredLocalEntries.Clear();
        string q = LocalSearchFilter.Trim();
        var filtered = string.IsNullOrEmpty(q)
            ? _allLocalEntries
            : _allLocalEntries.Where(e => e.Name.Contains(q, StringComparison.OrdinalIgnoreCase));
        foreach (var entry in SortEntries(filtered, _localSortColumn, _localSortAsc))
            FilteredLocalEntries.Add(entry);
    }

    private void SetLocalSelectionAll(bool selected)
    {
        foreach (var item in FilteredLocalEntries) item.IsSelected = selected;
        UpdateLocalSelectionCount();
    }

    private void UpdateLocalSelectionCount()
    {
        var selected = _allLocalEntries.Where(x => x.IsSelected).ToList();
        int folders = selected.Count(x => x.IsDirectory);
        int files = selected.Count - folders;
        long bytes = selected.Where(x => !x.IsDirectory).Sum(x => x.Entry.Size);
        LocalSelectionText = selected.Count == 0
            ? $"{_allLocalEntries.Count} items"
            : (folders > 0 ? $"{files} file(s), {folders} folder(s)" : $"{files} file(s) ({TransferManager.FormatBytes(bytes)})");
    }

    // --- Server & Installer controls ---
    private async Task ToggleServerAsync()
    {
        if (IsServerRunning)
        {
            await _server.StopAsync();
            IsServerRunning = false;
        }
        else
        {
            try
            {
                _server.Options.Port = _settings.ListenPort;
                _server.Start();
                IsServerRunning = true;
                RefreshLocalInterfaces();
            }
            catch (Exception ex)
            {
                AppendLog($"Failed to start server: {ex.Message}");
            }
        }
    }

    private async Task ToggleInstallerServerAsync()
    {
        if (IsInstallerServerRunning)
        {
            await _installerServer.StopAsync();
            IsInstallerServerRunning = false;
            UpdateInstallerStatusText();
        }
        else
        {
            try
            {
                _installerServer.Start();
                IsInstallerServerRunning = true;
                RefreshLocalInterfaces();
                UpdateInstallerStatusText();
            }
            catch (Exception ex)
            {
                AppendLog($"Failed to start local download page: {ex.Message}");
            }
        }
    }

    public void SetInstallerBinariesDirectory(string folderPath)
    {
        _installerServer.RefreshArtifacts(folderPath);
        UpdateInstallerStatusText();
        AppendLog($"Updated installer binaries folder ({_installerServer.Artifacts.Summary}).");
    }

    private void UpdateInstallerStatusText()
    {
        string dlPart = _installerDownloadsCount > 0 ? $" • {_installerDownloadsCount} downloaded" : string.Empty;
        InstallerStatusText = $"{_installerServer.Artifacts.Summary}{dlPart}";
    }

    private async Task ToggleWebPortalAsync()
    {
        if (IsWebPortalRunning)
        {
            await _webPortal.StopAsync();
            IsWebPortalRunning = false;
            UpdateWebPortalStatusText();
            WebPortalQrBitmap = null;
        }
        else
        {
            try
            {
                _webPortal.Start();
                IsWebPortalRunning = true;
                RefreshLocalInterfaces();
                UpdateWebPortalStatusText();
            }
            catch (Exception ex)
            {
                AppendLog($"Failed to start Phone / Web Portal: {ex.Message}");
                ConnectionError = $"Phone / Web Portal error: {ex.Message}";
            }
        }
    }

    private void UpdateWebPortalStatusText()
    {
        if (!IsWebPortalRunning)
        {
            WebPortalStatusText = "Off — scan QR from any phone or browser";
            return;
        }

        string stats = (_webPortal.UploadedCount > 0 || _webPortal.DownloadedCount > 0)
            ? $" • {_webPortal.UploadedCount}↑ {_webPortal.DownloadedCount}↓"
            : string.Empty;
        WebPortalStatusText = $"Live on port {_webPortal.ListeningPort}{stats}";
    }

    private void RegenerateQrBitmap()
    {
        if (!IsWebPortalRunning || string.IsNullOrWhiteSpace(WebPortalUrl))
        {
            WebPortalQrBitmap = null;
            return;
        }

        try
        {
            int serverPort = _server.IsRunning ? _server.ListeningPort : ProtocolConstants.DefaultTransferPort;
            string targetUrl = WebPortalQrIncludePin && _settings.RequirePin
                ? $"{WebPortalUrl}/?qr={_webPortal.QrLoginToken}&sbport={serverPort}&pin={Uri.EscapeDataString(_settings.Pin)}"
                : $"{WebPortalUrl}/?sbport={serverPort}";

            bool[,] matrix = QrCodeEncoder.Encode(targetUrl);
            int modules = matrix.GetLength(0);
            const int quiet = 4;
            const int scale = 6;
            int pxSize = (modules + quiet * 2) * scale;

            var wb = new WriteableBitmap(new PixelSize(pxSize, pxSize), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
            using (var fb = wb.Lock())
            {
                unsafe
                {
                    byte* ptr = (byte*)fb.Address;
                    int stride = fb.RowBytes;
                    for (int y = 0; y < pxSize; y++)
                    {
                        byte* row = ptr + y * stride;
                        int my = y / scale - quiet;
                        for (int x = 0; x < pxSize; x++)
                        {
                            int mx = x / scale - quiet;
                            bool dark = mx >= 0 && mx < modules && my >= 0 && my < modules && matrix[my, mx];
                            int idx = x * 4;
                            byte c = dark ? (byte)0 : (byte)255;
                            row[idx] = c;
                            row[idx + 1] = c;
                            row[idx + 2] = c;
                            row[idx + 3] = 255;
                        }
                    }
                }
            }
            WebPortalQrBitmap = wb;
        }
        catch (Exception ex)
        {
            AppendLog($"QR render error: {ex.Message}");
            WebPortalQrBitmap = null;
        }
    }

    public void RefreshLocalInterfaces()
    {
        var list = NetworkInfo.GetActiveAddresses();
        Dispatcher.UIThread.Post(() =>
        {
            LocalInterfaces.Clear();
            foreach (var addr in list)
                LocalInterfaces.Add(addr);

            int displayPort = _server.ListeningPort > 0 ? _server.ListeningPort : _settings.ListenPort;
            var primary = list.FirstOrDefault();
            PrimaryAddressText = primary is not null
                ? $"{primary.LinkBadge}: {primary.DisplayAddress}:{displayPort}"
                : $"Port {displayPort} (no active network)";

            int httpPort = _installerServer.IsRunning ? _installerServer.ListeningPort : InstallerWebServer.DefaultHttpPort;
            InstallerUrls.Clear();
            var ipv4Addrs = list.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork).ToList();
            foreach (var v4 in ipv4Addrs)
                InstallerUrls.Add($"http://{v4.Address}:{httpPort}  ({v4.LinkBadge} • {v4.InterfaceName})");

            var bestV4 = ipv4Addrs.FirstOrDefault(a => a.LinkKind != LinkKind.Tailscale) ?? ipv4Addrs.FirstOrDefault();
            InstallerUrl = bestV4 is not null ? $"http://{bestV4.Address}:{httpPort}" : $"http://localhost:{httpPort}";

            int portalPort = _webPortal.IsRunning ? _webPortal.ListeningPort : WebPortalServer.DefaultHttpPort;
            WebPortalUrl = bestV4 is not null ? $"http://{bestV4.Address}:{portalPort}" : $"http://localhost:{portalPort}";
            if (IsWebPortalRunning)
                RegenerateQrBitmap();

            OnPropertyChanged(nameof(TailscaleAddressText));
        });
    }

    private void OnTailscaleStatusChanged(TailscaleStatusSnapshot snapshot)
    {
        Dispatcher.UIThread.Post(() =>
        {
            _tailscaleStatus = snapshot;
            OnPropertyChanged(nameof(IsTailscaleInstalled));
            OnPropertyChanged(nameof(IsTailscaleRunning));
            OnPropertyChanged(nameof(ShowInstallTailscaleButton));
            OnPropertyChanged(nameof(HasTailscaleAddress));
            OnPropertyChanged(nameof(TailscaleAddressText));
            OnPropertyChanged(nameof(TailscaleStatusDotBrush));
            OnPropertyChanged(nameof(TailscaleStatusTitle));
            OnPropertyChanged(nameof(TailscaleStatusDetail));
            RefreshLocalInterfaces();
        });
    }

    private void OnPeersChanged(IReadOnlyList<PeerInfo> peers)
    {
        Dispatcher.UIThread.Post(() =>
        {
            string? selectedId = SelectedPeer?.ServerId;
            DiscoveredPeers.Clear();
            foreach (var peer in peers)
                DiscoveredPeers.Add(new PeerItemViewModel(peer));

            RefreshDiscoveredPeersSavedFlags();
            OnPropertyChanged(nameof(HasNoDiscoveredPeers));

            if (selectedId is not null)
            {
                var stillThere = DiscoveredPeers.FirstOrDefault(p => p.ServerId == selectedId);
                _selectedPeer = stillThere;
                OnPropertyChanged(nameof(SelectedPeer));
            }
            else if (DiscoveredPeers.Count == 1 && string.IsNullOrWhiteSpace(ConnectHost) && !IsConnected)
            {
                // Auto-select the only discovered nearby computer so user can click Connect right away
                SelectNearbyPeerForConnect(DiscoveredPeers[0]);
            }
        });
    }

    private void RefreshDiscoveredPeersSavedFlags()
    {
        foreach (var peer in DiscoveredPeers)
            peer.IsSaved = IsPeerSavedWithPin(peer);
    }

    private bool IsPeerSavedWithPin(PeerItemViewModel peer)
    {
        foreach (var ep in peer.Endpoints)
        {
            var match = _settings.SavedPeers.FirstOrDefault(s =>
                s.Host.Equals(ep.Host, StringComparison.OrdinalIgnoreCase) &&
                s.Port == ep.Port &&
                !string.IsNullOrWhiteSpace(s.SavedPin));
            if (match is not null)
                return true;
        }

        return _settings.SavedPeers.Any(s =>
            !string.IsNullOrWhiteSpace(s.DeviceName) &&
            s.DeviceName.Equals(peer.DeviceName, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(s.SavedPin));
    }

    public SavedPeerEntry? FindSavedPeerForTarget(string host, int port, string? deviceName = null)
    {
        string h = (host ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(h))
        {
            var exact = _settings.SavedPeers.FirstOrDefault(p =>
                p.Host.Equals(h, StringComparison.OrdinalIgnoreCase) && p.Port == port);
            if (exact is not null)
                return exact;
        }

        if (!string.IsNullOrWhiteSpace(deviceName))
        {
            var byName = _settings.SavedPeers.FirstOrDefault(p =>
                !string.IsNullOrWhiteSpace(p.DeviceName) &&
                p.DeviceName.Equals(deviceName.Trim(), StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(p.SavedPin));
            if (byName is not null)
                return byName;
        }

        return null;
    }

    public bool CurrentTargetHasSavedPin()
    {
        int port = int.TryParse(ConnectPort.Trim(), out int parsed) ? parsed : ProtocolConstants.DefaultTransferPort;
        var saved = FindSavedPeerForTarget(ConnectHost.Trim(), port, SelectedPeer?.DeviceName);
        if (saved is null || string.IsNullOrWhiteSpace(saved.SavedPin))
            return false;

        if (string.IsNullOrWhiteSpace(ConnectPin))
            ConnectPin = saved.SavedPin;
        return true;
    }

    public bool CurrentTargetRequiresPin() => SelectedPeer is null || SelectedPeer.RequiresPin;

    public void SelectNearbyPeerForConnect(PeerItemViewModel peer)
    {
        SelectedPeer = peer;
        ConnectTargetDisplayName = peer.DeviceName;
        ConnectionError = string.Empty;

        int port = SelectedPeerEndpoint?.Port ?? ProtocolConstants.DefaultTransferPort;
        var saved = FindSavedPeerForTarget(ConnectHost.Trim(), port, peer.DeviceName);
        if (saved is not null)
        {
            ConnectUseTls = saved.UseTls;
            ConnectPin = saved.SavedPin ?? string.Empty;
        }
        else
        {
            ConnectPin = string.Empty;
        }
    }

    public void SelectSavedPeerForConnect(SavedPeerEntry saved)
    {
        _selectedPeer = null;
        OnPropertyChanged(nameof(SelectedPeer));
        SelectedPeerEndpoints.Clear();
        _selectedPeerEndpoint = null;
        OnPropertyChanged(nameof(SelectedPeerEndpoint));
        OnPropertyChanged(nameof(HasMultipleEndpoints));

        ConnectHost = saved.Host;
        ConnectPort = saved.Port.ToString();
        ConnectUseTls = saved.UseTls;
        ConnectPin = saved.SavedPin ?? string.Empty;
        ConnectTargetDisplayName = string.IsNullOrWhiteSpace(saved.DeviceName)
            ? saved.Host
            : $"★ {saved.DeviceName}";
        ConnectionError = string.Empty;
    }

    public void PrepareManualTarget()
    {
        _selectedPeer = null;
        OnPropertyChanged(nameof(SelectedPeer));
        SelectedPeerEndpoints.Clear();
        _selectedPeerEndpoint = null;
        OnPropertyChanged(nameof(SelectedPeerEndpoint));
        OnPropertyChanged(nameof(HasMultipleEndpoints));

        string host = ConnectHost.Trim();
        ConnectTargetDisplayName = host;
        ConnectionError = string.Empty;

        int port = int.TryParse(ConnectPort.Trim(), out int parsed) ? parsed : ProtocolConstants.DefaultTransferPort;
        var saved = FindSavedPeerForTarget(host, port);
        if (saved is not null && !string.IsNullOrWhiteSpace(saved.SavedPin))
        {
            ConnectUseTls = saved.UseTls;
            ConnectPin = saved.SavedPin;
        }
        else
        {
            ConnectPin = string.Empty;
        }
    }

    public void SetConnectionError(string message) => ConnectionError = message;

    // --- Remote Connection & File Browser Logic ---
    public async Task<ConnectAttemptResult> TryConnectAsync()
    {
        if (IsConnecting)
            return new ConnectAttemptResult(false, false, null);

        ConnectionError = string.Empty;

        string host = ConnectHost.Trim();
        if (string.IsNullOrWhiteSpace(host))
        {
            const string msg = "Select a nearby computer or enter an IP address.";
            ConnectionError = msg;
            return new ConnectAttemptResult(false, false, msg);
        }

        // Allow pasting "host:port" (e.g. Tailscale "100.80.168.0:45890") or "[ipv6]:port"
        int? inlinePort = null;
        if (host.StartsWith('['))
        {
            int close = host.IndexOf(']');
            if (close > 1)
            {
                string rest = host[(close + 1)..].Trim();
                host = host[1..close];
                if (rest.StartsWith(':') && int.TryParse(rest[1..], out int p) && p is >= 1 and <= 65535)
                    inlinePort = p;
            }
        }
        else
        {
            int firstColon = host.IndexOf(':');
            int lastColon = host.LastIndexOf(':');
            if (firstColon > 0 && firstColon == lastColon &&
                int.TryParse(host[(lastColon + 1)..], out int p) && p is >= 1 and <= 65535)
            {
                inlinePort = p;
                host = host[..lastColon].Trim();
            }
        }

        if (inlinePort.HasValue)
        {
            ConnectHost = host;
            ConnectPort = inlinePort.Value.ToString();
        }

        if (!int.TryParse(ConnectPort.Trim(), out int port) || port is < 1 or > 65535)
        {
            const string msg = "Invalid port number.";
            ConnectionError = msg;
            return new ConnectAttemptResult(false, false, msg);
        }

        string? oldRev = _activeReverseToken;
        _activeReverseToken = _server.IsRunning ? _server.RegisterReverseConnectToken(host) : null;
        if (!string.IsNullOrEmpty(oldRev))
            _server.RevokeReverseConnectToken(oldRev);

        var browseTarget = new ConnectionTarget(
            host,
            port,
            ConnectPin.Trim(),
            ConnectUseTls,
            _settings.DeviceName,
            ReverseCallbackPort: _server.IsRunning ? _server.ListeningPort : 0,
            ReverseCallbackToken: _activeReverseToken);
        var transferTarget = new ConnectionTarget(host, port, ConnectPin.Trim(), ConnectUseTls, _settings.DeviceName);

        try
        {
            IsConnecting = true;
            var meta = await _browseClient.ConnectAsync(browseTarget);
            _transferManager.ConfigureTarget(transferTarget);

            _isMutualReverseConnection = false;
            _mutualPeerRemoteAddress = host;
            _lastConnectionTarget = transferTarget;
            _connectedPeer = meta;
            string encBadge = meta.TlsActive ? "TLS 1.3" : "Direct Plain";
            string linkBadge = SelectedPeerEndpoint?.LinkBadge ?? "Network";
            _connectedEndpointSummary = $"{host}:{port} • {linkBadge} • {encBadge}";
            ConnectTargetDisplayName = meta.DeviceName;
            IsConnected = true;

            // Remember this computer (and PIN if RememberPin is checked) for 1-click reconnect next time
            _settings.UpsertSavedPeer(meta.DeviceName, host, port, ConnectUseTls, RememberPin ? ConnectPin.Trim() : string.Empty);
            ReloadSavedPeersCollection();
            ReloadPinnedRemoteFolders();

            AppendLog($"Connected to {meta.DeviceName} ({meta.OsPlatform}) at {host}:{port} ({encBadge})");

            // Jump immediately to remote Home folder (or Drives / root) so files appear right away!
            string initialPath = meta.FullFilesystemAccess
                ? (!string.IsNullOrWhiteSpace(meta.HomePath) ? meta.HomePath : FileShareServer.DrivesVirtualPath)
                : string.Empty;

            await LoadRemoteDirectoryAsync(initialPath);
            return new ConnectAttemptResult(true, false, null);
        }
        catch (UnauthorizedAccessException ex)
        {
            _server.RevokeReverseConnectToken(_activeReverseToken);
            _activeReverseToken = null;
            _mutualPeerRemoteAddress = null;
            _connectedPeer = null;
            IsConnected = false;
            ConnectionError = ex.Message;
            AppendLog($"Connect auth rejected ({host}:{port}): {ex.Message}");
            return new ConnectAttemptResult(false, true, ex.Message);
        }
        catch (Exception ex)
        {
            _server.RevokeReverseConnectToken(_activeReverseToken);
            _activeReverseToken = null;
            _mutualPeerRemoteAddress = null;
            _connectedPeer = null;
            IsConnected = false;
            ConnectionError = ex.Message;
            AppendLog($"Connect failed ({host}:{port}): {ex.Message}");
            return new ConnectAttemptResult(false, false, ex.Message);
        }
        finally
        {
            IsConnecting = false;
        }
    }

    private void OnMutualPeerOfferReceived(MutualPeerOffer offer)
    {
        Dispatcher.UIThread.Post(async () =>
        {
            if (IsConnected || IsConnecting || string.IsNullOrWhiteSpace(offer.RemoteAddress) || offer.CallbackPort <= 0)
                return;

            var transferTarget = new ConnectionTarget(
                offer.RemoteAddress,
                offer.CallbackPort,
                string.Empty,
                offer.TlsActive,
                _settings.DeviceName,
                MutualAuthToken: offer.MutualAuthToken);

            try
            {
                IsConnecting = true;
                var meta = await _browseClient.ConnectAsync(transferTarget);
                _transferManager.ConfigureTarget(transferTarget);

                _isMutualReverseConnection = true;
                _mutualPeerRemoteAddress = offer.RemoteAddress;
                _lastConnectionTarget = transferTarget;
                _connectedPeer = meta;
                string encBadge = meta.TlsActive ? "TLS 1.3" : "Direct Plain";
                _connectedEndpointSummary = $"{offer.RemoteAddress}:{offer.CallbackPort} • Mutual • {encBadge}";
                ConnectTargetDisplayName = meta.DeviceName;
                IsConnected = true;

                ReloadPinnedRemoteFolders();
                AppendLog($"Auto-connected back to {meta.DeviceName} ({offer.RemoteAddress}:{offer.CallbackPort}, {encBadge})");
                ShowToast($"Connected with {meta.DeviceName}");

                string initialPath = meta.FullFilesystemAccess
                    ? (!string.IsNullOrWhiteSpace(meta.HomePath) ? meta.HomePath : FileShareServer.DrivesVirtualPath)
                    : string.Empty;
                await LoadRemoteDirectoryAsync(initialPath);
            }
            catch (Exception ex)
            {
                _isMutualReverseConnection = false;
                _mutualPeerRemoteAddress = null;
                AppendLog($"Mutual reverse-connect to {offer.ClientName} skipped ({ex.Message})");
            }
            finally
            {
                IsConnecting = false;
            }
        });
    }

    private Task DisconnectPeerAsync() => DisconnectPeerAsync(notifyPeerClosed: false);

    private async Task DisconnectPeerAsync(bool notifyPeerClosed)
    {
        string? peerToKick = _mutualPeerRemoteAddress;
        string? revToken = _activeReverseToken;
        string? disconnectedName = _connectedPeer?.DeviceName;

        _activeReverseToken = null;
        _isMutualReverseConnection = false;
        _mutualPeerRemoteAddress = null;

        await _browseClient.DisconnectAsync();
        if (!string.IsNullOrEmpty(revToken))
            _server.RevokeReverseConnectToken(revToken);
        if (!notifyPeerClosed && !string.IsNullOrWhiteSpace(peerToKick))
            await _server.DisconnectPeerAsync(peerToKick);

        _lastConnectionTarget = null;
        _connectedPeer = null;
        _connectedEndpointSummary = string.Empty;
        IsConnected = false;
        IsEditingRemotePath = false;
        RemotePath = string.Empty;
        _remoteFreeDiskBytes = null;
        RemoteFreeSpaceText = string.Empty;
        PinnedRemoteFolders.Clear();
        RemoteBreadcrumbs.Clear();
        RemoteEmptyMessage = string.Empty;
        _allRemoteEntries.Clear();
        FilteredRemoteEntries.Clear();
        RemoteSelectionText = "Not connected";
        AppendLog("Disconnected from remote computer.");
        if (notifyPeerClosed && !string.IsNullOrWhiteSpace(disconnectedName))
            ShowToast($"{disconnectedName} disconnected");
    }

    public async Task OpenRemoteEntryAsync(RemoteEntryViewModel entry)
    {
        if (!IsConnected) return;
        if (entry.IsDirectory)
        {
            await LoadRemoteDirectoryAsync(entry.RelativePath);
        }
        else
        {
            entry.IsSelected = !entry.IsSelected;
            UpdateRemoteSelectionCount();
        }
    }

    private async Task GoUpRemoteDirectoryAsync()
    {
        if (!IsConnected || string.IsNullOrEmpty(RemotePath) || RemotePath == FileShareServer.DrivesVirtualPath)
            return;

        string clean = RemotePath.Replace('\\', '/');
        if (RemoteHasFullFs)
        {
            // At root "/" or "C:/" -> jump to Drives list
            if (clean == "/" || (clean.Length == 3 && clean[1] == ':' && clean[2] == '/') || (clean.Length == 2 && clean[1] == ':'))
            {
                await LoadRemoteDirectoryAsync(FileShareServer.DrivesVirtualPath);
                return;
            }

            clean = clean.TrimEnd('/');
            int idx = clean.LastIndexOf('/');
            if (idx <= 0)
            {
                await LoadRemoteDirectoryAsync(clean.StartsWith('/') ? "/" : FileShareServer.DrivesVirtualPath);
                return;
            }

            string parent = clean[..idx];
            if (parent.Length == 2 && parent[1] == ':') parent += "/";
            await LoadRemoteDirectoryAsync(parent);
        }
        else
        {
            int idx = clean.LastIndexOf('/');
            string parent = idx <= 0 ? string.Empty : clean[..idx];
            await LoadRemoteDirectoryAsync(parent);
        }
    }

    public async Task LoadRemoteDirectoryAsync(string relativePath)
    {
        if (!IsConnected) return;
        try
        {
            IsEditingRemotePath = false;
            string target = (relativePath ?? string.Empty).Trim();
            if (target.Equals("Drives / Roots", StringComparison.OrdinalIgnoreCase))
                target = FileShareServer.DrivesVirtualPath;

            ListDirResponseMessage resp;
            try
            {
                resp = await _browseClient.ListDirectoryAsync(target, recursive: false, includeHidden: ShowHiddenFiles);
            }
            catch (Exception ex) when (ex is IOException or EndOfStreamException or SocketException && _lastConnectionTarget is not null)
            {
                // Transparently reconnect browse socket if Wi-Fi/cable briefly dropped while idle
                await _browseClient.ConnectAsync(_lastConnectionTarget);
                resp = await _browseClient.ListDirectoryAsync(target, recursive: false, includeHidden: ShowHiddenFiles);
            }
            if (!string.IsNullOrEmpty(resp.Error))
            {
                ConnectionError = resp.Error;
                RemoteEmptyMessage = resp.Error;
                return;
            }

            ConnectionError = string.Empty;
            _remoteFreeDiskBytes = resp.FreeDiskBytes;
            RemoteFreeSpaceText = resp.FreeDiskBytes is long fb ? $"{TransferManager.FormatBytes(fb)} free" : string.Empty;
            RemotePath = resp.CurrentPath;
            _allRemoteEntries.Clear();
            foreach (var entry in resp.Entries)
            {
                var vm = new RemoteEntryViewModel(entry);
                vm.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(RemoteEntryViewModel.IsSelected))
                        UpdateRemoteSelectionCount();
                };
                _allRemoteEntries.Add(vm);
            }

            RemoteEmptyMessage = _allRemoteEntries.Count == 0
                ? "This folder is empty."
                : string.Empty;

            ApplyRemoteFilter();
            UpdateRemoteSelectionCount();
        }
        catch (Exception ex)
        {
            ConnectionError = $"Browse failed: {ex.Message}";
            AppendLog($"Browse error: {ex.Message}");
        }
    }

    private void ApplyRemoteFilter()
    {
        FilteredRemoteEntries.Clear();
        string q = RemoteSearchFilter.Trim();
        var filtered = string.IsNullOrEmpty(q)
            ? _allRemoteEntries
            : _allRemoteEntries.Where(e => e.Name.Contains(q, StringComparison.OrdinalIgnoreCase));
        foreach (var entry in SortEntries(filtered, _remoteSortColumn, _remoteSortAsc))
            FilteredRemoteEntries.Add(entry);
    }

    // --- Saved Peers management ---
    private void ReloadSavedPeersCollection()
    {
        Dispatcher.UIThread.Post(() =>
        {
            SavedPeers.Clear();
            foreach (var p in _settings.SavedPeers)
                SavedPeers.Add(p);
            OnPropertyChanged(nameof(HasSavedPeers));
            RefreshDiscoveredPeersSavedFlags();
        });
    }

    public void RemoveSavedPeer(SavedPeerEntry entry)
    {
        _settings.SavedPeers.RemoveAll(p => p.Host.Equals(entry.Host, StringComparison.OrdinalIgnoreCase) && p.Port == entry.Port);
        _settings.Save();
        ReloadSavedPeersCollection();
    }

    // --- Local & Remote File Actions (New Folder, Rename, Delete, Drag & Drop) ---
    public RemoteEntryViewModel? GetFirstSelectedLocalEntry() => _allLocalEntries.FirstOrDefault(x => x.IsSelected);
    public RemoteEntryViewModel? GetFirstSelectedRemoteEntry() => _allRemoteEntries.FirstOrDefault(x => x.IsSelected);
    public int GetSelectedLocalCount() => _allLocalEntries.Count(x => x.IsSelected);
    public int GetSelectedRemoteCount() => _allRemoteEntries.Count(x => x.IsSelected);
    public IReadOnlyList<string> GetSelectedLocalPaths() => _allLocalEntries.Where(x => x.IsSelected).Select(x => x.RelativePath).ToList();
    public IReadOnlyList<RemoteEntry> GetSelectedRemoteEntries() => _allRemoteEntries.Where(x => x.IsSelected).Select(x => x.Entry).ToList();

    public void SelectRangeLocal(RemoteEntryViewModel anchor, RemoteEntryViewModel target, bool value)
    {
        int i1 = FilteredLocalEntries.IndexOf(anchor);
        int i2 = FilteredLocalEntries.IndexOf(target);
        if (i1 < 0 || i2 < 0) return;
        int start = Math.Min(i1, i2);
        int end = Math.Max(i1, i2);
        for (int i = start; i <= end; i++)
            FilteredLocalEntries[i].IsSelected = value;
        UpdateLocalSelectionCount();
    }

    public void SelectRangeRemote(RemoteEntryViewModel anchor, RemoteEntryViewModel target, bool value)
    {
        int i1 = FilteredRemoteEntries.IndexOf(anchor);
        int i2 = FilteredRemoteEntries.IndexOf(target);
        if (i1 < 0 || i2 < 0) return;
        int start = Math.Min(i1, i2);
        int end = Math.Max(i1, i2);
        for (int i = start; i <= end; i++)
            FilteredRemoteEntries[i].IsSelected = value;
        UpdateRemoteSelectionCount();
    }

    public void CreateLocalFolder(string folderName)
    {
        if (string.IsNullOrEmpty(LocalPath) || LocalPath == FileShareServer.DrivesVirtualPath) return;
        try
        {
            Directory.CreateDirectory(Path.Combine(LocalPath, folderName));
            LoadLocalDirectory(LocalPath);
        }
        catch (Exception ex) { ConnectionError = $"Create folder failed: {ex.Message}"; }
    }

    public void RenameLocalSelected(string newName)
    {
        var item = GetFirstSelectedLocalEntry();
        if (item is null) return;
        try
        {
            _server.EvictCachedHandles(item.RelativePath);
            string? parent = Path.GetDirectoryName(item.RelativePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrEmpty(parent)) return;
            string dest = Path.Combine(parent, newName);
            if (item.IsDirectory) Directory.Move(item.RelativePath, dest);
            else File.Move(item.RelativePath, dest, overwrite: false);
            LoadLocalDirectory(LocalPath);
        }
        catch (Exception ex) { ConnectionError = $"Rename failed: {ex.Message}"; }
    }

    public void DeleteLocalSelected()
    {
        var items = _allLocalEntries.Where(x => x.IsSelected).ToList();
        if (items.Count == 0) return;
        foreach (var item in items)
        {
            try
            {
                _server.EvictCachedHandles(item.RelativePath);
                FileShareServer.DeleteFileOrDirectoryRobust(item.RelativePath);
            }
            catch (Exception ex) { ConnectionError = $"Delete failed ({item.Name}): {ex.Message}"; }
        }
        LoadLocalDirectory(LocalPath);
    }

    public async Task CreateRemoteFolderAsync(string folderName)
    {
        if (!IsConnected || RemotePath == FileShareServer.DrivesVirtualPath) return;
        try
        {
            string target = string.IsNullOrEmpty(RemotePath)
                ? folderName
                : (RemotePath.EndsWith('/') ? RemotePath + folderName : RemotePath + "/" + folderName);
            var resp = await _browseClient.CreateDirectoryAsync(target);
            if (!resp.Success) ConnectionError = resp.Error ?? "Could not create remote folder.";
            else await LoadRemoteDirectoryAsync(RemotePath);
        }
        catch (Exception ex) { ConnectionError = $"Create remote folder failed: {ex.Message}"; }
    }

    public async Task RenameRemoteSelectedAsync(string newName)
    {
        var item = GetFirstSelectedRemoteEntry();
        if (!IsConnected || item is null) return;
        try
        {
            var resp = await _browseClient.RenamePathAsync(item.RelativePath, newName);
            if (!resp.Success) ConnectionError = resp.Error ?? "Could not rename remote item.";
            else await LoadRemoteDirectoryAsync(RemotePath);
        }
        catch (Exception ex) { ConnectionError = $"Remote rename failed: {ex.Message}"; }
    }

    public async Task DeleteRemoteSelectedAsync()
    {
        var items = _allRemoteEntries.Where(x => x.IsSelected).ToList();
        if (!IsConnected || items.Count == 0) return;
        foreach (var item in items)
        {
            try
            {
                var resp = await _browseClient.DeletePathAsync(item.RelativePath);
                if (!resp.Success) ConnectionError = resp.Error ?? $"Could not delete {item.Name}.";
            }
            catch (Exception ex) { ConnectionError = $"Remote delete failed ({item.Name}): {ex.Message}"; }
        }
        await LoadRemoteDirectoryAsync(RemotePath);
    }

    public Task SendDroppedLocalPathsAsync(IEnumerable<string> localPaths) =>
        SendLocalPathsToRemoteAsync(localPaths, isDrop: true);

    public async Task SendLocalPathsToRemoteAsync(IEnumerable<string> localPaths, bool isDrop = false)
    {
        if (!IsConnected)
        {
            ConnectionError = "Connect to a remote computer first before sending files.";
            return;
        }
        if (IsRemoteReadOnly)
        {
            ConnectionError = "Remote share is Read-Only; uploads are disabled by the host.";
            return;
        }
        if (RemotePath == FileShareServer.DrivesVirtualPath)
        {
            ConnectionError = "Open a folder on the Remote computer (e.g. Downloads or Desktop) before sending files.";
            return;
        }

        var pathList = localPaths.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        if (pathList.Count == 0)
            return;

        ConnectionError = string.Empty;
        try
        {
            var added = await _transferManager.EnqueuePushPathsAsync(_browseClient, pathList, RemotePath);
            if (added.Count > 0)
            {
                long totalBytes = added.Sum(x => x.TotalBytes);
                bool lowSpace = _remoteFreeDiskBytes is long free && totalBytes > free;
                string verb = isDrop ? "Dropped" : "Queued";
                AppendLog($"{verb} {added.Count} file(s) → sending to {RemotePathInput} ({ParallelWorkers} parallel streams).");
                ShowToast(lowSpace
                    ? $"⚠️ Warning: Remote drive has {TransferManager.FormatBytes(_remoteFreeDiskBytes!.Value)} free for {TransferManager.FormatBytes(totalBytes)}"
                    : $"Queued {added.Count} file(s) to send");
                SavePendingQueueSafe();
            }
        }
        catch (Exception ex)
        {
            ConnectionError = $"Send failed: {ex.Message}";
            AppendLog($"Send error: {ex.Message}");
        }
    }

    public async Task PullEntriesToLocalAsync(IReadOnlyList<RemoteEntry> entries)
    {
        if (!IsConnected || entries.Count == 0)
            return;

        string destFolder = (!string.IsNullOrEmpty(LocalPath) && LocalPath != FileShareServer.DrivesVirtualPath && Directory.Exists(LocalPath))
            ? LocalPath
            : DownloadDirectory;

        ConnectionError = string.Empty;
        try
        {
            Directory.CreateDirectory(destFolder);
            string baseRemote = RemotePath == FileShareServer.DrivesVirtualPath ? string.Empty : RemotePath;
            var added = await _transferManager.EnqueueEntriesAsync(_browseClient, entries, destFolder, baseRemote, includeHidden: ShowHiddenFiles);
            if (added.Count > 0)
            {
                long totalBytes = added.Sum(x => x.TotalBytes);
                var (destFree, _) = FileShareServer.TryGetDiskSpace(destFolder);
                bool lowSpace = destFree is long free && totalBytes > free;
                AppendLog($"Pulling {added.Count} file(s) into {destFolder} ({ParallelWorkers} parallel streams).");
                ShowToast(lowSpace
                    ? $"⚠️ Warning: Local drive has {TransferManager.FormatBytes(destFree!.Value)} free for {TransferManager.FormatBytes(totalBytes)}"
                    : $"Queued {added.Count} file(s) to pull");
                SavePendingQueueSafe();
            }
        }
        catch (Exception ex)
        {
            ConnectionError = $"Pull failed: {ex.Message}";
            AppendLog($"Pull error: {ex.Message}");
        }
    }

    public void ShowToast(string message)
    {
        Dispatcher.UIThread.Post(async () =>
        {
            _toastCts?.Cancel();
            _toastCts?.Dispose();
            var cts = new CancellationTokenSource();
            _toastCts = cts;

            ToastMessage = message;
            IsToastVisible = true;

            try
            {
                await Task.Delay(4500, cts.Token);
                IsToastVisible = false;
            }
            catch (OperationCanceledException) { }
        });
    }

    private void SetRemoteSelectionAll(bool selected)
    {
        foreach (var item in FilteredRemoteEntries) item.IsSelected = selected;
        UpdateRemoteSelectionCount();
    }

    private void UpdateRemoteSelectionCount()
    {
        var selected = _allRemoteEntries.Where(x => x.IsSelected).ToList();
        int folders = selected.Count(x => x.IsDirectory);
        int files = selected.Count - folders;
        long bytes = selected.Where(x => !x.IsDirectory).Sum(x => x.Entry.Size);
        RemoteSelectionText = selected.Count == 0
            ? $"{_allRemoteEntries.Count} items"
            : (folders > 0 ? $"{files} file(s), {folders} folder(s)" : $"{files} file(s) ({TransferManager.FormatBytes(bytes)})");
    }

    // --- Two-Way Transfers: Pull (Remote -> Local) & Send (Local -> Remote) ---
    private async Task PullSelectedToLocalAsync()
    {
        if (!IsConnected) return;
        var selected = _allRemoteEntries.Where(x => x.IsSelected).Select(x => x.Entry).ToList();
        if (selected.Count == 0)
        {
            ConnectionError = "Check one or more files/folders on the Remote side to pull.";
            return;
        }

        await PullEntriesToLocalAsync(selected);
        SetRemoteSelectionAll(false);
    }

    private async Task SendSelectedToRemoteAsync()
    {
        if (!IsConnected) return;
        var selected = _allLocalEntries.Where(x => x.IsSelected).Select(x => x.Entry.RelativePath).ToList();
        if (selected.Count == 0)
        {
            ConnectionError = "Check one or more files/folders on This Computer to send.";
            return;
        }

        await SendLocalPathsToRemoteAsync(selected, isDrop: false);
        if (string.IsNullOrEmpty(ConnectionError))
            SetLocalSelectionAll(false);
    }

    private async Task SendSharedTextAsync()
    {
        string text = ShareTextInput;
        if (!IsConnected || string.IsNullOrWhiteSpace(text))
            return;

        try
        {
            var ack = await _browseClient.SendTextAsync(text, _settings.DeviceName);
            if (!ack.Success)
            {
                ConnectionError = ack.Error ?? "Could not deliver text snippet.";
                return;
            }
            _webPortal.SetHostSharedText(text);
            ShareTextInput = string.Empty;
            AppendLog($"Sent text snippet ({text.Length} chars) to {_connectedPeer?.DeviceName ?? "peer"}.");
            ShowToast("Text snippet sent");
        }
        catch (Exception ex)
        {
            ConnectionError = $"Text send failed: {ex.Message}";
            AppendLog($"Text send error: {ex.Message}");
        }
    }

    private void OnServerTextReceived(string senderName, string text)
    {
        Dispatcher.UIThread.Post(() =>
        {
            ReceivedTextSender = string.IsNullOrWhiteSpace(senderName) ? "Remote Peer" : senderName;
            ReceivedTextContent = text;
            HasReceivedText = true;
            AppendLog($"Received text snippet from {ReceivedTextSender} ({text.Length} chars).");
            ShowToast($"Text received from {ReceivedTextSender}");
        });
    }

    private void SavePendingQueueSafe()
    {
        try
        {
            _transferManager.SavePendingQueue(AppSettings.GetPendingQueueFilePath());
        }
        catch
        {
            // Ignore transient persistence write issues
        }
    }

    // --- Breadcrumbs, Pinned Folders, Preview, Sync & History ---
    private static void RebuildBreadcrumbs(ObservableCollection<PathBreadcrumbSegment> target, string rawPath, bool isLocal)
    {
        target.Clear();
        if (string.IsNullOrEmpty(rawPath) || rawPath == FileShareServer.DrivesVirtualPath)
        {
            target.Add(new PathBreadcrumbSegment(isLocal ? "This PC" : "Roots", FileShareServer.DrivesVirtualPath, true));
            return;
        }

        string norm = rawPath.Replace('\\', '/');
        if (norm == "/")
        {
            target.Add(new PathBreadcrumbSegment("Roots", FileShareServer.DrivesVirtualPath, false));
            target.Add(new PathBreadcrumbSegment("/", "/", true));
            return;
        }

        target.Add(new PathBreadcrumbSegment(isLocal ? "Drives" : "Roots", FileShareServer.DrivesVirtualPath, false));

        bool unixAbs = norm.StartsWith('/');
        string trimmed = norm.Trim('/');
        if (string.IsNullOrEmpty(trimmed))
            return;

        string[] parts = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length; i++)
        {
            string segPath;
            if (unixAbs)
            {
                segPath = "/" + string.Join('/', parts.Take(i + 1));
            }
            else if (i == 0 && parts[0].Length == 2 && parts[0][1] == ':')
            {
                segPath = parts[0] + "/";
            }
            else
            {
                segPath = string.Join('/', parts.Take(i + 1));
            }

            if (isLocal && segPath != FileShareServer.DrivesVirtualPath)
                segPath = segPath.Replace('/', Path.DirectorySeparatorChar);

            target.Add(new PathBreadcrumbSegment(parts[i], segPath, i == parts.Length - 1));
        }
    }

    private void ReloadPinnedLocalFolders()
    {
        PinnedLocalFolders.Clear();
        foreach (var entry in _settings.PinnedLocalFolders)
            PinnedLocalFolders.Add(entry);
        OnPropertyChanged(nameof(IsCurrentLocalPinned));
        OnPropertyChanged(nameof(LocalPinIcon));
    }

    private void ReloadPinnedRemoteFolders()
    {
        PinnedRemoteFolders.Clear();
        string peerKey = _connectedPeer?.DeviceName ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(peerKey) && _settings.PinnedRemoteFoldersByPeer.TryGetValue(peerKey, out var list))
        {
            foreach (var entry in list)
                PinnedRemoteFolders.Add(entry);
        }
        OnPropertyChanged(nameof(IsCurrentRemotePinned));
        OnPropertyChanged(nameof(RemotePinIcon));
    }

    public void TogglePinLocal()
    {
        if (string.IsNullOrWhiteSpace(LocalPath) || LocalPath == FileShareServer.DrivesVirtualPath) return;

        int existing = _settings.PinnedLocalFolders.FindIndex(p => p.Path.Equals(LocalPath, StringComparison.OrdinalIgnoreCase));
        if (existing >= 0)
        {
            _settings.PinnedLocalFolders.RemoveAt(existing);
            ShowToast("Removed folder pin");
        }
        else
        {
            string label = Path.GetFileName(LocalPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrWhiteSpace(label)) label = LocalPath;
            _settings.PinnedLocalFolders.Add(new PinnedFolderEntry { Name = label, Path = LocalPath });
            ShowToast($"Pinned '{label}'");
        }

        _settings.Save();
        ReloadPinnedLocalFolders();
    }

    public void UnpinLocalFolder(PinnedFolderEntry entry)
    {
        _settings.PinnedLocalFolders.RemoveAll(p => p.Path.Equals(entry.Path, StringComparison.OrdinalIgnoreCase));
        _settings.Save();
        ReloadPinnedLocalFolders();
    }

    public void TogglePinRemote()
    {
        if (!IsConnected || _connectedPeer is null || string.IsNullOrWhiteSpace(RemotePath) || RemotePath == FileShareServer.DrivesVirtualPath)
            return;

        string peerKey = _connectedPeer.DeviceName;
        if (!_settings.PinnedRemoteFoldersByPeer.TryGetValue(peerKey, out var list))
        {
            list = [];
            _settings.PinnedRemoteFoldersByPeer[peerKey] = list;
        }

        int existing = list.FindIndex(p => p.Path.Equals(RemotePath, StringComparison.OrdinalIgnoreCase));
        if (existing >= 0)
        {
            list.RemoveAt(existing);
            ShowToast("Removed remote folder pin");
        }
        else
        {
            string clean = RemotePath.TrimEnd('/');
            int slash = clean.LastIndexOf('/');
            string label = slash >= 0 ? clean[(slash + 1)..] : clean;
            if (string.IsNullOrWhiteSpace(label)) label = RemotePath;
            list.Add(new PinnedFolderEntry { Name = label, Path = RemotePath });
            ShowToast($"Pinned remote '{label}'");
        }

        _settings.Save();
        ReloadPinnedRemoteFolders();
    }

    public void UnpinRemoteFolder(PinnedFolderEntry entry)
    {
        string peerKey = _connectedPeer?.DeviceName ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(peerKey) && _settings.PinnedRemoteFoldersByPeer.TryGetValue(peerKey, out var list))
        {
            list.RemoveAll(p => p.Path.Equals(entry.Path, StringComparison.OrdinalIgnoreCase));
            _settings.Save();
            ReloadPinnedRemoteFolders();
        }
    }

    public async Task<(byte[] Data, long TotalFileSize, bool Truncated)> ReadRemotePreviewAsync(RemoteEntry entry, int maxBytes = 262_144)
    {
        if (!IsConnected)
            throw new InvalidOperationException("Not connected.");
        int limit = PreviewDialog.IsImageFile(entry.Name) ? 8 * 1024 * 1024 : maxBytes;
        return await _browseClient.ReadFilePreviewAsync(entry.RelativePath, limit);
    }

    public async Task<SyncPlanResult> PlanFolderSyncAsync(SyncDirection direction)
    {
        if (!IsConnected)
            throw new InvalidOperationException("Connect to a remote computer first.");
        if (string.IsNullOrEmpty(LocalPath) || LocalPath == FileShareServer.DrivesVirtualPath || !Directory.Exists(LocalPath))
            throw new InvalidOperationException("Open a local folder first before syncing.");
        if (RemotePath == FileShareServer.DrivesVirtualPath)
            throw new InvalidOperationException("Open a remote folder first before syncing.");

        var listing = await _browseClient.ListDirectoryAsync(RemotePath, recursive: true, includeHidden: ShowHiddenFiles);
        if (!string.IsNullOrEmpty(listing.Error))
            throw new InvalidOperationException(listing.Error);

        return FolderSyncPlanner.PlanSync(LocalPath, listing.Entries, RemotePath, direction, includeHidden: ShowHiddenFiles);
    }

    public async Task ExecuteSyncDiffAsync(IReadOnlyList<SyncDiffItem> items)
    {
        if (!IsConnected || items.Count == 0)
            return;

        int queued = 0;
        var createdRemoteDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var diff in items)
        {
            if (diff.Action == SyncActionKind.CopyToRemote)
            {
                if (IsRemoteReadOnly) continue;
                int slash = diff.RemoteFullPath.Replace('\\', '/').LastIndexOf('/');
                if (slash > 0)
                {
                    string parentDir = diff.RemoteFullPath.Replace('\\', '/')[..slash];
                    if (createdRemoteDirs.Add(parentDir))
                    {
                        try { await _browseClient.CreateDirectoryAsync(parentDir); } catch { }
                    }
                }
                _transferManager.EnqueuePushFile(diff.LocalFullPath, diff.RemoteFullPath);
                queued++;
            }
            else if (diff.Action == SyncActionKind.CopyToLocal && diff.RemoteEntry is not null)
            {
                string? localDir = Path.GetDirectoryName(diff.LocalFullPath);
                if (!string.IsNullOrEmpty(localDir))
                    Directory.CreateDirectory(localDir);
                _transferManager.EnqueueFile(diff.RemoteEntry, diff.LocalFullPath);
                queued++;
            }
        }

        if (queued > 0)
        {
            SavePendingQueueSafe();
            AppendLog($"Folder sync queued {queued} transfer(s).");
            ShowToast($"Folder sync queued {queued} file(s)");
        }
    }

    // --- Live Auto-Sync Folder Pairs ---
    public bool CanPairCurrentFolders =>
        IsConnected &&
        !string.IsNullOrEmpty(LocalPath) &&
        LocalPath != FileShareServer.DrivesVirtualPath &&
        RemotePath != FileShareServer.DrivesVirtualPath;

    public ConnectedPeerSnapshot? GetCurrentConnectedPeerSnapshot()
    {
        if (!IsConnected || _lastConnectionTarget is null || _connectedPeer is null)
            return null;
        return new ConnectedPeerSnapshot(
            _connectedPeer.DeviceName,
            _lastConnectionTarget.Host,
            _lastConnectionTarget.Port,
            _lastConnectionTarget.UseTls,
            _lastConnectionTarget.Pin);
    }

    public AutoSyncPairConfig CreateDefaultPairFromCurrentFolders()
    {
        var conn = GetCurrentConnectedPeerSnapshot();
        string localDir = (!string.IsNullOrEmpty(LocalPath) && LocalPath != FileShareServer.DrivesVirtualPath && Directory.Exists(LocalPath))
            ? LocalPath
            : _settings.DownloadDirectory;
        string remoteDir = (IsConnected && RemotePath != FileShareServer.DrivesVirtualPath)
            ? RemotePath
            : string.Empty;
        string defaultName = Path.GetFileName(localDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(defaultName))
            defaultName = "Synced Folder";

        return new AutoSyncPairConfig
        {
            Name = conn is not null ? $"{defaultName} ⇄ {conn.Value.DeviceName}" : defaultName,
            LocalPath = localDir,
            RemotePath = remoteDir,
            PeerDeviceName = conn?.DeviceName ?? string.Empty,
            PeerHost = conn?.Host ?? string.Empty,
            PeerPort = conn?.Port ?? ProtocolConstants.DefaultTransferPort,
            PeerUseTls = conn?.UseTls ?? _settings.PreferTls,
            PeerPin = conn?.Pin ?? string.Empty,
            Mode = IsRemoteReadOnly ? AutoSyncMode.ReceiveOnly : AutoSyncMode.TwoWay
        };
    }

    public async Task SaveAutoSyncPairAsync(AutoSyncPairConfig updated)
    {
        int idx = _settings.AutoSyncPairs.FindIndex(p => p.Id.Equals(updated.Id, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0)
            _settings.AutoSyncPairs[idx] = updated;
        else
            _settings.AutoSyncPairs.Add(updated);

        _settings.Save();
        await _autoSyncManager.UpsertPairAsync(updated);
        ReloadAutoSyncPairsCollection();
        AppendLog($"Saved auto-sync folder pair '{updated.Name}' ({updated.Mode}).");
        ShowToast($"Auto-Sync pair '{updated.Name}' saved");
    }

    public async Task RemoveAutoSyncPairAsync(string pairId)
    {
        var existing = _settings.AutoSyncPairs.FirstOrDefault(p => p.Id.Equals(pairId, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
            _settings.AutoSyncPairs.Remove(existing);
        _settings.Save();
        await _autoSyncManager.RemovePairAsync(pairId, deleteSnapshot: true);
        ReloadAutoSyncPairsCollection();
        ShowToast("Removed auto-sync pair");
    }

    public async Task ToggleAutoSyncPairAsync(string pairId)
    {
        var existing = _settings.AutoSyncPairs.FirstOrDefault(p => p.Id.Equals(pairId, StringComparison.OrdinalIgnoreCase));
        if (existing is null) return;
        existing.Enabled = !existing.Enabled;
        _settings.Save();
        await _autoSyncManager.UpsertPairAsync(existing);
        ReloadAutoSyncPairsCollection();
        ShowToast(existing.Enabled ? $"Resumed '{existing.Name}'" : $"Paused '{existing.Name}'");
    }

    public Task SyncPairNowAsync(string pairId)
    {
        ShowToast("Syncing folder pair...");
        return _autoSyncManager.TriggerSyncNowAsync(pairId);
    }

    private void ReloadAutoSyncPairsCollection()
    {
        AutoSyncPairs.Clear();
        foreach (var pair in _settings.AutoSyncPairs)
            AutoSyncPairs.Add(new AutoSyncPairItemViewModel(pair, _autoSyncManager.GetStatus(pair.Id)));
        OnPropertyChanged(nameof(HasNoAutoSyncPairs));
        OnPropertyChanged(nameof(AutoSyncTabLabel));
    }

    private ConnectionTarget ResolveAutoSyncTarget(AutoSyncPairConfig cfg)
    {
        string host = cfg.PeerHost;
        int port = cfg.PeerPort > 0 ? cfg.PeerPort : ProtocolConstants.DefaultTransferPort;
        bool useTls = cfg.PeerUseTls;
        string pin = cfg.PeerPin;

        // If a nearby or Tailscale peer matches by device name, prefer its best live endpoint (thread-safe snapshot)
        if (!string.IsNullOrWhiteSpace(cfg.PeerDeviceName))
        {
            var livePeer = _discovery.GetPeersSnapshot()
                .FirstOrDefault(p => p.DeviceName.Equals(cfg.PeerDeviceName, StringComparison.OrdinalIgnoreCase));
            var liveEp = livePeer?.BestEndpoint;
            if (liveEp is not null)
            {
                host = liveEp.Host;
                port = liveEp.Port;
            }
        }

        if (string.IsNullOrWhiteSpace(pin))
        {
            List<SavedPeerEntry> savedSnapshot;
            lock (_settings.SavedPeers)
                savedSnapshot = _settings.SavedPeers.ToList();

            var saved = savedSnapshot.FirstOrDefault(s =>
                (!string.IsNullOrWhiteSpace(cfg.PeerDeviceName) && s.DeviceName.Equals(cfg.PeerDeviceName, StringComparison.OrdinalIgnoreCase)) ||
                s.Host.Equals(host, StringComparison.OrdinalIgnoreCase));
            if (saved is not null)
                pin = saved.SavedPin;
        }

        return new ConnectionTarget(host, port, pin, useTls, _settings.DeviceName);
    }

    private void OnAutoSyncStatusChanged(AutoSyncPairStatus status)
    {
        Dispatcher.UIThread.Post(() =>
        {
            var vm = AutoSyncPairs.FirstOrDefault(p => p.Id.Equals(status.PairId, StringComparison.OrdinalIgnoreCase));
            vm?.UpdateStatus(status);
        });
    }

    private void OnAutoSyncFolderSynced(string localPath, string remotePath)
    {
        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                if (!string.IsNullOrEmpty(LocalPath) && LocalPath != FileShareServer.DrivesVirtualPath &&
                    !string.IsNullOrEmpty(localPath) &&
                    string.Equals(
                        Path.GetFullPath(LocalPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                        Path.GetFullPath(localPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                        StringComparison.OrdinalIgnoreCase) &&
                    !_allLocalEntries.Any(e => e.IsSelected))
                {
                    LoadLocalDirectory(LocalPath);
                }
            }
            catch { }

            if (IsConnected && !string.IsNullOrEmpty(RemotePath) &&
                RemotePath.Replace('\\', '/').TrimEnd('/').Equals(remotePath.Replace('\\', '/').TrimEnd('/'), StringComparison.OrdinalIgnoreCase) &&
                !_allRemoteEntries.Any(e => e.IsSelected))
            {
                _ = LoadRemoteDirectoryAsync(RemotePath);
            }
        });
    }

    private void LoadHistoryEntries()
    {
        _allHistoryItems.Clear();
        foreach (var entry in TransferHistoryStore.Load(AppSettings.GetHistoryFilePath()))
            _allHistoryItems.Add(new TransferHistoryItemViewModel(entry));
        ApplyHistoryFilter();
    }

    private void ApplyHistoryFilter()
    {
        string filter = HistorySearchFilter.Trim();
        FilteredHistory.Clear();
        foreach (var item in _allHistoryItems)
        {
            if (string.IsNullOrEmpty(filter) ||
                item.FileName.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                item.PeerName.Contains(filter, StringComparison.OrdinalIgnoreCase))
            {
                FilteredHistory.Add(item);
            }
        }
        OnPropertyChanged(nameof(HasNoHistoryEntries));
    }

    private void RecordHistoryItem(TransferItem item)
    {
        if (item.Status is not (TransferStatus.Completed or TransferStatus.Failed))
            return;
        if (!_recordedHistoryIds.Add($"{item.Id}:{item.Status}"))
            return;

        var entry = new TransferHistoryEntry(
            item.Id,
            item.CompletedUtc ?? DateTime.UtcNow,
            item.Direction,
            item.FileName,
            item.LocalDestinationPath,
            item.RemoteRelativePath,
            _connectedPeer?.DeviceName ?? "Direct Peer",
            item.TotalBytes,
            item.AverageBytesPerSec,
            item.Status);

        var updated = TransferHistoryStore.Append(AppSettings.GetHistoryFilePath(), entry);
        _allHistoryItems.Clear();
        foreach (var h in updated)
            _allHistoryItems.Add(new TransferHistoryItemViewModel(h));
        ApplyHistoryFilter();
    }

    private void OnHostTransferCompleted(HostTransferRecord rec)
    {
        Dispatcher.UIThread.Post(() =>
        {
            var entry = new TransferHistoryEntry(
                Guid.NewGuid().ToString("N")[..12],
                rec.CompletedUtc,
                rec.Direction,
                rec.FileName,
                rec.LocalFullPath,
                rec.FileName,
                rec.PeerName,
                rec.TotalBytes,
                rec.AverageBytesPerSec,
                TransferStatus.Completed);

            var updated = TransferHistoryStore.Append(AppSettings.GetHistoryFilePath(), entry);
            _allHistoryItems.Clear();
            foreach (var h in updated)
                _allHistoryItems.Add(new TransferHistoryItemViewModel(h));
            ApplyHistoryFilter();

            if (rec.Direction == TransferDirection.Pull && !string.IsNullOrWhiteSpace(rec.LocalFullPath))
            {
                string? destParent = Path.GetDirectoryName(rec.LocalFullPath);
                if (!string.IsNullOrEmpty(destParent) &&
                    !string.IsNullOrEmpty(LocalPath) &&
                    LocalPath != FileShareServer.DrivesVirtualPath &&
                    string.Equals(Path.GetFullPath(destParent).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                                  Path.GetFullPath(LocalPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                                  StringComparison.OrdinalIgnoreCase) &&
                    !_allLocalEntries.Any(e => e.IsSelected))
                {
                    var now = DateTime.UtcNow;
                    if ((now - _lastHostPullRefreshUtc).TotalSeconds >= 1.5)
                    {
                        _lastHostPullRefreshUtc = now;
                        LoadLocalDirectory(LocalPath);
                    }
                }
            }
        });
    }

    private void RefreshFailedFlag()
    {
        HasFailedTransfers = Transfers.Any(t => t.Model.Status == TransferStatus.Failed);
    }

    public string GetFullLogText() => string.Join(Environment.NewLine, LogEntries);

    // --- Transfer Queue Events ---
    private void OnTransferItemAdded(TransferItem item)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_transferMap.ContainsKey(item.Id)) return;
            var vm = new TransferItemViewModel(item, _transferManager);
            _transferMap[item.Id] = vm;
            Transfers.Insert(0, vm);
            RefreshFailedFlag();
        });
    }

    private void OnTransferQueueReordered(TransferItem item)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!_transferMap.TryGetValue(item.Id, out var vm)) return;
            int idx = Transfers.IndexOf(vm);
            if (idx > 0)
                Transfers.Move(idx, 0);
            vm.Refresh();
            ShowToast($"Moved '{item.FileName}' to top of queue");
        });
    }

    private void OnTransferItemUpdated(TransferItem item)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_transferMap.TryGetValue(item.Id, out var vm))
                vm.Refresh();

            RefreshFailedFlag();
            RecordHistoryItem(item);

            // Debounced auto-refresh of destination pane when transfers finish (prevents UI thrashing on large batches)
            if (item.Status == TransferStatus.Completed)
            {
                var now = DateTime.UtcNow;
                bool anyStillActive = Transfers.Any(t => t.Model.Status is TransferStatus.Queued or TransferStatus.Transferring or TransferStatus.Verifying);
                if (!anyStillActive || (now - _lastAutoRefreshUtc).TotalSeconds >= 1.5)
                {
                    _lastAutoRefreshUtc = now;
                    if (item.Direction == TransferDirection.Pull && !_allLocalEntries.Any(e => e.IsSelected))
                        LoadLocalDirectory(LocalPath);
                    else if (item.Direction == TransferDirection.Push && IsConnected && !_allRemoteEntries.Any(e => e.IsSelected))
                        _ = LoadRemoteDirectoryAsync(RemotePath);
                }
            }
        });
    }

    private void OnTransferItemRemoved(TransferItem item)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_transferMap.Remove(item.Id, out var vm))
                Transfers.Remove(vm);
            RefreshFailedFlag();
        });
    }

    private void OnIncomingActivityChanged(IReadOnlyList<IncomingPeerActivity> peers)
    {
        Dispatcher.UIThread.Post(async () =>
        {
            bool wasConnected = _hasIncomingPeer;
            if (peers.Count == 0)
            {
                HasIncomingPeer = false;
                IncomingPeerBadge = "PEER CONNECTED";
                IncomingPeerSummary = string.Empty;
                TrayTooltipText = $"SwiftBeam ({_settings.DeviceName})";

                if (IsConnected && !IsConnecting && (_isMutualReverseConnection || !string.IsNullOrEmpty(_activeReverseToken)))
                {
                    if (!await _browseClient.PingAsync() && IsConnected && !IsConnecting)
                        await DisconnectPeerAsync(notifyPeerClosed: true);
                }
                return;
            }

            var primary = peers[0];
            bool activelyTransferring = peers.Any(p =>
                p.CurrentAction.StartsWith("Sending ", StringComparison.Ordinal) ||
                p.CurrentAction.StartsWith("Receiving ", StringComparison.Ordinal));

            IncomingPeerBadge = activelyTransferring ? "INCOMING TRANSFER" : "PEER CONNECTED";

            string rateText = primary.BytesPerSec > 1024
                ? $" • {TransferManager.FormatBytes((long)primary.BytesPerSec)}/s"
                : string.Empty;
            string totalText = primary.TotalBytesTransferred > 0
                ? $" • {TransferManager.FormatBytes(primary.TotalBytesTransferred)}"
                : string.Empty;
            string extraPeers = peers.Count > 1 ? $" (+{peers.Count - 1} more)" : string.Empty;
            string enc = primary.TlsActive ? "TLS" : "Direct";

            bool isSameAsConnectedPeer = IsConnected && _connectedPeer is not null && peers.Count == 1 &&
                (primary.ClientName.Equals(_connectedPeer.DeviceName, StringComparison.OrdinalIgnoreCase) ||
                 (!string.IsNullOrEmpty(_mutualPeerRemoteAddress) && string.Equals(primary.RemoteAddress, _mutualPeerRemoteAddress, StringComparison.OrdinalIgnoreCase)));

            IncomingPeerSummary = $"{primary.ClientName} ({primary.RemoteAddress}){extraPeers} • {primary.CurrentAction} • {primary.ActiveStreams} stream(s){rateText}{totalText} • {enc}";
            HasIncomingPeer = !isSameAsConnectedPeer || activelyTransferring;
            TrayTooltipText = $"SwiftBeam ({_settings.DeviceName}) — {primary.ClientName}: {primary.CurrentAction}";

            if (!wasConnected && !isSameAsConnectedPeer)
            {
                ShowToast($"{primary.ClientName} connected to this computer");
            }
        });
    }

    private void OnTelemetryUpdated(TransferTelemetrySnapshot snap)
    {
        Dispatcher.UIThread.Post(() =>
        {
            OverallProgressPercent = snap.OverallProgressPercent;
            AggregateSpeedText = $"{TransferManager.FormatBytes((long)snap.AggregateBytesPerSec)}/s";
            SpeedSampleRecorded?.Invoke(snap.AggregateBytesPerSec);
            ActiveWorkersText = $"{snap.ActiveWorkers} / {ParallelWorkers} streams";
            EtaText = snap.EstimatedTimeRemaining is { } eta
                ? (eta.TotalHours >= 1 ? eta.ToString(@"hh\:mm\:ss") : eta.ToString(@"mm\:ss"))
                : "--:--";

            OverallProgressText = snap.TotalBytesQueued > 0
                ? $"{snap.OverallProgressPercent:0.0}% • {TransferManager.FormatBytes(snap.TotalBytesTransferred)} / {TransferManager.FormatBytes(snap.TotalBytesQueued)} • {snap.CompletedFiles} done, {snap.QueuedOrActiveFiles} active"
                : "Ready — select files on either side to Send or Pull in parallel";

            // Detect batch completion (active dropped from >0 to 0 with new completed files)
            bool batchJustCompleted = _prevActiveTransferCount > 0 && snap.QueuedOrActiveFiles == 0 && snap.CompletedFiles > _prevCompletedTransferCount;
            if (batchJustCompleted && _settings.NotifyOnTransferComplete)
            {
                int delta = snap.CompletedFiles - _prevCompletedTransferCount;
                ShowToast($"Transfer complete — {delta} file(s) finished ({TransferManager.FormatBytes(snap.TotalBytesTransferred)})");
            }
            _prevActiveTransferCount = snap.QueuedOrActiveFiles;
            _prevCompletedTransferCount = snap.CompletedFiles;

            _sleepInhibitor.SetActive(PreventSleepDuringTransfers && snap.QueuedOrActiveFiles > 0);

            if (batchJustCompleted && PostTransferActionIndex > 0)
            {
                var action = (PostTransferAction)PostTransferActionIndex;
                PostTransferActionIndex = 0; // Reset after triggering once
                if (action == PostTransferAction.Disconnect)
                {
                    _ = DisconnectPeerAsync();
                }
                else if (action is PostTransferAction.Sleep or PostTransferAction.Shutdown)
                {
                    _ = RequestPostTransferPowerAction?.Invoke(action);
                }
            }

            foreach (var vm in Transfers)
            {
                if (vm.Model.Status is TransferStatus.Transferring or TransferStatus.Reconnecting or TransferStatus.Verifying)
                    vm.Refresh();
            }
        });
    }

    private void RefreshAllTransferItemsUi()
    {
        Dispatcher.UIThread.Post(() =>
        {
            foreach (var vm in Transfers) vm.Refresh();
        });
    }

    private void AppendLog(string message)
    {
        string line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        Dispatcher.UIThread.Post(() =>
        {
            LogEntries.Insert(0, line);
            while (LogEntries.Count > 300)
                LogEntries.RemoveAt(LogEntries.Count - 1);
        });
    }

    // --- GitHub Releases Self-Update ---
    private async Task CheckForUpdatesAsync(bool silentIfUpToDate)
    {
        if (IsCheckingForUpdates || IsDownloadingUpdate)
            return;

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            IsCheckingForUpdates = true;
            if (!silentIfUpToDate)
                UpdateStatusText = "Checking GitHub Releases...";
        });

        try
        {
            var current = GitHubUpdateService.GetCurrentVersion();
            var release = await _updateService.CheckForUpdateAsync(_settings.UpdateRepo, current);

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (release is not null)
                {
                    _pendingUpdate = release;
                    string sizePart = release.AssetSizeBytes > 0
                        ? $" ({release.AssetSizeBytes / (1024.0 * 1024.0):0.0} MB)"
                        : string.Empty;
                    AvailableUpdateText = $"SwiftBeam v{release.Version} is available{sizePart}";
                    UpdateStatusText = $"Update v{release.Version} ready ({release.AssetName})";
                    HasAvailableUpdate = true;
                    InstallUpdateCommand.RaiseCanExecuteChanged();
                    AppendLog($"Update available: v{release.Version} ({release.DownloadUrl})");
                }
                else if (!silentIfUpToDate)
                {
                    UpdateStatusText = $"You are up to date ({AppVersionText}).";
                }
            });
        }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!silentIfUpToDate)
                {
                    UpdateStatusText = $"Update check failed: {ex.Message}";
                    AppendLog($"Update check error: {ex.Message}");
                }
            });
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() => IsCheckingForUpdates = false);
        }
    }

    private async Task InstallUpdateAsync()
    {
        var release = _pendingUpdate;
        if (release is null || IsDownloadingUpdate)
            return;

        try
        {
            IsDownloadingUpdate = true;
            UpdateDownloadProgress = 0;
            UpdateStatusText = $"Downloading v{release.Version}...";

            var progress = new Progress<double>(pct =>
                Dispatcher.UIThread.Post(() => UpdateDownloadProgress = pct));

            string downloadedPath = await _updateService.DownloadUpdateAsync(release, progress);
            UpdateStatusText = "Verified SHA-256 — launching updater & restarting...";
            AppendLog($"Downloaded update v{release.Version} to {downloadedPath}");

            GitHubUpdateService.LaunchUpdateAndExit(
                downloadedPath,
                () => Dispatcher.UIThread.Post(() => RequestAppShutdown?.Invoke()));
        }
        catch (Exception ex)
        {
            IsDownloadingUpdate = false;
            ConnectionError = $"Update failed: {ex.Message}";
            UpdateStatusText = $"Update failed: {ex.Message}";
            AppendLog($"Update failed: {ex.Message}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        SavePendingQueueSafe();
        try { _toastCts?.Cancel(); _toastCts?.Dispose(); _toastCts = null; } catch { }
        try { _webPortalQrBitmap?.Dispose(); _webPortalQrBitmap = null; } catch { }
        _sleepInhibitor.Dispose();
        await _autoSyncManager.DisposeAsync();
        await _transferManager.DisposeAsync();
        await _browseClient.DisposeAsync();
        await _discovery.DisposeAsync();
        await _webPortal.DisposeAsync();
        await _installerServer.DisposeAsync();
        await _server.DisposeAsync();
    }
}
