using Android.Animation;
using Android.Content;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Util;
using Android.Views;
using Android.Views.Animations;
using Android.Widget;
using AndroidX.AppCompat.Widget;

namespace iGallery.Android.Views;

public sealed class ZoomableImageView : AppCompatImageView
{
    private readonly Matrix _matrix = new();
    private readonly float[] _matrixValues = new float[9];
    private readonly ScaleGestureDetector _scaleDetector;
    private readonly GestureDetector _gestureDetector;
    private readonly OverScroller _scroller;
    private readonly float _dismissThresholdPx;

    private const float MinScale = 1f;
    private const float MaxScale = 5f;
    private const float DoubleTapScale = 2.5f;

    private float _currentScale = 1f;
    private float _lastX;
    private float _lastY;
    private int _activePointerId = MotionEvent.InvalidPointerId;
    private bool _isDragging;
    private bool _isVerticalDismissDragging;
    private float _dismissStartY;
    private ValueAnimator? _zoomAnimator;

    public Action? SingleTap { get; set; }
    public Action<float>? SwipeDismissProgress { get; set; }
    public Action<bool>? SwipeDismissFinished { get; set; }

    public ZoomableImageView(Context context) : this(context, null) { }

    public ZoomableImageView(Context context, IAttributeSet? attrs) : this(context, attrs, 0) { }

    public ZoomableImageView(Context context, IAttributeSet? attrs, int defStyleAttr)
        : base(context, attrs, defStyleAttr)
    {
        SetScaleType(ScaleType.Matrix);
        _scroller = new OverScroller(context);
        _dismissThresholdPx = 110f * (context.Resources?.DisplayMetrics?.Density ?? 2f);
        _scaleDetector = new ScaleGestureDetector(context, new ScaleListener(this));
        _gestureDetector = new GestureDetector(context, new GestureListener(this));
    }

    public bool IsZoomed => _currentScale > 1.02f;

    public override void SetImageBitmap(Bitmap? bm)
    {
        base.SetImageBitmap(bm);
        ResetZoom();
    }

    public void SetImageBitmapPreservingZoom(Bitmap? bm)
    {
        var wasZoomed = IsZoomed;
        var savedScale = _currentScale;
        base.SetImageBitmap(bm);
        if (!wasZoomed)
        {
            ResetZoom();
            return;
        }

        FitToScreen();
        if (bm is not null && Width > 0 && Height > 0)
        {
            var factor = Math.Clamp(savedScale, MinScale, MaxScale);
            _matrix.PostScale(factor, factor, Width / 2f, Height / 2f);
            _currentScale = factor;
            FixTranslation();
            ImageMatrix = _matrix;
        }
    }

    public override void SetImageDrawable(Drawable? drawable)
    {
        base.SetImageDrawable(drawable);
        if (drawable is null)
        {
            _zoomAnimator?.Cancel();
            _scroller.ForceFinished(true);
            _matrix.Reset();
            _currentScale = 1f;
            ImageMatrix = _matrix;
        }
    }

    public override void SetImageResource(int resId)
    {
        base.SetImageResource(resId);
        ResetZoom();
    }

    public override bool PerformClick()
    {
        SingleTap?.Invoke();
        return base.PerformClick();
    }

    protected override void OnSizeChanged(int w, int h, int oldw, int oldh)
    {
        base.OnSizeChanged(w, h, oldw, oldh);
        if (w > 0 && h > 0 && Drawable is not null && !IsZoomed)
            ResetZoom();
    }

    public void ResetZoom()
    {
        _zoomAnimator?.Cancel();
        _scroller.ForceFinished(true);
        _currentScale = 1f;
        FitToScreen();
    }

    private void FitToScreen()
    {
        var drawable = Drawable;
        if (drawable is null || Width == 0 || Height == 0)
        {
            _matrix.Reset();
            ImageMatrix = _matrix;
            return;
        }

        var dWidth = drawable.IntrinsicWidth;
        var dHeight = drawable.IntrinsicHeight;
        if (dWidth <= 0 || dHeight <= 0)
        {
            _matrix.Reset();
            ImageMatrix = _matrix;
            return;
        }

        var scaleX = (float)Width / dWidth;
        var scaleY = (float)Height / dHeight;
        var scale = Math.Min(scaleX, scaleY);

        var dx = (Width - dWidth * scale) * 0.5f;
        var dy = (Height - dHeight * scale) * 0.5f;

        _matrix.Reset();
        _matrix.PostScale(scale, scale);
        _matrix.PostTranslate(dx, dy);
        _currentScale = 1f;
        ImageMatrix = _matrix;
    }

    public override bool OnTouchEvent(MotionEvent? e)
    {
        if (e is null) return false;

        _scaleDetector.OnTouchEvent(e);
        _gestureDetector.OnTouchEvent(e);

        var action = e.ActionMasked;
        switch (action)
        {
            case MotionEventActions.Down:
                _zoomAnimator?.Cancel();
                _scroller.ForceFinished(true);
                _activePointerId = e.GetPointerId(0);
                _lastX = e.GetX(0);
                _lastY = e.GetY(0);
                _dismissStartY = _lastY;
                _isDragging = true;
                _isVerticalDismissDragging = false;
                if (IsZoomed)
                    Parent?.RequestDisallowInterceptTouchEvent(true);
                break;

            case MotionEventActions.PointerDown:
                // Lock ViewPager2 immediately on two-finger pinch even from 1x.
                Parent?.RequestDisallowInterceptTouchEvent(true);
                _isVerticalDismissDragging = false;
                break;

            case MotionEventActions.Move:
                var pointerIndex = e.FindPointerIndex(_activePointerId);
                if (pointerIndex < 0)
                {
                    _activePointerId = e.GetPointerId(0);
                    pointerIndex = 0;
                    _lastX = e.GetX(0);
                    _lastY = e.GetY(0);
                }

                if (!_scaleDetector.IsInProgress && _isDragging && e.PointerCount == 1)
                {
                    var x = e.GetX(pointerIndex);
                    var y = e.GetY(pointerIndex);
                    var dx = x - _lastX;
                    var dy = y - _lastY;

                    if (IsZoomed)
                    {
                        var canPanMoreHorizontally = CanPanHorizontally(dx);
                        Parent?.RequestDisallowInterceptTouchEvent(canPanMoreHorizontally);
                        _matrix.PostTranslate(dx, dy);
                        FixTranslation();
                        ImageMatrix = _matrix;
                    }
                    else if (SwipeDismissProgress is not null)
                    {
                        var totalDy = y - _dismissStartY;
                        if (!_isVerticalDismissDragging && totalDy > 24f && Math.Abs(totalDy) > Math.Abs(dx) * 1.4f)
                        {
                            _isVerticalDismissDragging = true;
                            Parent?.RequestDisallowInterceptTouchEvent(true);
                        }

                        if (_isVerticalDismissDragging)
                        {
                            var progress = Math.Clamp(Math.Abs(totalDy) / (_dismissThresholdPx * 2.5f), 0f, 1f);
                            SwipeDismissProgress.Invoke(totalDy);
                            _ = progress;
                        }
                    }

                    _lastX = x;
                    _lastY = y;
                }
                break;

            case MotionEventActions.PointerUp:
                var upIdx = e.ActionIndex;
                var upId = e.GetPointerId(upIdx);
                if (upId == _activePointerId)
                {
                    var newIdx = upIdx == 0 ? 1 : 0;
                    if (newIdx < e.PointerCount)
                    {
                        _activePointerId = e.GetPointerId(newIdx);
                        _lastX = e.GetX(newIdx);
                        _lastY = e.GetY(newIdx);
                    }
                }
                break;

            case MotionEventActions.Up:
            case MotionEventActions.Cancel:
                if (_isVerticalDismissDragging && SwipeDismissFinished is not null)
                {
                    var endIdx = e.FindPointerIndex(_activePointerId);
                    var endY = endIdx >= 0 ? e.GetY(endIdx) : _lastY;
                    var shouldDismiss = action == MotionEventActions.Up && (endY - _dismissStartY) > _dismissThresholdPx;
                    SwipeDismissFinished.Invoke(shouldDismiss);
                }
                _isDragging = false;
                _isVerticalDismissDragging = false;
                _activePointerId = MotionEvent.InvalidPointerId;
                Parent?.RequestDisallowInterceptTouchEvent(false);
                break;
        }

        return true;
    }

    private bool CanPanHorizontally(float dx)
    {
        var rect = GetCurrentImageRect();
        if (rect is null || rect.Width() <= Width + 1f)
            return false;

        const float epsilon = 2f;
        if (dx > 0 && rect.Left >= -epsilon)
            return false; // Already at left edge -> hand off swipe to ViewPager2.
        if (dx < 0 && rect.Right <= Width + epsilon)
            return false; // Already at right edge -> hand off swipe to ViewPager2.
        return true;
    }

    private RectF? GetCurrentImageRect()
    {
        var drawable = Drawable;
        if (drawable is null) return null;
        var rect = new RectF(0, 0, drawable.IntrinsicWidth, drawable.IntrinsicHeight);
        _matrix.MapRect(rect);
        return rect;
    }

    private void FixTranslation()
    {
        var rect = GetCurrentImageRect();
        if (rect is null) return;

        float deltaX = 0, deltaY = 0;

        if (rect.Width() <= Width)
            deltaX = (Width - rect.Width()) * 0.5f - rect.Left;
        else if (rect.Left > 0)
            deltaX = -rect.Left;
        else if (rect.Right < Width)
            deltaX = Width - rect.Right;

        if (rect.Height() <= Height)
            deltaY = (Height - rect.Height()) * 0.5f - rect.Top;
        else if (rect.Top > 0)
            deltaY = -rect.Top;
        else if (rect.Bottom < Height)
            deltaY = Height - rect.Bottom;

        _matrix.PostTranslate(deltaX, deltaY);
    }

    private void AnimateZoomTo(float targetScale, float focusX, float focusY)
    {
        _zoomAnimator?.Cancel();
        _scroller.ForceFinished(true);

        var startScale = _currentScale;
        var animator = ValueAnimator.OfFloat(0f, 1f);
        animator.SetDuration(220);
        animator.SetInterpolator(new DecelerateInterpolator());

        var prevScale = startScale;
        animator.Update += (_, _) =>
        {
            var t = animator.AnimatedFraction;
            var desired = startScale + (targetScale - startScale) * t;
            var factor = prevScale > 0f ? desired / prevScale : 1f;
            prevScale = desired;

            _currentScale = desired;
            if (targetScale <= MinScale + 0.01f && t >= 0.99f)
            {
                FitToScreen();
                return;
            }
            _matrix.PostScale(factor, factor, focusX, focusY);
            FixTranslation();
            ImageMatrix = _matrix;
        };

        _zoomAnimator = animator;
        animator.Start();
    }

    public override void ComputeScroll()
    {
        base.ComputeScroll();
        if (!_scroller.ComputeScrollOffset()) return;

        var rect = GetCurrentImageRect();
        if (rect is null) return;

        var dx = _scroller.CurrX - rect.Left;
        var dy = _scroller.CurrY - rect.Top;
        _matrix.PostTranslate(dx, dy);
        FixTranslation();
        ImageMatrix = _matrix;
        PostInvalidateOnAnimation();
    }

    private sealed class ScaleListener(ZoomableImageView owner) : ScaleGestureDetector.SimpleOnScaleGestureListener
    {
        public override bool OnScaleBegin(ScaleGestureDetector detector)
        {
            owner._zoomAnimator?.Cancel();
            owner._scroller.ForceFinished(true);
            owner.Parent?.RequestDisallowInterceptTouchEvent(true);
            return true;
        }

        public override bool OnScale(ScaleGestureDetector detector)
        {
            var scaleFactor = detector.ScaleFactor;
            var newScale = Math.Clamp(owner._currentScale * scaleFactor, MinScale, MaxScale);
            scaleFactor = owner._currentScale > 0f ? newScale / owner._currentScale : 1f;
            owner._currentScale = newScale;

            owner._matrix.PostScale(scaleFactor, scaleFactor, detector.FocusX, detector.FocusY);
            owner.FixTranslation();
            owner.ImageMatrix = owner._matrix;
            return true;
        }
    }

    private sealed class GestureListener(ZoomableImageView owner) : GestureDetector.SimpleOnGestureListener
    {
        public override bool OnSingleTapConfirmed(MotionEvent e)
        {
            owner.PerformClick();
            return true;
        }

        public override bool OnDoubleTap(MotionEvent e)
        {
            if (owner.IsZoomed)
                owner.AnimateZoomTo(MinScale, owner.Width / 2f, owner.Height / 2f);
            else
                owner.AnimateZoomTo(DoubleTapScale, e.GetX(), e.GetY());
            return true;
        }

        public override bool OnFling(MotionEvent? e1, MotionEvent e2, float velocityX, float velocityY)
        {
            if (!owner.IsZoomed) return false;
            var rect = owner.GetCurrentImageRect();
            if (rect is null) return false;

            var minX = rect.Width() > owner.Width ? (int)(owner.Width - rect.Width()) : (int)rect.Left;
            var maxX = rect.Width() > owner.Width ? 0 : (int)rect.Left;
            var minY = rect.Height() > owner.Height ? (int)(owner.Height - rect.Height()) : (int)rect.Top;
            var maxY = rect.Height() > owner.Height ? 0 : (int)rect.Top;

            owner._scroller.Fling(
                (int)rect.Left,
                (int)rect.Top,
                (int)velocityX,
                (int)velocityY,
                minX, maxX,
                minY, maxY);
            owner.PostInvalidateOnAnimation();
            return true;
        }
    }
}
