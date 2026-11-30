namespace SnipLite;

internal sealed partial class CaptureForm
{
    private TextShape? _activeText;
    private TextShape? _editingText;
    private bool _selectingEditorText;
    private int _editorSelectionAnchor;
    private Rectangle _textPreviewBounds;
    private TextIBeamCursor? _textCursor;
    private bool _movingText;
    private bool _resizingText;
    private float _resizeFontStart;
    private RectangleF _resizeTextBounds;
    private Point _textDragOrigin;
    private Point _textDragCursor;
    private List<Shape>? _beforeTextDrag;
    private ImeSink? _ime;
    private Font? _textFont;
    private System.Windows.Forms.Timer? _caretTimer;
    private string _textText = string.Empty;
    private Point _textAnchor;
    private Rectangle _caretRect;
    private Rectangle _composeRect;
    private bool _caretOn;

    /// <summary>
    /// Snipaste's text tool has no visible box: the glyphs and the caret are
    /// painted straight onto the frozen screenshot, while a 1x1 edit control
    /// follows the caret to receive keyboard and IME input. Nothing opaque is
    /// ever laid over the image, so the live preview is exactly what the
    /// committed <see cref="TextShape"/> will look like.
    /// </summary>
    private void BeginText(Point p)
    {
        StartTextInput(p, null, null);
    }

    private void EditText(TextShape text, Point caretPoint)
    {
        CommitText();
        LoadTextStyle(text);
        StartTextInput(text.At, text, caretPoint);
    }

    private void StartTextInput(Point p, TextShape? existing, Point? caretPoint)
    {
        CommitText();

        _textAnchor = p;
        _textText = existing?.Text ?? string.Empty;

        _activeText = existing; _editingText = existing;
        _textFont = TextShape.CreateFont(_bar.FontFamily, _bar.FontSize, TextShape.StyleOf(_bar.Bold, _bar.Italic));

        _ime = new ImeSink
        {
            BorderStyle = BorderStyle.None,
            Multiline = true,
            AcceptsReturn = true,
            WordWrap = false,
            ScrollBars = ScrollBars.None,
            TabStop = false,
            ShortcutsEnabled = true,
            BackColor = Color.FromArgb(30, 30, 30),
            ForeColor = Color.FromArgb(30, 30, 30),
            Font = _textFont,
            Location = p,
            Size = new Size(1, 1)
        };
        _ime.Text = _textText;
        _ime.Select(_textText.Length, 0);

        _ime.TextChanged += (_, _) =>
        {
            _textText = _ime?.Text ?? string.Empty;
            RestartCaret();
            RefreshText();
        };

        _ime.KeyUp += (_, _) =>
        {
            if (_ime is null) return;
            RestartCaret();
            RefreshText();
        };

        _ime.CompositionChanged += () =>
        {
            RestartCaret();
            RefreshText();
        };

        _ime.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Enter || e.Shift) return;

            e.SuppressKeyPress = true;
            if (CommitText()) Invalidate();
        };

        Controls.Add(_ime);

        RestartCaret();
        _ime.Focus();
        if (caretPoint is Point point) PlaceTextCaret(point, false);
        RefreshText(); InvalidateAnnotations(); UpdateCursor();
    }

    private void RestyleText()
    {
        if (_activeText is not null && _ime is null)
        {
            SaveUndo();
            _activeText.FontFamily = _bar.FontFamily; _activeText.FontSize = _bar.FontSize;
            _activeText.Bold = _bar.Bold; _activeText.Italic = _bar.Italic; _activeText.Color = _bar.Color;
            InvalidateAnnotations();
        }
        if (_ime is null) return;

        var oldFont = _textFont;
        _textFont = TextShape.CreateFont(_bar.FontFamily, _bar.FontSize, TextShape.StyleOf(_bar.Bold, _bar.Italic));
        _ime.Font = _textFont;
        oldFont?.Dispose();

        RefreshText(); UpdateCursor();
        Invalidate(_selection);
    }

    private void RestartCaret()
    {
        _caretOn = true;

        if (_caretTimer is null)
        {
            _caretTimer = new System.Windows.Forms.Timer { Interval = 530 };
            _caretTimer.Tick += (_, _) =>
            {
                _caretOn = !_caretOn;
                InvalidateCaret();
            };
        }
        else
        {
            _caretTimer.Stop();
        }

        _caretTimer.Start();
    }

    /// <summary>Invalidate only the caret / composition strip, never the 4K overlay.</summary>
    private void InvalidateCaret()
    {
        var dirty = Rectangle.Union(_caretRect, _composeRect);
        if (dirty.IsEmpty) return;

        dirty.Inflate(12, 4);
        Invalidate(dirty);
    }

    private void RefreshText()
    {
        if (_ime is null || _textFont is null) return;

        var previous = Rectangle.Union(_textPreviewBounds, Rectangle.Union(_caretRect, _composeRect));
        UpdateCaret();
        using (var graphics = CreateGraphics())
            _textPreviewBounds = TextEditLayout.Bounds(graphics, _textFont, PreviewText(), _textAnchor);

        var dirty = Rectangle.Union(previous, Rectangle.Union(_textPreviewBounds, Rectangle.Union(_caretRect, _composeRect)));
        if (dirty.IsEmpty) return;

        dirty.Inflate(12, 12);
        Invalidate(dirty);
    }

    private void PlaceTextCaret(Point point, bool extend)
    {
        if (_ime is null || _textFont is null) return;
        using var graphics = CreateGraphics();
        var index = TextEditLayout.HitTest(graphics, _textFont, _textText, _textAnchor, point);
        var anchor = extend ? _ime.SelectionStart : index;
        _ime.Select(Math.Min(anchor, index), Math.Abs(index - anchor));
        _ime.Focus(); RestartCaret(); RefreshText();
    }

    private void UpdateCaret()
    {
        _caretRect = Rectangle.Empty;
        _composeRect = Rectangle.Empty;

        if (_ime is null || _textFont is null) return;

        using var g = CreateGraphics();
        var index = Math.Clamp(_ime.SelectionStart, 0, _textText.Length);
        _caretRect = TextEditLayout.Caret(g, _textFont, _textText, _textAnchor, index);

        // keep the hidden sink under the caret so IME windows anchor correctly
        _ime.Bounds = new Rectangle(_caretRect.X, _caretRect.Bottom, 1, 1);

        var compose = _ime.Composition;

        if (compose.Length > 0)
        {
            _composeRect = TextEditLayout.Bounds(g, _textFont, compose, _caretRect.Location);
        }
    }

    private void DrawTextPreview(Graphics g)
    {
        if (_ime is null || _textFont is null) return;

        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;

        var compose = _ime.Composition;
        var index = Math.Clamp(_ime.SelectionStart, 0, _textText.Length);
        var selectionLength = _ime.SelectionLength;
        var display = PreviewText();
        if (compose.Length == 0 && selectionLength > 0)
        {
            using var selection = new SolidBrush(Color.FromArgb(105, _settings.Accent));
            foreach (var rect in TextEditLayout.Selection(g, _textFont, _textText, _textAnchor, index, selectionLength))
                g.FillRectangle(selection, rect);
        }
        using (var brush = new SolidBrush(_bar.Color))
            if (display.Length > 0) g.DrawString(display, _textFont, brush, _textAnchor, StringFormat.GenericTypographic);

        if (_caretOn && (selectionLength == 0 || compose.Length > 0))
        {
            var caret = compose.Length == 0 ? _caretRect
                : TextEditLayout.Caret(g, _textFont, display, _textAnchor, index + Math.Clamp(_ime.CompositionCaret, 0, compose.Length));
            TextEditLayout.DrawCaret(g, caret, _settings.Accent, Ui);
        }

        if (_composeRect.Width > 0)
        {
            using var underline = new Pen(_bar.Color, 1f);
            g.DrawLine(underline, _composeRect.Left, _composeRect.Bottom - 1, _composeRect.Right, _composeRect.Bottom - 1);
        }
    }

    private string PreviewText()
    {
        if (_ime is null || _ime.Composition.Length == 0) return _textText;
        var index = Math.Clamp(_ime.SelectionStart, 0, _textText.Length);
        return _textText[..index] + _ime.Composition + _textText[(index + _ime.SelectionLength)..];
    }

    private bool CommitText()
    {
        if (_ime is null) return false;

        var text = _textText;
        var existing = _editingText;
        var anchor = _textAnchor;
        var color = _bar.Color;
        var fontSize = _bar.FontSize;
        var family = _bar.FontFamily;
        var bold = _bar.Bold;
        var italic = _bar.Italic;

        EndText();

        if (existing is not null)
        {
            var changed = existing.Text != text || existing.FontFamily != family || existing.FontSize != fontSize
                || existing.Color != color || existing.Bold != bold || existing.Italic != italic;
            if (changed)
            {
                SaveUndo();
                existing.Text = text; existing.FontFamily = family; existing.FontSize = fontSize;
                existing.Color = color; existing.Bold = bold; existing.Italic = italic;
                if (string.IsNullOrWhiteSpace(text)) _shapes.Remove(existing);
            }
            _activeText = _shapes.Contains(existing) ? existing : null;
        }
        else if (!string.IsNullOrWhiteSpace(text))
        {
            SaveUndo();
            _activeText = new TextShape
            {
                At = anchor,
                Text = text,
                Color = color,
                FontSize = fontSize,
                FontFamily = family,
                Bold = bold,
                Italic = italic
            };
            _shapes.Add(_activeText);
        }

        InvalidateAnnotations(); RestoreFocus(); UpdateCursor();
        return true;
    }

    private void CancelText()
    {
        if (_ime is null) return;

        var existing = _editingText;
        EndText(); _activeText = existing;
        if (existing is not null) LoadTextStyle(existing);
        RestoreFocus();
        InvalidateAnnotations(); UpdateCursor();
    }

    private void EndText()
    {
        _caretTimer?.Stop();
        _caretTimer?.Dispose();
        _caretTimer = null;

        if (_ime is not null)
        {
            Controls.Remove(_ime);
            _ime.Dispose();
            _ime = null;
        }

        _textFont?.Dispose();
        _textFont = null;

        _textText = string.Empty;
        _editingText = null;
        _selectingEditorText = false;
        _textPreviewBounds = Rectangle.Empty;
        _caretRect = Rectangle.Empty;
        _composeRect = Rectangle.Empty;
    }

    private Rectangle TextResizeHandle(Graphics graphics, TextShape text)
    {
        var bounds = ReferenceEquals(text, _editingText) && _textFont is not null
            ? TextEditLayout.Bounds(graphics, _textFont, _textText, _textAnchor) : text.Bounds(graphics);
        var size = Math.Max(7, (int)(7 * Ui));
        return new Rectangle((int)bounds.Right - size / 2, (int)bounds.Bottom - size / 2, size, size);
    }

    private Rectangle TextMoveFrame(Graphics graphics, TextShape text) =>
        Rectangle.Inflate(Rectangle.Ceiling(text.Bounds(graphics)), Math.Max(5, (int)(5 * Ui)), Math.Max(5, (int)(5 * Ui)));

    private void SetTextCursor(TextShape? text)
    {
        using var graphics = CreateGraphics();
        using var font = TextShape.CreateFont(text?.FontFamily ?? _bar.FontFamily, text?.FontSize ?? _bar.FontSize,
            TextShape.StyleOf(text?.Bold ?? _bar.Bold, text?.Italic ?? _bar.Italic));
        var height = Math.Clamp((int)Math.Ceiling((_textFont ?? font).GetHeight(graphics)), 8, 1024);
        if (_textCursor?.Height == height) { Cursor = _textCursor.Cursor; return; }
        try
        {
            var cursor = new TextIBeamCursor(height); var previous = _textCursor;
            _textCursor = cursor; Cursor = cursor.Cursor; previous?.Dispose();
        }
        catch (System.ComponentModel.Win32Exception) { Cursor = Cursors.IBeam; }
        catch (ArgumentException) { Cursor = Cursors.IBeam; }
    }
}
