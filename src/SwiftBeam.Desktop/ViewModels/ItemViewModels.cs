using Avalonia.Media;
using SwiftBeam.Core.Client;
using SwiftBeam.Core.Discovery;
using SwiftBeam.Core.Protocol;
using SwiftBeam.Core.Settings;
using SwiftBeam.Core.Sync;

namespace SwiftBeam.Desktop.ViewModels;

public sealed record PathBreadcrumbSegment(string Label, string FullPath, bool IsLast);

public static class FileIcons
{
    // Material-style crisp 24x24 vector icon paths (zero font dependencies across Windows & Linux)
    public static readonly Geometry Folder = Geometry.Parse(
        "M10,4H4C2.89,4 2,4.89 2,6V18A2,2 0 0,0 4,20H20A2,2 0 0,0 22,18V8C22,6.89 21.1,6 20,6H12L10,4Z");

    public static readonly Geometry Drive = Geometry.Parse(
        "M6,2H18A2,2 0 0,1 20,4V20A2,2 0 0,1 18,22H6A2,2 0 0,1 4,20V4A2,2 0 0,1 6,2M6,4V16H18V4H6M6,18V20H18V18H6M8,19A1,1 0 0,1 9,18A1,1 0 0,1 10,19A1,1 0 0,1 9,20A1,1 0 0,1 8,19Z");

    public static readonly Geometry Document = Geometry.Parse(
        "M14,2H6A2,2 0 0,0 4,4V20A2,2 0 0,0 6,22H18A2,2 0 0,0 20,20V8L14,2M18,20H6V4H13V9H18V20M8,12H16V14H8V12M8,16H14V18H8V16Z");

    public static readonly Geometry GenericFile = Geometry.Parse(
        "M14,2H6A2,2 0 0,0 4,4V20A2,2 0 0,0 6,22H18A2,2 0 0,0 20,20V8L14,2M18,20H6V4H13V9H18V20Z");

    public static readonly Geometry Image = Geometry.Parse(
        "M19,19H5V5H19M19,3H5A2,2 0 0,0 3,5V19A2,2 0 0,0 5,21H19A2,2 0 0,0 21,19V5A2,2 0 0,0 19,3M13.96,12.29L11.21,15.83L9.25,13.47L6.5,17H17.5L13.96,12.29Z");

    public static readonly Geometry Video = Geometry.Parse(
        "M18,4L20,8H17L15,4H13L15,8H12L10,4H8L10,8H7L5,4H4A2,2 0 0,0 2,6V18A2,2 0 0,0 4,20H20A2,2 0 0,0 22,18V4H18Z");

    public static readonly Geometry Audio = Geometry.Parse(
        "M12,3V13.55C11.41,13.21 10.73,13 10,13A4,4 0 0,0 6,17A4,4 0 0,0 10,21A4,4 0 0,0 14,17V7H18V3H12Z");

    public static readonly Geometry Archive = Geometry.Parse(
        "M20,6H12L10,4H4A2,2 0 0,0 2,6V18A2,2 0 0,0 4,20H20A2,2 0 0,0 22,18V8A2,2 0 0,0 20,6M14,10H12V12H14V14H12V16H10V14H12V12H10V10H12V8H14V10Z");

    public static readonly Geometry Executable = Geometry.Parse(
        "M20,19V7H4V19H20M20,3A2,2 0 0,1 22,5V19A2,2 0 0,1 20,21H4A2,2 0 0,1 2,19V5C2,3.89 2.9,3 4,3H20M13,17V15H18V17H13M9.58,13L5.57,9H8.4L11.7,12.3C12.09,12.69 12.09,13.33 11.7,13.72L8.42,17H5.59L9.58,13Z");

    public static readonly Geometry Code = Geometry.Parse(
        "M14.6,16.6L19.2,12L14.6,7.4L16,6L22,12L16,18L14.6,16.6M9.4,16.6L4.8,12L9.4,7.4L8,6L2,12L8,18L9.4,16.6Z");

    public static readonly IBrush BrushFolder = SolidColorBrush.Parse("#FBBF24");
    public static readonly IBrush BrushDrive = SolidColorBrush.Parse("#A78BFA");
    public static readonly IBrush BrushImage = SolidColorBrush.Parse("#34D399");
    public static readonly IBrush BrushVideo = SolidColorBrush.Parse("#C084FC");
    public static readonly IBrush BrushAudio = SolidColorBrush.Parse("#F472B6");
    public static readonly IBrush BrushArchive = SolidColorBrush.Parse("#FB923C");
    public static readonly IBrush BrushExec = SolidColorBrush.Parse("#60A5FA");
    public static readonly IBrush BrushCode = SolidColorBrush.Parse("#22D3EE");
    public static readonly IBrush BrushDoc = SolidColorBrush.Parse("#CBD5E1");
    public static readonly IBrush BrushGeneric = SolidColorBrush.Parse("#94A3B8");

    public static (Geometry Icon, IBrush Brush, string TypeLabel) Classify(RemoteEntry entry)
    {
        if (entry.IsDirectory)
        {
            string rel = entry.RelativePath;
            bool isDrive = rel == "/" ||
                           (rel.Length <= 3 && rel.Length >= 2 && rel[1] == ':');
            return isDrive
                ? (Drive, BrushDrive, "Drive")
                : (Folder, BrushFolder, "Folder");
        }

        string ext = Path.GetExtension(entry.Name).ToLowerInvariant();
        string cleanExt = ext.Length > 1 ? ext[1..].ToUpperInvariant() : "File";
        if (cleanExt.Length > 6) cleanExt = cleanExt[..6];

        return ext switch
        {
            ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp" or ".svg" or ".ico" or ".tif" or ".tiff" or ".heic"
                => (Image, BrushImage, cleanExt),

            ".mp4" or ".mkv" or ".avi" or ".mov" or ".wmv" or ".webm" or ".flv" or ".m4v"
                => (Video, BrushVideo, cleanExt),

            ".mp3" or ".wav" or ".flac" or ".ogg" or ".m4a" or ".aac" or ".wma" or ".opus"
                => (Audio, BrushAudio, cleanExt),

            ".zip" or ".7z" or ".rar" or ".tar" or ".gz" or ".tgz" or ".bz2" or ".xz" or ".iso" or ".img" or ".nsp" or ".xci" or ".nca"
                => (Archive, BrushArchive, cleanExt),

            ".exe" or ".msi" or ".bat" or ".cmd" or ".ps1" or ".sh" or ".appimage" or ".deb" or ".rpm" or ".dll" or ".so" or ".bin"
                => (Executable, BrushExec, cleanExt),

            ".cs" or ".py" or ".js" or ".ts" or ".jsx" or ".tsx" or ".json" or ".xml" or ".yaml" or ".yml" or ".toml"
                or ".html" or ".css" or ".scss" or ".c" or ".cpp" or ".h" or ".hpp" or ".rs" or ".go" or ".java" or ".kt" or ".sql" or ".axaml" or ".xaml"
                => (Code, BrushCode, cleanExt),

            ".pdf" or ".doc" or ".docx" or ".txt" or ".md" or ".rtf" or ".csv" or ".xls" or ".xlsx" or ".ppt" or ".pptx" or ".log" or ".ini" or ".cfg"
                => (Document, BrushDoc, cleanExt),

            _ => (GenericFile, BrushGeneric, cleanExt)
        };
    }
}

public sealed class PeerItemViewModel : ObservableObject
{
    private static readonly IBrush BrushSaved = SolidColorBrush.Parse("#FBBF24");
    private static readonly IBrush BrushPin = SolidColorBrush.Parse("#94A3B8");
    private static readonly IBrush BrushOpen = SolidColorBrush.Parse("#34D399");
    private static readonly IBrush BrushLanBadgeBg = SolidColorBrush.Parse("#064E3B");
    private static readonly IBrush BrushLanBadgeFg = SolidColorBrush.Parse("#34D399");
    private static readonly IBrush BrushTailscaleBadgeBg = SolidColorBrush.Parse("#0C4A6E");
    private static readonly IBrush BrushTailscaleBadgeFg = SolidColorBrush.Parse("#38BDF8");

    private bool _isSaved;

    public PeerInfo Model { get; }
    public string ServerId => Model.ServerId;
    public string DeviceName => Model.DeviceName;
    public string OsPlatform => Model.OsPlatform;
    public string PrimaryEndpointLabel => Model.BestEndpoint?.DisplayLabel ?? "Unknown";
    public string LinkBadge => IsTailscaleBest && !string.IsNullOrWhiteSpace(Model.TailscaleRouteLabel) && Model.TailscaleRouteLabel != "Tailscale"
        ? $"Tailscale • {Model.TailscaleRouteLabel}"
        : (Model.BestEndpoint?.LinkBadge ?? "LAN");
    public bool IsTailscaleBest => Model.IsTailscaleBest;
    public IBrush LinkBadgeBg => IsTailscaleBest ? BrushTailscaleBadgeBg : BrushLanBadgeBg;
    public IBrush LinkBadgeFg => IsTailscaleBest ? BrushTailscaleBadgeFg : BrushLanBadgeFg;
    public bool IsDirectCable => Model.HasDirectCable;
    public bool RequiresPin => Model.RequiresPin;
    public string PinBadge => Model.RequiresPin ? "PIN" : "Open";

    public bool IsSaved
    {
        get => _isSaved;
        set
        {
            if (SetProperty(ref _isSaved, value))
            {
                OnPropertyChanged(nameof(StatusBadge));
                OnPropertyChanged(nameof(StatusBadgeBrush));
            }
        }
    }

    public string StatusBadge => IsSaved ? "★ Saved" : (RequiresPin ? "PIN" : "Open");
    public IBrush StatusBadgeBrush => IsSaved ? BrushSaved : (RequiresPin ? BrushPin : BrushOpen);

    public string SecondaryLinksText
    {
        get
        {
            var eps = Model.OrderedEndpoints;
            if (eps.Count <= 1) return string.Empty;
            return "+ " + string.Join(", ", eps.Skip(1).Select(e => e.LinkBadge));
        }
    }

    public IReadOnlyList<PeerEndpoint> Endpoints => Model.OrderedEndpoints;

    public PeerItemViewModel(PeerInfo model)
    {
        Model = model;
    }
}

public sealed class RemoteEntryViewModel : ObservableObject
{
    private bool _isSelected;

    public RemoteEntry Entry { get; }
    public string Name => Entry.Name;
    public string RelativePath => Entry.RelativePath;
    public bool IsDirectory => Entry.IsDirectory;
    public Geometry IconData { get; }
    public IBrush IconBrush { get; }
    public string TypeLabel { get; }
    public string SizeText => Entry.IsDirectory
        ? (Entry.Size > 0 ? TransferManager.FormatBytes(Entry.Size) : string.Empty)
        : TransferManager.FormatBytes(Entry.Size);
    public string ModifiedText => Entry.IsDirectory && Entry.Size > 0
        ? string.Empty
        : Entry.LastModifiedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    public bool IsHidden => Entry.IsHidden;
    public double EntryOpacity => IsHidden ? 0.62 : 1.0;

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    public RemoteEntryViewModel(RemoteEntry entry)
    {
        Entry = entry;
        var (icon, brush, label) = FileIcons.Classify(entry);
        IconData = icon;
        IconBrush = brush;
        TypeLabel = label;
    }
}

public sealed class TransferItemViewModel : ObservableObject
{
    private double _progressPercent;
    private string _progressText = "0.0%";
    private string _statusText = "Queued";
    private string _statusShortText = "Queued";
    private string _sizeProgressText = string.Empty;
    private string _compactSizeText = string.Empty;
    private string _speedText = string.Empty;
    private string _speedDisplayText = "0 B/s";
    private string _etaText = "∞";
    private string _streamsText = string.Empty;
    private string _toolTipText = string.Empty;
    private bool _canPause;
    private bool _canResume;
    private bool _canCancel;
    private bool _canMoveToTop;
    private bool _canOpenFolder;
    private IBrush _statusBrush = Brushes.LightSlateGray;
    private IBrush _progressBarBrush = Brushes.MediumPurple;
    private IBrush _speedBrush = Brushes.SlateGray;
    private IBrush _nameBrush = Brushes.WhiteSmoke;
    private FontWeight _nameWeight = FontWeight.Normal;

    private static readonly IBrush BrushBlue = SolidColorBrush.Parse("#A78BFA");
    private static readonly IBrush BrushVioletFill = SolidColorBrush.Parse("#7C3AED");
    private static readonly IBrush BrushPurple = SolidColorBrush.Parse("#E879F9");
    private static readonly IBrush BrushAmber = SolidColorBrush.Parse("#F59E0B");
    private static readonly IBrush BrushSlate = SolidColorBrush.Parse("#94A3B8");
    private static readonly IBrush BrushGreen = SolidColorBrush.Parse("#10B981");
    private static readonly IBrush BrushGreenDark = SolidColorBrush.Parse("#059669");
    private static readonly IBrush BrushMint = SolidColorBrush.Parse("#34D399");
    private static readonly IBrush BrushRed = SolidColorBrush.Parse("#F87171");
    private static readonly IBrush BrushRedFill = SolidColorBrush.Parse("#DC2626");
    private static readonly IBrush BrushMuted = SolidColorBrush.Parse("#64748B");
    private static readonly IBrush BrushLight = SolidColorBrush.Parse("#CBD5E1");
    private static readonly IBrush BrushBright = SolidColorBrush.Parse("#F1F5F9");

    public TransferItem Model { get; }
    public string FileName => Model.FileName;
    public string RelativePath => Model.RemoteRelativePath;
    public string DirectionBadge => Model.Direction == TransferDirection.Push ? "↑ SEND" : "↓ PULL";
    public string DirectionShort => Model.Direction == TransferDirection.Push ? "↑ UP" : "↓ DN";
    public IBrush DirectionBrush => Model.Direction == TransferDirection.Push ? BrushMint : BrushBlue;

    public double ProgressPercent
    {
        get => _progressPercent;
        private set => SetProperty(ref _progressPercent, value);
    }

    public string ProgressText
    {
        get => _progressText;
        private set => SetProperty(ref _progressText, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public string StatusShortText
    {
        get => _statusShortText;
        private set => SetProperty(ref _statusShortText, value);
    }

    public string SizeProgressText
    {
        get => _sizeProgressText;
        private set => SetProperty(ref _sizeProgressText, value);
    }

    public string CompactSizeText
    {
        get => _compactSizeText;
        private set => SetProperty(ref _compactSizeText, value);
    }

    public string SpeedText
    {
        get => _speedText;
        private set => SetProperty(ref _speedText, value);
    }

    public string SpeedDisplayText
    {
        get => _speedDisplayText;
        private set => SetProperty(ref _speedDisplayText, value);
    }

    public string EtaText
    {
        get => _etaText;
        private set => SetProperty(ref _etaText, value);
    }

    public string StreamsText
    {
        get => _streamsText;
        private set => SetProperty(ref _streamsText, value);
    }

    public string ToolTipText
    {
        get => _toolTipText;
        private set => SetProperty(ref _toolTipText, value);
    }

    public bool CanPause
    {
        get => _canPause;
        private set => SetProperty(ref _canPause, value);
    }

    public bool CanResume
    {
        get => _canResume;
        private set => SetProperty(ref _canResume, value);
    }

    public bool CanCancel
    {
        get => _canCancel;
        private set => SetProperty(ref _canCancel, value);
    }

    public bool CanMoveToTop
    {
        get => _canMoveToTop;
        private set => SetProperty(ref _canMoveToTop, value);
    }

    public bool CanOpenFolder
    {
        get => _canOpenFolder;
        private set => SetProperty(ref _canOpenFolder, value);
    }

    public IBrush StatusBrush
    {
        get => _statusBrush;
        private set => SetProperty(ref _statusBrush, value);
    }

    public IBrush ProgressBarBrush
    {
        get => _progressBarBrush;
        private set => SetProperty(ref _progressBarBrush, value);
    }

    public IBrush SpeedBrush
    {
        get => _speedBrush;
        private set => SetProperty(ref _speedBrush, value);
    }

    public IBrush NameBrush
    {
        get => _nameBrush;
        private set => SetProperty(ref _nameBrush, value);
    }

    public FontWeight NameWeight
    {
        get => _nameWeight;
        private set => SetProperty(ref _nameWeight, value);
    }

    public RelayCommand PauseCommand { get; }
    public RelayCommand ResumeCommand { get; }
    public RelayCommand CancelCommand { get; }
    public RelayCommand MoveToTopCommand { get; }

    public TransferItemViewModel(TransferItem model, TransferManager manager)
    {
        Model = model;
        PauseCommand = new RelayCommand(() => manager.PauseItem(model));
        ResumeCommand = new RelayCommand(() => manager.ResumeItem(model));
        CancelCommand = new RelayCommand(() => manager.CancelItem(model, deletePartialFiles: true));
        MoveToTopCommand = new RelayCommand(() => manager.MoveToTop(model));
        Refresh();
    }

    public void Refresh()
    {
        double pct = Math.Clamp(Model.ProgressPercent, 0.0, 100.0);
        ProgressPercent = pct;
        ProgressText = pct >= 99.95 && Model.Status is TransferStatus.Completed or TransferStatus.Skipped
            ? "100%"
            : $"{pct:0.0}%";

        SizeProgressText = $"{TransferManager.FormatBytes(Model.BytesTransferred)} / {TransferManager.FormatBytes(Model.TotalBytes)}";
        CompactSizeText = TransferManager.FormatBytes(Model.TotalBytes);

        StatusText = string.IsNullOrWhiteSpace(Model.StatusDetail)
            ? Model.Status.ToString()
            : $"{Model.Status}: {Model.StatusDetail}";

        StreamsText = Model.ActiveStreams > 0
            ? $"{Model.ActiveStreams}x"
            : string.Empty;

        StatusShortText = Model.Status switch
        {
            TransferStatus.Transferring when Model.Direction == TransferDirection.Push && Model.ActiveStreams > 0
                => $"Uploading ({Model.ActiveStreams}x)",
            TransferStatus.Transferring when Model.Direction == TransferDirection.Push
                => "Uploading",
            TransferStatus.Transferring when Model.ActiveStreams > 0
                => $"Downloading ({Model.ActiveStreams}x)",
            TransferStatus.Transferring
                => "Downloading",
            TransferStatus.Verifying => "Verifying...",
            TransferStatus.Reconnecting => "Reconnecting",
            TransferStatus.Completed => "Done",
            TransferStatus.Skipped => "Skipped",
            TransferStatus.Paused => "Paused",
            TransferStatus.Failed => string.IsNullOrWhiteSpace(Model.StatusDetail) ? "Failed" : $"Failed: {Model.StatusDetail}",
            TransferStatus.Cancelled => "Cancelled",
            _ => "Queued"
        };

        bool isActiveSpeed = Model.Status == TransferStatus.Transferring && Model.CurrentSpeedBytesPerSec > 0;
        SpeedText = isActiveSpeed
            ? $"{TransferManager.FormatBytes((long)Model.CurrentSpeedBytesPerSec)}/s"
            : string.Empty;
        SpeedDisplayText = isActiveSpeed ? SpeedText : (Model.Status is TransferStatus.Completed or TransferStatus.Skipped ? string.Empty : "0 B/s");
        SpeedBrush = isActiveSpeed ? BrushMint : BrushMuted;

        if (isActiveSpeed && Model.TotalBytes > Model.BytesTransferred)
        {
            double secs = (Model.TotalBytes - Model.BytesTransferred) / Model.CurrentSpeedBytesPerSec;
            EtaText = FormatEta(secs);
        }
        else if (Model.Status is TransferStatus.Completed or TransferStatus.Skipped)
        {
            EtaText = string.Empty;
        }
        else
        {
            EtaText = "∞";
        }

        CanPause = Model.Status is TransferStatus.Queued or TransferStatus.Transferring or TransferStatus.Reconnecting;
        CanResume = Model.Status is TransferStatus.Paused or TransferStatus.Failed;
        CanCancel = Model.Status is not (TransferStatus.Completed or TransferStatus.Skipped or TransferStatus.Cancelled);
        CanMoveToTop = Model.Status is TransferStatus.Queued or TransferStatus.Paused;
        CanOpenFolder = Model.Direction == TransferDirection.Pull && Model.Status is TransferStatus.Completed or TransferStatus.Skipped;

        StatusBrush = Model.Status switch
        {
            TransferStatus.Transferring when Model.Direction == TransferDirection.Push => BrushMint,
            TransferStatus.Transferring => BrushBlue,
            TransferStatus.Verifying => BrushPurple,
            TransferStatus.Reconnecting => BrushAmber,
            TransferStatus.Paused => BrushSlate,
            TransferStatus.Completed => BrushGreen,
            TransferStatus.Skipped => BrushMint,
            TransferStatus.Failed => BrushRed,
            TransferStatus.Cancelled => BrushMuted,
            _ => BrushSlate
        };

        ProgressBarBrush = Model.Status switch
        {
            TransferStatus.Completed or TransferStatus.Skipped => BrushGreen,
            TransferStatus.Failed => BrushRedFill,
            TransferStatus.Reconnecting => BrushAmber,
            TransferStatus.Verifying => BrushPurple,
            TransferStatus.Transferring when Model.Direction == TransferDirection.Push => BrushGreenDark,
            TransferStatus.Transferring => BrushVioletFill,
            _ => Model.Direction == TransferDirection.Push ? BrushGreenDark : BrushVioletFill
        };

        NameBrush = Model.Status switch
        {
            TransferStatus.Transferring => BrushBright,
            TransferStatus.Completed or TransferStatus.Skipped => BrushMint,
            TransferStatus.Failed => BrushRed,
            TransferStatus.Cancelled => BrushMuted,
            _ => BrushLight
        };

        NameWeight = Model.Status is TransferStatus.Transferring or TransferStatus.Verifying
            ? FontWeight.SemiBold
            : FontWeight.Normal;

        ToolTipText = string.IsNullOrWhiteSpace(RelativePath)
            ? $"{FileName}\n{SizeProgressText} • {StatusText}"
            : $"{FileName}\n{RelativePath}\n{SizeProgressText} • {StatusText}";
    }

    private static string FormatEta(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0)
            return "∞";
        if (seconds < 60)
            return $"{Math.Max(1, (int)Math.Ceiling(seconds))}s";
        if (seconds < 3600)
        {
            int mins = (int)(seconds / 60);
            int remSecs = (int)(seconds % 60);
            return remSecs > 0 ? $"{mins}m {remSecs}s" : $"{mins}m";
        }
        int hrs = (int)(seconds / 3600);
        int remMins = (int)((seconds % 3600) / 60);
        return $"{hrs}h {remMins}m";
    }
}

public sealed class TransferHistoryItemViewModel
{
    public TransferHistoryEntry Model { get; }
    public string DirectionBadge => Model.Direction == TransferDirection.Push ? "SEND ↑" : "PULL ↓";
    public IBrush DirectionBrush { get; }
    public string FileName => Model.FileName;
    public string PeerName => string.IsNullOrWhiteSpace(Model.PeerName) ? "Direct Peer" : Model.PeerName;
    public string SizeText => TransferManager.FormatBytes(Model.TotalBytes);
    public string AvgSpeedText => Model.AverageBytesPerSec > 1024
        ? $"{TransferManager.FormatBytes((long)Model.AverageBytesPerSec)}/s"
        : string.Empty;
    public string TimestampText => Model.CompletedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
    public string StatusText => Model.FinalStatus.ToString();
    public IBrush StatusBrush { get; }
    public bool CanOpenFolder => !string.IsNullOrWhiteSpace(Model.LocalPath);

    public TransferHistoryItemViewModel(TransferHistoryEntry model)
    {
        Model = model;
        DirectionBrush = model.Direction == TransferDirection.Push
            ? SolidColorBrush.Parse("#34D399")
            : SolidColorBrush.Parse("#A78BFA");
        StatusBrush = model.FinalStatus switch
        {
            TransferStatus.Completed or TransferStatus.Skipped => SolidColorBrush.Parse("#10B981"),
            TransferStatus.Failed => SolidColorBrush.Parse("#EF4444"),
            _ => SolidColorBrush.Parse("#94A3B8")
        };
    }
}

public sealed class AutoSyncPairItemViewModel : ObservableObject
{
    private AutoSyncPairStatus _status;

    public AutoSyncPairConfig Config { get; }
    public string Id => Config.Id;
    public string Name => string.IsNullOrWhiteSpace(Config.Name) ? Config.LocalPath : Config.Name;
    public bool IsEnabled => Config.Enabled;
    public string ToggleEnabledText => Config.Enabled ? "Pause" : "Resume";
    public string LocalPath => Config.LocalPath;

    public string ModeBadge => Config.Mode switch
    {
        AutoSyncMode.TwoWay => "TWO-WAY ⇄",
        AutoSyncMode.SendOnly => "SEND ONLY →",
        AutoSyncMode.ReceiveOnly => "← RECEIVE ONLY",
        _ => "SYNC"
    };

    public string DeletesBadge => !Config.SyncDeletes
        ? "Keep Deleted"
        : Config.UseSoftTrash ? "Deletes -> Soft Trash" : "Deletes Mirrored";

    public string RemoteSummary
    {
        get
        {
            string peer = string.IsNullOrWhiteSpace(Config.PeerDeviceName) ? $"{Config.PeerHost}:{Config.PeerPort}" : $"{Config.PeerDeviceName} ({Config.PeerHost})";
            string remote = string.IsNullOrWhiteSpace(Config.RemotePath) ? "<Shared Root>" : Config.RemotePath;
            return $"{peer}  •  {remote}";
        }
    }

    public string StatusText => _status.StatusText;
    public string CountersText => $"{_status.SentCount} sent • {_status.ReceivedCount} received • {_status.DeletedCount} deleted";
    public IBrush StatusBrush => _status.State switch
    {
        AutoSyncRunState.Watching => SolidColorBrush.Parse("#10B981"),
        AutoSyncRunState.Syncing => SolidColorBrush.Parse("#8B5CF6"),
        AutoSyncRunState.WaitingForPeer => SolidColorBrush.Parse("#F59E0B"),
        AutoSyncRunState.Error => SolidColorBrush.Parse("#EF4444"),
        _ => SolidColorBrush.Parse("#64748B")
    };

    public AutoSyncPairItemViewModel(AutoSyncPairConfig config, AutoSyncPairStatus? initialStatus = null)
    {
        Config = config;
        _status = initialStatus ?? new AutoSyncPairStatus(
            config.Id,
            config.Enabled ? AutoSyncRunState.Idle : AutoSyncRunState.Paused,
            config.Enabled ? "Starting..." : "Paused",
            0, 0, 0, 0, null, null);
    }

    public void UpdateStatus(AutoSyncPairStatus status)
    {
        _status = status;
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(CountersText));
        OnPropertyChanged(nameof(StatusBrush));
    }

    public void RefreshConfig()
    {
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(IsEnabled));
        OnPropertyChanged(nameof(ToggleEnabledText));
        OnPropertyChanged(nameof(LocalPath));
        OnPropertyChanged(nameof(ModeBadge));
        OnPropertyChanged(nameof(DeletesBadge));
        OnPropertyChanged(nameof(RemoteSummary));
    }
}
