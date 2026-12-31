using System.ComponentModel;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Wpf.Ui.Appearance;

using LiveCaptionsTranslator.models;
using LiveCaptionsTranslator.utils;
using Wpf.Ui.Controls;

namespace LiveCaptionsTranslator
{
    public partial class SettingPage : Page
    {
        private static SettingWindow? SettingWindow;
        private bool isInitializing = true;

        public SettingPage()
        {
            InitializeComponent();
            ApplicationThemeManager.ApplySystemTheme();
            DataContext = Translator.Setting;

            Loaded += (s, e) =>
            {
                int targetHeight = Translator.Setting?.IsEnhancedDirectMode == true ? 360 : 300;
                (App.Current.MainWindow as MainWindow)?.AutoHeightAdjust(minHeight: targetHeight, maxHeight: targetHeight);
                CheckForFirstUse();
                RefreshRegionStatus();
                UpdateLiveCaptionsButtonLabel();
                if (Translator.Setting != null)
                {
                    Translator.Setting.PropertyChanged -= OnExternalSettingChanged;
                    Translator.Setting.PropertyChanged += OnExternalSettingChanged;
                }
            };
            Unloaded += (s, e) =>
            {
                if (Translator.Setting != null)
                    Translator.Setting.PropertyChanged -= OnExternalSettingChanged;
            };

            TranslateAPIBox.ItemsSource = Translator.Setting?.Configs.Keys;
            if (!string.IsNullOrEmpty(Translator.Setting?.ApiName))
                TranslateAPIBox.SelectedItem = Translator.Setting.ApiName;
            else
                TranslateAPIBox.SelectedIndex = 0;

            SelectComboByTag(UiLanguageBox, Translator.Setting?.UiLanguage ?? "zh-CN");
            SelectComboByTag(InputSourceBox, Translator.Setting?.InputSource ?? "OcrAudioAuto");
            GeminiModelBox.Text = Translator.Setting?.GeminiDirectModel ?? "gemini-3.6-flash";

            InitOverlayStyleControls();

            LoadAPISetting();
            UpdateModePanelsVisibility();
            RefreshRegionStatus();
            isInitializing = false;
        }

        private void InitOverlayStyleControls()
        {
            OverlayFontBox.ItemsSource = OverlayStyleHelper.GetOrderedSystemFonts();
            OverlayFontBox.Text = Translator.Setting?.OverlayWindow.FontFamily ?? "Noto Sans SC";

            PopulateOverlayThemeBox();
            SelectComboByTag(OverlayEffectBox, Translator.Setting?.OverlayWindow.TextEffect ?? "Shadow");
            UpdateCustomGradientVisibility();
        }

        private void PopulateOverlayThemeBox()
        {
            bool prevInit = isInitializing;
            isInitializing = true;
            try
            {
                bool isEn = string.Equals(Translator.Setting?.UiLanguage, "en-US", StringComparison.OrdinalIgnoreCase);
                OverlayThemeBox.Items.Clear();
                foreach (var p in OverlayStyleHelper.Presets)
                {
                    OverlayThemeBox.Items.Add(new ComboBoxItem
                    {
                        Content = isEn ? p.NameEn : p.NameZh,
                        Tag = p.Id
                    });
                }
                SelectComboByTag(OverlayThemeBox, Translator.Setting?.OverlayWindow.TextTheme ?? "KouhakuGold");
            }
            finally
            {
                isInitializing = prevInit;
            }
        }

        private void UpdateCustomGradientVisibility()
        {
            bool isCustom = string.Equals(Translator.Setting?.OverlayWindow.TextTheme, "CustomGradient", StringComparison.OrdinalIgnoreCase);
            CustomGradientPanel.Visibility = isCustom ? Visibility.Visible : Visibility.Collapsed;
        }

        private void OverlayFontBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (isInitializing) return;
            if (OverlayFontBox.SelectedItem is string f && !string.IsNullOrWhiteSpace(f))
                Translator.Setting.OverlayWindow.FontFamily = f;
        }

        private void OverlayFontBox_LostFocus(object sender, RoutedEventArgs e)
        {
            if (isInitializing) return;
            if (!string.IsNullOrWhiteSpace(OverlayFontBox.Text))
                Translator.Setting.OverlayWindow.FontFamily = OverlayFontBox.Text.Trim();
        }

        private void OverlayThemeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (isInitializing) return;
            if (OverlayThemeBox.SelectedItem is ComboBoxItem cbi && cbi.Tag is string themeId)
            {
                Translator.Setting.OverlayWindow.TextTheme = themeId;
                UpdateCustomGradientVisibility();
            }
        }

        private void OverlayEffectBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (isInitializing) return;
            if (OverlayEffectBox.SelectedItem is ComboBoxItem cbi && cbi.Tag is string effect)
                Translator.Setting.OverlayWindow.TextEffect = effect;
        }

        private static void SelectComboByTag(ComboBox box, string tag)
        {
            foreach (var item in box.Items)
            {
                if (item is ComboBoxItem cbi &&
                    string.Equals(cbi.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
                {
                    box.SelectedItem = cbi;
                    return;
                }
            }
            if (box.Items.Count > 0)
                box.SelectedIndex = 0;
        }

        private void UiLanguageBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (isInitializing)
                return;
            if (UiLanguageBox.SelectedItem is ComboBoxItem cbi && cbi.Tag is string lang)
            {
                Translator.Setting.UiLanguage = lang;
                LocalizationManager.ApplyLanguage(lang);
                PopulateOverlayThemeBox();
                RefreshRegionStatus();
                UpdateLiveCaptionsButtonLabel();
            }
        }

        private void InputSourceBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (isInitializing)
                return;
            if (InputSourceBox.SelectedItem is ComboBoxItem cbi && cbi.Tag is string mode)
            {
                Translator.Setting.InputSource = mode;
                Translator.ApplyInputSourceMode();
                UpdateModePanelsVisibility();
                RefreshRegionStatus();

                int targetHeight = Translator.Setting.IsEnhancedDirectMode ? 360 : 300;
                (App.Current.MainWindow as MainWindow)?.AutoHeightAdjust(minHeight: targetHeight, maxHeight: targetHeight);
            }
        }

        private void UpdateModePanelsVisibility()
        {
            bool isEnhanced = Translator.Setting?.IsEnhancedDirectMode == true;
            bool usesOcr = Translator.Setting?.UsesScreenOcr == true;
            bool usesAudio = Translator.Setting?.UsesGeminiAudio == true;

            GeminiDirectPanel.Visibility = isEnhanced ? Visibility.Visible : Visibility.Collapsed;
            ScreenRegionPanel.Visibility = usesOcr ? Visibility.Visible : Visibility.Collapsed;
            AudioModelPanel.Visibility = usesAudio ? Visibility.Visible : Visibility.Collapsed;
            AudioChunkPanel.Visibility = usesAudio ? Visibility.Visible : Visibility.Collapsed;
            AudioVocalPanel.Visibility = usesAudio ? Visibility.Visible : Visibility.Collapsed;

            LiveCaptionsControlPanel.Visibility = isEnhanced ? Visibility.Collapsed : Visibility.Visible;
            TranslateApiPanel.Visibility = isEnhanced ? Visibility.Collapsed : Visibility.Visible;
            ApiIntervalPanel.Visibility = isEnhanced ? Visibility.Collapsed : Visibility.Visible;
        }

        private void GeminiModelBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (isInitializing) return;
            if (GeminiModelBox.SelectedItem is ComboBoxItem cbi && cbi.Content is string m)
                Translator.Setting.GeminiDirectModel = m;
        }

        private void GeminiModelBox_LostFocus(object sender, RoutedEventArgs e)
        {
            if (!string.IsNullOrWhiteSpace(GeminiModelBox.Text))
                Translator.Setting.GeminiDirectModel = GeminiModelBox.Text.Trim();
        }

        private void SelectRegionButton_Click(object sender, RoutedEventArgs e)
        {
            var mainWin = Application.Current.MainWindow;
            bool wasVisible = mainWin != null && mainWin.IsVisible;
            if (wasVisible) mainWin!.Hide();

            try
            {
                var selector = new RegionSelectorWindow();
                if (selector.ShowDialog() == true && !string.IsNullOrWhiteSpace(selector.SelectedRegion))
                {
                    Translator.Setting.CaptureRegion = selector.SelectedRegion;
                    Translator.ScreenOcrPipeline.ClearCache();
                    RegionSelectorWindow.FlashRegionPreview(selector.SelectedRegion, durationMs: 1600);
                }
            }
            finally
            {
                if (wasVisible) mainWin!.Show();
                RefreshRegionStatus();
            }
        }

        private void PreviewRegionButton_Click(object sender, RoutedEventArgs e)
        {
            string region = Translator.Setting?.CaptureRegion ?? "";
            if (!string.IsNullOrWhiteSpace(region))
                RegionSelectorWindow.FlashRegionPreview(region, durationMs: 2500);
        }

        private void OnExternalSettingChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(Setting.CaptureRegion) || e.PropertyName == nameof(Setting.InputSource))
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    bool prevInit = isInitializing;
                    isInitializing = true;
                    try
                    {
                        if (e.PropertyName == nameof(Setting.InputSource))
                        {
                            SelectComboByTag(InputSourceBox, Translator.Setting?.InputSource ?? "OcrAudioAuto");
                            UpdateModePanelsVisibility();
                        }
                        RefreshRegionStatus();
                    }
                    finally
                    {
                        isInitializing = prevInit;
                    }
                }));
            }
        }

        private void ClearRegionButton_Click(object sender, RoutedEventArgs e)
        {
            Translator.Setting.CaptureRegion = "";
            Translator.ScreenOcrPipeline.ClearCache();
            RefreshRegionStatus();
        }

        private void RefreshRegionStatus()
        {
            string region = Translator.Setting?.CaptureRegion ?? "";
            if (string.IsNullOrWhiteSpace(region))
            {
                RegionStatusText.Text = LocalizationManager.Get("Set_RegionNotSet", "Not selected");
            }
            else
            {
                var p = region.Split(',');
                string sizeStr = p.Length == 4 ? $"{p[2]}×{p[3]}" : region;
                RegionStatusText.Text = $"{LocalizationManager.Get("Set_RegionSelected", "Selected")} ({sizeStr})";
            }
        }

        private void UpdateLiveCaptionsButtonLabel()
        {
            if (Translator.Window == null)
            {
                ButtonText.Text = LocalizationManager.Get("Set_Show", "Show");
                return;
            }
            try
            {
                bool isHide = Translator.Window.Current.BoundingRectangle == Rect.Empty;
                ButtonText.Text = isHide
                    ? LocalizationManager.Get("Set_Show", "Show")
                    : LocalizationManager.Get("Set_Hide", "Hide");
            }
            catch
            {
                ButtonText.Text = LocalizationManager.Get("Set_Show", "Show");
            }
        }

        private void LiveCaptionsButton_click(object sender, RoutedEventArgs e)
        {
            if (Translator.Window == null)
                return;

            bool isHide = Translator.Window.Current.BoundingRectangle == Rect.Empty;
            if (isHide)
            {
                LiveCaptionsHandler.RestoreLiveCaptions(Translator.Window);
                ButtonText.Text = LocalizationManager.Get("Set_Hide", "Hide");
            }
            else
            {
                LiveCaptionsHandler.HideLiveCaptions(Translator.Window);
                ButtonText.Text = LocalizationManager.Get("Set_Show", "Show");
            }
        }

        private void TranslateAPIBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            LoadAPISetting();
        }

        private void TargetLangBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (TargetLangBox.SelectedItem != null)
                Translator.Setting.TargetLanguage = TargetLangBox.SelectedItem.ToString();
        }

        private void TargetLangBox_LostFocus(object sender, RoutedEventArgs e)
        {
            Translator.Setting.TargetLanguage = TargetLangBox.Text;
        }

        private void APISettingButton_click(object sender, RoutedEventArgs e)
        {
            if (SettingWindow != null && SettingWindow.IsLoaded)
                SettingWindow.Activate();
            else
            {
                SettingWindow = new SettingWindow();
                SettingWindow.Closed += (sender, args) => SettingWindow = null;
                SettingWindow.Show();
            }
        }

        private void Contexts_ValueChanged(object sender, NumberBoxValueChangedEventArgs args)
        {
            if (Translator.Setting.DisplaySentences > Translator.Setting.NumContexts)
                Translator.Setting.DisplaySentences = Translator.Setting.NumContexts;
        }

        private void DisplaySentences_ValueChanged(object sender, NumberBoxValueChangedEventArgs args)
        {
            if (Translator.Setting.DisplaySentences > Translator.Setting.NumContexts)
                Translator.Setting.NumContexts = Translator.Setting.DisplaySentences;
            Translator.Caption.NotifyBilingualLinesChanged();
        }

        private void InputSourceInfo_MouseEnter(object sender, MouseEventArgs e) => InputSourceInfoFlyout.Show();
        private void InputSourceInfo_MouseLeave(object sender, MouseEventArgs e) => InputSourceInfoFlyout.Hide();

        private void LiveCaptionsInfo_MouseEnter(object sender, MouseEventArgs e) => LiveCaptionsInfoFlyout.Show();
        private void LiveCaptionsInfo_MouseLeave(object sender, MouseEventArgs e) => LiveCaptionsInfoFlyout.Hide();

        private void FrequencyInfo_MouseEnter(object sender, MouseEventArgs e) => FrequencyInfoFlyout.Show();
        private void FrequencyInfo_MouseLeave(object sender, MouseEventArgs e) => FrequencyInfoFlyout.Hide();

        private void TranslateAPIInfo_MouseEnter(object sender, MouseEventArgs e) => TranslateAPIInfoFlyout.Show();
        private void TranslateAPIInfo_MouseLeave(object sender, MouseEventArgs e) => TranslateAPIInfoFlyout.Hide();

        private void TargetLangInfo_MouseEnter(object sender, MouseEventArgs e) => TargetLangInfoFlyout.Show();
        private void TargetLangInfo_MouseLeave(object sender, MouseEventArgs e) => TargetLangInfoFlyout.Hide();

        private void CaptionLogMaxInfo_MouseEnter(object sender, MouseEventArgs e) => CaptionLogMaxInfoFlyout.Show();
        private void CaptionLogMaxInfo_MouseLeave(object sender, MouseEventArgs e) => CaptionLogMaxInfoFlyout.Hide();

        private void ContextAwareInfo_MouseEnter(object sender, MouseEventArgs e) => ContextAwareInfoFlyout.Show();
        private void ContextAwareInfo_MouseLeave(object sender, MouseEventArgs e) => ContextAwareInfoFlyout.Hide();

        private void CheckForFirstUse()
        {
            if (Translator.FirstUseFlag)
                ButtonText.Text = LocalizationManager.Get("Set_Hide", "Hide");
        }

        public void LoadAPISetting()
        {
            var configType = Translator.Setting[Translator.Setting.ApiName].GetType();
            var languagesProp = configType.GetProperty(
                "SupportedLanguages", BindingFlags.Public | BindingFlags.Static);

            while (configType != null && languagesProp == null)
            {
                configType = configType.BaseType;
                languagesProp = configType.GetProperty(
                    "SupportedLanguages", BindingFlags.Public | BindingFlags.Static);
            }
            if (languagesProp == null)
                languagesProp = typeof(TranslateAPIConfig).GetProperty(
                    "SupportedLanguages", BindingFlags.Public | BindingFlags.Static);

            var supportedLanguages = (Dictionary<string, string>)languagesProp.GetValue(null);
            TargetLangBox.ItemsSource = supportedLanguages.Keys;

            string targetLang = Translator.Setting.TargetLanguage;
            if (!supportedLanguages.ContainsKey(targetLang))
                supportedLanguages[targetLang] = targetLang;
            TargetLangBox.SelectedItem = targetLang;
        }
    }
}
