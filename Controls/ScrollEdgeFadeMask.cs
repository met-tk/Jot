using System;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Windows.UI;

namespace Journal.Controls
{
    /// <summary>
    /// 基于 CompositionMaskBrush 与三次 Smoothstep 缓动梯度曲线的动态边界感知上下羽化遮罩。
    /// 仅作用于传入合成画刷的 Alpha 通道，消除线性渐变折痕（Mach Banding），兼容 Mica/Acrylic 穿透与纸张老化纹理。
    /// </summary>
    public sealed class ScrollEdgeFadeMask : IDisposable
    {
        private static readonly float[] s_smoothPositions = { 0.00f, 0.30f, 0.68f, 1.00f };
        private static readonly double[] s_smoothWeights = { 0.000, 0.216, 0.758, 1.000 };

        private readonly CompositionLinearGradientBrush _gradient;
        private readonly CompositionColorGradientStop[] _topStops = new CompositionColorGradientStop[4];
        private readonly CompositionColorGradientStop[] _bottomStops = new CompositionColorGradientStop[4];
        private readonly CompositionMaskBrush _maskBrush;
        private CompositionBrush _sourceBrush;

        private bool _isEnabled = true;
        private bool _isDisposed;

        private float _lastTopRatio = -1f;
        private float _lastBottomRatio = -1f;
        private float _lastTopStart = -1f;
        private float _lastTopEnd = -1f;
        private float _lastBottomStart = -1f;
        private float _lastBottomEnd = -1f;

        private double _lastViewportHeight;
        private double _lastVerticalOffset;
        private double _lastScrollableHeight;
        private double _lastTopPad;
        private double _lastBottomPad;
        private bool _hasMetrics;

        public bool IsEnabled => _isEnabled;
        public CompositionBrush OutputBrush => _isEnabled ? _maskBrush : _sourceBrush;

        public ScrollEdgeFadeMask(Compositor compositor, CompositionBrush sourceBrush)
        {
            _sourceBrush = sourceBrush ?? throw new ArgumentNullException(nameof(sourceBrush));

            _gradient = compositor.CreateLinearGradientBrush();
            _gradient.MappingMode = CompositionMappingMode.Relative;
            _gradient.StartPoint = new Vector2(0.5f, 0f);
            _gradient.EndPoint = new Vector2(0.5f, 1f);
            _gradient.ExtendMode = CompositionGradientExtendMode.Clamp;

            Color opaque = Color.FromArgb(255, 255, 255, 255);
            for (int i = 0; i < 4; i++)
            {
                _topStops[i] = compositor.CreateColorGradientStop(0.02f * i, opaque);
                _gradient.ColorStops.Add(_topStops[i]);
            }
            for (int i = 0; i < 4; i++)
            {
                _bottomStops[i] = compositor.CreateColorGradientStop(0.94f + 0.02f * i, opaque);
                _gradient.ColorStops.Add(_bottomStops[i]);
            }

            _maskBrush = compositor.CreateMaskBrush();
            _maskBrush.Source = sourceBrush;
            _maskBrush.Mask = _gradient;
        }

        public void SetSourceBrush(CompositionBrush sourceBrush)
        {
            if (_isDisposed || sourceBrush == null || ReferenceEquals(_sourceBrush, sourceBrush)) return;
            _sourceBrush = sourceBrush;
            _maskBrush.Source = sourceBrush;
        }

        public bool SetEnabled(bool enabled)
        {
            if (_isDisposed || _isEnabled == enabled) return false;
            _isEnabled = enabled;
            if (enabled && _hasMetrics)
            {
                _lastTopRatio = -1f;
                _lastBottomRatio = -1f;
                _lastTopStart = -1f;
                _lastBottomStart = -1f;
                Update(_lastViewportHeight, _lastVerticalOffset, _lastScrollableHeight, _lastTopPad, _lastBottomPad);
            }
            return true;
        }

        public void Update(double viewportHeight, double verticalOffset, double scrollableHeight, double topPad = 0, double bottomPad = 0)
        {
            if (_isDisposed || viewportHeight <= 4.0) return;

            _lastViewportHeight = viewportHeight;
            _lastVerticalOffset = verticalOffset;
            _lastScrollableHeight = scrollableHeight;
            _lastTopPad = topPad;
            _lastBottomPad = bottomPad;
            _hasMetrics = true;

            if (!_isEnabled) return;

            double safeTopPad = Math.Clamp(topPad, 0.0, viewportHeight * 0.25);
            double safeBottomPad = Math.Clamp(bottomPad, 0.0, viewportHeight * 0.25);
            double usable = Math.Max(4.0, viewportHeight - safeTopPad - safeBottomPad);

            double topFadePx = Math.Min(28.0, usable * 0.28);
            double bottomFadePx = Math.Min(36.0, usable * 0.32);

            float topStart = (float)Math.Clamp(safeTopPad / viewportHeight, 0.0, 0.42);
            float topEnd = (float)Math.Clamp((safeTopPad + topFadePx) / viewportHeight, topStart + 0.01, 0.49);
            float bottomEnd = (float)Math.Clamp((viewportHeight - safeBottomPad) / viewportHeight, 0.58, 1.0);
            float bottomStart = (float)Math.Clamp((viewportHeight - safeBottomPad - bottomFadePx) / viewportHeight, 0.51, bottomEnd - 0.01);

            float topRatio = 0f;
            float bottomRatio = 0f;
            if (scrollableHeight > 1.0)
            {
                topRatio = (float)Math.Clamp(verticalOffset / 24.0, 0.0, 1.0);
                double remaining = Math.Max(0.0, scrollableHeight - verticalOffset);
                bottomRatio = (float)Math.Clamp(remaining / 28.0, 0.0, 1.0);
            }

            if (Math.Abs(_lastTopStart - topStart) > 0.0005f || Math.Abs(_lastTopEnd - topEnd) > 0.0005f)
            {
                float topSpan = topEnd - topStart;
                for (int i = 0; i < 4; i++)
                {
                    _topStops[i].Offset = topStart + topSpan * s_smoothPositions[i];
                }
                _lastTopStart = topStart;
                _lastTopEnd = topEnd;
            }

            if (Math.Abs(_lastBottomStart - bottomStart) > 0.0005f || Math.Abs(_lastBottomEnd - bottomEnd) > 0.0005f)
            {
                float botSpan = bottomEnd - bottomStart;
                for (int i = 0; i < 4; i++)
                {
                    _bottomStops[i].Offset = bottomEnd - botSpan * s_smoothPositions[3 - i];
                }
                _lastBottomStart = bottomStart;
                _lastBottomEnd = bottomEnd;
            }

            if (Math.Abs(_lastTopRatio - topRatio) > 0.004f)
            {
                for (int i = 0; i < 4; i++)
                {
                    byte alpha = (byte)Math.Round(255.0 * (1.0 - topRatio * (1.0 - s_smoothWeights[i])));
                    _topStops[i].Color = Color.FromArgb(alpha, 255, 255, 255);
                }
                _lastTopRatio = topRatio;
            }

            if (Math.Abs(_lastBottomRatio - bottomRatio) > 0.004f)
            {
                for (int i = 0; i < 4; i++)
                {
                    byte alpha = (byte)Math.Round(255.0 * (1.0 - bottomRatio * (1.0 - s_smoothWeights[3 - i])));
                    _bottomStops[i].Color = Color.FromArgb(alpha, 255, 255, 255);
                }
                _lastBottomRatio = bottomRatio;
            }
        }

        public void Dispose()
        {
            if (_isDisposed) return;
            _isDisposed = true;
            try { _maskBrush.Dispose(); } catch { }
            try { _gradient.Dispose(); } catch { }
            for (int i = 0; i < 4; i++)
            {
                try { _topStops[i].Dispose(); } catch { }
                try { _bottomStops[i].Dispose(); } catch { }
            }
        }
    }

    /// <summary>
    /// 通用 ScrollViewer 视觉重定向与上下边缘羽化宿主，用于只读阅读视口等非 Win2D 场景。
    /// 当羽化选项关闭时自动恢复原生直通渲染，无任何重定向开销。
    /// </summary>
    public sealed class ScrollViewerEdgeFadeHost : IDisposable
    {
        private readonly ScrollViewer _scrollViewer;
        private readonly FrameworkElement _host;
        private readonly Visual _sourceVisual;
        private readonly Compositor _compositor;
        private readonly CompositionVisualSurface _visualSurface;
        private readonly CompositionSurfaceBrush _surfaceBrush;
        private readonly ScrollEdgeFadeMask _fadeMask;
        private readonly SpriteVisual _output;
        private readonly ExpressionAnimation _sizeAnimation;
        private bool _isEnabled;
        private bool _isDisposed;

        public ScrollViewerEdgeFadeHost(ScrollViewer scrollViewer, FrameworkElement host, bool initialEnabled)
        {
            _scrollViewer = scrollViewer ?? throw new ArgumentNullException(nameof(scrollViewer));
            _host = host ?? throw new ArgumentNullException(nameof(host));

            _sourceVisual = ElementCompositionPreview.GetElementVisual(_scrollViewer);
            _compositor = _sourceVisual.Compositor;

            _visualSurface = _compositor.CreateVisualSurface();
            _sizeAnimation = _compositor.CreateExpressionAnimation("source.Size");
            _sizeAnimation.SetReferenceParameter("source", _sourceVisual);
            _visualSurface.StartAnimation("SourceSize", _sizeAnimation);

            _surfaceBrush = _compositor.CreateSurfaceBrush(_visualSurface);
            _surfaceBrush.Stretch = CompositionStretch.Fill;

            _fadeMask = new ScrollEdgeFadeMask(_compositor, _surfaceBrush);

            _output = _compositor.CreateSpriteVisual();
            _output.RelativeSizeAdjustment = Vector2.One;
            _output.Brush = _fadeMask.OutputBrush;
            ElementCompositionPreview.SetElementChildVisual(_host, _output);

            _isEnabled = initialEnabled;
            ApplyEnabledState();
        }

        public void SetEnabled(bool enabled)
        {
            if (_isDisposed || _isEnabled == enabled) return;
            _isEnabled = enabled;
            _fadeMask.SetEnabled(enabled);
            ApplyEnabledState();
            UpdateMetrics();
        }

        public void UpdateMetrics()
        {
            if (_isDisposed || !_isEnabled) return;
            double height = _scrollViewer.ActualHeight > 0 ? _scrollViewer.ActualHeight : _scrollViewer.ViewportHeight;
            var pad = _scrollViewer.Padding;
            _fadeMask.Update(height, _scrollViewer.VerticalOffset, _scrollViewer.ScrollableHeight, pad.Top, pad.Bottom);
        }

        private void ApplyEnabledState()
        {
            if (_isEnabled)
            {
                _visualSurface.SourceVisual = _sourceVisual;
                _output.Brush = _fadeMask.OutputBrush;
                _output.IsVisible = true;
                _sourceVisual.Opacity = 0f;
            }
            else
            {
                _output.IsVisible = false;
                _sourceVisual.Opacity = 1f;
                _visualSurface.SourceVisual = null;
            }
        }

        public void Dispose()
        {
            if (_isDisposed) return;
            _isDisposed = true;
            try { _sourceVisual.Opacity = 1f; } catch { }
            try { _visualSurface.SourceVisual = null; } catch { }
            try { ElementCompositionPreview.SetElementChildVisual(_host, null); } catch { }
            try { _output.Dispose(); } catch { }
            try { _fadeMask.Dispose(); } catch { }
            try { _surfaceBrush.Dispose(); } catch { }
            try { _visualSurface.Dispose(); } catch { }
            try { _sizeAnimation.Dispose(); } catch { }
        }
    }
}
