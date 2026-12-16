using System;
using System.Diagnostics;
using System.Numerics;
using Journal.Services;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Journal.Controls
{
    /// <summary>
    /// 极简隐匿式右侧阅读进度丝线：
    /// 仅当文本超出一屏时激活，静止阅读自动淡出保持纸面纯粹，滚动或悬停右侧边缘时温和浮现并支持点击/拖拽定位。
    /// </summary>
    public sealed class MinimalScrollRail : Grid
    {
        private const double RailVerticalMargin = 12.0;
        private const double ThumbBaseWidth = 2.0;
        private const double ThumbMinHeight = 28.0;
        private const int AutoHideDelayMs = 1300;

        private readonly Border _track;
        private readonly Border _thumb;
        private readonly Visual _trackVisual;
        private readonly Visual _thumbVisual;
        private readonly Compositor _compositor;
        private readonly DispatcherTimer _hideTimer;

        private static readonly long s_autoHideDelayTicks = (long)(AutoHideDelayMs * (Stopwatch.Frequency / 1000.0));
        private static readonly long s_minRescheduleTicks = (long)(16.0 * (Stopwatch.Frequency / 1000.0));

        private double _currentThumbY;
        private double _currentThumbHeight = 40.0;
        private double _scrollableHeight;
        private double _viewportHeight;
        private double _verticalOffset;
        private double _lastRepositionHeight = -1;
        private long _hideDeadlineTicks;
        private bool _isHovered;
        private bool _isDragging;
        private double _dragGrabOffset;
        private float _targetThumbOpacity;
        private float _targetTrackOpacity;
        private bool _targetExpanded;

        /// <summary>
        /// 请求跳转到目标滚动比例 [0, 1]；第二个参数指示是否需要立即紧跟（拖拽中为 true，点击轨道为 false）
        /// </summary>
        public event Action<double, bool>? SeekRequested;

        public MinimalScrollRail()
        {
            Width = 14;
            HorizontalAlignment = HorizontalAlignment.Right;
            VerticalAlignment = VerticalAlignment.Stretch;
            Background = new SolidColorBrush(Colors.Transparent);
            IsHitTestVisible = false;
            ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.Arrow);

            _track = new Border
            {
                Width = ThumbBaseWidth,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, RailVerticalMargin, 4, RailVerticalMargin),
                CornerRadius = new CornerRadius(1),
                Background = new SolidColorBrush(Color.FromArgb(255, 128, 128, 128)),
                IsHitTestVisible = false
            };

            _thumb = new Border
            {
                Width = ThumbBaseWidth,
                Height = _currentThumbHeight,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, RailVerticalMargin, 4, RailVerticalMargin),
                CornerRadius = new CornerRadius(1),
                Background = AmbianceThemeEngine.AccentBrush ?? new SolidColorBrush(Color.FromArgb(255, 30, 142, 106)),
                IsHitTestVisible = false
            };

            Children.Add(_track);
            Children.Add(_thumb);

            ElementCompositionPreview.SetIsTranslationEnabled(_thumb, true);
            _trackVisual = ElementCompositionPreview.GetElementVisual(_track);
            _thumbVisual = ElementCompositionPreview.GetElementVisual(_thumb);
            _compositor = _thumbVisual.Compositor;

            _trackVisual.Opacity = 0f;
            _thumbVisual.Opacity = 0f;
            _thumbVisual.CenterPoint = new Vector3((float)(ThumbBaseWidth * 0.5), 0f, 0f);

            _hideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(AutoHideDelayMs) };
            _hideTimer.Tick += (_, _) =>
            {
                long remainingTicks = _hideDeadlineTicks - Stopwatch.GetTimestamp();
                if (remainingTicks > s_minRescheduleTicks)
                {
                    double remainingMs = Math.Clamp(remainingTicks * 1000.0 / Stopwatch.Frequency, 24.0, AutoHideDelayMs);
                    _hideTimer.Interval = TimeSpan.FromMilliseconds(remainingMs);
                    return;
                }

                _hideTimer.Stop();
                if (!_isHovered && !_isDragging)
                {
                    AnimateAppearance(thumbOpacity: 0f, trackOpacity: 0f, expanded: false);
                }
            };

            PointerEntered += OnRailPointerEntered;
            PointerExited += OnRailPointerExited;
            PointerPressed += OnRailPointerPressed;
            PointerMoved += OnRailPointerMoved;
            PointerReleased += OnRailPointerReleased;
            PointerCanceled += OnRailPointerReleased;
            PointerCaptureLost += OnRailPointerReleased;
            SizeChanged += (_, _) => RepositionThumb();
            Unloaded += (_, _) =>
            {
                _hideTimer.Stop();
                _isHovered = false;
                _isDragging = false;
                _targetThumbOpacity = 0f;
                _targetTrackOpacity = 0f;
                _targetExpanded = false;
                _trackVisual.Opacity = 0f;
                _thumbVisual.Opacity = 0f;
                _thumbVisual.Scale = Vector3.One;
            };
        }

        public void UpdateMetrics(double viewportHeight, double verticalOffset, double scrollableHeight)
        {
            if (Math.Abs(_viewportHeight - viewportHeight) < 0.02 &&
                Math.Abs(_verticalOffset - verticalOffset) < 0.02 &&
                Math.Abs(_scrollableHeight - scrollableHeight) < 0.02 &&
                Math.Abs(_lastRepositionHeight - ActualHeight) < 0.25)
            {
                return;
            }

            _viewportHeight = viewportHeight;
            _verticalOffset = verticalOffset;
            _scrollableHeight = scrollableHeight;

            if (scrollableHeight <= 1.0 || viewportHeight <= 1.0)
            {
                _hideTimer.Stop();
                IsHitTestVisible = false;
                _isHovered = false;
                _isDragging = false;
                AnimateAppearance(thumbOpacity: 0f, trackOpacity: 0f, expanded: false);
                return;
            }

            IsHitTestVisible = true;
            RepositionThumb();
        }

        private void ScheduleAutoHide()
        {
            _hideDeadlineTicks = Stopwatch.GetTimestamp() + s_autoHideDelayTicks;
            if (!_hideTimer.IsEnabled)
            {
                _hideTimer.Interval = TimeSpan.FromMilliseconds(AutoHideDelayMs);
                _hideTimer.Start();
            }
        }

        public void NotifyScrollActivity()
        {
            if (_scrollableHeight <= 1.0) return;

            if (_isDragging || _isHovered)
            {
                AnimateAppearance(thumbOpacity: 0.88f, trackOpacity: 0.16f, expanded: true);
                _hideTimer.Stop();
            }
            else
            {
                AnimateAppearance(thumbOpacity: 0.55f, trackOpacity: 0.0f, expanded: false);
                ScheduleAutoHide();
            }
        }

        private void RepositionThumb()
        {
            if (_scrollableHeight <= 1.0 || _viewportHeight <= 1.0 || ActualHeight <= RailVerticalMargin * 2 + 12)
                return;

            _lastRepositionHeight = ActualHeight;

            double trackHeight = Math.Max(24.0, ActualHeight - RailVerticalMargin * 2);
            double totalContent = _viewportHeight + _scrollableHeight;
            double thumbHeight = Math.Clamp(trackHeight * (_viewportHeight / totalContent), ThumbMinHeight, Math.Max(ThumbMinHeight, trackHeight * 0.65));

            if (Math.Abs(_currentThumbHeight - thumbHeight) > 0.5)
            {
                _currentThumbHeight = thumbHeight;
                _thumb.Height = thumbHeight;
            }

            double maxTravel = Math.Max(0.0, trackHeight - _currentThumbHeight);
            double ratio = Math.Clamp(_verticalOffset / _scrollableHeight, 0.0, 1.0);
            _currentThumbY = maxTravel * ratio;
            _thumbVisual.Properties.InsertVector3("Translation", new Vector3(0f, (float)_currentThumbY, 0f));
        }

        private void AnimateAppearance(float thumbOpacity, float trackOpacity, bool expanded)
        {
            if (Math.Abs(_targetThumbOpacity - thumbOpacity) > 0.01f)
            {
                _targetThumbOpacity = thumbOpacity;
                AnimateScalar(_thumbVisual, "Opacity", thumbOpacity, thumbOpacity > 0.01f ? 140 : 280);
            }

            if (Math.Abs(_targetTrackOpacity - trackOpacity) > 0.01f)
            {
                _targetTrackOpacity = trackOpacity;
                AnimateScalar(_trackVisual, "Opacity", trackOpacity, 160);
            }

            if (_targetExpanded != expanded)
            {
                _targetExpanded = expanded;
                var scaleAnim = _compositor.CreateVector3KeyFrameAnimation();
                scaleAnim.Duration = TimeSpan.FromMilliseconds(140);
                scaleAnim.InsertKeyFrame(1.0f, new Vector3(expanded ? 2.0f : 1.0f, 1.0f, 1.0f));
                _thumbVisual.StartAnimation("Scale", scaleAnim);
                scaleAnim.Dispose();
            }
        }

        private void AnimateScalar(Visual visual, string property, float targetValue, int durationMs)
        {
            var anim = _compositor.CreateScalarKeyFrameAnimation();
            anim.Duration = TimeSpan.FromMilliseconds(durationMs);
            anim.InsertKeyFrame(1.0f, targetValue);
            visual.StartAnimation(property, anim);
            anim.Dispose();
        }

        private void OnRailPointerEntered(object sender, PointerRoutedEventArgs e)
        {
            if (_scrollableHeight <= 1.0) return;
            _isHovered = true;
            _hideTimer.Stop();
            AnimateAppearance(thumbOpacity: 0.88f, trackOpacity: 0.16f, expanded: true);
        }

        private void OnRailPointerExited(object sender, PointerRoutedEventArgs e)
        {
            _isHovered = false;
            if (!_isDragging && _scrollableHeight > 1.0)
            {
                AnimateAppearance(thumbOpacity: 0.45f, trackOpacity: 0.0f, expanded: false);
                ScheduleAutoHide();
            }
        }

        private void OnRailPointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (_scrollableHeight <= 1.0) return;
            var pt = e.GetCurrentPoint(this);
            if (!pt.Properties.IsLeftButtonPressed) return;

            e.Handled = true;
            _isDragging = true;
            _hideTimer.Stop();
            CapturePointer(e.Pointer);
            AnimateAppearance(thumbOpacity: 0.95f, trackOpacity: 0.24f, expanded: true);

            double yInTrack = pt.Position.Y - RailVerticalMargin;
            if (yInTrack >= _currentThumbY - 6.0 && yInTrack <= _currentThumbY + _currentThumbHeight + 6.0)
            {
                _dragGrabOffset = yInTrack - _currentThumbY;
            }
            else
            {
                _dragGrabOffset = _currentThumbHeight * 0.5;
                EmitSeek(pt.Position.Y, immediate: false);
            }
        }

        private void OnRailPointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (!_isDragging || _scrollableHeight <= 1.0) return;
            e.Handled = true;
            EmitSeek(e.GetCurrentPoint(this).Position.Y, immediate: true);
        }

        private void OnRailPointerReleased(object sender, PointerRoutedEventArgs e)
        {
            if (!_isDragging) return;
            _isDragging = false;
            try { ReleasePointerCapture(e.Pointer); } catch { }

            if (_isHovered && _scrollableHeight > 1.0)
            {
                AnimateAppearance(thumbOpacity: 0.88f, trackOpacity: 0.16f, expanded: true);
            }
            else if (_scrollableHeight > 1.0)
            {
                AnimateAppearance(thumbOpacity: 0.45f, trackOpacity: 0.0f, expanded: false);
                ScheduleAutoHide();
            }
        }

        private void EmitSeek(double pointerY, bool immediate)
        {
            double trackHeight = Math.Max(24.0, ActualHeight - RailVerticalMargin * 2);
            double maxTravel = Math.Max(1.0, trackHeight - _currentThumbHeight);
            double targetThumbTop = Math.Clamp(pointerY - RailVerticalMargin - _dragGrabOffset, 0.0, maxTravel);
            double ratio = Math.Clamp(targetThumbTop / maxTravel, 0.0, 1.0);
            SeekRequested?.Invoke(ratio, immediate);
        }
    }
}
