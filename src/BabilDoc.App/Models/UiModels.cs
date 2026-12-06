namespace BabilDoc.App.Models;

using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Media.Imaging;
using BabilDoc.App.Services;
using BabilDoc.Core.Contracts;
using BabilDoc.Core.Project;
using BabilDoc.Core.Services;
using BabilDoc.Infrastructure.Downloader;

public sealed class DocumentQueueItem : INotifyPropertyChanged
{
    private string _status = "Bekliyor";
    private double _progress;
    private string _outputPath = string.Empty;

    public required string SourcePath { get; init; }
    public string FileName => Path.GetFileName(SourcePath);
    public string Extension => Path.GetExtension(SourcePath).ToUpperInvariant();

    public string Status
    {
        get => _status;
        set { _status = value; OnPropertyChanged(); }
    }

    public double Progress
    {
        get => _progress;
        set { _progress = value; OnPropertyChanged(); }
    }

    public string OutputPath
    {
        get => _outputPath;
        set { _outputPath = value; OnPropertyChanged(); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class ComponentDownloadRow : INotifyPropertyChanged
{
    private string _statusText = "Eksik";
    private double _progressPercent;
    private string _speedText = "-";
    private string _etaText = "-";
    private bool _isDownloading;

    public required RuntimeComponentManifest Manifest { get; init; }

    public string Key => Manifest.ComponentKey;
    public string Title => Manifest.Title;
    public string Category => Manifest.Category;
    public string Description => UiLocalizationService.Current.T(Manifest.Description);
    public string InstallButtonLabel => UiLocalizationService.Current.T("İndir / Kur");
    public string SourceUrl => Manifest.DownloadUrl;
    public string LocalPath => Manifest.GetFullPath();
    public bool IsInstalledFlag => Manifest.IsInstalled();
    public string SizeLabel => Manifest.SizeBytes >= 1024L * 1024 * 1024
        ? $"{Manifest.SizeBytes / (1024.0 * 1024 * 1024):F2} GB"
        : $"{Manifest.SizeBytes / (1024.0 * 1024):F0} MB";

    public string StatusText
    {
        get => _statusText;
        set { _statusText = value; OnPropertyChanged(); }
    }

    public double ProgressPercent
    {
        get => _progressPercent;
        set { _progressPercent = value; OnPropertyChanged(); }
    }

    public string SpeedText
    {
        get => _speedText;
        set { _speedText = value; OnPropertyChanged(); }
    }

    public string EtaText
    {
        get => _etaText;
        set { _etaText = value; OnPropertyChanged(); }
    }

    public bool IsDownloading
    {
        get => _isDownloading;
        set { _isDownloading = value; OnPropertyChanged(); }
    }

    public void RefreshStatus()
    {
        if (!IsDownloading)
        {
            bool installed = Manifest.IsInstalled();
            string rawStatus = installed ? "Kurulu" : (Manifest.IsOptional ? "Eksik (Opsiyonel)" : "Eksik (Gerekli)");
            StatusText = UiLocalizationService.Current.T(rawStatus);
            ProgressPercent = installed ? 100 : 0;
        }
        OnPropertyChanged(nameof(Description));
        OnPropertyChanged(nameof(InstallButtonLabel));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class PageThumbnailItem : INotifyPropertyChanged
{
    private BitmapSource? _thumbnail;
    private string _badgeText = string.Empty;

    public int PageIndex { get; init; }
    public string PageLabel => $"{UiLocalizationService.Current.T("Sayfa")} {PageIndex + 1}";

    public BitmapSource? Thumbnail
    {
        get => _thumbnail;
        set { _thumbnail = value; OnPropertyChanged(); }
    }

    public string BadgeText
    {
        get => _badgeText;
        set { _badgeText = value; OnPropertyChanged(); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class PageElementItem
{
    public string KindLabel { get; init; } = "Metin";
    public string PreviewText { get; init; } = string.Empty;
    public EditableTextBlock? TextBlock { get; init; }
    public EditableImageElement? ImageElement { get; init; }
}

public sealed class AssetGalleryCard
{
    public required EditableImageElement Asset { get; init; }
    public BitmapSource? PreviewImage { get; init; }
    public string Title => Asset.Category == AssetCategory.IconOrLogo
        ? UiLocalizationService.Current.T("Simge / Logo")
        : UiLocalizationService.Current.T("Gömülü Görsel");
    public string ExportPngLabel => UiLocalizationService.Current.T("PNG Çıkart");
    public string Dimensions => $"{Asset.PixelWidth} x {Asset.PixelHeight} px";
    public string PagesLabel => Asset.PageOccurrences.Count > 1
        ? $"{Asset.PageOccurrences.Count} {UiLocalizationService.Current.T("Sayfa")}"
        : $"{UiLocalizationService.Current.T("Sayfa")} {Asset.PageIndex + 1}";
    public string ShortHash => Asset.Sha256Hash.Length >= 10 ? Asset.Sha256Hash[..10] : Asset.Sha256Hash;
}

public sealed class OpenDocumentTab : INotifyPropertyChanged
{
    private bool _isActive;
    private int _pageCount;

    public string TabId { get; } = Guid.NewGuid().ToString("N")[..8];
    public required BabilDocumentProject Project { get; init; }
    public required UndoRedoManager UndoRedo { get; init; }
    public string? BdocPath { get; set; }
    public int LastPageIndex { get; set; }
    public float LastZoom { get; set; } = 1.0f;

    public string Title => Project.Title;
    public string PageCountBadge => Project.IsSubtitleProject
        ? Project.SourceExtension.TrimStart('.').ToUpperInvariant()
        : $"{_pageCount}s";

    public int PageCount
    {
        get => _pageCount;
        set { _pageCount = value; OnPropertyChanged(); OnPropertyChanged(nameof(PageCountBadge)); }
    }

    public bool IsActive
    {
        get => _isActive;
        set { _isActive = value; OnPropertyChanged(); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class SnapshotDisplayItem
{
    public required DocumentSnapshot Snapshot { get; init; }
    public string Id => Snapshot.Id;
    public string Name => UiLocalizationService.Current.LocalizeDynamicText(Snapshot.Name);
    public string RestoreButtonLabel => UiLocalizationService.Current.T("Geri Dön");
    public string TimeLabel => Snapshot.CreatedAtUtc.ToLocalTime().ToString("HH:mm:ss");
    public bool IsInitial => Snapshot.Name.Contains("İlk An", StringComparison.OrdinalIgnoreCase) ||
                             Snapshot.Name.Contains("Ilk An", StringComparison.OrdinalIgnoreCase);
}

public sealed class RecentProjectCard
{
    public required RecentProjectEntry Entry { get; init; }
    public string BdocPath => Entry.BdocPath;
    public string Title => Entry.Title;
    public bool IsSubtitle
    {
        get
        {
            string ext = Path.GetExtension(Entry.Title ?? Entry.SourcePath ?? string.Empty).ToLowerInvariant();
            return ext is ".ass" or ".ssa" or ".srt" or ".vtt";
        }
    }
    public int CurrentPageDisplay => Math.Min(Math.Max(1, Entry.LastPageIndex + 1), Math.Max(1, Entry.TotalPages));
    public int TotalPages => Math.Max(1, Entry.TotalPages);
    public double ReadingProgressPercent => IsSubtitle
        ? (Entry.TotalBlocks > 0 ? Math.Clamp(Math.Round(Entry.TranslatedBlocks * 100.0 / Entry.TotalBlocks, 1), 0, 100) : 0)
        : Math.Clamp(Math.Round(CurrentPageDisplay * 100.0 / TotalPages, 1), 0, 100);
    public string PageProgressLabel => IsSubtitle
        ? $"{UiLocalizationService.Current.T("Altyazı")}: {Entry.TranslatedBlocks} / {Entry.TotalBlocks}  •  %{Math.Round(ReadingProgressPercent)}"
        : $"{UiLocalizationService.Current.T("Sayfa")}: {CurrentPageDisplay} / {TotalPages}  •  %{Math.Round(ReadingProgressPercent)}";
    public string TranslationBadge => Entry.TotalBlocks > 0
        ? $"{Entry.TranslatedBlocks} / {Entry.TotalBlocks} {UiLocalizationService.Current.T(IsSubtitle ? "satır çevrildi" : "paragraf çevrildi")}"
        : UiLocalizationService.Current.T("Henüz çevrilmedi");
    public string ResumeReadingLabel => UiLocalizationService.Current.T(IsSubtitle ? "Altyazıya Devam Et" : "Okumaya Devam Et");
    public string OpenProjectLabel => UiLocalizationService.Current.T("Projeyi Aç");
    public string LastOpenedLabel => DateTime.TryParse(Entry.LastOpenedUtc, out var dt)
        ? dt.ToLocalTime().ToString("dd.MM.yyyy HH:mm")
        : string.Empty;
}

public sealed class SubtitleCueRow : INotifyPropertyChanged
{
    public required EditableTextBlock Block { get; init; }

    public int Index => Block.SubtitleCueIndex;
    public string Timing => $"{Block.SubtitleStartTime} → {Block.SubtitleEndTime}";
    public string StyleLabel => string.IsNullOrWhiteSpace(Block.SubtitleStyle) ? "Default" : Block.SubtitleStyle;
    public string ActorLabel => Block.SubtitleActor;
    public string OriginalSingleLine => (Block.OriginalText ?? string.Empty).Replace("\r\n", " ↵ ").Replace("\n", " ↵ ");
    public string TranslatedSingleLine => IsTranslated
        ? (Block.TranslatedText ?? string.Empty).Replace("\r\n", " ↵ ").Replace("\n", " ↵ ")
        : string.Empty;
    public bool IsTranslated => Block.IsTranslated && !Block.ShowOriginalInstead && !string.IsNullOrWhiteSpace(Block.TranslatedText);
    public string StatusBadge => IsTranslated ? "✓" : "○";
    public bool HasProtectedTags => !string.IsNullOrEmpty(Block.SubtitleRawText) &&
                                    (Block.SubtitleRawText.Contains('{') || Block.SubtitleRawText.Contains('<') || Block.SubtitleRawText.Contains(@"\N", StringComparison.Ordinal));

    public void Refresh()
    {
        OnPropertyChanged(nameof(TranslatedSingleLine));
        OnPropertyChanged(nameof(IsTranslated));
        OnPropertyChanged(nameof(StatusBadge));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

