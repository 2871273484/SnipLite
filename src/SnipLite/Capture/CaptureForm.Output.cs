using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace SnipLite;

internal sealed class CaptureResult
{
    public required Bitmap Image { get; init; }

    /// <summary>Selection in physical screen coordinates.</summary>
    public required Rectangle Bounds { get; init; }

    /// <summary>True when the user asked for a pinned window instead of a copy.</summary>
    public bool Pin { get; init; }
    public CaptureAction? Action { get; init; }
    public bool KeepOpen { get; init; }
}

internal sealed partial class CaptureForm
{
    private void ExecuteAction(CaptureAction action, bool exit)
    {
        if (!_hasSelection || _finished) return;
        CommitText();
        if (action == CaptureAction.None) { if (exit) Cancel(); return; }
        var crop = Crop; if (crop.Width < 1 || crop.Height < 1) return;
        FinishSelection(crop, pin: action == CaptureAction.Pin, action: action, keepOpen: !exit);
    }

    private Rectangle Crop =>
        Rectangle.Intersect(_selection, new Rectangle(0, 0, _virtual.Width, _virtual.Height));

    private Bitmap RenderComposite(Rectangle crop)
    {
        var image = new Bitmap(crop.Width, crop.Height, PixelFormat.Format32bppArgb);

        using var g = Graphics.FromImage(image);
        g.InterpolationMode = InterpolationMode.NearestNeighbor;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        if (!_recordingLive || !DrawLiveSource(g, Point.Empty))
            g.DrawImage(_screenshot, new Rectangle(0, 0, crop.Width, crop.Height), crop, GraphicsUnit.Pixel);
        _outputCursor?.Draw(g, new Point(_virtual.X + crop.X, _virtual.Y + crop.Y));
        DrawTranslationOverlay(g, new Point(-crop.X, -crop.Y));

        if (_shapes.Count > 0) DrawCaptureAnnotations(g, crop, Point.Empty);

        return image;
    }

    private void Copy()
    {
        if (!_hasSelection) return;
        CommitText();

        var crop = Crop;
        if (crop.Width < 1 || crop.Height < 1) return;

        FinishSelection(crop, pin: _resultPin, action: CaptureAction.Copy);
    }

    private void SaveAs()
    {
        if (!_hasSelection) return;
        CommitText();

        var crop = Crop;
        if (crop.Width < 1 || crop.Height < 1) return;

        using var dialog = Services.CreateImageSaveDialog(_settings);

        if (dialog.ShowDialog(this) != DialogResult.OK)
            return;

        try
        {
            using var image = RenderComposite(crop);
            var jpeg = dialog.FilterIndex == 2;
            Services.SaveImage(image, dialog.FileName, jpeg, _settings.JpegQuality);
            if (_settings.SoundOnSave) _ = Services.PlaySoundAsync(_settings.CaptureSound);
            Services.RememberImageSaveFormat(_settings, jpeg);
            Toast.Show(UiText.T("已保存：") + Path.GetFileName(dialog.FileName));
        }
        catch (Exception ex)
        {
            Toast.Show(UiText.T("保存失败：") + ex.Message);
        }
    }

    private void CopySelectionToClipboard()
    {
        var crop = Crop;
        if (crop.Width < 1 || crop.Height < 1) return;
        try
        {
            using var image = RenderComposite(crop);
            Services.CopyImage(image, _settings.CaptureBitmapClipboard, _settings);
        }
        catch (Exception ex) { AppLog.Write("自动复制截图失败", ex); Toast.Error(UiText.T("自动复制截图失败：") + ex.Message); }
    }

    private bool TryCopyAndExitAfterSelection()
    {
        if (!_hasSelection || !_settings.CopyAndExitAfterCapture || _ocrCapture || _qrCaptureOnly || _translationCapture)
            return false;
        var crop = Crop;
        if (crop.Width < 1 || crop.Height < 1) return false;
        ExecuteAction(CaptureAction.Copy, true);
        return true;
    }

    private void Confirm()
    {
        if (_finished || !_hasSelection) return;

        CommitText();

        var crop = Crop;
        if (crop.Width < 1 || crop.Height < 1) return;

        FinishSelection(crop, pin: _resultPin);
    }

    internal bool TryPinSelection()
    {
        if (_finished || _sizeEditorOpen || !_hasSelection || _dragging || _current is not null || _annotationDrag is not null || _movingText || _resizingText || _dragMode != 0)
            return false;
        if (Crop.Width < 1 || Crop.Height < 1) return false;
        _resultPin = true;
        Confirm();
        return true;
    }

    private void FinishSelection(Rectangle crop, bool pin, CaptureAction? action = null, bool keepOpen = false)
    {
        var bounds = crop;
        bounds.Offset(_virtual.Location);
        var result = new CaptureResult
        {
            Image = RenderComposite(crop),
            Bounds = bounds,
            Pin = pin,
            Action = action,
            KeepOpen = keepOpen
        };

        Finish(result);
    }

    private void Finish(CaptureResult result)
    {
        if (!result.KeepOpen && CloseRecordingPanel(() => Finish(result))) return;
        // Raise Done before Close so handlers (e.g. pin annotate) still own their
        // context; FormClosed must not race ahead and create a second pin.
        if (!result.KeepOpen) _finished = true;
        Done?.Invoke(result);
        if (!result.KeepOpen && !IsDisposed) Close();
    }

    private void Cancel()
    {
        if (_finished || CloseRecordingPanel(Cancel)) return;

        CommitText();
        _finished = true;
        Done?.Invoke(null);
        if (!IsDisposed) Close();
    }
}
