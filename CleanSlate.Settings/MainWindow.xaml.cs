using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using CleanSlate.Core;
using CleanSlate.Settings.Services;

namespace CleanSlate.Settings;

public partial class MainWindow : Window
{
    public const string BringToFrontMessageName = "CleanSlate_Settings_Activate_Msg";

    private enum ShortcutCaptureTarget
    {
        None,
        Search,
        Summon
    }

    private enum CustomEditSource
    {
        None,
        ColsRows,
        Dimensions
    }

    private readonly SettingsStore _store = new();
    private readonly UpdateCheckerService _updater = new();
    private readonly LivePreviewLoader _previewLoader;
    private readonly DispatcherTimer _iconSizeSaveTimer;
    private readonly DispatcherTimer _customSizeSaveTimer;
    private DockSettingsModel _model = new();
    private LivePreviewSnapshot? _previewSnapshot;
    private UpdateCheckResult? _pendingUpdate;
    private static readonly DropShadowEffect PreviewLabelShadow = CreateFrozenLabelShadow();
    private static readonly SolidColorBrush PreviewLabelBrush = CreateFrozenBrush(0xF5, 0xFF, 0xFF, 0xFF);
    private static readonly SolidColorBrush PreviewGridCellBorderBrush = CreateFrozenBrush(0x28, 0x94, 0xA3, 0xB8);
    private static readonly SolidColorBrush PreviewPlaceholderBg = CreateFrozenBrush(0x24, 0xFF, 0xFF, 0xFF);
    private static readonly SolidColorBrush PreviewPlaceholderBorder = CreateFrozenBrush(0x38, 0xFF, 0xFF, 0xFF);
    private bool _isInitializing = true;
    private bool _isUpdatingCustomSizeUi;
    private ShortcutCaptureTarget _captureTarget = ShortcutCaptureTarget.None;
    private CustomEditSource _lastCustomEditSource = CustomEditSource.None;
    private uint _activateMsg;

    public MainWindow()
    {
        InitializeComponent();
        _previewLoader = new LivePreviewLoader(_store.ConfigFilePath);

        string versionTag = UpdateCheckerService.CurrentVersionTag;
        SidebarVersionText.Text = $"{versionTag} · SETTINGS";
        UpdateStatusText.Text = $"Installed version: {versionTag}";
        AboutVersionText.Text = $"CleanSlate {versionTag}";
        AboutInstallPathText.Text = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        Rect work = SystemParameters.WorkArea;
        Width = Math.Min(860.0, Math.Max(740.0, work.Width - 36.0));
        Height = Math.Min(920.0, Math.Max(580.0, work.Height - 24.0));
        MaxHeight = work.Height + 10.0;

        _iconSizeSaveTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(90)
        };
        _iconSizeSaveTimer.Tick += (_, _) => FlushPendingIconSizeSave();

        _customSizeSaveTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(450)
        };
        _customSizeSaveTimer.Tick += (_, _) =>
        {
            _customSizeSaveTimer.Stop();
            ApplyCustomSizeCore();
        };

        Closing += (_, _) =>
        {
            FlushPendingIconSizeSave();
            if (_customSizeSaveTimer.IsEnabled)
            {
                _customSizeSaveTimer.Stop();
                ApplyCustomSizeCore();
            }
        };

        LoadCurrentSettings();
        ApplyActiveNavigationTab();
        _ = LoadLivePreviewSnapshotAsync();

        SourceInitialized += (_, _) =>
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            int dark = 1;
            _ = SettingsStore.NativeMethods.DwmSetWindowAttribute(
                hwnd,
                SettingsStore.NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE,
                ref dark,
                sizeof(int));

            _activateMsg = SettingsStore.NativeMethods.RegisterWindowMessageW(BringToFrontMessageName);
            HwndSource.FromHwnd(hwnd)?.AddHook(WndProc);
        };
    }

    // =========================================================================
    // CUSTOM WINDOW CHROME & NAVIGATION
    // =========================================================================

    private void OnTitleBarMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ToggleMaximizeRestore();
            return;
        }

        if (e.ButtonState == MouseButtonState.Pressed)
        {
            if (WindowState == WindowState.Maximized)
            {
                Point screenPos = PointToScreen(e.GetPosition(this));
                double relativeX = e.GetPosition(this).X / ActualWidth;
                WindowState = WindowState.Normal;
                Left = screenPos.X - (Width * relativeX);
                Top = screenPos.Y - 20;
            }

            try
            {
                DragMove();
            }
            catch
            {
                // Ignore drag cancellation if mouse button released early.
            }
        }
    }

    private void OnMinimizeWindowClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximizeWindowClick(object sender, RoutedEventArgs e) => ToggleMaximizeRestore();

    private void OnCloseWindowClick(object sender, RoutedEventArgs e) => Close();

    private void ToggleMaximizeRestore()
    {
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        if (RootFrameBorder is null || MaximizeGlyph is null)
        {
            return;
        }

        if (WindowState == WindowState.Maximized)
        {
            RootFrameBorder.Margin = new Thickness(0);
            RootFrameBorder.CornerRadius = new CornerRadius(0);
            MaximizeGlyph.Data = Geometry.Parse("M 0,2.5 H 7 V 9.5 H 0 Z M 2.5,0 H 9.5 V 7");
        }
        else
        {
            RootFrameBorder.Margin = new Thickness(10);
            RootFrameBorder.CornerRadius = new CornerRadius(14);
            MaximizeGlyph.Data = Geometry.Parse("M 0,0 L 9,0 L 9,9 L 0,9 Z");
        }
    }

    private void OnResizeGripDragDelta(object sender, DragDeltaEventArgs e)
    {
        if (WindowState == WindowState.Maximized)
        {
            return;
        }

        double nextWidth = Math.Max(MinWidth, ActualWidth + e.HorizontalChange);
        double nextHeight = Math.Max(MinHeight, ActualHeight + e.VerticalChange);
        Width = nextWidth;
        Height = nextHeight;
    }

    private void OnSidebarNavChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded)
        {
            return;
        }

        ApplyActiveNavigationTab();
        ContentScrollViewer?.ScrollToTop();
    }

    private void ApplyActiveNavigationTab()
    {
        if (LivePreviewCard is null || IconSizeCard is null || VisibilityCard is null ||
            DockLayoutCard is null || ShortcutsCard is null || AdvancedCard is null || AboutCard is null)
        {
            return;
        }

        bool isAppearance = NavAppearanceRadio.IsChecked == true;
        bool isLayout = NavLayoutRadio.IsChecked == true;
        bool isShortcuts = NavShortcutsRadio.IsChecked == true;
        bool isAdvanced = NavAdvancedRadio.IsChecked == true;
        bool isAbout = NavAboutRadio.IsChecked == true;

        LivePreviewCard.Visibility = (isAppearance || isLayout) ? Visibility.Visible : Visibility.Collapsed;
        IconSizeCard.Visibility = isAppearance ? Visibility.Visible : Visibility.Collapsed;
        VisibilityCard.Visibility = isAppearance ? Visibility.Visible : Visibility.Collapsed;
        DockLayoutCard.Visibility = (isAppearance || isLayout) ? Visibility.Visible : Visibility.Collapsed;
        ShortcutsCard.Visibility = isShortcuts ? Visibility.Visible : Visibility.Collapsed;
        AdvancedCard.Visibility = isAdvanced ? Visibility.Visible : Visibility.Collapsed;
        AboutCard.Visibility = isAbout ? Visibility.Visible : Visibility.Collapsed;

        if (isAppearance)
        {
            PageTitleText.Text = "Appearance & Icons";
            PageSubtitleText.Text = "Customize shortcut sizing, visibility, and dock behaviors.";
        }
        else if (isLayout)
        {
            PageTitleText.Text = "Dock & Grid Layout";
            PageSubtitleText.Text = "Switch between Floating Dock and Mini Desktop mode and fine-tune dimensions.";
        }
        else if (isShortcuts)
        {
            PageTitleText.Text = "Shortcuts & Search";
            PageSubtitleText.Text = "Configure your global summon hotkey and quick inline launcher search.";
        }
        else if (isAdvanced)
        {
            PageTitleText.Text = "Advanced Settings";
            PageSubtitleText.Text = "Manage Windows startup integration and desktop shortcut synchronization.";
        }
        else
        {
            PageTitleText.Text = "About & Docs";
            PageSubtitleText.Text = "Check for CleanSlate releases, inspect installation paths, and view project links.";
        }
    }

    // =========================================================================
    // AUTHENTIC LIVE DOCK PREVIEW
    // =========================================================================

    private static DropShadowEffect CreateFrozenLabelShadow()
    {
        var shadow = new DropShadowEffect
        {
            Color = Colors.Black,
            BlurRadius = 4,
            ShadowDepth = 1,
            Direction = 270,
            Opacity = 0.9
        };
        shadow.Freeze();
        return shadow;
    }

    private static SolidColorBrush CreateFrozenBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    private async Task LoadLivePreviewSnapshotAsync()
    {
        try
        {
            LivePreviewSnapshot snapshot = await Task.Run(() => _previewLoader.LoadSnapshot());
            _previewSnapshot = snapshot;
            if (snapshot.Wallpaper is not null)
            {
                PreviewWallpaperImage.Source = snapshot.Wallpaper;
            }
            if (snapshot.RecycleBinIcon is not null)
            {
                PreviewCornerRecycleBinImage.Source = snapshot.RecycleBinIcon;
            }

            RefreshLivePreview();
        }
        catch
        {
            // Keep preview responsive even if icon extraction fails.
        }
    }

    private void RefreshLivePreview()
    {
        if (PreviewDockFrame is null || PreviewItemsHost is null || PreviewMiniGridCanvas is null)
        {
            return;
        }

        int iconSize = Math.Clamp(_model.IconSize, 24, 96);
        bool showLabels = _model.ShowLabels;
        bool mini = _model.MiniDesktopMode;
        bool showSettings = _model.ShowSettingsButton;
        bool showCornerBin = _model.ShowCornerRecycleBin;

        ActiveProfileBadgeText.Text = mini ? "Active Mode: Mini Desktop" : "Active Mode: Floating Dock";

        double activeW = mini
            ? (_model.MiniDesktopWidth >= 300 ? _model.MiniDesktopWidth : Math.Round(SystemParameters.WorkArea.Width * 0.5))
            : _model.DockWidth;
        double activeH = mini
            ? (_model.MiniDesktopHeight >= 220 ? _model.MiniDesktopHeight : Math.Round(SystemParameters.WorkArea.Height * 0.5))
            : _model.DockHeight;

        PreviewDockFrame.Width = activeW;
        PreviewDockFrame.Height = activeH;
        PreviewCornerRecycleBin.Visibility = showCornerBin ? Visibility.Visible : Visibility.Collapsed;

        double tileW = Math.Max(78.0, iconSize + 40.0);
        double tileH = showLabels ? iconSize + 56.0 : iconSize + 24.0;
        double labelW = Math.Max(68.0, tileW - 10.0);
        double gapX = mini ? 8.0 : 6.0;
        double gapY = 6.0;
        double stepX = tileW + gapX;
        double stepY = tileH + gapY;

        double usableH = showCornerBin ? Math.Max(tileH, activeH - 28.0 - 38.0) : Math.Max(tileH, activeH - 28.0);
        double usableW = Math.Max(tileW, activeW - 28.0);
        (int cols, int rows) = CalculateGridSize(activeW, activeH, iconSize, showLabels, mini);
        int visibleRows = Math.Max(1, (int)Math.Floor((usableH + gapY + 0.5) / stepY));
        PreviewGridInfoText.Text = $"{cols} × {rows} grid · {Math.Round(activeW)} × {Math.Round(activeH)} px";

        // Build effective list matching real CleanSlate SyncSettingsDockItem behavior
        var effectiveItems = new List<PreviewDockItemData>();
        PreviewDockItemData? savedSettingsItem = null;
        if (_previewSnapshot is not null)
        {
            foreach (PreviewDockItemData item in _previewSnapshot.Items)
            {
                if (item.IsSettingsItem)
                {
                    savedSettingsItem = item;
                    continue;
                }
                effectiveItems.Add(item);
            }
        }

        if (showSettings)
        {
            effectiveItems.Add(savedSettingsItem ?? new PreviewDockItemData(
                Id: LivePreviewLoader.SpecialSettingsId,
                Name: "Settings",
                Path: "cleanslate://settings",
                IconPath: null,
                GridCol: null,
                GridRow: null,
                IsSettingsItem: true,
                Icon: _previewSnapshot?.SettingsIcon));
        }

        // Mini Desktop subtle grid cell outlines
        PreviewMiniGridCanvas.Children.Clear();
        if (mini)
        {
            PreviewMiniGridCanvas.Visibility = Visibility.Visible;
            PreviewMiniGridCanvas.Width = usableW;
            PreviewMiniGridCanvas.Height = usableH;
            int drawRows = Math.Min(visibleRows, 8);
            int drawCols = Math.Min(cols, 14);
            for (int r = 0; r < drawRows; r++)
            {
                for (int c = 0; c < drawCols; c++)
                {
                    var cell = new Border
                    {
                        Width = tileW,
                        Height = tileH,
                        CornerRadius = new CornerRadius(10),
                        BorderBrush = PreviewGridCellBorderBrush,
                        BorderThickness = new Thickness(1),
                        Background = Brushes.Transparent
                    };
                    Canvas.SetLeft(cell, c * stepX);
                    Canvas.SetTop(cell, r * stepY);
                    PreviewMiniGridCanvas.Children.Add(cell);
                }
            }
        }
        else
        {
            PreviewMiniGridCanvas.Visibility = Visibility.Collapsed;
        }

        // Render real dock tiles at exact CleanSlate coordinates
        PreviewItemsHost.Children.Clear();
        PreviewItemsHost.Width = usableW;
        PreviewItemsHost.Height = usableH;

        if (mini)
        {
            var occupied = new HashSet<(int Col, int Row)>();
            int nextCol = 0;
            int nextRow = 0;

            foreach (PreviewDockItemData item in effectiveItems)
            {
                int targetCol;
                int targetRow;
                if (item.GridCol is int gc && gc >= 0 && gc < cols &&
                    item.GridRow is int gr && gr >= 0 && gr < visibleRows &&
                    occupied.Add((gc, gr)))
                {
                    targetCol = gc;
                    targetRow = gr;
                }
                else
                {
                    while (nextRow < visibleRows && occupied.Contains((nextCol, nextRow)))
                    {
                        nextCol++;
                        if (nextCol >= cols)
                        {
                            nextCol = 0;
                            nextRow++;
                        }
                    }

                    if (nextRow >= visibleRows)
                    {
                        continue;
                    }

                    targetCol = nextCol;
                    targetRow = nextRow;
                    occupied.Add((targetCol, targetRow));
                }

                UIElement tile = BuildPreviewTile(item, iconSize, tileW, tileH, labelW, showLabels);
                Canvas.SetLeft(tile, targetCol * stepX);
                Canvas.SetTop(tile, targetRow * stepY);
                PreviewItemsHost.Children.Add(tile);
            }
        }
        else
        {
            int maxVisible = cols * visibleRows;
            int count = Math.Min(effectiveItems.Count, maxVisible);
            for (int i = 0; i < count; i++)
            {
                int col = i % cols;
                int row = i / cols;
                UIElement tile = BuildPreviewTile(effectiveItems[i], iconSize, tileW, tileH, labelW, showLabels);
                Canvas.SetLeft(tile, (col * stepX) + 3.0);
                Canvas.SetTop(tile, (row * stepY) + 3.0);
                PreviewItemsHost.Children.Add(tile);
            }
        }
    }

    private static UIElement BuildPreviewTile(
        PreviewDockItemData item,
        int iconSize,
        double tileW,
        double tileH,
        double labelW,
        bool showLabels)
    {
        var stack = new StackPanel
        {
            Orientation = Orientation.Vertical,
            HorizontalAlignment = HorizontalAlignment.Center
        };

        if (item.Icon is not null)
        {
            var img = new Image
            {
                Source = item.Icon,
                Width = iconSize,
                Height = iconSize,
                Stretch = Stretch.Uniform,
                StretchDirection = StretchDirection.Both,
                Margin = new Thickness(0, 0, 0, 6),
                SnapsToDevicePixels = true
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            stack.Children.Add(img);
        }
        else
        {
            var fallback = new Border
            {
                Width = iconSize,
                Height = iconSize,
                CornerRadius = new CornerRadius(10),
                Background = PreviewPlaceholderBg,
                BorderBrush = PreviewPlaceholderBorder,
                BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 0, 0, 6)
            };
            stack.Children.Add(fallback);
        }

        if (showLabels)
        {
            var label = new TextBlock
            {
                Text = item.Name,
                FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
                FontSize = 12,
                Foreground = PreviewLabelBrush,
                TextAlignment = TextAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 14.5,
                MaxHeight = 29,
                Width = labelW,
                Effect = PreviewLabelShadow
            };
            TextOptions.SetTextFormattingMode(label, TextFormattingMode.Display);
            stack.Children.Add(label);
        }

        return new Border
        {
            Width = tileW,
            Height = tileH,
            Padding = new Thickness(6, 8, 6, 8),
            Background = Brushes.Transparent,
            Child = stack
        };
    }

    // =========================================================================
    // SETTINGS LOAD / SAVE / INTERACTIONS
    // =========================================================================

    private void LoadCurrentSettings()
    {
        _isInitializing = true;
        try
        {
            _model = _store.Load();
            ShowSettingsButtonToggle.IsChecked = _model.ShowSettingsButton;
            MiniDesktopToggle.IsChecked = _model.MiniDesktopMode;
            ShowLabelsToggle.IsChecked = _model.ShowLabels;
            ShowCornerRecycleBinToggle.IsChecked = _model.ShowCornerRecycleBin;
            IconSizeSlider.Value = Math.Clamp(_model.IconSize, 24, 96);
            IconSizeValueText.Text = $"{_model.IconSize} px";
            EnableSearchToggle.IsChecked = _model.EnableSearch;
            LaunchOnStartupToggle.IsChecked = _model.AutoLaunchOnStartup;
            RefreshDockSizeUi();
            RefreshShortcutButtonsUi();
            RefreshLivePreview();
        }
        finally
        {
            _isInitializing = false;
        }
    }

    private void RefreshDockSizeUi()
    {
        DockSizeCard.IsEnabled = true;
        DockSizeCard.Opacity = 1.0;

        double workW = SystemParameters.WorkArea.Width;
        double workH = SystemParameters.WorkArea.Height;
        double defaultMiniW = Math.Round(workW * 0.5);
        double defaultMiniH = Math.Round(workH * 0.5);
        double largeMiniW = Math.Clamp(Math.Round(workW * 0.65), 800.0, workW - 48.0);
        double largeMiniH = Math.Clamp(Math.Round(workH * 0.65), 520.0, workH - 48.0);

        if (_model.MiniDesktopMode)
        {
            double curW = _model.MiniDesktopWidth >= 300 ? _model.MiniDesktopWidth : defaultMiniW;
            double curH = _model.MiniDesktopHeight >= 220 ? _model.MiniDesktopHeight : defaultMiniH;

            HighlightDockPreset(DockSizeSmallButton, 680, 440, curW, curH);
            bool isDefault = (_model.MiniDesktopWidth < 300 && _model.MiniDesktopHeight < 220) ||
                             (Math.Abs(curW - defaultMiniW) < 10 && Math.Abs(curH - defaultMiniH) < 10);
            SetPresetSelected(DockSizeDefaultButton, isDefault);
            HighlightDockPreset(DockSizeLargeButton, largeMiniW, largeMiniH, curW, curH);
        }
        else
        {
            double curW = _model.DockWidth;
            double curH = _model.DockHeight;

            HighlightDockPreset(DockSizeSmallButton, 440, 320, curW, curH);
            HighlightDockPreset(DockSizeDefaultButton, 520, 360, curW, curH);
            HighlightDockPreset(DockSizeLargeButton, 680, 440, curW, curH);
        }

        UpdateCustomSizeTextBoxes();
        RefreshLivePreview();
    }

    private void UpdateCustomSizeTextBoxes()
    {
        if (_isUpdatingCustomSizeUi || CustomColsTextBox is null || CustomRowsTextBox is null ||
            CustomWidthTextBox is null || CustomHeightTextBox is null)
        {
            return;
        }

        double activeW;
        double activeH;
        if (_model.MiniDesktopMode)
        {
            activeW = _model.MiniDesktopWidth >= 300
                ? _model.MiniDesktopWidth
                : Math.Round(SystemParameters.WorkArea.Width * 0.5);
            activeH = _model.MiniDesktopHeight >= 220
                ? _model.MiniDesktopHeight
                : Math.Round(SystemParameters.WorkArea.Height * 0.5);
        }
        else
        {
            activeW = _model.DockWidth;
            activeH = _model.DockHeight;
        }

        _isUpdatingCustomSizeUi = true;
        try
        {
            (int cols, int rows) = CalculateGridSize(
                activeW, activeH, _model.IconSize, _model.ShowLabels, _model.MiniDesktopMode);

            CustomColsTextBox.Text = cols.ToString();
            CustomRowsTextBox.Text = rows.ToString();
            CustomWidthTextBox.Text = Math.Round(activeW).ToString(CultureInfo.InvariantCulture);
            CustomHeightTextBox.Text = Math.Round(activeH).ToString(CultureInfo.InvariantCulture);
        }
        finally
        {
            _isUpdatingCustomSizeUi = false;
        }
    }

    private static (int Cols, int Rows) CalculateGridSize(
        double width, double height, int iconSize, bool showLabels, bool isMiniDesktop)
    {
        double tileW = Math.Max(78.0, iconSize + 40.0);
        double tileH = showLabels ? iconSize + 56.0 : iconSize + 24.0;
        double contentW = Math.Max(tileW, width - 28.0);
        double contentH = Math.Max(tileH, height - 28.0);

        double gapX = isMiniDesktop ? 8.0 : 6.0;
        double gapY = isMiniDesktop ? 6.0 : 6.0;
        double stepX = tileW + gapX;
        double stepY = tileH + gapY;

        int cols = Math.Max(1, (int)Math.Floor((contentW + gapX + 0.5) / stepX));
        int rows = Math.Max(1, (int)Math.Floor((contentH + gapY + 0.5) / stepY));

        return (cols, rows);
    }

    private static (double Width, double Height) CalculateDimensions(
        int cols, int rows, int iconSize, bool showLabels, bool isMiniDesktop)
    {
        double tileW = Math.Max(78.0, iconSize + 40.0);
        double tileH = showLabels ? iconSize + 56.0 : iconSize + 24.0;

        double gapX = isMiniDesktop ? 8.0 : 6.0;
        double gapY = isMiniDesktop ? 6.0 : 6.0;

        double contentW = (cols * tileW) + ((cols - 1) * gapX);
        double contentH = (rows * tileH) + ((rows - 1) * gapY);

        return (Math.Max(300.0, contentW + 28.0), Math.Max(220.0, contentH + 28.0));
    }

    private static void SetPresetSelected(Button btn, bool selected)
    {
        if (selected)
        {
            btn.Background = new SolidColorBrush(Color.FromRgb(0x19, 0x35, 0x4E));
            btn.BorderBrush = new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8));
            btn.Foreground = new SolidColorBrush(Color.FromRgb(0xF0, 0xF9, 0xFF));
            btn.FontWeight = FontWeights.SemiBold;
        }
        else
        {
            btn.ClearValue(BackgroundProperty);
            btn.ClearValue(BorderBrushProperty);
            btn.ClearValue(ForegroundProperty);
            btn.ClearValue(FontWeightProperty);
        }
    }

    private static void HighlightDockPreset(Button btn, double presetW, double presetH, double currentW, double currentH)
    {
        bool selected = Math.Abs(currentW - presetW) < 8 && Math.Abs(currentH - presetH) < 8;
        SetPresetSelected(btn, selected);
    }

    private void RefreshShortcutButtonsUi()
    {
        string searchNormalized = KeybindHelper.Normalize(_model.SearchShortcut);
        _model.SearchShortcut = searchNormalized;
        UpdateShortcutButtonVisual(SearchShortcutButton, _captureTarget == ShortcutCaptureTarget.Search, searchNormalized);
        ResetSearchShortcutButton.Visibility =
            string.Equals(searchNormalized, KeybindHelper.DefaultSearchShortcut, StringComparison.Ordinal)
                ? Visibility.Collapsed
                : Visibility.Visible;

        SearchKeybindCard.IsEnabled = _model.EnableSearch;
        SearchKeybindCard.Opacity = _model.EnableSearch ? 1.0 : 0.45;

        string summonNormalized = KeybindHelper.NormalizeSummonShortcut(_model.SummonShortcut);
        _model.SummonShortcut = summonNormalized;
        UpdateShortcutButtonVisual(
            SummonShortcutButton,
            _captureTarget == ShortcutCaptureTarget.Summon,
            string.IsNullOrEmpty(summonNormalized) ? "Off" : summonNormalized);
        ClearSummonShortcutButton.Visibility =
            string.IsNullOrEmpty(summonNormalized) ? Visibility.Collapsed : Visibility.Visible;
        ResetSummonShortcutButton.Visibility =
            string.Equals(summonNormalized, KeybindHelper.DefaultSummonShortcut, StringComparison.Ordinal)
                ? Visibility.Collapsed
                : Visibility.Visible;
    }

    private static void UpdateShortcutButtonVisual(Button button, bool isCapturing, string displayText)
    {
        if (isCapturing)
        {
            button.Content = "Press key...";
            button.BorderBrush = new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8));
            button.Foreground = new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8));
        }
        else
        {
            button.Content = displayText;
            button.ClearValue(BorderBrushProperty);
            button.ClearValue(ForegroundProperty);
        }
    }

    private void OnSearchShortcutButtonClick(object sender, RoutedEventArgs e)
    {
        _captureTarget = _captureTarget == ShortcutCaptureTarget.Search
            ? ShortcutCaptureTarget.None
            : ShortcutCaptureTarget.Search;
        RefreshShortcutButtonsUi();
    }

    private void OnResetSearchShortcutClick(object sender, RoutedEventArgs e)
    {
        _captureTarget = ShortcutCaptureTarget.None;
        _model.SearchShortcut = KeybindHelper.DefaultSearchShortcut;
        _store.Save(_model);
        _store.NotifyRunningCleanSlate();
        RefreshShortcutButtonsUi();
    }

    private void OnSummonShortcutButtonClick(object sender, RoutedEventArgs e)
    {
        _captureTarget = _captureTarget == ShortcutCaptureTarget.Summon
            ? ShortcutCaptureTarget.None
            : ShortcutCaptureTarget.Summon;
        RefreshShortcutButtonsUi();
    }

    private void OnClearSummonShortcutClick(object sender, RoutedEventArgs e)
    {
        _captureTarget = ShortcutCaptureTarget.None;
        _model.SummonShortcut = string.Empty;
        _store.Save(_model);
        _store.NotifyRunningCleanSlate();
        RefreshShortcutButtonsUi();
    }

    private void OnResetSummonShortcutClick(object sender, RoutedEventArgs e)
    {
        _captureTarget = ShortcutCaptureTarget.None;
        _model.SummonShortcut = KeybindHelper.DefaultSummonShortcut;
        _store.Save(_model);
        _store.NotifyRunningCleanSlate();
        RefreshShortcutButtonsUi();
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        if (_captureTarget != ShortcutCaptureTarget.None)
        {
            _captureTarget = ShortcutCaptureTarget.None;
            RefreshShortcutButtonsUi();
        }
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_captureTarget == ShortcutCaptureTarget.None)
        {
            return;
        }

        Key actualKey = e.Key == Key.System ? e.SystemKey : e.Key;
        Button activeButton = _captureTarget == ShortcutCaptureTarget.Summon
            ? SummonShortcutButton
            : SearchShortcutButton;

        if (actualKey == Key.Escape)
        {
            _captureTarget = ShortcutCaptureTarget.None;
            RefreshShortcutButtonsUi();
            e.Handled = true;
            return;
        }

        if (KeybindHelper.IsModifierKey(actualKey))
        {
            string liveMods = FormatLiveModifierHint(e.KeyboardDevice.Modifiers);
            if (!string.IsNullOrEmpty(liveMods))
            {
                activeButton.Content = liveMods;
            }
            e.Handled = true;
            return;
        }

        if (KeybindHelper.IsDisallowedCaptureKey(actualKey))
        {
            e.Handled = true;
            return;
        }

        string formatted = KeybindHelper.Format(actualKey, e.KeyboardDevice.Modifiers);
        if (_captureTarget == ShortcutCaptureTarget.Summon)
        {
            if (!KeybindHelper.TryParseGlobalHotKey(formatted, out _, out _))
            {
                activeButton.Content = "Add Ctrl/Alt/Shift...";
                e.Handled = true;
                return;
            }
            _model.SummonShortcut = formatted;
        }
        else
        {
            _model.SearchShortcut = formatted;
        }

        _captureTarget = ShortcutCaptureTarget.None;
        _store.Save(_model);
        _store.NotifyRunningCleanSlate();
        RefreshShortcutButtonsUi();
        e.Handled = true;
    }

    private static string FormatLiveModifierHint(ModifierKeys mods)
    {
        var list = new List<string>(4);
        if (mods.HasFlag(ModifierKeys.Control)) list.Add("Ctrl");
        if (mods.HasFlag(ModifierKeys.Alt)) list.Add("Alt");
        if (mods.HasFlag(ModifierKeys.Shift)) list.Add("Shift");
        if (mods.HasFlag(ModifierKeys.Windows)) list.Add("Win");
        return list.Count > 0 ? string.Join("+", list) + "+..." : "Press key...";
    }

    private void OnIconSizeSliderValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (IconSizeValueText is null)
        {
            return;
        }

        int size = (int)Math.Round(e.NewValue);
        IconSizeValueText.Text = $"{size} px";

        if (_isInitializing)
        {
            return;
        }

        _model.IconSize = Math.Clamp(size, 24, 96);
        UpdateCustomSizeTextBoxes();
        RefreshLivePreview();
        _iconSizeSaveTimer.Stop();
        _iconSizeSaveTimer.Start();
    }

    private void OnIconSizeStepDownClick(object sender, RoutedEventArgs e)
    {
        IconSizeSlider.Value = Math.Max(IconSizeSlider.Minimum, IconSizeSlider.Value - 4);
    }

    private void OnIconSizeStepUpClick(object sender, RoutedEventArgs e)
    {
        IconSizeSlider.Value = Math.Min(IconSizeSlider.Maximum, IconSizeSlider.Value + 4);
    }

    private void OnColsStepUpClick(object sender, RoutedEventArgs e) => StepGridInput(CustomColsTextBox, +1);

    private void OnColsStepDownClick(object sender, RoutedEventArgs e) => StepGridInput(CustomColsTextBox, -1);

    private void OnRowsStepUpClick(object sender, RoutedEventArgs e) => StepGridInput(CustomRowsTextBox, +1);

    private void OnRowsStepDownClick(object sender, RoutedEventArgs e) => StepGridInput(CustomRowsTextBox, -1);

    private void StepGridInput(TextBox target, int delta)
    {
        if (!int.TryParse(target.Text.Trim(), out int current))
        {
            current = 4;
        }

        int next = Math.Clamp(current + delta, 1, 20);
        target.Text = next.ToString(CultureInfo.InvariantCulture);
        _lastCustomEditSource = CustomEditSource.ColsRows;
        _customSizeSaveTimer.Stop();
        ApplyCustomSizeCore();
    }

    private void OnCustomColsRowsTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isInitializing || _isUpdatingCustomSizeUi)
        {
            return;
        }

        _lastCustomEditSource = CustomEditSource.ColsRows;

        if (int.TryParse(CustomColsTextBox.Text.Trim(), out int cols) && cols >= 1 &&
            int.TryParse(CustomRowsTextBox.Text.Trim(), out int rows) && rows >= 1)
        {
            _isUpdatingCustomSizeUi = true;
            try
            {
                (double w, double h) = CalculateDimensions(
                    cols, rows, _model.IconSize, _model.ShowLabels, _model.MiniDesktopMode);
                CustomWidthTextBox.Text = Math.Round(w).ToString(CultureInfo.InvariantCulture);
                CustomHeightTextBox.Text = Math.Round(h).ToString(CultureInfo.InvariantCulture);
            }
            finally
            {
                _isUpdatingCustomSizeUi = false;
            }

            _customSizeSaveTimer?.Stop();
            _customSizeSaveTimer?.Start();
        }
    }

    private void OnCustomWidthHeightTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isInitializing || _isUpdatingCustomSizeUi)
        {
            return;
        }

        _lastCustomEditSource = CustomEditSource.Dimensions;

        if (double.TryParse(CustomWidthTextBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double w) && w >= 200 &&
            double.TryParse(CustomHeightTextBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double h) && h >= 150)
        {
            _isUpdatingCustomSizeUi = true;
            try
            {
                (int cols, int rows) = CalculateGridSize(
                    w, h, _model.IconSize, _model.ShowLabels, _model.MiniDesktopMode);
                CustomColsTextBox.Text = cols.ToString();
                CustomRowsTextBox.Text = rows.ToString();
            }
            finally
            {
                _isUpdatingCustomSizeUi = false;
            }

            _customSizeSaveTimer?.Stop();
            _customSizeSaveTimer?.Start();
        }
    }

    private void OnCustomInputPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _customSizeSaveTimer?.Stop();
            ApplyCustomSizeCore();
            e.Handled = true;
        }
    }

    private void OnCustomInputLostFocus(object sender, RoutedEventArgs e)
    {
        _customSizeSaveTimer?.Stop();
        ApplyCustomSizeCore();
    }

    private void OnApplyCustomSizeClick(object sender, RoutedEventArgs e)
    {
        _customSizeSaveTimer?.Stop();
        ApplyCustomSizeCore();
    }

    private void ApplyCustomSizeCore()
    {
        if (_isInitializing)
        {
            return;
        }

        double activeW = _model.MiniDesktopMode
            ? (_model.MiniDesktopWidth >= 300 ? _model.MiniDesktopWidth : Math.Round(SystemParameters.WorkArea.Width * 0.5))
            : _model.DockWidth;
        double activeH = _model.MiniDesktopMode
            ? (_model.MiniDesktopHeight >= 220 ? _model.MiniDesktopHeight : Math.Round(SystemParameters.WorkArea.Height * 0.5))
            : _model.DockHeight;

        double targetW = activeW;
        double targetH = activeH;

        int cols = 0;
        int rows = 0;
        bool hasValidColsRows = int.TryParse(CustomColsTextBox.Text.Trim(), out cols) && cols >= 1 &&
                                int.TryParse(CustomRowsTextBox.Text.Trim(), out rows) && rows >= 1;

        double w = 0;
        double h = 0;
        bool hasValidDimensions = double.TryParse(CustomWidthTextBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out w) && w >= 200 &&
                                  double.TryParse(CustomHeightTextBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out h) && h >= 150;

        if (_lastCustomEditSource == CustomEditSource.ColsRows && hasValidColsRows)
        {
            (targetW, targetH) = CalculateDimensions(
                cols, rows, _model.IconSize, _model.ShowLabels, _model.MiniDesktopMode);
        }
        else if (hasValidDimensions)
        {
            targetW = Math.Max(300.0, w);
            targetH = Math.Max(220.0, h);
        }
        else if (hasValidColsRows)
        {
            (targetW, targetH) = CalculateDimensions(
                cols, rows, _model.IconSize, _model.ShowLabels, _model.MiniDesktopMode);
        }
        else
        {
            return;
        }

        if (_model.MiniDesktopMode)
        {
            _model.MiniDesktopWidth = targetW;
            _model.MiniDesktopHeight = targetH;
        }
        else
        {
            _model.DockWidth = targetW;
            _model.DockHeight = targetH;
        }

        _store.Save(_model);
        _store.NotifyRunningCleanSlate();
        RefreshDockSizeUi();
    }

    private void OnDockSizePresetClick(object sender, RoutedEventArgs e)
    {
        if (_isInitializing || sender is not Button btn)
        {
            return;
        }

        double workW = SystemParameters.WorkArea.Width;
        double workH = SystemParameters.WorkArea.Height;

        if (_model.MiniDesktopMode)
        {
            if (ReferenceEquals(btn, DockSizeSmallButton))
            {
                _model.MiniDesktopWidth = 680;
                _model.MiniDesktopHeight = 440;
            }
            else if (ReferenceEquals(btn, DockSizeDefaultButton))
            {
                _model.MiniDesktopWidth = 0;
                _model.MiniDesktopHeight = 0;
            }
            else if (ReferenceEquals(btn, DockSizeLargeButton))
            {
                _model.MiniDesktopWidth = Math.Clamp(Math.Round(workW * 0.65), 800.0, workW - 48.0);
                _model.MiniDesktopHeight = Math.Clamp(Math.Round(workH * 0.65), 520.0, workH - 48.0);
            }
        }
        else
        {
            if (btn.Tag is string tag)
            {
                string[] parts = tag.Split(',');
                if (parts.Length == 2 &&
                    double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double w) &&
                    double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double h))
                {
                    _model.DockWidth = w;
                    _model.DockHeight = h;
                }
            }
        }

        RefreshDockSizeUi();
        _store.Save(_model);
        _store.NotifyRunningCleanSlate();
    }

    private void OnSettingToggled(object sender, RoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        _model.ShowBackground = false;
        _model.ShowSettingsButton = ShowSettingsButtonToggle.IsChecked == true;
        _model.MiniDesktopMode = MiniDesktopToggle.IsChecked == true;
        _model.ShowLabels = ShowLabelsToggle.IsChecked == true;
        _model.ShowCornerRecycleBin = ShowCornerRecycleBinToggle.IsChecked == true;
        _model.EnableSearch = EnableSearchToggle.IsChecked == true;
        if (!_model.EnableSearch && _captureTarget == ShortcutCaptureTarget.Search)
        {
            _captureTarget = ShortcutCaptureTarget.None;
        }
        RefreshDockSizeUi();
        RefreshShortcutButtonsUi();
        RefreshLivePreview();
        _store.Save(_model);
        _store.NotifyRunningCleanSlate();
    }

    private void OnStartupToggled(object sender, RoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        bool enabled = LaunchOnStartupToggle.IsChecked == true;
        _model.AutoLaunchOnStartup = enabled;
        _store.SetWindowsStartup(enabled);
        _store.Save(_model);
    }

    private async void OnTransferDesktopToDockClick(object sender, RoutedEventArgs e)
    {
        TransferIconsButton.IsEnabled = false;
        TransferStatusText.Text = "Transferring desktop shortcuts and files into app dock...";
        TransferStatusText.Foreground = new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8));

        try
        {
            TransferDockResult result = await Task.Run(() => _store.TransferAllDesktopIconsToDock(_model));
            string itemNoun = result.TransferredCount == 1 ? "item" : "items";
            if (result.TransferredCount > 0)
            {
                TransferStatusText.Text = $"Transferred {result.TransferredCount} {itemNoun} back into the app dock.";
                TransferStatusText.Foreground = new SolidColorBrush(Color.FromRgb(0x4A, 0xDE, 0x80));
            }
            else
            {
                TransferStatusText.Text = "All desktop shortcuts are already managed in the app dock.";
                TransferStatusText.Foreground = new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8));
            }
        }
        catch (Exception ex)
        {
            TransferStatusText.Text = $"Transfer failed: {ex.Message}";
            TransferStatusText.Foreground = new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71));
        }
        finally
        {
            TransferIconsButton.IsEnabled = true;
        }
    }

    private async void OnResetDesktopIconsClick(object sender, RoutedEventArgs e)
    {
        RestoreIconsButton.IsEnabled = false;
        RestoreStatusText.Text = "Restoring icons and original desktop positions...";
        RestoreStatusText.Foreground = new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8));

        RestoreDesktopResult result;
        try
        {
            result = await Task.Run(() => _store.RestoreAllDesktopIcons(_model));
        }
        finally
        {
            RestoreIconsButton.IsEnabled = true;
        }

        string itemNoun = result.RestoredCount == 1 ? "item" : "items";
        RestoreStatusText.Text = result.SkippedCount > 0
            ? $"Restored {result.RestoredCount} {itemNoun} & Recycle Bin ({result.SkippedCount} locked skipped)."
            : result.AutoArrangeEnabled
                ? $"Restored {result.RestoredCount} {itemNoun} & Recycle Bin (Windows Auto-Arrange is enabled)."
                : result.PositionsRestoredCount > 0
                    ? $"Restored {result.RestoredCount} {itemNoun} & Recycle Bin to their original positions."
                    : $"Restored {result.RestoredCount} {itemNoun} & Recycle Bin onto your desktop.";
        RestoreStatusText.Foreground = new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8));
    }

    private async void OnCheckForUpdatesClick(object sender, RoutedEventArgs e)
    {
        CheckUpdatesButton.IsEnabled = false;
        InstallUpdateButton.Visibility = Visibility.Collapsed;
        _pendingUpdate = null;
        UpdateStatusText.Text = $"Checking GitHub Releases (current: {UpdateCheckerService.CurrentVersionTag})...";
        UpdateStatusText.Foreground = new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8));

        try
        {
            UpdateCheckResult result = await _updater.CheckForUpdatesAsync();
            if (!result.IsUpdateAvailable)
            {
                UpdateStatusText.Text = $"You are up to date ({result.CurrentTag}).";
                UpdateStatusText.Foreground = new SolidColorBrush(Color.FromRgb(0x4A, 0xDE, 0x80));
                return;
            }

            if (string.IsNullOrWhiteSpace(result.DownloadUrl))
            {
                UpdateStatusText.Text = $"Release {result.LatestTag} found, but CleanSlate-Setup.exe is not attached yet.";
                UpdateStatusText.Foreground = new SolidColorBrush(Color.FromRgb(0xFB, 0xBF, 0x24));
                return;
            }

            _pendingUpdate = result;
            double sizeMb = result.AssetSizeBytes > 0 ? result.AssetSizeBytes / (1024.0 * 1024.0) : 0;
            string sizeSuffix = sizeMb > 0 ? $" ({sizeMb:0.0} MB)" : string.Empty;
            UpdateStatusText.Text = $"Update available: {result.LatestTag}{sizeSuffix}. Click Install Update to upgrade automatically.";
            UpdateStatusText.Foreground = new SolidColorBrush(Color.FromRgb(0x4A, 0xDE, 0x80));
            InstallUpdateButton.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            UpdateStatusText.Text = $"Update check failed: {ex.Message}";
            UpdateStatusText.Foreground = new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71));
        }
        finally
        {
            CheckUpdatesButton.IsEnabled = true;
        }
    }

    private async void OnInstallUpdateClick(object sender, RoutedEventArgs e)
    {
        if (_pendingUpdate?.DownloadUrl is not string downloadUrl)
        {
            return;
        }

        CheckUpdatesButton.IsEnabled = false;
        InstallUpdateButton.IsEnabled = false;
        UpdateStatusText.Text = $"Downloading {_pendingUpdate.LatestTag}...";
        UpdateStatusText.Foreground = new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8));

        Progress<double> progress = new(percent =>
        {
            UpdateStatusText.Text = $"Downloading {_pendingUpdate.LatestTag}... {percent:0}%";
        });

        try
        {
            await _updater.DownloadAndInstallAsync(downloadUrl, progress);
            UpdateStatusText.Text = "Installing update and restarting CleanSlate...";
            UpdateStatusText.Foreground = new SolidColorBrush(Color.FromRgb(0x4A, 0xDE, 0x80));
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            UpdateStatusText.Text = $"Update failed: {ex.Message}";
            UpdateStatusText.Foreground = new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71));
            CheckUpdatesButton.IsEnabled = true;
            InstallUpdateButton.IsEnabled = true;
        }
    }

    private void OnOpenGitHubClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "https://github.com/Satsugingg/CleanSlate",
                UseShellExecute = true
            });
        }
        catch
        {
            // Ignore browser launch failures.
        }
    }

    private void OnOpenInstallFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            string dir = AppContext.BaseDirectory;
            if (Directory.Exists(dir))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = dir,
                    UseShellExecute = true
                });
            }
        }
        catch
        {
            // Ignore explorer launch failures.
        }
    }

    public void FlushPendingIconSizeSave()
    {
        if (!_iconSizeSaveTimer.IsEnabled)
        {
            return;
        }

        _iconSizeSaveTimer.Stop();
        _store.Save(_model);
        _store.NotifyRunningCleanSlate();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_activateMsg != 0 && (uint)msg == _activateMsg)
        {
            if (_captureTarget == ShortcutCaptureTarget.None)
            {
                LoadCurrentSettings();
                _ = LoadLivePreviewSnapshotAsync();
            }

            if (WindowState == WindowState.Minimized)
            {
                WindowState = WindowState.Normal;
            }
            SettingsStore.NativeMethods.SetForegroundWindow(hwnd);
            Activate();
            handled = true;
        }

        return IntPtr.Zero;
    }
}
