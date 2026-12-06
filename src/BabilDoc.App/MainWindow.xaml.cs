namespace BabilDoc.App;

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BabilDoc.App.Controls;
using BabilDoc.App.Models;
using BabilDoc.App.Services;
using BabilDoc.App.Themes;
using BabilDoc.Core.Contracts;
using BabilDoc.Core.Models;
using BabilDoc.Core.Project;
using BabilDoc.Core.Services;
using BabilDoc.Documents;
using BabilDoc.Documents.Export;
using BabilDoc.Documents.Pdf;
using BabilDoc.Documents.Processors;
using BabilDoc.Documents.Subtitles;
using BabilDoc.Infrastructure.Downloader;
using BabilDoc.Infrastructure.Translation;
using BabilDoc.Vision.Inpaint;
using Microsoft.Win32;
using SkiaSharp;

public partial class MainWindow : Window
{
    private sealed record EngineOption(string Key, string DisplayName)
    {
        public override string ToString() => DisplayName;
    }

    private sealed record LanguageOption(string Code, string Display)
    {
        public override string ToString() => Display;
    }

    private sealed record BrowserOption(string Key, string Display)
    {
        public override string ToString() => Display;
    }

    private sealed record LayoutModeOption(string Key, string Display)
    {
        public override string ToString() => Display;
    }

    private static readonly string[] StudioFontFamilies =
    [
        "Times New Roman", "Georgia", "Segoe UI", "Calibri", "Arial", "Verdana", "Tahoma", "Cambria", "Consolas"
    ];

    private readonly SettingsService _settingsService = new();
    private readonly StudioSessionStore _sessionStore = new();
    private readonly GlossaryService _glossaryService = new();
    private readonly TranslationMemoryService _tmService = new();
    private readonly TranslationEngineManager _engineManager = new();
    private readonly DocumentProcessorRouter _documentRouter = new();
    private readonly ComponentInstaller _componentInstaller = new();
    private readonly UiLocalizationService _uiLocalization = new();

    private AppSettings _settings = new();
    private OpenDocumentTab? _activeTab;
    private BabilDocumentProject? _activeProject => _activeTab?.Project;
    private UndoRedoManager _undoRedo = new();

    private CancellationTokenSource? _batchCts;
    private bool _suppressInspectorEvents = true;
    private int _themeIndex;
    private string _activeComponentFilter = "all";
    private bool _isReadingMode;
    private bool _isClickTranslating;
    private CancellationTokenSource? _preTranslateCts;
    private readonly DispatcherTimer _leftOverlayHideTimer = new() { Interval = TimeSpan.FromMilliseconds(260) };
    private readonly DispatcherTimer _rightOverlayHideTimer = new() { Interval = TimeSpan.FromMilliseconds(320) };
    private readonly DispatcherTimer _preTranslateDebounceTimer = new() { Interval = TimeSpan.FromMilliseconds(340) };
    private int _pendingPreTranslatePageIndex = -1;
    private bool _convertUsingActiveProject;
    private string _lastConvertedFilePath = string.Empty;
    private CancellationTokenSource? _subtitleTranslateCts;
    private bool _suppressSubtitleEditorEvents;
    private readonly List<SubtitleCueRow> _allSubtitleCues = new();

    public ObservableCollection<OpenDocumentTab> OpenDocuments { get; } = new();
    public ObservableCollection<RecentProjectCard> RecentProjects { get; } = new();
    public ObservableCollection<DocumentQueueItem> QueueItems { get; } = new();
    public ObservableCollection<ComponentDownloadRow> ComponentRows { get; } = new();
    public ObservableCollection<ComponentDownloadRow> FilteredComponentRows { get; } = new();
    public ObservableCollection<GlossaryEntry> GlossaryItems { get; } = new();
    public ObservableCollection<PageThumbnailItem> PageThumbnails { get; } = new();
    public ObservableCollection<PageElementItem> CurrentPageElements { get; } = new();
    public ObservableCollection<AssetGalleryCard> ExtractedAssets { get; } = new();
    public ObservableCollection<SnapshotDisplayItem> ProjectSnapshots { get; } = new();
    public ObservableCollection<SubtitleCueRow> FilteredSubtitleCues { get; } = new();

    public MainWindow()
    {
        InitializeComponent();
        SourceInitialized += MainWindow_SourceInitialized;
        DataContext = this;
        WireCanvasEvents();
        InitializeStudio();
    }

    private void WireCanvasEvents()
    {
        DocCanvas.BlockSelected += OnCanvasBlockSelected;
        DocCanvas.ImageSelected += OnCanvasImageSelected;
        DocCanvas.BlockMoved += OnCanvasBlockMoved;
        DocCanvas.MarqueeInpaintCompleted += OnCanvasMarqueeInpaint;
        DocCanvas.CurrentPageChanged += OnCanvasCurrentPageChanged;
        DocCanvas.BlockClickedInReadingMode += OnCanvasBlockClickedInReadingMode;
        DocCanvas.ZoomChanged += zoom =>
        {
            ZoomPercentText.Text = $"{Math.Round(zoom * 100)}%";
            if (_activeTab != null) _activeTab.LastZoom = zoom;
        };

        _leftOverlayHideTimer.Tick += (_, _) =>
        {
            _leftOverlayHideTimer.Stop();
            if (_isReadingMode && !LeftPanelBorder.IsMouseOver && !LeftEdgeHoverSensor.IsMouseOver)
            {
                LeftPanelBorder.Visibility = Visibility.Collapsed;
            }
        };

        _rightOverlayHideTimer.Tick += (_, _) =>
        {
            _rightOverlayHideTimer.Stop();
            if (_isReadingMode && !RightPanelBorder.IsMouseOver && !RightEdgeHoverSensor.IsMouseOver && !HasOpenComboBox(RightPanelBorder))
            {
                RightPanelBorder.Visibility = Visibility.Collapsed;
            }
        };

        _preTranslateDebounceTimer.Tick += (_, _) =>
        {
            _preTranslateDebounceTimer.Stop();
            if (_isReadingMode && _pendingPreTranslatePageIndex >= 0)
            {
                _ = PreTranslateReadingPagesAsync(_pendingPreTranslatePageIndex);
            }
        };
    }

    private void InitializeStudio()
    {
        _settings = _settingsService.Load();
        var session = _sessionStore.LoadSession();
        BabilThemeManager.ApplyPreset(session.ThemePreset);

        var engines = TranslationEngineManager.SupportedEngines
            .Select(e => new EngineOption(e.Key, e.DisplayName))
            .ToList();
        PrimaryEngineCombo.ItemsSource = engines;
        EditorEngineCombo.ItemsSource = engines;
        Stage1EngineCombo.ItemsSource = engines;
        Stage2EngineCombo.ItemsSource = engines;

        var srcLangs = new List<LanguageOption>
        {
            new("auto", "Otomatik"),
            new("en", "İngilizce"),
            new("ja", "Japonca"),
            new("tr", "Türkçe"),
            new("de", "Almanca"),
            new("fr", "Fransızca"),
            new("es", "İspanyolca"),
            new("ru", "Rusça"),
            new("zh-CN", "Çince"),
            new("ko", "Korece"),
            new("ar", "Arapça"),
            new("it", "İtalyanca"),
            new("pt", "Portekizce")
        };

        var tgtLangs = srcLangs.Where(l => l.Code != "auto").ToList();
        SourceLangCombo.ItemsSource = srcLangs;
        EditorSrcLangCombo.ItemsSource = srcLangs;
        TargetLangCombo.ItemsSource = tgtLangs;
        EditorTgtLangCombo.ItemsSource = tgtLangs;
        PivotLangCombo.ItemsSource = tgtLangs;

        InspectorFontCombo.ItemsSource = StudioFontFamilies;
        InspectorFontCombo.SelectedItem = "Times New Roman";

        BrowserPrefCombo.ItemsSource = new List<BrowserOption>
        {
            new("auto", "Otomatik (Chrome öncelikli → Edge yedek)"),
            new("chrome", "Sadece Google Chrome"),
            new("edge", "Sadece Microsoft Edge"),
            new("custom", "Özel Tarayıcı (.exe)")
        };

        BatchPdfLayoutModeCombo.ItemsSource = new List<LayoutModeOption>
        {
            new("flow_book", "Akışlı Kitap (DOCX / EPUB → Temiz PDF)"),
            new("coordinate_fit", "Koordinat / Sabit Kutu (Font Sığdırma)")
        };

        UiLanguageCombo.ItemsSource = UiLocalizationService.SupportedUiLanguages
            .Select(l => new LayoutModeOption(l.Code, l.Display))
            .ToList();

        CompressionPresetCombo.ItemsSource = new List<LayoutModeOption>
        {
            new("balanced", "Dengeli (%78 JPG • Maks. 1600 px)"),
            new("high", "Yüksek Sıkıştırma (%62 JPG • Maks. 1280 px)"),
            new("max", "Maksimum Küçültme (%48 JPG • Maks. 1024 px)")
        };

        _suppressInspectorEvents = true;
        PrimaryEngineCombo.SelectedValue = _settings.PrimaryEngine;
        EditorEngineCombo.SelectedValue = _settings.PrimaryEngine;
        SourceLangCombo.SelectedValue = _settings.SourceLanguage;
        EditorSrcLangCombo.SelectedValue = _settings.SourceLanguage;
        TargetLangCombo.SelectedValue = _settings.TargetLanguage;
        EditorTgtLangCombo.SelectedValue = _settings.TargetLanguage;
        DualStageCheck.IsChecked = _settings.UseDualStage;
        PivotLangCombo.SelectedValue = _settings.Stage1TargetLang;
        Stage1EngineCombo.SelectedValue = _settings.Stage1Engine;
        Stage2EngineCombo.SelectedValue = _settings.Stage2Engine;
        BilingualPdfCheck.IsChecked = _settings.GenerateBilingualPdf;
        TypographyFitCheck.IsChecked = _settings.EnableTypographyFitting;
        UseGlossaryCheck.IsChecked = _settings.UseGlossary;
        UseTmCheck.IsChecked = _settings.UseTranslationMemory;
        BrowserPrefCombo.SelectedValue = _settings.BrowserPreference;
        CustomBrowserPathBox.Text = _settings.CustomBrowserPath;
        BrowserDaemonCheck.IsChecked = _settings.BrowserDaemonMode;
        ExternalModelsDirBox.Text = _settings.ExternalModelsDirectory;
        bool isCoordinateMode = string.Equals(_settings.PdfLayoutMode, "coordinate_fit", StringComparison.OrdinalIgnoreCase);
        ModeCoordinateRadio.IsChecked = isCoordinateMode;
        ModeFlowBookRadio.IsChecked = !isCoordinateMode;
        BatchPdfLayoutModeCombo.SelectedValue = isCoordinateMode ? "coordinate_fit" : "flow_book";
        string savedUiLang = string.IsNullOrWhiteSpace(_settings.UiLanguage) ? "tr" : _settings.UiLanguage;
        UiLanguageCombo.SelectedValue = UiLocalizationService.SupportedUiLanguages.Any(l => l.Code.Equals(savedUiLang, StringComparison.OrdinalIgnoreCase))
            ? savedUiLang
            : "tr";
        MachineTranslationNoticeText.Visibility = !string.Equals(savedUiLang, "tr", StringComparison.OrdinalIgnoreCase)
            ? Visibility.Visible
            : Visibility.Collapsed;
        DocCanvas.SetLayoutMode(isCoordinateMode);
        ExportCompressionCheck.IsChecked = _settings.EnableExportCompression;
        EditorCompressionCheck.IsChecked = _settings.EnableExportCompression;
        ConvertPngToJpegCheck.IsChecked = _settings.ConvertPngToJpegOnExport;
        CompressionPresetCombo.SelectedValue = _settings.ExportJpegQuality <= 54 ? "max" : (_settings.ExportJpegQuality <= 68 ? "high" : "balanced");
        CompressionOptionsPanel.Visibility = _settings.EnableExportCompression ? Visibility.Visible : Visibility.Collapsed;
        ApplyPdfAppearanceFromSettings();
        _suppressInspectorEvents = false;

        foreach (var entry in _settingsService.LoadGlossary()) GlossaryItems.Add(entry);

        foreach (var comp in RuntimeComponentRegistry.GetAllComponents())
        {
            var row = new ComponentDownloadRow { Manifest = comp };
            row.RefreshStatus();
            ComponentRows.Add(row);
        }
        ApplyComponentFilter();

        foreach (var savedJob in _sessionStore.LoadQueue())
        {
            if (File.Exists(savedJob.SourcePath))
            {
                QueueItems.Add(new DocumentQueueItem
                {
                    SourcePath = savedJob.SourcePath,
                    OutputPath = savedJob.OutputPath,
                    Status = savedJob.Status,
                    Progress = savedJob.Progress
                });
            }
        }

        RefreshEnvironmentDisplay();
        RefreshRecentProjectsList();

        if (!string.IsNullOrWhiteSpace(session.LastProjectBdocPath) && File.Exists(session.LastProjectBdocPath))
        {
            try
            {
                var restored = BabilDocumentProject.LoadFromBdoc(session.LastProjectBdocPath);
                OpenOrFocusProjectTab(restored, session.LastProjectBdocPath);
                if (session.ActivePageIndex > 0) DocCanvas.ScrollToPage(session.ActivePageIndex);
                LogLine($"[SESSION] Önceki oturum geri yüklendi: {restored.Title}");
            }
            catch (Exception ex)
            {
                LogLine($"[WARN] Önceki oturum yüklenemedi: {ex.Message}");
            }
        }

        LogLine($"[INFO] BabilGemLN hazır. AppRoot: {PortableSandboxManager.AppRoot}");
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        _uiLocalization.CaptureOriginalTurkishStrings(this);
        if (!string.IsNullOrWhiteSpace(_settings.UiLanguage) &&
            !string.Equals(_settings.UiLanguage, "tr", StringComparison.OrdinalIgnoreCase))
        {
            _ = ApplyUiLanguageAsync(_settings.UiLanguage, forceRetranslate: false);
        }

        // Non-blocking background Chrome/Edge warmup so startup never freezes UI.
        _ = WarmupSelectedBrowserAsync();
    }

    private async Task WarmupSelectedBrowserAsync()
    {
        try
        {
            bool wantsBrowser = _settings.PrimaryEngine is "browser_google" or "browser_yandex" ||
                                (_settings.UseDualStage && (_settings.Stage1Engine is "browser_google" or "browser_yandex" ||
                                                            _settings.Stage2Engine is "browser_google" or "browser_yandex"));
            if (!wantsBrowser) return;

            string browserPath = BrowserServiceInstance.LocateBrowserExecutable(_settings.BrowserPreference, _settings.CustomBrowserPath);
            if (string.IsNullOrEmpty(browserPath)) return;

            string browserLabel = Path.GetFileName(browserPath).Equals("msedge.exe", StringComparison.OrdinalIgnoreCase) ? "Edge" : "Chrome";
            BrowserStatusBadge.Text = $"{browserLabel} CDP arka planda açılıyor...";

            var (ready, _) = await Task.Run(() => _engineManager.WarmupBrowserAsync(_settings));
            BrowserStatusBadge.Text = ready
                ? $"Hazır: {browserLabel} Offscreen CDP (Bağlı)"
                : $"Hazır: {browserLabel} CDP (Talep Üzerine)";
            if (ready)
            {
                LogLine($"[WARMUP] {browserLabel} Offscreen CDP arka planda hazırlandı.");
            }
        }
        catch
        {
            // Warmup is strictly best-effort and must never disturb user workflow.
        }
    }

    // ==================== MULTI-DOCUMENT TABS & PROJECT LOADING ====================

    private void OpenDocumentIntoStudio(string filePath)
    {
        try
        {
            // If already open in a tab, switch straight to it.
            var existing = OpenDocuments.FirstOrDefault(t =>
                string.Equals(t.Project.SourcePath, filePath, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(t.BdocPath, filePath, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                ActivateDocumentTab(existing);
                SwitchMainView("editor");
                return;
            }

            SyncSettingsFromUi();
            string deterministicBdoc = Path.GetExtension(filePath).Equals(".bdoc", StringComparison.OrdinalIgnoreCase)
                ? filePath
                : BuildDeterministicBdocPath(filePath);

            // If a previously saved .bdoc exists for this exact source file, reload it so translations & progress are preserved!
            bool loadedFromExistingBdoc = !Path.GetExtension(filePath).Equals(".bdoc", StringComparison.OrdinalIgnoreCase) && File.Exists(deterministicBdoc);
            BabilDocumentProject project = loadedFromExistingBdoc
                ? _documentRouter.LoadEditableProject(deterministicBdoc, _settings.SourceLanguage, _settings.TargetLanguage)
                : _documentRouter.LoadEditableProject(filePath, _settings.SourceLanguage, _settings.TargetLanguage);

            bool migratedLegacySub = false;
            if (SubtitleProjectService.NeedsLegacySubtitleMigration(project))
            {
                if (project.OriginalFileBytes.Length > 0)
                {
                    project = SubtitleProjectService.LoadSubtitleProjectFromBytes(
                        project.OriginalFileBytes, project.Title, project.SourcePath, project.SourceExtension,
                        project.SourceLanguage, project.TargetLanguage);
                    migratedLegacySub = true;
                }
                else if (File.Exists(project.SourcePath))
                {
                    project = SubtitleProjectService.LoadSubtitleProject(project.SourcePath, project.SourceLanguage, project.TargetLanguage);
                    migratedLegacySub = true;
                }
            }

            OpenOrFocusProjectTab(project, deterministicBdoc);
            RecordActiveTabInLibrary(saveBdocToDisk: !File.Exists(deterministicBdoc) || migratedLegacySub);
            SwitchMainView("editor");
            if (project.IsSubtitleProject)
            {
                LogLine($"[ALTYAZI] Altyazı projesi açıldı: {project.Title} ({project.Pages.Sum(p => p.TextBlocks.Count)} diyalog satırı)");
            }
            else
            {
                LogLine($"[STUDIO] Belge açıldı: {project.Title} ({project.Pages.Count} sayfa, {project.Pages.Sum(p => p.TextBlocks.Count)} paragraf, {project.Pages.Sum(p => p.ImageElements.Count)} görsel)");
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Belge açılırken hata oluştu:\n{ex.Message}", "BabilGemLN", MessageBoxButton.OK, MessageBoxImage.Error);
            LogLine($"[ERR] Belge açılamadı ({filePath}): {ex.Message}");
        }
    }

    private void OpenOrFocusProjectTab(BabilDocumentProject project, string? bdocPath)
    {
        var tab = new OpenDocumentTab
        {
            Project = project,
            BdocPath = bdocPath,
            UndoRedo = new UndoRedoManager(),
            PageCount = project.Pages.Count
        };
        OpenDocuments.Add(tab);
        ActivateDocumentTab(tab);
    }

    private void ActivateDocumentTab(OpenDocumentTab? tab)
    {
        if (_activeTab != null)
        {
            _activeTab.UndoRedo.HistoryChanged -= RefreshUndoRedoButtons;
            _activeTab.LastPageIndex = DocCanvas.CurrentPageIndex;
            _activeTab.LastZoom = DocCanvas.Zoom;
            _activeTab.IsActive = false;
        }

        _activeTab = tab;

        if (_activeTab == null)
        {
            if (_isReadingMode) SetReadingMode(false);
            _undoRedo = new UndoRedoManager();
            EditorEmptyState.Visibility = Visibility.Visible;
            EditorWorkspaceGrid.Visibility = Visibility.Collapsed;
            SaveProjectBtn.IsEnabled = false;
            ExportPdfBtn.IsEnabled = false;
            ReadingModeToggleBtn.IsEnabled = false;
            ActiveDocTitleText.Text = _uiLocalization.T("Belge açık değil");
            DocCanvas.LoadProject(null);
            PageThumbnails.Clear();
            CurrentPageElements.Clear();
            ExtractedAssets.Clear();
            ProjectSnapshots.Clear();
            _allSubtitleCues.Clear();
            FilteredSubtitleCues.Clear();
            RefreshUndoRedoButtons();
            return;
        }

        _activeTab.IsActive = true;
        _undoRedo = _activeTab.UndoRedo;
        _undoRedo.HistoryChanged += RefreshUndoRedoButtons;

        var project = _activeTab.Project;
        _activeTab.PageCount = project.Pages.Count;

        EditorEmptyState.Visibility = Visibility.Collapsed;
        EditorWorkspaceGrid.Visibility = Visibility.Visible;
        SaveProjectBtn.IsEnabled = true;
        ExportPdfBtn.IsEnabled = true;

        bool isSubtitle = project.IsSubtitleProject;
        if (isSubtitle && _isReadingMode)
        {
            SetReadingMode(false);
        }

        ReadingModeToggleBtn.IsEnabled = !isSubtitle;
        PdfCanvasHostGrid.Visibility = isSubtitle ? Visibility.Collapsed : Visibility.Visible;
        SubtitleEditorPanel.Visibility = isSubtitle ? Visibility.Visible : Visibility.Collapsed;
        TypographyControlCard.Visibility = isSubtitle ? Visibility.Collapsed : Visibility.Visible;

        if (isSubtitle)
        {
            LeftPanelCol.Width = new GridLength(0);
            LeftPanelBorder.Visibility = Visibility.Collapsed;
            TextBlockInspectorCard.Visibility = Visibility.Collapsed;
            ImageInspectorCard.Visibility = Visibility.Collapsed;
            PdfiumHintBanner.Visibility = Visibility.Collapsed;
            DocCanvas.LoadProject(null);
            PageThumbnails.Clear();
            CurrentPageElements.Clear();
            ExtractedAssets.Clear();

            int cueCount = project.Pages.Sum(p => p.TextBlocks.Count);
            ActiveDocTitleText.Text = $"{project.Title}  •  {cueCount} {_uiLocalization.T("satır")}";
            RefreshSubtitleCuesFromActiveProject();
            RefreshSnapshotsList();
            RefreshUndoRedoButtons();
            return;
        }

        if (!_isReadingMode)
        {
            LeftPanelCol.Width = new GridLength(215);
            LeftPanelBorder.Visibility = Visibility.Visible;
        }

        ActiveDocTitleText.Text = $"{project.Title}  •  {project.Pages.Count} sayfa";
        PdfiumHintBanner.Visibility = project.SourceExtension == ".pdf" && !DocCanvas.IsNativePdfiumAvailable
            ? Visibility.Visible
            : Visibility.Collapsed;

        DocCanvas.LoadProject(project);
        if (_activeTab.LastPageIndex > 0 && _activeTab.LastPageIndex < project.Pages.Count)
        {
            DocCanvas.ScrollToPage(_activeTab.LastPageIndex);
        }

        SyncTypographyInspectorFromActiveScope();
        RebuildThumbnailsAndAssets();
        RefreshPageElementsList(DocCanvas.CurrentPageIndex);
        RefreshSnapshotsList();
        RefreshUndoRedoButtons();
        PageCounterText.Text = $"Sayfa {DocCanvas.CurrentPageIndex + 1} / {Math.Max(1, project.Pages.Count)}";
        ReadingPageCounterText.Text = PageCounterText.Text;
    }

    private void DocumentTab_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is OpenDocumentTab tab)
        {
            ActivateDocumentTab(tab);
        }
    }

    private void CloseDocumentTab_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Button btn || btn.Tag is not OpenDocumentTab tab) return;

        int idx = OpenDocuments.IndexOf(tab);
        bool wasActive = ReferenceEquals(_activeTab, tab);
        OpenDocuments.Remove(tab);

        if (wasActive)
        {
            OpenDocumentTab? next = OpenDocuments.Count > 0
                ? OpenDocuments[Math.Clamp(idx, 0, OpenDocuments.Count - 1)]
                : null;
            ActivateDocumentTab(next);
        }
    }

    private void RebuildThumbnailsAndAssets()
    {
        PageThumbnails.Clear();
        ExtractedAssets.Clear();
        if (_activeProject == null) return;
        if (_activeTab != null) _activeTab.PageCount = _activeProject.Pages.Count;
        ActiveDocTitleText.Text = $"{_activeProject.Title}  •  {_activeProject.Pages.Count} {_uiLocalization.T("Sayfa").ToLowerInvariant()}";

        var seenHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < _activeProject.Pages.Count; i++)
        {
            var page = _activeProject.Pages[i];
            int translatedCount = page.TextBlocks.Count(b => b.IsTranslated);
            string badge = page.IsContinuationPage
                ? _uiLocalization.T("Devam")
                : (page.TextBlocks.Count > 0
                    ? (translatedCount == page.TextBlocks.Count ? _uiLocalization.T("Çevrildi") : $"{page.TextBlocks.Count} {_uiLocalization.T("blok")}")
                    : (page.IsScannedPage ? _uiLocalization.T("Tarama") : _uiLocalization.T("Boş")));

            var thumbItem = new PageThumbnailItem
            {
                PageIndex = i,
                BadgeText = badge
            };

            if (i < 35)
            {
                try
                {
                    var bmp = DocCanvas.GetOrRenderBasePage(i);
                    if (bmp != null) thumbItem.Thumbnail = SkBitmapToBitmapSource(bmp, maxWidth: 160);
                }
                catch { }
            }

            PageThumbnails.Add(thumbItem);

            foreach (var img in page.ImageElements)
            {
                if (img.Category == AssetCategory.IconOrLogo && !string.IsNullOrEmpty(img.Sha256Hash))
                {
                    if (!seenHashes.Add(img.Sha256Hash)) continue;
                }

                BitmapSource? preview = DecodePngBytesToBitmapSource(img.GetActivePngBytes(), maxWidth: 200);
                ExtractedAssets.Add(new AssetGalleryCard { Asset = img, PreviewImage = preview });
            }
        }

        AssetsCountLabel.Text = $"{ExtractedAssets.Count} tekilleştirilmiş varlık";
    }

    private void RefreshPageElementsList(int pageIndex)
    {
        CurrentPageElements.Clear();
        if (_activeProject == null || pageIndex < 0 || pageIndex >= _activeProject.Pages.Count) return;

        var page = _activeProject.Pages[pageIndex];
        int idx = 1;
        foreach (var block in page.TextBlocks)
        {
            string preview = block.ActiveDisplayText;
            if (preview.Length > 75) preview = preview[..75] + "...";
            CurrentPageElements.Add(new PageElementItem
            {
                KindLabel = block.IsTranslated ? $"Paragraf #{idx++} (Çevrildi)" : $"Paragraf #{idx++}",
                PreviewText = preview,
                TextBlock = block
            });
        }

        int imgIdx = 1;
        foreach (var img in page.ImageElements)
        {
            CurrentPageElements.Add(new PageElementItem
            {
                KindLabel = $"Görsel #{imgIdx++} ({img.PixelWidth}x{img.PixelHeight})",
                PreviewText = img.Category == AssetCategory.IconOrLogo ? "Simge / Logo" : "Gömülü Görsel",
                ImageElement = img
            });
        }
    }

    private void RefreshSnapshotsList()
    {
        ProjectSnapshots.Clear();
        if (_activeProject == null) return;
        foreach (var snap in _activeProject.Snapshots)
        {
            ProjectSnapshots.Add(new SnapshotDisplayItem { Snapshot = snap });
        }
    }

    // ==================== 3-SCOPE TYPOGRAPHY & LIVE INSPECTOR ====================

    private List<EditableTextBlock> ResolveTypographyTargetBlocks()
    {
        if (_activeProject == null) return new List<EditableTextBlock>();

        if (ScopeBlockRadio.IsChecked == true)
        {
            return DocCanvas.SelectedBlock != null ? [DocCanvas.SelectedBlock] : new List<EditableTextBlock>();
        }

        if (ScopePageRadio.IsChecked == true)
        {
            int p = DocCanvas.CurrentPageIndex;
            return (p >= 0 && p < _activeProject.Pages.Count)
                ? _activeProject.Pages[p].TextBlocks.ToList()
                : new List<EditableTextBlock>();
        }

        return _activeProject.Pages.SelectMany(p => p.TextBlocks).ToList();
    }

    private string GetActiveScopeLabel() =>
        ScopeBlockRadio.IsChecked == true ? "Seçili blok"
        : (ScopePageRadio.IsChecked == true ? $"Sayfa {DocCanvas.CurrentPageIndex + 1}" : "Tüm belge");

    private void SyncTypographyInspectorFromActiveScope()
    {
        var refBlock = DocCanvas.SelectedBlock
                       ?? _activeProject?.Pages.ElementAtOrDefault(DocCanvas.CurrentPageIndex)?.TextBlocks.FirstOrDefault()
                       ?? _activeProject?.Pages.SelectMany(p => p.TextBlocks).FirstOrDefault();
        if (refBlock == null) return;

        _suppressInspectorEvents = true;
        InspectorFontCombo.SelectedItem = StudioFontFamilies.FirstOrDefault(f =>
            string.Equals(f, refBlock.FontFamily, StringComparison.OrdinalIgnoreCase)) ?? StudioFontFamilies[0];
        InspectorFontSizeLabel.Text = $"{refBlock.FontSizePt:F1} pt";
        InspectorLineHeightLabel.Text = $"{refBlock.LineHeightMultiplier:F2}x";
        foreach (ComboBoxItem item in InspectorAlignCombo.Items)
        {
            if (string.Equals(item.Tag?.ToString(), refBlock.Alignment.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                InspectorAlignCombo.SelectedItem = item;
                break;
            }
        }
        _suppressInspectorEvents = false;
    }

    private PdfLayoutMode GetActivePdfLayoutMode() =>
        ModeCoordinateRadio.IsChecked == true ? PdfLayoutMode.CoordinateFit : PdfLayoutMode.FlowBook;

    private void ApplyActivePdfLayoutModeToProject(bool logAction = false)
    {
        bool coordinateFit = GetActivePdfLayoutMode() == PdfLayoutMode.CoordinateFit;
        DocCanvas.SetLayoutMode(coordinateFit);

        if (_activeProject == null) return;

        if (coordinateFit)
        {
            PageFlowReflowEngine.RestoreCoordinateMode(_activeProject);
        }
        else if (_activeProject.Pages.Any(p => p.TextBlocks.Any(b => b.IsTranslated && !b.ShowOriginalInstead)))
        {
            PageFlowReflowEngine.ReflowProject(_activeProject);
        }

        DocCanvas.InvalidateOverlayCaches();
        RebuildThumbnailsAndAssets();
        RefreshPageElementsList(Math.Clamp(DocCanvas.CurrentPageIndex, 0, Math.Max(0, _activeProject.Pages.Count - 1)));
        PageCounterText.Text = $"Sayfa {DocCanvas.CurrentPageIndex + 1} / {Math.Max(1, _activeProject.Pages.Count)}";
        ReadingPageCounterText.Text = PageCounterText.Text;

        if (logAction)
        {
            LogLine(coordinateFit
                ? $"[MOD] Koordinat / Sabit Kutu modu aktif ({_activeProject.Pages.Count} orijinal sayfa, kutu içi font sığdırma)."
                : $"[MOD] Akışlı Kitap (DOCX/EPUB → Temiz PDF) modu aktif ({_activeProject.Pages.Count} sayfa, tek tip font).");
        }
    }

    private void PdfLayoutModeRadio_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressInspectorEvents) return;
        _suppressInspectorEvents = true;
        BatchPdfLayoutModeCombo.SelectedValue = ModeCoordinateRadio.IsChecked == true ? "coordinate_fit" : "flow_book";
        _suppressInspectorEvents = false;
        SyncSettingsFromUi();
        ApplyActivePdfLayoutModeToProject(logAction: true);
    }

    private void BatchPdfLayoutModeCombo_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressInspectorEvents) return;
        bool isCoord = string.Equals(BatchPdfLayoutModeCombo.SelectedValue as string, "coordinate_fit", StringComparison.OrdinalIgnoreCase);
        _suppressInspectorEvents = true;
        ModeCoordinateRadio.IsChecked = isCoord;
        ModeFlowBookRadio.IsChecked = !isCoord;
        _suppressInspectorEvents = false;
        SyncSettingsFromUi();
        ApplyActivePdfLayoutModeToProject(logAction: false);
    }

    private void DismissPdfiumHint_Click(object sender, RoutedEventArgs e) =>
        PdfiumHintBanner.Visibility = Visibility.Collapsed;

    private void TriggerFlowReflowIfEnabled()
    {
        if (_activeProject == null) return;
        if (GetActivePdfLayoutMode() == PdfLayoutMode.FlowBook)
        {
            PageFlowReflowEngine.ReflowProject(_activeProject);
            DocCanvas.InvalidateOverlayCaches();
            RebuildThumbnailsAndAssets();
            RefreshPageElementsList(Math.Clamp(DocCanvas.CurrentPageIndex, 0, Math.Max(0, _activeProject.Pages.Count - 1)));
            PageCounterText.Text = $"Sayfa {DocCanvas.CurrentPageIndex + 1} / {Math.Max(1, _activeProject.Pages.Count)}";
            ReadingPageCounterText.Text = PageCounterText.Text;
        }
        else
        {
            DocCanvas.InvalidateCanvas();
        }
    }

    // ==================== READING MODE (AUTO-REVEAL PANELS & CLICK-TO-TRANSLATE) ====================

    private void ToggleReadingMode_Click(object sender, RoutedEventArgs e)
    {
        if (_activeProject == null) return;
        SetReadingMode(!_isReadingMode);
    }

    private void SetReadingMode(bool enabled)
    {
        _isReadingMode = enabled;
        _leftOverlayHideTimer.Stop();
        _rightOverlayHideTimer.Stop();

        if (enabled)
        {
            NavEditorBtn.IsChecked = true;
            SwitchMainView("editor");

            LeftNavRailCol.Width = new GridLength(0);
            LeftNavRail.Visibility = Visibility.Collapsed;
            TabsStripBorder.Visibility = Visibility.Collapsed;
            StatusBarBorder.Visibility = Visibility.Collapsed;
            EditorBottomDock.Visibility = Visibility.Collapsed;

            LeftPanelCol.Width = new GridLength(0);
            RightPanelCol.Width = new GridLength(0);

            Grid.SetColumn(LeftPanelBorder, 1);
            LeftPanelBorder.HorizontalAlignment = HorizontalAlignment.Left;
            LeftPanelBorder.Width = 235;
            LeftPanelBorder.Visibility = Visibility.Collapsed;

            Grid.SetColumn(RightPanelBorder, 1);
            RightPanelBorder.HorizontalAlignment = HorizontalAlignment.Right;
            RightPanelBorder.Width = 355;
            RightPanelBorder.Visibility = Visibility.Collapsed;

            LeftEdgeHoverSensor.Visibility = Visibility.Visible;
            RightEdgeHoverSensor.Visibility = Visibility.Visible;
            ReadingBottomHud.Visibility = Visibility.Visible;

            ViewTranslatedRadio.IsChecked = true;
            DocCanvas.SetViewMode(CanvasViewMode.Translated);
            var subMode = ReadingClickTrRadio.IsChecked == true
                ? ReadingTranslateMode.ClickToTranslate
                : ReadingTranslateMode.FullTranslated;
            DocCanvas.SetReadingMode(true, subMode);

            ReadingModeBtnLabel.Text = _uiLocalization.T("Editöre Dön");
            ScheduleReadingPagePreTranslation(DocCanvas.CurrentPageIndex);
            LogLine(subMode == ReadingTranslateMode.ClickToTranslate
                ? "[OKUMA MODU] Aktif (Tıklayınca Çevir) — Aktif sayfa arkada hazırlanır, tıkladığınız paragraf anında hedef dile çevrilir."
                : "[OKUMA MODU] Aktif (Tam Çeviri) — Panelleri görmek için fareyi sol/sağ kenara getirin.");
        }
        else
        {
            CancelReadingPreTranslation();
            LeftNavRailCol.Width = new GridLength(68);
            LeftNavRail.Visibility = Visibility.Visible;
            TabsStripBorder.Visibility = Visibility.Visible;
            StatusBarBorder.Visibility = Visibility.Visible;
            EditorBottomDock.Visibility = Visibility.Visible;

            LeftPanelCol.Width = new GridLength(215);
            RightPanelCol.Width = new GridLength(345);

            Grid.SetColumn(LeftPanelBorder, 0);
            LeftPanelBorder.HorizontalAlignment = HorizontalAlignment.Stretch;
            LeftPanelBorder.Width = double.NaN;
            LeftPanelBorder.Opacity = 1.0;
            LeftPanelBorder.Visibility = Visibility.Visible;

            Grid.SetColumn(RightPanelBorder, 2);
            RightPanelBorder.HorizontalAlignment = HorizontalAlignment.Stretch;
            RightPanelBorder.Width = double.NaN;
            RightPanelBorder.Opacity = 1.0;
            RightPanelBorder.Visibility = Visibility.Visible;

            LeftEdgeHoverSensor.Visibility = Visibility.Collapsed;
            RightEdgeHoverSensor.Visibility = Visibility.Collapsed;
            ReadingBottomHud.Visibility = Visibility.Collapsed;
            ReadingPreTranslateBadge.Text = string.Empty;

            DocCanvas.SetReadingMode(false, ReadingTranslateMode.FullTranslated);
            ApplyPdfAppearanceFromSettings();
            ReadingModeBtnLabel.Text = _uiLocalization.T("Okuma Modu");
            RecordActiveTabInLibrary(saveBdocToDisk: true);
        }

        Dispatcher.InvokeAsync(() => DocCanvas.FitWidth(), DispatcherPriority.Loaded);
    }

    private void LeftEdgeSensor_MouseEnter(object sender, MouseEventArgs e)
    {
        if (!_isReadingMode) return;
        _leftOverlayHideTimer.Stop();
        if (LeftPanelBorder.Visibility != Visibility.Visible)
        {
            LeftPanelBorder.Visibility = Visibility.Visible;
            LeftPanelBorder.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(140)));
        }
    }

    private void LeftOverlayPanel_MouseEnter(object sender, MouseEventArgs e)
    {
        if (_isReadingMode) _leftOverlayHideTimer.Stop();
    }

    private void LeftOverlayPanel_MouseLeave(object sender, MouseEventArgs e)
    {
        if (_isReadingMode) _leftOverlayHideTimer.Start();
    }

    private void RightEdgeSensor_MouseEnter(object sender, MouseEventArgs e)
    {
        if (!_isReadingMode) return;
        _rightOverlayHideTimer.Stop();
        if (RightPanelBorder.Visibility != Visibility.Visible)
        {
            RightPanelBorder.Visibility = Visibility.Visible;
            RightPanelBorder.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(140)));
        }
    }

    private void RightOverlayPanel_MouseEnter(object sender, MouseEventArgs e)
    {
        if (_isReadingMode) _rightOverlayHideTimer.Stop();
    }

    private void RightOverlayPanel_MouseLeave(object sender, MouseEventArgs e)
    {
        if (_isReadingMode) _rightOverlayHideTimer.Start();
    }

    private void ReadingSubModeRadio_Click(object sender, RoutedEventArgs e)
    {
        if (!_isReadingMode || _activeProject == null) return;

        bool clickMode = ReadingClickTrRadio.IsChecked == true;
        var mode = clickMode ? ReadingTranslateMode.ClickToTranslate : ReadingTranslateMode.FullTranslated;
        DocCanvas.SetReadingMode(true, mode);

        // Always keep current (+ next) page pre-translated in background for zero-delay reading/clicking.
        ScheduleReadingPagePreTranslation(DocCanvas.CurrentPageIndex);
    }

    private void ScheduleReadingPagePreTranslation(int pageIndex)
    {
        if (!_isReadingMode || _activeProject == null || pageIndex < 0 || pageIndex >= _activeProject.Pages.Count)
        {
            return;
        }
        _pendingPreTranslatePageIndex = pageIndex;
        _preTranslateDebounceTimer.Stop();
        _preTranslateDebounceTimer.Start();
    }

    private void CancelReadingPreTranslation()
    {
        _preTranslateDebounceTimer.Stop();
        try { _preTranslateCts?.Cancel(); } catch { }
        _preTranslateCts?.Dispose();
        _preTranslateCts = null;
    }

    private async Task PreTranslateReadingPagesAsync(int startPageIndex)
    {
        if (!_isReadingMode || _activeProject == null) return;

        CancelReadingPreTranslation();
        _preTranslateCts = new CancellationTokenSource();
        var ct = _preTranslateCts.Token;
        var project = _activeProject;

        // Pre-translate current page first, then immediately warm up the next page so page turns feel instant.
        int[] pagesToWarm = startPageIndex + 1 < project.Pages.Count
            ? [startPageIndex, startPageIndex + 1]
            : [startPageIndex];

        SyncSettingsFromUi();

        foreach (int pIdx in pagesToWarm)
        {
            if (ct.IsCancellationRequested || !_isReadingMode || !ReferenceEquals(_activeProject, project)) return;
            if (pIdx < 0 || pIdx >= project.Pages.Count) continue;

            var page = project.Pages[pIdx];
            var untranslated = page.TextBlocks
                .Where(b => !b.IsTranslated && !string.IsNullOrWhiteSpace(b.OriginalText))
                .ToList();

            if (untranslated.Count == 0)
            {
                if (pIdx == startPageIndex)
                {
                    ReadingPreTranslateBadge.Text = $"Sayfa {pIdx + 1} hazır ✓";
                }
                continue;
            }

            if (pIdx == startPageIndex)
            {
                ReadingPreTranslateBadge.Text = $"Sayfa {pIdx + 1} hazırlanıyor...";
            }

            try
            {
                var pipeline = _engineManager.CreatePipeline(_settings, _glossaryService, _tmService, BuildGlossaryDictionary());
                var req = new TranslationRequest
                {
                    SourceLanguage = _settings.SourceLanguage,
                    TargetLanguage = _settings.TargetLanguage,
                    EngineName = _settings.PrimaryEngine,
                    UseDualStage = _settings.UseDualStage,
                    Stage1Engine = _settings.Stage1Engine,
                    Stage2Engine = _settings.Stage2Engine,
                    Stage1TargetLang = _settings.Stage1TargetLang,
                    UseGlossary = _settings.UseGlossary,
                    UseTranslationMemory = _settings.UseTranslationMemory
                };

                var srcTexts = untranslated.Select(b => b.OriginalText).ToList();
                var translated = await Task.Run(() =>
                    SubtitleAndTextProcessor.TranslateChunkedAsync(srcTexts, req, pipeline, null, ct, chunkSize: 8), ct);

                if (ct.IsCancellationRequested || !ReferenceEquals(_activeProject, project)) return;

                for (int i = 0; i < untranslated.Count && i < translated.Count; i++)
                {
                    untranslated[i].TranslatedText = translated[i];
                    untranslated[i].IsTranslated = true;
                    untranslated[i].ShowOriginalInstead = false;
                }

                // Refresh canvas calmly: in FullTranslated mode text turns Turkish immediately; in ClickToTranslate mode it stays Original until clicked (0ms reveal!).
                DocCanvas.InvalidateCanvas();
                RecordActiveTabInLibrary(saveBdocToDisk: true);
                RefreshTmDbStats();

                if (pIdx == startPageIndex)
                {
                    ReadingPreTranslateBadge.Text = $"Sayfa {pIdx + 1} hazır ✓";
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                if (pIdx == startPageIndex)
                {
                    ReadingPreTranslateBadge.Text = string.Empty;
                }
                LogLine($"[WARN] Arka plan sayfa {pIdx + 1} ön-çevirisi atlandı: {ex.Message}");
            }
        }
    }

    private async void OnCanvasBlockClickedInReadingMode(EditableTextBlock block)
    {
        if (_activeProject == null || block == null) return;

        if (_isClickTranslating) return;
        _isClickTranslating = true;
        DocCanvas.SetTranslatingBlock(block);
        SyncSettingsFromUi();

        try
        {
            var pipeline = _engineManager.CreatePipeline(_settings, _glossaryService, _tmService, BuildGlossaryDictionary());
            var req = new TranslationRequest
            {
                SourceLanguage = _settings.SourceLanguage,
                TargetLanguage = _settings.TargetLanguage,
                Texts = [block.OriginalText],
                EngineName = _settings.PrimaryEngine,
                UseDualStage = _settings.UseDualStage,
                Stage1Engine = _settings.Stage1Engine,
                Stage2Engine = _settings.Stage2Engine,
                Stage1TargetLang = _settings.Stage1TargetLang,
                UseGlossary = _settings.UseGlossary,
                UseTranslationMemory = _settings.UseTranslationMemory
            };

            var res = await Task.Run(() => pipeline.TranslateAsync(req));
            if (res.IsSuccess && res.TranslatedTexts.Count > 0)
            {
                block.TranslatedText = res.TranslatedTexts[0];
                block.IsTranslated = true;
                block.ShowOriginalInstead = false;
                DocCanvas.MarkReadingBlockRevealed(block.Id);
                TriggerFlowReflowIfEnabled();
                RecordActiveTabInLibrary(saveBdocToDisk: true);
                RefreshTmDbStats();
                LogLine(res.FromTranslationMemory
                    ? $"[ANLIK ÇEVİRİ • DB] Paragraf çeviri veritabanından yüklendi ({res.EngineUsed})."
                    : $"[ANLIK ÇEVİRİ] Paragraf çevrildi ({res.EngineUsed}).");
            }
        }
        catch (Exception ex)
        {
            LogLine($"[ERR] Anlık paragraf çevirisi başarısız: {ex.Message}");
        }
        finally
        {
            DocCanvas.SetTranslatingBlock(null);
            _isClickTranslating = false;
            DocCanvas.InvalidateCanvas();
        }
    }

    private void ReadingFontUp_Click(object sender, RoutedEventArgs e)
    {
        ScopeDocRadio.IsChecked = true;
        AdjustScopeFontSize(+1.0);
    }

    private void ReadingFontDown_Click(object sender, RoutedEventArgs e)
    {
        ScopeDocRadio.IsChecked = true;
        AdjustScopeFontSize(-1.0);
    }

    private void ReadingPaperTheme_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string tag) return;
        _settings.PdfMatchUiTheme = false;
        EditorUiPaperToggle.IsChecked = false;
        ReadingUiPaperToggle.IsChecked = false;
        var theme = tag switch
        {
            "sepia" => ReadingPaperTheme.Sepia,
            "night" => ReadingPaperTheme.Night,
            _ => ReadingPaperTheme.White
        };
        DocCanvas.SetPaperTheme(theme);
        _settingsService.Save(_settings);
    }

    private void TogglePdfUiDarkMode_Click(object sender, RoutedEventArgs e)
    {
        bool matchUi = (sender as ToggleButton)?.IsChecked == true;
        _settings.PdfMatchUiTheme = matchUi;
        EditorUiPaperToggle.IsChecked = matchUi;
        ReadingUiPaperToggle.IsChecked = matchUi;
        DocCanvas.SetPaperTheme(matchUi ? ReadingPaperTheme.MatchUiTheme : ReadingPaperTheme.White);
        _settingsService.Save(_settings);
        LogLine(matchUi
            ? "[PDF TEMA] PDF sayfaları aktif program temasına (UI Uyumu) göre renklendirildi."
            : "[PDF TEMA] PDF sayfaları standart beyaz kağıda döndürüldü.");
    }

    private void BottomInkColor_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string hex) return;
        _settings.PdfCustomInkHex = hex;
        DocCanvas.SetCustomInkHex(hex);
        _settingsService.Save(_settings);
    }

    private void ApplyPdfAppearanceFromSettings()
    {
        EditorUiPaperToggle.IsChecked = _settings.PdfMatchUiTheme;
        ReadingUiPaperToggle.IsChecked = _settings.PdfMatchUiTheme;
        DocCanvas.SetPaperTheme(_settings.PdfMatchUiTheme ? ReadingPaperTheme.MatchUiTheme : ReadingPaperTheme.White);
        DocCanvas.SetCustomInkHex(_settings.PdfCustomInkHex);
    }

    private static bool HasOpenComboBox(DependencyObject root)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ComboBox cb && cb.IsDropDownOpen) return true;
            if (HasOpenComboBox(child)) return true;
        }
        return false;
    }

    private void ReflowDocumentButton_Click(object sender, RoutedEventArgs e)
    {
        if (_activeProject == null) return;
        ApplyActivePdfLayoutModeToProject(logAction: true);
    }

    private void OnCanvasBlockSelected(EditableTextBlock? block)
    {
        _suppressInspectorEvents = true;
        ImageInspectorCard.Visibility = Visibility.Collapsed;

        if (block == null)
        {
            TextBlockInspectorCard.Visibility = Visibility.Collapsed;
            _suppressInspectorEvents = false;
            return;
        }

        TextBlockInspectorCard.Visibility = Visibility.Visible;
        InspectorOrigTextBox.Text = block.OriginalText;
        InspectorTransTextBox.Text = block.IsTranslated ? block.TranslatedText : block.OriginalText;
        InspectorTransparentBgCheck.IsChecked = block.UseTransparentBackground;
        _suppressInspectorEvents = false;

        SyncTypographyInspectorFromActiveScope();
    }

    private void OnCanvasImageSelected(EditableImageElement? img)
    {
        TextBlockInspectorCard.Visibility = Visibility.Collapsed;
        if (img == null)
        {
            ImageInspectorCard.Visibility = Visibility.Collapsed;
            return;
        }

        ImageInspectorCard.Visibility = Visibility.Visible;
        InspectorImagePreview.Source = DecodePngBytesToBitmapSource(img.GetActivePngBytes(), maxWidth: 260);
        InspectorImageMeta.Text =
            $"Boyut: {img.PixelWidth} x {img.PixelHeight} px\n" +
            $"Kategori: {img.Category}\n" +
            $"Sayfa: {img.PageIndex + 1} (Toplam {Math.Max(1, img.PageOccurrences.Count)} sayfada)\n" +
            $"SHA-256: {(img.Sha256Hash.Length >= 16 ? img.Sha256Hash[..16] : img.Sha256Hash)}...";
    }

    private void OnCanvasBlockMoved(EditableTextBlock block, double oldLeft, double oldTop, double newLeft, double newTop)
    {
        _undoRedo.Execute(new DelegateUndoableAction(
            "Metin bloğu taşındı",
            () => { block.Left = newLeft; block.Top = newTop; DocCanvas.InvalidateCanvas(); },
            () => { block.Left = oldLeft; block.Top = oldTop; DocCanvas.InvalidateCanvas(); }));
    }

    private void OnCanvasMarqueeInpaint(int pageIndex, SKRect rectPt)
    {
        if (_activeProject == null || pageIndex < 0 || pageIndex >= _activeProject.Pages.Count) return;

        var page = _activeProject.Pages[pageIndex];
        var baseBmp = DocCanvas.GetOrRenderBasePage(pageIndex);
        if (baseBmp == null) return;

        using var workingBmp = !string.IsNullOrEmpty(page.InpaintedPagePngBase64)
            ? SKBitmap.Decode(Convert.FromBase64String(page.InpaintedPagePngBase64)) ?? baseBmp.Copy()
            : baseBmp.Copy();

        double sx = workingBmp.Width / page.WidthPt;
        double sy = workingBmp.Height / page.HeightPt;
        var regionPx = new SKRectI(
            (int)Math.Round(rectPt.Left * sx),
            (int)Math.Round(rectPt.Top * sy),
            (int)Math.Round(rectPt.Right * sx),
            (int)Math.Round(rectPt.Bottom * sy));

        byte[] inpaintedPng = RegionInpaintService.InpaintRegion(workingBmp, regionPx);
        string? prevOverlay = page.InpaintedPagePngBase64;
        string newOverlay = Convert.ToBase64String(inpaintedPng);

        _undoRedo.Execute(new DelegateUndoableAction(
            $"Sayfa {pageIndex + 1} manuel alan inpaint",
            () => { page.InpaintedPagePngBase64 = newOverlay; DocCanvas.InvalidateOverlayCaches(); },
            () => { page.InpaintedPagePngBase64 = prevOverlay; DocCanvas.InvalidateOverlayCaches(); }));

        LogLine($"[INPAINT] Sayfa {pageIndex + 1} üzerinde seçilen alan temizlendi ({regionPx.Width}x{regionPx.Height} px).");
    }

    private void OnCanvasCurrentPageChanged(int pageIndex, int totalPages)
    {
        PageCounterText.Text = $"Sayfa {pageIndex + 1} / {totalPages}";
        ReadingPageCounterText.Text = PageCounterText.Text;
        RefreshPageElementsList(pageIndex);
        if (_activeTab != null)
        {
            _activeTab.LastPageIndex = pageIndex;
            RecordActiveTabInLibrary(saveBdocToDisk: false);
        }
        if (_isReadingMode)
        {
            ScheduleReadingPagePreTranslation(pageIndex);
        }
    }

    private void InspectorTransText_Changed(object sender, TextChangedEventArgs e)
    {
        if (_suppressInspectorEvents || DocCanvas.SelectedBlock == null) return;
        var block = DocCanvas.SelectedBlock;
        block.TranslatedText = InspectorTransTextBox.Text;
        block.IsTranslated = true;
        block.ShowOriginalInstead = false;
        DocCanvas.InvalidateCanvas();
    }

    private void InspectorFont_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressInspectorEvents || InspectorFontCombo.SelectedItem is not string font) return;
        var targets = ResolveTypographyTargetBlocks();
        if (targets.Count == 0) return;

        var prev = targets.ToDictionary(b => b.Id, b => b.FontFamily);
        _undoRedo.Execute(new DelegateUndoableAction(
            $"{GetActiveScopeLabel()} font → {font}",
            () =>
            {
                foreach (var b in targets) b.FontFamily = font;
                TriggerFlowReflowIfEnabled();
                DocCanvas.InvalidateCanvas();
            },
            () =>
            {
                foreach (var b in targets) if (prev.TryGetValue(b.Id, out var old)) b.FontFamily = old;
                TriggerFlowReflowIfEnabled();
                DocCanvas.InvalidateCanvas();
            }));
    }

    private void FontSizeUp_Click(object sender, RoutedEventArgs e) => AdjustScopeFontSize(+0.5);
    private void FontSizeDown_Click(object sender, RoutedEventArgs e) => AdjustScopeFontSize(-0.5);

    private void AdjustScopeFontSize(double delta)
    {
        var targets = ResolveTypographyTargetBlocks();
        if (targets.Count == 0) return;

        var prev = targets.ToDictionary(b => b.Id, b => b.FontSizePt);
        _undoRedo.Execute(new DelegateUndoableAction(
            $"{GetActiveScopeLabel()} font boyutu {(delta > 0 ? "+" : "")}{delta:F1} pt",
            () =>
            {
                foreach (var b in targets) b.FontSizePt = Math.Clamp(Math.Round(b.FontSizePt + delta, 1), 6.5, 48.0);
                InspectorFontSizeLabel.Text = $"{targets[0].FontSizePt:F1} pt";
                TriggerFlowReflowIfEnabled();
                DocCanvas.InvalidateCanvas();
            },
            () =>
            {
                foreach (var b in targets) if (prev.TryGetValue(b.Id, out var old)) b.FontSizePt = old;
                InspectorFontSizeLabel.Text = $"{targets[0].FontSizePt:F1} pt";
                TriggerFlowReflowIfEnabled();
                DocCanvas.InvalidateCanvas();
            }));
    }

    private void LineHeightUp_Click(object sender, RoutedEventArgs e) => AdjustScopeLineHeight(+0.08);
    private void LineHeightDown_Click(object sender, RoutedEventArgs e) => AdjustScopeLineHeight(-0.08);

    private void AdjustScopeLineHeight(double delta)
    {
        var targets = ResolveTypographyTargetBlocks();
        if (targets.Count == 0) return;

        var prev = targets.ToDictionary(b => b.Id, b => b.LineHeightMultiplier);
        _undoRedo.Execute(new DelegateUndoableAction(
            $"{GetActiveScopeLabel()} satır aralığı",
            () =>
            {
                foreach (var b in targets) b.LineHeightMultiplier = Math.Clamp(Math.Round(b.LineHeightMultiplier + delta, 2), 1.08, 2.35);
                InspectorLineHeightLabel.Text = $"{targets[0].LineHeightMultiplier:F2}x";
                TriggerFlowReflowIfEnabled();
                DocCanvas.InvalidateCanvas();
            },
            () =>
            {
                foreach (var b in targets) if (prev.TryGetValue(b.Id, out var old)) b.LineHeightMultiplier = old;
                InspectorLineHeightLabel.Text = $"{targets[0].LineHeightMultiplier:F2}x";
                TriggerFlowReflowIfEnabled();
                DocCanvas.InvalidateCanvas();
            }));
    }

    private void ToggleBold_Click(object sender, RoutedEventArgs e)
    {
        var targets = ResolveTypographyTargetBlocks();
        if (targets.Count == 0) return;
        var prev = targets.ToDictionary(b => b.Id, b => b.IsBold);
        bool nextVal = !targets[0].IsBold;
        _undoRedo.Execute(new DelegateUndoableAction(
            $"{GetActiveScopeLabel()} kalın",
            () => { foreach (var b in targets) b.IsBold = nextVal; DocCanvas.InvalidateCanvas(); },
            () => { foreach (var b in targets) if (prev.TryGetValue(b.Id, out var o)) b.IsBold = o; DocCanvas.InvalidateCanvas(); }));
    }

    private void ToggleItalic_Click(object sender, RoutedEventArgs e)
    {
        var targets = ResolveTypographyTargetBlocks();
        if (targets.Count == 0) return;
        var prev = targets.ToDictionary(b => b.Id, b => b.IsItalic);
        bool nextVal = !targets[0].IsItalic;
        _undoRedo.Execute(new DelegateUndoableAction(
            $"{GetActiveScopeLabel()} italik",
            () => { foreach (var b in targets) b.IsItalic = nextVal; DocCanvas.InvalidateCanvas(); },
            () => { foreach (var b in targets) if (prev.TryGetValue(b.Id, out var o)) b.IsItalic = o; DocCanvas.InvalidateCanvas(); }));
    }

    private void InspectorAlign_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressInspectorEvents || InspectorAlignCombo.SelectedItem is not ComboBoxItem item) return;
        if (!Enum.TryParse<TextBlockAlignment>(item.Tag?.ToString(), out var newAlign)) return;

        var targets = ResolveTypographyTargetBlocks();
        if (targets.Count == 0) return;
        var prev = targets.ToDictionary(b => b.Id, b => b.Alignment);

        _undoRedo.Execute(new DelegateUndoableAction(
            $"{GetActiveScopeLabel()} hizalama → {newAlign}",
            () => { foreach (var b in targets) b.Alignment = newAlign; DocCanvas.InvalidateCanvas(); },
            () => { foreach (var b in targets) if (prev.TryGetValue(b.Id, out var o)) b.Alignment = o; DocCanvas.InvalidateCanvas(); }));
    }

    private void TextColorSwatch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string hex) return;
        var targets = ResolveTypographyTargetBlocks();
        if (targets.Count == 0) return;
        var prev = targets.ToDictionary(b => b.Id, b => b.TextColorHex);

        _undoRedo.Execute(new DelegateUndoableAction(
            $"{GetActiveScopeLabel()} renk → {hex}",
            () => { foreach (var b in targets) b.TextColorHex = hex; DocCanvas.InvalidateCanvas(); },
            () => { foreach (var b in targets) if (prev.TryGetValue(b.Id, out var o)) b.TextColorHex = o; DocCanvas.InvalidateCanvas(); }));
    }

    private void InspectorTransparentBg_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressInspectorEvents || DocCanvas.SelectedBlock == null) return;
        DocCanvas.SelectedBlock.UseTransparentBackground = InspectorTransparentBgCheck.IsChecked == true;
        DocCanvas.InvalidateCanvas();
    }

    private void RevertSelectedBlock_Click(object sender, RoutedEventArgs e)
    {
        var block = DocCanvas.SelectedBlock;
        if (block == null) return;

        var before = block.Clone();
        _undoRedo.Execute(new DelegateUndoableAction(
            "Metin bloğu ilk haline döndürüldü",
            () => { block.RevertToOriginal(); OnCanvasBlockSelected(block); DocCanvas.InvalidateCanvas(); },
            () => { RestoreBlockValues(block, before); OnCanvasBlockSelected(block); DocCanvas.InvalidateCanvas(); }));
    }

    private async void RetranslateSelectedBlock_Click(object sender, RoutedEventArgs e)
    {
        var block = DocCanvas.SelectedBlock;
        if (block == null) return;

        SyncSettingsFromUi();
        try
        {
            var pipeline = _engineManager.CreatePipeline(_settings, _glossaryService, _tmService, BuildGlossaryDictionary());
            var req = new TranslationRequest
            {
                SourceLanguage = _settings.SourceLanguage,
                TargetLanguage = _settings.TargetLanguage,
                Texts = [block.OriginalText],
                EngineName = _settings.PrimaryEngine,
                UseDualStage = _settings.UseDualStage,
                Stage1Engine = _settings.Stage1Engine,
                Stage2Engine = _settings.Stage2Engine,
                Stage1TargetLang = _settings.Stage1TargetLang,
                UseGlossary = _settings.UseGlossary,
                UseTranslationMemory = false
            };

            var res = await Task.Run(() => pipeline.TranslateAsync(req));
            if (res.IsSuccess && res.TranslatedTexts.Count > 0)
            {
                string prevText = block.TranslatedText;
                bool prevFlag = block.IsTranslated;
                string nextText = res.TranslatedTexts[0];

                _undoRedo.Execute(new DelegateUndoableAction(
                    "Tek blok yeniden çevrildi",
                    () =>
                    {
                        block.TranslatedText = nextText;
                        block.IsTranslated = true;
                        block.ShowOriginalInstead = false;
                        OnCanvasBlockSelected(block);
                        TriggerFlowReflowIfEnabled();
                        DocCanvas.InvalidateCanvas();
                    },
                    () =>
                    {
                        block.TranslatedText = prevText;
                        block.IsTranslated = prevFlag;
                        OnCanvasBlockSelected(block);
                        TriggerFlowReflowIfEnabled();
                        DocCanvas.InvalidateCanvas();
                    }));

                LogLine($"[RETRANSLATE OK] Motor={res.EngineUsed}");
            }
        }
        catch (Exception ex)
        {
            LogLine($"[ERR] Blok yeniden çevrilemedi: {ex.Message}");
        }
    }

    // ==================== TRANSLATE PAGE / WHOLE DOCUMENT IN STUDIO ====================

    private async void TranslateCurrentPage_Click(object sender, RoutedEventArgs e)
    {
        if (_activeProject == null) return;
        await TranslateActiveProjectAsync(onlyPageIndex: DocCanvas.CurrentPageIndex);
    }

    private async void TranslateWholeDocument_Click(object sender, RoutedEventArgs e)
    {
        if (_activeProject == null) return;
        await TranslateActiveProjectAsync(onlyPageIndex: null);
    }

    private async Task TranslateActiveProjectAsync(int? onlyPageIndex)
    {
        if (_activeProject == null) return;
        if (_activeProject.IsSubtitleProject)
        {
            await TranslateSubtitleCuesAsync(onlySelected: false);
            return;
        }

        SyncSettingsFromUi();
        var activeLayoutMode = GetActivePdfLayoutMode();
        _documentRouter.PdfProcessor.LayoutMode = activeLayoutMode;
        _documentRouter.PdfProcessor.EnableTypographyFitting = _settings.EnableTypographyFitting;
        DocCanvas.SetLayoutMode(activeLayoutMode == PdfLayoutMode.CoordinateFit);
        TranslateCurrentPageBtn.IsEnabled = false;
        TranslateWholeDocBtn.IsEnabled = false;
        EditorTranslateProgress.Visibility = Visibility.Visible;
        EditorTranslateProgress.Value = 5;

        try
        {
            var pipeline = _engineManager.CreatePipeline(_settings, _glossaryService, _tmService, BuildGlossaryDictionary());
            var req = new TranslationRequest
            {
                SourceLanguage = _settings.SourceLanguage,
                TargetLanguage = _settings.TargetLanguage,
                EngineName = _settings.PrimaryEngine,
                UseDualStage = _settings.UseDualStage,
                Stage1Engine = _settings.Stage1Engine,
                Stage2Engine = _settings.Stage2Engine,
                Stage1TargetLang = _settings.Stage1TargetLang,
                UseGlossary = _settings.UseGlossary,
                UseTranslationMemory = _settings.UseTranslationMemory
            };

            var progress = new Progress<float>(p => EditorTranslateProgress.Value = Math.Round(p * 100.0, 1));
            await Task.Run(() => _documentRouter.PdfProcessor.TranslateProjectAsync(_activeProject, req, pipeline, progress, CancellationToken.None, onlyPageIndex));

            ViewTranslatedRadio.IsChecked = true;
            DocCanvas.SetViewMode(CanvasViewMode.Translated);
            DocCanvas.InvalidateOverlayCaches();
            RebuildThumbnailsAndAssets();
            RefreshPageElementsList(DocCanvas.CurrentPageIndex);
            RefreshSnapshotsList();

            if (DocCanvas.SelectedBlock != null) OnCanvasBlockSelected(DocCanvas.SelectedBlock);
            RecordActiveTabInLibrary(saveBdocToDisk: true);
            RefreshTmDbStats();

            LogLine(onlyPageIndex.HasValue
                ? $"[STUDIO OK] Sayfa {onlyPageIndex.Value + 1} çevrildi (Toplam {_activeProject.Pages.Count} sayfa)."
                : $"[STUDIO OK] Tüm belge çevrildi (Toplam {_activeProject.Pages.Count} sayfa).");
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Çeviri hatası:\n{ex.Message}", "BabilGemLN", MessageBoxButton.OK, MessageBoxImage.Error);
            LogLine($"[ERR] Stüdyo çevirisi başarısız: {ex.Message}");
        }
        finally
        {
            TranslateCurrentPageBtn.IsEnabled = true;
            TranslateWholeDocBtn.IsEnabled = true;
            EditorTranslateProgress.Visibility = Visibility.Collapsed;
        }
    }

    // ==================== DEDICATED SUBTITLE STUDIO (.ASS / .SSA / .SRT / .VTT) ====================

    private void RefreshSubtitleCuesFromActiveProject()
    {
        _allSubtitleCues.Clear();
        FilteredSubtitleCues.Clear();

        if (_activeProject == null || !_activeProject.IsSubtitleProject) return;

        SubtitleFormatBadge.Text = _activeProject.SourceExtension.TrimStart('.').ToUpperInvariant();
        foreach (var block in _activeProject.Pages.SelectMany(p => p.TextBlocks))
        {
            _allSubtitleCues.Add(new SubtitleCueRow { Block = block });
        }

        ApplySubtitleFilter();
        UpdateSubtitleStatsLabel();
        ClearSubtitleSelectedCueEditor();
    }

    private void ApplySubtitleFilter()
    {
        if (!IsInitialized || SubtitleSearchBox == null || SubtitleOnlyUntranslatedCheck == null) return;

        string query = SubtitleSearchBox.Text?.Trim() ?? string.Empty;
        bool onlyUntranslated = SubtitleOnlyUntranslatedCheck.IsChecked == true;

        FilteredSubtitleCues.Clear();
        foreach (var row in _allSubtitleCues)
        {
            if (onlyUntranslated && row.IsTranslated) continue;

            if (!string.IsNullOrEmpty(query))
            {
                bool match = row.OriginalSingleLine.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                             row.TranslatedSingleLine.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                             row.StyleLabel.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                             row.Timing.Contains(query, StringComparison.OrdinalIgnoreCase);
                if (!match) continue;
            }

            FilteredSubtitleCues.Add(row);
        }
    }

    private void UpdateSubtitleStatsLabel()
    {
        int total = _allSubtitleCues.Count;
        int translated = _allSubtitleCues.Count(r => r.IsTranslated);
        int pct = total > 0 ? (int)Math.Round(translated * 100.0 / total) : 0;
        SubtitleStatsLabel.Text = $"{translated} / {total} {_uiLocalization.T("satır çevrildi")} (%{pct})";
    }

    private void ClearSubtitleSelectedCueEditor()
    {
        _suppressSubtitleEditorEvents = true;
        SubtitleSelectedMetaText.Text = _uiLocalization.T("Düzenlemek için listeden bir altyazı satırı seçin");
        SubtitleCueOrigBox.Text = string.Empty;
        SubtitleCueTransBox.Text = string.Empty;
        SubtitleCueTransBox.IsEnabled = false;
        SubtitleRetranslateCueBtn.IsEnabled = false;
        SubtitleRevertCueBtn.IsEnabled = false;
        _suppressSubtitleEditorEvents = false;
    }

    private void SubtitleFilter_Changed(object sender, RoutedEventArgs e)
    {
        ApplySubtitleFilter();
    }

    private void SubtitleCueListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SubtitleCueListBox.SelectedItem is not SubtitleCueRow row)
        {
            ClearSubtitleSelectedCueEditor();
            return;
        }

        _suppressSubtitleEditorEvents = true;
        string tagNote = row.HasProtectedTags ? "  •  Etiketler korunuyor" : string.Empty;
        string actorNote = !string.IsNullOrWhiteSpace(row.ActorLabel) ? $"  •  {row.ActorLabel}" : string.Empty;
        SubtitleSelectedMetaText.Text = $"#{row.Index}  •  {row.Timing}  •  {row.StyleLabel}{actorNote}{tagNote}";
        SubtitleCueOrigBox.Text = row.Block.OriginalText;
        SubtitleCueTransBox.Text = row.IsTranslated ? row.Block.TranslatedText : string.Empty;
        SubtitleCueTransBox.IsEnabled = true;
        SubtitleRetranslateCueBtn.IsEnabled = true;
        SubtitleRevertCueBtn.IsEnabled = true;
        _suppressSubtitleEditorEvents = false;
    }

    private void SubtitleCueTransBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressSubtitleEditorEvents || _activeProject == null || !_activeProject.IsSubtitleProject) return;
        if (SubtitleCueListBox.SelectedItem is not SubtitleCueRow row) return;

        bool isAss = _activeProject.SourceExtension.Equals(".ass", StringComparison.OrdinalIgnoreCase) ||
                     _activeProject.SourceExtension.Equals(".ssa", StringComparison.OrdinalIgnoreCase);
        SubtitleProjectService.ApplyManualTranslationEdit(row.Block, SubtitleCueTransBox.Text, isAss);
        row.Refresh();
        UpdateSubtitleStatsLabel();
    }

    private async void TranslateAllSubtitles_Click(object sender, RoutedEventArgs e)
    {
        await TranslateSubtitleCuesAsync(onlySelected: false);
    }

    private async void TranslateSelectedSubtitle_Click(object sender, RoutedEventArgs e)
    {
        await TranslateSubtitleCuesAsync(onlySelected: true);
    }

    private void CancelSubtitleTranslate_Click(object sender, RoutedEventArgs e)
    {
        _subtitleTranslateCts?.Cancel();
        CancelSubtitleTranslateBtn.IsEnabled = false;
        LogLine("[ALTYAZI] Çeviri durduruluyor...");
    }

    private async void SubtitleRetranslateCue_Click(object sender, RoutedEventArgs e)
    {
        await TranslateSubtitleCuesAsync(onlySelected: true);
    }

    private void SubtitleRevertCue_Click(object sender, RoutedEventArgs e)
    {
        if (SubtitleCueListBox.SelectedItem is not SubtitleCueRow row) return;
        row.Block.TranslatedText = string.Empty;
        row.Block.SubtitleTranslatedRawText = string.Empty;
        row.Block.IsTranslated = false;
        row.Block.ShowOriginalInstead = true;
        row.Refresh();

        _suppressSubtitleEditorEvents = true;
        SubtitleCueTransBox.Text = string.Empty;
        _suppressSubtitleEditorEvents = false;
        UpdateSubtitleStatsLabel();
        RecordActiveTabInLibrary(saveBdocToDisk: true);
    }

    private async Task TranslateSubtitleCuesAsync(bool onlySelected)
    {
        if (_activeProject == null || !_activeProject.IsSubtitleProject) return;
        if (_subtitleTranslateCts != null) return;

        List<SubtitleCueRow> targetRows = onlySelected
            ? SubtitleCueListBox.SelectedItems.OfType<SubtitleCueRow>().ToList()
            : _allSubtitleCues.Where(r => !r.IsTranslated).ToList();

        // If user clicked "Translate All" and every cue is already translated, re-translate all cues cleanly.
        if (!onlySelected && targetRows.Count == 0)
        {
            targetRows = _allSubtitleCues.ToList();
        }

        if (targetRows.Count == 0)
        {
            MessageBox.Show("Çevrilecek altyazı satırı seçilmedi.", "BabilGemLN", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        SyncSettingsFromUi();
        _subtitleTranslateCts = new CancellationTokenSource();
        var ct = _subtitleTranslateCts.Token;

        TranslateAllSubtitlesBtn.IsEnabled = false;
        TranslateSelectedSubtitleBtn.IsEnabled = false;
        SubtitleRetranslateCueBtn.IsEnabled = false;
        CancelSubtitleTranslateBtn.Visibility = Visibility.Visible;
        CancelSubtitleTranslateBtn.IsEnabled = true;
        SubtitleTranslateProgress.Visibility = Visibility.Visible;
        SubtitleTranslateProgress.Value = 3;
        EditorTranslateProgress.Visibility = Visibility.Visible;
        EditorTranslateProgress.Value = 3;

        var project = _activeProject;
        try
        {
            var pipeline = _engineManager.CreatePipeline(_settings, _glossaryService, _tmService, BuildGlossaryDictionary());
            var req = new TranslationRequest
            {
                SourceLanguage = _settings.SourceLanguage,
                TargetLanguage = _settings.TargetLanguage,
                EngineName = _settings.PrimaryEngine,
                UseDualStage = _settings.UseDualStage,
                Stage1Engine = _settings.Stage1Engine,
                Stage2Engine = _settings.Stage2Engine,
                Stage1TargetLang = _settings.Stage1TargetLang,
                UseGlossary = _settings.UseGlossary,
                UseTranslationMemory = _settings.UseTranslationMemory
            };

            var targetBlocks = targetRows.Select(r => r.Block).ToList();
            var progress = new Progress<float>(p =>
            {
                double pct = Math.Round(p * 100.0, 1);
                SubtitleTranslateProgress.Value = pct;
                EditorTranslateProgress.Value = pct;
            });

            var rowByBlock = targetRows.ToDictionary(r => r.Block);
            await Task.Run(() =>
                SubtitleProjectService.TranslateSubtitleBlocksAsync(
                    project,
                    targetBlocks,
                    req,
                    pipeline,
                    progress,
                    ct,
                    onBatchCompleted: doneBlocks =>
                    {
                        Dispatcher.BeginInvoke(() =>
                        {
                            foreach (var b in doneBlocks)
                            {
                                if (rowByBlock.TryGetValue(b, out var r)) r.Refresh();
                            }
                            UpdateSubtitleStatsLabel();
                        });
                    }), ct);

            foreach (var row in targetRows)
            {
                row.Refresh();
            }

            if (SubtitleCueListBox.SelectedItem is SubtitleCueRow selRow)
            {
                _suppressSubtitleEditorEvents = true;
                SubtitleCueTransBox.Text = selRow.IsTranslated ? selRow.Block.TranslatedText : string.Empty;
                _suppressSubtitleEditorEvents = false;
            }

            project.CaptureSnapshot(onlySelected ? $"Seçili Altyazı ({targetRows.Count} satır)" : "Altyazı Çevirisi");
            RefreshSnapshotsList();
            UpdateSubtitleStatsLabel();
            if (SubtitleOnlyUntranslatedCheck.IsChecked == true) ApplySubtitleFilter();
            RecordActiveTabInLibrary(saveBdocToDisk: true);
            RefreshTmDbStats();

            LogLine($"[ALTYAZI OK] {targetRows.Count} satır etiketleri korunarak çevrildi ({project.Title}).");
        }
        catch (OperationCanceledException)
        {
            foreach (var row in targetRows) row.Refresh();
            UpdateSubtitleStatsLabel();
            RecordActiveTabInLibrary(saveBdocToDisk: true);
            LogLine("[ALTYAZI] Çeviri kullanıcı tarafından durduruldu (çevrilen satırlar korundu).");
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Altyazı çeviri hatası:\n{ex.Message}", "BabilGemLN", MessageBoxButton.OK, MessageBoxImage.Error);
            LogLine($"[ALTYAZI ERR] {ex.Message}");
        }
        finally
        {
            _subtitleTranslateCts?.Dispose();
            _subtitleTranslateCts = null;
            TranslateAllSubtitlesBtn.IsEnabled = true;
            TranslateSelectedSubtitleBtn.IsEnabled = true;
            SubtitleRetranslateCueBtn.IsEnabled = SubtitleCueListBox.SelectedItem != null;
            CancelSubtitleTranslateBtn.Visibility = Visibility.Collapsed;
            SubtitleTranslateProgress.Visibility = Visibility.Collapsed;
            EditorTranslateProgress.Visibility = Visibility.Collapsed;
        }
    }

    // ==================== IMAGE ELEMENT EXTRACTION & REPLACEMENT ====================

    private void ExtractSelectedImage_Click(object sender, RoutedEventArgs e)
    {
        if (DocCanvas.SelectedImage != null) ExportImageAssetWithDialog(DocCanvas.SelectedImage);
    }

    private void ExportSingleGalleryAsset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is EditableImageElement asset) ExportImageAssetWithDialog(asset);
    }

    private void ExportImageAssetWithDialog(EditableImageElement asset)
    {
        var dlg = new SaveFileDialog
        {
            Title = "Varlığı PNG Olarak Kaydet",
            Filter = "PNG Görsel|*.png",
            FileName = $"sayfa{asset.PageIndex + 1}_{asset.Id}.png"
        };
        if (dlg.ShowDialog() == true)
        {
            RegionInpaintService.ExportAssetToPng(asset, dlg.FileName);
            LogLine($"[ASSET] Dışa aktarıldı: {dlg.FileName}");
        }
    }

    private void ExportAllAssets_Click(object sender, RoutedEventArgs e)
    {
        if (ExtractedAssets.Count == 0)
        {
            MessageBox.Show("Aktif belgede ayıklanacak gömülü görsel bulunamadı.", "BabilGemLN");
            return;
        }

        string dir = Path.Combine(PortableSandboxManager.ExportsDir, $"assets_{DateTime.Now:yyyyMMdd_HHmmss}");
        Directory.CreateDirectory(dir);
        int count = 0;
        foreach (var card in ExtractedAssets)
        {
            string sub = card.Asset.Category == AssetCategory.IconOrLogo ? "icons" : "images";
            string outFile = Path.Combine(dir, sub, $"p{card.Asset.PageIndex + 1}_{card.Asset.Id}.png");
            if (RegionInpaintService.ExportAssetToPng(card.Asset, outFile)) count++;
        }

        LogLine($"[ASSET] {count} varlık klasöre çıkarıldı: {dir}");
        Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
    }

    private void ReplaceSelectedImage_Click(object sender, RoutedEventArgs e)
    {
        var img = DocCanvas.SelectedImage;
        if (img == null) return;

        var dlg = new OpenFileDialog { Title = "Yeni Görsel Seçin", Filter = "Görseller|*.png;*.jpg;*.jpeg;*.webp;*.bmp" };
        if (dlg.ShowDialog() != true) return;

        string newBase64 = Convert.ToBase64String(File.ReadAllBytes(dlg.FileName));
        string? prevBase64 = img.EditedPngBase64;
        bool prevFlag = img.IsReplacedOrEdited;

        _undoRedo.Execute(new DelegateUndoableAction(
            "Gömülü görsel değiştirildi",
            () => { img.EditedPngBase64 = newBase64; img.IsReplacedOrEdited = true; DocCanvas.InvalidateOverlayCaches(); OnCanvasImageSelected(img); },
            () => { img.EditedPngBase64 = prevBase64; img.IsReplacedOrEdited = prevFlag; DocCanvas.InvalidateOverlayCaches(); OnCanvasImageSelected(img); }));
    }

    private void RevertSelectedImage_Click(object sender, RoutedEventArgs e)
    {
        var img = DocCanvas.SelectedImage;
        if (img == null) return;

        string? prevBase64 = img.EditedPngBase64;
        bool prevFlag = img.IsReplacedOrEdited;
        _undoRedo.Execute(new DelegateUndoableAction(
            "Görsel orijinale döndürüldü",
            () => { img.RevertToOriginal(); DocCanvas.InvalidateOverlayCaches(); OnCanvasImageSelected(img); },
            () => { img.EditedPngBase64 = prevBase64; img.IsReplacedOrEdited = prevFlag; DocCanvas.InvalidateOverlayCaches(); OnCanvasImageSelected(img); }));
    }

    // ==================== SNAPSHOTS, UNDO/REDO & EXPORT ====================

    private void TakeSnapshot_Click(object sender, RoutedEventArgs e)
    {
        if (_activeProject == null) return;
        _activeProject.CaptureSnapshot($"Anlık Kayıt #{_activeProject.Snapshots.Count}");
        RefreshSnapshotsList();
        LogLine("[SNAPSHOT] Yeni anlık görüntü kaydedildi.");
    }

    private void RestoreSnapshotButton_Click(object sender, RoutedEventArgs e)
    {
        if (_activeProject == null || sender is not Button btn || btn.Tag is not string snapId) return;
        if (_activeProject.RestoreSnapshot(snapId))
        {
            if (_activeProject.IsSubtitleProject)
            {
                RefreshSubtitleCuesFromActiveProject();
            }
            else
            {
                DocCanvas.LoadProject(_activeProject);
                DocCanvas.SelectBlock(null);
                RefreshPageElementsList(0);
                RebuildThumbnailsAndAssets();
                SyncTypographyInspectorFromActiveScope();
            }
            LogLine("[SNAPSHOT] Seçili anlık görüntüye dönüldü.");
        }
    }

    private void RevertAllToOriginal_Click(object sender, RoutedEventArgs e)
    {
        if (_activeProject == null) return;
        _activeProject.RevertAllToOriginal();
        if (_activeProject.IsSubtitleProject)
        {
            RefreshSubtitleCuesFromActiveProject();
        }
        else
        {
            DocCanvas.LoadProject(_activeProject);
            DocCanvas.SelectBlock(null);
            RefreshPageElementsList(0);
            RebuildThumbnailsAndAssets();
            SyncTypographyInspectorFromActiveScope();
        }
        LogLine("[REVERT] Tüm belge ilk anına (orijinaline) döndürüldü.");
    }

    private void UndoButton_Click(object sender, RoutedEventArgs e) => _undoRedo.Undo();
    private void RedoButton_Click(object sender, RoutedEventArgs e) => _undoRedo.Redo();

    private void RefreshUndoRedoButtons()
    {
        UndoBtn.IsEnabled = _undoRedo.CanUndo;
        RedoBtn.IsEnabled = _undoRedo.CanRedo;
        UndoBtn.ToolTip = _undoRedo.CanUndo ? $"Geri Al: {_undoRedo.NextUndoDescription} (Ctrl+Z)" : "Geri Al (Ctrl+Z)";
        RedoBtn.ToolTip = _undoRedo.CanRedo ? $"İleri Al: {_undoRedo.NextRedoDescription} (Ctrl+Y)" : "İleri Al (Ctrl+Y)";
    }

    private void SaveProjectButton_Click(object sender, RoutedEventArgs e)
    {
        if (_activeProject == null || _activeTab == null) return;
        var dlg = new SaveFileDialog
        {
            Title = "Düzenlenebilir BabilDoc Projesi Kaydet",
            InitialDirectory = PortableSandboxManager.ProjectsDir,
            Filter = "BabilDoc Projesi|*.bdoc",
            FileName = Path.GetFileNameWithoutExtension(_activeProject.Title) + ".bdoc"
        };
        if (dlg.ShowDialog() == true)
        {
            _activeProject.SaveAsBdoc(dlg.FileName);
            _activeTab.BdocPath = dlg.FileName;
            _sessionStore.RecordRecentProject(dlg.FileName, _activeProject.Title, _activeProject.SourcePath);
            LogLine($"[SAVE] Proje kaydedildi: {dlg.FileName}");
        }
    }

    private void ExportActiveDocument_Click(object sender, RoutedEventArgs e)
    {
        if (_activeProject == null) return;
        SyncSettingsFromUi();

        string baseName = Path.GetFileNameWithoutExtension(_activeProject.Title) + $"_{_settings.TargetLanguage}";

        if (_activeProject.IsSubtitleProject)
        {
            string srcExt = _activeProject.SourceExtension.ToLowerInvariant();
            string subFilter = srcExt switch
            {
                ".ass" or ".ssa" => "Advanced SubStation Alpha (*.ass)|*.ass|SubRip Altyazı (*.srt)|*.srt|WebVTT Altyazı (*.vtt)|*.vtt|Düz Metin (*.txt)|*.txt",
                ".vtt" => "WebVTT Altyazı (*.vtt)|*.vtt|SubRip Altyazı (*.srt)|*.srt|Advanced SubStation Alpha (*.ass)|*.ass|Düz Metin (*.txt)|*.txt",
                _ => "SubRip Altyazı (*.srt)|*.srt|Advanced SubStation Alpha (*.ass)|*.ass|WebVTT Altyazı (*.vtt)|*.vtt|Düz Metin (*.txt)|*.txt"
            };

            var subDlg = new SaveFileDialog
            {
                Title = "Altyazıyı Dışa Aktar (.ass / .srt / .vtt / .txt)",
                InitialDirectory = PortableSandboxManager.ExportsDir,
                Filter = subFilter,
                FileName = baseName
            };

            if (subDlg.ShowDialog() != true) return;

            try
            {
                SubtitleProjectService.ExportSubtitleProject(_activeProject, subDlg.FileName);
                long outSize = File.Exists(subDlg.FileName) ? new FileInfo(subDlg.FileName).Length : 0;
                LogLine($"[ALTYAZI EXPORT OK] Kaydedildi ({FormatFileSize(outSize)}): {subDlg.FileName}");
                Process.Start(new ProcessStartInfo { FileName = Path.GetDirectoryName(subDlg.FileName) ?? subDlg.FileName, UseShellExecute = true });
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Altyazı dışa aktarma hatası:\n{ex.Message}", "BabilGemLN", MessageBoxButton.OK, MessageBoxImage.Error);
                LogLine($"[EXPORT ERR] {ex.Message}");
            }
            return;
        }

        var activeMode = GetActivePdfLayoutMode();
        var compression = BuildActiveCompressionOptions();
        string pdfModeLabel = activeMode == PdfLayoutMode.FlowBook
            ? "Temiz Akışlı PDF — Kitap Formatı (*.pdf)|*.pdf"
            : "Koordinat / Sabit Kutu PDF (*.pdf)|*.pdf";

        var dlg = new SaveFileDialog
        {
            Title = "Belgeyi Dışa Aktar (PDF / Word DOCX / EPUB 3 / HTML5 / MD / TXT)",
            InitialDirectory = PortableSandboxManager.ExportsDir,
            Filter = $"{pdfModeLabel}|Çift Dilli (Bilingual) PDF (*.pdf)|*.pdf|Düzenlenebilir Word Belgesi (*.docx)|*.docx|E-Kitap — EPUB 3 (*.epub)|*.epub|HTML5 Web Kitap (*.html)|*.html|Markdown (*.md)|*.md|Düz Metin (*.txt)|*.txt",
            FileName = baseName
        };

        if (dlg.ShowDialog() != true) return;

        try
        {
            string ext = Path.GetExtension(dlg.FileName).ToLowerInvariant();
            _documentRouter.PdfProcessor.LayoutMode = activeMode;
            _documentRouter.PdfProcessor.EnableTypographyFitting = _settings.EnableTypographyFitting;

            if (dlg.FilterIndex == 3 || ext == ".docx")
            {
                _documentRouter.PdfProcessor.ExportProjectToDocx(_activeProject, dlg.FileName, compression);
            }
            else if (dlg.FilterIndex == 4 || ext == ".epub")
            {
                _documentRouter.PdfProcessor.ExportProjectToEpub(_activeProject, dlg.FileName, compression);
            }
            else if (dlg.FilterIndex == 5 || ext == ".html" || ext == ".htm")
            {
                FlowDocumentConverter.ExportToHtml(_activeProject, dlg.FileName, compression);
            }
            else if (dlg.FilterIndex == 6 || ext == ".md")
            {
                FlowDocumentConverter.ExportToMarkdown(_activeProject, dlg.FileName);
            }
            else if (dlg.FilterIndex == 7 || ext == ".txt")
            {
                FlowDocumentConverter.ExportToPlainText(_activeProject, dlg.FileName);
            }
            else
            {
                bool bilingual = dlg.FilterIndex == 2 || _settings.GenerateBilingualPdf;
                _documentRouter.PdfProcessor.ExportProjectToPdf(_activeProject, dlg.FileName, bilingual, activeMode, compression);
            }

            long outSize = File.Exists(dlg.FileName) ? new FileInfo(dlg.FileName).Length : 0;
            string compNote = compression.EnableCompression ? " • Sıkıştırılmış" : string.Empty;
            LogLine($"[EXPORT OK] Kaydedildi ({FormatFileSize(outSize)}{compNote}): {dlg.FileName}");
            Process.Start(new ProcessStartInfo { FileName = dlg.FileName, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Dışa aktarma hatası:\n{ex.Message}", "BabilGemLN", MessageBoxButton.OK, MessageBoxImage.Error);
            LogLine($"[EXPORT ERR] {ex.Message}");
        }
    }

    // ==================== NAVIGATION, ANIMATIONS & SETUP FILTERS ====================

    private void ComponentFilter_Click(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton rb && rb.Tag is string tag)
        {
            _activeComponentFilter = tag;
            ApplyComponentFilter();
        }
    }

    private void ApplyComponentFilter()
    {
        FilteredComponentRows.Clear();
        foreach (var row in ComponentRows)
        {
            bool match = _activeComponentFilter switch
            {
                "Runtime" => string.Equals(row.Category, "Runtime", StringComparison.OrdinalIgnoreCase),
                "Vision" => row.Key.Contains("ocr", StringComparison.OrdinalIgnoreCase) ||
                            row.Key.Contains("aot", StringComparison.OrdinalIgnoreCase) ||
                            row.Key.Contains("lama", StringComparison.OrdinalIgnoreCase),
                "LLM" => row.Key.EndsWith("-gguf", StringComparison.OrdinalIgnoreCase),
                _ => true
            };
            if (match) FilteredComponentRows.Add(row);
        }
    }

    private void NavRail_Click(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton rb && rb.Tag is string viewKey) SwitchMainView(viewKey);
    }

    private void JumpToBatch_Click(object sender, RoutedEventArgs e)
    {
        NavBatchBtn.IsChecked = true;
        SwitchMainView("batch");
    }

    private void JumpToLibrary_Click(object sender, RoutedEventArgs e)
    {
        RefreshRecentProjectsList();
        NavLibraryBtn.IsChecked = true;
        SwitchMainView("library");
    }

    private void SwitchMainView(string viewKey)
    {
        if (viewKey == "library") RefreshRecentProjectsList();
        if (viewKey == "convert" && string.IsNullOrWhiteSpace(ConvertSourcePathBox.Text) && _activeProject != null)
        {
            UseActiveDocForConvert_Click(this, new RoutedEventArgs());
        }
        EditorView.Visibility = viewKey == "editor" ? Visibility.Visible : Visibility.Collapsed;
        LibraryView.Visibility = viewKey == "library" ? Visibility.Visible : Visibility.Collapsed;
        BatchView.Visibility = viewKey == "batch" ? Visibility.Visible : Visibility.Collapsed;
        ConverterView.Visibility = viewKey == "convert" ? Visibility.Visible : Visibility.Collapsed;
        AssetsView.Visibility = viewKey == "assets" ? Visibility.Visible : Visibility.Collapsed;
        SetupView.Visibility = viewKey == "setup" ? Visibility.Visible : Visibility.Collapsed;
        SettingsView.Visibility = viewKey == "settings" ? Visibility.Visible : Visibility.Collapsed;
        ConsoleView.Visibility = viewKey == "console" ? Visibility.Visible : Visibility.Collapsed;

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        ContentHost.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
        ContentSlideTransform.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty,
            new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(190)) { EasingFunction = ease });
    }

    private void ViewModeRadio_Click(object sender, RoutedEventArgs e)
    {
        if (ViewOriginalRadio.IsChecked == true) DocCanvas.SetViewMode(CanvasViewMode.Original);
        else if (ViewSplitRadio.IsChecked == true) DocCanvas.SetViewMode(CanvasViewMode.SideBySide);
        else DocCanvas.SetViewMode(CanvasViewMode.Translated);
    }

    private void CanvasTool_Click(object sender, RoutedEventArgs e) =>
        DocCanvas.SetToolMode(ToolInpaintRadio.IsChecked == true ? CanvasToolMode.MarqueeInpaint : CanvasToolMode.SelectAndEdit);

    private void LeftRailTab_Click(object sender, RoutedEventArgs e)
    {
        bool showPages = LeftPagesTab.IsChecked == true;
        ThumbnailsList.Visibility = showPages ? Visibility.Visible : Visibility.Collapsed;
        ElementsList.Visibility = showPages ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ThumbnailsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ThumbnailsList.SelectedItem is PageThumbnailItem item) DocCanvas.ScrollToPage(item.PageIndex);
    }

    private void ElementsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ElementsList.SelectedItem is PageElementItem item)
        {
            if (item.TextBlock != null) DocCanvas.SelectBlock(item.TextBlock, scrollIntoView: true);
            else if (item.ImageElement != null) DocCanvas.SelectImage(item.ImageElement, scrollIntoView: true);
        }
    }

    private void PrevPage_Click(object sender, RoutedEventArgs e) => DocCanvas.ScrollToPage(Math.Max(0, DocCanvas.CurrentPageIndex - 1));
    private void NextPage_Click(object sender, RoutedEventArgs e)
    {
        if (_activeProject != null)
            DocCanvas.ScrollToPage(Math.Min(_activeProject.Pages.Count - 1, DocCanvas.CurrentPageIndex + 1));
    }
    private void ZoomIn_Click(object sender, RoutedEventArgs e) => DocCanvas.SetZoom(DocCanvas.Zoom * 1.15f);
    private void ZoomOut_Click(object sender, RoutedEventArgs e) => DocCanvas.SetZoom(DocCanvas.Zoom * 0.87f);
    private void ZoomFit_Click(object sender, RoutedEventArgs e) => DocCanvas.FitWidth();

    private void EditorQuickConfig_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressInspectorEvents) return;
        _suppressInspectorEvents = true;
        PrimaryEngineCombo.SelectedValue = EditorEngineCombo.SelectedValue;
        SourceLangCombo.SelectedValue = EditorSrcLangCombo.SelectedValue;
        TargetLangCombo.SelectedValue = EditorTgtLangCombo.SelectedValue;
        _suppressInspectorEvents = false;
        SyncSettingsFromUi();
    }

    // ==================== FILE DIALOGS, DRAG-DROP & BATCH QUEUE ====================

    private void OpenDocumentButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Belge veya BabilDoc Projesi Seçin",
            Multiselect = true,
            Filter = "Tüm Desteklenenler|*.pdf;*.epub;*.bdoc;*.docx;*.pptx;*.xlsx;*.html;*.htm;*.ass;*.ssa;*.srt;*.vtt;*.txt;*.md|PDF & EPUB Kitaplar|*.pdf;*.epub|BabilGemLN Projesi|*.bdoc|Altyazılar|*.ass;*.ssa;*.srt;*.vtt|Tüm Dosyalar|*.*"
        };

        if (dialog.ShowDialog() == true)
        {
            foreach (string file in dialog.FileNames)
            {
                OpenDocumentIntoStudio(file);
            }
        }
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            if (ConverterView.Visibility == Visibility.Visible)
            {
                LoadConvertSourceFile(files[0]);
            }
            else if (EditorView.Visibility == Visibility.Visible)
            {
                foreach (string f in files.Where(f => _documentRouter.IsSupported(f)))
                {
                    OpenDocumentIntoStudio(f);
                }
            }
            else
            {
                AddFilesToQueue(files);
            }
        }
    }

    private void AddFilesToQueue(IEnumerable<string> paths)
    {
        foreach (string path in paths)
        {
            if (File.Exists(path) && _documentRouter.IsSupported(path))
            {
                if (!QueueItems.Any(q => string.Equals(q.SourcePath, path, StringComparison.OrdinalIgnoreCase)))
                {
                    QueueItems.Add(new DocumentQueueItem { SourcePath = path });
                    LogLine($"[QUEUE] Eklendi: {Path.GetFileName(path)}");
                }
            }
        }
        PersistQueueState();
    }

    private void AddFilesButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Kuyruğa Belge Ekle",
            Multiselect = true,
            Filter = "Desteklenen Belgeler|*.pdf;*.docx;*.pptx;*.xlsx;*.ass;*.ssa;*.srt;*.vtt;*.txt;*.md|Tüm Dosyalar|*.*"
        };
        if (dialog.ShowDialog() == true) AddFilesToQueue(dialog.FileNames);
    }

    private void OpenQueueSelectionInStudio_Click(object sender, RoutedEventArgs e)
    {
        if (QueueGrid.SelectedItem is DocumentQueueItem item)
        {
            string target = !string.IsNullOrWhiteSpace(item.OutputPath) && File.Exists(item.OutputPath)
                ? item.OutputPath
                : item.SourcePath;
            NavEditorBtn.IsChecked = true;
            OpenDocumentIntoStudio(target);
        }
    }

    private void RemoveSelectedFileButton_Click(object sender, RoutedEventArgs e)
    {
        if (QueueGrid.SelectedItem is DocumentQueueItem item)
        {
            QueueItems.Remove(item);
            PersistQueueState();
        }
    }

    private void ClearQueueButton_Click(object sender, RoutedEventArgs e)
    {
        QueueItems.Clear();
        PersistQueueState();
    }

    private void DualStageCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (DualStagePanel != null) DualStagePanel.Visibility = DualStageCheck.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void StartBatchButton_Click(object sender, RoutedEventArgs e)
    {
        if (QueueItems.Count == 0)
        {
            MessageBox.Show("Lütfen önce kuyruğa en az bir belge ekleyin.", "BabilGemLN");
            return;
        }

        SyncSettingsFromUi();
        StartBatchButton.IsEnabled = false;
        CancelBatchButton.IsEnabled = true;
        _batchCts = new CancellationTokenSource();
        var ct = _batchCts.Token;

        try
        {
            var pipeline = _engineManager.CreatePipeline(_settings, _glossaryService, _tmService, BuildGlossaryDictionary());
            int total = QueueItems.Count;
            int completed = 0;

            foreach (var item in QueueItems.ToList())
            {
                ct.ThrowIfCancellationRequested();
                item.Status = "Çevriliyor...";
                item.Progress = 2;
                OverallStatusText.Text = $"İşleniyor ({completed + 1}/{total}): {item.FileName}";

                var req = new TranslationRequest
                {
                    SourceLanguage = _settings.SourceLanguage,
                    TargetLanguage = _settings.TargetLanguage,
                    EngineName = _settings.PrimaryEngine,
                    UseDualStage = _settings.UseDualStage,
                    Stage1Engine = _settings.Stage1Engine,
                    Stage2Engine = _settings.Stage2Engine,
                    Stage1TargetLang = _settings.Stage1TargetLang,
                    UseGlossary = _settings.UseGlossary,
                    UseTranslationMemory = _settings.UseTranslationMemory
                };

                var fileProgress = new Progress<float>(p =>
                {
                    item.Progress = Math.Round(p * 100.0, 1);
                    item.Status = $"Çevriliyor (%{item.Progress:F0})";
                });

                try
                {
                    var (ok, outPath) = await Task.Run(() =>
                        _documentRouter.ProcessFileAsync(item.SourcePath, null, req, pipeline, _settings, fileProgress, ct), ct);
                    item.OutputPath = outPath;
                    item.Progress = ok ? 100 : item.Progress;
                    item.Status = ok ? "Tamamlandı" : "Başarısız";
                    LogLine(ok ? $"[DOC OK] {outPath}" : $"[DOC ERR] {item.FileName}");
                }
                catch (OperationCanceledException)
                {
                    item.Status = "İptal Edildi";
                    throw;
                }
                catch (Exception ex)
                {
                    item.Status = $"Hata: {ex.Message}";
                    LogLine($"[DOC ERR] {item.FileName}: {ex.Message}");
                }

                completed++;
                OverallProgressBar.Value = Math.Round((double)completed / total * 100.0, 1);
                PersistQueueState();
            }

            OverallStatusText.Text = $"Tamamlandı ({completed}/{total} belge).";
        }
        catch (OperationCanceledException)
        {
            OverallStatusText.Text = "Kullanıcı tarafından durduruldu.";
        }
        finally
        {
            StartBatchButton.IsEnabled = true;
            CancelBatchButton.IsEnabled = false;
            _batchCts?.Dispose();
            _batchCts = null;
        }
    }

    private void CancelBatchButton_Click(object sender, RoutedEventArgs e) => _batchCts?.Cancel();

    // ==================== SETUP, THEMES, SETTINGS & CONSOLE ====================

    private async void QuickInstallPdfium_Click(object sender, RoutedEventArgs e)
    {
        var row = ComponentRows.FirstOrDefault(r => r.Key == "pdfium-win64");
        if (row == null) return;
        NavSetupBtn.IsChecked = true;
        SwitchMainView("setup");
        await InstallComponentRowAsync(row);
        if (_activeProject != null && DocCanvas.IsNativePdfiumAvailable)
        {
            PdfiumHintBanner.Visibility = Visibility.Collapsed;
            DocCanvas.LoadProject(_activeProject);
            RebuildThumbnailsAndAssets();
        }
    }

    private async void DownloadComponentButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is ComponentDownloadRow row && !row.IsDownloading)
        {
            btn.IsEnabled = false;
            try { await InstallComponentRowAsync(row); }
            finally { btn.IsEnabled = true; }
        }
    }

    private async Task InstallComponentRowAsync(ComponentDownloadRow row)
    {
        row.IsDownloading = true;
        row.StatusText = "Bağlanıyor...";
        LogLine($"[SETUP] İndirme başladı: {row.Title}");

        var progress = new Progress<DownloadTelemetryItem>(t =>
        {
            row.ProgressPercent = t.ProgressPercentage;
            row.StatusText = t.StageStatus;
            row.SpeedText = t.SpeedMBps > 0 ? $"{t.SpeedMBps:F2} MB/s" : "-";
            row.EtaText = t.EstimatedTimeRemaining is { } eta && eta > TimeSpan.Zero ? eta.ToString(@"mm\:ss") : "-";
        });

        try
        {
            bool ok = await Task.Run(() => _componentInstaller.InstallAsync(row.Manifest, progress));
            row.IsDownloading = false;
            row.RefreshStatus();
            RefreshLocalModelsList();
            LogLine(ok ? $"[SETUP OK] Kuruldu: {row.Title}" : $"[SETUP WARN] Doğrulanamadı: {row.Title}");
        }
        catch (Exception ex)
        {
            row.IsDownloading = false;
            row.StatusText = $"Hata: {ex.Message}";
            LogLine($"[SETUP ERR] {row.Title}: {ex.Message}");
        }
    }

    private void CycleThemeButton_Click(object sender, RoutedEventArgs e)
    {
        _themeIndex = (_themeIndex + 1) % BabilThemeManager.Presets.Count;
        var preset = BabilThemeManager.Presets[_themeIndex];
        BabilThemeManager.ApplyPreset(preset.Key);
        DocCanvas.InvalidateCanvas();
        LogLine($"[THEME] Tema değiştirildi: {preset.DisplayName}");
    }

    private void SelectThemePreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string key)
        {
            BabilThemeManager.ApplyPreset(key);
            DocCanvas.InvalidateCanvas();
            LogLine($"[THEME] Aktif tema: {key}");
        }
    }

    private async void QuickTestButton_Click(object sender, RoutedEventArgs e)
    {
        string input = QuickInputBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(input)) return;

        SyncSettingsFromUi();
        QuickTestButton.IsEnabled = false;
        QuickOutputBox.Text = "Çevriliyor...";

        try
        {
            var pipeline = _engineManager.CreatePipeline(_settings, _glossaryService, _tmService, BuildGlossaryDictionary());
            var req = new TranslationRequest
            {
                SourceLanguage = _settings.SourceLanguage,
                TargetLanguage = _settings.TargetLanguage,
                Texts = [input],
                EngineName = _settings.PrimaryEngine,
                UseDualStage = _settings.UseDualStage,
                Stage1Engine = _settings.Stage1Engine,
                Stage2Engine = _settings.Stage2Engine,
                Stage1TargetLang = _settings.Stage1TargetLang,
                UseGlossary = _settings.UseGlossary,
                UseTranslationMemory = false
            };

            var res = await Task.Run(() => pipeline.TranslateAsync(req));
            QuickOutputBox.Text = res.IsSuccess && res.TranslatedTexts.Count > 0 ? res.TranslatedTexts[0] : $"Hata: {res.ErrorMessage}";
            LogLine($"[TEST] Motor={res.EngineUsed}, Süre={res.ElapsedMilliseconds:F0} ms");
        }
        catch (Exception ex)
        {
            QuickOutputBox.Text = $"Hata: {ex.Message}";
        }
        finally
        {
            QuickTestButton.IsEnabled = true;
        }
    }

    private void BrowseExternalModels_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Paylaşılan Model Klasörünü Seçin" };
        if (dialog.ShowDialog() == true)
        {
            ExternalModelsDirBox.Text = dialog.FolderName;
            SyncSettingsFromUi();
            RefreshEnvironmentDisplay();
        }
    }

    private void RefreshComponentsButton_Click(object sender, RoutedEventArgs e)
    {
        SyncSettingsFromUi();
        RefreshEnvironmentDisplay();
    }

    private void BrowseCustomBrowser_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "chrome.exe veya msedge.exe Seçin", Filter = "Çalıştırılabilir|*.exe" };
        if (dialog.ShowDialog() == true)
        {
            CustomBrowserPathBox.Text = dialog.FileName;
            BrowserPrefCombo.SelectedValue = "custom";
            SyncSettingsFromUi();
            RefreshEnvironmentDisplay();
        }
    }

    private void AddGlossaryButton_Click(object sender, RoutedEventArgs e)
    {
        string src = GlossarySourceBox.Text.Trim();
        string tgt = GlossaryTargetBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(src) || string.IsNullOrWhiteSpace(tgt)) return;
        GlossaryItems.Add(new GlossaryEntry { SourceTerm = src, TargetTerm = tgt });
        _settingsService.SaveGlossary(GlossaryItems);
        GlossarySourceBox.Clear();
        GlossaryTargetBox.Clear();
    }

    private void DeleteGlossaryButton_Click(object sender, RoutedEventArgs e)
    {
        if (GlossaryGrid.SelectedItem is GlossaryEntry selected)
        {
            GlossaryItems.Remove(selected);
            _settingsService.SaveGlossary(GlossaryItems);
        }
    }

    private void RefreshLocalModelsButton_Click(object sender, RoutedEventArgs e) => RefreshLocalModelsList();
    private void SaveSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        SyncSettingsFromUi();
        RefreshEnvironmentDisplay();
        LogLine("[CONFIG] Taşınabilir ayarlar kaydedildi.");
    }

    private void BackupSessionDb_Click(object sender, RoutedEventArgs e)
    {
        SaveSessionAndBackup();
        LogLine("[BACKUP] SQLite oturum ve proje yedeği oluşturuldu.");
    }

    private void ClearTranslationDb_Click(object sender, RoutedEventArgs e)
    {
        var confirm = MessageBox.Show(
            "SQLite çeviri veritabanındaki tüm kayıtlı çeviriler temizlensin mi?",
            "BabilGemLN",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm == MessageBoxResult.Yes)
        {
            _tmService.ClearAll();
            RefreshTmDbStats();
            LogLine("[DB] Çeviri veritabanı temizlendi.");
        }
    }

    private async void UiLanguageCombo_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressInspectorEvents) return;
        string lang = UiLanguageCombo.SelectedValue as string ?? "tr";
        _settings.UiLanguage = lang;
        _settingsService.Save(_settings);
        await ApplyUiLanguageAsync(lang, forceRetranslate: false);
    }

    private async void RetranslateUiButton_Click(object sender, RoutedEventArgs e)
    {
        string lang = UiLanguageCombo.SelectedValue as string ?? _settings.UiLanguage;
        if (string.IsNullOrWhiteSpace(lang) || string.Equals(lang, "tr", StringComparison.OrdinalIgnoreCase))
        {
            lang = "en";
            _suppressInspectorEvents = true;
            UiLanguageCombo.SelectedValue = "en";
            _suppressInspectorEvents = false;
        }
        _settings.UiLanguage = lang;
        _settingsService.Save(_settings);
        await ApplyUiLanguageAsync(lang, forceRetranslate: true);
    }

    private async Task ApplyUiLanguageAsync(string lang, bool forceRetranslate)
    {
        bool isTurkish = string.Equals(lang, "tr", StringComparison.OrdinalIgnoreCase);

        if (isTurkish)
        {
            _uiLocalization.RestoreTurkish();
            MachineTranslationNoticeText.Visibility = Visibility.Collapsed;
            RefreshLocalizedDynamicCollections();
            LogLine("[UI] Arayüz dili Türkçe olarak ayarlandı.");
            return;
        }

        RetranslateUiBtn.IsEnabled = false;
        MachineTranslationNoticeText.Visibility = Visibility.Visible;
        MachineTranslationNoticeText.Text = "...";

        try
        {
            string uiEngineKey = _settings.PrimaryEngine;
            var pipeline = _engineManager.CreatePipeline(_settings, _glossaryService, _tmService, null);
            var extraDynamic = ComponentRows.Select(r => r.Manifest.Description).ToList();

            string chainNote = string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase) ? "TR → EN" : $"TR → EN → {lang.ToUpperInvariant()}";
            LogLine($"[UI] Arayüz çevriliyor ({chainNote})...");

            await _uiLocalization.ApplyLanguageAsync(this, lang, pipeline, uiEngineKey, extraDynamic, forceRetranslate);

            // Display subtle muted disclaimer in the chosen target UI language.
            MachineTranslationNoticeText.Text = _uiLocalization.T(UiLocalizationService.DisclaimerKeyTr);
            RefreshLocalizedDynamicCollections();
            LogLine($"[UI] UI language applied: {lang} ({chainNote}).");
        }
        catch (Exception ex)
        {
            MachineTranslationNoticeText.Text = UiLocalizationService.DisclaimerKeyEn;
            LogLine($"[WARN] UI çevirisi kısmen tamamlandı: {ex.Message}");
        }
        finally
        {
            RetranslateUiBtn.IsEnabled = true;
        }
    }

    private void RefreshLocalizedDynamicCollections()
    {
        ReadingModeBtnLabel.Text = _uiLocalization.T(_isReadingMode ? "Editöre Dön" : "Okuma Modu");
        if (_activeProject == null)
        {
            ActiveDocTitleText.Text = _uiLocalization.T("Belge açık değil");
        }
        foreach (var row in ComponentRows) row.RefreshStatus();
        RefreshSnapshotsList();
        RefreshRecentProjectsList();
        if (_activeProject != null)
        {
            RebuildThumbnailsAndAssets();
        }
    }

    // ==================== UNIVERSAL X-TO-X CONVERTER & OPTIONAL COMPRESSION ====================

    private ExportCompressionOptions BuildActiveCompressionOptions()
    {
        if (ExportCompressionCheck.IsChecked != true)
        {
            return ExportCompressionOptions.Disabled;
        }

        string preset = CompressionPresetCombo.SelectedValue as string ?? "balanced";
        var (quality, maxPx) = preset switch
        {
            "max" => (48, 1024),
            "high" => (62, 1280),
            _ => (78, 1600)
        };

        return new ExportCompressionOptions
        {
            EnableCompression = true,
            ConvertPngToJpeg = ConvertPngToJpegCheck.IsChecked == true,
            JpegQuality = quality,
            MaxImageDimensionPx = maxPx,
            EnablePdfStreamCompression = true
        };
    }

    private void ExportCompressionCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressInspectorEvents) return;
        bool enabled = (sender as CheckBox)?.IsChecked == true;
        _suppressInspectorEvents = true;
        ExportCompressionCheck.IsChecked = enabled;
        EditorCompressionCheck.IsChecked = enabled;
        CompressionOptionsPanel.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        _suppressInspectorEvents = false;
        SyncSettingsFromUi();
    }

    private void CompressionPresetCombo_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressInspectorEvents) return;
        SyncSettingsFromUi();
    }

    private void CompressionOptionDetail_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressInspectorEvents) return;
        SyncSettingsFromUi();
    }

    private void BrowseConvertSource_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Dönüştürülecek Dosyayı Seçin",
            Filter = "Desteklenen Tüm Formatlar|*.pdf;*.docx;*.epub;*.html;*.htm;*.md;*.txt;*.bdoc;*.pptx;*.xlsx;*.csv;*.tsv;*.ass;*.ssa;*.srt;*.vtt|Belge & Kitap|*.pdf;*.docx;*.epub;*.html;*.md;*.txt;*.bdoc|Altyazılar|*.ass;*.ssa;*.srt;*.vtt|Tablolar|*.xlsx;*.csv;*.tsv|Sunumlar|*.pptx"
        };
        if (dlg.ShowDialog() == true)
        {
            LoadConvertSourceFile(dlg.FileName);
        }
    }

    private void UseActiveDocForConvert_Click(object sender, RoutedEventArgs e)
    {
        if (_activeProject == null)
        {
            MessageBox.Show("Editörde açık bir belge bulunmuyor.", "BabilGemLN", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _convertUsingActiveProject = true;
        ConvertResultCard.Visibility = Visibility.Collapsed;
        ConvertSourcePathBox.Text = $"[Aktif Belge] {_activeProject.Title}";
        string pseudoPath = string.IsNullOrWhiteSpace(_activeProject.SourcePath) ? _activeProject.Title : _activeProject.SourcePath;
        var targets = UniversalDocumentConverter.GetCompatibleTargets(pseudoPath);
        ConvertTargetFormatCombo.ItemsSource = targets;
        if (targets.Count > 0) ConvertTargetFormatCombo.SelectedIndex = 0;

        ConvertSourceFamilyText.Text = $"Kaynak türü: {UniversalDocumentConverter.GetSourceFamilyName(pseudoPath)} (Canlı Proje)";
        long origSize = _activeProject.OriginalFileBytes.Length > 0
            ? _activeProject.OriginalFileBytes.Length
            : (File.Exists(_activeProject.SourcePath) ? new FileInfo(_activeProject.SourcePath).Length : 0);
        ConvertSourceSizeText.Text = origSize > 0 ? FormatFileSize(origSize) : string.Empty;
    }

    private void LoadConvertSourceFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return;

        _convertUsingActiveProject = false;
        ConvertResultCard.Visibility = Visibility.Collapsed;
        ConvertSourcePathBox.Text = filePath;

        var targets = UniversalDocumentConverter.GetCompatibleTargets(filePath);
        ConvertTargetFormatCombo.ItemsSource = targets;
        if (targets.Count > 0) ConvertTargetFormatCombo.SelectedIndex = 0;

        string family = UniversalDocumentConverter.GetSourceFamilyName(filePath);
        ConvertSourceFamilyText.Text = $"Kaynak türü: {family} ({Path.GetExtension(filePath).ToUpperInvariant()})";
        ConvertSourceSizeText.Text = FormatFileSize(new FileInfo(filePath).Length);
    }

    private async void RunConvertButton_Click(object sender, RoutedEventArgs e)
    {
        if (ConvertTargetFormatCombo.SelectedItem is not ConversionTargetOption targetOpt)
        {
            MessageBox.Show("Lütfen önce uyumlu bir kaynak dosya ve hedef format seçin.", "BabilGemLN", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        string srcName = _convertUsingActiveProject && _activeProject != null
            ? Path.GetFileNameWithoutExtension(_activeProject.Title)
            : Path.GetFileNameWithoutExtension(ConvertSourcePathBox.Text);

        var compression = BuildActiveCompressionOptions();
        string suffix = compression.EnableCompression ? "_compressed" : "_converted";

        var saveDlg = new SaveFileDialog
        {
            Title = $"Dönüştürülen Dosyayı Kaydet ({targetOpt.DisplayName})",
            InitialDirectory = PortableSandboxManager.ExportsDir,
            Filter = $"{targetOpt.DisplayName}|*{targetOpt.Extension}",
            FileName = $"{srcName}{suffix}{targetOpt.Extension}"
        };

        if (saveDlg.ShowDialog() != true) return;

        RunConvertButton.IsEnabled = false;
        ConvertResultCard.Visibility = Visibility.Collapsed;
        try
        {
            ConversionResultSummary summary = await Task.Run(() =>
                _convertUsingActiveProject && _activeProject != null
                    ? UniversalDocumentConverter.ConvertProject(_activeProject, saveDlg.FileName, compression)
                    : UniversalDocumentConverter.ConvertFile(ConvertSourcePathBox.Text, saveDlg.FileName, compression));

            _lastConvertedFilePath = summary.OutputPath;
            string sizeDelta = summary.InputSizeBytes > 0 && summary.ReductionPercent > 0.5
                ? $"{FormatFileSize(summary.InputSizeBytes)} → {FormatFileSize(summary.OutputSizeBytes)} (%{summary.ReductionPercent:F0} küçültüldü)"
                : $"{FormatFileSize(summary.InputSizeBytes)} → {FormatFileSize(summary.OutputSizeBytes)}";

            ConvertResultStatsText.Text = $"{Path.GetFileName(summary.OutputPath)}\nBoyut: {sizeDelta}";
            ConvertResultCard.Visibility = Visibility.Visible;
            LogLine($"[CONVERT OK] {sizeDelta} → {summary.OutputPath}");
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Dönüştürme hatası:\n{ex.Message}", "BabilGemLN", MessageBoxButton.OK, MessageBoxImage.Error);
            LogLine($"[CONVERT ERR] {ex.Message}");
        }
        finally
        {
            RunConvertButton.IsEnabled = true;
        }
    }

    private void OpenLastConvertedFile_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_lastConvertedFilePath) && File.Exists(_lastConvertedFilePath))
        {
            Process.Start(new ProcessStartInfo { FileName = _lastConvertedFilePath, UseShellExecute = true });
        }
    }

    private static string FormatFileSize(long bytes)
    {
        if (bytes >= 1024L * 1024) return $"{bytes / (1024.0 * 1024.0):F2} MB";
        if (bytes >= 1024L) return $"{bytes / 1024.0:F1} KB";
        return $"{bytes} B";
    }

    // ==================== CONTINUE READING LIBRARY HELPERS ====================

    private static string BuildDeterministicBdocPath(string sourcePath)
    {
        string normalized = Path.GetFullPath(sourcePath).ToLowerInvariant();
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..8].ToLowerInvariant();
        string safeTitle = string.Concat(Path.GetFileNameWithoutExtension(sourcePath)
            .Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
        if (safeTitle.Length > 42) safeTitle = safeTitle[..42];
        Directory.CreateDirectory(PortableSandboxManager.ProjectsDir);
        return Path.Combine(PortableSandboxManager.ProjectsDir, $"{safeTitle}_{hash}.bdoc");
    }

    private void RecordActiveTabInLibrary(bool saveBdocToDisk)
    {
        if (_activeTab == null || _activeProject == null) return;
        try
        {
            if (string.IsNullOrWhiteSpace(_activeTab.BdocPath))
            {
                _activeTab.BdocPath = !string.IsNullOrWhiteSpace(_activeProject.SourcePath)
                    ? BuildDeterministicBdocPath(_activeProject.SourcePath)
                    : Path.Combine(PortableSandboxManager.ProjectsDir, "autosave_session.bdoc");
            }

            if (saveBdocToDisk)
            {
                _activeProject.SaveAsBdoc(_activeTab.BdocPath);
            }

            int totalBlocks = _activeProject.Pages.Sum(p => p.TextBlocks.Count);
            int trBlocks = _activeProject.Pages.Sum(p => p.TextBlocks.Count(b => b.IsTranslated));
            _sessionStore.RecordRecentProject(
                _activeTab.BdocPath,
                _activeProject.Title,
                _activeProject.SourcePath,
                DocCanvas.CurrentPageIndex,
                Math.Max(1, _activeProject.Pages.Count),
                trBlocks,
                totalBlocks);

            RefreshRecentProjectsList();
        }
        catch { }
    }

    private void RefreshRecentProjectsList()
    {
        RecentProjects.Clear();
        foreach (var entry in _sessionStore.LoadRecentProjects(30))
        {
            if (File.Exists(entry.BdocPath) || File.Exists(entry.SourcePath))
            {
                RecentProjects.Add(new RecentProjectCard { Entry = entry });
            }
        }
        EmptyRecentProjectsCard.Visibility = RecentProjects.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ResumeReadingProject_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is RecentProjectCard card)
        {
            OpenRecentProjectCard(card, enterReadingMode: true);
        }
    }

    private void ResumeEditorProject_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is RecentProjectCard card)
        {
            OpenRecentProjectCard(card, enterReadingMode: false);
        }
    }

    private void OpenRecentProjectCard(RecentProjectCard card, bool enterReadingMode)
    {
        string targetPath = File.Exists(card.BdocPath) ? card.BdocPath : card.Entry.SourcePath;
        if (!File.Exists(targetPath))
        {
            MessageBox.Show("Proje dosyası bulunamadı.", "BabilGemLN", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        OpenDocumentIntoStudio(targetPath);
        NavEditorBtn.IsChecked = true;
        if (_activeProject != null && !_activeProject.IsSubtitleProject)
        {
            if (card.Entry.LastPageIndex > 0)
            {
                int clamped = Math.Clamp(card.Entry.LastPageIndex, 0, Math.Max(0, _activeProject.Pages.Count - 1));
                DocCanvas.ScrollToPage(clamped);
            }

            if (enterReadingMode)
            {
                SetReadingMode(true);
            }
        }
    }

    private void RemoveRecentProject_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is RecentProjectCard card)
        {
            _sessionStore.RemoveRecentProject(card.BdocPath);
            RefreshRecentProjectsList();
        }
    }

    private void RefreshTmDbStats()
    {
        try
        {
            int count = _tmService.GetEntryCount();
            TmDbStatsLabel.Text = $"Çeviri Veritabanı (SQLite): {count:N0} kayıtlı blok";
        }
        catch { }
    }

    private async void UnloadEnginesButton_Click(object sender, RoutedEventArgs e)
    {
        await _engineManager.UnloadAllAsync();
        LogLine("[INFO] Tüm arka plan tarayıcı ve yerel LLM (VRAM) süreçleri kapatıldı.");
    }

    private void OpenExportsButton_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(PortableSandboxManager.ExportsDir);
        Process.Start(new ProcessStartInfo { FileName = PortableSandboxManager.ExportsDir, UseShellExecute = true });
    }

    private void ClearLogsButton_Click(object sender, RoutedEventArgs e) => ConsoleTextBox.Clear();

    // ==================== WINDOW CHROME, TASKBAR-SAFE MAXIMIZE, SHORTCUTS & PERSISTENCE ====================

    private void MainWindow_SourceInitialized(object? sender, EventArgs e)
    {
        if (PresentationSource.FromVisual(this) is HwndSource source)
        {
            source.AddHook(WindowMessageHook);
        }
    }

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        if (RootWindowBorder != null)
        {
            RootWindowBorder.BorderThickness = WindowState == WindowState.Maximized ? new Thickness(0) : new Thickness(1);
        }
    }

    private IntPtr WindowMessageHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_GETMINMAXINFO = 0x0024;
        if (msg == WM_GETMINMAXINFO)
        {
            ApplyWorkAreaMaxSize(hwnd, lParam);
            handled = true;
        }
        return IntPtr.Zero;
    }

    private static void ApplyWorkAreaMaxSize(IntPtr hwnd, IntPtr lParam)
    {
        IntPtr monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        if (monitor == IntPtr.Zero) return;

        var monitorInfo = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(monitor, ref monitorInfo)) return;

        var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);
        RECT rcWork = monitorInfo.rcWork;
        RECT rcMonitor = monitorInfo.rcMonitor;

        mmi.ptMaxPosition.X = Math.Abs(rcWork.Left - rcMonitor.Left);
        mmi.ptMaxPosition.Y = Math.Abs(rcWork.Top - rcMonitor.Top);
        mmi.ptMaxSize.X = Math.Abs(rcWork.Right - rcWork.Left);
        mmi.ptMaxSize.Y = Math.Abs(rcWork.Bottom - rcWork.Top);

        Marshal.StructureToPtr(mmi, lParam, true);
    }

    private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT ptReserved;
        public POINT ptMaxSize;
        public POINT ptMaxPosition;
        public POINT ptMinTrackSize;
        public POINT ptMaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    private void MinimizeWindow_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void MaximizeWindow_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void CloseWindow_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F11 && _activeProject != null)
        {
            SetReadingMode(!_isReadingMode);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && _isReadingMode)
        {
            SetReadingMode(false);
            e.Handled = true;
            return;
        }
        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (e.Key == Key.Z && _undoRedo.CanUndo) { _undoRedo.Undo(); e.Handled = true; }
            else if (e.Key == Key.Y && _undoRedo.CanRedo) { _undoRedo.Redo(); e.Handled = true; }
            else if (e.Key == Key.O) { OpenDocumentButton_Click(sender, e); e.Handled = true; }
            else if (e.Key == Key.S && _activeProject != null) { SaveProjectButton_Click(sender, e); e.Handled = true; }
        }
    }

    private void RefreshEnvironmentDisplay()
    {
        SandboxPathsBox.Text =
            $"AppRoot  : {PortableSandboxManager.AppRoot}\n" +
            $"Projects : {PortableSandboxManager.ProjectsDir}\n" +
            $"Data/DB  : {PortableSandboxManager.DataDir}\n" +
            $"Models   : {PortableSandboxManager.ModelsDir}\n" +
            $"Runtime  : {PortableSandboxManager.RuntimeDir}\n" +
            $"Exports  : {PortableSandboxManager.ExportsDir}";

        string browserPath = BrowserServiceInstance.LocateBrowserExecutable(_settings.BrowserPreference, _settings.CustomBrowserPath);
        string status = !string.IsNullOrEmpty(browserPath)
            ? $"Hazır: {(Path.GetFileName(browserPath).Equals("msedge.exe", StringComparison.OrdinalIgnoreCase) ? "Edge Offscreen CDP" : "Chrome Offscreen CDP")}"
            : "GTranslate & FastAPI Hazır";
        BrowserStatusBadge.Text = status;
        EmptyStateBrowserHint.Text = $"{status}  •  AppRoot: {PortableSandboxManager.AppRoot}";

        RefreshLocalModelsList();
        RefreshTmDbStats();
        foreach (var row in ComponentRows) row.RefreshStatus();
    }

    private void RefreshLocalModelsList()
    {
        var models = LlamaVulkanEngine.GetAvailableModelFiles()
            .Select(Path.GetFileName)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        LocalModelCombo.ItemsSource = models;
        if (models.Count > 0)
        {
            LocalModelCombo.SelectedItem = models.FirstOrDefault(m =>
                string.Equals(m, _settings.ActiveLocalModel, StringComparison.OrdinalIgnoreCase)) ?? models[0];
        }
    }

    private void SyncSettingsFromUi()
    {
        if (!IsInitialized || PrimaryEngineCombo == null || BrowserPrefCombo == null) return;
        _settings.PrimaryEngine = PrimaryEngineCombo.SelectedValue as string ?? "browser_google";
        _settings.SourceLanguage = SourceLangCombo.SelectedValue as string ?? "auto";
        _settings.TargetLanguage = TargetLangCombo.SelectedValue as string ?? "tr";
        _settings.UseDualStage = DualStageCheck.IsChecked == true;
        _settings.Stage1TargetLang = PivotLangCombo.SelectedValue as string ?? "en";
        _settings.Stage1Engine = Stage1EngineCombo.SelectedValue as string ?? "browser_google";
        _settings.Stage2Engine = Stage2EngineCombo.SelectedValue as string ?? "gtranslate_google";
        _settings.GenerateBilingualPdf = BilingualPdfCheck.IsChecked == true;
        _settings.EnableTypographyFitting = TypographyFitCheck.IsChecked == true;
        _settings.PdfLayoutMode = ModeCoordinateRadio.IsChecked == true ? "coordinate_fit" : "flow_book";
        _settings.UiLanguage = UiLanguageCombo.SelectedValue as string ?? "tr";
        _settings.EnableExportCompression = ExportCompressionCheck.IsChecked == true;
        _settings.ConvertPngToJpegOnExport = ConvertPngToJpegCheck.IsChecked == true;
        var activeComp = BuildActiveCompressionOptions();
        if (activeComp.EnableCompression)
        {
            _settings.ExportJpegQuality = activeComp.JpegQuality;
            _settings.ExportMaxImagePx = activeComp.MaxImageDimensionPx;
        }
        _settings.UseGlossary = UseGlossaryCheck.IsChecked == true;
        _settings.UseTranslationMemory = UseTmCheck.IsChecked == true;
        _settings.BrowserPreference = BrowserPrefCombo.SelectedValue as string ?? "auto";
        _settings.CustomBrowserPath = CustomBrowserPathBox.Text.Trim();
        _settings.BrowserDaemonMode = BrowserDaemonCheck.IsChecked == true;
        _settings.ExternalModelsDirectory = ExternalModelsDirBox.Text.Trim();
        if (LocalModelCombo.SelectedItem is string modelName) _settings.ActiveLocalModel = modelName;
        _settingsService.Save(_settings);
    }

    private Dictionary<string, string> BuildGlossaryDictionary()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in GlossaryItems)
        {
            if (!string.IsNullOrWhiteSpace(entry.SourceTerm) && !string.IsNullOrWhiteSpace(entry.TargetTerm))
            {
                map[entry.SourceTerm.Trim()] = entry.TargetTerm.Trim();
            }
        }
        return map;
    }

    private void PersistQueueState()
    {
        try
        {
            _sessionStore.SaveQueue(QueueItems.Select(q =>
                new PersistedQueueJob(q.SourcePath, q.OutputPath, q.Status, q.Progress, DateTime.UtcNow.ToString("O"))));
        }
        catch { }
    }

    private void SaveSessionAndBackup()
    {
        try
        {
            RecordActiveTabInLibrary(saveBdocToDisk: true);
            string savedBdoc = _activeTab?.BdocPath ?? string.Empty;

            _sessionStore.SaveSession(new StudioSessionState(
                savedBdoc,
                _activeProject?.SourcePath ?? string.Empty,
                DocCanvas.CurrentPageIndex,
                DocCanvas.Zoom,
                ViewOriginalRadio.IsChecked == true ? "original" : (ViewSplitRadio.IsChecked == true ? "split" : "translated"),
                BabilThemeManager.CurrentPresetKey,
                "editor"));

            PersistQueueState();
            _sessionStore.CreateBackup();
        }
        catch { }
    }

    private void LogLine(string message)
    {
        string stamped = $"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}";
        Dispatcher.InvokeAsync(() =>
        {
            ConsoleTextBox.AppendText(stamped);
            ConsoleTextBox.ScrollToEnd();
            FooterStatusText.Text = message;
        });
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        try
        {
            CancelReadingPreTranslation();
            SyncSettingsFromUi();
            SaveSessionAndBackup();
            _engineManager.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(4));
        }
        catch { }
    }

    private static void RestoreBlockValues(EditableTextBlock target, EditableTextBlock src)
    {
        target.Left = src.Left;
        target.Top = src.Top;
        target.Width = src.Width;
        target.Height = src.Height;
        target.TranslatedText = src.TranslatedText;
        target.FontFamily = src.FontFamily;
        target.FontSizePt = src.FontSizePt;
        target.LineHeightMultiplier = src.LineHeightMultiplier;
        target.IsBold = src.IsBold;
        target.IsItalic = src.IsItalic;
        target.TextColorHex = src.TextColorHex;
        target.BackgroundColorHex = src.BackgroundColorHex;
        target.UseTransparentBackground = src.UseTransparentBackground;
        target.Alignment = src.Alignment;
        target.IsTranslated = src.IsTranslated;
        target.ShowOriginalInstead = src.ShowOriginalInstead;
    }

    private static BitmapSource? SkBitmapToBitmapSource(SKBitmap src, int maxWidth)
    {
        float scale = Math.Min(1f, (float)maxWidth / Math.Max(1, src.Width));
        int w = Math.Max(1, (int)Math.Round(src.Width * scale));
        int h = Math.Max(1, (int)Math.Round(src.Height * scale));
        using var resized = src.Resize(new SKImageInfo(w, h), SKFilterQuality.Medium);
        if (resized == null) return null;
        using var img = SKImage.FromBitmap(resized);
        using var data = img.Encode(SKEncodedImageFormat.Png, 90);
        return DecodePngBytesToBitmapSource(data.ToArray(), maxWidth);
    }

    private static BitmapSource? DecodePngBytesToBitmapSource(byte[]? bytes, int maxWidth)
    {
        if (bytes == null || bytes.Length == 0) return null;
        try
        {
            var bi = new BitmapImage();
            bi.BeginInit();
            bi.CacheOption = BitmapCacheOption.OnLoad;
            bi.DecodePixelWidth = maxWidth;
            bi.StreamSource = new MemoryStream(bytes);
            bi.EndInit();
            bi.Freeze();
            return bi;
        }
        catch
        {
            return null;
        }
    }
}
