using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Wpf.Ui.Controls;

using LiveCaptionsTranslator.apis;
using LiveCaptionsTranslator.models;
using LiveCaptionsTranslator.utils;
using LiveCaptionsTranslator.Utils;
using Button = Wpf.Ui.Controls.Button;
using Color = System.Windows.Media.Color;
using ColorEnum = LiveCaptionsTranslator.Utils.Color;
using TextBlock = System.Windows.Controls.TextBlock;

namespace LiveCaptionsTranslator
{
    public partial class OverlayWindow : Window
    {
        private readonly Dictionary<ColorEnum, SolidColorBrush> colorMap = new()
        {
            {ColorEnum.White, Brushes.White},
            {ColorEnum.Yellow, Brushes.Yellow},
            {ColorEnum.LimeGreen, Brushes.LimeGreen},
            {ColorEnum.Aqua, Brushes.Aqua},
            {ColorEnum.Blue, Brushes.Blue},
            {ColorEnum.DeepPink, Brushes.DeepPink},
            {ColorEnum.Red, Brushes.Red},
            {ColorEnum.Black, Brushes.Black},
        };
        private CaptionVisible onlyMode = CaptionVisible.Both;

        public CaptionVisible OnlyMode
        {
            get => onlyMode;
            set
            {
                onlyMode = value;
                ResizeForOnlyMode();
                RenderStackedBilingualLines();
            }
        }
        public CaptionLocation SwitchMode { get; set; } = CaptionLocation.TranslationTop;

        public OverlayWindow()
        {
            InitializeComponent();
            DataContext = Translator.Caption;

            Loaded += (s, e) =>
            {
                Translator.Caption.PropertyChanged += TranslatedChanged;
                Translator.Setting.PropertyChanged += SettingChanged;
                Translator.Setting.OverlayWindow.PropertyChanged += OverlayStyleChanged;
                RefreshLayoutMode();
                ApplyAllVisualStyles();
                UpdateRegionButtonsState();
            };
            Unloaded += (s, e) =>
            {
                Translator.Caption.PropertyChanged -= TranslatedChanged;
                Translator.Setting.PropertyChanged -= SettingChanged;
                Translator.Setting.OverlayWindow.PropertyChanged -= OverlayStyleChanged;
            };

            ApplyAllVisualStyles();
            RefreshLayoutMode();
            UpdateRegionButtonsState();
        }

        private bool UseStackedMode => Translator.Setting?.IsEnhancedDirectMode == true;

        private void SettingChanged(object? sender, PropertyChangedEventArgs e)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                RefreshLayoutMode();
                RenderStackedBilingualLines();
                UpdateRegionButtonsState();
            }), DispatcherPriority.Background);
        }

        private void OverlayStyleChanged(object? sender, PropertyChangedEventArgs e)
        {
            Dispatcher.BeginInvoke(new Action(ApplyAllVisualStyles), DispatcherPriority.Background);
        }

        private void ApplyAllVisualStyles()
        {
            var st = Translator.Setting.OverlayWindow;
            var solidBrush = colorMap[st.FontColor];
            var zhFont = OverlayStyleHelper.BuildFontFamily(st.FontFamily, forJapaneseOriginal: false);
            var jpFont = OverlayStyleHelper.BuildFontFamily(st.FontFamily, forJapaneseOriginal: true);
            var strokeBrush = OverlayStyleHelper.CreateSmartStrokeBrush(st, solidBrush);

            OriginalCaption.FontFamily = jpFont;
            TranslatedCaption.FontFamily = zhFont;
            OriginalCaption.FontWeight = st.FontBold == Utils.FontBold.Both ? FontWeights.Bold : FontWeights.Regular;
            TranslatedCaption.FontWeight = st.FontBold >= Utils.FontBold.TranslationOnly ? FontWeights.Bold : FontWeights.Regular;

            OriginalCaptionDecorator.Stroke = strokeBrush;
            TranslatedCaptionDecorator.Stroke = strokeBrush;
            OriginalCaptionDecorator.StrokeThickness = st.FontStroke;
            TranslatedCaptionDecorator.StrokeThickness = st.FontStroke;

            OriginalCaption.Foreground = OverlayStyleHelper.CreateOriginalBrush(st, solidBrush);
            var transBrush = OverlayStyleHelper.CreateTranslationBrush(st, solidBrush, isLatest: true);
            TranslatedCaption.Foreground = transBrush;
            NoticePrefixRun.Foreground = solidBrush;
            PreviousTranslationRun.Foreground = OverlayStyleHelper.CreateTranslationBrush(st, solidBrush, isLatest: false);
            CurrentTranslationRun.Foreground = transBrush;

            OriginalCaption.Effect = OverlayStyleHelper.CreateTextEffect(st, solidBrush, isLatest: false);
            TranslatedCaption.Effect = OverlayStyleHelper.CreateTextEffect(st, solidBrush, isLatest: true);

            BorderBackground.Background = colorMap[st.BackgroundColor];
            ApplyBackgroundOpacity();
            ApplyFontSize();
            RenderStackedBilingualLines();
        }

        private void RefreshLayoutMode()
        {
            if (UseStackedMode)
            {
                StackedBilingualPanel.Visibility = Visibility.Visible;
                TranslatedCaptionCard.Visibility = Visibility.Collapsed;
                OriginalCaptionCard.Visibility = Visibility.Collapsed;
            }
            else
            {
                StackedBilingualPanel.Visibility = Visibility.Collapsed;
                TranslatedCaptionCard.Visibility = onlyMode == CaptionVisible.SubtitleOnly ? Visibility.Collapsed : Visibility.Visible;
                OriginalCaptionCard.Visibility = onlyMode == CaptionVisible.TranslationOnly ? Visibility.Collapsed : Visibility.Visible;
            }
        }

        private void RenderStackedBilingualLines()
        {
            if (!UseStackedMode || Translator.Caption == null)
                return;

            Dispatcher.BeginInvoke(new Action(() =>
            {
                StackedBilingualPanel.Children.Clear();
                var st = Translator.Setting.OverlayWindow;
                var lines = Translator.Caption.OverlayBilingualLines;
                var baseBrush = colorMap[st.FontColor];
                var baseFontSize = Math.Max(11, st.FontSize);
                var transWeight = st.FontBold >= Utils.FontBold.TranslationOnly
                    ? FontWeights.Bold : FontWeights.SemiBold;
                var origWeight = st.FontBold == Utils.FontBold.Both
                    ? FontWeights.Bold : FontWeights.Regular;
                double stroke = st.FontStroke;

                var zhFont = OverlayStyleHelper.BuildFontFamily(st.FontFamily, forJapaneseOriginal: false);
                var jpFont = OverlayStyleHelper.BuildFontFamily(st.FontFamily, forJapaneseOriginal: true);
                var strokeBrush = OverlayStyleHelper.CreateSmartStrokeBrush(st, baseBrush);
                var origBrush = OverlayStyleHelper.CreateOriginalBrush(st, baseBrush);

                foreach (var item in lines)
                {
                    var group = new StackPanel
                    {
                        Orientation = Orientation.Vertical,
                        Margin = new Thickness(0, 0, 0, item.IsLatest ? 2 : 7),
                        Opacity = item.LineOpacity
                    };

                    var transBrush = OverlayStyleHelper.CreateTranslationBrush(st, baseBrush, item.IsLatest);
                    var transBlock = new TextBlock
                    {
                        Text = item.Trans,
                        TextWrapping = TextWrapping.Wrap,
                        FontFamily = zhFont,
                        FontSize = item.IsLatest ? baseFontSize * 1.25 : baseFontSize * 1.05,
                        FontWeight = item.IsDraft ? FontWeights.Normal : transWeight,
                        FontStyle = item.IsDraft ? FontStyles.Italic : FontStyles.Normal,
                        Foreground = transBrush,
                        Effect = stroke <= 0 ? OverlayStyleHelper.CreateTextEffect(st, baseBrush, item.IsLatest) : null,
                        Visibility = onlyMode == CaptionVisible.SubtitleOnly ? Visibility.Collapsed : Visibility.Visible
                    };

                    var origBlock = new TextBlock
                    {
                        Text = item.Orig,
                        TextWrapping = TextWrapping.Wrap,
                        FontFamily = jpFont,
                        FontSize = item.IsLatest ? baseFontSize * 0.95 : baseFontSize * 0.85,
                        FontWeight = origWeight,
                        FontStyle = item.IsDraft ? FontStyles.Italic : FontStyles.Normal,
                        Foreground = origBrush,
                        Opacity = 0.88,
                        Effect = stroke <= 0 ? OverlayStyleHelper.CreateTextEffect(st, baseBrush, isLatest: false) : null,
                        Margin = new Thickness(0, 1, 0, 0),
                        Visibility = (onlyMode == CaptionVisible.TranslationOnly || string.IsNullOrWhiteSpace(item.Orig))
                            ? Visibility.Collapsed : Visibility.Visible
                    };

                    UIElement WrapStroke(TextBlock tb, bool isLatestLine)
                    {
                        if (stroke <= 0) return tb;
                        return new StrokeDecorator
                        {
                            Stroke = strokeBrush,
                            StrokeThickness = stroke,
                            Effect = OverlayStyleHelper.CreateTextEffect(st, baseBrush, isLatestLine),
                            Child = tb
                        };
                    }

                    if (SwitchMode == CaptionLocation.SubtitleTop)
                    {
                        if (origBlock.Visibility == Visibility.Visible)
                            group.Children.Add(WrapStroke(origBlock, false));
                        if (transBlock.Visibility == Visibility.Visible)
                            group.Children.Add(WrapStroke(transBlock, item.IsLatest));
                    }
                    else
                    {
                        if (transBlock.Visibility == Visibility.Visible)
                            group.Children.Add(WrapStroke(transBlock, item.IsLatest));
                        if (origBlock.Visibility == Visibility.Visible)
                            group.Children.Add(WrapStroke(origBlock, false));
                    }

                    StackedBilingualPanel.Children.Add(group);
                }
            }), DispatcherPriority.Background);
        }

        private static SolidColorBrush CreateHighlightBrush(SolidColorBrush baseBrush)
        {
            var c = baseBrush.Color;
            // For white text, give latest translation a crisp pure-white or warm-gold tint for high readability
            if (c.R > 230 && c.G > 230 && c.B > 230)
                return new SolidColorBrush(Color.FromRgb(255, 255, 255));
            return baseBrush;
        }

        private void Border_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.LeftButton == MouseButtonState.Pressed)
                this.DragMove();
        }

        private void TopThumb_OnDragDelta(object sender, DragDeltaEventArgs e)
        {
            double newHeight = this.Height - e.VerticalChange;
            if (newHeight >= this.MinHeight)
            {
                this.Top += e.VerticalChange;
                this.Height = newHeight;
            }
        }

        private void BottomThumb_OnDragDelta(object sender, DragDeltaEventArgs e)
        {
            double newHeight = this.Height + e.VerticalChange;
            if (newHeight >= this.MinHeight)
                this.Height = newHeight;
        }

        private void LeftThumb_OnDragDelta(object sender, DragDeltaEventArgs e)
        {
            double newWidth = this.Width - e.HorizontalChange;
            if (newWidth >= this.MinWidth)
            {
                this.Left += e.HorizontalChange;
                this.Width = newWidth;
            }
        }

        private void RightThumb_OnDragDelta(object sender, DragDeltaEventArgs e)
        {
            double newWidth = this.Width + e.HorizontalChange;
            if (newWidth >= this.MinWidth)
                this.Width = newWidth;
        }

        private void TopLeftThumb_OnDragDelta(object sender, DragDeltaEventArgs e)
        {
            TopThumb_OnDragDelta(sender, e);
            LeftThumb_OnDragDelta(sender, e);
        }

        private void TopRightThumb_OnDragDelta(object sender, DragDeltaEventArgs e)
        {
            TopThumb_OnDragDelta(sender, e);
            RightThumb_OnDragDelta(sender, e);
        }

        private void BottomLeftThumb_OnDragDelta(object sender, DragDeltaEventArgs e)
        {
            BottomThumb_OnDragDelta(sender, e);
            LeftThumb_OnDragDelta(sender, e);
        }

        private void BottomRightThumb_OnDragDelta(object sender, DragDeltaEventArgs e)
        {
            BottomThumb_OnDragDelta(sender, e);
            RightThumb_OnDragDelta(sender, e);
        }

        private void TranslatedChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == "OverlayBilingualLines")
            {
                RenderStackedBilingualLines();
            }
            else
            {
                ApplyFontSize();
            }
        }

        private void Window_MouseEnter(object sender, MouseEventArgs e) => ControlPanel.Visibility = Visibility.Visible;
        private void Window_MouseLeave(object sender, MouseEventArgs e) => ControlPanel.Visibility = Visibility.Hidden;

        private void FontIncrease_Click(object sender, RoutedEventArgs e)
        {
            if (Translator.Setting.OverlayWindow.FontSize + StyleConsts.DELTA_FONT_SIZE < StyleConsts.MAX_FONT_SIZE)
            {
                Translator.Setting.OverlayWindow.FontSize += StyleConsts.DELTA_FONT_SIZE;
                ApplyFontSize();
                RenderStackedBilingualLines();
            }
        }

        private void FontDecrease_Click(object sender, RoutedEventArgs e)
        {
            if (Translator.Setting.OverlayWindow.FontSize - StyleConsts.DELTA_FONT_SIZE > StyleConsts.MIN_FONT_SIZE)
            {
                Translator.Setting.OverlayWindow.FontSize -= StyleConsts.DELTA_FONT_SIZE;
                ApplyFontSize();
                RenderStackedBilingualLines();
            }
        }

        private void FontBold_Click(object sender, RoutedEventArgs e)
        {
            Translator.Setting.OverlayWindow.FontBold++;
            if (Translator.Setting.OverlayWindow.FontBold > Utils.FontBold.Both)
                Translator.Setting.OverlayWindow.FontBold = Utils.FontBold.None;
            switch (Translator.Setting.OverlayWindow.FontBold)
            {
                case Utils.FontBold.None:
                    OriginalCaption.FontWeight = FontWeights.Regular;
                    TranslatedCaption.FontWeight = FontWeights.Regular;
                    break;
                case Utils.FontBold.TranslationOnly:
                    OriginalCaption.FontWeight = FontWeights.Regular;
                    TranslatedCaption.FontWeight = FontWeights.Bold;
                    break;
                case Utils.FontBold.SubtitleOnly:
                    OriginalCaption.FontWeight = FontWeights.Bold;
                    TranslatedCaption.FontWeight = FontWeights.Regular;
                    break;
                case Utils.FontBold.Both:
                    OriginalCaption.FontWeight = FontWeights.Bold;
                    TranslatedCaption.FontWeight = FontWeights.Bold;
                    break;
            }
            RenderStackedBilingualLines();
        }

        private void FontStrokeIncrease_Click(object sender, RoutedEventArgs e)
        {
            if (Translator.Setting.OverlayWindow.FontStroke + StyleConsts.DELTA_STROKE > StyleConsts.MAX_STROKE)
                return;
            Translator.Setting.OverlayWindow.FontStroke += StyleConsts.DELTA_STROKE;
            ApplyFontStroke();
            RenderStackedBilingualLines();
        }

        private void FontStrokeDecrease_Click(object sender, RoutedEventArgs e)
        {
            if (Translator.Setting.OverlayWindow.FontStroke - StyleConsts.DELTA_STROKE < StyleConsts.MIN_STROKE)
                return;
            Translator.Setting.OverlayWindow.FontStroke -= StyleConsts.DELTA_STROKE;
            ApplyFontStroke();
            RenderStackedBilingualLines();
        }

        private void FontColorCycle_Click(object sender, RoutedEventArgs e)
        {
            Translator.Setting.OverlayWindow.TextTheme = "Solid";
            Translator.Setting.OverlayWindow.FontColor++;
            if (Translator.Setting.OverlayWindow.FontColor > ColorEnum.Black)
                Translator.Setting.OverlayWindow.FontColor = ColorEnum.White;
            ApplyAllVisualStyles();
        }

        private void GradientThemeCycle_Click(object sender, RoutedEventArgs e)
        {
            string next = OverlayStyleHelper.GetNextThemeId(Translator.Setting.OverlayWindow.TextTheme);
            Translator.Setting.OverlayWindow.TextTheme = next;
            var preset = OverlayStyleHelper.Presets.FirstOrDefault(p => p.Id == next);
            if (preset != null)
            {
                string label = LocalizationManager.CurrentLanguage == "en-US" ? preset.NameEn : preset.NameZh;
                CornerBadge.SetCurrentValue(TextBlock.TextProperty, label);
            }
            ApplyAllVisualStyles();
        }

        private void FontFamilyCycle_Click(object sender, RoutedEventArgs e)
        {
            string next = OverlayStyleHelper.GetNextQuickFont(Translator.Setting.OverlayWindow.FontFamily);
            Translator.Setting.OverlayWindow.FontFamily = next;
            CornerBadge.SetCurrentValue(TextBlock.TextProperty, next);
            ApplyAllVisualStyles();
        }

        private void BackgroundOpacityIncrease_Click(object sender, RoutedEventArgs e)
        {
            if (Translator.Setting.OverlayWindow.Opacity + StyleConsts.DELTA_OPACITY < StyleConsts.MAX_OPACITY)
                Translator.Setting.OverlayWindow.Opacity += StyleConsts.DELTA_OPACITY;
            else
                Translator.Setting.OverlayWindow.Opacity = StyleConsts.MAX_OPACITY;
            ApplyBackgroundOpacity();
        }

        private void BackgroundOpacityDecrease_Click(object sender, RoutedEventArgs e)
        {
            if (Translator.Setting.OverlayWindow.Opacity - StyleConsts.DELTA_OPACITY > StyleConsts.MIN_OPACITY)
                Translator.Setting.OverlayWindow.Opacity -= StyleConsts.DELTA_OPACITY;
            else
                Translator.Setting.OverlayWindow.Opacity = StyleConsts.MIN_OPACITY;
            ApplyBackgroundOpacity();
        }

        private void BackgroundColorCycle_Click(object sender, RoutedEventArgs e)
        {
            Translator.Setting.OverlayWindow.BackgroundColor++;
            if (Translator.Setting.OverlayWindow.BackgroundColor > ColorEnum.Black)
                Translator.Setting.OverlayWindow.BackgroundColor = ColorEnum.White;
            BorderBackground.Background = colorMap[Translator.Setting.OverlayWindow.BackgroundColor];
            BorderBackground.Opacity = Translator.Setting.OverlayWindow.Opacity;
            ApplyBackgroundOpacity();
        }

        private void OnlyModeButton_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            var symbolIcon = button?.Icon as SymbolIcon;

            if (onlyMode == CaptionVisible.SubtitleOnly)
            {
                symbolIcon.Symbol = SymbolRegular.PanelBottom20;
                OnlyMode = CaptionVisible.Both;
            }
            else if (onlyMode == CaptionVisible.Both)
            {
                symbolIcon.Symbol = SymbolRegular.PanelTopExpand20;
                OnlyMode = CaptionVisible.TranslationOnly;
            }
            else
            {
                symbolIcon.Symbol = SymbolRegular.PanelTopContract20;
                OnlyMode = CaptionVisible.SubtitleOnly;
            }
        }

        private void SwitchModeButton_Click(object sender, RoutedEventArgs e)
        {
            if (SwitchMode == CaptionLocation.TranslationTop)
            {
                Grid.SetRow(TranslatedCaptionCard, 1);
                Grid.SetRow(OriginalCaptionCard, 0);
                SwitchMode = CaptionLocation.SubtitleTop;
            }
            else
            {
                Grid.SetRow(TranslatedCaptionCard, 0);
                Grid.SetRow(OriginalCaptionCard, 1);
                SwitchMode = CaptionLocation.TranslationTop;
            }
            RenderStackedBilingualLines();
        }

        private void ClickThrough_Click(object sender, RoutedEventArgs e)
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            var extendedStyle = WindowsAPI.GetWindowLong(hwnd, WindowsAPI.GWL_EXSTYLE);
            WindowsAPI.SetWindowLong(hwnd, WindowsAPI.GWL_EXSTYLE, extendedStyle | WindowsAPI.WS_EX_TRANSPARENT);
            ControlPanel.Visibility = Visibility.Collapsed;
        }

        private void UpdateRegionButtonsState()
        {
            if (SelectRegionButton == null || ClearRegionButton == null)
                return;

            string region = Translator.Setting?.CaptureRegion ?? "";
            bool hasRegion = !string.IsNullOrWhiteSpace(region);

            SelectRegionButton.Background = hasRegion
                ? new SolidColorBrush(Color.FromRgb(0x2E, 0x8A, 0xE6))
                : new SolidColorBrush(Color.FromRgb(0xAA, 0xAA, 0xAA));

            string selectTip = LocalizationManager.Get("Ovl_SelectRegion", "框选字幕范围");
            if (hasRegion)
            {
                var p = region.Split(',');
                string sizeStr = p.Length == 4 ? $"{p[2]}×{p[3]}" : region;
                SelectRegionButton.ToolTip = $"{selectTip} ({sizeStr})";
            }
            else
            {
                SelectRegionButton.ToolTip = selectTip;
            }

            ClearRegionButton.IsEnabled = hasRegion;
            ClearRegionButton.Opacity = hasRegion ? 1.0 : 0.45;
            ClearRegionButton.ToolTip = LocalizationManager.Get("Ovl_ClearRegion", "取消框选");
        }

        private void SelectRegionButton_Click(object sender, RoutedEventArgs e)
        {
            var mainWin = Application.Current.MainWindow;
            bool mainWasVisible = mainWin != null && mainWin.IsVisible;
            if (mainWasVisible)
                mainWin!.Hide();

            ControlPanel.Visibility = Visibility.Hidden;
            this.Hide();

            try
            {
                var selector = new RegionSelectorWindow();
                if (selector.ShowDialog() == true && !string.IsNullOrWhiteSpace(selector.SelectedRegion))
                {
                    Translator.Setting.CaptureRegion = selector.SelectedRegion;
                    if (!Translator.Setting.UsesScreenOcr)
                    {
                        Translator.Setting.InputSource = "OcrAudioAuto";
                        Translator.ApplyInputSourceMode();
                    }
                    Translator.ScreenOcrPipeline.ClearCache();
                    RegionSelectorWindow.FlashRegionPreview(selector.SelectedRegion, durationMs: 1400);

                    var p = selector.SelectedRegion.Split(',');
                    string sizeStr = p.Length == 4 ? $"{p[2]}×{p[3]}" : selector.SelectedRegion;
                    CornerBadge.SetCurrentValue(TextBlock.TextProperty,
                        $"{LocalizationManager.Get("Ovl_RegionUpdated", "已框选")} {sizeStr}");
                }
            }
            finally
            {
                if (mainWasVisible)
                    mainWin!.Show();
                this.Show();
                UpdateRegionButtonsState();
            }
        }

        private void ClearRegionButton_Click(object sender, RoutedEventArgs e)
        {
            Translator.Setting.CaptureRegion = "";
            Translator.ScreenOcrPipeline.ClearCache();
            UpdateRegionButtonsState();
            CornerBadge.SetCurrentValue(TextBlock.TextProperty,
                LocalizationManager.Get("Ovl_RegionCleared", "已取消框选"));
        }

        public void ResizeForOnlyMode()
        {
            if (UseStackedMode)
            {
                RefreshLayoutMode();
                return;
            }

            if (onlyMode == CaptionVisible.TranslationOnly)
            {
                OriginalCaptionCard.Visibility = Visibility.Collapsed;
                this.MinHeight -= StyleConsts.DELTA_OVERLAY_HEIGHT;
                this.Height -= StyleConsts.DELTA_OVERLAY_HEIGHT;
                this.Top += StyleConsts.DELTA_OVERLAY_HEIGHT;
            }
            if (onlyMode == CaptionVisible.SubtitleOnly)
            {
                OriginalCaptionCard.Visibility = Visibility.Visible;
                this.Top -= StyleConsts.DELTA_OVERLAY_HEIGHT;
                this.Height += StyleConsts.DELTA_OVERLAY_HEIGHT;
                this.MinHeight += StyleConsts.DELTA_OVERLAY_HEIGHT;

                TranslatedCaptionCard.Visibility = Visibility.Collapsed;
                this.MinHeight -= StyleConsts.DELTA_OVERLAY_HEIGHT;
                this.Height -= StyleConsts.DELTA_OVERLAY_HEIGHT;
            }
            else if (onlyMode == CaptionVisible.Both)
            {
                TranslatedCaptionCard.Visibility = Visibility.Visible;
                this.Height += StyleConsts.DELTA_OVERLAY_HEIGHT;
                this.MinHeight += StyleConsts.DELTA_OVERLAY_HEIGHT;
            }
        }

        public void ApplyFontSize()
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                OriginalCaption.FontSize = Translator.Setting.OverlayWindow.FontSize;
                TranslatedCaption.FontSize = (int)(OriginalCaption.FontSize * 1.25);
            }), DispatcherPriority.Background);
        }

        public void ApplyFontStroke()
        {
            OriginalCaptionDecorator.StrokeThickness = Translator.Setting.OverlayWindow.FontStroke;
            TranslatedCaptionDecorator.StrokeThickness = Translator.Setting.OverlayWindow.FontStroke;
        }

        public void ApplyBackgroundOpacity()
        {
            Color color = ((SolidColorBrush)BorderBackground.Background).Color;
            BorderBackground.Background = new SolidColorBrush(Color.FromArgb(
                (byte)Translator.Setting.OverlayWindow.Opacity, color.R, color.G, color.B));
        }

        private void UpdateTranslationColor(SolidColorBrush brush)
        {
            var color = brush.Color;
            double target = 0.299 * color.R + 0.587 * color.G + 0.114 * color.B > 127 ? 0 : 255;
            byte r = (byte)Math.Clamp(color.R + (target - color.R) * 0.3, 0, 255);
            byte g = (byte)Math.Clamp(color.G + (target - color.G) * 0.4, 0, 255);
            byte b = (byte)Math.Clamp(color.B + (target - color.B) * 0.3, 0, 255);

            NoticePrefixRun.Foreground = brush;
            PreviousTranslationRun.Foreground = brush;
            CurrentTranslationRun.Foreground = new SolidColorBrush(Color.FromRgb(r, g, b));
        }
    }
}
