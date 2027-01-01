using Android.Content;
using Android.Util;
using Android.Widget;

namespace iGallery.Android.Views;

/// <summary>
/// FrameLayout that measures its height equal to its width for crisp 1:1 gallery grid tiles.
/// </summary>
public sealed class SquareFrameLayout : FrameLayout
{
    public SquareFrameLayout(Context context) : base(context) { }

    public SquareFrameLayout(Context context, IAttributeSet? attrs) : base(context, attrs) { }

    public SquareFrameLayout(Context context, IAttributeSet? attrs, int defStyleAttr)
        : base(context, attrs, defStyleAttr) { }

    protected override void OnMeasure(int widthMeasureSpec, int heightMeasureSpec)
    {
        base.OnMeasure(widthMeasureSpec, widthMeasureSpec);
    }
}
