using Android.Animation;
using Android.Content;
using Android.Graphics;
using Android.Views;
using Android.Views.Animations;
using Android.Widget;

namespace HomeRms.Mobile.Android;

/// <summary>
/// Minimal pull-to-refresh container (no AndroidX dependency). Intercepts a mostly-vertical downward
/// drag only while the content cannot scroll up any further, shows an Obsidian &amp; Lime spinner that
/// follows the finger, and raises <see cref="Refresh"/> when released past the trigger distance.
/// </summary>
public sealed class PullRefreshLayout : FrameLayout
{
    private readonly SpinnerView _spinner;
    private readonly int _touchSlop;
    private readonly float _trigger;
    private readonly float _maxPull;
    private readonly float _restY;
    private readonly float _hiddenY;
    private float _startX, _startY, _offset;
    private bool _dragging, _refreshing;

    public PullRefreshLayout(Context context) : base(context)
    {
        var d = context.Resources!.DisplayMetrics!.Density;
        _touchSlop = ViewConfiguration.Get(context)!.ScaledTouchSlop;
        _trigger = 72 * d;
        _maxPull = 120 * d;
        _restY = 16 * d;
        _hiddenY = -48 * d;

        _spinner = new SpinnerView(context) { TranslationY = _hiddenY, Alpha = 0f, Elevation = 6 * d };
        AddView(_spinner, new LayoutParams((int)(40 * d), (int)(40 * d), GravityFlags.Top | GravityFlags.CenterHorizontal));
    }

    public event EventHandler? Refresh;

    /// <summary>Returns true while the content can still scroll towards the top.</summary>
    public Func<bool>? CanChildScrollUp { get; set; }

    public void SetContent(View content)
    {
        AddView(content, 0, new LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
    }

    public bool Refreshing
    {
        get => _refreshing;
        set
        {
            if (_refreshing == value) return;
            _refreshing = value;
            if (value)
            {
                _spinner.Alpha = 1f;
                _spinner.Animate()!.TranslationY(_restY).SetDuration(160).Start();
                _spinner.Spin(true);
            }
            else
            {
                Hide();
            }
        }
    }

    public override bool OnInterceptTouchEvent(MotionEvent? ev)
    {
        if (ev is null || !Enabled || _refreshing || (CanChildScrollUp?.Invoke() ?? false))
        {
            _dragging = false;
            return false;
        }

        switch (ev.ActionMasked)
        {
            case MotionEventActions.Down:
                _startX = ev.GetX();
                _startY = ev.GetY();
                _dragging = false;
                break;
            case MotionEventActions.Move:
                var dy = ev.GetY() - _startY;
                var dx = Math.Abs(ev.GetX() - _startX);
                if (!_dragging && dy > _touchSlop && dy > dx * 1.5f)
                {
                    _dragging = true;
                    _startY += _touchSlop;
                    _spinner.Animate()!.Cancel();
                    _spinner.Spin(false);
                }
                break;
            case MotionEventActions.Up:
            case MotionEventActions.Cancel:
                _dragging = false;
                break;
        }
        return _dragging;
    }

    public override bool OnTouchEvent(MotionEvent? ev)
    {
        if (ev is null || !_dragging) return base.OnTouchEvent(ev);
        switch (ev.ActionMasked)
        {
            case MotionEventActions.Move:
                var raw = Math.Max(0f, ev.GetY() - _startY);
                // Rubber-band: the further you pull, the less the spinner moves.
                _offset = _maxPull * (1f - (float)Math.Exp(-raw / _maxPull));
                var p = Math.Min(1f, _offset / _trigger);
                _spinner.TranslationY = _hiddenY + _offset;
                _spinner.Alpha = Math.Min(1f, p * 1.4f);
                _spinner.Progress = p;
                _spinner.Rotation = _offset * 1.2f;
                return true;
            case MotionEventActions.Up:
                _dragging = false;
                if (_offset >= _trigger)
                {
                    Refreshing = true;
                    Refresh?.Invoke(this, EventArgs.Empty);
                }
                else Hide();
                _offset = 0;
                return true;
            case MotionEventActions.Cancel:
                _dragging = false;
                _offset = 0;
                Hide();
                return true;
        }
        return true;
    }

    // WebView asks its parents not to intercept while it handles gestures; like SwipeRefreshLayout with a
    // non-nested-scrolling child, ignore that so pull-to-refresh still works at the top of the page.
    public override void RequestDisallowInterceptTouchEvent(bool disallowIntercept) { }

    private void Hide()
    {
        _spinner.Spin(false);
        _spinner.Animate()!.TranslationY(_hiddenY).Alpha(0f).SetDuration(180).Start();
    }

    private sealed class SpinnerView : View
    {
        private readonly Paint _bg = new(PaintFlags.AntiAlias) { Color = Color.ParseColor("#11172D") };
        private readonly Paint _border = new(PaintFlags.AntiAlias) { Color = Color.ParseColor("#2E3A5C") };
        private readonly Paint _arc = new(PaintFlags.AntiAlias) { Color = Color.ParseColor("#2DD4BF") };
        private readonly RectF _rect = new();
        private ObjectAnimator? _spin;
        private float _progress;

        public SpinnerView(Context context) : base(context)
        {
            var d = context.Resources!.DisplayMetrics!.Density;
            _border.SetStyle(Paint.Style.Stroke);
            _border.StrokeWidth = 1 * d;
            _arc.SetStyle(Paint.Style.Stroke);
            _arc.StrokeWidth = 2.5f * d;
            _arc.StrokeCap = Paint.Cap.Round;
            ImportantForAccessibility = ImportantForAccessibility.No;
        }

        public float Progress
        {
            get => _progress;
            set { _progress = value; Invalidate(); }
        }

        public void Spin(bool on)
        {
            _spin?.Cancel();
            _spin = null;
            if (!on) return;
            _progress = 0.75f;
            _spin = ObjectAnimator.OfFloat(this, "rotation", Rotation, Rotation + 360f)!;
            _spin.SetDuration(800);
            _spin.RepeatCount = ValueAnimator.Infinite;
            _spin.SetInterpolator(new LinearInterpolator());
            _spin.Start();
            Invalidate();
        }

        protected override void OnDraw(Canvas canvas)
        {
            var w = Width; var h = Height;
            var r = Math.Min(w, h) / 2f;
            canvas.DrawCircle(w / 2f, h / 2f, r - _border.StrokeWidth, _bg);
            canvas.DrawCircle(w / 2f, h / 2f, r - _border.StrokeWidth, _border);
            var inset = r * 0.45f;
            _rect.Set(inset, inset, w - inset, h - inset);
            canvas.DrawArc(_rect, -90f, Math.Max(12f, 300f * _progress), false, _arc);
        }
    }
}
