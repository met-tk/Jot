using System;
using System.Diagnostics;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;
using Windows.UI.Core;

namespace Journal.Controls
{
    /// <summary>
    /// 基于 VSync 帧同步（CompositionTarget.Rendering）的时间无关指数阻尼平滑滚动控制器。
    /// 静止收敛后立即休眠（0% 后台 CPU 唤醒），与精密触控板、选区拖拽及键盘导航无缝协同。
    /// </summary>
    public sealed class SmoothScrollController : IDisposable
    {
        private const double PixelsPerWheelNotch = 116.0;
        private const double DampingRate = 15.0;
        private const double SnapThresholdPx = 0.60;
        private const double MinTailVelocityPxPerSec = 78.0;
        private const double MaxStepDtSeconds = 0.05;
        private static readonly double s_tickToSeconds = 1.0 / Stopwatch.Frequency;

        private readonly ScrollViewer _scrollViewer;
        private UIElement? _innerWheelHost;
        private readonly UIElement? _outerWheelArea;
        private readonly FrameworkElement? _contentElement;
        private readonly MinimalScrollRail? _rail;
        private readonly Action<double, double, double>? _onMetricsChanged;
        private readonly PointerEventHandler _wheelHandler;
        private readonly long _scrollableHeightToken;

        private bool _isAnimating;
        private bool _isApplyingScroll;
        private bool _isDisposed;
        private double _currentOffset;
        private double _targetOffset;
        private readonly double[] _recentAppliedOffsets = new double[12];
        private int _recentAppliedCount;
        private int _recentAppliedHead;
        private long _lastFrameTicks;
        private double _estimatedFrameSeconds = 1.0 / 120.0;
        private bool _hasRealRenderSample;
        private double _lastPublishedViewport = -1;
        private double _lastPublishedOffset = -1;
        private double _lastPublishedScrollable = -1;

        public SmoothScrollController(
            ScrollViewer scrollViewer,
            UIElement? outerWheelArea = null,
            MinimalScrollRail? rail = null,
            Action<double, double, double>? onMetricsChanged = null)
        {
            _scrollViewer = scrollViewer ?? throw new ArgumentNullException(nameof(scrollViewer));
            _outerWheelArea = outerWheelArea;
            _rail = rail;
            _onMetricsChanged = onMetricsChanged;
            _wheelHandler = OnPointerWheelChanged;

            _scrollViewer.ApplyTemplate();
            _innerWheelHost = VisualTreeHelper.GetChildrenCount(_scrollViewer) > 0
                ? VisualTreeHelper.GetChild(_scrollViewer, 0) as UIElement
                : null;

            _innerWheelHost?.AddHandler(UIElement.PointerWheelChangedEvent, _wheelHandler, handledEventsToo: false);
            if (_outerWheelArea != null && !ReferenceEquals(_outerWheelArea, _innerWheelHost))
            {
                _outerWheelArea.AddHandler(UIElement.PointerWheelChangedEvent, _wheelHandler, handledEventsToo: false);
            }

            _scrollViewer.ViewChanged += OnScrollViewerViewChanged;
            _scrollViewer.SizeChanged += OnScrollViewerSizeChanged;
            _scrollableHeightToken = _scrollViewer.RegisterPropertyChangedCallback(
                ScrollViewer.ScrollableHeightProperty, OnScrollableHeightChanged);

            _contentElement = _scrollViewer.Content as FrameworkElement;
            if (_contentElement != null)
            {
                _contentElement.SizeChanged += OnContentElementSizeChanged;
            }

            if (_rail != null)
            {
                _rail.SeekRequested += OnRailSeekRequested;
            }

            _currentOffset = _targetOffset = _scrollViewer.VerticalOffset;
            PublishMetrics();
        }

        public void SyncExternalPosition()
        {
            if (_isDisposed) return;
            StopAnimation();
            _currentOffset = _targetOffset = _scrollViewer.VerticalOffset;
            PublishMetrics();
        }

        public void SmoothScrollTo(double targetOffset, bool animate = true)
        {
            if (_isDisposed) return;

            double clamped = Math.Clamp(targetOffset, 0.0, _scrollViewer.ScrollableHeight);
            if (!animate)
            {
                StopAnimation();
                ApplyOffsetImmediately(clamped);
                return;
            }

            if (!_isAnimating)
            {
                _currentOffset = _scrollViewer.VerticalOffset;
            }

            _targetOffset = clamped;
            if (Math.Abs(_targetOffset - _currentOffset) <= SnapThresholdPx)
            {
                StopAnimation();
                ApplyOffsetImmediately(_targetOffset);
                return;
            }

            _rail?.NotifyScrollActivity();
            StartAnimation();
        }

        /// <summary>
        /// 方案 C（打字机上下呼吸留白）：当键盘输入或上下移动光标接近边缘羽化区时，平滑保留清晰缓冲空间。
        /// </summary>
        public void EnsureCaretBreathingRoom(Rect caretClientRect, double viewportElementHeight, double topPadding, double bottomPadding, double lineHeight)
        {
            if (_isDisposed || viewportElementHeight <= 1.0) return;

            double scrollable = _scrollViewer.ScrollableHeight;
            if (scrollable <= 1.0) return;

            double baseOffset = _isAnimating ? _currentOffset : _scrollViewer.VerticalOffset;
            double safeLineHeight = Math.Clamp(lineHeight > 0 ? lineHeight : 22.0, 14.0, 64.0);
            if (caretClientRect.Height <= 0) return;

            double bottomCushionPx = Math.Max(42.0, safeLineHeight * 1.8);
            double comfortBottom = viewportElementHeight - bottomPadding - bottomCushionPx;
            if (baseOffset < scrollable - 0.5 &&
                caretClientRect.Bottom > comfortBottom &&
                caretClientRect.Top < viewportElementHeight + safeLineHeight * 2.0)
            {
                double delta = caretClientRect.Bottom - comfortBottom;
                double desired = Math.Clamp(baseOffset + delta, 0.0, scrollable);
                double referenceTarget = _isAnimating ? _targetOffset : baseOffset;
                if (desired > referenceTarget + 1.0)
                {
                    SmoothScrollTo(desired, animate: true);
                }
                return;
            }

            double topCushionPx = Math.Max(32.0, safeLineHeight * 1.4);
            double comfortTop = topPadding + topCushionPx;
            if (baseOffset > 0.5 &&
                caretClientRect.Top < comfortTop &&
                caretClientRect.Bottom > -safeLineHeight * 2.0)
            {
                double delta = caretClientRect.Top - comfortTop;
                double desired = Math.Clamp(baseOffset + delta, 0.0, scrollable);
                double referenceTarget = _isAnimating ? _targetOffset : baseOffset;
                if (desired < referenceTarget - 1.0)
                {
                    SmoothScrollTo(desired, animate: true);
                }
            }
        }

        public void PublishMetrics() => PublishMetrics(force: true);

        private void PublishMetrics(bool force)
        {
            if (_isDisposed) return;
            double viewportH = _scrollViewer.ViewportHeight > 0 ? _scrollViewer.ViewportHeight : _scrollViewer.ActualHeight;
            double offset = _scrollViewer.VerticalOffset;
            double scrollable = _scrollViewer.ScrollableHeight;
            if (!force &&
                Math.Abs(_lastPublishedViewport - viewportH) < 0.02 &&
                Math.Abs(_lastPublishedOffset - offset) < 0.02 &&
                Math.Abs(_lastPublishedScrollable - scrollable) < 0.02)
            {
                return;
            }

            _lastPublishedViewport = viewportH;
            _lastPublishedOffset = offset;
            _lastPublishedScrollable = scrollable;
            _rail?.UpdateMetrics(viewportH, offset, scrollable);
            _onMetricsChanged?.Invoke(viewportH, offset, scrollable);
        }

        private void OnPointerWheelChanged(object sender, PointerRoutedEventArgs e)
        {
            if (_isDisposed || e.Handled) return;

            if (IsModifierDown(VirtualKey.Control) || IsModifierDown(VirtualKey.Menu) || IsModifierDown(VirtualKey.Shift))
                return;

            var point = e.GetCurrentPoint(_scrollViewer);
            if (point.Properties.IsHorizontalMouseWheel) return;

            double scrollable = _scrollViewer.ScrollableHeight;
            if (scrollable <= 0.5) return;

            int delta = point.Properties.MouseWheelDelta;
            if (delta == 0) return;

            e.Handled = true;

            double step = -(delta / 120.0) * PixelsPerWheelNotch;
            if (!_isAnimating)
            {
                _currentOffset = _scrollViewer.VerticalOffset;
                _targetOffset = _currentOffset;
            }

            double nextTarget = Math.Clamp(_targetOffset + step, 0.0, scrollable);
            _targetOffset = nextTarget;
            _rail?.NotifyScrollActivity();

            if (Math.Abs(_targetOffset - _currentOffset) > 0.1)
            {
                StartAnimation();
            }
        }

        private void OnRailSeekRequested(double ratio, bool immediate)
        {
            if (_isDisposed) return;
            double target = Math.Clamp(ratio, 0.0, 1.0) * _scrollViewer.ScrollableHeight;
            SmoothScrollTo(target, animate: !immediate);
        }

        private void OnScrollViewerSizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (_isDisposed) return;
            if (_innerWheelHost == null)
            {
                _scrollViewer.ApplyTemplate();
                if (VisualTreeHelper.GetChildrenCount(_scrollViewer) > 0)
                {
                    _innerWheelHost = VisualTreeHelper.GetChild(_scrollViewer, 0) as UIElement;
                    _innerWheelHost?.AddHandler(UIElement.PointerWheelChangedEvent, _wheelHandler, handledEventsToo: false);
                }
            }
            ClampAndPublishMetrics();
        }

        private void OnScrollableHeightChanged(DependencyObject sender, DependencyProperty dp)
        {
            if (_isDisposed) return;
            ClampAndPublishMetrics();
        }

        private void OnContentElementSizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (_isDisposed) return;
            ClampAndPublishMetrics();
        }

        private void ClampAndPublishMetrics()
        {
            double maxOffset = _scrollViewer.ScrollableHeight;
            if (_targetOffset > maxOffset) _targetOffset = maxOffset;
            if (_currentOffset > maxOffset) _currentOffset = maxOffset;
            PublishMetrics();
        }

        private void OnScrollViewerViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
        {
            if (_isDisposed) return;

            PublishMetrics(force: false);

            if (_isApplyingScroll) return;

            double actual = _scrollViewer.VerticalOffset;
            if (_isAnimating && IsRecentProgrammaticOffset(actual))
            {
                return;
            }

            StopAnimation();
            _currentOffset = _targetOffset = actual;
            _rail?.NotifyScrollActivity();
        }

        private bool IsRecentProgrammaticOffset(double actual)
        {
            for (int i = 0; i < _recentAppliedCount; i++)
            {
                if (Math.Abs(actual - _recentAppliedOffsets[i]) <= 2.5)
                {
                    return true;
                }
            }
            return false;
        }

        private void RecordProgrammaticOffset(double offset)
        {
            _recentAppliedOffsets[_recentAppliedHead] = offset;
            _recentAppliedHead = (_recentAppliedHead + 1) % _recentAppliedOffsets.Length;
            if (_recentAppliedCount < _recentAppliedOffsets.Length)
            {
                _recentAppliedCount++;
            }
        }

        private void StartAnimation()
        {
            if (_isAnimating || _isDisposed) return;
            _isAnimating = true;
            _recentAppliedCount = 0;
            _recentAppliedHead = 0;
            _hasRealRenderSample = false;
            RecordProgrammaticOffset(_scrollViewer.VerticalOffset);
            // 预置一帧估测 VSync 周期，使首帧 Rendering 回调立即输出饱满位移，避免 1ms 冷启动微小顿挫
            _lastFrameTicks = Stopwatch.GetTimestamp() - (long)(_estimatedFrameSeconds * Stopwatch.Frequency);
            CompositionTarget.Rendering += OnCompositionRendering;
        }

        private void StopAnimation()
        {
            if (!_isAnimating) return;
            _isAnimating = false;
            _recentAppliedCount = 0;
            _recentAppliedHead = 0;
            CompositionTarget.Rendering -= OnCompositionRendering;
        }

        private void OnCompositionRendering(object? sender, object e)
        {
            if (_isDisposed || !_isAnimating)
            {
                StopAnimation();
                return;
            }

            long now = Stopwatch.GetTimestamp();
            double rawDt = (now - _lastFrameTicks) * s_tickToSeconds;
            _lastFrameTicks = now;

            if (_hasRealRenderSample && rawDt >= 0.003 && rawDt <= 0.035)
            {
                _estimatedFrameSeconds = Math.Clamp(_estimatedFrameSeconds * 0.75 + rawDt * 0.25, 0.0035, 0.020);
            }
            _hasRealRenderSample = true;

            double dt = Math.Clamp(rawDt, 0.001, MaxStepDtSeconds);

            double scrollable = _scrollViewer.ScrollableHeight;
            _targetOffset = Math.Clamp(_targetOffset, 0.0, scrollable);

            double delta = _targetOffset - _currentOffset;
            double absDelta = Math.Abs(delta);
            if (absDelta <= SnapThresholdPx)
            {
                _currentOffset = _targetOffset;
                ApplyOffsetImmediately(_targetOffset);
                StopAnimation();
                return;
            }

            double alpha = 1.0 - Math.Exp(-DampingRate * dt);
            double stepMagnitude = absDelta * alpha;
            if (absDelta <= 10.0)
            {
                double floorStep = MinTailVelocityPxPerSec * dt;
                if (stepMagnitude < floorStep)
                {
                    stepMagnitude = Math.Min(absDelta, floorStep);
                }
            }

            double next = _currentOffset + Math.Sign(delta) * stepMagnitude;
            if (Math.Abs(_targetOffset - next) <= SnapThresholdPx)
            {
                _currentOffset = _targetOffset;
                ApplyOffsetImmediately(_targetOffset);
                StopAnimation();
                return;
            }

            _currentOffset = next;
            ApplyOffsetImmediately(next);
        }

        private void ApplyOffsetImmediately(double offset)
        {
            _isApplyingScroll = true;
            RecordProgrammaticOffset(offset);
            try
            {
                _scrollViewer.ChangeView(null, offset, null, disableAnimation: true);
            }
            finally
            {
                _isApplyingScroll = false;
            }
            PublishMetrics(force: false);
        }

        private static bool IsModifierDown(VirtualKey key)
        {
            return (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) == CoreVirtualKeyStates.Down;
        }

        public void Dispose()
        {
            if (_isDisposed) return;
            _isDisposed = true;
            StopAnimation();

            try
            {
                _innerWheelHost?.RemoveHandler(UIElement.PointerWheelChangedEvent, _wheelHandler);
                if (_outerWheelArea != null && !ReferenceEquals(_outerWheelArea, _innerWheelHost))
                {
                    _outerWheelArea.RemoveHandler(UIElement.PointerWheelChangedEvent, _wheelHandler);
                }
                _scrollViewer.ViewChanged -= OnScrollViewerViewChanged;
                _scrollViewer.SizeChanged -= OnScrollViewerSizeChanged;
                _scrollViewer.UnregisterPropertyChangedCallback(ScrollViewer.ScrollableHeightProperty, _scrollableHeightToken);
                if (_contentElement != null)
                {
                    _contentElement.SizeChanged -= OnContentElementSizeChanged;
                }
                if (_rail != null)
                {
                    _rail.SeekRequested -= OnRailSeekRequested;
                }
            }
            catch { }
        }
    }
}
