using Microsoft.UI.Xaml.Media;

namespace Journal.Services;

internal static class AgingImageSurfaceLoader
{
    private const double MaxLoadedTextureDimension = 2048.0;

    public static Task<LoadedImageSurface> LoadAsync(string path)
    {
        var completion = new TaskCompletionSource<LoadedImageSurface>(TaskCreationOptions.RunContinuationsAsynchronously);
        // 限制超大自定义纸张背景图解码分辨率（保持原始宽高比，<= 2048px 原样无损解码），防止全屏滚动 BlendEffect 带宽过载
        var surface = LoadedImageSurface.StartLoadFromUri(
            new Uri(Path.GetFullPath(path)),
            new Windows.Foundation.Size(MaxLoadedTextureDimension, MaxLoadedTextureDimension));
        surface.LoadCompleted += OnLoadCompleted;

        return completion.Task;

        void OnLoadCompleted(LoadedImageSurface sender, LoadedImageSourceLoadCompletedEventArgs args)
        {
            sender.LoadCompleted -= OnLoadCompleted;
            if (args.Status == LoadedImageSourceLoadStatus.Success)
            {
                completion.TrySetResult(sender);
            }
            else
            {
                sender.Dispose();
                completion.TrySetException(new InvalidDataException($"Texture decode failed: {path} ({args.Status})."));
            }
        }
    }
}
