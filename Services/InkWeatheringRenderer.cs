using System;
using System.Numerics;
using System.Threading.Tasks;
using Journal.Controls;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.UI.Composition;
using Microsoft.Graphics.DirectX;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Windows.Foundation;

namespace Journal.Services;

// Redirect the ONE native editor visual through an alpha mask at all times.
// Focus, typing and IME still belong to RichEditBox; no parallel text layout,
// per-keystroke bitmap capture, or focus-dependent renderer switch is involved.
internal sealed class InkWeatheringRenderer : IDisposable
{
    private const double MaxPreRenderedSurfacePixels = 8192.0;

    private readonly FrameworkElement _editor;
    private readonly FrameworkElement _host;
    private readonly Visual _nativeVisual;
    private readonly Compositor _compositor;
    private readonly CanvasDevice _device;
    private readonly CompositionGraphicsDevice _graphics;
    private readonly CompositionDrawingSurface _wearSurface;
    private readonly CompositionSurfaceBrush _wearBrush;
    private readonly CompositionVisualSurface _editorSurface;
    private readonly ExpressionAnimation _editorSizeAnimation;
    private readonly CompositionSurfaceBrush _editorBrush;
    private readonly ScrollEdgeFadeMask _edgeFadeMask;
    private readonly SpriteVisual _output;
    private CompositionEffectBrush? _effect;
    private CanvasBitmap? _texture;
    private CanvasBitmap? _renderedTextureRef;
    private bool _dark;
    private float _strength;
    private float _effectStrength = -1f;
    private bool _effectDark;
    private bool _isRedirected;
    private double _offset;
    private bool _isPreRenderedTiledSurface;
    private double _renderedTileWidth;
    private double _renderedTileHeight;
    private double _renderedScale;
    private double _renderedPeriod;
    private XamlRoot? _xamlRoot;
    private bool _isDisposed;

    public bool HasTexture => !_isDisposed && _texture != null;

    public InkWeatheringRenderer(FrameworkElement editor, FrameworkElement host)
    {
        _editor = editor;
        _host = host;
        _nativeVisual = ElementCompositionPreview.GetElementVisual(editor);
        _compositor = _nativeVisual.Compositor;
        _device = CanvasDevice.GetSharedDevice();
        _graphics = CanvasComposition.CreateCompositionGraphicsDevice(_compositor, _device);
        _wearSurface = _graphics.CreateDrawingSurface(new Size(1, 1),
            DirectXPixelFormat.B8G8R8A8UIntNormalized, DirectXAlphaMode.Premultiplied);
        using (var drawing = CanvasComposition.CreateDrawingSession(_wearSurface))
            drawing.Clear(Microsoft.UI.Colors.Transparent);
        _wearBrush = _compositor.CreateSurfaceBrush(_wearSurface);
        // 必须显式固定左上角对齐 (0, 0)：CompositionSurfaceBrush 默认 (0.5, 0.5) 居中对齐，
        // 在高 DPI 缩放下叠加纵向滚动平移 TransformMatrix 时会把有限表面底边拽入视口中部导致正文半屏裁切。
        _wearBrush.HorizontalAlignmentRatio = 0f;
        _wearBrush.VerticalAlignmentRatio = 0f;
        // 非平铺状态下保持 Fill，避免 1x1 透明 _wearSurface 收缩 AlphaMaskEffect 边界。
        _wearBrush.Stretch = CompositionStretch.Fill;
        _wearBrush.BitmapInterpolationMode = CompositionBitmapInterpolationMode.Linear;

        _editorSurface = _compositor.CreateVisualSurface();
        _editorSizeAnimation = _compositor.CreateExpressionAnimation("source.Size");
        _editorSizeAnimation.SetReferenceParameter("source", _nativeVisual);
        _editorSurface.StartAnimation("SourceSize", _editorSizeAnimation);
        _editorBrush = _compositor.CreateSurfaceBrush(_editorSurface);
        _editorBrush.Stretch = CompositionStretch.Fill;

        _edgeFadeMask = new ScrollEdgeFadeMask(_compositor, _editorBrush);
        _edgeFadeMask.SetEnabled(AppSettingsService.Instance.CurrentSettings.IsScrollEdgeFadeEnabled);

        _output = _compositor.CreateSpriteVisual();
        _output.RelativeSizeAdjustment = Vector2.One;
        ElementCompositionPreview.SetElementChildVisual(host, _output);

        UpdateRenderPipeline();

        editor.SizeChanged += OnEditorSizeChanged;
        editor.Loaded += OnEditorLoaded;
        editor.Unloaded += OnEditorUnloaded;
    }

    private void OnEditorSizeChanged(object sender, SizeChangedEventArgs e) => DrawTexture();

    private void OnEditorLoaded(object sender, RoutedEventArgs e)
    {
        if (_isDisposed) return;
        if (_xamlRoot != null)
        {
            _xamlRoot.Changed -= RootChanged;
        }
        _xamlRoot = _editor.XamlRoot;
        if (_xamlRoot != null)
        {
            _xamlRoot.Changed -= RootChanged;
            _xamlRoot.Changed += RootChanged;
        }
        DrawTexture();
    }

    private void OnEditorUnloaded(object sender, RoutedEventArgs e)
    {
        if (_xamlRoot != null)
        {
            _xamlRoot.Changed -= RootChanged;
            _xamlRoot = null;
        }
    }

    private CompositionEffectBrush CreateEffect(bool dark, float strength)
    {
        var graph = InkWeatheringEffect.CreateStatic(new CompositionEffectSourceParameter("Editor"),
            new CompositionEffectSourceParameter("Wear"), dark, strength);
        using var factory = _compositor.CreateEffectFactory(graph);
        var brush = factory.CreateBrush();
        brush.SetSourceParameter("Editor", _editorBrush);
        brush.SetSourceParameter("Wear", _wearBrush);
        return brush;
    }

    private void UpdateRenderPipeline()
    {
        bool needsEffect = _strength > 0.0001f;
        bool needsFade = _edgeFadeMask.IsEnabled;
        bool shouldRedirect = needsEffect || needsFade;

        if (!shouldRedirect)
        {
            _output.IsVisible = false;
            _nativeVisual.Opacity = 1f;
            if (_isRedirected)
            {
                _editorSurface.SourceVisual = null;
                _isRedirected = false;
            }
            return;
        }

        if (needsEffect)
        {
            if (_effect == null || _effectDark != _dark || Math.Abs(_effectStrength - _strength) > 0.001f)
            {
                var next = CreateEffect(_dark, _strength);
                var old = _effect;
                _effect = next;
                _effectDark = _dark;
                _effectStrength = _strength;
                _edgeFadeMask.SetSourceBrush(next);
                old?.Dispose();
            }
            else
            {
                _edgeFadeMask.SetSourceBrush(_effect);
            }
        }
        else
        {
            _edgeFadeMask.SetSourceBrush(_editorBrush);
        }

        _output.Brush = _edgeFadeMask.OutputBrush;
        _output.IsVisible = true;
        if (!_isRedirected)
        {
            _editorSurface.SourceVisual = _nativeVisual;
            _nativeVisual.Opacity = 0f;
            _isRedirected = true;
        }
    }

    public void SetAppearance(double strength, bool dark)
    {
        if (_isDisposed) return;
        float prevStrength = _strength;
        _strength = (float)Math.Clamp(strength, 0, 1);
        _dark = dark;

        if (_strength <= 0.0001f)
        {
            _wearBrush.HorizontalAlignmentRatio = 0f;
            _wearBrush.VerticalAlignmentRatio = 0f;
            _wearBrush.Stretch = CompositionStretch.Fill;
            _wearBrush.TransformMatrix = Matrix3x2.Identity;
        }
        else if (prevStrength <= 0.0001f && _texture != null)
        {
            DrawTexture();
        }

        UpdateRenderPipeline();
    }

    public void SetEdgeFadeEnabled(bool enabled)
    {
        if (_isDisposed) return;
        if (_edgeFadeMask.SetEnabled(enabled))
        {
            UpdateRenderPipeline();
        }
    }

    public void UpdateScrollFadeMetrics(double viewportHeight, double verticalOffset, double scrollableHeight, double topPad, double bottomPad)
    {
        if (_isDisposed) return;
        _edgeFadeMask.Update(viewportHeight, verticalOffset, scrollableHeight, topPad, bottomPad);
    }

    public async Task<CanvasBitmap> LoadTextureAsync(string path)
        => await CanvasBitmap.LoadAsync(_device, path, 96);

    public void SetTexture(CanvasBitmap texture)
    {
        if (_isDisposed)
        {
            texture.Dispose();
            return;
        }
        var old = _texture;
        _texture = texture;
        _isPreRenderedTiledSurface = false;
        _renderedTextureRef = null;
        DrawTexture();
        old?.Dispose();
    }

    public void SetScrollOffset(double offset)
    {
        if (_isDisposed || Math.Abs(_offset - offset) < 0.01) return;
        _offset = offset;
        // 当日日记（免老化，_strength == 0）滚动时无需重绘或偏移磨损贴图表面
        if (_strength <= 0.0001f || _texture == null) return;

        if (_isPreRenderedTiledSurface)
        {
            ApplyWearTileOffset();
            return;
        }

        DrawTexture();
    }

    private void RootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => DrawTexture();

    private void ApplyWearTileOffset()
    {
        if (!_isPreRenderedTiledSurface || _renderedPeriod <= 0 || _renderedScale <= 0) return;
        double wrapped = ((_offset % _renderedPeriod) + _renderedPeriod) % _renderedPeriod;
        _wearBrush.HorizontalAlignmentRatio = 0f;
        _wearBrush.VerticalAlignmentRatio = 0f;
        _wearBrush.Stretch = CompositionStretch.None;
        _wearBrush.TransformMatrix = Matrix3x2.CreateScale((float)(1.0 / _renderedScale)) *
            Matrix3x2.CreateTranslation(0f, -(float)wrapped);
    }

    private void DrawTexture()
    {
        if (_isDisposed || _texture == null || _strength <= 0.0001f ||
            _editor.ActualWidth <= 0 || _editor.ActualHeight <= 0)
        {
            return;
        }

        try
        {
            double scale = Math.Max(0.1, _editor.XamlRoot?.RasterizationScale ?? 1.0);
            double width = _editor.ActualWidth;
            double height = _editor.ActualHeight;
            double period = InkWeatheringEffect.GetVerticalPeriod(_texture);
            double tiledWidth = width + 2.0;
            double tiledLogicalHeight = period + height + 4.0;

            if (Math.Ceiling(tiledLogicalHeight * scale) <= MaxPreRenderedSurfacePixels)
            {
                if (_isPreRenderedTiledSurface &&
                    ReferenceEquals(_renderedTextureRef, _texture) &&
                    _renderedTileWidth >= width &&
                    Math.Abs(_renderedTileWidth - tiledWidth) < 2.5 &&
                    _renderedTileHeight >= tiledLogicalHeight - 0.5 &&
                    Math.Abs(_renderedTileHeight - tiledLogicalHeight) < 2.5 &&
                    Math.Abs(_renderedScale - scale) < 0.001 &&
                    Math.Abs(_renderedPeriod - period) < 0.01)
                {
                    ApplyWearTileOffset();
                    return;
                }

                var size = new Size(
                    Math.Max(1, Math.Ceiling(tiledWidth * scale)),
                    Math.Max(1, Math.Ceiling(tiledLogicalHeight * scale)));
                if (_wearSurface.Size != size)
                    _wearSurface.Resize(new Windows.Graphics.SizeInt32((int)size.Width, (int)size.Height));

                using (var drawing = CanvasComposition.CreateDrawingSession(_wearSurface))
                {
                    drawing.Clear(Microsoft.UI.Colors.Transparent);
                    drawing.Transform = Matrix3x2.CreateScale((float)scale);
                    using var tile = InkWeatheringEffect.CreateTileBrush(_device, _texture, 0.0);
                    drawing.FillRectangle(new Rect(0, 0, tiledWidth, tiledLogicalHeight), tile);
                }

                _isPreRenderedTiledSurface = true;
                _renderedTextureRef = _texture;
                _renderedTileWidth = tiledWidth;
                _renderedTileHeight = tiledLogicalHeight;
                _renderedScale = scale;
                _renderedPeriod = period;
                ApplyWearTileOffset();
            }
            else
            {
                _isPreRenderedTiledSurface = false;
                _renderedTextureRef = null;
                _wearBrush.HorizontalAlignmentRatio = 0f;
                _wearBrush.VerticalAlignmentRatio = 0f;
                _wearBrush.Stretch = CompositionStretch.Fill;
                _wearBrush.TransformMatrix = Matrix3x2.Identity;

                var size = new Size(
                    Math.Max(1, Math.Ceiling(width * scale)),
                    Math.Max(1, Math.Ceiling(height * scale)));
                if (_wearSurface.Size != size)
                    _wearSurface.Resize(new Windows.Graphics.SizeInt32((int)size.Width, (int)size.Height));

                using var drawing = CanvasComposition.CreateDrawingSession(_wearSurface);
                drawing.Clear(Microsoft.UI.Colors.Transparent);
                drawing.Transform = Matrix3x2.CreateScale((float)scale);
                using var tile = InkWeatheringEffect.CreateTileBrush(_device, _texture, _offset);
                drawing.FillRectangle(new Rect(0, 0, width, height), tile);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[InkWeatheringRenderer.DrawTexture] {ex.Message}");
        }
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;

        try
        {
            _editor.SizeChanged -= OnEditorSizeChanged;
            _editor.Loaded -= OnEditorLoaded;
            _editor.Unloaded -= OnEditorUnloaded;
            if (_xamlRoot != null)
            {
                _xamlRoot.Changed -= RootChanged;
                _xamlRoot = null;
            }
        }
        catch { }

        try { _nativeVisual.Opacity = 1f; } catch { }
        try { _editorSurface.SourceVisual = null; } catch { }
        try { ElementCompositionPreview.SetElementChildVisual(_host, null); } catch { }
        try { _output.Dispose(); } catch { }
        try { _edgeFadeMask.Dispose(); } catch { }
        try { _effect?.Dispose(); _effect = null; } catch { }
        try { _editorBrush.Dispose(); } catch { }
        try { _editorSurface.Dispose(); } catch { }
        try { _editorSizeAnimation.Dispose(); } catch { }
        try { _wearBrush.Dispose(); } catch { }
        try { _wearSurface.Dispose(); } catch { }
        try { _renderedTextureRef = null; _texture?.Dispose(); _texture = null; } catch { }
        try { _graphics.Dispose(); } catch { }
    }
}
