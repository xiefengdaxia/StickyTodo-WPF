using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using StickyTodo.Core.Ocr;
using StickyTodo.Notes.Services;
using Point = Avalonia.Point;
using Rectangle = System.Drawing.Rectangle;
using ShapeLine = Avalonia.Controls.Shapes.Line;
using ShapeRect = Avalonia.Controls.Shapes.Rectangle;
using ShapePath = Avalonia.Controls.Shapes.Path;

namespace StickyTodo.Notes.Views;

/// <summary>框选结果：裁好的 PNG + 选区屏幕物理左上角；长截图时 Png 为空、带上滚动区域。</summary>
public sealed record SnipResult(
    byte[]? Png,
    PixelPoint TopLeft,
    System.Drawing.Rectangle? LongShotRegion);

/// <summary>
/// 截图遮罩（Avalonia 版）：整屏截图铺底，拖动框选、拖角改大小、按住选区移动；
/// 支持画笔/直线/矩形/文字标注，贴图时把标注合成进图片。
/// 亮区 + 压暗背景靠两张同源图叠加（选中区用 Clip 切出来），Win7 不支持逐像素透明也能用。
/// </summary>
public partial class SnipOverlayWindow : Window
{
    private const double MinSize = 8;
    private const double HandleSize = 10;

    private enum Tool
    {
        Select,
        Pen,
        Line,
        Rect,
        Text,
    }

    private enum Interaction
    {
        None,
        NewSelection,
        Move,
        ResizeTL,
        ResizeTR,
        ResizeBL,
        ResizeBR,
    }

    private abstract class Anno
    {
        public string ColorHex { get; init; } = "#FFF03A3A";
        public double Width { get; init; } = 3;

        public abstract Control CreateVisual();
        public abstract void Draw(System.Drawing.Graphics graphics, Rect selection, double sx, double sy);
    }

    private sealed class PenAnno : Anno
    {
        public List<Point> Points { get; init; } = new();

        public override Control CreateVisual()
        {
            var line = new Polyline
            {
                Stroke = new SolidColorBrush(Avalonia.Media.Color.Parse(ColorHex)),
                StrokeThickness = Width,
                StrokeLineCap = PenLineCap.Round,
                StrokeJoin = PenLineJoin.Round,
            };

            foreach (var point in Points)
            {
                line.Points.Add(point);
            }

            return line;
        }

        public override void Draw(System.Drawing.Graphics graphics, Rect selection, double sx, double sy)
        {
            if (Points.Count < 2)
            {
                return;
            }

            var pen = new System.Drawing.Pen(ToDrawingColor(ColorHex), (float)(Width * sx))
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round,
            };
            var points = Points.Select(p => new PointF(
                (float)((p.X - selection.X) * sx),
                (float)((p.Y - selection.Y) * sy))).ToArray();
            graphics.DrawLines(pen, points);
            pen.Dispose();
        }
    }

    private sealed class LineAnno : Anno
    {
        public Point Start { get; init; }
        public Point End { get; init; }

        public override Control CreateVisual() => new ShapeLine
        {
            StartPoint = Start,
            EndPoint = End,
            Stroke = new SolidColorBrush(Avalonia.Media.Color.Parse(ColorHex)),
            StrokeThickness = Width,
        };

        public override void Draw(System.Drawing.Graphics graphics, Rect selection, double sx, double sy)
        {
            using var pen = new System.Drawing.Pen(ToDrawingColor(ColorHex), (float)(Width * sx));
            graphics.DrawLine(pen,
                (float)((Start.X - selection.X) * sx), (float)((Start.Y - selection.Y) * sy),
                (float)((End.X - selection.X) * sx), (float)((End.Y - selection.Y) * sy));
        }
    }

    private sealed class RectAnno : Anno
    {
        public Point Start { get; init; }
        public Point End { get; init; }

        public override Control CreateVisual()
        {
            var x = Math.Min(Start.X, End.X);
            var y = Math.Min(Start.Y, End.Y);
            var rect = new ShapeRect
            {
                Width = Math.Abs(End.X - Start.X),
                Height = Math.Abs(End.Y - Start.Y),
                Stroke = new SolidColorBrush(Avalonia.Media.Color.Parse(ColorHex)),
                StrokeThickness = Width,
            };
            Canvas.SetLeft(rect, x);
            Canvas.SetTop(rect, y);
            return rect;
        }

        public override void Draw(System.Drawing.Graphics graphics, Rect selection, double sx, double sy)
        {
            using var pen = new System.Drawing.Pen(ToDrawingColor(ColorHex), (float)(Width * sx));
            graphics.DrawRectangle(pen,
                (float)((Math.Min(Start.X, End.X) - selection.X) * sx),
                (float)((Math.Min(Start.Y, End.Y) - selection.Y) * sy),
                (float)(Math.Abs(End.X - Start.X) * sx),
                (float)(Math.Abs(End.Y - Start.Y) * sy));
        }
    }

    private sealed class TextAnno : Anno
    {
        public Point At { get; init; }
        public string Text { get; init; } = string.Empty;

        public override Control CreateVisual()
        {
            var block = new TextBlock
            {
                Text = Text,
                FontSize = 14,
                FontWeight = FontWeight.SemiBold,
                Foreground = new SolidColorBrush(Avalonia.Media.Color.Parse(ColorHex)),
            };
            Canvas.SetLeft(block, At.X);
            Canvas.SetTop(block, At.Y);
            return block;
        }

        public override void Draw(System.Drawing.Graphics graphics, Rect selection, double sx, double sy)
        {
            using var font = new System.Drawing.Font("Microsoft YaHei", (float)(14 * sy), System.Drawing.FontStyle.Bold, GraphicsUnit.Pixel);
            using var brush = new System.Drawing.SolidBrush(ToDrawingColor(ColorHex));
            graphics.DrawString(Text, font, brush,
                (float)((At.X - selection.X) * sx),
                (float)((At.Y - selection.Y) * sy));
        }
    }

    private readonly Avalonia.Media.Imaging.Bitmap _shot;
    private readonly byte[] _png;
    private readonly TaskCompletionSource<SnipResult?> _done = new();
    private readonly double _scale;
    private readonly List<Anno> _annos = new();

    private Rect _selection;
    private Rect _selectionStart;
    private Interaction _interaction;
    private Point _pressPoint;
    private bool _busy;
    private SnipResult? _result;

    private Tool _tool = Tool.Select;
    private string _colorHex = "#FFF03A3A";
    private double _thickness = 3;

    private bool _drawing;
    private readonly List<Point> _penPoints = new();
    private Polyline? _penPreview;
    private ShapeLine? _linePreview;
    private ShapeRect? _rectPreview;
    private Point _textPoint;

    // ---- 提取文字：在图上按原位置拖选文字 ----
    private OcrTextSelector? _ocrSelector;
    private bool _ocrSelecting;
    private bool _ocrDragged;
    private Point _ocrPressPoint;
    private int _ocrPressHit = -1;
    private ShapePath? _ocrHighlight;
    private const double OcrDragThreshold = 3;
    private static readonly Cursor IbeamCursor = new(StandardCursorType.Ibeam);
    private static readonly Cursor CrossCursor = new(StandardCursorType.Cross);

    public SnipOverlayWindow(byte[] png)
    {
        InitializeComponent();

        _png = png;
        _shot = new Avalonia.Media.Imaging.Bitmap(new MemoryStream(png));
        _scale = Math.Max(1e-6, Screens.Primary?.Scaling ?? 1.0);

        var bounds = ScreenCaptureService.GetVirtualScreenBounds();
        Position = new PixelPoint(bounds.Left, bounds.Top);
        Width = Math.Max(1, bounds.Width / _scale);
        Height = Math.Max(1, bounds.Height / _scale);

        Backdrop.Source = _shot;
        BrightShot.Source = _shot;

        Cursor = new Cursor(StandardCursorType.Cross);

        Root.PointerPressed += Root_PointerPressed;
        Root.PointerMoved += Root_PointerMoved;
        Root.PointerReleased += Root_PointerReleased;
        TextEditor.KeyDown += TextEditor_KeyDown;
        TextEditor.LostFocus += (_, _) => CommitText();
    }

    /// <summary>显示遮罩并等用户操作；取消返回 null。</summary>
    public async Task<SnipResult?> ShowAsync()
    {
        Show();
        Activate();
        Focus();
        return await _done.Task;
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _done.TrySetResult(_result);
        _shot.Dispose();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        // 提取文字模式：Esc 退出选字（不关遮罩）、Ctrl+C 复制选中文字、Ctrl+A 全选
        if (_ocrSelector is not null)
        {
            if (e.Key == Key.Escape)
            {
                ExitOcrMode();
                e.Handled = true;
                return;
            }

            if (e.Key == Key.C && e.KeyModifiers == KeyModifiers.Control)
            {
                CopyOcrSelection();
                e.Handled = true;
                return;
            }

            if (e.Key == Key.A && e.KeyModifiers == KeyModifiers.Control)
            {
                _ocrSelector.SelectAll();
                RenderOcrHighlight();
                UpdateOcrBar();
                e.Handled = true;
                return;
            }
        }

        if (e.Key == Key.Escape)
        {
            if (TextEditor.IsVisible)
            {
                TextEditor.IsVisible = false;
                e.Handled = true;
                return;
            }

            _result = null;
            Close();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && HasSelection && !TextEditor.IsVisible)
        {
            Pin_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (e.Key == Key.T && e.KeyModifiers.HasFlag(KeyModifiers.Control) && HasSelection)
        {
            Ocr_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (e.Key == Key.L && e.KeyModifiers.HasFlag(KeyModifiers.Control) && HasSelection)
        {
            LongShot_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (e.Key == Key.Z && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            UndoLast();
            e.Handled = true;
        }
        else if (e.KeyModifiers == KeyModifiers.None)
        {
            // 单键切换标注工具（画笔/直线/矩形/文字）
            switch (e.Key)
            {
                case Key.P:
                    SetTool(Tool.Pen);
                    e.Handled = true;
                    break;
                case Key.L:
                    SetTool(Tool.Line);
                    e.Handled = true;
                    break;
                case Key.R:
                    SetTool(Tool.Rect);
                    e.Handled = true;
                    break;
                case Key.T:
                    SetTool(Tool.Text);
                    e.Handled = true;
                    break;
            }
        }

        base.OnKeyDown(e);
    }

    private bool HasSelection => _selection.Width >= MinSize && _selection.Height >= MinSize;

    // ---------------- 选区交互 ----------------

    private void Handle_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_busy || sender is not Border { Tag: string tag } || !e.GetCurrentPoint(Root).Properties.IsLeftButtonPressed)
        {
            return;
        }

        ExitOcrMode();
        _interaction = tag switch
        {
            "tl" => Interaction.ResizeTL,
            "tr" => Interaction.ResizeTR,
            "bl" => Interaction.ResizeBL,
            _ => Interaction.ResizeBR,
        };
        _pressPoint = e.GetPosition(Root);
        _selectionStart = _selection;
        e.Pointer.Capture(Root);
        e.Handled = true;
    }

    private void Root_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_busy || e.Handled || !e.GetCurrentPoint(Root).Properties.IsLeftButtonPressed)
        {
            return;
        }

        if (Toolbar.IsVisible &&
            Toolbar.Bounds.Width > 0 &&
            Toolbar.Bounds.Contains(e.GetPosition(Toolbar)))
        {
            return;
        }

        var point = e.GetPosition(Root);

        if (TextEditor.IsVisible)
        {
            CommitText();
            return;
        }

        // 提取文字模式：在选区内按下开始拖选文字；点选区外退出选字模式，按原逻辑重新框选
        if (_ocrSelector is not null)
        {
            if (!_selection.Contains(point))
            {
                ExitOcrMode();
            }
            else
            {
                var local = new Point(point.X - _selection.X, point.Y - _selection.Y);
                _ocrSelecting = true;
                _ocrDragged = false;
                _ocrPressPoint = point;
                _ocrPressHit = _ocrSelector.HitTest((float)local.X, (float)local.Y);
                _ocrSelector.Begin((float)local.X, (float)local.Y);
                RenderOcrHighlight();
                UpdateOcrBar();
                e.Pointer.Capture(Root);
                Cursor = IbeamCursor;
                e.Handled = true;
                return;
            }
        }

        if (_tool != Tool.Select)
        {
            if (!HasSelection || !_selection.Contains(point))
            {
                return;
            }

            if (_tool == Tool.Text)
            {
                ShowTextEditor(point);
                e.Handled = true;
                return;
            }

            StartDrawing(point);
            e.Pointer.Capture(Root);
            e.Handled = true;
            return;
        }

        if (HasSelection && _selection.Contains(point))
        {
            _interaction = Interaction.Move;
            _pressPoint = point;
            _selectionStart = _selection;
            e.Pointer.Capture(Root);
            e.Handled = true;
            return;
        }

        _interaction = Interaction.NewSelection;
        _pressPoint = point;
        _selection = default;
        HideSelection();
        e.Pointer.Capture(Root);
        e.Handled = true;
    }

    private void Root_PointerMoved(object? sender, PointerEventArgs e)
    {
        var point = e.GetPosition(Root);

        if (_ocrSelecting && _ocrSelector is not null)
        {
            if (!_ocrDragged
                && (Math.Abs(point.X - _ocrPressPoint.X) > OcrDragThreshold
                    || Math.Abs(point.Y - _ocrPressPoint.Y) > OcrDragThreshold))
            {
                _ocrDragged = true;
            }

            var local = new Point(point.X - _selection.X, point.Y - _selection.Y);
            _ocrSelector.MoveTo((float)local.X, (float)local.Y);
            RenderOcrHighlight();
            if (_ocrDragged)
            {
                UpdateOcrBar();
            }

            e.Handled = true;
            return;
        }

        if (_interaction == Interaction.None && !_drawing)
        {
            if (_ocrSelector is not null)
            {
                var local = new Point(point.X - _selection.X, point.Y - _selection.Y);
                Cursor = _selection.Contains(point) && _ocrSelector.HitTest((float)local.X, (float)local.Y) >= 0
                    ? IbeamCursor
                    : CrossCursor;
            }

            return;
        }

        if (_drawing)
        {
            UpdateDrawing(point);
            e.Handled = true;
            return;
        }

        var maxW = Math.Max(1, Root.Bounds.Width);
        var maxH = Math.Max(1, Root.Bounds.Height);

        switch (_interaction)
        {
            case Interaction.NewSelection:
            {
                var x = Math.Clamp(Math.Min(_pressPoint.X, point.X), 0, maxW);
                var y = Math.Clamp(Math.Min(_pressPoint.Y, point.Y), 0, maxH);
                var w = Math.Clamp(Math.Abs(point.X - _pressPoint.X), 0, maxW - x);
                var h = Math.Clamp(Math.Abs(point.Y - _pressPoint.Y), 0, maxH - y);
                _selection = new Rect(x, y, w, h);
                break;
            }

            case Interaction.Move:
            {
                var dx = point.X - _pressPoint.X;
                var dy = point.Y - _pressPoint.Y;
                var x = Math.Clamp(_selectionStart.X + dx, 0, maxW - _selectionStart.Width);
                var y = Math.Clamp(_selectionStart.Y + dy, 0, maxH - _selectionStart.Height);
                _selection = new Rect(x, y, _selectionStart.Width, _selectionStart.Height);
                break;
            }

            default:
            {
                var start = _selectionStart;
                var left = start.X;
                var top = start.Y;
                var right = start.Right;
                var bottom = start.Bottom;
                var dx = point.X - _pressPoint.X;
                var dy = point.Y - _pressPoint.Y;

                switch (_interaction)
                {
                    case Interaction.ResizeTL:
                        left = Math.Clamp(left + dx, 0, right - MinSize);
                        top = Math.Clamp(top + dy, 0, bottom - MinSize);
                        break;
                    case Interaction.ResizeTR:
                        right = Math.Clamp(right + dx, left + MinSize, maxW);
                        top = Math.Clamp(top + dy, 0, bottom - MinSize);
                        break;
                    case Interaction.ResizeBL:
                        left = Math.Clamp(left + dx, 0, right - MinSize);
                        bottom = Math.Clamp(bottom + dy, top + MinSize, maxH);
                        break;
                    case Interaction.ResizeBR:
                        right = Math.Clamp(right + dx, left + MinSize, maxW);
                        bottom = Math.Clamp(bottom + dy, top + MinSize, maxH);
                        break;
                }

                _selection = new Rect(left, top, right - left, bottom - top);
                break;
            }
        }

        ApplySelection();
        e.Handled = true;
    }

    private void Root_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_ocrSelecting && _ocrSelector is not null)
        {
            _ocrSelecting = false;
            e.Pointer.Capture(null);
            // 没拖动 = 单击：选中点到的整行；拖了就保留拖选的字区间
            if (!_ocrDragged)
            {
                _ocrSelector.SelectLineAt(_ocrPressHit);
            }

            RenderOcrHighlight();
            UpdateOcrBar();
            e.Handled = true;
            return;
        }

        if (_drawing)
        {
            FinishDrawing();
        }

        if (_interaction != Interaction.None)
        {
            _interaction = Interaction.None;
            e.Pointer.Capture(null);
            ApplySelection();
        }

        e.Handled = true;
    }

    // ---------------- 标注 ----------------

    private void Tool_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag })
        {
            return;
        }

        SetTool(tag switch
        {
            "pen" => Tool.Pen,
            "line" => Tool.Line,
            "rect" => Tool.Rect,
            "text" => Tool.Text,
            _ => Tool.Select,
        });
    }

    private void SetTool(Tool tool)
    {
        ExitOcrMode();
        _tool = tool;
        UpdateToolButtons();
        Cursor = new Cursor(_tool == Tool.Text ? StandardCursorType.Ibeam : StandardCursorType.Cross);
    }

    private void UpdateToolButtons()
    {
        PenToolButton.Classes.Set("active", _tool == Tool.Pen);
        LineToolButton.Classes.Set("active", _tool == Tool.Line);
        RectToolButton.Classes.Set("active", _tool == Tool.Rect);
        TextToolButton.Classes.Set("active", _tool == Tool.Text);
    }

    private void Color_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string hex })
        {
            _colorHex = hex;
        }
    }

    private void Undo_Click(object? sender, RoutedEventArgs e) => UndoLast();

    private void UndoLast()
    {
        if (_annos.Count == 0)
        {
            return;
        }

        _annos.RemoveAt(_annos.Count - 1);
        RedrawAnnotations();
    }

    private void StartDrawing(Point point)
    {
        _drawing = true;
        _pressPoint = point;

        switch (_tool)
        {
            case Tool.Pen:
                _penPoints.Clear();
                _penPoints.Add(point);
                _penPreview = new Polyline
                {
                    Stroke = new SolidColorBrush(Avalonia.Media.Color.Parse(_colorHex)),
                    StrokeThickness = _thickness,
                    StrokeLineCap = PenLineCap.Round,
                    StrokeJoin = PenLineJoin.Round,
                };
                _penPreview.Points.Add(point);
                AnnoLayer.Children.Add(_penPreview);
                break;

            case Tool.Line:
                _linePreview = new ShapeLine
                {
                    StartPoint = point,
                    EndPoint = point,
                    Stroke = new SolidColorBrush(Avalonia.Media.Color.Parse(_colorHex)),
                    StrokeThickness = _thickness,
                };
                AnnoLayer.Children.Add(_linePreview);
                break;

            case Tool.Rect:
                _rectPreview = new ShapeRect
                {
                    Stroke = new SolidColorBrush(Avalonia.Media.Color.Parse(_colorHex)),
                    StrokeThickness = _thickness,
                };
                Canvas.SetLeft(_rectPreview, point.X);
                Canvas.SetTop(_rectPreview, point.Y);
                AnnoLayer.Children.Add(_rectPreview);
                break;
        }
    }

    private void UpdateDrawing(Point point)
    {
        switch (_tool)
        {
            case Tool.Pen:
                if (_penPreview is not null)
                {
                    _penPreview.Points.Add(point);
                }

                _penPoints.Add(point);
                break;

            case Tool.Line:
                if (_linePreview is not null)
                {
                    _linePreview.EndPoint = point;
                }

                break;

            case Tool.Rect:
                if (_rectPreview is not null)
                {
                    Canvas.SetLeft(_rectPreview, Math.Min(_pressPoint.X, point.X));
                    Canvas.SetTop(_rectPreview, Math.Min(_pressPoint.Y, point.Y));
                    _rectPreview.Width = Math.Abs(point.X - _pressPoint.X);
                    _rectPreview.Height = Math.Abs(point.Y - _pressPoint.Y);
                }

                break;
        }
    }

    private void FinishDrawing()
    {
        _drawing = false;

        switch (_tool)
        {
            case Tool.Pen:
                if (_penPoints.Count >= 2)
                {
                    _annos.Add(new PenAnno
                    {
                        Points = _penPoints.ToList(),
                        ColorHex = _colorHex,
                        Width = _thickness,
                    });
                }

                if (_penPreview is not null)
                {
                    AnnoLayer.Children.Remove(_penPreview);
                }

                _penPreview = null;
                _penPoints.Clear();
                break;

            case Tool.Line:
                if (_linePreview is not null)
                {
                    var end = _linePreview.EndPoint;
                    if (Distance(_pressPoint, end) >= 2)
                    {
                        _annos.Add(new LineAnno
                        {
                            Start = _pressPoint,
                            End = end,
                            ColorHex = _colorHex,
                            Width = _thickness,
                        });
                    }

                    AnnoLayer.Children.Remove(_linePreview);
                }

                _linePreview = null;
                break;

            case Tool.Rect:
                if (_rectPreview is not null)
                {
                    var end = new Point(
                        Canvas.GetLeft(_rectPreview) + _rectPreview.Width,
                        Canvas.GetTop(_rectPreview) + _rectPreview.Height);
                    if (Math.Abs(end.X - _pressPoint.X) >= 2 || Math.Abs(end.Y - _pressPoint.Y) >= 2)
                    {
                        _annos.Add(new RectAnno
                        {
                            Start = _pressPoint,
                            End = end,
                            ColorHex = _colorHex,
                            Width = _thickness,
                        });
                    }

                    AnnoLayer.Children.Remove(_rectPreview);
                }

                _rectPreview = null;
                break;
        }

        RedrawAnnotations();
    }

    private void RedrawAnnotations()
    {
        AnnoLayer.Children.Clear();
        foreach (var anno in _annos)
        {
            AnnoLayer.Children.Add(anno.CreateVisual());
        }
    }

    private void ShowTextEditor(Point point)
    {
        _textPoint = point;
        Canvas.SetLeft(TextEditor, point.X);
        Canvas.SetTop(TextEditor, point.Y);
        TextEditor.Width = Math.Min(260, Math.Max(80, _selection.Right - point.X));
        TextEditor.Text = string.Empty;
        TextEditor.IsVisible = true;
        TextEditor.Focus();
    }

    private void TextEditor_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitText();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            TextEditor.IsVisible = false;
            e.Handled = true;
        }
    }

    private void CommitText()
    {
        if (!TextEditor.IsVisible)
        {
            return;
        }

        var text = TextEditor.Text?.Trim() ?? string.Empty;
        TextEditor.IsVisible = false;
        if (text.Length == 0)
        {
            return;
        }

        _annos.Add(new TextAnno
        {
            At = _textPoint,
            Text = text,
            ColorHex = _colorHex,
            Width = _thickness,
        });
        RedrawAnnotations();
    }

    private static double Distance(Point a, Point b) =>
        Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    // ---------------- 选区渲染 ----------------

    private void ApplySelection()
    {
        if (!HasSelection)
        {
            HideSelection();
            return;
        }

        SelectionBorder.IsVisible = true;
        SelectionBorder.Width = _selection.Width;
        SelectionBorder.Height = _selection.Height;
        Canvas.SetLeft(SelectionBorder, _selection.X);
        Canvas.SetTop(SelectionBorder, _selection.Y);

        BrightShot.IsVisible = true;
        BrightShot.Clip = new RectangleGeometry(_selection);

        PlaceHandle(HandleTL, _selection.X, _selection.Y);
        PlaceHandle(HandleTR, _selection.Right, _selection.Y);
        PlaceHandle(HandleBL, _selection.X, _selection.Bottom);
        PlaceHandle(HandleBR, _selection.Right, _selection.Bottom);

        Toolbar.IsVisible = true;
        HintBox.IsVisible = false;

    }

    private static void PlaceHandle(Border handle, double x, double y)
    {
        handle.IsVisible = true;
        Canvas.SetLeft(handle, x - HandleSize / 2);
        Canvas.SetTop(handle, y - HandleSize / 2);
    }

    private void HideSelection()
    {
        SelectionBorder.IsVisible = false;
        HandleTL.IsVisible = false;
        HandleTR.IsVisible = false;
        HandleBL.IsVisible = false;
        HandleBR.IsVisible = false;
        BrightShot.IsVisible = false;
        BrightShot.Clip = null;
        Toolbar.IsVisible = false;
        HintBox.IsVisible = true;
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Cancel();

    private void Cancel()
    {
        _result = null;
        Close();
    }

    private void Pin_Click(object? sender, RoutedEventArgs e)
    {
        if (!HasSelection || _busy)
        {
            return;
        }

        var crop = CropSelection(out var pixelRect, withAnnotations: true);
        if (crop is null)
        {
            return;
        }

        _result = new SnipResult(
            crop,
            new PixelPoint(Position.X + pixelRect.X, Position.Y + pixelRect.Y),
            null);
        Close();
    }

    /// <summary>工具条「长图」：把选区交给 PinManager 的滚动拼接条，遮罩立刻关掉。</summary>
    private void LongShot_Click(object? sender, RoutedEventArgs e)
    {
        if (!HasSelection || _busy)
        {
            return;
        }

        _ = CropSelection(out var pixelRect, withAnnotations: false);
        if (pixelRect.Width < 8 || pixelRect.Height < 8)
        {
            return;
        }

        _result = new SnipResult(
            null,
            default,
            new System.Drawing.Rectangle(
                Position.X + pixelRect.X,
                Position.Y + pixelRect.Y,
                pixelRect.Width,
                pixelRect.Height));
        Close();
    }

    /// <summary>
    /// 工具条「提取文字」：识别选区文字后留在遮罩上，按原位置把每行/每字标出来，
    /// 可以像微信截图那样在图上拖选文字、Ctrl+C 复制；Esc 退出选字模式。
    /// </summary>
    private async void Ocr_Click(object? sender, RoutedEventArgs e)
    {
        if (!HasSelection || _busy)
        {
            return;
        }

        var sx = _shot.PixelSize.Width / Math.Max(1.0, Bounds.Width);
        var sy = _shot.PixelSize.Height / Math.Max(1.0, Bounds.Height);
        var crop = CropSelection(out _, withAnnotations: false);
        if (crop is null)
        {
            return;
        }

        ExitOcrMode();
        _busy = true;
        HintText.Text = "正在识别文字…";
        HintBox.IsVisible = true;

        try
        {
            var document = await OcrService.RecognizeLayoutAsync(crop);
            _busy = false;
            if (document.Lines.Count == 0 || string.IsNullOrWhiteSpace(document.Text))
            {
                HintText.Text = "选区内没认到文字，换一块区域再试";
                HintBox.IsVisible = true;
                return;
            }

            HintBox.IsVisible = false;
            EnterOcrMode(document, sx, sy);
        }
        catch (Exception ex)
        {
            Log.Warn("[ocr] 提取文字失败：" + ex.Message);
            HintText.Text = "识别失败：" + ex.Message;
            HintBox.IsVisible = true;
            _busy = false;
        }
    }

    // ---------------- 提取文字：在图上按原位置拖选文字 ----------------

    /// <summary>回归用：当前是否处于「提取文字」选字模式。</summary>
    public bool OcrModeForTest => _ocrSelector is not null;

    /// <summary>回归用：加载一份 OCR 结果（坐标是选区图片像素）并进入选字模式。</summary>
    public OcrTextSelector? LoadOcrForTest(OcrDocument document)
    {
        if (!HasSelection || document.Lines.Count == 0)
        {
            return null;
        }

        var sx = _shot.PixelSize.Width / Math.Max(1.0, Bounds.Width);
        var sy = _shot.PixelSize.Height / Math.Max(1.0, Bounds.Height);
        EnterOcrMode(document, sx, sy);
        return _ocrSelector;
    }

    /// <summary>回归用：模拟在图上（根坐标 DIP）拖选一段，返回选中的文字。</summary>
    public string SelectOcrForTest(Point from, Point to)
    {
        var selector = _ocrSelector;
        if (selector is null)
        {
            return string.Empty;
        }

        var localFrom = new Point(from.X - _selection.X, from.Y - _selection.Y);
        var localTo = new Point(to.X - _selection.X, to.Y - _selection.Y);
        if (Math.Abs(from.X - to.X) <= OcrDragThreshold && Math.Abs(from.Y - to.Y) <= OcrDragThreshold)
        {
            // 没拖动 = 单击选整行，和鼠标松开时的行为一致
            selector.SelectLineAt(selector.HitTest((float)localFrom.X, (float)localFrom.Y));
        }
        else
        {
            selector.Begin((float)localFrom.X, (float)localFrom.Y);
            selector.MoveTo((float)localTo.X, (float)localTo.Y);
        }

        RenderOcrHighlight();
        UpdateOcrBar();
        return selector.SelectedText;
    }

    private void EnterOcrMode(OcrDocument document, double sx, double sy)
    {
        ExitOcrMode();

        var dip = document.Scale((float)sx, (float)sy);
        _ocrSelector = new OcrTextSelector(dip);
        if (_ocrSelector.Count == 0)
        {
            ExitOcrMode();
            return;
        }

        _ocrSelecting = false;
        _ocrDragged = false;
        _ocrPressHit = -1;
        OcrLayer.Width = Root.Bounds.Width;
        OcrLayer.Height = Root.Bounds.Height;
        OcrLayer.IsVisible = true;
        RenderOcrLayer();
        Cursor = IbeamCursor;
        UpdateOcrBar();
    }

    private void ExitOcrMode()
    {
        if (_ocrSelector is null)
        {
            return;
        }

        _ocrSelector = null;
        _ocrSelecting = false;
        _ocrDragged = false;
        _ocrHighlight = null;
        OcrLayer.Children.Clear();
        OcrLayer.IsVisible = false;
        OcrBar.IsVisible = false;
        Cursor = _tool == Tool.Text ? IbeamCursor : CrossCursor;
    }

    private Point RootPoint(float x, float y) => new(_selection.X + x, _selection.Y + y);

    private void RenderOcrLayer()
    {
        OcrLayer.Children.Clear();
        _ocrHighlight = null;

        var selector = _ocrSelector;
        if (selector is null)
        {
            return;
        }

        var lineFill = new SolidColorBrush(Avalonia.Media.Color.FromArgb(0x10, 0x3F, 0xA9, 0xF5));
        var lineStroke = new SolidColorBrush(Avalonia.Media.Color.FromArgb(0x88, 0x3F, 0xA9, 0xF5));
        foreach (var line in selector.Document.Lines)
        {
            var points = new List<Point>
            {
                RootPoint(line.Box.X1, line.Box.Y1),
                RootPoint(line.Box.X2, line.Box.Y2),
                RootPoint(line.Box.X3, line.Box.Y3),
                RootPoint(line.Box.X4, line.Box.Y4),
            };
            OcrLayer.Children.Add(new Polygon
            {
                Points = points,
                Fill = lineFill,
                Stroke = lineStroke,
                StrokeThickness = 1,
                IsHitTestVisible = false,
            });
        }

        _ocrHighlight = new ShapePath
        {
            Fill = new SolidColorBrush(Avalonia.Media.Color.FromArgb(0x66, 0x3F, 0xA9, 0xF5)),
            IsHitTestVisible = false,
        };
        OcrLayer.Children.Add(_ocrHighlight);
        RenderOcrHighlight();
    }

    private void RenderOcrHighlight()
    {
        var path = _ocrHighlight;
        var selector = _ocrSelector;
        if (path is null)
        {
            return;
        }

        if (selector is null || !selector.HasSelection)
        {
            path.Data = null;
            return;
        }

        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            for (var i = selector.Start; i <= selector.End; i++)
            {
                var b = selector[i].Box;
                ctx.BeginFigure(RootPoint(b.X1, b.Y1), true);
                ctx.LineTo(RootPoint(b.X2, b.Y2));
                ctx.LineTo(RootPoint(b.X3, b.Y3));
                ctx.LineTo(RootPoint(b.X4, b.Y4));
                ctx.EndFigure(true);
            }
        }

        path.Data = geometry;
    }

    private void UpdateOcrBar(string? message = null)
    {
        var selector = _ocrSelector;
        if (selector is null)
        {
            return;
        }

        var text = message;
        if (string.IsNullOrEmpty(text))
        {
            text = selector.HasSelection
                ? $"已选 {selector.SelectedLength} 字 · Ctrl+C 复制 · 单击选整行 · Esc 退出"
                : "拖选文字（可跨行）· 单击选整行 · Ctrl+C 复制全部 · Esc 退出";
        }

        OcrStatus.Text = text;
        OcrBar.IsVisible = true;
    }

    private void CopyOcrSelection()
    {
        var selector = _ocrSelector;
        if (selector is null)
        {
            return;
        }

        // 有选区就复制选中的；没选区时 Ctrl+C 复制全部（保留原来「一键全复制」的顺手）
        var text = selector.HasSelection ? selector.SelectedText : selector.Document.Text.Trim();
        if (string.IsNullOrEmpty(text))
        {
            UpdateOcrBar("没有可复制的文字");
            return;
        }

        var copied = TextClipboard.SetText(text);
        UpdateOcrBar(copied
            ? $"已复制 {text.Length} 字 · 可继续拖选 · Esc 退出"
            : "剪贴板被其它程序占用，按 Ctrl+C 重试");
    }

    /// <summary>按选区裁图；坐标用「PNG 像素 / 窗口 DIP」的实际比例换算，多屏缩放也准。</summary>
    private byte[]? CropSelection(out Rectangle pixelRect, bool withAnnotations)
    {
        pixelRect = Rectangle.Empty;
        if (!HasSelection)
        {
            return null;
        }

        var sx = _shot.PixelSize.Width / Math.Max(1.0, Bounds.Width);
        var sy = _shot.PixelSize.Height / Math.Max(1.0, Bounds.Height);

        var x = (int)Math.Round(_selection.X * sx);
        var y = (int)Math.Round(_selection.Y * sy);
        var w = Math.Max(1, (int)Math.Round(_selection.Width * sx));
        var h = Math.Max(1, (int)Math.Round(_selection.Height * sy));

        x = Math.Clamp(x, 0, Math.Max(0, _shot.PixelSize.Width - 1));
        y = Math.Clamp(y, 0, Math.Max(0, _shot.PixelSize.Height - 1));
        w = Math.Clamp(w, 1, _shot.PixelSize.Width - x);
        h = Math.Clamp(h, 1, _shot.PixelSize.Height - y);
        pixelRect = new Rectangle(x, y, w, h);

        try
        {
            using var stream = new MemoryStream(_png);
            using var bitmap = new Bitmap(stream);
            using var crop = bitmap.Clone(pixelRect, PixelFormat.Format32bppArgb);

            if (withAnnotations && _annos.Count > 0)
            {
                using var graphics = System.Drawing.Graphics.FromImage(crop);
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                graphics.SetClip(new System.Drawing.Rectangle(0, 0, crop.Width, crop.Height));
                foreach (var anno in _annos)
                {
                    anno.Draw(graphics, _selection, sx, sy);
                }
            }

            using var output = new MemoryStream();
            crop.Save(output, ImageFormat.Png);
            return output.ToArray();
        }
        catch (Exception ex)
        {
            Log.Warn("[pin] 裁剪失败：" + ex.Message);
            return null;
        }
    }

    private static System.Drawing.Color ToDrawingColor(string hex)
    {
        var value = hex.TrimStart('#');
        if (value.Length == 8)
        {
            var a = Convert.ToInt32(value.Substring(0, 2), 16);
            var r = Convert.ToInt32(value.Substring(2, 2), 16);
            var g = Convert.ToInt32(value.Substring(4, 2), 16);
            var b = Convert.ToInt32(value.Substring(6, 2), 16);
            return System.Drawing.Color.FromArgb(a, r, g, b);
        }

        if (value.Length == 6)
        {
            return System.Drawing.Color.FromArgb(
                Convert.ToInt32(value.Substring(0, 2), 16),
                Convert.ToInt32(value.Substring(2, 2), 16),
                Convert.ToInt32(value.Substring(4, 2), 16));
        }

        return System.Drawing.Color.Red;
    }
}