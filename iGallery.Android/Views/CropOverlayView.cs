using Android.Content;
using Android.Graphics;
using Android.Util;
using Android.Views;

namespace iGallery.Android.Views;

public sealed class CropOverlayView : View
{
    private readonly Paint _dimPaint;
    private readonly Paint _borderPaint;
    private readonly Paint _gridPaint;
    private readonly Paint _handlePaint;

    private RectF _bounds = new();
    private RectF _cropRect = new();
    private float _aspectRatio; // 0 = free
    private HandleMode _activeHandle = HandleMode.None;
    private float _lastX;
    private float _lastY;

    private const float TouchRadius = 56f;
    private const float MinCropSize = 96f;

    public CropOverlayView(Context context) : this(context, null) { }

    public CropOverlayView(Context context, IAttributeSet? attrs) : this(context, attrs, 0) { }

    public CropOverlayView(Context context, IAttributeSet? attrs, int defStyleAttr)
        : base(context, attrs, defStyleAttr)
    {
        _dimPaint = new Paint { Color = Color.Argb(150, 10, 13, 18) };
        _borderPaint = new Paint(PaintFlags.AntiAlias)
        {
            Color = Color.ParseColor("#7C9BFF"),
            StrokeWidth = 4f
        };
        _borderPaint.SetStyle(Paint.Style.Stroke);

        _gridPaint = new Paint(PaintFlags.AntiAlias)
        {
            Color = Color.Argb(120, 241, 245, 249),
            StrokeWidth = 1.5f
        };

        _handlePaint = new Paint(PaintFlags.AntiAlias)
        {
            Color = Color.ParseColor("#F1F5F9"),
            StrokeWidth = 10f,
            StrokeCap = Paint.Cap.Round
        };
    }

    public void SetImageBounds(RectF imageBounds)
    {
        _bounds = new RectF(imageBounds);
        ResetCropRect();
    }

    public void SetAspectRatio(float ratio)
    {
        _aspectRatio = ratio;
        ResetCropRect();
    }

    public void ResetCropRect()
    {
        if (_bounds.Width() <= 0 || _bounds.Height() <= 0)
            _bounds = new RectF(0, 0, Width, Height);

        if (_aspectRatio <= 0f)
        {
            _cropRect = new RectF(_bounds.Left, _bounds.Top, _bounds.Right, _bounds.Bottom);
        }
        else
        {
            var maxW = _bounds.Width();
            var maxH = _bounds.Height();
            float w = maxW;
            float h = w / _aspectRatio;
            if (h > maxH)
            {
                h = maxH;
                w = h * _aspectRatio;
            }
            var cx = _bounds.CenterX();
            var cy = _bounds.CenterY();
            _cropRect = new RectF(cx - w / 2f, cy - h / 2f, cx + w / 2f, cy + h / 2f);
        }

        Invalidate();
    }

    public RectF GetNormalizedCropRect()
    {
        if (_bounds.Width() <= 0 || _bounds.Height() <= 0)
            return new RectF(0, 0, 1, 1);

        var left = Math.Clamp((_cropRect.Left - _bounds.Left) / _bounds.Width(), 0f, 1f);
        var top = Math.Clamp((_cropRect.Top - _bounds.Top) / _bounds.Height(), 0f, 1f);
        var right = Math.Clamp((_cropRect.Right - _bounds.Left) / _bounds.Width(), left + 0.05f, 1f);
        var bottom = Math.Clamp((_cropRect.Bottom - _bounds.Top) / _bounds.Height(), top + 0.05f, 1f);
        return new RectF(left, top, right, bottom);
    }

    protected override void OnSizeChanged(int w, int h, int oldw, int oldh)
    {
        base.OnSizeChanged(w, h, oldw, oldh);
        if (_bounds.Width() <= 0 || _bounds.Height() <= 0)
        {
            _bounds = new RectF(0, 0, w, h);
            ResetCropRect();
        }
    }

    protected override void OnDraw(Canvas canvas)
    {
        base.OnDraw(canvas);
        if (_cropRect.Width() <= 0 || _cropRect.Height() <= 0)
            return;

        // Dim outside crop area
        canvas.DrawRect(0, 0, Width, _cropRect.Top, _dimPaint);
        canvas.DrawRect(0, _cropRect.Bottom, Width, Height, _dimPaint);
        canvas.DrawRect(0, _cropRect.Top, _cropRect.Left, _cropRect.Bottom, _dimPaint);
        canvas.DrawRect(_cropRect.Right, _cropRect.Top, Width, _cropRect.Bottom, _dimPaint);

        // Rule-of-thirds grid
        var thirdW = _cropRect.Width() / 3f;
        var thirdH = _cropRect.Height() / 3f;
        canvas.DrawLine(_cropRect.Left + thirdW, _cropRect.Top, _cropRect.Left + thirdW, _cropRect.Bottom, _gridPaint);
        canvas.DrawLine(_cropRect.Left + thirdW * 2, _cropRect.Top, _cropRect.Left + thirdW * 2, _cropRect.Bottom, _gridPaint);
        canvas.DrawLine(_cropRect.Left, _cropRect.Top + thirdH, _cropRect.Right, _cropRect.Top + thirdH, _gridPaint);
        canvas.DrawLine(_cropRect.Left, _cropRect.Top + thirdH * 2, _cropRect.Right, _cropRect.Top + thirdH * 2, _gridPaint);

        // Border
        canvas.DrawRect(_cropRect, _borderPaint);

        // Corner handles
        const float len = 36f;
        // Top-left
        canvas.DrawLine(_cropRect.Left, _cropRect.Top, _cropRect.Left + len, _cropRect.Top, _handlePaint);
        canvas.DrawLine(_cropRect.Left, _cropRect.Top, _cropRect.Left, _cropRect.Top + len, _handlePaint);
        // Top-right
        canvas.DrawLine(_cropRect.Right - len, _cropRect.Top, _cropRect.Right, _cropRect.Top, _handlePaint);
        canvas.DrawLine(_cropRect.Right, _cropRect.Top, _cropRect.Right, _cropRect.Top + len, _handlePaint);
        // Bottom-left
        canvas.DrawLine(_cropRect.Left, _cropRect.Bottom, _cropRect.Left + len, _cropRect.Bottom, _handlePaint);
        canvas.DrawLine(_cropRect.Left, _cropRect.Bottom - len, _cropRect.Left, _cropRect.Bottom, _handlePaint);
        // Bottom-right
        canvas.DrawLine(_cropRect.Right - len, _cropRect.Bottom, _cropRect.Right, _cropRect.Bottom, _handlePaint);
        canvas.DrawLine(_cropRect.Right, _cropRect.Bottom - len, _cropRect.Right, _cropRect.Bottom, _handlePaint);
    }

    public override bool OnTouchEvent(MotionEvent? e)
    {
        if (e is null || Visibility != ViewStates.Visible) return false;

        var x = e.GetX();
        var y = e.GetY();

        switch (e.ActionMasked)
        {
            case MotionEventActions.Down:
                _activeHandle = HitTest(x, y);
                _lastX = x;
                _lastY = y;
                return _activeHandle != HandleMode.None;

            case MotionEventActions.Move:
                if (_activeHandle == HandleMode.None) return false;
                var dx = x - _lastX;
                var dy = y - _lastY;
                ApplyDrag(dx, dy);
                _lastX = x;
                _lastY = y;
                Invalidate();
                return true;

            case MotionEventActions.Up:
            case MotionEventActions.Cancel:
                _activeHandle = HandleMode.None;
                return true;
        }

        return false;
    }

    private HandleMode HitTest(float x, float y)
    {
        if (Dist(x, y, _cropRect.Left, _cropRect.Top) < TouchRadius) return HandleMode.TopLeft;
        if (Dist(x, y, _cropRect.Right, _cropRect.Top) < TouchRadius) return HandleMode.TopRight;
        if (Dist(x, y, _cropRect.Left, _cropRect.Bottom) < TouchRadius) return HandleMode.BottomLeft;
        if (Dist(x, y, _cropRect.Right, _cropRect.Bottom) < TouchRadius) return HandleMode.BottomRight;
        if (_cropRect.Contains(x, y)) return HandleMode.Move;
        return HandleMode.None;
    }

    private void ApplyDrag(float dx, float dy)
    {
        if (_activeHandle == HandleMode.Move)
        {
            var newLeft = Math.Clamp(_cropRect.Left + dx, _bounds.Left, _bounds.Right - _cropRect.Width());
            var newTop = Math.Clamp(_cropRect.Top + dy, _bounds.Top, _bounds.Bottom - _cropRect.Height());
            _cropRect.OffsetTo(newLeft, newTop);
            return;
        }

        var next = new RectF(_cropRect);
        switch (_activeHandle)
        {
            case HandleMode.TopLeft:
                next.Left = Math.Clamp(next.Left + dx, _bounds.Left, next.Right - MinCropSize);
                next.Top = Math.Clamp(next.Top + dy, _bounds.Top, next.Bottom - MinCropSize);
                if (_aspectRatio > 0) next.Top = Math.Clamp(next.Bottom - next.Width() / _aspectRatio, _bounds.Top, next.Bottom - MinCropSize);
                break;
            case HandleMode.TopRight:
                next.Right = Math.Clamp(next.Right + dx, next.Left + MinCropSize, _bounds.Right);
                next.Top = Math.Clamp(next.Top + dy, _bounds.Top, next.Bottom - MinCropSize);
                if (_aspectRatio > 0) next.Top = Math.Clamp(next.Bottom - next.Width() / _aspectRatio, _bounds.Top, next.Bottom - MinCropSize);
                break;
            case HandleMode.BottomLeft:
                next.Left = Math.Clamp(next.Left + dx, _bounds.Left, next.Right - MinCropSize);
                next.Bottom = Math.Clamp(next.Bottom + dy, next.Top + MinCropSize, _bounds.Bottom);
                if (_aspectRatio > 0) next.Bottom = Math.Clamp(next.Top + next.Width() / _aspectRatio, next.Top + MinCropSize, _bounds.Bottom);
                break;
            case HandleMode.BottomRight:
                next.Right = Math.Clamp(next.Right + dx, next.Left + MinCropSize, _bounds.Right);
                next.Bottom = Math.Clamp(next.Bottom + dy, next.Top + MinCropSize, _bounds.Bottom);
                if (_aspectRatio > 0) next.Bottom = Math.Clamp(next.Top + next.Width() / _aspectRatio, next.Top + MinCropSize, _bounds.Bottom);
                break;
        }

        if (_aspectRatio > 0)
        {
            var expectedH = next.Width() / _aspectRatio;
            if (next.Top + expectedH > _bounds.Bottom || next.Bottom - expectedH < _bounds.Top)
                return;
        }

        _cropRect = next;
    }

    private static float Dist(float x1, float y1, float x2, float y2)
    {
        var dx = x1 - x2;
        var dy = y1 - y2;
        return (float)Math.Sqrt(dx * dx + dy * dy);
    }

    private enum HandleMode
    {
        None,
        TopLeft,
        TopRight,
        BottomLeft,
        BottomRight,
        Move
    }
}
