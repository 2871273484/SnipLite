using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace SnipLite;

internal enum CaptureMode
{
    Snip,
    Ocr,
    Translation,
    Qr
}

/// <summary>
/// Full virtual-screen overlay: freeze the desktop, pick a region, annotate it,
/// then copy / save / pin. All maths are in physical pixels so mixed-DPI
/// setups behave the same everywhere.
/// </summary>
internal sealed partial class CaptureForm : Form
{
    private const int MagnifierSize = 168;
    private const int MaxStrokeWidth = 100;

    private readonly Rectangle _virtual;
    private readonly Rectangle _initialSizeViewport;
    private readonly Bitmap _screenshot;
    private readonly bool _ocrCapture;
    private readonly bool _translationCapture;
    private readonly bool _qrCaptureOnly;
    private readonly AppSettings _settings;
    private readonly Font _badgeFont;
    private readonly AnnotationBar _bar = new();
    private readonly List<Shape> _shapes = new();
    private readonly Stack<List<Shape>> _undo = new();
    private readonly Stack<List<Shape>> _redo = new();
    private string? _slider;
    private int? _strokeWidthPreview;
    private Bitmap? _annotationLayer;
    private Rectangle _annotationCrop;
    private bool _annotationDirty = true;
    private Color _drawingColor = AnnotationBar.Palette[3];
    private Color _markerColor = AnnotationBar.Palette[6];
    private bool _hexColor;
    private int _magnifierZoom;
    private readonly DesktopTargets? _targets;
    private Rectangle _hoverTarget;
    private Rectangle _hoverWindow;
    private Rectangle _pressTarget;
    private readonly HashSet<Rectangle> _targetCandidates = new();
    private Point? _targetCandidatePoint;
    private bool _wheelTargetSelected;
    private int _targetWheelRemainder;
    private int _targetWheelSteps;
    private long _targetWheelTime;
    private bool _targetBusy;
    private readonly System.Windows.Forms.Timer _targetTimer = new() { Interval = 60 };
    private Point? _lastResolvedTargetPoint;
    private long _lastTargetResolvedAt;
    private long _lastTargetQuery;
    private readonly HashSet<Point> _automationPoints = new();
    private long _lastAutomationQuery;
    private Point? _lastAutomationPoint;
    private long _lastAutomationResolvedAt;
    private readonly Rectangle? _preset;
    private readonly Win32.CursorSnapshot? _outputCursor;
    private CaptureKeyboardHook? _keyboardHook;
    private readonly List<ContextMenuStrip> _optionMenus = new();
    private CaptureCrosshair? _crosshair;

    private Shape? _current;
    private Point _anchor;
    private Point _cursor;
    private Rectangle _selection;
    private Rectangle _selectionSizeBadge;
    private bool _sizeBadgePressed;
    private bool _sizeEditorOpen;
    private bool _dragging;
    private bool _hasSelection;
    private bool _showMagnifier;
    private bool _finished;
    private bool _resourcesReleased;
    private int _dragMode; // 0 = idle, 1 = new selection / drawing, 2 = move, 3+ = resize anchor
    private Rectangle _dragStartSelection;
    private Point _dragStartCursor;
    private bool _resultPin;
    private bool _barVisible;
    private readonly ToolTip _toolTip = new() { InitialDelay = 400, ReshowDelay = 100 };
    private string _hoverHint = "";
    private Rectangle _lastMagnifierBounds;
    private bool MagnifierVisible => _showMagnifier || _dragMode >= 3 || _settings.AutoMagnifier && !_hasSelection;
    private bool DrawingRectangleOrEllipse => _dragMode == 1 && _current is (RectShape or EllipseShape);

    public event Action<CaptureResult?>? Done;
    public event Action<string, Rectangle>? PluginRequested;
    internal event Func<string, Task>? ScreenshotPluginRequested;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal IReadOnlySet<string> ScreenshotPluginIds { get; init; } = new HashSet<string>();
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal IReadOnlySet<string> ExtraHiddenButtons { get; init; } = new HashSet<string>();
    internal Func<bool>? IsCompanionWindowActive;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public IReadOnlyList<(string Id, string Title, Image? Icon)> PluginButtons { get; set; } = Array.Empty<(string, string, Image?)>();

    public CaptureForm(Rectangle virtualScreen, CaptureMode mode, AppSettings settings, Rectangle? preset = null, bool showFrozenCursor = true, Bitmap? background = null)
    {
        _virtual = virtualScreen;
        _initialSizeViewport = LocalTarget(Screen.FromPoint(Win32.CursorPosition()).Bounds);
        if (_initialSizeViewport.IsEmpty) _initialSizeViewport = new Rectangle(Point.Empty, _virtual.Size);
        _ocrCapture = mode == CaptureMode.Ocr;
        _translationCapture = mode == CaptureMode.Translation;
        _qrCaptureOnly = mode == CaptureMode.Qr;
        _settings = settings;
        _translationProvider = TranslationProviders.Create(settings.TranslationProvider);
        _hexColor = settings.ColorHex;
        _magnifierZoom = settings.MagnifierZoom;
        _preset = preset;
        if (background is null && (settings.DetectWindows || settings.DetectElements)) _targets = new DesktopTargets();

        if (background is not null)
        {
            // Caller transfers ownership. Used to annotate an existing pin without a fresh snip.
            _screenshot = background;
        }
        else
        {
            var captureCursor = settings.CaptureCursor && !settings.DisableCursorCapture;
            _screenshot = ScreenCapture.Capture(_virtual, PixelFormat.Format32bppPArgb,
                includeCursor: captureCursor && showFrozenCursor);
            if (captureCursor && !showFrozenCursor) _outputCursor = Win32.CaptureCursor();
        }

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        DoubleBuffered = true;
        BackColor = Color.Black;
        Cursor = Cursors.Cross;
        KeyPreview = true;
        Text = "SnipLite";

        _badgeFont = new Font("Consolas", 10f, FontStyle.Bold);
        _targetTimer.Tick += (_, _) =>
        {
            if (!_finished && !_hasSelection && !_dragging && Visible) UpdateTarget();
        };
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) ReleaseResources();
        base.Dispose(disposing);
    }

    private void RefreshInterfaceLanguage()
    {
        if (IsDisposed) return;
        _hoverHint = "";
        _toolTip.Hide(this);
        Invalidate();
    }

    private float Ui => DeviceDpi / 96f;

    private int Zoom => Math.Clamp(_magnifierZoom, 2, 16);

    private int AnchorHit => (int)Math.Round(8 * Ui);

    protected override void OnShown(EventArgs e)
    {
        Localization.LanguageService.Changed += RefreshInterfaceLanguage;

        Win32.SetWindowPos(Handle, Win32.HWND_TOPMOST,
            _virtual.X, _virtual.Y, _virtual.Width, _virtual.Height,
            Win32.SWP_SHOWWINDOW | Win32.SWP_NOACTIVATE);

        _bar.Scale = Ui;
        _bar.Accent = _settings.Accent;
        if (_preset is Rectangle preset)
        {
            preset.Offset(-_virtual.X, -_virtual.Y);
            _selection = Rectangle.Intersect(preset, new Rectangle(Point.Empty, _virtual.Size));
            _hasSelection = _selection.Width > 0 && _selection.Height > 0;
        }
        if (_settings.BlockLeftWindows || _settings.BlockRightWindows || _settings.IgnoreInjectedCopy)
            _keyboardHook = new CaptureKeyboardHook(Handle, _settings);

        Activate();
        _cursor = CursorToLocal();
        if (_settings.ShowCrosshair) _crosshair = new CaptureCrosshair(this, _virtual, _settings.Accent);
        UpdateCursor();
        if (!_hasSelection) UpdateTarget();
        if (_targets is not null) _targetTimer.Start();
        Invalidate();
        base.OnShown(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        ReleaseResources();
        base.OnFormClosed(e);

        // the 4K screenshot and its buffers are gone; hand the pages back
        if (!_settings.KeepResponsive) GC.Collect(2, GCCollectionMode.Aggressive, true, true);
    }

    private void ReleaseResources()
    {
        if (_resourcesReleased) return;
        _resourcesReleased = true;
        _finished = true;
        Localization.LanguageService.Changed -= RefreshInterfaceLanguage;
        _recognitionVersion++;
        CancelRecognition();
        CancelTranslation();
        ClearTranslationImages();
        _targetTimer.Stop(); _targetTimer.Dispose();
        _crosshair?.Dispose(); _crosshair = null;
        _keyboardHook?.Dispose();
        _toolTip.Dispose();
        var menus = _optionMenus.ToArray(); _optionMenus.Clear();
        // ToolStrip's modal filter is still unwinding during Closed / owner
        // closure. Release menus on the next UI turn, never inside Closed.
        foreach (var menu in menus) SnipMenu.DisposeAfterClose(menu);

        _caretTimer?.Stop();
        _caretTimer?.Dispose();
        _caretTimer = null;
        _textFont?.Dispose();
        _textFont = null;

        _recordingLive = false;
        _liveEditorTimer?.Dispose();
        _liveEditorTimer = null;
        ReleaseLiveSource();
        _outputCursor?.Dispose();
        _screenshot.Dispose();
        _annotationLayer?.Dispose();
        _badgeFont.Dispose();
        Cursor = Cursors.Cross;
        _textCursor?.Dispose(); _textCursor = null;
    }

    // ---------------------------------------------------------------- paint

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        if (_recordingLive) DrawPluginFrame(g, e.ClipRectangle);
        else g.DrawImageUnscaled(_screenshot, 0, 0);

        // While the rubber band is being dragged _hasSelection is still false,
        // so use the geometry itself to decide what to paint.
        var region = _selection.Width > 0 && _selection.Height > 0;

        if (!_recordingLive) using (var dim = new SolidBrush(Color.FromArgb(Math.Clamp(_settings.MaskOpacity, 0, 200), Color.FromArgb(_settings.CaptureMaskColor))))
        {
            if (region || !_hoverTarget.IsEmpty && !_dragging)
            {
                // four bands instead of a Region: same pixels, a fraction of the cost
                var s = region ? _selection : _hoverTarget;

                g.FillRectangle(dim, 0, 0, _virtual.Width, s.Top);
                g.FillRectangle(dim, 0, s.Bottom, _virtual.Width, _virtual.Height - s.Bottom);
                g.FillRectangle(dim, 0, s.Top, s.Left, s.Height);
                g.FillRectangle(dim, s.Right, s.Top, _virtual.Width - s.Right, s.Height);
            }
            else
            {
                g.FillRectangle(dim, 0, 0, _virtual.Width, _virtual.Height);
            }
        }

        if (region)
        {
            var state = g.Save();
            g.SetClip(_selection, CombineMode.Intersect);

            DrawTranslationOverlay(g, Point.Empty);
            if (_shapes.Count > 0 || _current is not null)
                DrawCaptureAnnotations(g, Crop, Crop.Location);
            else if (_recordingLive)
                lock (_liveGate) _liveHasAnnotations = false;
            DrawTextPreview(g);
            if (_activeText is not null && !_ocrMode)
            {
                var bounds = _ime is not null && _textFont is not null
                    ? TextEditLayout.Bounds(g, _textFont, _textText, _textAnchor) : _activeText.Bounds(g);
                bounds.Inflate(3 * Ui, 3 * Ui);
                using var outline = new Pen(_bar.Accent, Ui) { DashStyle = DashStyle.Dash };
                g.DrawRectangle(outline, bounds.X, bounds.Y, bounds.Width, bounds.Height);
                var handle = TextResizeHandle(g, _activeText);
                using var handleFill = new SolidBrush(Color.White); g.FillRectangle(handleFill, handle);
                using var handleEdge = new Pen(_bar.Accent, Ui); g.DrawRectangle(handleEdge, handle);
            }
            DrawOcrSelection(g);

            g.Restore(state);

            DrawSelection(g, !_recordingLive && _settings.CaptureAnchors && _hasSelection && !_ocrMode && !_recognitionBusy);
            DrawAnnotationSelection(g);

            if (_hasSelection && (!_recordingLive || !_selection.Contains(e.ClipRectangle) || _bar.Bounds.IntersectsWith(e.ClipRectangle)))
            {
                _bar.CanUndo = _undo.Count > 0;
                _bar.CanRedo = _redo.Count > 0;
                _bar.AttachedPanelHeight = _pluginPanel is { IsDisposed: false } panel ? panel.Height : TranslationVisible ? _translationPanel!.Height : 0;
                _bar.HiddenButtons = ExtraHiddenButtons.Count == 0
                    ? _settings.HiddenToolbarButtons
                    : _settings.HiddenToolbarButtons.Concat(ExtraHiddenButtons).ToHashSet(StringComparer.Ordinal);
                _bar.ButtonOrder = _settings.ToolbarButtonOrder;
                _bar.PluginButtons = PluginButtons;
                _bar.Layout(_selection, _virtual.Size);
                LayoutTranslationPanel();
                PositionPluginPanel();
                _barVisible = _bar.Visible;
                if (_barVisible) _bar.Render(g);
            }
            else if (!_hasSelection)
            {
                _barVisible = false;
            }
        }
        else
        {
            _barVisible = false;

            if (_settings.ShowCrosshair && _crosshair is null)
            {
                using var cross = new Pen(Color.FromArgb(190, 0, 174, 255), 1f);
                g.DrawLine(cross, _cursor.X, 0, _cursor.X, _virtual.Height);
                g.DrawLine(cross, 0, _cursor.Y, _virtual.Width, _cursor.Y);
            }
            if (!_hoverTarget.IsEmpty && !_dragging)
            {
                using var hover = new Pen(_settings.Accent, _settings.CaptureBorderWidth);
                g.DrawRectangle(hover, _hoverTarget);
            }
            if (_settings.CaptureShortcutHints)
            {
                var hint = UiText.T("拖动框选 / 单击窗口 · 右键取消 · Alt 放大镜");
                var box = new Rectangle((int)(20 * Ui), _virtual.Height - (int)(42 * Ui), (int)(600 * Ui), (int)(28 * Ui));
                FluentDrawing.Surface(g, box, 6 * Ui, AppTheme.Current.Card);
                TextRenderer.DrawText(g, hint, Font, box, AppTheme.Current.Text, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }
        }

        if (MagnifierVisible)
            DrawMagnifier(g);

        DrawSelectionBadge(g);
        if (_hasSelection && _strokeWidthPreview is int width) DrawStrokeWidthPreview(g, width);
    }

    private void DrawStrokeWidthPreview(Graphics g, int width)
    {
        var diameter = width * Ui;
        var center = new PointF(_selection.Left + _selection.Width / 2f, _selection.Top + _selection.Height / 2f);
        var sample = new RectangleF(center.X - diameter / 2, center.Y - diameter / 2, diameter, diameter);
        var state = g.Save();
        g.SmoothingMode = SmoothingMode.AntiAlias;

        var rim = RectangleF.Inflate(sample, Ui, Ui);
        using var darkEdge = new Pen(Color.FromArgb(200, Color.Black), 3 * Ui);
        using var lightEdge = new Pen(Color.White, Ui);
        g.DrawEllipse(darkEdge, rim);
        g.DrawEllipse(lightEdge, rim);
        if (_bar.Tool is not (ToolKind.Mosaic or ToolKind.Eraser))
        {
            var color = _bar.Tool == ToolKind.Marker ? Color.FromArgb(255 * _bar.MarkerOpacity / 100, _bar.Color) : _bar.Color;
            using var ink = new SolidBrush(color);
            g.FillEllipse(ink, sample);
        }

        var label = $"{Math.Round(diameter)} / {Math.Round(MaxStrokeWidth * Ui)} px";
        var size = g.MeasureString(label, _badgeFont);
        var padding = 6 * Ui;
        var box = new RectangleF(center.X - size.Width / 2 - padding, sample.Bottom + 6 * Ui,
            size.Width + 2 * padding, size.Height + padding);
        if (box.Bottom > ClientSize.Height) box.Y = sample.Top - box.Height - 6 * Ui;
        box.X = Math.Clamp(box.X, 0, Math.Max(0, ClientSize.Width - box.Width));
        using var text = new SolidBrush(AppTheme.Current.Text);
        FluentDrawing.Surface(g, box, 5 * Ui, AppTheme.Current.Card, AppTheme.Current.Border);
        g.DrawString(label, _badgeFont, text, box.Left + padding, box.Top + padding / 2);
        g.Restore(state);
    }

    private void DrawSelection(Graphics g, bool handles)
    {
        var r = _selection;

        // Draw the frame one pixel outside the crop so it can never end up in
        // the captured bitmap (it used to look like a captured guide line).
        using (var pen = new Pen(_settings.Accent, _settings.CaptureBorderWidth))
            g.DrawRectangle(pen, r.X - 1, r.Y - 1, r.Width + 1, r.Height + 1);

        if (handles)
        {
            var handle = Math.Max(8, (int)Math.Round(8 * Ui));
            var state = g.Save();
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var brush = new SolidBrush(Color.FromArgb(_settings.CaptureAnchorColor | unchecked((int)0xFF000000)));
            using var halo = new Pen(Color.FromArgb(150, Color.Black), Math.Max(3, 3 * Ui));
            using var edge = new Pen(_settings.Accent, Math.Max(1, 1.5f * Ui));
            foreach (var p in Anchors(r))
            {
                var bounds = new Rectangle(Math.Clamp(p.X - handle / 2, 2, Math.Max(2, _virtual.Width - handle - 2)),
                    Math.Clamp(p.Y - handle / 2, 2, Math.Max(2, _virtual.Height - handle - 2)), handle, handle);
                g.DrawRectangle(halo, bounds);
                g.FillRectangle(brush, bounds);
                g.DrawRectangle(edge, bounds);
            }
            g.Restore(state);
        }
    }

    private void DrawSelectionBadge(Graphics g)
    {
        _selectionSizeBadge = Rectangle.Empty;
        var hasRegion = _selection.Width > 0 && _selection.Height > 0;
        var r = hasRegion ? _selection : new Rectangle(_initialSizeViewport.Location,
            CaptureRegionForm.DefaultRegionSize(_initialSizeViewport.Size));
        if (_settings.HideOnePixelHint && r.Width <= 1 && r.Height <= 1) return;

        var label = $"{r.Width} × {r.Height}";
        var size = g.MeasureString(label, _badgeFont);
        var padding = (int)Math.Ceiling(6 * Ui);
        var screenSelection = r; screenSelection.Offset(_virtual.Location);
        var viewport = Screen.FromRectangle(screenSelection).Bounds;
        viewport.Offset(-_virtual.X, -_virtual.Y);
        viewport = Rectangle.Intersect(viewport, new Rectangle(Point.Empty, _virtual.Size));
        var obstacle = _barVisible ? _bar.Bounds : Rectangle.Empty;
        if (TranslationVisible) obstacle = Rectangle.Union(obstacle, _translationPanel!.Bounds);
        var badgeSize = new Size((int)Math.Ceiling(size.Width) + padding * 2, (int)Math.Ceiling(size.Height) + padding);
        var gap = (int)Math.Ceiling(10 * Ui);
        var box = hasRegion
            ? SelectionBadgeBounds(r, badgeSize, viewport, obstacle, gap)
            : new Rectangle(_initialSizeViewport.Left + gap, _initialSizeViewport.Top + gap, badgeSize.Width, badgeSize.Height);
        if (!_dragging) _selectionSizeBadge = box;

        using var text = new SolidBrush(AppTheme.Current.Text);
        var border = SelectionSizeHit(_cursor) ? _settings.Accent : AppTheme.Current.Border;
        FluentDrawing.Surface(g, box, 6 * Ui, AppTheme.Current.Card, border);
        g.DrawString(label, _badgeFont, text, box.X + padding, box.Y + padding / 2);
    }

    internal static Rectangle SelectionBadgeBounds(Rectangle selection, Size size, Rectangle viewport, Rectangle obstacle, int gap)
    {
        size = new Size(Math.Min(size.Width, viewport.Width), Math.Min(size.Height, viewport.Height));
        Rectangle Place(int x, int y) => new(Math.Clamp(x, viewport.Left, viewport.Right - size.Width),
            Math.Clamp(y, viewport.Top, viewport.Bottom - size.Height), size.Width, size.Height);
        // Prefer outside the upper-left corner. At the screen edge move inside,
        // leaving the corner handle exposed; the toolbar may itself be above the crop.
        var above = Place(selection.Left, selection.Top - size.Height - gap);
        var inside = Place(selection.Left + gap, selection.Top + gap);
        if (selection.Top - size.Height - gap >= viewport.Top && !above.IntersectsWith(obstacle)) return above;
        if (!inside.IntersectsWith(obstacle)) return inside;
        var belowBar = Place(selection.Left + gap, obstacle.Bottom + gap);
        if (!belowBar.IntersectsWith(obstacle)) return belowBar;
        var rightOfBar = Place(obstacle.Right + gap, selection.Top + gap);
        if (!rightOfBar.IntersectsWith(obstacle)) return rightOfBar;
        return above;
    }

    private void DrawMagnifier(Graphics g)
    {
        var size = (int)Math.Round(MagnifierSize * Ui);
        var sourceSize = Math.Max(3, size / Zoom);
        if (sourceSize % 2 == 0) sourceSize--;
        size = sourceSize * Zoom;
        var source = new Rectangle(
            _cursor.X - sourceSize / 2,
            _cursor.Y - sourceSize / 2,
            sourceSize,
            sourceSize);

        var gap = (int)Math.Round(24 * Ui);
        var box = new Rectangle(_cursor.X + gap, _cursor.Y + gap, size, size);
        if (box.Right > _virtual.Width) box.X = _cursor.X - gap - size;
        if (box.Bottom > _virtual.Height) box.Y = _cursor.Y - gap - size;

        g.InterpolationMode = InterpolationMode.NearestNeighbor;
        g.PixelOffsetMode = PixelOffsetMode.Half;

        using (var bg = new SolidBrush(Color.FromArgb(235, 20, 20, 20)))
            g.FillRectangle(bg, box);

        g.DrawImage(_screenshot, box, source, GraphicsUnit.Pixel);
        if (_selection.Width > 0 && _selection.Height > 0)
        {
            var state = g.Save();
            g.SetClip(box);
            g.TranslateTransform(box.X - source.X * Zoom, box.Y - source.Y * Zoom);
            g.ScaleTransform(Zoom, Zoom);
            if (_settings.MagnifierMask)
            {
                using var region = new Region(source); region.Exclude(_selection);
                using var dim = new SolidBrush(Color.FromArgb(_settings.MaskOpacity, Color.FromArgb(_settings.CaptureMaskColor)));
                g.FillRegion(dim, region);
            }
            if (_settings.MagnifierBorder)
            { using var selectionPen = new Pen(_settings.Accent, 1f / Zoom); g.DrawRectangle(selectionPen, _selection); }
            if (_settings.MagnifierAnchors && _hasSelection)
            { using var anchor = new SolidBrush(Color.FromArgb(_settings.CaptureAnchorColor)); foreach (var p in Anchors(_selection)) g.FillRectangle(anchor, p.X - 1, p.Y - 1, 2, 2); }
            g.Restore(state);
        }

        using (var border = new Pen(Color.FromArgb(255, 0, 174, 255), 1f))
            g.DrawRectangle(border, box.X, box.Y, box.Width - 1, box.Height - 1);

        // highlight the pixel under the cursor
        var cell = box.Width / (float)sourceSize;
        var focus = new RectangleF(
            box.X + (_cursor.X - source.X) * cell,
            box.Y + (_cursor.Y - source.Y) * cell,
            cell, cell);
        MagnifierReticle.Draw(g, box, focus, Ui, _settings.Accent);

        var pixel = _screenshot.GetPixel(_cursor.X, _cursor.Y);
        var info = $"{CoordinateText()}\n{ColorValue(pixel)}" + (_settings.MagnifierHints ? UiText.T("\nC 复制颜色 · Shift 切换 RGB / HEX") + (_settings.CopyCoordinatesHotkey == Keys.None ? "" : Localization.LanguageService.Format("\n{0} 复制坐标", HotkeyDefinitions.Format(_settings.CopyCoordinatesHotkey))) : "");
        var labelSize = g.MeasureString(info, _badgeFont);
        var label = new Rectangle(Math.Clamp(box.X, 0, Math.Max(0, _virtual.Width - (int)labelSize.Width - 12)), Math.Max(0, box.Y - (int)labelSize.Height - 8), (int)labelSize.Width + 12, (int)labelSize.Height + 6);
        using var labelText = new SolidBrush(AppTheme.Current.Text);
        FluentDrawing.Surface(g, label, 6 * Ui, AppTheme.Current.Card);
        g.DrawString(info, _badgeFont, labelText, label.X + 6, label.Y + 3);
        _lastMagnifierBounds = Rectangle.Inflate(Rectangle.Union(box, label), 3, 3);
    }

    private static IEnumerable<Point> Anchors(Rectangle r)
    {
        var cx = r.X + r.Width / 2;
        var cy = r.Y + r.Height / 2;

        yield return new Point(r.X, r.Y);
        yield return new Point(cx, r.Y);
        yield return new Point(r.Right, r.Y);
        yield return new Point(r.X, cy);
        yield return new Point(r.Right, cy);
        yield return new Point(r.X, r.Bottom);
        yield return new Point(cx, r.Bottom);
        yield return new Point(r.Right, r.Bottom);
    }

    // ---------------------------------------------------------------- input

    private string? ToolbarHitTest(Point point) => _barVisible ? _bar.HitTest(point) : null;
    private bool ToolbarContains(Point point) => _barVisible && _bar.Bounds.Contains(point);
    private bool SelectionSizeHit(Point point) => !_finished && !_sizeEditorOpen && !_dragging
        && _dragMode == 0 && !_recognitionBusy && _selectionSizeBadge.Contains(point);

    protected override void OnMouseDown(MouseEventArgs e)
    {
        _crosshair?.Hide();
        if (e.Button == MouseButtons.Right)
        {
            Capture = false;
            Cancel();
            return;
        }
        if (e.Button == MouseButtons.Middle && _hasSelection) { ExecuteAction(_settings.MiddleClickAction, _settings.MiddleClickExit); return; }
        if (e.Button != MouseButtons.Left) return;

        var p = Clamp(e.Location);
        _cursor = p;

        if (_pluginPanel is null && SelectionSizeHit(p))
        {
            _sizeBadgePressed = true;
            Capture = true;
            return;
        }

        if (_ocrMode || _recognitionBusy)
        {
            var command = ToolbarHitTest(p);
            if (command == "ocr") { ExitRecognition(); return; }
            if (command == "ocrtextcopy") { CopyOcrText(allIfUnselected: true); return; }
            if (command is not null) { ExitRecognition(); Command(command); return; }
            if (_recognitionBusy) return;
            if (ToolbarContains(p)) return;
            _ocrAnchor = _ocrDocument?.HitTest(new PointF(p.X - _ocrCrop.X, p.Y - _ocrCrop.Y), tolerance: 16 * Ui) ?? -1;
            _ocrEnd = _ocrAnchor;
            _bar.ResultCopied = false;
            _selectingText = _ocrAnchor >= 0;
            Capture = _selectingText;
            Invalidate();
            return;
        }

        if (_hasSelection)
        {
            var id = ToolbarHitTest(p);
            if (id != null)
            {
                Command(id);
                return;
            }
            if (ToolbarContains(p)) return;

            ClearQrResult();
            var onTextResize = false;
            if (_ime is not null && _activeText is not null)
            {
                using var graphics = CreateGraphics();
                onTextResize = Rectangle.Inflate(TextResizeHandle(graphics, _activeText), AnchorHit / 2, AnchorHit / 2).Contains(p);
            }
            var cloneAnnotation = (ModifierKeys & Keys.Control) != 0;
            if (_ime is not null && _textPreviewBounds.Contains(p) && !onTextResize && !cloneAnnotation)
            {
                var extend = (ModifierKeys & Keys.Shift) != 0;
                var previousAnchor = _ime.SelectionStart;
                PlaceTextCaret(p, extend);
                _editorSelectionAnchor = extend ? previousAnchor : _ime.SelectionStart;
                _selectingEditorText = true; Capture = true;
                return;
            }
            CommitText();
            if (BeginAnnotationDrag(p, cloneAnnotation)) return;
            if (_activeText is not null)
            {
                using var graphics = CreateGraphics();
                if (Rectangle.Inflate(TextResizeHandle(graphics, _activeText), AnchorHit / 2, AnchorHit / 2).Contains(p))
                {
                    _resizingText = true; _resizeFontStart = _activeText.FontSize;
                    _resizeTextBounds = _activeText.Bounds(graphics); _beforeTextDrag = Snapshot();
                    Capture = true; return;
                }
                if (TextMoveFrame(graphics, _activeText).Contains(p) && !_activeText.Bounds(graphics).Contains(p))
                {
                    _movingText = true; _textDragOrigin = _activeText.At; _textDragCursor = p;
                    _beforeTextDrag = Snapshot(); Capture = true; return;
                }
            }
            var text = HitText(p);
            if (text is not null && (_bar.Tool == ToolKind.Text || ReferenceEquals(text, _activeText)))
            {
                EditText(text, p);
                _editorSelectionAnchor = _ime!.SelectionStart;
                _selectingEditorText = true; Capture = true;
                return;
            }

            if (_bar.Tool != ToolKind.None && _selection.Contains(p))
            {
                if (_bar.Tool == ToolKind.Text)
                {
                    BeginText(p);
                    return;
                }

                _activeText = null;
                _anchor = p;
                var width = _bar.Tool == ToolKind.Marker ? _bar.MarkerWidth
                    : _bar.Tool is ToolKind.Eraser or ToolKind.Mosaic ? _bar.BrushWidth : _bar.StrokeWidth;
                _current = Shape.Create(_bar.Tool, p, _bar.Color, width * Ui);
                _current.Fill = _bar.Fill;
                if (_current is ArrowShape arrow) arrow.Style = _bar.ArrowStyle;
                if (_current is MosaicShape mosaic)
                {
                    mosaic.Block = Math.Max(2, (int)Math.Round(_bar.MosaicBlock * Ui));
                    mosaic.Rectangular = _bar.MosaicRectangle;
                }
                if (_current is EraserShape eraser) eraser.Rectangular = _bar.EraserRectangle;
                if (_current is MarkerShape marker)
                {
                    marker.Rectangular = _bar.MarkerRectangle;
                    marker.Opacity = _bar.MarkerOpacity;
                }

                _dragMode = 1;
                Capture = true;
                InvalidateAnnotations();
                return;
            }

            if (_pluginPanel is not null) return;
            var index = HitAnchor(p);
            if (index >= 0)
            {
                _dragMode = index + 3;
                _dragStartSelection = _selection;
                _dragStartCursor = p;
                Capture = true;
                Invalidate(MagnifierDirtyBounds(_cursor));
                return;
            }

            if (_selection.Contains(p))
            {
                _dragMode = 2;
                _dragStartSelection = _selection;
                _dragStartCursor = p;
                return;
            }
        }

        if (_pluginPanel is not null) return;
        _anchor = p;
        ClearQrResult();
        // Mouse-down can arrive before the next move/timer message. Resolve the
        // native target at the actual click instead of accepting an old highlight.
        if (!_hasSelection) UpdateTarget();
        _pressTarget = _hoverTarget.Contains(p) ? _hoverTarget : Rectangle.Empty;
        _targetWheelRemainder = _targetWheelSteps = 0;
        _dragging = true;
        _dragMode = 1;
        _hasSelection = false;
        _selection = Rectangle.Empty;
        _shapes.Clear();
        _undo.Clear();
        _redo.Clear();
        _activeText = null;
        _selectedAnnotation = null;
        _annotationDirty = true;
        _bar.Tool = ToolKind.None;
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e) => MovePointer(e.Location);

    private void MovePointer(Point location)
    {
        var previous = _cursor;
        var previousSelection = _selection;
        _cursor = Clamp(location);
        if (_annotationDrag is not null)
        {
            DragAnnotation(_cursor, (ModifierKeys & Keys.Shift) != 0);
            return;
        }
        if (SelectionSizeHit(previous) != SelectionSizeHit(_cursor)) Invalidate(_selectionSizeBadge);

        if (_selectingEditorText && _ime is not null)
        {
            using var graphics = CreateGraphics();
            var index = TextEditLayout.HitTest(graphics, _textFont!, _textText, _textAnchor, _cursor);
            _ime.Select(Math.Min(index, _editorSelectionAnchor), Math.Abs(index - _editorSelectionAnchor));
            RestartCaret(); RefreshText(); UpdateCursor(); return;
        }

        if (_resizingText && _activeText is not null)
        {
            var ratio = Math.Max((_cursor.X - _resizeTextBounds.Left) / Math.Max(1, _resizeTextBounds.Width),
                (_cursor.Y - _resizeTextBounds.Top) / Math.Max(1, _resizeTextBounds.Height));
            _activeText.FontSize = _bar.FontSize = Math.Clamp(_resizeFontStart * ratio, 4, 200);
            InvalidateAnnotations(); return;
        }

        if (_slider is not null)
        {
            _bar.SetSlider(_slider, _cursor);
            Invalidate();
            return;
        }
        if (_movingText && _activeText is not null)
        {
            using var g = CreateGraphics();
            var size = _activeText.Bounds(g).Size;
            _activeText.At = new Point(
                Math.Clamp(_textDragOrigin.X + _cursor.X - _textDragCursor.X, _selection.Left, Math.Max(_selection.Left, _selection.Right - (int)Math.Ceiling(size.Width))),
                Math.Clamp(_textDragOrigin.Y + _cursor.Y - _textDragCursor.Y, _selection.Top, Math.Max(_selection.Top, _selection.Bottom - (int)Math.Ceiling(size.Height))));
            InvalidateAnnotations();
            return;
        }

        if (_ocrMode || _recognitionBusy)
        {
            if (_selectingText && _ocrDocument is not null)
            {
                _ocrEnd = _ocrDocument.HitTest(new PointF(_cursor.X - _ocrCrop.X, _cursor.Y - _ocrCrop.Y), nearest: true);
                Invalidate(_selection);
            }
            UpdateCursor();
            UpdateHint();
            return;
        }
        UpdateHint();

        if (_current != null && _dragMode == 1)
        {
            _current.DragTo(AnnotationDragPoint(_cursor, (ModifierKeys & Keys.Shift) != 0));
            _annotationDirty = true;
            if (_recordingLive) Invalidate(_selection); else Repaint();
        }
        else if (_dragging)
        {
            _selection = Normalize(_anchor, _cursor);
            Repaint(previousSelection);
        }
        else if (_dragMode == 2)
        {
            var dx = _cursor.X - _dragStartCursor.X;
            var dy = _cursor.Y - _dragStartCursor.Y;

            _selection = new Rectangle(
                Math.Clamp(_dragStartSelection.X + dx, 0, Math.Max(0, _virtual.Width - _dragStartSelection.Width)),
                Math.Clamp(_dragStartSelection.Y + dy, 0, Math.Max(0, _virtual.Height - _dragStartSelection.Height)),
                _dragStartSelection.Width,
                _dragStartSelection.Height);

            Repaint(previousSelection);
        }
        else if (_dragMode >= 3)
        {
            ResizeSelection(_dragMode - 3);
            Repaint(previousSelection);
        }
        else
        {
            UpdateCursor();

            if (!_hasSelection)
            {
                UpdateTarget();
                RepaintCrosshair(previous);
            }
            else if (MagnifierVisible)
            {
                Invalidate(_lastMagnifierBounds);
                Invalidate(MagnifierDirtyBounds(_cursor));
            }
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (_annotationDrag is not null && e.Button == MouseButtons.Left)
        {
            DragAnnotation(Clamp(e.Location), (ModifierKeys & Keys.Shift) != 0);
            FinishAnnotationDrag(cancel: false);
            return;
        }
        if (_sizeBadgePressed && e.Button == MouseButtons.Left)
        {
            _sizeBadgePressed = false;
            if (SelectionSizeHit(e.Location))
            {
                _sizeEditorOpen = true;
                // Open after WinForms finishes the click and releases mouse capture.
                BeginInvoke(EditSelectionSize);
            }
            Capture = false;
            return;
        }
        if (_selectingEditorText)
        {
            _selectingEditorText = false; Capture = false; _ime?.Focus(); return;
        }
        if (_resizingText)
        {
            if (_activeText is not null && Math.Abs(_activeText.FontSize - _resizeFontStart) > .01 && _beforeTextDrag is not null)
            { _undo.Push(_beforeTextDrag); _redo.Clear(); }
            _beforeTextDrag = null; _resizingText = false; Capture = false; InvalidateAnnotations(); return;
        }
        if (_slider is { } slider)
        {
            _slider = null;
            CommitAnnotationSlider(slider);
            Capture = false;
            return;
        }
        if (_movingText)
        {
            if (_activeText is not null && _activeText.At != _textDragOrigin && _beforeTextDrag is not null)
            {
                _undo.Push(_beforeTextDrag);
                _redo.Clear();
            }
            _beforeTextDrag = null;
            _movingText = false;
            Capture = false;
            InvalidateAnnotations();
            return;
        }
        if (_ocrMode || _recognitionBusy)
        {
            _selectingText = false;
            Capture = false;
            return;
        }
        if (_current != null && _dragMode == 1)
        {
            if (DrawingRectangleOrEllipse)
                _current.DragTo(AnnotationDragPoint(Clamp(e.Location), (ModifierKeys & Keys.Shift) != 0));
            if (!_current.IsEmpty)
            {
                SaveUndo();
                _shapes.Add(_current);
            }

            _current = null;
            _dragMode = 0;
            Capture = false;
            InvalidateAnnotations();
            return;
        }

        if (_dragging)
        {
            _dragging = false;
            _dragMode = 0;
            _selection = Normalize(_anchor, Clamp(e.Location));

            if (_selection.Width < 3 || _selection.Height < 3)
            {
                _selection = _pressTarget;
                _hasSelection = !_pressTarget.IsEmpty;
            }
            else
            {
                _hasSelection = true;
            }

            CompleteSelectionChange();
            return;
        }

        if (_dragMode >= 2)
        {
            if (_dragMode >= 3)
            {
                _cursor = Clamp(e.Location);
                ResizeSelection(_dragMode - 3);
            }
            _dragMode = 0;
            Capture = false;
            CompleteSelectionChange();
        }
    }

    private void CompleteSelectionChange()
    {
        Invalidate();
        if (TryCopyAndExitAfterSelection()) return;
        if (_hasSelection && _settings.CopyAfterCapture && !_ocrCapture && !_qrCaptureOnly && !_translationCapture)
            CopySelectionToClipboard();
        if (_translationCapture && _hasSelection && !TranslationVisible) _ = TranslateSelectionAsync();
        else if (_ocrCapture && _hasSelection) _ = RecognizeSelectionAsync(ocr: true);
        else if (_qrCaptureOnly && _hasSelection) _ = RecognizeSelectionAsync(ocr: false);
        else RefreshTranslationSelection();
    }

    private void EditSelectionSize()
    {
        try
        {
            if (_pluginPanel is not null || _finished || IsDisposed) return;
            _toolTip.Hide(this);
            var size = _hasSelection ? _selection.Size : CaptureRegionForm.DefaultRegionSize(_initialSizeViewport.Size);
            using var dialog = new CaptureRegionForm(_settings, size, _virtual.Size) { TopMost = TopMost };
            if (dialog.ShowDialog(this) != DialogResult.OK || _finished || IsDisposed) return;

            size = dialog.RegionSize;
            var origin = _hasSelection ? _selection.Location : new Point(
                _initialSizeViewport.Left + (_initialSizeViewport.Width - size.Width) / 2,
                _initialSizeViewport.Top + (_initialSizeViewport.Height - size.Height) / 2);
            var bounds = new Rectangle(Math.Clamp(origin.X, 0, _virtual.Width - size.Width),
                Math.Clamp(origin.Y, 0, _virtual.Height - size.Height), size.Width, size.Height);
            if (_hasSelection && _selection == bounds) return;

            CommitText();
            if (_ocrMode) ExitRecognition();
            ClearQrResult();
            _selection = bounds;
            _hasSelection = true;
            _annotationDirty = true;
            CompleteSelectionChange();
        }
        finally
        {
            _sizeEditorOpen = false;
            RestoreEditorFocus();
        }
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (Capture) return;
        if (_annotationDrag is not null) FinishAnnotationDrag(cancel: true);
        _sizeBadgePressed = false;
        if (_dragMode >= 3)
        {
            _dragMode = 0;
            Invalidate();
        }
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        if (_ocrMode || _recognitionBusy) return;
        if (_bar.Tool == ToolKind.Text || _activeText is not null) return;
        if (!_hasSelection || _ime != null) return;

        var p = Clamp(CursorToLocal());

        // A double-click on the toolbar is the user cycling the line width (or
        // picking two colours in a row), not "copy this selection" — committing
        // here used to close the overlay right after the first real click.
        if (ToolbarHitTest(p) != null || SelectionSizeHit(p) || _annotationDrag is not null || HitAnnotation(p) is not null) return;

        // Same for the dimmed desktop outside the selection.
        if (!_selection.Contains(p)) return;

        ExecuteAction(_settings.DoubleClickAction, _settings.DoubleClickExit);
    }

    protected override bool ProcessCmdKey(ref Message m, Keys keyData)
    {
        if (HandleAnnotationShortcut(keyData)) return true;
        if (_ime is null && keyData != Keys.None && HotkeyDefinitions.WithWindowsKey(keyData) == _settings.CopyCoordinatesHotkey)
        {
            _cursor = CursorToLocal();
            try { Clipboard.SetText(CoordinateText()); Toast.Show(UiText.T("坐标已复制")); }
            catch (Exception ex) { Toast.Error(UiText.T("复制失败：") + ex.Message); }
            return true;
        }
        // RegisterHotKey normally routes this through TrayContext. Also handle
        // the configured key locally when the global registration is disabled.
        if (keyData != Keys.None && keyData == _settings.PinHotkey)
        {
            TryPinSelection();
            return true;
        }
        if (TranslationVisible && _ime is null && keyData == Keys.Escape) { CloseTranslation(); return true; }
        if (_qrText is not null)
        {
            if (keyData == (Keys.Control | Keys.C)) { CopyInlineQr(); return true; }
            if (keyData == Keys.Escape) { ClearQrResult(); Invalidate(); return true; }
        }
        if (_ocrMode || _recognitionBusy)
        {
            if (keyData == Keys.Escape) { ExitRecognition(); return true; }
            if (!_recognitionBusy && keyData == (Keys.Control | Keys.C)) { CopyOcrText(allIfUnselected: true); return true; }
            if (!_recognitionBusy && keyData == (Keys.Control | Keys.A) && _ocrDocument is not null)
            {
                _ocrAnchor = 0;
                _ocrEnd = _ocrDocument.Characters.Count - 1;
                _bar.ResultCopied = false;
                Invalidate();
            }
            // Recognition must never fall through to screenshot copy / confirm
            // or editing shortcuts while the text overlay is active.
            return true;
        }
        if (_ime != null)
        {
            // The sink is 1x1 px: let it swallow text editing keys, but keep
            // Escape/Enter meaningful for the text tool itself.
            if (keyData == Keys.Escape)
            {
                CancelText();
                return true;
            }

            return base.ProcessCmdKey(ref m, keyData);
        }

        if (TryNudgePointer(keyData)) return true;

        if (keyData == Keys.Escape)
        {
            if (_resizingText && _activeText is not null)
            {
                _activeText.FontSize = _bar.FontSize = _resizeFontStart;
                _resizingText = false; _beforeTextDrag = null; Capture = false;
            }
            else if (_movingText && _activeText is not null)
            {
                _activeText.At = _textDragOrigin;
                _movingText = false;
                _beforeTextDrag = null;
                Capture = false;
            }
            else if (_current != null)
            {
                _current = null;
                _dragMode = 0;
                Capture = false;
            }
            else if (SelectedAnnotation is not null) SelectAnnotation(null);
            else if (_bar.Tool != ToolKind.None)
            {
                _bar.Tool = ToolKind.None;
            }
            else
            {
                if (!_settings.ConfirmEscape || MessageBox.Show(this, UiText.T("退出当前截图？"), UiText.T("取消截图"), MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes) Cancel();
                return true;
            }

            InvalidateAnnotations();
            return true;
        }

        if (keyData == Keys.Enter)
        {
            if (_translationCapture) { if (!TranslationVisible) _ = TranslateSelectionAsync(); return true; }
            if (_ocrCapture || _qrCaptureOnly) { _ = RecognizeSelectionAsync(ocr: _ocrCapture); return true; }
            ExecuteAction(_settings.EnterAction, _settings.EnterExit);
            return true;
        }
        if (keyData == (Keys.Control | Keys.Shift | Keys.S)) { ExecuteAction(CaptureAction.QuickSave, false); return true; }

        // Ctrl+T remains an in-capture alias for the pin action.
        if (keyData == (Keys.Control | Keys.T))
        {
            TryPinSelection();
            return true;
        }

        if (keyData == (Keys.Control | Keys.Z))
        {
            Undo();
            return true;
        }

        if (keyData == (Keys.Control | Keys.Y) || keyData == (Keys.Control | Keys.Shift | Keys.Z))
        {
            Redo();
            return true;
        }

        if (keyData == (Keys.Control | Keys.C))
        {
            Copy();
            return true;
        }

        if (keyData == (Keys.Control | Keys.S))
        {
            SaveAs();
            return true;
        }

        if (keyData == (Keys.Control | Keys.A))
        {
            if (_pluginPanel is not null) return true;
            ClearQrResult();
            _selection = new Rectangle(0, 0, _virtual.Width, _virtual.Height);
            _hasSelection = true;
            Invalidate();
            return true;
        }

        if (_hasSelection && keyData == Keys.R) { SetTool(ToolKind.Rectangle); return true; }
        if (_hasSelection && keyData == Keys.E) { SetTool(ToolKind.Ellipse); return true; }
        if (_hasSelection && keyData == Keys.A) { SetTool(ToolKind.Arrow); return true; }
        if (_hasSelection && keyData == Keys.P) { SetTool(ToolKind.Pen); return true; }
        if (_hasSelection && keyData == Keys.H) { SetTool(ToolKind.Marker); return true; }
        if (_hasSelection && keyData == Keys.X) { SetTool(ToolKind.Eraser); return true; }
        if (_hasSelection && keyData == Keys.T) { SetTool(ToolKind.Text); return true; }
        if (_hasSelection && keyData == Keys.M) { SetTool(ToolKind.Mosaic); return true; }

        if ((keyData & Keys.KeyCode) == Keys.C && (keyData & Keys.Control) == 0)
        {
            var color = _screenshot.GetPixel(_cursor.X, _cursor.Y);
            try { Clipboard.SetText(ColorValue(color)); Toast.Show(UiText.T("颜色已复制：") + ColorValue(color)); }
            catch { Toast.Error(UiText.T("复制颜色失败，请重试")); }
            return true;
        }

        return base.ProcessCmdKey(ref m, keyData);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.ShiftKey && CanConstrainAnnotationResize)
        {
            DragAnnotation(_cursor, constrain: true);
            e.SuppressKeyPress = true;
            return;
        }
        if (e.KeyCode == Keys.ShiftKey && DrawingRectangleOrEllipse)
        {
            _current!.DragTo(AnnotationDragPoint(_cursor, constrain: true));
            e.SuppressKeyPress = true;
            InvalidateAnnotations();
            return;
        }
        if (e.KeyCode == Keys.ShiftKey && MagnifierVisible)
        {
            _hexColor = !_hexColor;
            e.SuppressKeyPress = true;
            Invalidate();
            return;
        }
        if (e.KeyCode == Keys.Menu && !TranslationVisible)
        {
            _showMagnifier = true;
            Invalidate();
            return;
        }

        base.OnKeyDown(e);
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.ShiftKey && CanConstrainAnnotationResize)
            DragAnnotation(_cursor, constrain: e.Shift);
        if (e.KeyCode == Keys.ShiftKey && DrawingRectangleOrEllipse)
        {
            _current!.DragTo(AnnotationDragPoint(_cursor, constrain: e.Shift));
            InvalidateAnnotations();
        }
        if (e.KeyCode == Keys.Menu)
        {
            _showMagnifier = false;
            Invalidate();
        }

        base.OnKeyUp(e);
    }

    // --------------------------------------------------------------- toolbar

    private void SetTool(ToolKind tool)
    {
        CommitText();
        ActivateTool(_bar.Tool == tool ? ToolKind.None : tool);
    }

    private void ActivateTool(ToolKind tool)
    {
        _selectedAnnotation = null;
        _activeText = null;
        if (_bar.Tool == ToolKind.Marker && tool != ToolKind.Marker) { _markerColor = _bar.Color; _bar.Color = _drawingColor; }
        if (tool == ToolKind.Marker && _bar.Tool != ToolKind.Marker) { _drawingColor = _bar.Color; _bar.Color = _markerColor; }
        _bar.Tool = tool;
        Invalidate();
    }

    private async void Command(string id)
    {
        if (ScreenshotPluginIds.Contains(id) && ScreenshotPluginRequested is { } docked)
        {
            if (_dockedCommandActive) return;
            _dockedCommandActive = true;
            try { await docked(id); }
            catch (Exception error) { if (!IsDisposed) Program.Report(error); }
            finally { _dockedCommandActive = false; }
            return;
        }
        if (PluginButtons.Any(p => p.Id == id))
        {
            var bounds = new Rectangle(_selection.X + _virtual.X, _selection.Y + _virtual.Y, _selection.Width, _selection.Height);
            if (_dockedCommandActive) return;
            Cancel();
            PluginRequested?.Invoke(id, bounds);
            return;
        }
        if (id == "colorcur")
        {
            using var picker = new ColorDialog { Color = _bar.Color, FullOpen = true, AnyColor = true };
            if (picker.ShowDialog(this) == DialogResult.OK)
            {
                _bar.Color = picker.Color;
                RestyleText();
                ChangeAnnotationStyle<Shape>(shape => shape.Color != _bar.Color, shape => shape.Color = _bar.Color);
            }
            RestoreEditorFocus();
            Invalidate();
            return;
        }

        if (id.StartsWith("color", StringComparison.Ordinal) &&
            int.TryParse(id[5..], out var colorIndex) &&
            colorIndex >= 0 && colorIndex < AnnotationBar.Palette.Length)
        {
            _bar.Color = AnnotationBar.Palette[colorIndex];
            RestyleText();
            ChangeAnnotationStyle<Shape>(shape => shape.Color != _bar.Color, shape => shape.Color = _bar.Color);
            Invalidate();
            return;
        }

        switch (id)
        {
            case "rect": SetTool(ToolKind.Rectangle); return;
            case "ellipse": SetTool(ToolKind.Ellipse); return;
            case "arrow": SetTool(ToolKind.Arrow); return;
            case "pen": SetTool(ToolKind.Pen); return;
            case "marker": SetTool(ToolKind.Marker); return;
            case "eraser": SetTool(ToolKind.Eraser); return;
            case "text": SetTool(ToolKind.Text); return;
            case "mosaic": SetTool(ToolKind.Mosaic); return;
            case "ocr": CloseTranslation(); _ = RecognizeSelectionAsync(ocr: true); return;
            case "qr": CloseTranslation(); _ = RecognizeSelectionAsync(ocr: false); return;
            case "translate": if (TranslationVisible) CloseTranslation(); else _ = TranslateSelectionAsync(); return;
            case "resultcopy": CopyInlineQr(); return;

            case "width": ShowWidthPicker(); return;
            case "fontsize": ShowSizePicker(); return;
            case "fontfamily": ShowFontPicker(); return;
            case "arrowstyle": ShowArrowPicker(); return;
            case "modebrush": case "modeline": case "moderect":
                if (_bar.Tool == ToolKind.Marker) _bar.MarkerRectangle = id == "moderect";
                if (_bar.Tool == ToolKind.Mosaic) _bar.MosaicRectangle = id == "moderect";
                if (_bar.Tool == ToolKind.Eraser) _bar.EraserRectangle = id == "moderect";
                Invalidate(); return;
            case "opacity": case "strength":
                _slider = id;
                _bar.SetSlider(id, _cursor);
                Capture = true;
                Invalidate(); return;

            case "fill":
                _bar.Fill = !_bar.Fill;
                ChangeAnnotationStyle<Shape>(shape => shape.Fill != _bar.Fill, shape => shape.Fill = _bar.Fill);
                Invalidate();
                return;

            case "bold":
                _bar.Bold = !_bar.Bold;
                RestyleText();
                Invalidate();
                return;

            case "italic":
                _bar.Italic = !_bar.Italic;
                RestyleText();
                Invalidate();
                return;

            case "undo": Undo(); return;
            case "redo": Redo(); return;
            case "save": SaveAs(); return;
            case "copy": Copy(); return;
            case "close": Cancel(); return;

            case "pin":
                TryPinSelection();
                return;
        }
    }

    private void Undo()
    {
        CommitText();
        if (_undo.Count == 0) return;
        _redo.Push(Snapshot());
        RestoreShapes(_undo.Pop());
    }

    private void Redo()
    {
        if (_redo.Count == 0) return;

        _undo.Push(Snapshot());
        RestoreShapes(_redo.Pop());
    }

    private List<Shape> Snapshot() => _shapes.Select(shape => shape.Clone()).ToList();
    private void SaveUndo() { ClearQrResult(); _undo.Push(Snapshot()); _redo.Clear(); _annotationDirty = true; }
    private void RestoreShapes(List<Shape> shapes)
    {
        ClearQrResult();
        _shapes.Clear(); _shapes.AddRange(shapes); _activeText = null;
        _selectedAnnotation = null;
        InvalidateAnnotations();
    }
    private void InvalidateAnnotations() { _annotationDirty = true; Invalidate(); }

    private Bitmap GetAnnotationLayer(Rectangle crop)
    {
        if (_annotationLayer is null || _annotationCrop != crop)
        {
            _annotationLayer?.Dispose();
            _annotationLayer = new Bitmap(crop.Width, crop.Height, PixelFormat.Format32bppPArgb);
            _annotationLayer.SetResolution(DeviceDpi, DeviceDpi);
            _annotationCrop = crop;
            _annotationDirty = true;
        }
        if (_annotationDirty)
        {
            AnnotationRenderer.RenderLayer(_annotationLayer, crop, _liveSource ?? _screenshot,
                _shapes.Where(shape => !ReferenceEquals(shape, _editingText)), _current, _liveSource is null ? Point.Empty : crop.Location);
            _annotationDirty = false;
        }
        return _annotationLayer;
    }

    private TextShape? HitText(Point p)
    {
        using var g = CreateGraphics();
        return _shapes.OfType<TextShape>().LastOrDefault(text => text.Bounds(g).Contains(p));
    }
    private void LoadTextStyle(TextShape text)
    {
        _bar.FontFamily = text.FontFamily; _bar.FontSize = text.FontSize;
        _bar.Bold = text.Bold; _bar.Italic = text.Italic; _bar.Color = text.Color;
    }

    private string CoordinateText()
    {
        var absolute = Localization.LanguageService.Format("屏幕 ({0}, {1})", _cursor.X + _virtual.X, _cursor.Y + _virtual.Y);
        return _hasSelection ? Localization.LanguageService.Format("{0}\n选区 ({1}, {2})", absolute, _cursor.X - _selection.X, _cursor.Y - _selection.Y) : absolute;
    }

    private string ColorValue(Color color) => _settings.FormatColor(color, _hexColor);

    private void UpdateTarget()
    {
        if (_targets is null || _dragging) return;
        var screen = new Point(_cursor.X + _virtual.X, _cursor.Y + _virtual.Y);
        if (_targetCandidatePoint != screen)
        {
            _targetCandidatePoint = screen;
            _targetCandidates.Clear();
            _wheelTargetSelected = false;
            _targetWheelRemainder = _targetWheelSteps = 0;
        }
        var native = _targets.At(screen, _settings.DetectElements, includeAutomation: false,
            candidates: _settings.DetectElements ? _targetCandidates : null);
        var target = LocalTarget(native);
        if (!_wheelTargetSelected && (target != _hoverWindow || !_settings.DetectElements || !_hoverTarget.Contains(_cursor)))
            SetHoverTarget(target);
        _hoverWindow = target;
        // A coarse/empty result is not final: accessibility trees often become
        // ready after focus changes. Retry even when the pointer stays still.
        var now = Environment.TickCount64;
        if (!_settings.DetectElements) return;
        QueueAutomationTarget(screen, now);
        if (_targetBusy || now - _lastTargetQuery < 80
            || _lastResolvedTargetPoint == screen && now - _lastTargetResolvedAt < 350) return;
        _targetBusy = true;
        _lastTargetQuery = Environment.TickCount64;
        _ = Task.Run(() =>
        {
            var candidates = new HashSet<Rectangle>();
            return (Target: _targets.AccessibleAt(screen, candidates), Candidates: candidates);
        }).ContinueWith(task =>
        {
            if (IsDisposed || !IsHandleCreated) return;
            try { BeginInvoke(() =>
            {
                _targetBusy = false;
                if (task.IsCompletedSuccessfully) ApplyResolvedTarget(screen, task.Result.Target, task.Result.Candidates);
                _lastResolvedTargetPoint = screen;
                _lastTargetResolvedAt = Environment.TickCount64;
            }); } catch (InvalidOperationException) { }
        });
    }

    private void QueueAutomationTarget(Point screen, long now)
    {
        // UIA providers can stall while constructing their trees. Keep MSAA
        // retries independent, and allow a new point past one slow UIA request.
        if (_automationPoints.Count >= 2 || _automationPoints.Contains(screen) || now - _lastAutomationQuery < 120
            || _lastAutomationPoint == screen && now - _lastAutomationResolvedAt < 750) return;
        _automationPoints.Add(screen); _lastAutomationQuery = now;
        _ = Task.Run(() =>
        {
            var candidates = new HashSet<Rectangle>();
            return (Target: _targets!.AutomationAt(screen, candidates), Candidates: candidates);
        }).ContinueWith(task =>
        {
            if (IsDisposed || !IsHandleCreated) return;
            try { BeginInvoke(() =>
            {
                _automationPoints.Remove(screen);
                _lastAutomationPoint = screen; _lastAutomationResolvedAt = Environment.TickCount64;
                if (task.IsCompletedSuccessfully) ApplyResolvedTarget(screen, task.Result.Target, task.Result.Candidates);
            }); } catch (InvalidOperationException) { }
        });
    }

    private Rectangle LocalTarget(Rectangle screenTarget)
    {
        if (screenTarget.IsEmpty) return Rectangle.Empty;
        screenTarget.Offset(-_virtual.X, -_virtual.Y);
        return Rectangle.Intersect(screenTarget, new Rectangle(Point.Empty, _virtual.Size));
    }

    private void ApplyResolvedTarget(Point screen, Rectangle element, HashSet<Rectangle> candidates)
    {
        if (_finished || _hasSelection || _dragging || !_settings.DetectElements || _targetCandidatePoint != screen
            || _cursor.X + _virtual.X != screen.X || _cursor.Y + _virtual.Y != screen.Y) return;
        _targetCandidates.UnionWith(candidates);
        var next = LocalTarget(element);
        if (!_wheelTargetSelected && next.Contains(_cursor)
            && (_hoverTarget.IsEmpty || TargetArea(next) < TargetArea(_hoverTarget)))
            SetHoverTarget(next);
        ApplyTargetWheel();
    }

    private static long TargetArea(Rectangle bounds) => (long)bounds.Width * bounds.Height;

    private void SetHoverTarget(Rectangle next)
    {
        if (next == _hoverTarget) return;
        var dirty = Rectangle.Union(_hoverTarget, next); dirty.Inflate(4, 4);
        _hoverTarget = next; Invalidate(dirty);
    }

    private void ApplyTargetWheel()
    {
        // A wheel event can arrive before an accessibility provider has replied.
        // Keep it briefly for the current point, including at either end of the hierarchy.
        if (Environment.TickCount64 - _targetWheelTime > 750) _targetWheelSteps = 0;
        while (_targetWheelSteps != 0 && !_hoverTarget.IsEmpty)
        {
            var parent = _targetWheelSteps > 0;
            var nearest = Rectangle.Empty;
            foreach (var screenTarget in _targetCandidates)
            {
                var candidate = LocalTarget(screenTarget);
                if (candidate == _hoverTarget || !candidate.Contains(_cursor)) continue;
                if (parent
                    ? candidate.Contains(_hoverTarget) && (nearest.IsEmpty || TargetArea(candidate) < TargetArea(nearest))
                    : _hoverTarget.Contains(candidate) && TargetArea(candidate) > TargetArea(nearest))
                    nearest = candidate;
            }
            if (nearest.IsEmpty) break;
            _targetWheelSteps += parent ? -1 : 1;
            _wheelTargetSelected = true;
            SetHoverTarget(nearest);
        }
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        if (_settings.DisableCaptureWheel || _ocrMode || _recognitionBusy) return;
        if (!_finished && !_hasSelection && !_dragging && _settings.DetectElements
            && !_showMagnifier && (ModifierKeys & Keys.Alt) == 0 && e.Delta != 0)
        {
            var previous = _cursor;
            _cursor = Clamp(e.Location);
            UpdateTarget();
            if (previous != _cursor) RepaintCrosshair(previous);
            if (!_hoverTarget.IsEmpty)
            {
                const int wheelDelta = 120;
                var direction = Math.Sign(e.Delta);
                if (direction != Math.Sign(_targetWheelSteps) || Environment.TickCount64 - _targetWheelTime > 750)
                    _targetWheelSteps = 0;
                if (direction != Math.Sign(_targetWheelRemainder) || Environment.TickCount64 - _targetWheelTime > 750)
                    _targetWheelRemainder = 0;
                _targetWheelTime = Environment.TickCount64;
                _targetWheelRemainder += e.Delta;
                _targetWheelSteps = Math.Clamp(_targetWheelSteps + _targetWheelRemainder / wheelDelta, -32, 32);
                _targetWheelRemainder %= wheelDelta;
                ApplyTargetWheel();
                return;
            }
        }
        if (MagnifierVisible)
        {
            _magnifierZoom = Math.Clamp(_magnifierZoom + Math.Sign(e.Delta), 2, 16);
            Invalidate(_lastMagnifierBounds);
            Invalidate(MagnifierDirtyBounds(_cursor));
        }
        else if (_bar.Tool == ToolKind.Text && _hasSelection) { _bar.FontSize = Math.Clamp(_bar.FontSize + Math.Sign(e.Delta), 4, 200); RestyleText(); Invalidate(); }
        base.OnMouseWheel(e);
    }
    protected override void OnDeactivate(EventArgs e)
    {
        _crosshair?.Hide();
        base.OnDeactivate(e);
        if (_dockedCommandActive || !_settings.ExitCaptureOnDeactivate || _finished || _sizeEditorOpen) return;
        BeginInvoke(() =>
        {
            if (!IsDisposed && !_sizeEditorOpen && !ContainsFocus && !OwnedForms.Any(form => form.Visible) &&
                !_optionMenus.Any(menu => menu.Visible) && IsCompanionWindowActive?.Invoke() != true) Cancel();
        });
    }
    private void RestoreEditorFocus()
    {
        if (_ime is not null) _ime.Focus();
        else RestoreFocus();
    }

    private void ShowOptionMenu(ContextMenuStrip menu, string id, Point? screenLocation = null)
    {
        _optionMenus.Add(menu);
        menu.Closed += (_, _) =>
        {
            if (!IsDisposed && IsHandleCreated) BeginInvoke(() => { if (!IsDisposed) RestoreEditorFocus(); });
        };
        var bounds = _bar.ItemBounds(id);
        menu.Show(this, screenLocation.HasValue ? PointToClient(screenLocation.Value) : new Point(bounds.Left, bounds.Bottom));
    }

    private void ShowSizePicker()
    {
        var menu = SnipMenu.Create();
        var number = new NumericUpDown { Minimum = 4, Maximum = 200, DecimalPlaces = 1, Value = (decimal)_bar.FontSize, Width = (int)(120 * Ui) };
        number.ValueChanged += (_, _) => { _bar.FontSize = (float)number.Value; RestyleText(); Invalidate(); };
        menu.Items.Add(new ToolStripControlHost(number));
        foreach (var size in new[] { 8, 10, 12, 14, 16, 18, 20, 24, 28, 32, 36, 48, 64, 72 })
            menu.Items.Add(SnipMenu.Item(size + " pt", () => { _bar.FontSize = size; RestyleText(); Invalidate(); }, check: Math.Abs(_bar.FontSize - size) < .1));
        ShowOptionMenu(menu, "fontsize");
    }

    private void ShowFontPicker()
    {
        var menu = SnipMenu.Create();
        menu.ShowCheckMargin = false;
        menu.ShowImageMargin = false;
        var list = new FontFamilyList(Ui, _bar.FontFamily);
        var anchor = RectangleToScreen(_bar.ItemBounds("fontfamily"));
        var area = Rectangle.Intersect(Screen.FromRectangle(anchor).WorkingArea, RectangleToScreen(ClientRectangle));
        var gap = (int)Math.Ceiling(3 * Ui);
        var above = Math.Clamp(PointToScreen(_bar.Bounds.Location).Y - gap, area.Top, area.Bottom);
        var below = Math.Clamp(anchor.Bottom + gap, area.Top, area.Bottom);
        var chrome = 2 + menu.Padding.Vertical;
        var height = list.ItemHeight * Math.Min(12, list.Items.Count) + chrome;
        var openAbove = height > area.Bottom - below && above - area.Top > area.Bottom - below;
        var availableHeight = Math.Max(1, openAbove ? above - area.Top : area.Bottom - below);
        var rows = Math.Clamp((availableHeight - chrome) / list.ItemHeight, 1, Math.Max(1, Math.Min(12, list.Items.Count)));
        height = Math.Min(availableHeight, rows * list.ItemHeight + chrome);
        var width = Math.Min((int)Math.Round(260 * Ui), area.Width);
        // ToolStrip keeps a horizontal inset even with both margins disabled.
        list.Size = new Size(Math.Max(1, width - (int)Math.Ceiling(20 * Ui)), Math.Max(1, height - menu.Padding.Vertical));
        var host = new ToolStripControlHost(list)
        {
            AutoSize = false, Size = list.Size, Margin = Padding.Empty, Padding = Padding.Empty
        };
        menu.Items.Add(host);
        menu.AutoSize = false;
        menu.Size = new Size(width, height);
        menu.PerformLayout();
        host.Width = Math.Max(1, menu.ClientSize.Width - host.Bounds.Left - menu.Padding.Right);
        list.Chosen += family =>
        {
            _bar.FontFamily = family;
            RestyleText(); Invalidate();
            menu.Close();
        };
        list.Dismissed += () => menu.Close();
        menu.Opened += (_, _) =>
        {
            if (list.SelectedIndex >= 0)
                list.TopIndex = Math.Max(0, list.SelectedIndex - list.ClientSize.Height / list.ItemHeight / 2);
            list.Focus();
        };
        var location = new Point(Math.Clamp(anchor.Left, area.Left, area.Right - width), openAbove ? above - height : below);
        ShowOptionMenu(menu, "fontfamily", location);
    }

    private void ShowWidthPicker()
    {
        var menu = SnipMenu.Create();
        var value = _bar.Tool == ToolKind.Marker ? _bar.MarkerWidth
            : _bar.Tool is ToolKind.Mosaic or ToolKind.Eraser ? _bar.BrushWidth : _bar.StrokeWidth;
        var slider = new TrackBar { Minimum = 1, Maximum = MaxStrokeWidth, Value = Math.Clamp((int)value, 1, MaxStrokeWidth), TickFrequency = 10, Width = (int)(220 * Ui) };
        var selected = _selectedAnnotation;
        var savedUndo = false;
        slider.ValueChanged += (_, _) =>
        {
            if (slider.Capture) _strokeWidthPreview = slider.Value;
            if (_bar.Tool == ToolKind.Marker) _bar.MarkerWidth = slider.Value;
            else if (_bar.Tool is ToolKind.Mosaic or ToolKind.Eraser) _bar.BrushWidth = slider.Value;
            else _bar.StrokeWidth = slider.Value;
            if (selected is not null && ReferenceEquals(selected, _selectedAnnotation) && selected.Width != slider.Value * Ui)
            {
                if (!savedUndo) { SaveUndo(); savedUndo = true; }
                selected.Width = slider.Value * Ui;
                InvalidateAnnotations();
            }
            Invalidate();
        };
        void EndPreview(bool closePicker)
        {
            if (_strokeWidthPreview is null) return;
            _strokeWidthPreview = null;
            if (_finished) return;
            Invalidate();
            // Let the native trackbar finish processing mouse release before closing its menu.
            if (closePicker && IsHandleCreated)
                BeginInvoke(() => { if (menu.Visible) menu.Close(); });
        }
        slider.MouseUp += (_, e) => { if (e.Button == MouseButtons.Left) EndPreview(closePicker: true); };
        slider.MouseCaptureChanged += (_, _) => { if (!slider.Capture) EndPreview(closePicker: true); };
        menu.Closed += (_, _) => EndPreview(closePicker: false);
        menu.Items.Add(new ToolStripControlHost(slider));
        ShowOptionMenu(menu, "width");
    }

    private void ShowArrowPicker()
    {
        var menu = SnipMenu.Create();
        menu.ShowCheckMargin = false; menu.ShowImageMargin = false;
        menu.Padding = new Padding(2);
        var gallery = new ArrowStyleGallery(Ui, _bar.ArrowStyle);
        var host = new ToolStripControlHost(gallery) { AutoSize = false, Size = gallery.Size, Margin = Padding.Empty, Padding = Padding.Empty };
        menu.Items.Add(host);
        // ContextMenuStrip keeps an item inset even without image/check
        // margins. Reserve that inset instead of clipping the hosted control.
        menu.AutoSize = false;
        menu.Size = new Size(gallery.Width + (int)Math.Ceiling(20 * Ui), gallery.Height + (int)Math.Ceiling(8 * Ui));
        gallery.Chosen += style =>
        {
            _bar.ArrowStyle = style;
            ChangeAnnotationStyle<ArrowShape>(arrow => arrow.Style != style, arrow => arrow.Style = style);
            menu.Close();
            Invalidate();
        };
        ShowOptionMenu(menu, "arrowstyle");
    }

    private void UpdateHint()
    {
        var hint = AnnotationBar.Hint(ToolbarHitTest(_cursor), _ocrMode);
        if (SelectionSizeHit(_cursor)) hint = UiText.T("自定义截屏区域");
        var plugin = PluginButtons.FirstOrDefault(p => p.Id == ToolbarHitTest(_cursor));
        if (plugin.Id is not null) hint = plugin.Title;
        if (ToolbarHitTest(_cursor) == "pin")
        {
            var binding = HotkeyDefinitions.Format(_settings.PinHotkey);
            hint = _settings.PinHotkey is Keys.None or (Keys.Control | Keys.T) ? UiText.T("贴图（Ctrl+T）") : Localization.LanguageService.Format("贴图（{0} / Ctrl+T）", binding);
        }
        if (TranslationVisible && ToolbarHitTest(_cursor) == "translate") hint = UiText.T("关闭截图翻译（Esc）");
        if (_barVisible && _qrText is not null && _bar.MessageBounds.Contains(_cursor) && ToolbarHitTest(_cursor) != "resultcopy") hint = _qrText;
        if (_hoverHint == hint) return;
        _hoverHint = hint;
        _toolTip.SetToolTip(this, hint);
    }

    private void RestoreFocus()
    {
        if (IsDisposed || !IsHandleCreated || !Visible) return;

        Activate();
    }

    // --------------------------------------------------------------- helpers

    private Point AnnotationDragPoint(Point point, bool constrain)
    {
        if (!constrain || !DrawingRectangleOrEllipse) return point;

        var dx = point.X - _anchor.X;
        var dy = point.Y - _anchor.Y;
        var horizontalRoom = dx < 0 ? _anchor.X - _selection.Left : _selection.Right - _anchor.X;
        var verticalRoom = dy < 0 ? _anchor.Y - _selection.Top : _selection.Bottom - _anchor.Y;
        var side = Math.Min(Math.Max(Math.Abs(dx), Math.Abs(dy)), Math.Min(horizontalRoom, verticalRoom));
        return new Point(_anchor.X + (dx < 0 ? -side : side), _anchor.Y + (dy < 0 ? -side : side));
    }

    private Point Clamp(Point p) => new(
        Math.Clamp(p.X, 0, _virtual.Width - 1),
        Math.Clamp(p.Y, 0, _virtual.Height - 1));

    private bool TryNudgePointer(Keys key)
    {
        if (_hasSelection || _finished || _sizeEditorOpen || _sizeBadgePressed) return false;
        var offset = key switch
        {
            Keys.W => new Point(0, -1),
            Keys.A => new Point(-1, 0),
            Keys.S => new Point(0, 1),
            Keys.D => new Point(1, 0),
            _ => Point.Empty
        };
        if (offset.IsEmpty) return false;

        var next = Win32.CursorPosition();
        next.Offset(offset);
        if (_virtual.Contains(next) && Screen.AllScreens.Any(screen => screen.Bounds.Contains(next))
            && Win32.SetCursorPos(next.X, next.Y))
            MovePointer(CursorToLocal());
        return true;
    }

    /// <summary>
    /// Physical cursor position relative to the overlay. Using GetCursorPos keeps
    /// the maths in device pixels regardless of the per-monitor DPI WinForms
    /// reports for this window.
    /// </summary>
    private Point CursorToLocal()
    {
        var p = Win32.CursorPosition();
        return new Point(p.X - _virtual.X, p.Y - _virtual.Y);
    }

    private static Rectangle Normalize(Point a, Point b)
    {
        var x = Math.Min(a.X, b.X);
        var y = Math.Min(a.Y, b.Y);
        return new Rectangle(x, y, Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y));
    }

    private int HitAnchor(Point p)
    {
        var index = 0;

        foreach (var anchor in Anchors(_selection))
        {
            if (Math.Abs(p.X - anchor.X) <= AnchorHit && Math.Abs(p.Y - anchor.Y) <= AnchorHit)
                return index;

            index++;
        }

        return -1;
    }

    private void ResizeSelection(int anchor)
    {
        var dx = _cursor.X - _dragStartCursor.X;
        var dy = _cursor.Y - _dragStartCursor.Y;
        var r = _dragStartSelection;

        var left = (float)r.Left;
        var top = (float)r.Top;
        var right = (float)r.Right;
        var bottom = (float)r.Bottom;

        switch (anchor)
        {
            case 0: left += dx; top += dy; break;
            case 1: top += dy; break;
            case 2: right += dx; top += dy; break;
            case 3: left += dx; break;
            case 4: right += dx; break;
            case 5: left += dx; bottom += dy; break;
            case 6: bottom += dy; break;
            case 7: right += dx; bottom += dy; break;
        }

        left = Math.Clamp(left, 0, _virtual.Width - 1);
        top = Math.Clamp(top, 0, _virtual.Height - 1);
        right = Math.Clamp(right, left + 1, _virtual.Width);
        bottom = Math.Clamp(bottom, top + 1, _virtual.Height);

        _selection = Rectangle.FromLTRB((int)left, (int)top, (int)right, (int)bottom);
    }

    /// <summary>
    /// Repaints only what a selection change can touch (selection, badge, toolbar)
    /// instead of the whole 4K overlay.
    /// </summary>
    private void Repaint(Rectangle? previous = null)
    {
        if (!_hasSelection && previous is not { Width: > 0 })
        {
            Invalidate();
            return;
        }

        var region = _selection;

        if (previous is { Width: > 0 } old)
            region = Rectangle.Union(region, old);

        if (_barVisible)
            region = Rectangle.Union(region, _bar.Bounds);

        var margin = (int)Math.Round(120 * Ui);
        region.Inflate(margin, margin);

        if (MagnifierVisible)
        {
            // The lens can extend beyond the selection's normal repaint margin.
            // Erase its previous position as well as painting the next one.
            if (!_lastMagnifierBounds.IsEmpty) region = Rectangle.Union(region, _lastMagnifierBounds);
            region = Rectangle.Union(region, MagnifierDirtyBounds(_cursor));
        }

        Invalidate(Rectangle.Intersect(region, new Rectangle(Point.Empty, _virtual.Size)));
    }

    /// <summary>Before a selection exists only the two crosshair lines move.</summary>
    private void RepaintCrosshair(Point previous)
    {
        if (MagnifierVisible)
        {
            Invalidate(_lastMagnifierBounds);
            Invalidate(MagnifierDirtyBounds(_cursor));
        }

        if (_crosshair is not null) return;

        var w = Math.Max(2, (int)Math.Round(2 * Ui));

        Invalidate(new Rectangle(previous.X - w, 0, w * 2, _virtual.Height));
        Invalidate(new Rectangle(_cursor.X - w, 0, w * 2, _virtual.Height));
        Invalidate(new Rectangle(0, previous.Y - w, _virtual.Width, w * 2));
        Invalidate(new Rectangle(0, _cursor.Y - w, _virtual.Width, w * 2));
    }

    private void UpdateCursor()
    {
        var fullCrosshair = _crosshair is not null && !_hasSelection && !_dragging && !_finished && ContainsFocus;
        // Keep the familiar native small cross as a visible centre marker.
        if (fullCrosshair) _crosshair!.Move(_cursor); else _crosshair?.Hide();
        if (SelectionSizeHit(_cursor)) { Cursor = Cursors.Hand; return; }
        if (_recognitionBusy) { Cursor = ToolbarHitTest(_cursor) is not null ? Cursors.Hand : Cursors.AppStarting; return; }
        if (_ocrMode)
        {
            Cursor = ToolbarContains(_cursor) ? Cursors.Hand
                : _ocrDocument?.HitTest(new PointF(_cursor.X - _ocrCrop.X, _cursor.Y - _ocrCrop.Y), tolerance: 16 * Ui) >= 0
                    ? Cursors.IBeam : Cursors.Default;
            return;
        }
        if (_hasSelection && ToolbarContains(_cursor))
        {
            Cursor = Cursors.Hand;
            return;
        }

        if (_hasSelection)
        {
            if (_activeText is not null)
            {
                using var graphics = CreateGraphics();
                if (Rectangle.Inflate(TextResizeHandle(graphics, _activeText), AnchorHit / 2, AnchorHit / 2).Contains(_cursor))
                { Cursor = Cursors.SizeNWSE; return; }
                if (TextMoveFrame(graphics, _activeText).Contains(_cursor)
                    && !(_ime is not null ? _textPreviewBounds : Rectangle.Ceiling(_activeText.Bounds(graphics))).Contains(_cursor))
                { Cursor = Cursors.SizeAll; return; }
            }
            var hitText = HitText(_cursor);
            if (_ime is not null || (_bar.Tool == ToolKind.Text || _activeText is not null) && hitText is not null
                || _bar.Tool == ToolKind.Text && _selection.Contains(_cursor))
            {
                SetTextCursor(hitText);
                return;
            }
            if (SetAnnotationCursor(_cursor)) return;
            if (_bar.Tool != ToolKind.None && _selection.Contains(_cursor))
            {
                Cursor = Cursors.Cross;
                return;
            }

            var index = HitAnchor(_cursor);

            if (index >= 0)
            {
                Cursor = index switch
                {
                    0 or 7 => Cursors.SizeNWSE,
                    1 or 6 => Cursors.SizeNS,
                    2 or 5 => Cursors.SizeNESW,
                    3 or 4 => Cursors.SizeWE,
                    _ => Cursors.Default
                };
                return;
            }

            if (_selection.Contains(_cursor))
            {
                Cursor = Cursors.SizeAll;
                return;
            }
        }

        Cursor = Cursors.Cross;
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        _crosshair?.Hide(); base.OnMouseLeave(e);
    }
    protected override void OnActivated(EventArgs e) { base.OnActivated(e); if (_crosshair is not null) UpdateCursor(); }
    private Rectangle MagnifierDirtyBounds(Point point)
    {
        var source = Math.Max(3, (int)Math.Round(MagnifierSize * Ui) / Zoom);
        if (source % 2 == 0) source--;
        var size = source * Zoom; var gap = (int)Math.Round(24 * Ui);
        var x = point.X + gap; var y = point.Y + gap;
        if (x + size > _virtual.Width) x = point.X - gap - size;
        if (y + size > _virtual.Height) y = point.Y - gap - size;
        var labelHeight = (int)Math.Ceiling(_badgeFont.Height * 3 + 16 * Ui);
        var labelWidth = (int)Math.Round(380 * Ui);
        var labelX = Math.Clamp(x, 0, Math.Max(0, _virtual.Width - labelWidth));
        return Rectangle.Inflate(Rectangle.Union(new Rectangle(x, y, size, size),
            new Rectangle(labelX, Math.Max(0, y - labelHeight - 8), labelWidth, labelHeight)), 4, 4);
    }
}
