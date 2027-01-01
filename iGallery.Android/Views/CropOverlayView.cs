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

    private readonly float _touchRadiusPx;
    private readonly float _minCropSizePx;
    private readonly float _handleLengthPx;

    private RectF _bounds = new();
    private RectF _cropRect = new();
    private RectF? _pendingRelativeCrop;
    private float _aspectRatio; // 0 = free
    private HandleMode _activeHandle = HandleMode.None;
    private int _activePointerId = MotionEvent.InvalidPointerId;
    private float _lastX;
    private float _lastY;

    public Action? CropChanged { get; set; }

    public CropOverlayView(Context context) : this(context, null) { }

    public CropOverlayView(Context context, IAttributeSet? attrs) : this(context, attrs, 0) { }

    public CropOverlayView(Context context, IAttributeSet? attrs, int defStyleAttr)
        : base(context, attrs, defStyleAttr)
    {
        var density = context.Resources?.DisplayMetrics?.Density ?? 2f;
        _touchRadiusPx = 28f * density;
        _minCropSizePx = 56f * density;
        _handleLengthPx = 20f * density;

        _dimPaint = new Paint { Color = Color.Argb(165, 0, 0, 0) };
        _dimPaint.SetStyle(Paint.Style.Fill);

        _borderPaint = new Paint(PaintFlags.AntiAlias)
        {
            Color = Color.White,
            StrokeWidth = Math.Max(2f, 1.5f * density)
        };
        _borderPaint.SetStyle(Paint.Style.Stroke);

        _gridPaint = new Paint(PaintFlags.AntiAlias)
        {
            Color = Color.Argb(130, 255, 255, 255),
            StrokeWidth = Math.Max(1f, 0.75f * density)
        };
        _gridPaint.SetStyle(Paint.Style.Stroke);

        _handlePaint = new Paint(PaintFlags.AntiAlias)
        {
            Color = Color.ParseColor("#7C9BFF"),
            StrokeWidth = Math.Max(5f, 3.5f * density),
            StrokeCap = Paint.Cap.Round
        };
        _handlePaint.SetStyle(Paint.Style.Stroke);
    }

    public void SetImageBounds(RectF bounds)
    {
        var prevValid = _bounds.Width() > 1f && _bounds.Height() > 1f && _cropRect.Width() > 1f;
        if (prevValid && _pendingRelativeCrop is null)
        {
            _pendingRelativeCrop = GetNormalizedCropRect();
        }

        _bounds = new RectF(bounds);
        if (_pendingRelativeCrop is not null)
        {
            var r = _pendingRelativeCrop;
            _cropRect = new RectF(
                _bounds.Left + r.Left * _bounds.Width(),
                _bounds.Top + r.Top * _bounds.Height(),
                _bounds.Left + r.Right * _bounds.Width(),
                _bounds.Top + r.Bottom * _bounds.Height());
            _pendingRelativeCrop = null;
            ClampRectIntoBounds(_cropRect);
            Invalidate();
        }
        else
        {
            ResetCropRect();
        }
    }

    public void SetAspectRatio(float ratio)
    {
        _aspectRatio = Math.Max(0f, ratio);
        if (_bounds.Width() <= 0 || _bounds.Height() <= 0)
            return;

        if (_aspectRatio <= 0f)
        {
            Invalidate();
            return;
        }

        var cx = _cropRect.Width() > 1f ? _cropRect.CenterX() : _bounds.CenterX();
        var cy = _cropRect.Height() > 1f ? _cropRect.CenterY() : _bounds.CenterY();

        var maxW = _bounds.Width();
        var maxH = _bounds.Height();
        var targetW = maxW;
        var targetH = targetW / _aspectRatio;
        if (targetH > maxH)
        {
            targetH = maxH;
            targetW = targetH * _aspectRatio;
        }

        var left = Math.Clamp(cx - targetW / 2f, _bounds.Left, _bounds.Right - targetW);
        var top = Math.Clamp(cy - targetH / 2f, _bounds.Top, _bounds.Bottom - targetH);
        _cropRect = new RectF(left, top, left + targetW, top + targetH);
        Invalidate();
    }

    public void ResetCropRect()
    {
        if (_bounds.Width() <= 0 || _bounds.Height() <= 0)
        {
            _cropRect = new RectF();
            Invalidate();
            return;
        }

        _pendingRelativeCrop = null;
        if (_aspectRatio > 0f)
        {
            _cropRect = new RectF(_bounds);
            SetAspectRatio(_aspectRatio);
            return;
        }

        _cropRect = new RectF(_bounds);
        Invalidate();
    }

    /// <summary>Returns normalized [0..1] crop rect relative to the image bounds (crash-safe).</summary>
    public RectF GetNormalizedCropRect()
    {
        if (_bounds.Width() <= 0 || _bounds.Height() <= 0 || _cropRect.Width() <= 0 || _cropRect.Height() <= 0)
            return new RectF(0f, 0f, 1f, 1f);

        var left = Math.Clamp((_cropRect.Left - _bounds.Left) / _bounds.Width(), 0f, 0.95f);
        var top = Math.Clamp((_cropRect.Top - _bounds.Top) / _bounds.Height(), 0f, 0.95f);
        var right = Math.Clamp((_cropRect.Right - _bounds.Left) / _bounds.Width(), left + 0.05f, 1f);
        var bottom = Math.Clamp((_cropRect.Bottom - _bounds.Top) / _bounds.Height(), top + 0.05f, 1f);
        return new RectF(left, top, right, bottom);
    }

    public bool IsFullCrop()
    {
        var r = GetNormalizedCropRect();
        return r.Left <= 0.01f && r.Top <= 0.01f && r.Right >= 0.99f && r.Bottom >= 0.99f;
    }

    protected override void OnDraw(Canvas canvas)
    {
        base.OnDraw(canvas);
        if (_cropRect.Width() <= 0 || _cropRect.Height() <= 0)
            return;

        // Dim exterior around crop box.
        canvas.DrawRect(0, 0, Width, _cropRect.Top, _dimPaint);
        canvas.DrawRect(0, _cropRect.Bottom, Width, Height, _dimPaint);
        canvas.DrawRect(0, _cropRect.Top, _cropRect.Left, _cropRect.Bottom, _dimPaint);
        canvas.DrawRect(_cropRect.Right, _cropRect.Top, Width, _cropRect.Bottom, _dimPaint);

        // Rule-of-thirds grid.
        var thirdW = _cropRect.Width() / 3f;
        var thirdH = _cropRect.Height() / 3f;
        canvas.DrawLine(_cropRect.Left + thirdW, _cropRect.Top, _cropRect.Left + thirdW, _cropRect.Bottom, _gridPaint);
        canvas.DrawLine(_cropRect.Left + 2 * thirdW, _cropRect.Top, _cropRect.Left + 2 * thirdW, _cropRect.Bottom, _gridPaint);
        canvas.DrawLine(_cropRect.Left, _cropRect.Top + thirdH, _cropRect.Right, _cropRect.Top + thirdH, _gridPaint);
        canvas.DrawLine(_cropRect.Left, _cropRect.Top + 2 * thirdH, _cropRect.Right, _cropRect.Top + 2 * thirdH, _gridPaint);

        canvas.DrawRect(_cropRect, _borderPaint);

        // 4 L-shaped corner handles.
        var len = Math.Min(_handleLengthPx, Math.Min(_cropRect.Width(), _cropRect.Height()) * 0.35f);
        canvas.DrawLine(_cropRect.Left, _cropRect.Top, _cropRect.Left + len, _cropRect.Top, _handlePaint);
        canvas.DrawLine(_cropRect.Left, _cropRect.Top, _cropRect.Left, _cropRect.Top + len, _handlePaint);
        canvas.DrawLine(_cropRect.Right - len, _cropRect.Top, _cropRect.Right, _cropRect.Top, _handlePaint);
        canvas.DrawLine(_cropRect.Right, _cropRect.Top, _cropRect.Right, _cropRect.Top + len, _handlePaint);
        canvas.DrawLine(_cropRect.Left, _cropRect.Bottom, _cropRect.Left + len, _cropRect.Bottom, _handlePaint);
        canvas.DrawLine(_cropRect.Left, _cropRect.Bottom - len, _cropRect.Left, _cropRect.Bottom, _handlePaint);
        canvas.DrawLine(_cropRect.Right - len, _cropRect.Bottom, _cropRect.Right, _cropRect.Bottom, _handlePaint);
        canvas.DrawLine(_cropRect.Right, _cropRect.Bottom - len, _cropRect.Right, _cropRect.Bottom, _handlePaint);

        // 4 mid-edge handles (subtle ticks).
        var edgeLen = len * 0.7f;
        var midX = _cropRect.CenterX();
        var midY = _cropRect.CenterY();
        canvas.DrawLine(midX - edgeLen / 2f, _cropRect.Top, midX + edgeLen / 2f, _cropRect.Top, _handlePaint);
        canvas.DrawLine(midX - edgeLen / 2f, _cropRect.Bottom, midX + edgeLen / 2f, _cropRect.Bottom, _handlePaint);
        canvas.DrawLine(_cropRect.Left, midY - edgeLen / 2f, _cropRect.Left, midY + edgeLen / 2f, _handlePaint);
        canvas.DrawLine(_cropRect.Right, midY - edgeLen / 2f, _cropRect.Right, midY + edgeLen / 2f, _handlePaint);
    }

    public override bool OnTouchEvent(MotionEvent? e)
    {
        if (e is null || _cropRect.Width() <= 0 || _cropRect.Height() <= 0)
            return false;

        switch (e.ActionMasked)
        {
            case MotionEventActions.Down:
                _activePointerId = e.GetPointerId(0);
                _lastX = e.GetX(0);
                _lastY = e.GetY(0);
                _activeHandle = HitTestHandle(_lastX, _lastY);
                if (_activeHandle != HandleMode.None)
                    Parent?.RequestDisallowInterceptTouchEvent(true);
                return _activeHandle != HandleMode.None;

            case MotionEventActions.Move:
                if (_activeHandle == HandleMode.None) return false;
                var idx = e.FindPointerIndex(_activePointerId);
                if (idx < 0) return false;
                var x = e.GetX(idx);
                var y = e.GetY(idx);
                var dx = x - _lastX;
                var dy = y - _lastY;
                _lastX = x;
                _lastY = y;
                ApplyDrag(dx, dy);
                Invalidate();
                CropChanged?.Invoke();
                return true;

            case MotionEventActions.PointerUp:
                var upIdx = e.ActionIndex;
                if (e.GetPointerId(upIdx) == _activePointerId)
                {
                    var nextIdx = upIdx == 0 ? 1 : 0;
                    if (nextIdx < e.PointerCount)
                    {
                        _activePointerId = e.GetPointerId(nextIdx);
                        _lastX = e.GetX(nextIdx);
                        _lastY = e.GetY(nextIdx);
                    }
                }
                return true;

            case MotionEventActions.Up:
            case MotionEventActions.Cancel:
                _activeHandle = HandleMode.None;
                _activePointerId = MotionEvent.InvalidPointerId;
                Parent?.RequestDisallowInterceptTouchEvent(false);
                return true;
        }

        return base.OnTouchEvent(e);
    }

    private HandleMode HitTestHandle(float x, float y)
    {
        if (Near(x, y, _cropRect.Left, _cropRect.Top)) return HandleMode.TopLeft;
        if (Near(x, y, _cropRect.Right, _cropRect.Top)) return HandleMode.TopRight;
        if (Near(x, y, _cropRect.Left, _cropRect.Bottom)) return HandleMode.BottomLeft;
        if (Near(x, y, _cropRect.Right, _cropRect.Bottom)) return HandleMode.BottomRight;

        if (_aspectRatio <= 0f)
        {
            if (Math.Abs(y - _cropRect.Top) <= _touchRadiusPx && x > _cropRect.Left && x < _cropRect.Right) return HandleMode.Top;
            if (Math.Abs(y - _cropRect.Bottom) <= _touchRadiusPx && x > _cropRect.Left && x < _cropRect.Right) return HandleMode.Bottom;
            if (Math.Abs(x - _cropRect.Left) <= _touchRadiusPx && y > _cropRect.Top && y < _cropRect.Bottom) return HandleMode.Left;
            if (Math.Abs(x - _cropRect.Right) <= _touchRadiusPx && y > _cropRect.Top && y < _cropRect.Bottom) return HandleMode.Right;
        }

        if (_cropRect.Contains(x, y)) return HandleMode.Move;
        return HandleMode.None;
    }

    private bool Near(float x, float y, float tx, float ty) =>
        Math.Abs(x - tx) <= _touchRadiusPx && Math.Abs(y - ty) <= _touchRadiusPx;

    private void ApplyDrag(float dx, float dy)
    {
        var minSize = Math.Min(_minCropSizePx, Math.Min(_bounds.Width(), _bounds.Height()) * 0.5f);
        if (minSize < 8f) minSize = 8f;

        if (_activeHandle == HandleMode.Move)
        {
            var clampedDx = Math.Clamp(dx, _bounds.Left - _cropRect.Left, _bounds.Right - _cropRect.Right);
            var clampedDy = Math.Clamp(dy, _bounds.Top - _cropRect.Top, _bounds.Bottom - _cropRect.Bottom);
            _cropRect.Offset(clampedDx, clampedDy);
            return;
        }

        var next = new RectF(_cropRect);

        if (_aspectRatio > 0f)
        {
            var anchorX = _activeHandle is HandleMode.TopLeft or HandleMode.BottomLeft ? next.Right : next.Left;
            var anchorY = _activeHandle is HandleMode.TopLeft or HandleMode.TopRight ? next.Bottom : next.Top;

            var deltaW = _activeHandle is HandleMode.TopLeft or HandleMode.BottomLeft ? -dx : dx;
            var deltaH = _activeHandle is HandleMode.TopLeft or HandleMode.TopRight ? -dy : dy;
            var rawW = Math.Abs(deltaW) >= Math.Abs(deltaH * _aspectRatio)
                ? next.Width() + deltaW
                : (next.Height() + deltaH) * _aspectRatio;

            var maxAllowedW = _activeHandle is HandleMode.TopLeft or HandleMode.BottomLeft
                ? anchorX - _bounds.Left
                : _bounds.Right - anchorX;
            var maxAllowedH = _activeHandle is HandleMode.TopLeft or HandleMode.TopRight
                ? anchorY - _bounds.Top
                : _bounds.Bottom - anchorY;

            var maxW = Math.Min(maxAllowedW, maxAllowedH * _aspectRatio);
            var minW = Math.Max(minSize, minSize * _aspectRatio);
            if (minW > maxW) minW = maxW;
            var w = Math.Clamp(rawW, minW, maxW);
            var h = w / _aspectRatio;

            if (_activeHandle is HandleMode.TopLeft or HandleMode.BottomLeft)
                next.Left = anchorX - w;
            else
                next.Right = anchorX + w;

            if (_activeHandle is HandleMode.TopLeft or HandleMode.TopRight)
                next.Top = anchorY - h;
            else
                next.Bottom = anchorY + h;

            _cropRect = next;
            return;
        }

        switch (_activeHandle)
        {
            case HandleMode.TopLeft:
                next.Left = Math.Clamp(next.Left + dx, _bounds.Left, Math.Max(_bounds.Left, next.Right - minSize));
                next.Top = Math.Clamp(next.Top + dy, _bounds.Top, Math.Max(_bounds.Top, next.Bottom - minSize));
                break;
            case HandleMode.TopRight:
                next.Right = Math.Clamp(next.Right + dx, Math.Min(_bounds.Right, next.Left + minSize), _bounds.Right);
                next.Top = Math.Clamp(next.Top + dy, _bounds.Top, Math.Max(_bounds.Top, next.Bottom - minSize));
                break;
            case HandleMode.BottomLeft:
                next.Left = Math.Clamp(next.Left + dx, _bounds.Left, Math.Max(_bounds.Left, next.Right - minSize));
                next.Bottom = Math.Clamp(next.Bottom + dy, Math.Min(_bounds.Bottom, next.Top + minSize), _bounds.Bottom);
                break;
            case HandleMode.BottomRight:
                next.Right = Math.Clamp(next.Right + dx, Math.Min(_bounds.Right, next.Left + minSize), _bounds.Right);
                next.Bottom = Math.Clamp(next.Bottom + dy, Math.Min(_bounds.Bottom, next.Top + minSize), _bounds.Bottom);
                break;
            case HandleMode.Top:
                next.Top = Math.Clamp(next.Top + dy, _bounds.Top, Math.Max(_bounds.Top, next.Bottom - minSize));
                break;
            case HandleMode.Bottom:
                next.Bottom = Math.Clamp(next.Bottom + dy, Math.Min(_bounds.Bottom, next.Top + minSize), _bounds.Bottom);
                break;
            case HandleMode.Left:
                next.Left = Math.Clamp(next.Left + dx, _bounds.Left, Math.Max(_bounds.Left, next.Right - minSize));
                break;
            case HandleMode.Right:
                next.Right = Math.Clamp(next.Right + dx, Math.Min(_bounds.Right, next.Left + minSize), _bounds.Right);
                break;
        }

        _cropRect = next;
    }

    private void ClampRectIntoBounds(RectF rect)
    {
        if (rect.Left < _bounds.Left) rect.Left = _bounds.Left;
        if (rect.Top < _bounds.Top) rect.Top = _bounds.Top;
        if (rect.Right > _bounds.Right) rect.Right = _bounds.Right;
        if (rect.Bottom > _bounds.Bottom) rect.Bottom = _bounds.Bottom;
    }

    private enum HandleMode
    {
        None,
        TopLeft,
        TopRight,
        BottomLeft,
        BottomRight,
        Top,
        Bottom,
        Left,
        Right,
        Move
    }
}
