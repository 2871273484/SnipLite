namespace SnipLite;

internal sealed partial class CaptureForm
{
    private OcrDocument? _ocrDocument;
    private bool _ocrMode;
    private bool _recognitionBusy;
    private int _recognitionVersion;
    private CancellationTokenSource? _recognitionCancellation;
    private int _ocrAnchor = -1;
    private int _ocrEnd = -1;
    private bool _selectingText;
    private Rectangle _ocrCrop;
    private string? _qrText;

    private async Task RecognizeSelectionAsync(bool ocr)
    {
        if (!_hasSelection || _recognitionBusy || _ocrMode || _finished) return;
        CommitText();
        ClearQrResult();
        var crop = Crop;
        if (crop.Width < 1 || crop.Height < 1) return;
        using var image = RenderComposite(crop);
        using var cancellation = new CancellationTokenSource();
        _recognitionCancellation = cancellation;
        var version = ++_recognitionVersion;
        _recognitionBusy = true;
        _ocrMode = ocr;
        _ocrCrop = crop;
        _ocrDocument = null;
        _ocrAnchor = _ocrEnd = -1;
        _showMagnifier = false;
        _bar.OcrMode = ocr;
        _bar.OcrCopyVisible = false;
        _bar.ResultCopied = false;
        _bar.SetStatus(() => ocr ? UiText.T("正在识别文字…  Esc 返回标注") : UiText.T("正在识别二维码 / 条码…  Esc 取消"));
        UpdateCursor();
        Invalidate();
        try
        {
            if (ocr)
            {
                var document = await Services.RecognizeTextAsync(image, cancellation.Token);
                if (IsDisposed || version != _recognitionVersion) return;
                _recognitionBusy = false;
                _ocrDocument = document;
                _bar.OcrCopyVisible = document.Characters.Count > 0;
                _bar.SetStatus(() => document.Characters.Count == 0
                    ? UiText.T("未识别到文字，按 Esc 返回后调整选区")
                    : UiText.T("拖动选字 · Ctrl+A 全选 · Ctrl+C 复制 · Esc 返回编辑"));
            }
            else
            {
                var text = await Task.Run(() => Services.DecodeQr(image), cancellation.Token);
                if (IsDisposed || version != _recognitionVersion) return;
                ShowInlineQr(text);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (IsDisposed || version != _recognitionVersion) return;
            _recognitionBusy = false;
            _bar.SetStatus(() => UiText.T("识别失败：") + ex.Message);
            Toast.Error(_bar.Status);
        }
        finally
        {
            if (ReferenceEquals(_recognitionCancellation, cancellation)) _recognitionCancellation = null;
            if (!IsDisposed && version == _recognitionVersion)
            {
                UpdateCursor();
                Invalidate();
            }
        }
    }

    private void ExitRecognition()
    {
        _recognitionVersion++;
        CancelRecognition();
        _recognitionBusy = _ocrMode = _selectingText = false;
        Capture = false;
        _ocrDocument = null;
        _ocrAnchor = _ocrEnd = -1;
        _bar.OcrMode = false;
        _bar.OcrCopyVisible = false;
        _bar.ResultCopied = false;
        _bar.Status = "";
        UpdateCursor();
        Invalidate();
    }

    private void CancelRecognition()
    {
        _recognitionCancellation?.Cancel();
        _recognitionCancellation = null;
    }

    private void ShowInlineQr(string? text)
    {
        _recognitionBusy = false;
        _qrText = string.IsNullOrEmpty(text) ? null : text;
        _bar.SetStatus(() => _qrText ?? UiText.T("未检测到二维码 / 条码，请调整选区后重试"));
        _bar.ResultCopyVisible = _qrText is not null;
        _bar.ResultCopied = false;
        UpdateCursor(); Invalidate();
    }
    private void ClearQrResult()
    {
        if (_qrText is null && !_bar.ResultCopyVisible) return;
        _qrText = null; _bar.ResultCopyVisible = false; _bar.ResultCopied = false; _bar.Status = "";
    }
    private void CopyInlineQr()
    {
        if (string.IsNullOrEmpty(_qrText)) return;
        try { Clipboard.SetText(_qrText); _bar.ResultCopied = true; }
        catch { _bar.ResultCopied = false; Toast.Error(UiText.T("复制失败，请重试")); }
        Invalidate();
    }

    private void CopyOcrText(bool allIfUnselected = false)
    {
        var text = allIfUnselected && (_ocrAnchor < 0 || _ocrEnd < 0)
            ? _ocrDocument?.Text ?? "" : _ocrDocument?.GetText(_ocrAnchor, _ocrEnd) ?? "";
        if (text.Length == 0)
        {
            _bar.SetStatus(() => UiText.T("请先拖动选择文字，或按 Ctrl+A 全选"));
        }
        else
        {
            try
            {
                Clipboard.SetText(text);
                _bar.ResultCopied = true;
                _bar.SetStatus(() => UiText.T("已复制选中文字，可继续划词 · Esc 返回标注"));
            }
            catch { _bar.SetStatus(() => UiText.T("复制失败，请重试")); }
        }
        Invalidate();
    }

    private void DrawOcrSelection(Graphics g)
    {
        if (!_ocrMode || _ocrDocument is null) return;
        using var fill = new SolidBrush(Color.FromArgb(100, _bar.Accent));
        using var line = new Pen(Color.FromArgb(150, _bar.Accent), Math.Max(1, Ui));
        var start = Math.Min(_ocrAnchor, _ocrEnd);
        var end = Math.Max(_ocrAnchor, _ocrEnd);
        for (var i = 0; i < _ocrDocument.Characters.Count; i++)
        {
            var bounds = _ocrDocument.Characters[i].Bounds;
            bounds.Offset(_ocrCrop.Location);
            if (start >= 0 && i >= start && i <= end)
            {
                bounds.Inflate(Math.Max(1, bounds.Height * .12f), Math.Max(1, Ui));
                g.FillRectangle(fill, bounds);
            }
            else g.DrawLine(line, bounds.Left, bounds.Bottom, bounds.Right, bounds.Bottom);
        }
    }
}
