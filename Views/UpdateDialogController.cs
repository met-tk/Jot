using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Journal.Services;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Journal.Views;

/// <summary>
/// 沉浸式自动更新弹窗控制器：
/// 严格遵循纯图案操作按钮（配无障碍名称与 Tooltip）、零 emoji、自动融入氛围调色板与单实例防重入。
/// </summary>
public static class UpdateDialogController
{
    private static bool _isDialogShowing;

    public static async Task ShowUpdateDialogAsync(XamlRoot xamlRoot, DispatcherQueue dispatcher)
    {
        if (xamlRoot == null || _isDialogShowing) return;
        var service = AppUpdateService.Instance;
        var initialState = service.CurrentState;
        if (initialState.Update == null) return;

        _isDialogShowing = true;
        try
        {
            var info = initialState.Update;

            var versionText = new TextBlock
            {
                Text = $"v{info.CurrentVersion} -> v{info.LatestVersion}",
                FontSize = 13,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
            };
            var modeBadgeText = new TextBlock
            {
                Text = UpdateFormatHelper.ModeDisplayName(info.Mode),
                FontSize = 11,
                Foreground = AmbianceThemeEngine.AccentBrush
            };
            var modeBadge = new Border
            {
                Child = modeBadgeText,
                Padding = new Thickness(7, 1, 7, 1),
                CornerRadius = new CornerRadius(4),
                BorderThickness = new Thickness(1),
                BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
                Background = (Brush)Application.Current.Resources["CardBackgroundFillColorSecondaryBrush"]
            };
            var sizeText = new TextBlock
            {
                Text = info.AssetSize > 0 ? UpdateFormatHelper.FormatBytes(info.AssetSize) : string.Empty,
                FontSize = 12,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                VerticalAlignment = VerticalAlignment.Center
            };

            var metaRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                VerticalAlignment = VerticalAlignment.Center
            };
            metaRow.Children.Add(versionText);
            metaRow.Children.Add(modeBadge);
            if (info.AssetSize > 0) metaRow.Children.Add(sizeText);

            var notesPanel = new StackPanel { Spacing = 6 };
            foreach (string line in UpdateFormatHelper.FormatReleaseNoteLines(info.Notes, info.LatestVersion))
            {
                notesPanel.Children.Add(new TextBlock
                {
                    Text = line,
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 12.5,
                    Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
                });
            }

            var notesBox = new Border
            {
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
                Background = (Brush)Application.Current.Resources["CardBackgroundFillColorSecondaryBrush"],
                Padding = new Thickness(14, 10, 14, 10),
                Child = new ScrollViewer
                {
                    MaxHeight = 200,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    Content = notesPanel
                }
            };

            var progressBar = new ProgressBar
            {
                Minimum = 0,
                Maximum = 100,
                Value = 0
            };
            var progressStatus = new TextBlock
            {
                FontSize = 12,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                TextWrapping = TextWrapping.Wrap
            };
            var progressPanel = new StackPanel
            {
                Spacing = 6,
                Visibility = Visibility.Collapsed
            };
            progressPanel.Children.Add(progressBar);
            progressPanel.Children.Add(progressStatus);

            var errorText = new TextBlock
            {
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 215, 55, 65)),
                Visibility = Visibility.Collapsed
            };

            var actionsBar = new Grid();
            actionsBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            actionsBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var leftActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            var rightActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            Grid.SetColumn(leftActions, 0);
            Grid.SetColumn(rightActions, 1);
            actionsBar.Children.Add(leftActions);
            actionsBar.Children.Add(rightActions);

            var btnOpenRelease = CreateIconButton("\uE8A7", "在浏览器查看发布页");
            var btnIgnore = CreateIconButton("\uED1A", "忽略此版本");
            leftActions.Children.Add(btnOpenRelease);
            leftActions.Children.Add(btnIgnore);

            var btnCloseOrCancel = CreateIconButton("\uE711", "关闭");
            var btnPrimary = CreateIconButton(info.CanAutoUpdate ? "\uE896" : "\uE8A7",
                info.CanAutoUpdate ? "立即更新" : "前往 GitHub 下载");
            if (Application.Current.Resources.TryGetValue("AccentButtonStyle", out var accentStyleObj)
                && accentStyleObj is Style accentStyle)
            {
                btnPrimary.Style = accentStyle;
            }
            rightActions.Children.Add(btnCloseOrCancel);
            rightActions.Children.Add(btnPrimary);

            var contentStack = new StackPanel { Spacing = 14, MinWidth = 380 };
            contentStack.Children.Add(metaRow);
            contentStack.Children.Add(notesBox);
            contentStack.Children.Add(progressPanel);
            contentStack.Children.Add(errorText);
            contentStack.Children.Add(actionsBar);

            var dialog = new ContentDialog
            {
                XamlRoot = xamlRoot,
                Title = "发现新版本",
                Content = contentStack
            };

            bool isClosed = false;
            var cancelIconBrush = new SolidColorBrush(Color.FromArgb(255, 215, 55, 65));
            var defaultIconBrush = btnCloseOrCancel.Foreground;

            void RenderState(UpdateStateSnapshot st)
            {
                if (isClosed) return;
                bool busy = UpdateFormatHelper.IsUpdating(st.Phase);
                bool canCancel = st.Phase == UpdatePhase.Downloading;
                bool lockedPhase = st.Phase is UpdatePhase.Verifying or UpdatePhase.Extracting or UpdatePhase.Installing;

                progressPanel.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
                if (busy)
                {
                    if (st.Phase == UpdatePhase.Downloading)
                    {
                        progressBar.IsIndeterminate = !st.Percent.HasValue;
                        progressBar.Value = st.Percent ?? 0;
                        string pct = st.Percent.HasValue ? $" {st.Percent.Value}%" : string.Empty;
                        string sizePart = st.TotalBytes > 0
                            ? $"{UpdateFormatHelper.FormatBytes(st.ReceivedBytes)} / {UpdateFormatHelper.FormatBytes(st.TotalBytes)}"
                            : UpdateFormatHelper.FormatBytes(st.ReceivedBytes);
                        string srcPart = !string.IsNullOrWhiteSpace(st.ActiveSourceLabel) ? $" ({st.ActiveSourceLabel})" : string.Empty;
                        progressStatus.Text = $"正在下载{pct} · {sizePart}{srcPart}";
                    }
                    else if (st.Phase == UpdatePhase.Verifying)
                    {
                        progressBar.IsIndeterminate = false;
                        progressBar.Value = 100;
                        progressStatus.Text = "正在校验 SHA-256 完整性…";
                    }
                    else if (st.Phase == UpdatePhase.Extracting)
                    {
                        progressBar.IsIndeterminate = true;
                        progressStatus.Text = "正在解压便携版更新包…";
                    }
                    else if (st.Phase == UpdatePhase.Installing)
                    {
                        progressBar.IsIndeterminate = true;
                        progressStatus.Text = "正在准备重启并应用更新…";
                    }
                }

                bool hasError = st.Phase == UpdatePhase.Error && !string.IsNullOrWhiteSpace(st.Error);
                errorText.Visibility = hasError ? Visibility.Visible : Visibility.Collapsed;
                if (hasError) errorText.Text = st.Error;

                btnIgnore.IsEnabled = !busy;
                btnOpenRelease.IsEnabled = true;

                if (canCancel)
                {
                    btnCloseOrCancel.IsEnabled = true;
                    SetIconButtonMeta(btnCloseOrCancel, "\uE711", "取消下载", cancelIconBrush);
                }
                else
                {
                    btnCloseOrCancel.IsEnabled = !lockedPhase;
                    SetIconButtonMeta(btnCloseOrCancel, "\uE711", "关闭", defaultIconBrush);
                }

                if (busy)
                {
                    btnPrimary.IsEnabled = false;
                    SetIconButtonMeta(btnPrimary, "\uE896", "正在更新");
                }
                else if (info.CanAutoUpdate)
                {
                    btnPrimary.IsEnabled = true;
                    SetIconButtonMeta(btnPrimary, "\uE896", st.Phase == UpdatePhase.Error ? "重试更新" : "立即更新");
                }
                else
                {
                    btnPrimary.IsEnabled = true;
                    SetIconButtonMeta(btnPrimary, "\uE8A7", "前往 GitHub 下载");
                }
            }

            void OnStateChanged(object? sender, UpdateStateSnapshot st)
            {
                dispatcher.TryEnqueue(() => RenderState(st));
            }

            btnOpenRelease.Click += (_, _) => OpenTrustedReleasePage(info.ReleaseUrl);

            btnIgnore.Click += (_, _) =>
            {
                if (UpdateFormatHelper.IsUpdating(service.CurrentState.Phase)) return;
                AppSettingsService.Instance.Update(s => s.IgnoredUpdateVersion = info.LatestVersion);
                dialog.Hide();
            };

            btnCloseOrCancel.Click += async (_, _) =>
            {
                var phase = service.CurrentState.Phase;
                if (phase == UpdatePhase.Downloading)
                {
                    await service.CancelUpdateAsync();
                    return;
                }
                if (phase is UpdatePhase.Verifying or UpdatePhase.Extracting or UpdatePhase.Installing)
                {
                    return;
                }
                dialog.Hide();
            };

            btnPrimary.Click += async (_, _) =>
            {
                if (!info.CanAutoUpdate)
                {
                    OpenTrustedReleasePage(info.ReleaseUrl);
                    return;
                }
                if (UpdateFormatHelper.IsUpdating(service.CurrentState.Phase)) return;
                await service.StartUpdateAsync();
            };

            dialog.Closing += (_, args) =>
            {
                var phase = service.CurrentState.Phase;
                if (phase is UpdatePhase.Downloading or UpdatePhase.Verifying or UpdatePhase.Extracting or UpdatePhase.Installing)
                {
                    args.Cancel = true;
                }
            };

            dialog.Opened += (_, _) => btnPrimary.Focus(FocusState.Keyboard);

            service.StateChanged += OnStateChanged;
            try
            {
                RenderState(initialState);
                AmbianceThemeEngine.ApplyToContentDialog(dialog);
                await dialog.ShowAsync();
            }
            finally
            {
                isClosed = true;
                service.StateChanged -= OnStateChanged;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[UpdateDialogController] ShowUpdateDialogAsync failed: {ex.Message}");
        }
        finally
        {
            _isDialogShowing = false;
        }
    }

    public static async Task ShowPreviousFailureDialogAsync(XamlRoot xamlRoot, PreviousUpdateFailure failure)
    {
        if (xamlRoot == null || _isDialogShowing) return;
        _isDialogShowing = true;
        try
        {
            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Spacing = 8
            };
            var btnRelease = CreateIconButton("\uE8A7", "查看发布页");
            var btnClose = CreateIconButton("\uE711", "关闭");
            if (Application.Current.Resources.TryGetValue("AccentButtonStyle", out var accentStyleObj)
                && accentStyleObj is Style accentStyle)
            {
                btnClose.Style = accentStyle;
            }
            actions.Children.Add(btnRelease);
            actions.Children.Add(btnClose);

            var dialog = new ContentDialog
            {
                XamlRoot = xamlRoot,
                Title = "上次更新未完成",
                Content = new StackPanel
                {
                    Spacing = 16,
                    MinWidth = 340,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = $"{failure.Detail}\n可在设置中重试，或查看日志：\n{failure.LogPath}",
                            TextWrapping = TextWrapping.Wrap,
                            IsTextSelectionEnabled = true,
                            FontSize = 12.5
                        },
                        actions
                    }
                }
            };

            btnRelease.Click += (_, _) => OpenTrustedReleasePage($"https://github.com{AppUpdateSecurity.ReleasesPagePrefix}");
            btnClose.Click += (_, _) => dialog.Hide();
            dialog.Opened += (_, _) => btnClose.Focus(FocusState.Keyboard);

            AmbianceThemeEngine.ApplyToContentDialog(dialog);
            await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[UpdateDialogController] ShowPreviousFailureDialogAsync failed: {ex.Message}");
        }
        finally
        {
            _isDialogShowing = false;
        }
    }

    public static void OpenTrustedReleasePage(string url)
    {
        try
        {
            string safeUrl = AppUpdateSecurity.TrustedReleasePageUrl(url);
            Process.Start(new ProcessStartInfo(safeUrl) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[UpdateDialogController] OpenTrustedReleasePage failed: {ex.Message}");
        }
    }

    private static Button CreateIconButton(string glyph, string label)
    {
        var button = new Button
        {
            Content = new FontIcon { Glyph = glyph, FontSize = 16 },
            Padding = new Thickness(12, 8, 12, 8),
            UseSystemFocusVisuals = true
        };
        AutomationProperties.SetName(button, label);
        ToolTipService.SetToolTip(button, label);
        return button;
    }

    private static void SetIconButtonMeta(Button button, string glyph, string label, Brush? foreground = null)
    {
        if (button.Content is FontIcon icon)
        {
            icon.Glyph = glyph;
            if (foreground != null) icon.Foreground = foreground;
        }
        AutomationProperties.SetName(button, label);
        ToolTipService.SetToolTip(button, label);
    }
}
