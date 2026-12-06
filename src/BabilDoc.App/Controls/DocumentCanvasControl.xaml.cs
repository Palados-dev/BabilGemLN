namespace BabilDoc.App.Controls;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using BabilDoc.Core.Project;
using BabilDoc.Documents.Pdf;
using BabilDoc.Vision.Pdf;
using SkiaSharp;
using SkiaSharp.Views.Desktop;

public enum CanvasViewMode
{
    Translated,
    Original,
    SideBySide
}

public enum CanvasToolMode
{
    SelectAndEdit,
    MarqueeInpaint
}

public enum ReadingTranslateMode
{
    FullTranslated,
    ClickToTranslate
}

public enum ReadingPaperTheme
{
    White,
    Sepia,
    Night,
    MatchUiTheme
}

/// <summary>
/// High-DPI SkiaSharp continuous-scroll interactive PDF/Document studio canvas.
/// Supports smooth vertical scrolling across all pages, Ctrl+Wheel zoom, right-drag pan,
/// side-by-side Original vs Translated viewing, click-to-select/drag text & image elements, and marquee region inpaint.
/// </summary>
public partial class DocumentCanvasControl : UserControl
{
    private const float PageGapPt = 26f;
    private const float SideBySideGapPt = 22f;
    private const float TopPaddingPt = 28f;

    private readonly PdfPageRenderer _renderer = new();
    private readonly Dictionary<int, SKBitmap> _basePageCache = new();
    private readonly Dictionary<int, SKBitmap> _textlessBasePageCache = new();
    private readonly Dictionary<int, bool> _pageDarkInvertibleCache = new();
    private readonly Dictionary<string, SKBitmap> _inpaintOverlayCache = new();
    private readonly Dictionary<string, SKBitmap> _imageCache = new();
    private byte[]? _textlessPdfBytes;
    private HashSet<int> _textlessStrippedPages = new();
    private bool _textlessPdfInitialized;

    private BabilDocumentProject? _project;
    private CanvasViewMode _viewMode = CanvasViewMode.Translated;
    private CanvasToolMode _toolMode = CanvasToolMode.SelectAndEdit;
    private bool _isCoordinateFitMode;
    private bool _isReadingMode;
    private ReadingTranslateMode _readingTranslateMode = ReadingTranslateMode.FullTranslated;
    private ReadingPaperTheme _paperTheme = ReadingPaperTheme.White;
    private string _customInkHex = string.Empty;
    private EditableTextBlock? _translatingBlock;
    private readonly HashSet<string> _readingClickRevealedIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _readingPeekOriginalIds = new(StringComparer.Ordinal);

    private float _zoom = 1.0f;
    private float _scrollY;
    private float _scrollX;
    private int _currentPageIndex;

    private EditableTextBlock? _selectedBlock;
    private EditableImageElement? _selectedImage;
    private EditableTextBlock? _hoveredBlock;
    private EditableImageElement? _hoveredImage;

    // Interactive drag / pan / marquee state
    private bool _isPanning;
    private Point _panStartScreen;
    private float _panStartScrollX;
    private float _panStartScrollY;

    private bool _isDraggingBlock;
    private Point _dragStartPt;
    private double _dragOrigLeft;
    private double _dragOrigTop;

    private bool _isDrawingMarquee;
    private int _marqueePageIndex = -1;
    private SKPoint _marqueeStartPt;
    private SKPoint _marqueeEndPt;

    public event Action<EditableTextBlock?>? BlockSelected;
    public event Action<EditableImageElement?>? ImageSelected;
    public event Action<EditableTextBlock, double, double, double, double>? BlockMoved;
    public event Action<int, SKRect>? MarqueeInpaintCompleted;
    public event Action<int, int>? CurrentPageChanged;
    public event Action<float>? ZoomChanged;
    public event Action<EditableTextBlock>? BlockClickedInReadingMode;

    public bool IsNativePdfiumAvailable => _renderer.IsNativePdfiumAvailable;
    public bool IsCoordinateFitMode => _isCoordinateFitMode;
    public bool IsReadingMode => _isReadingMode;
    public ReadingTranslateMode ReadingModeBehavior => _readingTranslateMode;
    public ReadingPaperTheme PaperTheme => _paperTheme;
    public float Zoom => _zoom;
    public int CurrentPageIndex => _currentPageIndex;
    public EditableTextBlock? SelectedBlock => _selectedBlock;
    public EditableImageElement? SelectedImage => _selectedImage;

    public void SetLayoutMode(bool coordinateFitMode)
    {
        _isCoordinateFitMode = coordinateFitMode;
        InvalidateCanvas();
    }

    public void SetReadingMode(bool enabled, ReadingTranslateMode behavior)
    {
        bool behaviorChanged = _readingTranslateMode != behavior || _isReadingMode != enabled;
        _isReadingMode = enabled;
        _readingTranslateMode = behavior;
        if (behaviorChanged)
        {
            _readingClickRevealedIds.Clear();
            _readingPeekOriginalIds.Clear();
        }
        if (enabled)
        {
            _selectedBlock = null;
            _selectedImage = null;
            _toolMode = CanvasToolMode.SelectAndEdit;
            CanvasSurface.Cursor = Cursors.Arrow;
        }
        InvalidateCanvas();
    }

    public void SetPaperTheme(ReadingPaperTheme theme)
    {
        _paperTheme = theme;
        InvalidateCanvas();
    }

    public void SetCustomInkHex(string? hex)
    {
        _customInkHex = string.IsNullOrWhiteSpace(hex) ? string.Empty : hex.Trim();
        InvalidateCanvas();
    }

    public void MarkReadingBlockRevealed(string blockId)
    {
        if (!string.IsNullOrEmpty(blockId))
        {
            _readingClickRevealedIds.Add(blockId);
            InvalidateCanvas();
        }
    }

    public void SetTranslatingBlock(EditableTextBlock? block)
    {
        _translatingBlock = block;
        InvalidateCanvas();
    }

    public DocumentCanvasControl()
    {
        InitializeComponent();
    }

    public void LoadProject(BabilDocumentProject? project)
    {
        ClearCaches();
        _project = project;
        _selectedBlock = null;
        _selectedImage = null;
        _hoveredBlock = null;
        _hoveredImage = null;
        _scrollX = 0;
        _scrollY = 0;
        _currentPageIndex = 0;

        if (_project != null && _project.Pages.Count > 0)
        {
            FitWidth();
        }
        else
        {
            InvalidateCanvas();
        }
    }

    public void SetViewMode(CanvasViewMode mode)
    {
        _viewMode = mode;
        InvalidateCanvas();
    }

    public void SetToolMode(CanvasToolMode mode)
    {
        _toolMode = mode;
        CanvasSurface.Cursor = mode == CanvasToolMode.MarqueeInpaint ? Cursors.Cross : Cursors.Arrow;
        InvalidateCanvas();
    }

    public void SetZoom(float newZoom)
    {
        _zoom = Math.Clamp(newZoom, 0.30f, 3.50f);
        ZoomChanged?.Invoke(_zoom);
        InvalidateCanvas();
    }

    public void FitWidth()
    {
        if (_project == null || _project.Pages.Count == 0 || ActualWidth <= 40)
        {
            SetZoom(1.0f);
            return;
        }

        double refWidthPt = _project.Pages[0].WidthPt;
        if (_viewMode == CanvasViewMode.SideBySide)
        {
            refWidthPt = refWidthPt * 2 + SideBySideGapPt;
        }

        float targetZoom = (float)((ActualWidth - 72.0) / Math.Max(200.0, refWidthPt));
        _scrollX = 0;
        SetZoom(Math.Clamp(targetZoom, 0.45f, 1.85f));
    }

    public void ScrollToPage(int pageIndex)
    {
        if (_project == null || pageIndex < 0 || pageIndex >= _project.Pages.Count) return;

        float yPt = TopPaddingPt;
        for (int i = 0; i < pageIndex; i++)
        {
            yPt += (float)_project.Pages[i].HeightPt + PageGapPt;
        }

        _scrollY = Math.Max(0, yPt * _zoom - 16f);
        _currentPageIndex = pageIndex;
        CurrentPageChanged?.Invoke(_currentPageIndex, _project.Pages.Count);
        InvalidateCanvas();
    }

    public void SelectBlock(EditableTextBlock? block, bool scrollIntoView = false)
    {
        _selectedBlock = block;
        _selectedImage = null;
        if (block != null && scrollIntoView)
        {
            ScrollToPage(block.PageIndex);
        }
        BlockSelected?.Invoke(block);
        InvalidateCanvas();
    }

    public void SelectImage(EditableImageElement? img, bool scrollIntoView = false)
    {
        _selectedImage = img;
        _selectedBlock = null;
        if (img != null && scrollIntoView)
        {
            ScrollToPage(img.PageIndex);
        }
        ImageSelected?.Invoke(img);
        InvalidateCanvas();
    }

    public SKBitmap? GetOrRenderBasePage(int pageIndex)
    {
        if (_project == null || pageIndex < 0 || pageIndex >= _project.Pages.Count) return null;
        if (_basePageCache.TryGetValue(pageIndex, out var cached)) return cached;

        var bmp = _renderer.RenderBasePage(_project, pageIndex, dpi: 144f);
        _basePageCache[pageIndex] = bmp;

        // Auto-sample accurate paper/card background color for each block on first high-DPI render.
        var pageModel = _project.Pages[pageIndex];
        foreach (var block in pageModel.TextBlocks)
        {
            if (string.Equals(block.BackgroundColorHex, "#FFFFFF", StringComparison.OrdinalIgnoreCase))
            {
                block.BackgroundColorHex = PdfPageRenderer.SampleBackgroundColorHex(bmp, block, pageModel.WidthPt, pageModel.HeightPt);
            }
        }

        return bmp;
    }

    /// <summary>
    /// Lazily builds and renders a true text-free background bitmap from the document page (preserving watermarks,
    /// blueprint grids, vector borders, and embedded illustrations with zero original text glyphs).
    /// </summary>
    private SKBitmap? GetOrRenderTextlessBasePage(DocumentPageModel page)
    {
        if (_project == null || page.IsContinuationPage || page.IsScannedPage)
        {
            return null;
        }

        int cacheKey = page.SourceOriginalPageIndex;
        if (_textlessBasePageCache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        SKBitmap? bmp = _renderer.RenderTextlessBackgroundPage(_project, page.PageIndex, fallbackTextlessPdfBytes: null, dpi: 144f);

        if (bmp == null &&
            _project.SourceExtension.Equals(".pdf", StringComparison.OrdinalIgnoreCase) &&
            _renderer.IsNativePdfiumAvailable &&
            _project.OriginalFileBytes.Length > 0)
        {
            if (!_textlessPdfInitialized)
            {
                _textlessPdfInitialized = true;
                _textlessPdfBytes = PdfTextStripper.CreateTextlessPdfBytes(_project.OriginalFileBytes, out _textlessStrippedPages);
            }

            if (_textlessPdfBytes != null && _textlessStrippedPages.Contains(page.SourceOriginalPageIndex))
            {
                bmp = _renderer.RenderTextlessBackgroundPage(_project, page.PageIndex, _textlessPdfBytes, dpi: 144f);
            }
        }

        if (bmp != null)
        {
            _textlessBasePageCache[cacheKey] = bmp;
        }
        return bmp;
    }

    private bool CanSafelyDarkInvertPage(DocumentPageModel page, SKBitmap? backgroundBmp)
    {
        if (page.TextBlocks.Count == 0) return false;
        if (backgroundBmp == null || page.IsContinuationPage) return true;
        int cacheKey = page.SourceOriginalPageIndex;
        if (_pageDarkInvertibleCache.TryGetValue(cacheKey, out bool cached)) return cached;

        bool safe = PdfPageRenderer.CanSafelyDarkInvertBackground(backgroundBmp, page);
        _pageDarkInvertibleCache[cacheKey] = safe;
        return safe;
    }

    public void InvalidateOverlayCaches()
    {
        foreach (var bmp in _inpaintOverlayCache.Values) bmp.Dispose();
        _inpaintOverlayCache.Clear();
        foreach (var bmp in _imageCache.Values) bmp.Dispose();
        _imageCache.Clear();
        InvalidateCanvas();
    }

    public void InvalidateCanvas() => CanvasSurface?.InvalidateVisual();

    private void ClearCaches()
    {
        foreach (var bmp in _basePageCache.Values) bmp.Dispose();
        _basePageCache.Clear();
        foreach (var bmp in _textlessBasePageCache.Values) bmp.Dispose();
        _textlessBasePageCache.Clear();
        _pageDarkInvertibleCache.Clear();
        _textlessPdfBytes = null;
        _textlessStrippedPages = new HashSet<int>();
        _textlessPdfInitialized = false;
        InvalidateOverlayCaches();
    }

    private float GetDpiScale()
    {
        var source = PresentationSource.FromVisual(this);
        return (float)(source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0);
    }

    private float ComputeTotalContentHeightPx()
    {
        if (_project == null) return 0;
        float h = TopPaddingPt;
        foreach (var p in _project.Pages)
        {
            h += (float)p.HeightPt + PageGapPt;
        }
        return h * _zoom + 120f;
    }

    private void CanvasSurface_PaintSurface(object? sender, SKPaintSurfaceEventArgs e)
    {
        var canvas = e.Surface.Canvas;
        int viewW = e.Info.Width;
        int viewH = e.Info.Height;
        float dpiScale = GetDpiScale();
        float effScale = _zoom * dpiScale;

        // Studio desk background with subtle dot grid
        var deskColor = GetThemeSkColor("DeskBackdrop", new SKColor(8, 10, 16));
        canvas.Clear(deskColor);
        DrawSubtleDotGrid(canvas, viewW, viewH, deskColor);

        if (_project == null || _project.Pages.Count == 0)
        {
            return;
        }

        float viewWidthDip = viewW / dpiScale;
        float viewHeightDip = viewH / dpiScale;
        float maxScrollY = Math.Max(0, ComputeTotalContentHeightPx() - viewHeightDip);
        _scrollY = Math.Clamp(_scrollY, 0, maxScrollY);

        float cursorYPt = TopPaddingPt;
        int detectedPage = _currentPageIndex;
        float bestCenterDist = float.MaxValue;

        for (int i = 0; i < _project.Pages.Count; i++)
        {
            var page = _project.Pages[i];
            float pageW = (float)page.WidthPt;
            float pageH = (float)page.HeightPt;
            float topDip = cursorYPt * _zoom - _scrollY;
            float bottomDip = (cursorYPt + pageH) * _zoom - _scrollY;

            // Track page closest to viewport center for live indicator pill.
            float centerDist = Math.Abs(((topDip + bottomDip) * 0.5f) - (viewHeightDip * 0.45f));
            if (centerDist < bestCenterDist)
            {
                bestCenterDist = centerDist;
                detectedPage = i;
            }

            // Virtualized rendering: only paint pages intersecting the visible viewport.
            if (bottomDip >= -80f && topDip <= viewHeightDip + 80f)
            {
                float totalRowW = _viewMode == CanvasViewMode.SideBySide ? (pageW * 2 + SideBySideGapPt) : pageW;
                float startXDip = (viewWidthDip - totalRowW * _zoom) * 0.5f - _scrollX;

                if (_viewMode == CanvasViewMode.SideBySide)
                {
                    DrawSinglePageSheet(canvas, page, startXDip * dpiScale, topDip * dpiScale, effScale, showTranslated: false, interactive: false, label: $"Sayfa {i + 1} — Orijinal");
                    float rightX = (startXDip + (pageW + SideBySideGapPt) * _zoom) * dpiScale;
                    DrawSinglePageSheet(canvas, page, rightX, topDip * dpiScale, effScale, showTranslated: true, interactive: true, label: $"Sayfa {i + 1} — Ceviri & Editor");
                }
                else
                {
                    bool showTr = _viewMode == CanvasViewMode.Translated;
                    DrawSinglePageSheet(canvas, page, startXDip * dpiScale, topDip * dpiScale, effScale, showTranslated: showTr, interactive: true, label: $"Sayfa {i + 1} / {_project.Pages.Count}");
                }
            }

            cursorYPt += pageH + PageGapPt;
        }

        if (detectedPage != _currentPageIndex)
        {
            _currentPageIndex = detectedPage;
            CurrentPageChanged?.Invoke(_currentPageIndex, _project.Pages.Count);
        }
    }

    private void DrawSinglePageSheet(
        SKCanvas canvas,
        DocumentPageModel page,
        float originXPx,
        float originYPx,
        float scale,
        bool showTranslated,
        bool interactive,
        string label)
    {
        float sheetW = (float)page.WidthPt * scale;
        float sheetH = (float)page.HeightPt * scale;

        // Subtle floating paper shadow
        using (var shadowPaint = new SKPaint
        {
            Color = new SKColor(0, 0, 0, 120),
            MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 10f)
        })
        {
            canvas.DrawRoundRect(new SKRect(originXPx, originYPx + 4, originXPx + sheetW, originYPx + sheetH + 6), 4, 4, shadowPaint);
        }

        // Page caption pill above sheet
        var deskBg = GetThemeSkColor("DeskBackdrop", new SKColor(8, 10, 16));
        bool isLightDesk = (deskBg.Red + deskBg.Green + deskBg.Blue) >= 380;
        using (var labelPaint = new SKPaint
        {
            Color = isLightDesk ? new SKColor(71, 85, 105, 230) : new SKColor(148, 163, 184, 210),
            TextSize = 11.5f * GetDpiScale(),
            IsAntialias = true,
            Typeface = SKTypeface.FromFamilyName("Segoe UI", new SKFontStyle(SKFontStyleWeight.SemiBold, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright))
        })
        {
            canvas.DrawText(label, originXPx + 2, originYPx - 7, labelPaint);
        }

        canvas.Save();
        canvas.ClipRect(new SKRect(originXPx, originYPx, originXPx + sheetW, originYPx + sheetH));
        canvas.Translate(originXPx, originYPx);

        SKColor uiCardColor = GetThemeSkColor("BgCard", new SKColor(18, 23, 34));
        SKColor uiTextColor = GetThemeSkColor("TextPrimary", new SKColor(241, 245, 249));
        bool uiCardIsDark = (uiCardColor.Red + uiCardColor.Green + uiCardColor.Blue) < 380;

        SKColor paperColor = _paperTheme switch
        {
            ReadingPaperTheme.Sepia => new SKColor(246, 239, 224),
            ReadingPaperTheme.Night => new SKColor(20, 24, 34),
            ReadingPaperTheme.MatchUiTheme => uiCardColor,
            _ => SKColors.White
        };

        bool wantsDarkPaper = page.TextBlocks.Count > 0 &&
                              (_paperTheme == ReadingPaperTheme.Night || (_paperTheme == ReadingPaperTheme.MatchUiTheme && uiCardIsDark));
        bool wantsSepiaPaper = page.TextBlocks.Count > 0 && _paperTheme == ReadingPaperTheme.Sepia;
        bool hasExplicitCustomInk = !string.IsNullOrWhiteSpace(_customInkHex) && SKColor.TryParse(_customInkHex, out _);
        SKColor? explicitCustomInk = hasExplicitCustomInk && SKColor.TryParse(_customInkHex, out var parsedCustom) ? parsedCustom : null;

        // Attempt true textless PDF background first (preserves original blueprint grids, watermarks, vector borders & images with ZERO white/black paint masks!).
        bool isOriginalPureView = !showTranslated && !wantsDarkPaper && !wantsSepiaPaper && !hasExplicitCustomInk;
        SKBitmap? textlessBmp = !isOriginalPureView ? GetOrRenderTextlessBasePage(page) : null;

        if (textlessBmp != null)
        {
            bool canDarkInvert = wantsDarkPaper && CanSafelyDarkInvertPage(page, textlessBmp);
            bool canSepiaTint = wantsSepiaPaper && CanSafelyDarkInvertPage(page, textlessBmp);

            using (var bgPaint = new SKPaint { FilterQuality = SKFilterQuality.High })
            {
                if (canDarkInvert)
                {
                    bgPaint.ColorFilter = CreateDarkPaperColorFilter(paperColor);
                }
                else if (canSepiaTint)
                {
                    bgPaint.ColorFilter = CreateSepiaPaperColorFilter();
                }

                canvas.DrawBitmap(textlessBmp, new SKRect(0, 0, sheetW, sheetH), bgPaint);
            }

            canvas.Scale(scale);

            // On dark/sepia tinted pages, restore ONLY foreground illustrations in 100% true original color (never overwrite page-wide background watermarks).
            if ((canDarkInvert || canSepiaTint) && page.ImageElements.Count > 0)
            {
                foreach (var img in page.ImageElements)
                {
                    if (page.IsBackgroundWatermarkImage(img)) continue;
                    string? b64 = img.IsReplacedOrEdited && !string.IsNullOrEmpty(img.EditedPngBase64)
                        ? img.EditedPngBase64
                        : img.OriginalPngBase64;
                    if (string.IsNullOrEmpty(b64)) continue;

                    var bmp = GetCachedBitmap(_imageCache, $"{img.Id}_{(img.IsReplacedOrEdited ? "e" : "o")}_{b64.Length}", b64);
                    if (bmp != null)
                    {
                        canvas.DrawBitmap(bmp, new SKRect((float)img.Left, (float)img.Top, (float)(img.Left + img.Width), (float)(img.Top + img.Height)),
                            new SKPaint { FilterQuality = SKFilterQuality.High });
                    }
                }
            }

            // Draw any user-replaced images and manual inpaint overlays.
            if (showTranslated)
            {
                if (!string.IsNullOrEmpty(page.InpaintedPagePngBase64))
                {
                    var overlay = GetCachedBitmap(_inpaintOverlayCache, $"ov_{page.PageIndex}_{page.InpaintedPagePngBase64.Length}", page.InpaintedPagePngBase64);
                    if (overlay != null)
                    {
                        canvas.DrawBitmap(overlay, new SKRect(0, 0, (float)page.WidthPt, (float)page.HeightPt));
                    }
                }

                foreach (var img in page.ImageElements.Where(im => im.IsReplacedOrEdited && !string.IsNullOrEmpty(im.EditedPngBase64)))
                {
                    var bmp = GetCachedBitmap(_imageCache, $"{img.Id}_{img.EditedPngBase64!.Length}", img.EditedPngBase64!);
                    if (bmp != null)
                    {
                        canvas.DrawBitmap(bmp, new SKRect((float)img.Left, (float)img.Top, (float)(img.Left + img.Width), (float)(img.Top + img.Height)),
                            new SKPaint { FilterQuality = SKFilterQuality.High });
                    }
                }
            }

            // Determine ink color: if dark inversion was auto-skipped due to colorful/artistic PDF background, keep original ink legible unless user chose a custom swatch.
            SKColor? effectiveInk = explicitCustomInk ?? (canDarkInvert
                ? (_paperTheme == ReadingPaperTheme.MatchUiTheme ? uiTextColor : new SKColor(226, 232, 240))
                : (canSepiaTint ? new SKColor(43, 33, 24) : (SKColor?)null));

            foreach (var block in page.TextBlocks)
            {
                if (!block.IsVisible) continue;
                bool renderOriginalForBlock = ShouldRenderOriginalInCurrentMode(block, showTranslated);

                PdfPageRenderer.DrawTextBlockOnCanvas(
                    canvas,
                    block,
                    renderOriginal: renderOriginalForBlock,
                    drawBackgroundMask: false,
                    shrinkToFitBox: _isCoordinateFitMode,
                    defaultInkOverride: effectiveInk);

                if (_isReadingMode && _readingTranslateMode == ReadingTranslateMode.ClickToTranslate && !renderOriginalForBlock)
                {
                    using var barPaint = new SKPaint { Color = new SKColor(56, 189, 248, 215), Style = SKPaintStyle.Fill, IsAntialias = true };
                    canvas.DrawRoundRect(new SKRect((float)block.Left - 8f, (float)block.Top + 2f, (float)block.Left - 5f, (float)(block.Top + Math.Max(12, block.Height - 2))), 1.5f, 1.5f, barPaint);
                }
            }
        }
        else
        {
            // Determine if we should render a clean FlowBook sheet (continuation pages, DOCX/EPUB, or non-PDFium fallback).
            bool useCleanFlowSheet = (showTranslated || wantsDarkPaper || wantsSepiaPaper || hasExplicitCustomInk) &&
                                     !_isCoordinateFitMode &&
                                     !page.IsScannedPage &&
                                     (page.IsContinuationPage || page.TextBlocks.Count > 0);

            SKColor? paperInkOverride = explicitCustomInk ?? (_paperTheme switch
            {
                ReadingPaperTheme.Sepia => new SKColor(43, 33, 24),
                ReadingPaperTheme.Night => new SKColor(226, 232, 240),
                ReadingPaperTheme.MatchUiTheme => uiTextColor,
                _ => null
            });

            if (useCleanFlowSheet)
            {
                // Clean FlowBook sheet: crisp paper + watermark-aware background + true-color foreground illustrations + uniform flowing text!
                using var paperPaint = new SKPaint { Color = paperColor, Style = SKPaintStyle.Fill };
                canvas.DrawRect(0, 0, sheetW, sheetH, paperPaint);
                canvas.Scale(scale);

                bool darkBackgroundApplied = wantsDarkPaper;
                foreach (var img in page.ImageElements)
                {
                    string? b64 = img.IsReplacedOrEdited && !string.IsNullOrEmpty(img.EditedPngBase64)
                        ? img.EditedPngBase64
                        : img.OriginalPngBase64;
                    if (string.IsNullOrEmpty(b64)) continue;

                    var bmp = GetCachedBitmap(_imageCache, $"{img.Id}_{(img.IsReplacedOrEdited ? "e" : "o")}_{b64.Length}", b64);
                    if (bmp == null) continue;

                    using var imgPaint = new SKPaint { FilterQuality = SKFilterQuality.High };
                    if (page.IsBackgroundWatermarkImage(img))
                    {
                        if (wantsDarkPaper)
                        {
                            if (PdfPageRenderer.CanSafelyDarkInvertBackground(bmp, page))
                            {
                                imgPaint.ColorFilter = CreateDarkPaperColorFilter(paperColor);
                            }
                            else
                            {
                                darkBackgroundApplied = false;
                            }
                        }
                        else if (wantsSepiaPaper && PdfPageRenderer.CanSafelyDarkInvertBackground(bmp, page))
                        {
                            imgPaint.ColorFilter = CreateSepiaPaperColorFilter();
                        }
                    }

                    canvas.DrawBitmap(bmp, new SKRect((float)img.Left, (float)img.Top, (float)(img.Left + img.Width), (float)(img.Top + img.Height)), imgPaint);
                }

                if (wantsDarkPaper && !darkBackgroundApplied && !hasExplicitCustomInk)
                {
                    paperInkOverride = null;
                }

                if (!string.IsNullOrEmpty(page.InpaintedPagePngBase64))
                {
                    var overlay = GetCachedBitmap(_inpaintOverlayCache, $"ov_{page.PageIndex}_{page.InpaintedPagePngBase64.Length}", page.InpaintedPagePngBase64);
                    if (overlay != null)
                    {
                        canvas.DrawBitmap(overlay, new SKRect(0, 0, (float)page.WidthPt, (float)page.HeightPt));
                    }
                }

                foreach (var block in page.TextBlocks)
                {
                    if (!block.IsVisible) continue;
                    bool renderOriginalForBlock = ShouldRenderOriginalInCurrentMode(block, showTranslated);

                    PdfPageRenderer.DrawTextBlockOnCanvas(
                        canvas,
                        block,
                        renderOriginal: renderOriginalForBlock,
                        drawBackgroundMask: false,
                        shrinkToFitBox: false,
                        defaultInkOverride: paperInkOverride);

                    if (_isReadingMode && _readingTranslateMode == ReadingTranslateMode.ClickToTranslate && !renderOriginalForBlock)
                    {
                        using var barPaint = new SKPaint { Color = new SKColor(56, 189, 248, 215), Style = SKPaintStyle.Fill, IsAntialias = true };
                        canvas.DrawRoundRect(new SKRect((float)block.Left - 8f, (float)block.Top + 2f, (float)block.Left - 5f, (float)(block.Top + Math.Max(12, block.Height - 2))), 1.5f, 1.5f, barPaint);
                    }
                }
            }
            else
            {
                // Original pixel view, scanned PDF page, or fallback CoordinateFit when PDF content stream could not be stripped.
                var baseBmp = GetOrRenderBasePage(page.PageIndex);
                bool applyDarkPageFilter = wantsDarkPaper && CanSafelyDarkInvertPage(page, baseBmp);
                bool applySepiaPageFilter = wantsSepiaPaper && CanSafelyDarkInvertPage(page, baseBmp);

                if (baseBmp != null)
                {
                    using var basePaint = new SKPaint { FilterQuality = SKFilterQuality.High };
                    if (applyDarkPageFilter)
                    {
                        basePaint.ColorFilter = CreateDarkPaperColorFilter(paperColor);
                    }
                    else if (applySepiaPageFilter)
                    {
                        basePaint.ColorFilter = CreateSepiaPaperColorFilter();
                    }
                    canvas.DrawBitmap(baseBmp, new SKRect(0, 0, sheetW, sheetH), basePaint);
                }
                else
                {
                    canvas.DrawRect(0, 0, sheetW, sheetH, new SKPaint { Color = page.TextBlocks.Count > 0 ? paperColor : SKColors.White });
                }

                canvas.Scale(scale);

                // Restore ONLY foreground illustrations (never full-page background watermarks) in true original color.
                if ((applyDarkPageFilter || applySepiaPageFilter) && page.ImageElements.Count > 0)
                {
                    foreach (var img in page.ImageElements)
                    {
                        if (page.IsBackgroundWatermarkImage(img)) continue;
                        string? b64 = img.IsReplacedOrEdited && !string.IsNullOrEmpty(img.EditedPngBase64)
                            ? img.EditedPngBase64
                            : img.OriginalPngBase64;
                        if (string.IsNullOrEmpty(b64)) continue;

                        var bmp = GetCachedBitmap(_imageCache, $"{img.Id}_{(img.IsReplacedOrEdited ? "e" : "o")}_{b64.Length}", b64);
                        if (bmp != null)
                        {
                            canvas.DrawBitmap(bmp, new SKRect((float)img.Left, (float)img.Top, (float)(img.Left + img.Width), (float)(img.Top + img.Height)),
                                new SKPaint { FilterQuality = SKFilterQuality.High });
                        }
                    }
                }

                if (showTranslated)
                {
                    if (!string.IsNullOrEmpty(page.InpaintedPagePngBase64))
                    {
                        var overlay = GetCachedBitmap(_inpaintOverlayCache, $"ov_{page.PageIndex}_{page.InpaintedPagePngBase64.Length}", page.InpaintedPagePngBase64);
                        if (overlay != null)
                        {
                            canvas.DrawBitmap(overlay, new SKRect(0, 0, (float)page.WidthPt, (float)page.HeightPt));
                        }
                    }

                    foreach (var img in page.ImageElements.Where(im => im.IsReplacedOrEdited && !string.IsNullOrEmpty(im.EditedPngBase64)))
                    {
                        var bmp = GetCachedBitmap(_imageCache, $"{img.Id}_{img.EditedPngBase64!.Length}", img.EditedPngBase64!);
                        if (bmp != null)
                        {
                            canvas.DrawBitmap(bmp, new SKRect((float)img.Left, (float)img.Top, (float)(img.Left + img.Width), (float)(img.Top + img.Height)));
                        }
                    }

                    bool pageNeedsFullMask = false;
                    if (!page.IsContinuationPage && _project != null)
                    {
                        var origBlocksOnPage = _project.Pages
                            .Where(p => p.SourceOriginalPageIndex == page.SourceOriginalPageIndex)
                            .SelectMany(p => p.TextBlocks)
                            .Where(b => b.OriginalPageIndex == page.SourceOriginalPageIndex)
                            .ToList();

                        pageNeedsFullMask = origBlocksOnPage.Any(b =>
                            (b.IsTranslated && !b.ShowOriginalInstead) ||
                            HasStyleOverride(b) ||
                            Math.Abs(b.Top - b.OriginalTop) > 0.5 ||
                            b.PageIndex != b.OriginalPageIndex);

                        if (pageNeedsFullMask)
                        {
                            foreach (var ob in origBlocksOnPage)
                            {
                                if (!ob.UseTransparentBackground)
                                {
                                    var maskRect = new SKRect(
                                        (float)ob.OriginalLeft - 1.5f,
                                        (float)ob.OriginalTop - 1.5f,
                                        (float)(ob.OriginalLeft + ob.OriginalWidth + 3f),
                                        (float)(ob.OriginalTop + ob.OriginalHeight + 3f));

                                    foreach (var im in page.ImageElements.Where(i => i.Width >= 28 && i.Height >= 28 && !page.IsBackgroundWatermarkImage(i)))
                                    {
                                        float imBottom = (float)(im.Top + im.Height);
                                        float imTop = (float)im.Top;
                                        if (maskRect.Top < imBottom && maskRect.Bottom > imBottom)
                                        {
                                            maskRect.Top = imBottom + 1f;
                                        }
                                        else if (maskRect.Bottom > imTop && maskRect.Top < imTop)
                                        {
                                            maskRect.Bottom = imTop - 1f;
                                        }
                                    }

                                    if (maskRect.Height > 1f)
                                    {
                                        using var maskPaint = new SKPaint
                                        {
                                            Color = applyDarkPageFilter ? paperColor : PdfPageRenderer.ParseSkColor(ob.BackgroundColorHex, paperColor),
                                            Style = SKPaintStyle.Fill,
                                            IsAntialias = false
                                        };
                                        canvas.DrawRect(maskRect, maskPaint);
                                    }
                                }
                            }
                        }
                    }

                    SKColor? effectiveFallbackInk = explicitCustomInk ?? (applyDarkPageFilter
                        ? (_paperTheme == ReadingPaperTheme.MatchUiTheme ? uiTextColor : new SKColor(226, 232, 240))
                        : (applySepiaPageFilter ? new SKColor(43, 33, 24) : (SKColor?)null));

                    foreach (var block in page.TextBlocks)
                    {
                        if (!block.IsVisible) continue;
                        bool shouldDraw = page.IsContinuationPage ||
                                          pageNeedsFullMask ||
                                          (block.IsTranslated && !block.ShowOriginalInstead) ||
                                          HasStyleOverride(block);

                        if (shouldDraw)
                        {
                            bool renderOriginalForBlock = ShouldRenderOriginalInCurrentMode(block, showTranslated: true);

                            PdfPageRenderer.DrawTextBlockOnCanvas(
                                canvas,
                                block,
                                renderOriginal: renderOriginalForBlock,
                                drawBackgroundMask: false,
                                shrinkToFitBox: _isCoordinateFitMode,
                                defaultInkOverride: effectiveFallbackInk);
                        }
                    }
                }
            }
        }

        // 5. Interactive hover, selection & Click-to-Translate live progress overlays
        if (interactive)
        {
            if (!_isReadingMode)
            {
                foreach (var img in page.ImageElements)
                {
                    bool isSel = ReferenceEquals(img, _selectedImage);
                    bool isHov = ReferenceEquals(img, _hoveredImage);
                    if (isSel || isHov)
                    {
                        DrawHighlightBox(canvas, (float)img.Left, (float)img.Top, (float)img.Width, (float)img.Height,
                            new SKColor(56, 189, 248), isSel, scale);
                    }
                }
            }

            foreach (var block in page.TextBlocks)
            {
                bool isTranslating = ReferenceEquals(block, _translatingBlock);
                bool isSel = !_isReadingMode && ReferenceEquals(block, _selectedBlock);
                bool isHov = ReferenceEquals(block, _hoveredBlock) &&
                             (!_isReadingMode || _readingTranslateMode == ReadingTranslateMode.ClickToTranslate);

                if (isTranslating)
                {
                    DrawHighlightBox(canvas, (float)block.Left, (float)block.Top, (float)block.Width, (float)block.Height,
                        new SKColor(56, 189, 248), isSelected: true, scale);
                    using var badgeBg = new SKPaint { Color = new SKColor(14, 165, 233, 235), Style = SKPaintStyle.Fill, IsAntialias = true };
                    using var badgeTxt = new SKPaint { Color = SKColors.White, TextSize = 9.5f, IsAntialias = true, Typeface = SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Bold) };
                    var badgeRect = new SKRect((float)(block.Left + block.Width - 68), (float)block.Top - 16, (float)(block.Left + block.Width), (float)block.Top - 1);
                    canvas.DrawRoundRect(badgeRect, 4, 4, badgeBg);
                    canvas.DrawText("Çevriliyor...", badgeRect.Left + 6, badgeRect.Bottom - 4, badgeTxt);
                }
                else if (isSel || isHov)
                {
                    DrawHighlightBox(canvas, (float)block.Left, (float)block.Top, (float)block.Width, (float)block.Height,
                        _isReadingMode ? new SKColor(56, 189, 248) : new SKColor(99, 102, 241), isSel, scale);
                }
            }

            // Live marquee region inpaint selection rectangle
            if (!_isReadingMode && _isDrawingMarquee && _marqueePageIndex == page.PageIndex)
            {
                var rect = NormalizeRect(_marqueeStartPt, _marqueeEndPt);
                using var fill = new SKPaint { Color = new SKColor(56, 189, 248, 55), Style = SKPaintStyle.Fill };
                using var stroke = new SKPaint
                {
                    Color = new SKColor(56, 189, 248),
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = 1.6f / scale,
                    PathEffect = SKPathEffect.CreateDash([4f / scale, 3f / scale], 0)
                };
                canvas.DrawRect(rect, fill);
                canvas.DrawRect(rect, stroke);
            }
        }

        canvas.Restore();
    }

    private static void DrawHighlightBox(SKCanvas canvas, float x, float y, float w, float h, SKColor accent, bool isSelected, float scale)
    {
        var rect = new SKRect(x - 2, y - 2, x + w + 2, y + h + 2);
        using var fill = new SKPaint
        {
            Color = accent.WithAlpha(isSelected ? (byte)32 : (byte)18),
            Style = SKPaintStyle.Fill
        };
        using var stroke = new SKPaint
        {
            Color = accent.WithAlpha(isSelected ? (byte)245 : (byte)150),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = (isSelected ? 1.8f : 1.1f) / scale,
            IsAntialias = true
        };
        canvas.DrawRoundRect(rect, 3f / scale, 3f / scale, fill);
        canvas.DrawRoundRect(rect, 3f / scale, 3f / scale, stroke);

        if (isSelected)
        {
            float hs = 4.5f / scale;
            using var handleFill = new SKPaint { Color = SKColors.White, Style = SKPaintStyle.Fill };
            foreach (var pt in new[] { new SKPoint(rect.Left, rect.Top), new SKPoint(rect.Right, rect.Top), new SKPoint(rect.Left, rect.Bottom), new SKPoint(rect.Right, rect.Bottom) })
            {
                canvas.DrawCircle(pt, hs, handleFill);
                canvas.DrawCircle(pt, hs, stroke);
            }
        }
    }

    private bool TryHitTestPagePoint(Point screenDip, out int pageIndex, out SKPoint pagePt)
    {
        pageIndex = -1;
        pagePt = default;
        if (_project == null || _project.Pages.Count == 0) return false;

        float cursorYPt = TopPaddingPt;
        for (int i = 0; i < _project.Pages.Count; i++)
        {
            var page = _project.Pages[i];
            float pageW = (float)page.WidthPt;
            float pageH = (float)page.HeightPt;
            float totalRowW = _viewMode == CanvasViewMode.SideBySide ? (pageW * 2 + SideBySideGapPt) : pageW;
            float startXDip = (float)(ActualWidth - totalRowW * _zoom) * 0.5f - _scrollX;

            // In side-by-side mode, hit-test the interactive right (translated) sheet.
            float interactiveXDip = _viewMode == CanvasViewMode.SideBySide
                ? startXDip + (pageW + SideBySideGapPt) * _zoom
                : startXDip;
            float topDip = cursorYPt * _zoom - _scrollY;

            if (screenDip.X >= interactiveXDip && screenDip.X <= interactiveXDip + pageW * _zoom &&
                screenDip.Y >= topDip && screenDip.Y <= topDip + pageH * _zoom)
            {
                pageIndex = i;
                pagePt = new SKPoint((float)((screenDip.X - interactiveXDip) / _zoom), (float)((screenDip.Y - topDip) / _zoom));
                return true;
            }

            cursorYPt += pageH + PageGapPt;
        }

        return false;
    }

    private void CanvasSurface_MouseMove(object sender, MouseEventArgs e)
    {
        var pos = e.GetPosition(CanvasSurface);

        if (_isPanning)
        {
            _scrollX = _panStartScrollX - (float)(pos.X - _panStartScreen.X);
            _scrollY = Math.Max(0, _panStartScrollY - (float)(pos.Y - _panStartScreen.Y));
            InvalidateCanvas();
            return;
        }

        if (_isDrawingMarquee && TryHitTestPagePoint(pos, out int mPage, out var mPt) && mPage == _marqueePageIndex)
        {
            _marqueeEndPt = mPt;
            InvalidateCanvas();
            return;
        }

        if (_isDraggingBlock && _selectedBlock != null && TryHitTestPagePoint(pos, out int dPage, out var dPt) && dPage == _selectedBlock.PageIndex)
        {
            double dx = dPt.X - _dragStartPt.X;
            double dy = dPt.Y - _dragStartPt.Y;
            _selectedBlock.Left = Math.Max(4, _dragOrigLeft + dx);
            _selectedBlock.Top = Math.Max(4, _dragOrigTop + dy);
            InvalidateCanvas();
            return;
        }

        if (_toolMode == CanvasToolMode.SelectAndEdit && TryHitTestPagePoint(pos, out int pageIdx, out var pt))
        {
            var page = _project!.Pages[pageIdx];
            var hitBlock = page.TextBlocks.FirstOrDefault(b =>
                pt.X >= b.Left - 3 && pt.X <= b.Left + b.Width + 3 &&
                pt.Y >= b.Top - 3 && pt.Y <= b.Top + b.Height + 3);
            var hitImg = hitBlock == null
                ? page.ImageElements.FirstOrDefault(im =>
                    !page.IsBackgroundWatermarkImage(im) &&
                    pt.X >= im.Left && pt.X <= im.Left + im.Width &&
                    pt.Y >= im.Top && pt.Y <= im.Top + im.Height)
                : null;

            if (!ReferenceEquals(hitBlock, _hoveredBlock) || !ReferenceEquals(hitImg, _hoveredImage))
            {
                _hoveredBlock = hitBlock;
                _hoveredImage = hitImg;
                bool showHand = _isReadingMode
                    ? (_readingTranslateMode == ReadingTranslateMode.ClickToTranslate && hitBlock != null)
                    : (hitBlock != null || hitImg != null);
                CanvasSurface.Cursor = showHand ? Cursors.Hand : Cursors.Arrow;
                InvalidateCanvas();
            }
        }
    }

    private void CanvasSurface_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        Focus();
        var pos = e.GetPosition(CanvasSurface);
        if (!TryHitTestPagePoint(pos, out int pageIdx, out var pt))
        {
            SelectBlock(null);
            return;
        }

        if (_toolMode == CanvasToolMode.MarqueeInpaint)
        {
            _isDrawingMarquee = true;
            _marqueePageIndex = pageIdx;
            _marqueeStartPt = pt;
            _marqueeEndPt = pt;
            CanvasSurface.CaptureMouse();
            InvalidateCanvas();
            return;
        }

        var page = _project!.Pages[pageIdx];
        var hitBlock = page.TextBlocks.FirstOrDefault(b =>
            pt.X >= b.Left - 3 && pt.X <= b.Left + b.Width + 3 &&
            pt.Y >= b.Top - 3 && pt.Y <= b.Top + b.Height + 3);

        if (_isReadingMode)
        {
            if (hitBlock != null)
            {
                if (_readingTranslateMode == ReadingTranslateMode.ClickToTranslate)
                {
                    if (_readingClickRevealedIds.Contains(hitBlock.Id))
                    {
                        // Clicking an already-revealed Turkish block toggles it cleanly back to Original.
                        _readingClickRevealedIds.Remove(hitBlock.Id);
                        InvalidateCanvas();
                    }
                    else if (hitBlock.IsTranslated && !string.IsNullOrWhiteSpace(hitBlock.TranslatedText))
                    {
                        // Pre-translated or previously translated block reveals Turkish in 0ms!
                        _readingClickRevealedIds.Add(hitBlock.Id);
                        InvalidateCanvas();
                    }
                    else
                    {
                        // Not translated yet — trigger instant async translation for this block.
                        BlockClickedInReadingMode?.Invoke(hitBlock);
                    }
                }
                else if (hitBlock.IsTranslated)
                {
                    // In FullTranslated mode, clicking a paragraph optionally lets you peek at Original <-> Turkish!
                    if (!_readingPeekOriginalIds.Add(hitBlock.Id))
                    {
                        _readingPeekOriginalIds.Remove(hitBlock.Id);
                    }
                    InvalidateCanvas();
                }
            }
            return;
        }

        if (hitBlock != null)
        {
            SelectBlock(hitBlock);
            _isDraggingBlock = true;
            _dragStartPt = new Point(pt.X, pt.Y);
            _dragOrigLeft = hitBlock.Left;
            _dragOrigTop = hitBlock.Top;
            CanvasSurface.CaptureMouse();
            return;
        }

        var hitImg = page.ImageElements.FirstOrDefault(im =>
            !page.IsBackgroundWatermarkImage(im) &&
            pt.X >= im.Left && pt.X <= im.Left + im.Width &&
            pt.Y >= im.Top && pt.Y <= im.Top + im.Height);

        if (hitImg != null)
        {
            SelectImage(hitImg);
            return;
        }

        SelectBlock(null);
    }

    private void CanvasSurface_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_isDrawingMarquee)
        {
            _isDrawingMarquee = false;
            CanvasSurface.ReleaseMouseCapture();
            var rect = NormalizeRect(_marqueeStartPt, _marqueeEndPt);
            int pIdx = _marqueePageIndex;
            _marqueePageIndex = -1;
            InvalidateCanvas();

            if (rect.Width >= 8 && rect.Height >= 8 && pIdx >= 0)
            {
                MarqueeInpaintCompleted?.Invoke(pIdx, rect);
            }
            return;
        }

        if (_isDraggingBlock && _selectedBlock != null)
        {
            _isDraggingBlock = false;
            CanvasSurface.ReleaseMouseCapture();
            if (Math.Abs(_selectedBlock.Left - _dragOrigLeft) > 1.5 || Math.Abs(_selectedBlock.Top - _dragOrigTop) > 1.5)
            {
                BlockMoved?.Invoke(_selectedBlock, _dragOrigLeft, _dragOrigTop, _selectedBlock.Left, _selectedBlock.Top);
            }
        }
    }

    private void CanvasSurface_MouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        _isPanning = true;
        _panStartScreen = e.GetPosition(CanvasSurface);
        _panStartScrollX = _scrollX;
        _panStartScrollY = _scrollY;
        CanvasSurface.Cursor = Cursors.ScrollAll;
        CanvasSurface.CaptureMouse();
    }

    private void CanvasSurface_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_isPanning)
        {
            _isPanning = false;
            CanvasSurface.ReleaseMouseCapture();
            CanvasSurface.Cursor = _toolMode == CanvasToolMode.MarqueeInpaint ? Cursors.Cross : Cursors.Arrow;
        }
    }

    private void CanvasSurface_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            float factor = e.Delta > 0 ? 1.12f : 0.89f;
            SetZoom(_zoom * factor);
        }
        else if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            _scrollX -= e.Delta * 0.45f;
            InvalidateCanvas();
        }
        else
        {
            _scrollY = Math.Max(0, _scrollY - e.Delta * 0.55f);
            InvalidateCanvas();
        }
        e.Handled = true;
    }

    private bool ShouldRenderOriginalInCurrentMode(EditableTextBlock block, bool showTranslated)
    {
        if (!showTranslated) return true;
        if (_isReadingMode)
        {
            if (_readingTranslateMode == ReadingTranslateMode.ClickToTranslate)
            {
                // Always start in Original even if whole PDF is already translated; show Turkish only for clicked paragraphs!
                return !(block.IsTranslated && _readingClickRevealedIds.Contains(block.Id));
            }
            // FullTranslated mode: show Turkish unless user clicked this block to peek original.
            return !block.IsTranslated || _readingPeekOriginalIds.Contains(block.Id);
        }
        return !block.IsTranslated || block.ShowOriginalInstead;
    }

    private static SKColorFilter CreateDarkPaperColorFilter(SKColor targetPaper)
    {
        // Maps pure white (1,1,1) -> targetPaper and black (0,0,0) -> soft readable light gray (0.88,0.90,0.94).
        float tr = targetPaper.Red / 255f;
        float tg = targetPaper.Green / 255f;
        float tb = targetPaper.Blue / 255f;
        const float ir = 0.88f, ig = 0.90f, ib = 0.94f;
        float[] matrix =
        [
            tr - ir, 0, 0, 0, ir,
            0, tg - ig, 0, 0, ig,
            0, 0, tb - ib, 0, ib,
            0, 0, 0, 1, 0
        ];
        return SKColorFilter.CreateColorMatrix(matrix);
    }

    private static SKColorFilter CreateSepiaPaperColorFilter()
    {
        // Softly warms pure white paper toward sepia (#F6EFE0) while keeping dark blueprint lines crisp.
        float[] matrix =
        [
            246f / 255f, 0, 0, 0, 0,
            0, 239f / 255f, 0, 0, 0,
            0, 0, 224f / 255f, 0, 0,
            0, 0, 0, 1, 0
        ];
        return SKColorFilter.CreateColorMatrix(matrix);
    }

    private static bool HasStyleOverride(EditableTextBlock block) =>
        !string.Equals(block.FontFamily, block.OriginalFontFamily, StringComparison.OrdinalIgnoreCase) ||
        Math.Abs(block.FontSizePt - block.OriginalFontSizePt) > 0.2 ||
        Math.Abs(block.LineHeightMultiplier - block.OriginalLineHeightMultiplier) > 0.05 ||
        !string.Equals(block.TextColorHex, "#111111", StringComparison.OrdinalIgnoreCase);

    private static SKRect NormalizeRect(SKPoint a, SKPoint b) =>
        new(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X), Math.Max(a.Y, b.Y));

    private static SKBitmap? GetCachedBitmap(Dictionary<string, SKBitmap> cache, string key, string base64)
    {
        if (cache.TryGetValue(key, out var existing)) return existing;
        try
        {
            var bmp = SKBitmap.Decode(Convert.FromBase64String(base64));
            if (bmp != null) cache[key] = bmp;
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private static void DrawSubtleDotGrid(SKCanvas canvas, int w, int h, SKColor bg)
    {
        bool isDark = (bg.Red + bg.Green + bg.Blue) < 380;
        using var dotPaint = new SKPaint
        {
            Color = isDark ? new SKColor(255, 255, 255, 13) : new SKColor(15, 23, 42, 22),
            IsAntialias = false
        };
        const int step = 28;
        for (int y = 14; y < h; y += step)
        {
            for (int x = 14; x < w; x += step)
            {
                canvas.DrawPoint(x, y, dotPaint);
            }
        }
    }

    private static SKColor GetThemeSkColor(string resourceKey, SKColor fallback)
    {
        if (Application.Current?.Resources[resourceKey] is System.Windows.Media.SolidColorBrush b)
        {
            return new SKColor(b.Color.R, b.Color.G, b.Color.B, b.Color.A);
        }
        return fallback;
    }
}
