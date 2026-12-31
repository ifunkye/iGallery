using Android.Content;
using Android.Graphics;
using Android.Util;
using Android.Views;
using AndroidX.AppCompat.Widget;

namespace iGallery.Android.Views;

public sealed class ZoomableImageView : AppCompatImageView
{
    private readonly Matrix _matrix = new();
    private readonly float[] _matrixValues = new float[9];
    private readonly ScaleGestureDetector _scaleDetector;
    private readonly GestureDetector _gestureDetector;

    private float _minScale = 1f;
    private float _maxScale = 5f;
    private float _currentScale = 1f;
    private float _lastX;
    private float _lastY;
    private bool _isDragging;

    public Action? SingleTap { get; set; }

    public ZoomableImageView(Context context) : this(context, null) { }

    public ZoomableImageView(Context context, IAttributeSet? attrs) : this(context, attrs, 0) { }

    public ZoomableImageView(Context context, IAttributeSet? attrs, int defStyleAttr)
        : base(context, attrs, defStyleAttr)
    {
        SetScaleType(ScaleType.Matrix);
        _scaleDetector = new ScaleGestureDetector(context, new ScaleListener(this));
        _gestureDetector = new GestureDetector(context, new TapListener(this));
    }

    public override void SetImageBitmap(Bitmap? bm)
    {
        base.SetImageBitmap(bm);
        ResetZoom();
    }

    protected override void OnLayout(bool changed, int left, int top, int right, int bottom)
    {
        base.OnLayout(changed, left, top, right, bottom);
        if (changed)
            ResetZoom();
    }

    public void ResetZoom()
    {
        _currentScale = 1f;
        var drawable = Drawable;
        if (drawable is null || Width <= 0 || Height <= 0)
            return;

        float dWidth = drawable.IntrinsicWidth;
        float dHeight = drawable.IntrinsicHeight;
        if (dWidth <= 0 || dHeight <= 0)
            return;

        float scale = Math.Min(Width / dWidth, Height / dHeight);
        _minScale = scale;
        _maxScale = scale * 5f;

        float dx = (Width - dWidth * scale) / 2f;
        float dy = (Height - dHeight * scale) / 2f;

        _matrix.Reset();
        _matrix.PostScale(scale, scale);
        _matrix.PostTranslate(dx, dy);
        ImageMatrix = _matrix;
        Parent?.RequestDisallowInterceptTouchEvent(false);
    }

    public bool IsZoomed => _currentScale > 1.05f;

    public override bool OnTouchEvent(MotionEvent? e)
    {
        if (e is null) return false;

        _scaleDetector.OnTouchEvent(e);
        _gestureDetector.OnTouchEvent(e);

        switch (e.ActionMasked)
        {
            case MotionEventActions.Down:
                _lastX = e.GetX();
                _lastY = e.GetY();
                _isDragging = true;
                Parent?.RequestDisallowInterceptTouchEvent(IsZoomed);
                break;

            case MotionEventActions.Move:
                if (_isDragging && !_scaleDetector.IsInProgress && IsZoomed)
                {
                    var dx = e.GetX() - _lastX;
                    var dy = e.GetY() - _lastY;
                    _matrix.PostTranslate(dx, dy);
                    FixTranslation();
                    ImageMatrix = _matrix;
                    _lastX = e.GetX();
                    _lastY = e.GetY();
                    Parent?.RequestDisallowInterceptTouchEvent(true);
                }
                break;

            case MotionEventActions.Up:
            case MotionEventActions.Cancel:
                _isDragging = false;
                break;
        }

        return true;
    }

    private void FixTranslation()
    {
        var drawable = Drawable;
        if (drawable is null) return;

        _matrix.GetValues(_matrixValues);
        var transX = _matrixValues[Matrix.MtransX];
        var transY = _matrixValues[Matrix.MtransY];
        var scaleX = _matrixValues[Matrix.MscaleX];

        var contentW = drawable.IntrinsicWidth * scaleX;
        var contentH = drawable.IntrinsicHeight * scaleX;

        float dx = 0f;
        float dy = 0f;

        if (contentW <= Width)
            dx = (Width - contentW) / 2f - transX;
        else if (transX > 0)
            dx = -transX;
        else if (transX + contentW < Width)
            dx = Width - (transX + contentW);

        if (contentH <= Height)
            dy = (Height - contentH) / 2f - transY;
        else if (transY > 0)
            dy = -transY;
        else if (transY + contentH < Height)
            dy = Height - (transY + contentH);

        _matrix.PostTranslate(dx, dy);
    }

    private void ZoomTo(float factor, float focusX, float focusY)
    {
        var targetScale = Math.Clamp(_currentScale * factor, 1f, 5f);
        var actualFactor = targetScale / _currentScale;
        _currentScale = targetScale;

        _matrix.PostScale(actualFactor, actualFactor, focusX, focusY);
        FixTranslation();
        ImageMatrix = _matrix;
        Parent?.RequestDisallowInterceptTouchEvent(IsZoomed);
    }

    private sealed class ScaleListener : ScaleGestureDetector.SimpleOnScaleGestureListener
    {
        private readonly ZoomableImageView _view;
        public ScaleListener(ZoomableImageView view) => _view = view;

        public override bool OnScale(ScaleGestureDetector detector)
        {
            _view.ZoomTo(detector.ScaleFactor, detector.FocusX, detector.FocusY);
            return true;
        }
    }

    private sealed class TapListener : GestureDetector.SimpleOnGestureListener
    {
        private readonly ZoomableImageView _view;
        public TapListener(ZoomableImageView view) => _view = view;

        public override bool OnSingleTapConfirmed(MotionEvent e)
        {
            _view.SingleTap?.Invoke();
            return true;
        }

        public override bool OnDoubleTap(MotionEvent e)
        {
            if (_view.IsZoomed)
                _view.ResetZoom();
            else
                _view.ZoomTo(2.5f, e.GetX(), e.GetY());
            return true;
        }
    }
}
